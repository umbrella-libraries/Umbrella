using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Umbrella.Testing.Security.Test;

public sealed class ZapPassiveScannerTests : IDisposable
{
	private readonly DirectoryInfo _artifacts = Directory.CreateTempSubdirectory("umbrella-zap-");

	public void Dispose() => _artifacts.Delete(recursive: true);

	[Theory]
	[InlineData("https://example.com/")]
	[InlineData("http://192.168.0.10:5000/")]
	public async Task OnlyASiteOnThisMachineCanBeScanned(string address)
		=> _ = await Assert.ThrowsAsync<ArgumentException>(() => ZapPassiveScanner.ScanAsync(new(address), [new("/")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

	[Fact]
	public void AlertsAreReadFromEverySite()
	{
		IReadOnlyCollection<ZapAlert> alerts = ZapPassiveScanner.ReadAlerts(Encoding.UTF8.GetBytes("""
			{ "site": [
				{ "alerts": [{ "alertRef": "10021", "alert": "First", "riskdesc": "Low (Medium)", "instances": [{ "uri": "http://site/a", "param": "x", "evidence": "", "otherinfo": "" }] }] },
				{ "alerts": [{ "alertRef": "10038-1", "alert": "Second", "riskdesc": "Medium (High)", "instances": [{ "uri": "http://site/b" }] }] }
			] }
			"""));

		Assert.Equal(["10021", "10038-1"], alerts.Select(x => x.Rule));
		Assert.Equal("/b", Assert.Single(alerts.Last().Instances).Address.AbsolutePath);
	}

	[Fact]
	public void ReportWithoutSitesIsRejected()
		=> Assert.ThrowsAny<System.Text.Json.JsonException>(() => ZapPassiveScanner.ReadAlerts("{}"u8.ToArray()));

	[Fact]
	public void SpiderCountMustBeInTheLog()
	{
		Assert.Equal(12, ZapPassiveScanner.ReadSpiderUrls("Job spider started\nJob spider found 12 URLs\nJob spider finished"));
		_ = Assert.Throws<InvalidOperationException>(() => ZapPassiveScanner.ReadSpiderUrls("Job spider started"));
	}

	[Fact]
	public async Task ScanFindsWeaknessesFollowsLinksAndSkipsExcludedPathsWhenEnabled()
	{
		SkipUnlessEnabled();
		var requested = new ConcurrentBag<string>();
		await using WebApplication site = await StartSiteAsync(requested);

		ZapScanResult result = await ZapPassiveScanner.ScanAsync(new(site.Urls.Single()), [new("/"), new("/no-such-page", 404)], _artifacts.FullName, new() { ExcludedPaths = ["/private.*"] }, TestContext.Current.CancellationToken);

		ZapAlert missingHeader = Assert.Single(result.Alerts, x => x.Rule == "10021");
		Assert.Contains(missingHeader.Instances, x => x.Address.AbsolutePath == "/site.js");
		Assert.True(result.SpiderUrls > 1);
		Assert.Contains("/no-such-page", requested);
		Assert.DoesNotContain("/private", requested);
		Assert.All(["zap.log", "zap-report.json", "zap-report.html"], x => Assert.True(File.Exists(Path.Combine(_artifacts.FullName, x)), x));
	}

	[Fact]
	public async Task PathWithAnotherStatusFailsTheScanWhenEnabled()
	{
		SkipUnlessEnabled();
		await using WebApplication site = await StartSiteAsync([]);

		InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ZapPassiveScanner.ScanAsync(new(site.Urls.Single()), [new("/no-such-page")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

		Assert.Contains("exit code 2", failure.Message, StringComparison.Ordinal);
		Assert.True(File.Exists(Path.Combine(_artifacts.FullName, "zap.log")));
	}

	[Fact]
	public async Task ScanThatTakesTooLongFailsWhenEnabled()
	{
		SkipUnlessEnabled();
		await using WebApplication site = await StartSiteAsync([], TimeSpan.FromMinutes(5));

		_ = await Assert.ThrowsAsync<TimeoutException>(() => ZapPassiveScanner.ScanAsync(new(site.Urls.Single()), [new("/")], _artifacts.FullName, new() { Timeout = TimeSpan.FromSeconds(20) }, TestContext.Current.CancellationToken));

		Assert.True(File.Exists(Path.Combine(_artifacts.FullName, "zap.log")));
	}

	private static void SkipUnlessEnabled()
	{
		if (!string.Equals(Environment.GetEnvironmentVariable("UMBRELLA_RUN_TESTCONTAINERS"), "true", StringComparison.OrdinalIgnoreCase))
			Assert.Skip("Set UMBRELLA_RUN_TESTCONTAINERS=true to run this Docker-backed smoke test.");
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
		_ = site.MapGet("/", () => Results.Content("""<html><body><script src="/site.js"></script><a href="/private">Private</a></body></html>""", "text/html"));
		_ = site.MapGet("/site.js", () => Results.Content("console.log('site');", "text/javascript"));
		_ = site.MapGet("/private", () => Results.Content("Private", "text/html"));

		await site.StartAsync(TestContext.Current.CancellationToken);

		return site;
	}
}