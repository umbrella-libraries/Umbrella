using System.Collections.Concurrent;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Umbrella.Testing.Security.Test;

public sealed class ZapActiveScannerTests : IDisposable
{
	private const string CrossSiteScriptingRule = "40012";

	private readonly DirectoryInfo _artifacts = Directory.CreateTempSubdirectory("umbrella-zap-");

	public void Dispose() => _artifacts.Delete(recursive: true);

	[Theory]
	[InlineData("https://example.com/")]
	[InlineData("http://192.168.0.10:5000/")]
	public async Task OnlyASiteOnThisMachineCanBeScanned(string address)
		=> _ = await Assert.ThrowsAsync<ArgumentException>(() => ZapActiveScanner.ScanAsync(new(address), [new("/")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

	[Fact]
	public async Task ScanAttacksParametersAndFormsAndSkipsExcludedPathsWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		var requested = new ConcurrentBag<string>();
		await using WebApplication site = await StartSiteAsync(requested);

		ZapScanResult result = await ZapActiveScanner.ScanAsync(new(site.Urls.Single()), [new("/"), new("/search?query=copper"), new("/no-such-page", 404)], _artifacts.FullName, new() { ExcludedPaths = ["/private"] }, TestContext.Current.CancellationToken);

		ZapAlert scripting = Assert.Single(result.Alerts, x => x.Rule == CrossSiteScriptingRule);
		Assert.Contains(scripting.Instances, x => x.Address.AbsolutePath == "/search" && x.Parameter == "query");
		Assert.Contains(scripting.Instances, x => x.Address.AbsolutePath == "/contact" && x.Parameter == "name");
		Assert.True(result.AttackRequests > 100, $"ZAP only sent {result.AttackRequests} attack requests.");
		Assert.DoesNotContain("/private", requested);
		Assert.All(["zap.log", "zap-report.json", "zap-report.html", "zap-statistics.json"], x => Assert.True(File.Exists(Path.Combine(_artifacts.FullName, x)), x));
	}

	[Fact]
	public async Task FormsAreLeftAloneWhenTurnedOffWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		var requested = new ConcurrentBag<string>();
		await using WebApplication site = await StartSiteAsync(requested);

		ZapScanResult result = await ZapActiveScanner.ScanAsync(new(site.Urls.Single()), [new("/")], _artifacts.FullName, new() { SubmitForms = false }, TestContext.Current.CancellationToken);

		Assert.DoesNotContain("/contact", requested);
		Assert.DoesNotContain(result.Alerts, x => x.Rule == CrossSiteScriptingRule);
	}

	// Every page sets its own antiforgery cookie unless the request has one, so pages requested at the same time get cookies
	// that don't belong together. ZAP also knows the second field name, and handles the tokens itself unless it is stopped,
	// which gets every attack rejected.
	[Theory]
	[InlineData("__RequestVerificationToken")]
	[InlineData("csrf_token")]
	public async Task FormsProtectedByAntiforgeryTokensAreAttackedWhenEnabled(string fieldName)
	{
		ZapTests.SkipUnlessEnabled();
		var posts = new ConcurrentBag<(string Path, int Status)>();
		await using WebApplication site = await StartProtectedSiteAsync(posts, fieldName);

		ZapScanResult result = await ZapActiveScanner.ScanAsync(new(site.Urls.Single()), [new("/")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken);

		ZapAlert scripting = Assert.Single(result.Alerts, x => x.Rule == CrossSiteScriptingRule);

		// About half the attacks change the token itself, and those must be rejected.
		Assert.All(["/signup/1", "/signup/2", "/signup/3", "/signup/4"], form =>
		{
			int accepted = posts.Count(x => x.Path == form && x.Status is StatusCodes.Status200OK);
			Assert.True(accepted > 100, $"Only {accepted} of {posts.Count(x => x.Path == form)} posts to {form} were accepted.");
			Assert.Contains(scripting.Instances, x => x.Address.AbsolutePath == form && x.Parameter == "name");
		});
	}

	// ZAP sends most requests over connections it opened before the limit was reached.
	[Fact]
	public async Task EveryRateLimitedResponseIsCountedWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		var posts = new ConcurrentBag<(string Path, int Status)>();
		int requests = 0;
		await using WebApplication site = await StartProtectedSiteAsync(posts, isLimited: () => Interlocked.Increment(ref requests) > 300);

		InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ZapActiveScanner.ScanAsync(new(site.Urls.Single()), [new("/")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

		Assert.StartsWith($"{requests - 300} of ZAP's", failure.Message, StringComparison.Ordinal);
	}

	// ZAP itself exits with a success here, having found nothing.
	[Theory]
	[InlineData(null, "got no answer from the site")]
	[InlineData(StatusCodes.Status429TooManyRequests, "were answered with status 429 or 503")]
	public async Task SiteThatStopsAnsweringFailsTheScanWhenEnabled(int? status, string expected)
	{
		ZapTests.SkipUnlessEnabled();
		var requested = new ConcurrentBag<string>();
		await using WebApplication site = await StartSiteAsync(requested, stopAfter: 100, status);

		InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ZapActiveScanner.ScanAsync(new(site.Urls.Single()), [new("/search?query=copper")], _artifacts.FullName, cancellationToken: TestContext.Current.CancellationToken));

		Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
	}

	private static async Task<WebApplication> StartSiteAsync(ConcurrentBag<string> requested, int stopAfter = int.MaxValue, int? statusAfter = null)
	{
		WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
		// Thousands of requests would fill the test output.
		_ = builder.Logging.ClearProviders();
		_ = builder.WebHost.UseUrls("http://127.0.0.1:0");
		WebApplication site = builder.Build();

		_ = site.Use(async (context, next) =>
		{
			requested.Add(context.Request.Path);

			if (requested.Count <= stopAfter)
				await next(context);
			else if (statusAfter is { } status)
				context.Response.StatusCode = status;
			else
				context.Abort();
		});
		_ = site.MapGet("/", () => Html("""<a href="/private?id=1">Private</a><form method="post" action="/contact"><input name="name" value="Ann"><input type="submit"></form>"""));
		_ = site.MapGet("/search", (string? query) => Html($"Results for {query}"));
		_ = site.MapPost("/contact", ([FromForm] string? name) => Html($"Thank you {name}")).DisableAntiforgery();
		_ = site.MapGet("/private", () => Html("Private"));

		await site.StartAsync(TestContext.Current.CancellationToken);

		return site;
	}

	private static async Task<WebApplication> StartProtectedSiteAsync(ConcurrentBag<(string Path, int Status)> posts, string fieldName = "__RequestVerificationToken", Func<bool>? isLimited = null)
	{
		WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
		_ = builder.Logging.ClearProviders();
		_ = builder.Services.AddAntiforgery(x => x.FormFieldName = fieldName);
		_ = builder.WebHost.UseUrls("http://127.0.0.1:0");
		WebApplication site = builder.Build();

		_ = site.Use(async (context, next) =>
		{
			if (isLimited?.Invoke() is true)
				context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
			else
				await next(context);

			if (HttpMethods.IsPost(context.Request.Method))
				posts.Add((context.Request.Path, context.Response.StatusCode));
		});
		_ = site.UseAntiforgery();
		_ = site.MapGet("/", () => Html("""<a href="/form/1">1</a> <a href="/form/2">2</a> <a href="/form/3">3</a> <a href="/form/4">4</a>"""));
		_ = site.MapGet("/form/{id:int}", async (int id, HttpContext context, IAntiforgery antiforgery) =>
		{
			AntiforgeryTokenSet tokens = antiforgery.GetAndStoreTokens(context);

			// Long enough for the other pages to be requested meanwhile.
			await Task.Delay(200, context.RequestAborted);

			return Html($"""<form method="post" action="/signup/{id}"><input type="hidden" name="{tokens.FormFieldName}" value="{tokens.RequestToken}"><input name="name" value="Ann"><input type="submit"></form>""");
		});
		_ = site.MapPost("/signup/{id:int}", (int id, [FromForm] string? name) => Html($"Thank you {name}"));

		await site.StartAsync(TestContext.Current.CancellationToken);

		return site;
	}

	private static IResult Html(string body) => Results.Content($"<html><body>{body}</body></html>", "text/html");
}