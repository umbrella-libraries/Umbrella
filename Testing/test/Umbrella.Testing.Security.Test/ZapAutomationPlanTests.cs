namespace Umbrella.Testing.Security.Test;

public sealed class ZapAutomationPlanTests
{
	private static readonly Uri _site = new("http://host.testcontainers.internal:5000/");

	[Fact]
	public void RequestsHaveTheirAddressAndExpectedStatus()
	{
		string plan = Create(requests: [new("/albums?page=2"), new("/no-such-page/", 404)]);

		Assert.Contains("""
			      - url: "http://host.testcontainers.internal:5000/albums?page=2"
			        responseCode: 200
			""", plan, StringComparison.Ordinal);
		Assert.Contains("""
			      - url: "http://host.testcontainers.internal:5000/no-such-page/"
			        responseCode: 404
			""", plan, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("https://example.com/")]
	[InlineData("//example.com/")]
	[InlineData("http://host.testcontainers.internal:5001/")]
	public void RequestsToAnotherSiteAreRejected(string path)
		=> Assert.Throws<ArgumentException>(() => Create(requests: [new(path)]));

	[Fact]
	public void ExcludedPathsAreMatchedAfterTheSite()
	{
		string plan = Create(new() { ExcludedPaths = [@".*\.png$", "/admin/.*"] });

		Assert.Contains(@"excludePaths: [""http://host\\.testcontainers\\.internal:5000.*\\.png$"", ""http://host\\.testcontainers\\.internal:5000/admin/.*""]", plan, StringComparison.Ordinal);
	}

	[Fact]
	public void TheTimestampRuleIsOffByDefault()
		=> Assert.Contains("""rules: [{ id: 10096, threshold: "off" }]""", Create(), StringComparison.Ordinal);

	[Fact]
	public void DisabledRulesReplaceTheDefault()
	{
		Assert.Contains("""rules: [{ id: 10021, threshold: "off" }, { id: 10038, threshold: "off" }]""", Create(new() { DisabledRules = [10021, 10038] }), StringComparison.Ordinal);
		Assert.Contains("rules: []", Create(new() { DisabledRules = [] }), StringComparison.Ordinal);
	}

	[Fact]
	public void ThePassiveScannerIsWaitedForTwiceBeforeTheReports()
	{
		string[] jobs = [.. Create().ReplaceLineEndings("\n").Split('\n').Where(x => x.StartsWith("  - type: ", StringComparison.Ordinal)).Select(x => x[10..])];

		Assert.Equal(["passiveScan-config", "requestor", "spider", "passiveScan-wait", "delay", "passiveScan-wait", "report", "report"], jobs);
	}

	private static string Create(ZapPassiveScanOptions? options = null, IReadOnlyCollection<ZapRequest>? requests = null)
		=> ZapAutomationPlan.Create(_site, requests ?? [new("/")], options ?? new());
}