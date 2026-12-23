using System.Net.Http;
using System.Text;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Umbrella.AspNetCore.WebUtilities.ApplicationInsights.Test;

public sealed class RelayTests
{
	private const string Endpoint = "https://uksouth-0.in.applicationinsights.azure.com/";
	private const string Connection = "InstrumentationKey=01234567-89ab-cdef-0123-456789abcdef;IngestionEndpoint=" + Endpoint;
	private const string Site = "https://portal.example.org";
	private const string Route = "/telemetry/v2/track";
	private const string Event = """{"time":"2026-01-01T00:00:00Z","data":{"baseType":"PageviewData","baseData":{"url":"/reset?code=secret","properties":{"refUri":"/a#secret"}}}}""";
	private const string Batch = "[" + Event + "]";

	[Theory]
	[InlineData(null)]
	[InlineData("  ")]
	[InlineData("invalid")]
	[InlineData(Connection + "path")]
	[InlineData(Connection + "?q=test")]
	[InlineData("InstrumentationKey=01234567-89ab-cdef-0123-456789abcdef;IngestionEndpoint=https://other.example.org")]
	public void RejectsInvalidConfiguration(string? value)
	{
		using var config = new ConfigurationManager { ["ApplicationInsights:ConnectionString"] = value };
		_ = Assert.Throws<InvalidOperationException>(() => BrowserRelayOptions.ResolveConnectionString(config));
	}

	[Fact]
	public void SectionOverridesEnvironmentUnlessBlank()
	{
		using var config = new ConfigurationManager { ["ApplicationInsights:ConnectionString"] = Connection, ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = "bad" };
		Assert.Equal(Connection, BrowserRelayOptions.ResolveConnectionString(config));
		config["ApplicationInsights:ConnectionString"] = " ";
		config["APPLICATIONINSIGHTS_CONNECTION_STRING"] = Connection;
		Assert.Equal(Connection, BrowserRelayOptions.ResolveConnectionString(config));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task EnforcesOriginsBeforeIngestion(bool allow)
	{
		using var upstream = new Upstream();
		await using var app = await StartAsync(upstream, options =>
		{
			if (allow)
				_ = options.AllowedOrigins.Add(Site);
		});
		using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
		client.DefaultRequestHeaders.Add("Origin", Site);
		using var preflight = new HttpRequestMessage(HttpMethod.Options, Route);
		preflight.Headers.Add("Access-Control-Request-Method", "POST");
		preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
		using var response = await client.SendAsync(preflight, TestContext.Current.CancellationToken);
		Assert.Equal(allow ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden, response.StatusCode);
		Assert.Equal(allow, response.Headers.Contains("Access-Control-Allow-Origin"));
		Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
		using var post = await PostAsync(client, Batch);
		Assert.Equal(allow ? HttpStatusCode.PartialContent : HttpStatusCode.Forbidden, post.StatusCode);
		if (allow)
		{
			Assert.Equal("partial", await post.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
			Assert.Equal(TimeSpan.FromSeconds(2), post.Headers.RetryAfter?.Delta);
		}

		client.DefaultRequestHeaders.Clear();
		client.DefaultRequestHeaders.Add("Origin", Site + ".invalid");
		using var denied = await PostAsync(client, Batch);
		Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
		Assert.Equal(allow ? 1 : 0, upstream.Calls);
	}

	[Fact]
	public async Task RejectsInvalidOversizedAndThrottledBatches()
	{
		using var upstream = new Upstream();
		await using var app = await StartAsync(upstream, options =>
		{
			options.MaxEvents = 1;
			options.MaxBytes = 512;
			options.RequestsPerMinute = 6;
		});
		using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
		client.DefaultRequestHeaders.Add("Origin", app.Urls.Single());
		foreach (string invalid in new[] { "{}", "[{}]", Batch.Replace("2026-01-01", "invalid", StringComparison.Ordinal), "[" + Event + "," + Event + "]" })
		{
			using var response = await PostAsync(client, invalid);
			Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
		}

		using var large = await PostAsync(client, new string('€', 200));
		Assert.Equal(413, (int)large.StatusCode);
		using var valid = await PostAsync(client, Batch);
		Assert.Equal(HttpStatusCode.PartialContent, valid.StatusCode);
		using var limited = await PostAsync(client, Batch);
		Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
		Assert.Equal(1, upstream.Calls);
	}

	[Theory]
	[InlineData(302, 502)]
	[InlineData(429, 429)]
	[InlineData(503, 503)]
	[InlineData(0, 503)]
	public async Task HandlesRedirectsThrottlingAndOutages(int upstreamCode, int expected)
	{
		using var upstream = new Upstream { Status = (HttpStatusCode)upstreamCode };
		await using var app = await StartAsync(upstream, static options => options.Timeout = TimeSpan.FromMilliseconds(300));
		using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
		client.DefaultRequestHeaders.Add("Origin", app.Urls.Single());
		using var response = await PostAsync(client, Batch);
		Assert.Equal(expected, (int)response.StatusCode);
		Assert.Equal(1, upstream.Calls);
	}

	private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string body)
	{
		using var content = new StringContent(body, Encoding.UTF8, "application/json");
		return await client.PostAsync(Route, content, TestContext.Current.CancellationToken);
	}

	private static async Task<WebApplication> StartAsync(Upstream upstream, Action<BrowserRelayOptions> configure)
	{
		var builder = WebApplication.CreateBuilder();
		_ = builder.Logging.ClearProviders();
		_ = builder.WebHost.UseUrls("http://127.0.0.1:0");
		_ = builder.Services.AddSingleton<TokenCredential>(new Credential());
		_ = builder.Services.AddUmbrellaApplicationInsightsRelay(Connection, configure).ConfigurePrimaryHttpMessageHandler(() => upstream);
		var app = builder.Build();
		_ = app.MapUmbrellaApplicationInsightsRelay();
		await app.StartAsync(TestContext.Current.CancellationToken);
		return app;
	}

	private sealed class Credential : TokenCredential
	{
		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
		{
			Assert.Equal("https://monitor.azure.com/.default", Assert.Single(requestContext.Scopes));
			return ValueTask.FromResult(new AccessToken("fake", DateTimeOffset.UtcNow.AddHours(1)));
		}
	}

	private sealed class Upstream : HttpMessageHandler
	{
		public int Calls { get; private set; }
		internal HttpStatusCode Status { get; init; } = HttpStatusCode.PartialContent;

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Assert.Equal(Endpoint + "v2.1/track", request.RequestUri?.AbsoluteUri);
			Assert.Equal("Bearer fake", request.Headers.Authorization?.ToString());
			Assert.False(request.Headers.Contains("Origin"));
			Assert.DoesNotContain("secret", await request.Content!.ReadAsStringAsync(cancellationToken), StringComparison.Ordinal);
			Calls++;
			if (Status == 0)
				await Task.Delay(Timeout.Infinite, cancellationToken);
			return new HttpResponseMessage(Status)
			{
				Content = new StringContent("partial"),
				Headers = { RetryAfter = new(TimeSpan.FromSeconds(2)) }
			};
		}
	}
}
