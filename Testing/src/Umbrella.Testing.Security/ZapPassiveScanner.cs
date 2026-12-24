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
/// The site must listen on a real port, so <c>TestServer</c> won't do. ZAP reaches it through a relay
/// in this process, as <see cref="HostName"/> and on another port, because a container can't always reach the host's
/// loopback address. A site that checks the <c>Host</c> header must accept that name. Docker must run on this machine.
/// </para>
/// <para>
/// The scan also fails when more than one of ZAP's requests in a thousand got no answer, or were turned
/// away by a rate limiter, which ZAP itself ignores.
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
public static class ZapPassiveScanner
{
	/// <summary>The name both scanners reach the site under test by.</summary>
	public const string HostName = ZapRunner.HostName;

	/// <summary>Gets ZAP's image, pinned by tag and digest.</summary>
	public static string Image => ZapRunner.Image;

	/// <summary>
	/// Scans the site and returns what ZAP found.
	/// </summary>
	/// <param name="serverAddress">The loopback address the site under test listens on.</param>
	/// <param name="requests">The paths to request, with the status each must answer with.</param>
	/// <param name="artifactDirectory">
	/// The folder ZAP's log (<c>zap.log</c>) and its own reports (<c>zap-report.html</c>, <c>zap-report.json</c> and
	/// <c>zap-statistics.json</c>) are written to. The log is written whether or not the scan succeeds.
	/// </param>
	/// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>What ZAP found.</returns>
	/// <exception cref="ArgumentException">The address isn't a loopback address, or a request isn't a path on the site.</exception>
	/// <exception cref="InvalidOperationException">ZAP failed, a path answered with another status, or too many requests got no answer.</exception>
	/// <exception cref="TimeoutException">The scan didn't finish within <see cref="ZapPassiveScanOptions.Timeout"/>.</exception>
	public static async Task<ZapScanResult> ScanAsync(
		Uri serverAddress,
		IReadOnlyCollection<ZapRequest> requests,
		string artifactDirectory,
		ZapPassiveScanOptions? options = null,
		CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		ArgumentNullException.ThrowIfNull(requests);
		options ??= new ZapPassiveScanOptions();

		return await ZapRunner.ScanAsync(serverAddress, x => ZapAutomationPlan.CreatePassive(x, requests, options), artifactDirectory, options.Timeout, cancellationToken);
	}
}