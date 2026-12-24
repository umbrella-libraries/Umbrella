namespace Umbrella.Testing.Security;

/// <summary>
/// Runs an OWASP ZAP active scan of a site under test on this machine, in ZAP's pinned Linux container image.
/// </summary>
/// <remarks>
/// <para>
/// An active scan attacks the site: ZAP requests the paths it is given, follows the links and submits the forms it finds,
/// and then repeats those requests with thousands of altered parameters, looking for SQL and command injection, cross-site
/// scripting, path traversal, open redirects and the like. Its passive rules are off; <see cref="ZapPassiveScanner"/> has
/// those.
/// </para>
/// <para>
/// The site's data must be disposable, and the external services it calls must be stubbed or inert, because the attacks
/// reach both. ZAP only attacks parameters it has seen, so give every request that takes parameters with a value for each.
/// It doesn't sign in, and it doesn't find broken access control.
/// </para>
/// <para>
/// The site is reached as <see cref="ZapPassiveScanner"/> reaches it, and the scan fails for the same reasons: a path that
/// answers with another status, too many requests without an answer or turned away by a rate limiter, or the time limit.
/// </para>
/// </remarks>
public static class ZapActiveScanner
{
	/// <summary>
	/// Attacks the site and returns what ZAP found.
	/// </summary>
	/// <param name="serverAddress">The loopback address the site under test listens on.</param>
	/// <param name="requests">The paths to request before the attack, with the status each must answer with.</param>
	/// <param name="artifactDirectory">
	/// The folder ZAP's log (<c>zap.log</c>) and its own reports (<c>zap-report.html</c>, <c>zap-report.json</c> and
	/// <c>zap-statistics.json</c>) are written to. The log is written whether or not the scan succeeds. Don't share the
	/// folder with a passive scan, which writes the same files.
	/// </param>
	/// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>What ZAP found, and how many attack requests it sent.</returns>
	/// <exception cref="ArgumentException">The address isn't a loopback address, or a request isn't a path on the site.</exception>
	/// <exception cref="InvalidOperationException">ZAP failed, a path answered with another status, or too many requests got no answer.</exception>
	/// <exception cref="TimeoutException">The scan didn't finish within <see cref="ZapActiveScanOptions.Timeout"/>.</exception>
	public static async Task<ZapScanResult> ScanAsync(
		Uri serverAddress,
		IReadOnlyCollection<ZapRequest> requests,
		string artifactDirectory,
		ZapActiveScanOptions? options = null,
		CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		ArgumentNullException.ThrowIfNull(requests);
		options ??= new ZapActiveScanOptions();

		return await ZapRunner.ScanAsync(serverAddress, x => ZapAutomationPlan.CreateActive(x, requests, options), artifactDirectory, options.Timeout, cancellationToken);
	}
}