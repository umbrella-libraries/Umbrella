using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Umbrella.Testing.Security;

/// <summary>
/// Runs an OWASP ZAP passive scan of a site under test on this machine, in ZAP's pinned Linux container image.
/// </summary>
/// <remarks>
/// <para>
/// A passive scan only reads responses: ZAP requests the paths it is given, follows the links it finds and checks every
/// response against its passive rules (headers, cookies, the Content Security Policy, vulnerable script libraries,
/// information leaks). It never submits a form and sends no attacks.
/// </para>
/// <para>
/// Each path has the status it must answer with, and any other makes ZAP exit with a warning, which fails the scan: a scan
/// of error pages would find little and look like a good result.
/// </para>
/// <para>
/// The site must listen on a real port, so <c>TestServer</c> won't do. ZAP reaches it through Testcontainers' port
/// forwarding, as <see cref="HostName"/>, because a container can't reach the host's loopback address otherwise. A site
/// that checks the <c>Host</c> header must accept that name.
/// </para>
/// <para>
/// ZAP runs with <c>-silent</c>, so it makes no requests of its own, such as updating its rules: the pinned image decides
/// what is checked, and a new version of this package with a newer image can find more. By default ZAP stops reporting a
/// rule after five pages when it expects the finding everywhere, which would hide a second cookie or script behind a known
/// one, so that limit is off (<c>alert.systemicLimit</c>).
/// </para>
/// <para>
/// ZAP checks responses on one thread (<c>pscans.threads</c>), not its default of one for each processor. It
/// creates its list of findings without a lock when the first is raised (<c>ExtensionAlert.getTreeModel</c>, in 2.17.1),
/// so with more threads two lists can be created at once, and the findings already in the discarded one are missing from
/// the report. About one scan in fifteen of a small site lost a finding that way.
/// </para>
/// </remarks>
public static partial class ZapPassiveScanner
{
	/// <summary>The name ZAP reaches the site under test by.</summary>
	public const string HostName = "host.testcontainers.internal";

	private const string PlanPath = "/home/zap/scan/plan.yaml";

	/// <summary>Gets ZAP's image, pinned by tag and digest.</summary>
	public static string Image => "ghcr.io/zaproxy/zaproxy:2.17.1@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c";

	/// <summary>
	/// Scans the site and returns what ZAP found.
	/// </summary>
	/// <param name="serverAddress">The loopback address the site under test listens on.</param>
	/// <param name="requests">The paths to request, with the status each must answer with.</param>
	/// <param name="artifactDirectory">
	/// The folder ZAP's log (<c>zap.log</c>) and its own reports (<c>zap-report.html</c> and <c>zap-report.json</c>) are
	/// written to. The log is written whether or not the scan succeeds.
	/// </param>
	/// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>What ZAP found.</returns>
	/// <exception cref="ArgumentException">The address isn't a loopback address, or a request isn't a path on the site.</exception>
	/// <exception cref="InvalidOperationException">ZAP failed, or a path answered with another status.</exception>
	/// <exception cref="TimeoutException">The scan didn't finish within <see cref="ZapPassiveScanOptions.Timeout"/>.</exception>
	public static async Task<ZapScanResult> ScanAsync(
		Uri serverAddress,
		IReadOnlyCollection<ZapRequest> requests,
		string artifactDirectory,
		ZapPassiveScanOptions? options = null,
		CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		ArgumentNullException.ThrowIfNull(serverAddress);
		ArgumentNullException.ThrowIfNull(requests);
		ArgumentException.ThrowIfNullOrWhiteSpace(artifactDirectory);

		if (!serverAddress.IsLoopback)
			throw new ArgumentException($"{serverAddress} isn't a loopback address. Only a site under test on this machine can be scanned.", nameof(serverAddress));

		options ??= new ZapPassiveScanOptions();

		Uri siteAddress = new UriBuilder(serverAddress) { Host = HostName }.Uri;
		string plan = ZapAutomationPlan.Create(siteAddress, requests, options);

		_ = Directory.CreateDirectory(artifactDirectory);

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(options.Timeout);

		try
		{
			return await ScanAsync(serverAddress, plan, artifactDirectory, timeout.Token);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			throw new TimeoutException($"The ZAP scan didn't finish within {options.Timeout.TotalMinutes} minutes, so not every response was checked.", ex);
		}
	}

	private static async Task<ZapScanResult> ScanAsync(Uri serverAddress, string plan, string artifactDirectory, CancellationToken cancellationToken)
	{
		await TestcontainersSettings.ExposeHostPortsAsync((ushort)serverAddress.Port, cancellationToken);

		await using IContainer zap = new ContainerBuilder(Image)
			.WithName($"umbrella-zap-{Guid.NewGuid():N}")
			.WithResourceMapping(Encoding.UTF8.GetBytes(plan), FilePath.Of(PlanPath))
			.WithCommand("zap.sh", "-Xmx1g", "-cmd", "-silent", "-config", "alert.systemicLimit=0", "-config", "pscans.threads=1", "-autorun", PlanPath)
			.Build();

		await zap.StartAsync(cancellationToken);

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

		byte[] json = await CopyReportAsync(zap, "json", artifactDirectory, cancellationToken);
		_ = await CopyReportAsync(zap, "html", artifactDirectory, cancellationToken);

		return new ZapScanResult(ReadAlerts(json), ReadSpiderUrls(log));
	}

	private static async Task<byte[]> CopyReportAsync(IContainer zap, string extension, string artifactDirectory, CancellationToken cancellationToken)
	{
		string fileName = $"{ZapAutomationPlan.ReportName}.{extension}";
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

	[GeneratedRegex(@"Job spider found (\d+) URLs")]
	private static partial Regex SpiderUrlCount();

	private sealed record Report([property: JsonPropertyName("site"), JsonRequired] IReadOnlyCollection<Site> Sites);

	private sealed record Site([property: JsonPropertyName("alerts"), JsonRequired] IReadOnlyCollection<ZapAlert> Alerts);
}