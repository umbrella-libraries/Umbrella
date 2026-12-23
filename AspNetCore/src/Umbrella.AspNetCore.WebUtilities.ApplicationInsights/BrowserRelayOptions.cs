using System.Data.Common;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace Umbrella.AspNetCore.WebUtilities.ApplicationInsights;

/// <summary>Server-owned destination and limits for anonymous browser telemetry.</summary>
public sealed class BrowserRelayOptions
{
	/// <summary>Maximum uncompressed request size, including streamed requests.</summary>
	public int MaxBytes { get; set; } = 128 * 1024;

	/// <summary>Maximum envelope count per POST.</summary>
	public int MaxEvents { get; set; } = 100;

	/// <summary>Fixed-window allowance per remote address.</summary>
	public int RequestsPerMinute { get; set; } = 120;

	/// <summary>Combined credential and ingestion timeout.</summary>
	public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(8);

	/// <summary>Exact HTTPS origins, without a trailing slash. Empty allows only same-origin traffic.</summary>
	public ISet<string> AllowedOrigins { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	internal void Validate()
	{
		if (MaxBytes <= 0 || MaxEvents <= 0 || RequestsPerMinute <= 0 || Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromMinutes(5))
			throw new InvalidOperationException("Invalid browser telemetry limits.");

		foreach (string origin in AllowedOrigins)
		{
			if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
				uri.UserInfo.Length != 0 || origin.Contains('*', StringComparison.Ordinal) ||
				!string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("Browser telemetry requires exact HTTPS origins.");
			}
		}
	}

	/// <summary>Resolves and validates the server connection string before starting the host.</summary>
	public static string ResolveConnectionString(IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);
		string? value = configuration["ApplicationInsights:ConnectionString"];
		if (string.IsNullOrWhiteSpace(value))
			value = configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
		if (string.IsNullOrWhiteSpace(value))
			throw new InvalidOperationException("Configure ApplicationInsights:ConnectionString or APPLICATIONINSIGHTS_CONNECTION_STRING for browser telemetry.");
		_ = Destination.Parse(value);
		return value;
	}
}

internal sealed record Destination(string Key, Uri Endpoint)
{
	internal static Destination Parse(string connectionString)
	{
		DbConnectionStringBuilder settings;
		try
		{
			settings = new() { ConnectionString = connectionString };
		}
		catch (ArgumentException)
		{
			throw new InvalidOperationException("Invalid Application Insights connection string.");
		}

		if (!settings.TryGetValue("InstrumentationKey", out object? value) || !Guid.TryParseExact(value as string, "D", out Guid key) ||
			key == Guid.Empty || !settings.TryGetValue("IngestionEndpoint", out object? host) ||
			!Uri.TryCreate(host as string, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme != Uri.UriSchemeHttps ||
			!endpoint.IsDefaultPort || endpoint.UserInfo.Length != 0 || endpoint.PathAndQuery != "/" || endpoint.Fragment.Length != 0 ||
			!endpoint.IdnHost.EndsWith(".in.applicationinsights.azure.com", StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("Application Insights requires a valid InstrumentationKey and regional HTTPS IngestionEndpoint.");
		}

		return new(key.ToString("D"), new Uri(endpoint, "/v2.1/track"));
	}
}

internal sealed class ClientLimiter(BrowserRelayOptions options) : IDisposable
{
	private readonly PartitionedRateLimiter<IPAddress> _limiter = PartitionedRateLimiter.Create<IPAddress, IPAddress>(
		ip => RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
		{
			PermitLimit = options.RequestsPerMinute,
			Window = TimeSpan.FromMinutes(1)
		}));

	internal RateLimitLease Acquire(IPAddress? address) => _limiter.AttemptAcquire(address ?? IPAddress.None);

	public void Dispose() => _limiter.Dispose();
}
