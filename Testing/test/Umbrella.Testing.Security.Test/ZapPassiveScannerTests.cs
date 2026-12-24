using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Umbrella.Testing.Security.Test;

public sealed class ZapPassiveScannerTests : IDisposable
{
	private const string MissingAntiforgeryTokenRule = "10202";

	private readonly DirectoryInfo _artifacts = Directory.CreateTempSubdirectory("umbrella-zap-");

	public void Dispose() => _artifacts.Delete(recursive: true);

	[Theory]
	[InlineData("https://example.com/")]
	[InlineData("http://192.168.0.10:5000/")]
	public async Task OnlyASiteOnThisMachineCanBeScanned(string address)
		=> _ = await Assert.ThrowsAsync<ArgumentException>(() => ZapPassiveScanner.ScanAsync(new(address), [new("/")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

	[Fact]
	public async Task ScanFindsWeaknessesFollowsLinksAndSkipsExcludedPathsWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		var requested = new ConcurrentBag<string>();
		await using WebApplication site = await StartSiteAsync(requested);

		ZapScanResult result = await ZapPassiveScanner.ScanAsync(new(site.Urls.Single()), [new("/"), new("/no-such-page", 404), new("/unavailable", 503)], _artifacts.FullName, new() { ExcludedPaths = ["/private.*"] }, TestContext.Current.CancellationToken);

		ZapAlert missingHeader = Assert.Single(result.Alerts, x => x.Rule == "10021");
		Assert.Contains(missingHeader.Instances, x => x.Address.AbsolutePath == "/site.js");
		Assert.DoesNotContain(result.Alerts, x => x.Rule == MissingAntiforgeryTokenRule);
		Assert.True(result.SpiderUrls > 1);
		Assert.Contains("/no-such-page", requested);
		Assert.DoesNotContain("/private", requested);
		Assert.All(["zap.log", "zap-report.json", "zap-report.html"], x => Assert.True(File.Exists(Path.Combine(_artifacts.FullName, x)), x));
	}

	[Fact]
	public async Task PathWithAnotherStatusFailsTheScanWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		await using WebApplication site = await StartSiteAsync([]);

		InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ZapPassiveScanner.ScanAsync(new(site.Urls.Single()), [new("/no-such-page")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

		Assert.Contains("exit code 2", failure.Message, StringComparison.Ordinal);
		Assert.True(File.Exists(Path.Combine(_artifacts.FullName, "zap.log")));
	}

	[Fact]
	public async Task ScanThatTakesTooLongFailsWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		await using WebApplication site = await StartSiteAsync([], TimeSpan.FromMinutes(5));

		_ = await Assert.ThrowsAsync<TimeoutException>(() => ZapPassiveScanner.ScanAsync(new(site.Urls.Single()), [new("/")], _artifacts.FullName, new() { Timeout = TimeSpan.FromSeconds(20) }, TestContext.Current.CancellationToken));

		Assert.True(File.Exists(Path.Combine(_artifacts.FullName, "zap.log")));
	}

	private static async Task<WebApplication> StartSiteAsync(ConcurrentBag<string> requested, TimeSpan delay = default)
	{
		WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
		_ = builder.WebHost.UseUrls("http://127.0.0.1:0");
		WebApplication site = builder.Build();

		_ = site.Use(async (context, next) =>
		{
			requested.Add(context.Request.Path);
			await Task.Delay(delay, context.RequestAborted);
			await next(context);
		});
		_ = site.MapGet("/", () => Results.Content("""<html><body><script src="/site.js"></script><a href="/private">Private</a><form method="post" action="/signup"><input type="hidden" name="__RequestVerificationToken" value="token"><input name="name"></form></body></html>""", "text/html"));
		_ = site.MapGet("/site.js", () => Results.Content("console.log('site');", "text/javascript"));
		_ = site.MapGet("/unavailable", () => Results.Content("Down for maintenance", "text/html", statusCode: StatusCodes.Status503ServiceUnavailable));
		_ = site.MapGet("/private", () => Results.Content("Private", "text/html"));

		await site.StartAsync(TestContext.Current.CancellationToken);

		return site;
	}
}