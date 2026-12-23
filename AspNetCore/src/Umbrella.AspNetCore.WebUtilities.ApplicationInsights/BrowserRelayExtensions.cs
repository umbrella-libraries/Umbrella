using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Umbrella.ApplicationInsights.Browser;

namespace Umbrella.AspNetCore.WebUtilities.ApplicationInsights;

/// <summary>Registers a bounded browser-to-Azure Monitor relay. Register the host's TokenCredential separately.</summary>
public static class BrowserRelayExtensions
{
	/// <summary>Validates configuration immediately and registers the isolated ingestion client.</summary>
	public static IHttpClientBuilder AddUmbrellaApplicationInsightsRelay(this IServiceCollection services,
		string connectionString, Action<BrowserRelayOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		var options = new BrowserRelayOptions();
		configure?.Invoke(options);
		options.Validate();
		_ = services.AddSingleton(Destination.Parse(connectionString));
		_ = services.AddSingleton(options);
		_ = services.AddSingleton<ClientLimiter>();
		return services.AddHttpClient(nameof(BrowserRelayExtensions))
			.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
	}

	/// <summary>Maps only the telemetry endpoint. Configure trusted forwarded headers before routing.</summary>
	public static IEndpointConventionBuilder MapUmbrellaApplicationInsightsRelay(this IEndpointRouteBuilder endpoints,
		string pattern = "/" + BrowserAssets.RelayPath)
	{
		ArgumentNullException.ThrowIfNull(endpoints);
		_ = endpoints.ServiceProvider.GetRequiredService<TokenCredential>();
		return endpoints.MapMethods(pattern, ["POST", "OPTIONS"], ForwardAsync).AllowAnonymous();
	}

	private static bool AcceptOrigin(HttpContext context, BrowserRelayOptions options)
	{
		HttpRequest request = context.Request;
		StringValues origin = request.Headers.Origin;
		bool preflight = HttpMethods.IsOptions(request.Method);
		context.Response.Headers.Vary = "Origin";
		if (origin.Count == 0 || origin is ["null"])
			return !preflight && request.Headers["Sec-Fetch-Site"] is ["same-origin"];
		if (origin is not [string site])
			return false;

		if (string.Equals(site, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
			return !preflight && request.Headers["Sec-Fetch-Site"] is [] or ["same-origin"];

		if (!options.AllowedOrigins.Contains(site))
			return false;
		if (preflight)
		{
			if (request.Headers.AccessControlRequestMethod is not ["POST"] ||
				request.Headers.GetCommaSeparatedValues("Access-Control-Request-Headers")
					.Any(h => !string.Equals(h, "content-type", StringComparison.OrdinalIgnoreCase)))
			{
				return false;
			}

			context.Response.Headers.AccessControlAllowMethods = "POST";
			context.Response.Headers.AccessControlAllowHeaders = "Content-Type";
		}

		context.Response.Headers.AccessControlAllowOrigin = site;
		context.Response.Headers.AccessControlExposeHeaders = "Retry-After";
		return true;
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "TokenCredential providers have no common failure type. Convert provider failures to a retryable response.")]
	private static async Task<IResult> ForwardAsync(HttpContext context, BrowserRelayOptions options, Destination destination,
		TokenCredential credential, IHttpClientFactory factory, ClientLimiter limiter, CancellationToken cancellationToken)
	{
		HttpRequest request = context.Request;
		context.Response.Headers.CacheControl = "no-store";
		if (!AcceptOrigin(context, options))
			return Results.StatusCode(403);
		if (HttpMethods.IsOptions(request.Method))
			return Results.NoContent();

		using RateLimitLease lease = limiter.Acquire(context.Connection.RemoteIpAddress);
		if (!lease.IsAcquired)
		{
			context.Response.Headers.RetryAfter = "60";
			return Results.StatusCode(429);
		}

		if (request.Headers.ContentEncoding.Count > 0 || !request.HasJsonContentType())
			return Results.StatusCode(415);
		if (request.ContentLength > options.MaxBytes)
			return Results.StatusCode(413);

		using var buffer = new MemoryStream();
		byte[] chunk = new byte[8192];
		int read;
		while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
		{
			if (buffer.Length + read > options.MaxBytes)
				return Results.StatusCode(413);
			await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
		}

		string? payload;
		try
		{
			payload = EnvelopeFilter.Filter(buffer.ToArray(), destination.Key, options.MaxEvents);
		}
		catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
		{
			return Results.BadRequest();
		}

		if (payload is null)
			return Results.BadRequest();

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(options.Timeout);
		try
		{
			using var message = new HttpRequestMessage(HttpMethod.Post, destination.Endpoint)
			{
				Content = new StringContent(payload, Encoding.UTF8, "application/json")
			};
			AccessToken token = await credential.GetTokenAsync(new TokenRequestContext(["https://monitor.azure.com/.default"]), timeout.Token).ConfigureAwait(false);
			message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
			using HttpClient client = factory.CreateClient(nameof(BrowserRelayExtensions));
			using HttpResponseMessage response = await client.SendAsync(message, timeout.Token).ConfigureAwait(false);
			int status = (int)response.StatusCode;
			if (status is >= 300 and < 400)
				return Results.StatusCode(502);
			if (response.Headers.RetryAfter is { } retry)
				context.Response.Headers.RetryAfter = retry.ToString();
			return Results.Content(response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false) : "",
				"application/json", statusCode: status);
		}
		catch (Exception) when (!cancellationToken.IsCancellationRequested)
		{
			// Credential implementations may throw provider-specific exceptions. Never echo them to the browser.
			return Results.StatusCode(503);
		}
	}
}
