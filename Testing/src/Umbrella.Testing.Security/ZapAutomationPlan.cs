using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Umbrella.Testing.Security;

/// <summary>
/// Writes the ZAP Automation Framework plans for the scans.
/// </summary>
/// <remarks>
/// <para>
/// No job has a time limit of its own (<c>maxDuration: 0</c>, <c>maxScanDurationInMins: 0</c>). ZAP stops at such a limit
/// without a warning and reports only what it has checked so far, so a slow machine would pass a scan that missed
/// responses. The options' <c>Timeout</c> fails the scan instead.
/// </para>
/// <para>
/// A passive scan waits for the passive scanner twice, with a pause between, as a precaution. ZAP's code takes a response
/// off its count of those left just before it hands it to a scanner thread, so a single wait could end one response early.
/// After the pause the last response has reached its thread, which the second wait counts.
/// </para>
/// </remarks>
internal static class ZapAutomationPlan
{
	internal const string ReportDirectory = "/tmp";
	internal const string ReportName = "zap-report";
	internal const string StatisticsName = "zap-statistics";
	internal const string ResponsesStatistic = "stats.umbrella.responses";
	internal const string RateLimitedStatistic = "stats.umbrella.ratelimited";

	/// <summary>Writes the plan for a passive scan.</summary>
	public static string CreatePassive(Uri siteAddress, IReadOnlyCollection<ZapRequest> requests, ZapPassiveScanOptions options)
	{
		var plan = new StringBuilder();

		AppendEnvironment(plan, siteAddress, options.ExcludedPaths);
		AppendResponseCount(plan, siteAddress, requests);
		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			  - type: passiveScan-config
			    parameters:
			      maxAlertsPerRule: 0
			      scanOnlyInScope: true
			    rules: [{{DisableRules(options.DisabledRules)}}]

			""");
		AppendRequests(plan, siteAddress, requests, submitForms: false);
		_ = plan.Append("""
			  - type: passiveScan-wait
			    parameters:
			      maxDuration: 0
			  - type: delay
			    parameters:
			      time: "00:00:05"
			  - type: passiveScan-wait
			    parameters:
			      maxDuration: 0

			""");
		AppendReports(plan);

		return plan.ToString();
	}

	/// <summary>Writes the plan for an active scan.</summary>
	/// <remarks>
	/// <para>
	/// The first script makes ZAP create its list of findings before the scan does. ZAP creates it without a lock when the
	/// first is raised (see <see cref="ZapPassiveScanner"/>), so two attack threads could each create one and lose a finding.
	/// </para>
	/// <para>
	/// It also empties ZAP's list of antiforgery field names. Before each attack on a form with one of them, ZAP fetches a new
	/// token but goes on sending the old cookie, and ASP.NET Core rejects the pair. It accepts the recorded token and cookie
	/// any number of times. A passive scan keeps the list, which its rule for forms without a token needs.
	/// </para>
	/// </remarks>
	public static string CreateActive(Uri siteAddress, IReadOnlyCollection<ZapRequest> requests, ZapActiveScanOptions options)
	{
		var plan = new StringBuilder();

		AppendEnvironment(plan, siteAddress, options.ExcludedPaths);
		AppendResponseCount(plan, siteAddress, requests);
		_ = plan.Append("""
			  - type: script
			    parameters:
			      action: add
			      type: standalone
			      engine: "ECMAScript : Graal.js"
			      name: prepare
			      inline: |
			        const extensions = control.getExtensionLoader();
			        extensions.getExtension("ExtensionAlert").getTextAlertTree();
			        const antiforgery = extensions.getExtension("ExtensionAntiCSRF");
			        Java.from(antiforgery.getAntiCsrfTokenNames()).forEach(x => antiforgery.removeAntiCsrfTokenName(x));
			  - type: script
			    parameters:
			      action: run
			      type: standalone
			      name: prepare
			  - type: passiveScan-config
			    parameters:
			      disableAllRules: true
			  - type: activeScan-config
			    parameters:
			      maxAlertsPerRule: 0
			      maxRuleDurationInMins: 0
			      maxScanDurationInMins: 0
			      threadPerHost: 4

			""");
		AppendRequests(plan, siteAddress, requests, options.SubmitForms);
		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			  - type: activeScan
			    parameters:
			      context: site
			    policyDefinition:
			      defaultStrength: Medium
			      defaultThreshold: Medium
			      rules: [{{DisableRules(options.DisabledRules)}}]

			""");
		AppendReports(plan);

		return plan.ToString();
	}

	private static void AppendEnvironment(StringBuilder plan, Uri siteAddress, IReadOnlyCollection<string> excludedPaths)
	{
		string site = GetSite(siteAddress);

		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			env:
			  contexts:
			    - name: site
			      urls: [{{Quote(site)}}]
			      includePaths: [{{Quote(Regex.Escape(site) + ".*")}}]
			      excludePaths: [{{string.Join(", ", excludedPaths.Select(x => Quote(Regex.Escape(site) + x)))}}]
			  parameters:
			    failOnError: true
			    failOnWarning: false
			    progressToStdout: true
			jobs:

			""");
	}

	// ZAP counts a rate limiter's answer as a success. The script sees every response, and a page that is meant to answer with
	// one of these statuses isn't counted.
	private static void AppendResponseCount(StringBuilder plan, Uri siteAddress, IReadOnlyCollection<ZapRequest> requests)
	{
		string[] unavailable = [.. requests.Where(x => x.Status is 429 or 503).Select(x => GetRequestAddress(siteAddress, x).AbsolutePath).Distinct()];

		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			  - type: script
			    parameters:
			      action: add
			      type: httpsender
			      engine: "ECMAScript : Graal.js"
			      name: count-responses
			      inline: |
			        const Stats = Java.type("org.zaproxy.zap.utils.Stats");
			        const unavailable = {{JsonSerializer.Serialize(unavailable)}};
			        function sendingRequest(message, initiator, helper) {}
			        function responseReceived(message, initiator, helper) {
			          const status = message.getResponseHeader().getStatusCode();
			          Stats.incCounter("{{ResponsesStatistic}}");
			          if ((status === 429 || status === 503) && !unavailable.includes(message.getRequestHeader().getURI().getEscapedPath()))
			            Stats.incCounter("{{RateLimitedStatistic}}");
			        }
			  - type: script
			    parameters:
			      action: enable
			      type: httpsender
			      name: count-responses

			""");
	}

	private static void AppendRequests(StringBuilder plan, Uri siteAddress, IReadOnlyCollection<ZapRequest> requests, bool submitForms)
	{
		_ = plan.Append("""
			  - type: requestor
			    requests:

			""");

		foreach (ZapRequest request in requests)
		{
			_ = plan.Append(CultureInfo.InvariantCulture, $"""
				      - url: {Quote(GetRequestAddress(siteAddress, request).AbsoluteUri)}
				        responseCode: {request.Status}

				""");
		}

		// With more than one thread, the first pages are requested at the same time without a cookie, and each gets an antiforgery
		// cookie of its own. ZAP keeps only the last, and the site then rejects every attack on the other pages' forms.
		string submit = submitForms ? "true" : "false";
		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			  - type: spider
			    parameters:
			      context: site
			      url: {{Quote(GetSite(siteAddress) + "/")}}
			      maxDuration: 0
			      processForm: {{submit}}
			      postForm: {{submit}}
			      threadCount: {{(submitForms ? 1 : 4)}}

			""");
	}

	// Only the "plus" report has ZAP's statistics, and it would also have every request and response with a finding, which
	// is a lot on a large site. Only a person can confirm a finding, so this one has the statistics alone.
	private static void AppendReports(StringBuilder plan) => plan.Append(CultureInfo.InvariantCulture, $"""
		  - type: report
		    parameters:
		      template: traditional-json
		      reportDir: {ReportDirectory}
		      reportFile: {ReportName}.json
		  - type: report
		    parameters:
		      template: traditional-html
		      reportDir: {ReportDirectory}
		      reportFile: {ReportName}.html
		  - type: report
		    parameters:
		      template: traditional-json-plus
		      reportDir: {ReportDirectory}
		      reportFile: {StatisticsName}.json
		    confidences: [confirmed]

		""");

	// A "path" such as https://example.com/ or //example.com/ would otherwise send ZAP to another site.
	private static Uri GetRequestAddress(Uri siteAddress, ZapRequest request)
	{
		var address = new Uri(siteAddress, request.Path);

		return GetSite(address) == GetSite(siteAddress)
			? address
			: throw new ArgumentException($"{request.Path} isn't a path on the site under test.", nameof(request));
	}

	private static string GetSite(Uri address) => address.GetLeftPart(UriPartial.Authority);

	private static string DisableRules(IReadOnlyCollection<int> rules)
		=> string.Join(", ", rules.Select(x => $$"""{ id: {{x.ToString(CultureInfo.InvariantCulture)}}, threshold: "off" }"""));

	// JSON strings are valid YAML, so every value from outside the plan is written as one.
	private static string Quote(string value) => JsonSerializer.Serialize(value);
}