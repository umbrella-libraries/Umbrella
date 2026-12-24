---
name: umbrella-dotnet-generate-active-security-scan-tests
description: 'Generate an OWASP ZAP active security scan test, which attacks an ASP.NET Core or Blazor site served by Kestrel in a test host, using Umbrella.Testing.Security: confirm the attacks can only reach disposable data and stubbed services, give ZAP every parameter the site reads, review the first findings with the user and gate on a baseline of accepted ones. Looks for SQL and command injection, cross-site scripting, path traversal and open redirects. Use after umbrella-dotnet-generate-passive-security-scan-tests.'
---

# Generate Active Security Scan Tests

## Purpose

Add one test that attacks the site with OWASP ZAP's active rules and fails when an attack finds something new. ZAP requests the paths it is given, follows the links and submits the forms it finds, and then repeats those requests with thousands of altered parameters.

It finds injection, cross-site scripting, path traversal and open redirects in the parameters it has seen. It doesn't find broken access control, faults in the app's own logic, or anything behind sign-in. Say so in the test README.

`umbrella-dotnet-generate-passive-security-scan-tests` covers headers, cookies and the Content Security Policy, and this scan turns those rules off. Add the passive test first, and follow that skill for everything not covered here: the package reference, `Host` names, where Docker must run, the baseline's format, how to accept a finding, and its rules.

## Preflight: what the attacks can reach

An active scan writes. Before adding it, trace what a hostile request to each endpoint can reach, and stop if any of these isn't true:

1. The database, file storage and caches belong to the test run and are thrown away after it.
2. Every external service is stubbed or inert (`umbrella-dotnet-configure-integration-test-isolation`): email, payments, search indexes, CRM and marketing forms, telemetry. A form that ZAP submits hundreds of times must not send anything.
3. The scan can't change data that another test in the same process depends on. Give it its own host or run it last; if neither is possible, exclude the endpoints that write, or set `SubmitForms = false`, and record that they aren't covered.
4. Rate limiting is off in the test host. More than one response in a thousand with status 429 or 503 fails the scan. A page whose expected status in the test is 429 or 503 isn't counted.

Leave antiforgery validation on. The scanner sends each form's own token and cookie with every attack, which ASP.NET Core accepts, whatever the token field is called. About half the attacks on such a form still get a 400, because they change the token itself. A form with a token that can be used only once needs that check turned off in the test host.

Never attack a deployed or shared environment. The scanner rejects any address that isn't a loopback one; don't work around that.

## Step 1 -- List the parameters

ZAP only attacks parameters it has seen, so a parameter it never sees is never tested. Search the code for every value a request supplies, and give the scan a request that has each with a valid value:

- query parameters of controllers, minimal APIs, Razor pages and view components, including paging, filters and culture;
- values read straight from `Request.Query`, such as campaign parameters and return URLs;
- routes that other sites load scripts or fragments from.

Forms on the scanned pages need no request; ZAP finds them. It doesn't find endpoints that only a script calls with a JSON body, or parameters in the route itself. List those as not covered, and test their validation with integration tests.

Exclude static files, which take no parameters and are most of what the pages link to, and sign-out links. An exclusion matches the path without its query string, and an excluded page isn't attacked even when it is one of the requests: check each pattern against the list of parameters.

After the first run, count the requests to each path in the test host's log. A page that answered almost every attack with 400, 401, 403, 404 or a redirect wasn't tested. Find out why, or record it as not covered. ZAP counts any response as an answer, so `AttackRequests` doesn't show this.

## Step 2 -- Write the test

```csharp
[Collection(SearchStubCollection.Name)]
public sealed class ActiveSecurityScanTests(IndyRecordsBrowserWebApplicationFactory factory)
{
	private static readonly string[] _excludedPaths =
	[
		"/account/sign-out",
		// Static files take no parameters.
		@".*\.(avif|css|gif|ico|jpe?g|js|map|png|svg|wasm|webp|woff2?)",
	];

	[IndyRecordsFact]
	public async Task Site_WithstandsAttacks()
	{
		CancellationToken cancellationToken = TestContext.Current.CancellationToken;
		string artifactDirectory = Path.Combine(AppContext.BaseDirectory, "visual-artifacts", "security-active");

		// ZAP only attacks parameters it has seen, so each one the site reads has a value here.
		ZapRequest[] requests =
		[
			new("/"),
			new("/contact"),
			new("/albums?genre=jazz&pageNumber=1"),
			new("/search?query=blue"),
			new("/api/albums?pageNumber=1&pageSize=10&sort=title"),
			new("/account/sign-in?returnUrl=/albums"),
		];

		ZapScanResult result = await ZapActiveScanner.ScanAsync(factory.ServerAddress, requests, artifactDirectory, new() { ExcludedPaths = _excludedPaths }, cancellationToken);

		Assert.True(result.AttackRequests > 5_000, $"ZAP only sent {result.AttackRequests} attack requests.");
		await SecurityFindingsBaseline.AssertNoNewFindingsAsync(result, "attacks", artifactDirectory, cancellationToken: cancellationToken);
	}
}
```

- Give it its own artifacts folder and baseline name. Both scans write the same file names.
- Keep the minimum number of attack requests, a little below the real number. It fails the test when the parameters are no longer found, which would otherwise look like a clean scan.
- Three rules are off by default: DOM cross-site scripting (40026), which drives a browser and takes longer than all the others together, the user agent rule (10104), whose findings are informational, and the HTTP only site rule (10106), which reports the test host's plain HTTP. A list set in `DisabledRules` replaces them, so repeat them. Turn off another rule only when it can't apply to the site, never to hide a finding.
- Raise `Timeout` (thirty minutes by default) rather than scanning less.
- Don't add retries. The scan fails when the site stops answering, and that is worth finding out about.

## Step 3 -- Review the first findings

Reproduce every finding on the running test site before reporting it, because active rules guess from the response. Request the address in `zap-report.html` with its attack value and read the status, content type and body. Then tell the user which of these it is:

- **Real**: propose a fix, and an integration test that fails without it.
- **A different fault**: an attack value that causes an unhandled exception is often reported as something worse, such as a format string error. Log it as what it is.
- **False**: for example, cross-site scripting in a JSON response with `X-Content-Type-Options: nosniff`, which a browser doesn't run as a page. Say what makes it harmless, as the reason in the baseline.

Read the test host's error log too. Attacks that cause unhandled exceptions show faults that ZAP doesn't report.

**Never accept a finding without the user's agreement.**

## Step 4 -- Approve the baseline and prove the scan can fail

Approve `Security\Baselines\attacks.json` as the passive skill describes. Then temporarily write a query parameter into a page without encoding it, confirm the test fails with a cross-site scripting finding for that parameter, and restore it.

## Step 5 -- Decide when it runs

Time the scan on a build agent as well as locally, and agree with the user whether it runs in every build or on a schedule. A site of 80 paths takes about four minutes on a developer's machine.

## Step 6 -- Document it

Add to the test README: what is attacked, what isn't and why, how to run only this test, where the report is, and that the scan must never be pointed at a deployed site.

## Validation

```powershell
dotnet build "<BrowserTestProject>"
dotnet test --project "<BrowserTestProject>" --no-build --filter-class "*.ActiveSecurityScanTests"
```

## Analyzer compatibility

Before finishing, read `.ai-shared\bundles\umbrella\analyzer-compatibility.md` and build the affected projects with their installed analyzers enabled. Treat diagnostics introduced by the generated or changed code as defects in this workflow.

## Output

Report:

- the test and baseline paths, and the package version;
- what the attacks can write to, and why that is safe;
- the parameters attacked, how many attack requests were sent, how long it took, and what is excluded or not covered;
- every finding, how it was reproduced, and the user's decision;
- errors in the host's log that ZAP didn't report;
- the result of the break check.
