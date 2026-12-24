using System.Text.Json;
using Xunit.Sdk;

namespace Umbrella.Testing.Security.Test;

public sealed class SecurityFindingsBaselineTests : IDisposable
{
	private const string CookieFinding = """{ "rule": "10010", "name": "Cookie No HttpOnly Flag", "risk": "Low (Medium)", "target": "theme", "paths": ["/albums"], "reason": "Read by a script." }""";

	private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("umbrella-security-");

	private string BaselinePath => Path.Combine(_directory.FullName, "site.json");

	private string ReceivedPath => Path.Combine(_directory.FullName, "artifacts", "site.received.json");

	public void Dispose() => _directory.Delete(recursive: true);

	[Fact]
	public async Task AcceptedFindingPasses()
	{
		await GivenBaselineAsync($"[{CookieFinding}]");

		await AssertAsync(Cookie("theme", "/albums"));

		Assert.False(File.Exists(ReceivedPath));
	}

	[Theory]
	[InlineData("other", "/albums")]
	[InlineData("theme", "/artists")]
	public async Task FindingWithAnotherTargetOrPathFails(string cookie, string path)
	{
		await GivenBaselineAsync($"[{CookieFinding}]");

		XunitException failure = await AssertFailsAsync(Cookie("theme", "/albums"), Cookie(cookie, path));

		Assert.Contains($"{cookie} on 1 path(s): {path}", failure.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task FindingFromAnotherRuleFails()
	{
		await GivenBaselineAsync($"[{CookieFinding}]");

		_ = await AssertFailsAsync(Cookie("theme", "/albums") with { Rule = "10054-1" });
	}

	[Fact]
	public async Task FindingAcceptedOnEveryPathPasses()
	{
		await GivenBaselineAsync($"[{CookieFinding.Replace("/albums", "*", StringComparison.Ordinal)}]");

		await AssertAsync(Cookie("theme", "/albums"), Cookie("theme", "/artists"));
	}

	[Theory]
	[InlineData("\"reason\": \"\"")]
	[InlineData("\"reason\": \"  \"")]
	[InlineData("\"reason\": null")]
	[InlineData("\"comment\": \"None given.\"")]
	public async Task AcceptedFindingWithoutAReasonFails(string reason)
	{
		await GivenBaselineAsync($"[{CookieFinding.Replace("\"reason\": \"Read by a script.\"", reason, StringComparison.Ordinal)}]");

		XunitException failure = await AssertFailsAsync(Cookie("theme", "/albums"));

		Assert.Contains("no reason for accepting them: 10010 theme", failure.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("""[{ "rule": "10010", "name": "Cookie", "risk": "Low", "target": "theme", "reason": "No paths." }]""")]
	[InlineData("""[{ "rule": "10010", "name": "Cookie", "risk": "Low", "target": "theme", "paths": null, "reason": "Null paths." }]""")]
	[InlineData("[")]
	public async Task InvalidBaselineSaysWhichFile(string json)
	{
		await GivenBaselineAsync(json);

		InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => AssertAsync(Cookie("theme", "/albums")));

		Assert.Contains(BaselinePath, failure.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task MissingBaselineFailsAndWritesTheFindings()
	{
		_ = await AssertFailsAsync(Cookie("theme", "/albums"));

		JsonElement finding = Assert.Single(await ReadReceivedAsync());
		Assert.Equal("theme", finding.GetProperty("target").GetString());
		Assert.Equal("", finding.GetProperty("reason").GetString());
	}

	[Fact]
	public async Task MissingBaselineFailsWhenNothingWasFound()
	{
		XunitException failure = await AssertFailsAsync();

		Assert.Contains("There is no baseline", failure.Message, StringComparison.Ordinal);
		Assert.Empty(await ReadReceivedAsync());
	}

	[Fact]
	public async Task FixedFindingPassesAndIsLeftOutOfTheReceivedFile()
	{
		await GivenBaselineAsync($"[{CookieFinding}, {CookieFinding.Replace("theme", "fixed", StringComparison.Ordinal)}]");

		await AssertAsync(Cookie("theme", "/albums"));

		JsonElement finding = Assert.Single(await ReadReceivedAsync());
		Assert.Equal("theme", finding.GetProperty("target").GetString());
		Assert.Contains("1 accepted finding(s) no longer occur", TestContext.Current.TestOutputHelper!.Output, StringComparison.Ordinal);
	}

	[Fact]
	public async Task ReceivedFileKeepsReasonsAndPassesOnceApproved()
	{
		await GivenBaselineAsync($"[{CookieFinding}]");
		ZapAlert[] alerts = [Cookie("theme", "/albums"), .. Enumerable.Range(1, 11).Select(x => Cookie("everywhere", $"/{x}"))];
		_ = await AssertFailsAsync(alerts);

		JsonElement[] received = await ReadReceivedAsync();

		Assert.Equal(["everywhere", "theme"], received.Select(x => x.GetProperty("target").GetString()));
		Assert.Equal(["*"], received[0].GetProperty("paths").EnumerateArray().Select(x => x.GetString()));
		Assert.Equal("Read by a script.", received[1].GetProperty("reason").GetString());

		string approved = await File.ReadAllTextAsync(ReceivedPath, TestContext.Current.CancellationToken);
		await GivenBaselineAsync(approved.Replace("\"reason\": \"\"", "\"reason\": \"Agreed.\"", StringComparison.Ordinal));
		await AssertAsync(alerts);
	}

	[Fact]
	public async Task InformationalAlertsAreLeftOut()
	{
		await GivenBaselineAsync("[]");

		await AssertAsync(Cookie("theme", "/albums") with { Risk = "Informational (High)" });
	}

	[Fact]
	public async Task PolicyFindingsAreToldApartByTheirExplanation()
	{
		await GivenBaselineAsync("""[{ "rule": "10055-4", "name": "CSP", "risk": "Medium (High)", "target": "script-src includes unsafe-eval.", "paths": ["*"], "reason": "Needed by WebAssembly." }]""");

		await AssertAsync(Policy("script-src includes unsafe-eval.\nscript-src 'nonce-one'"));
		XunitException failure = await AssertFailsAsync(Policy("script-src includes unsafe-inline.\nscript-src 'nonce-two'"));

		Assert.Contains("script-src includes unsafe-inline. on", failure.Message, StringComparison.Ordinal);
		Assert.DoesNotContain("nonce-two", failure.Message, StringComparison.Ordinal);

		static ZapAlert Policy(string explanation) => new("10055-4", "CSP", "Medium (High)", [new(new("http://site/"), "Content-Security-Policy", "", explanation)]);
	}

	[Fact]
	public async Task EvidenceIsComparedWithoutItsNonceAndPathsWithoutTheirQuery()
	{
		await GivenBaselineAsync("""[{ "rule": "10017", "name": "Script", "risk": "Low (Medium)", "target": "<script src=\"https://cdn.example.com/a.js\"></script>", "paths": ["/albums"], "reason": "Our CDN." }]""");

		await AssertAsync(new ZapAlert("10017", "Script", "Low (Medium)", [new(new("http://site/albums?v=1"), null, "<script nonce=\"abc\" src=\"https://cdn.example.com/a.js\"></script>", null)]));
	}

	[Fact]
	public async Task FindingOnAFormIsToldApartFromTheSameOneOnItsPage()
	{
		await GivenBaselineAsync($"[{CookieFinding}]");
		ZapAlert posted = Cookie("theme", "/albums") with { Instances = [new(new("http://site/albums"), "theme", "", "", "POST")] };

		XunitException failure = await AssertFailsAsync(posted);

		Assert.Contains("theme on 1 POST path(s): /albums", failure.Message, StringComparison.Ordinal);
		Assert.Equal("POST", Assert.Single(await ReadReceivedAsync()).GetProperty("method").GetString());

		await GivenBaselineAsync($"[{CookieFinding.Replace("\"target\"", "\"method\": \"POST\", \"target\"", StringComparison.Ordinal)}]");
		await AssertAsync(posted);
		_ = await AssertFailsAsync(Cookie("theme", "/albums"));
	}

	[Fact]
	public async Task BaselineIsBesideTheCallingFileByDefault()
	{
		await GivenBaselineAsync("[]");
		DirectoryInfo baselines = _directory.CreateSubdirectory("Baselines");
		File.Move(BaselinePath, Path.Combine(baselines.FullName, "site.json"));

		await SecurityFindingsBaseline.AssertNoNewFindingsAsync(new([], 1), "site", Path.GetDirectoryName(ReceivedPath)!, cancellationToken: TestContext.Current.CancellationToken, callerFilePath: Path.Combine(_directory.FullName, "SomeTests.cs"));
	}

	private static ZapAlert Cookie(string name, string path)
		=> new("10010", "Cookie No HttpOnly Flag", "Low (Medium)", [new(new Uri($"http://site{path}"), name, $"Set-Cookie: {name}", "")]);

	private Task GivenBaselineAsync(string json) => File.WriteAllTextAsync(BaselinePath, json, TestContext.Current.CancellationToken);

	private Task AssertAsync(params ZapAlert[] alerts)
		=> SecurityFindingsBaseline.AssertNoNewFindingsAsync(new(alerts, 1), "site", Path.GetDirectoryName(ReceivedPath)!, _directory.FullName, TestContext.Current.CancellationToken);

	private Task<XunitException> AssertFailsAsync(params ZapAlert[] alerts) => Assert.ThrowsAnyAsync<XunitException>(() => AssertAsync(alerts));

	private async Task<JsonElement[]> ReadReceivedAsync()
		=> JsonSerializer.Deserialize<JsonElement[]>(await File.ReadAllTextAsync(ReceivedPath, TestContext.Current.CancellationToken))!;
}