using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Umbrella.Testing.Security;

/// <summary>
/// Runs ZAP in its container with a plan, and reads what it found.
/// </summary>
/// <remarks>
/// ZAP reports success however many of its requests failed, so a scan that lost its connection to the site would look like
/// one that found nothing. The scan therefore fails when more than one request in a thousand failed. That leaves room for
/// the odd timeout in tens of thousands of attacks, and none for a missed page in a passive scan of a few hundred. The same
/// limit applies to responses from a rate limiter, which ZAP counts as answers although the site never saw the request.
/// </remarks>
internal static partial class ZapRunner
{
	// Not Testcontainers' own name for the host, which would have a second address when a test also exposes a port with it.
	internal const string HostName = "umbrella-site.internal";
	internal const string Image = "ghcr.io/zaproxy/zaproxy:2.17.1@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c";

	private const string PlanPath = "/home/zap/scan/plan.yaml";
	private const double MostFailedRequests = 0.001;

	/// <summary>Runs a scan.</summary>
	/// <param name="serverAddress">The loopback address the site under test listens on.</param>
	/// <param name="createPlan">Writes the plan, given the address ZAP reaches the site at.</param>
	/// <param name="artifactDirectory">The folder ZAP's log and reports are written to.</param>
	/// <param name="timeLimit">How long the scan can take.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>What ZAP found.</returns>
	public static async Task<ZapScanResult> ScanAsync(
		Uri serverAddress,
		Func<Uri, string> createPlan,
		string artifactDirectory,
		TimeSpan timeLimit,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(serverAddress);
		ArgumentException.ThrowIfNullOrWhiteSpace(artifactDirectory);

		if (!serverAddress.IsLoopback)
			throw new ArgumentException($"{serverAddress} isn't a loopback address. Only a site under test on this machine can be scanned.", nameof(serverAddress));

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(timeLimit);

		try
		{
			await using ZapSiteRelay relay = await ZapSiteRelay.StartAsync(serverAddress, timeout.Token);
			string plan = createPlan(new UriBuilder(serverAddress) { Host = HostName, Port = relay.Port }.Uri);
			_ = Directory.CreateDirectory(artifactDirectory);

			return await ScanAsync(relay, plan, artifactDirectory, timeout.Token);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			throw new TimeoutException($"The ZAP scan didn't finish within {timeLimit.TotalMinutes} minutes, so not every response was checked.", ex);
		}
	}

	internal static async Task<ZapScanResult> ScanAsync(ZapSiteRelay relay, string plan, string artifactDirectory, CancellationToken cancellationToken)
	{
		await using IContainer zap = new ContainerBuilder(Image)
			.WithName($"umbrella-zap-{Guid.NewGuid():N}")
			.WithExtraHost(HostName, relay.ContainerHostAddress)
			.WithResourceMapping(Encoding.UTF8.GetBytes(plan), FilePath.Of(PlanPath))
			.WithCommand("zap.sh", "-Xmx1g", "-cmd", "-silent", "-config", "alert.systemicLimit=0", "-config", "pscans.threads=1", "-autorun", PlanPath)
			.Build();

		await zap.StartAsync(cancellationToken);
		await CheckConnectionAsync(zap, relay.Port, cancellationToken);

		long exitCode;
		string log;

		try
		{
			exitCode = await zap.GetExitCodeAsync(cancellationToken);
		}
		finally
		{
			// Not the scan's token, so the log of a scan that timed out is still written.
			(string output, string errors) = await zap.GetLogsAsync(ct: CancellationToken.None);
			log = output + errors;
			await File.WriteAllTextAsync(Path.Combine(artifactDirectory, "zap.log"), log, CancellationToken.None);
		}

		// 0 is a clean run. 2 is a run with warnings, such as a path that answered with another status, and 1 an error.
		if (exitCode is not 0)
			throw new InvalidOperationException($"The ZAP scan failed with exit code {exitCode}:{Environment.NewLine}{log}");

		byte[] statistics = await CopyReportAsync(zap, ZapAutomationPlan.StatisticsName, "json", artifactDirectory, cancellationToken);
		byte[] report = await CopyReportAsync(zap, ZapAutomationPlan.ReportName, "json", artifactDirectory, cancellationToken);
		_ = await CopyReportAsync(zap, ZapAutomationPlan.ReportName, "html", artifactDirectory, cancellationToken);

		return new ZapScanResult(ReadAlerts(report), ReadSpiderUrls(log)) { AttackRequests = ReadAttackRequests(statistics) };
	}

	// Otherwise ZAP would wait for every request to time out, and its error wouldn't say why.
	private static async Task CheckConnectionAsync(IContainer zap, int port, CancellationToken cancellationToken)
	{
		ExecResult connection = await zap.ExecAsync(["timeout", "20", "bash", "-c", $"</dev/tcp/{HostName}/{port}"], cancellationToken);

		if (connection.ExitCode is not 0)
			throw new InvalidOperationException($"ZAP's container can't connect to port {port} on this machine, where the site is relayed to it. Docker must run on this machine, as Docker Desktop or Docker Engine, and a firewall must let its containers in. Rootless Docker and Podman aren't supported. {connection.Stderr}");
	}

	private static async Task<byte[]> CopyReportAsync(IContainer zap, string name, string extension, string artifactDirectory, CancellationToken cancellationToken)
	{
		string fileName = $"{name}.{extension}";
		byte[] report = await zap.ReadFileAsync($"{ZapAutomationPlan.ReportDirectory}/{fileName}", cancellationToken);
		await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, fileName), report, cancellationToken);

		return report;
	}

	internal static IReadOnlyCollection<ZapAlert> ReadAlerts(byte[] json)
	{
		Report report = JsonSerializer.Deserialize<Report>(json)
			?? throw new InvalidOperationException("ZAP wrote an empty report.");

		return [.. report.Sites.SelectMany(x => x.Alerts)];
	}

	internal static int ReadSpiderUrls(string log)
	{
		Match found = SpiderUrlCount().Match(log);

		return found.Success
			? int.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture)
			: throw new InvalidOperationException($"ZAP didn't say how many URLs its spider found:{Environment.NewLine}{log}");
	}

	/// <summary>Reads how many attack requests were sent, and checks that the site answered nearly all of ZAP's requests.</summary>
	internal static int ReadAttackRequests(byte[] json)
	{
		Dictionary<string, long> statistics = JsonSerializer.Deserialize<StatisticsReport>(json)?.Statistics
			?? throw new InvalidOperationException("ZAP wrote no statistics.");

		long sent = statistics.GetValueOrDefault("stats.network.send.success");
		long failed = statistics.GetValueOrDefault("stats.network.send.failure");
		long rateLimited = statistics.GetValueOrDefault(ZapAutomationPlan.RateLimitedStatistic);

		// ZAP turns off a script that fails, and carries on without it.
		if (statistics.GetValueOrDefault(ZapAutomationPlan.ResponsesStatistic) < sent)
			throw new InvalidOperationException($"Only {statistics.GetValueOrDefault(ZapAutomationPlan.ResponsesStatistic)} of ZAP's {sent} responses were checked for rate limiting. zap.log may say why the script that checks them stopped.");

		if (rateLimited > (sent + failed) * MostFailedRequests)
			throw new InvalidOperationException($"{rateLimited} of ZAP's {sent + failed} requests were answered with status 429 or 503, so the site wasn't fully scanned. Turn off rate limiting in the test host, or find out why the site is unavailable.");

		return failed <= (sent + failed) * MostFailedRequests
			? (int)statistics.GetValueOrDefault("stats.ascan.urls")
			: throw new InvalidOperationException($"{failed} of ZAP's {sent + failed} requests got no answer from the site, so it wasn't fully scanned. The site may have stopped, or be too slow to answer; zap.log has ZAP's side of it.");
	}

	[GeneratedRegex(@"Job spider found (\d+) URLs")]
	private static partial Regex SpiderUrlCount();

	private sealed record Report([property: JsonPropertyName("site"), JsonRequired] IReadOnlyCollection<Site> Sites);

	private sealed record Site([property: JsonPropertyName("alerts"), JsonRequired] IReadOnlyCollection<ZapAlert> Alerts);

	private sealed record StatisticsReport([property: JsonPropertyName("statistics"), JsonRequired] Dictionary<string, long> Statistics);
}