using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Umbrella.Testing.Security;

/// <summary>
/// Writes the ZAP Automation Framework plan for a passive scan.
/// </summary>
/// <remarks>
/// <para>
/// The spider and the wait for the passive scanner have no time limit of their own (<c>maxDuration: 0</c>). ZAP stops at
/// such a limit without a warning and reports only what it has checked so far, so a slow machine would pass a scan that
/// missed responses. <see cref="ZapPassiveScanOptions.Timeout"/> fails the scan instead.
/// </para>
/// <para>
/// It waits for the passive scanner twice, with a pause between, as a precaution. ZAP's code takes a response off its count
/// of those left just before it hands it to a scanner thread, so a single wait could end one response early. After the
/// pause the last response has reached its thread, which the second wait counts.
/// </para>
/// </remarks>
internal static class ZapAutomationPlan
{
	internal const string ReportDirectory = "/tmp";
	internal const string ReportName = "zap-report";

	// JSON strings are valid YAML, so every value from outside the plan is written as one.
	public static string Create(Uri siteAddress, IReadOnlyCollection<ZapRequest> requests, ZapPassiveScanOptions options)
	{
		string site = siteAddress.GetLeftPart(UriPartial.Authority);
		var plan = new StringBuilder();

		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			env:
			  contexts:
			    - name: site
			      urls: [{{Quote(site)}}]
			      includePaths: [{{Quote(Regex.Escape(site) + ".*")}}]
			      excludePaths: [{{string.Join(", ", options.ExcludedPaths.Select(x => Quote(Regex.Escape(site) + x)))}}]
			  parameters:
			    failOnError: true
			    failOnWarning: false
			    progressToStdout: true
			jobs:
			  - type: passiveScan-config
			    parameters:
			      maxAlertsPerRule: 0
			      scanOnlyInScope: true
			    rules: [{{string.Join(", ", options.DisabledRules.Select(x => $$"""{ id: {{x.ToString(CultureInfo.InvariantCulture)}}, threshold: "off" }"""))}}]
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

		_ = plan.Append(CultureInfo.InvariantCulture, $$"""
			  - type: spider
			    parameters:
			      context: site
			      url: {{Quote(site + "/")}}
			      maxDuration: 0
			      processForm: false
			      postForm: false
			      threadCount: 4
			  - type: passiveScan-wait
			    parameters:
			      maxDuration: 0
			  - type: delay
			    parameters:
			      time: "00:00:05"
			  - type: passiveScan-wait
			    parameters:
			      maxDuration: 0
			  - type: report
			    parameters:
			      template: traditional-json
			      reportDir: {{ReportDirectory}}
			      reportFile: {{ReportName}}.json
			  - type: report
			    parameters:
			      template: traditional-html
			      reportDir: {{ReportDirectory}}
			      reportFile: {{ReportName}}.html

			""");

		return plan.ToString();
	}

	// A "path" such as https://example.com/ or //example.com/ would otherwise send ZAP to another site.
	private static Uri GetRequestAddress(Uri siteAddress, ZapRequest request)
	{
		var address = new Uri(siteAddress, request.Path);

		return address.GetLeftPart(UriPartial.Authority) == siteAddress.GetLeftPart(UriPartial.Authority)
			? address
			: throw new ArgumentException($"{request.Path} isn't a path on the site under test.", nameof(request));
	}

	private static string Quote(string value) => JsonSerializer.Serialize(value);
}