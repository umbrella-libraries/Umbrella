---
name: umbrella-dotnet-generate-passive-security-scan-tests
description: 'Generate an OWASP ZAP passive security scan test for an ASP.NET Core or Blazor site served by Kestrel in a test host, using Umbrella.Testing.Security: choose the paths to scan and exclude, run ZAP in its pinned container image, review the first findings with the user, and gate on a baseline in which every accepted finding has a reason. Checks headers, cookies, the Content Security Policy, vulnerable script libraries and information leaks; sends no attacks. Use after umbrella-dotnet-scaffold-browser-test-host.'
---

# Generate Passive Security Scan Tests

## Purpose

Add one test that scans the site with OWASP ZAP's passive rules and fails when a change introduces a new finding. `Umbrella.Testing.Security` has the scanner and the baseline comparison; this skill adds the test, which only decides what to scan, and the site's reviewed baseline.

A passive scan reads responses. It never submits a form and sends no attacks, so it finds missing headers, weak cookies, gaps in the Content Security Policy, known vulnerable script libraries and leaked information. It doesn't find SQL injection, cross-site scripting or broken access control; say so in the test README, so a green run isn't taken for more than it is. `umbrella-dotnet-generate-active-security-scan-tests` adds a second test that attacks the site and finds the first two.

## Preflight

1. Read the repo's test README (for example `Test\README.md`) and known-issues backlog if they exist.
2. Find the factory that serves the site with Kestrel on a loopback port and exposes its address (`ServerAddress`). If there is none, run `umbrella-dotnet-scaffold-browser-test-host` first: ZAP needs a real port, so `TestServer` won't do. The scan uses no browser.
3. Search for an existing ZAP test or baseline and extend it rather than adding a second.
4. Check which `Host` names the site accepts. ZAP reaches it through a relay in the test process, as `umbrella-site.internal` (`ZapPassiveScanner.HostName`) and on another port, so a site with an `AllowedHosts` list, a canonical host redirect or a site chosen by host name must accept that name in the test host. Change the test host's configuration, not the app's.
5. Confirm external services are stubbed or inert as the repo has decided (`umbrella-dotnet-configure-integration-test-isolation`). ZAP requests every page and follows links, so each page's server-side calls run.
6. Docker must run on the machine that runs the tests: Docker Desktop, or Docker Engine on Linux. A remote Docker host, rootless Docker, Podman, or a build agent that is itself a container using the host's Docker, can't reach the site. On Linux a firewall such as ufw must let Docker's containers in. The scan says so at once when ZAP's container can't connect.
7. Turn off rate limiting in the test host. ZAP sends requests far faster than a visitor, and a rate limiter's answer isn't the page. More than one response in a thousand with status 429 or 503 fails the scan. A page whose expected status in the test is 429 or 503 isn't counted.

Never scan a deployed or shared environment. The scanner rejects any address that isn't a loopback one; don't work around that.

## Step 1 -- Reference the package

```xml
<PackageReference Include="Umbrella.Testing.Security" />
```

Add its `PackageVersion` centrally, at the version of the repo's other Umbrella packages. In the project file, include the baselines so they show in the IDE:

```xml
<None Include="Security\Baselines\**" />
```

## Step 2 -- Choose the paths

List what the scan should request and agree it with the user:

- every page type, from the seeded data or the app's routes rather than a hand-kept list, so a new page is scanned without anyone remembering to add it;
- API endpoints that answer `GET`, with parameters that return data;
- a missing page (expect 404), `robots.txt`, and any route other sites load scripts or fragments from.

Each path has the status it must answer with, and any other status fails the scan. That is deliberate: a scan of error pages finds little and looks like a good result.

Then choose what ZAP must not follow links to (`ExcludedPaths`, regular expressions matched against the whole path). Good candidates are images and fonts, which are most of what pages link to and have nothing for the rules to read, sign-out links, and paths a known issue makes fail. Give the reason for each in a comment. ZAP ignores the query string when it matches them, and an excluded page isn't checked even when it is one of the requests, so excluding `/search` leaves out `/search?query=blue` as well. Don't exclude a path because it has findings.

## Step 3 -- Write the test

```csharp
[Collection(SearchStubCollection.Name)]
public sealed class PassiveSecurityScanTests(IndyRecordsBrowserWebApplicationFactory factory)
{
	private static readonly string[] _excludedPaths =
	[
		"/account/sign-out",
		// Images and fonts have nothing for the rules to read.
		@".*\.(avif|gif|ico|jpe?g|png|svg|webp|woff2?)",
	];

	[IndyRecordsFact]
	public async Task Site_HasNoNewSecurityFindings()
	{
		CancellationToken cancellationToken = TestContext.Current.CancellationToken;
		string artifactDirectory = Path.Combine(AppContext.BaseDirectory, "visual-artifacts", "security");

		string[] pages = [.. GetPagePaths()];
		Assert.True(pages.Length > 20, $"Only {pages.Length} pages were found to scan.");

		ZapRequest[] requests =
		[
			.. pages.Select(x => new ZapRequest(x)),
			new("/no-such-page", 404),
			new("/robots.txt"),
			new("/api/albums?pageNumber=1&pageSize=10"),
		];

		ZapScanResult result = await ZapPassiveScanner.ScanAsync(factory.ServerAddress, requests, artifactDirectory, new() { ExcludedPaths = _excludedPaths }, cancellationToken);

		// Scripts and stylesheets are only scanned when the spider follows the pages' links to them.
		Assert.True(result.SpiderUrls > 50, $"ZAP's spider only found {result.SpiderUrls} URLs.");
		await SecurityFindingsBaseline.AssertNoNewFindingsAsync(result, "site", artifactDirectory, cancellationToken: cancellationToken);
	}
}
```

- Use the repo's Docker-gated attribute, not a plain `[Fact]`.
- Use the artifacts folder the pipeline already publishes, so ZAP's report comes with a failed build.
- Keep both minimums, a little below the real numbers. They fail the test when seeding or link following breaks, which would otherwise look like a clean scan.
- Put the test in a collection that doesn't run at the same time as tests that change the site's data.
- The baseline is `Baselines\site.json` beside the test's source file. Pass `baselineDirectory` when the build remaps source paths (`ContinuousIntegrationBuild` or `PathMap`), because the source file's own path is then not a real one.
- The timestamp rule (10096) is off by default, because it takes long decimals in stylesheets for dates. Turn off another rule through `DisabledRules` only when it can't give a stable or meaningful result on any site, never to hide a finding, and list 10096 again when you do.
- Raise `Timeout` (ten minutes by default) for a large site rather than scanning less of it.
- The scan also fails when more than one of ZAP's requests in a thousand got no answer from the site, because ZAP itself reports success however many did. Find out why the site stopped answering; don't work around it.

## Step 4 -- Review the first findings

The first run fails and writes `site.received.json` and ZAP's own `zap-report.html`, which explains each rule. Go through every finding with the user. For each, find the cause in the code and propose one of:

- **Fix it**, when the change is small and safe, such as a missing `X-Content-Type-Options` header. Ask before changing the app.
- **Log it** in the known-issues backlog and accept it with the entry's ID as its reason, when it is a real weakness to fix later.
- **Accept it** with the reason it isn't a weakness here, such as a cookie a script must read.

The reason must be true of this site and specific enough to check later. "Accepted" or "low risk" is not a reason, and the test fails on an empty one. **Never accept a finding, or widen an accepted one's paths, without the user's agreement.**

Say in the reason when a finding comes from the test host alone (plain HTTP, the Development environment, seeded data).

## Step 5 -- Approve the baseline

Write each agreed reason in the received file, copy it to `Security\Baselines\site.json`, and run the test again. A person reviews every later change to that file as source. Baselines are never written by the test.

- `paths` lists where a finding is accepted; `*` accepts it everywhere. A received file uses `*` for a finding on more than ten paths. Narrow it when the finding belongs to some pages only.
- `target` is what the rule found: a header, a cookie, a script tag or, for the Content Security Policy, the weakness. A second weakness from the same rule is therefore a new finding.
- A finding that no longer occurs doesn't fail the test. It is reported in the test output, and approving the received file removes it.

## Step 6 -- Prove it can fail

Remove one entry from the baseline, or remove a security header from the app, and confirm the test fails and names the finding. Then restore it and run the test again.

## Step 7 -- Document it

Add to the test README: what is scanned and excluded, how to run only this test, where the report and baseline are, how to approve a finding, and what the scan doesn't cover (attacks, access control, pages behind sign-in unless the test signs in, and HTTPS, HSTS and `Secure` cookies when the host serves plain HTTP).

ZAP's version comes with the package and its rules never update by themselves, so say too that updating `Umbrella.Testing.Security` can bring new findings to review.

## Rules

- Scan only the site under test on this machine.
- Never accept a finding without the user's agreement and a specific reason.
- Never turn off a rule, exclude a path or lower a minimum to get a green run.
- Never write or update a baseline from test code.
- Don't copy the scanner or the baseline comparison into the repo. If one is there from before the package, replace it and keep its baseline, whose format is the same.

## Validation

```powershell
dotnet build "<BrowserTestProject>"
dotnet test --project "<BrowserTestProject>" --no-build --filter-class "*.PassiveSecurityScanTests"
```

On the .NET 10 SDK, `dotnet test` runs Microsoft Testing Platform projects only when `global.json` contains `"test": { "runner": "Microsoft.Testing.Platform" }`. The first run pulls ZAP's image, about 1 GB. Expect a scan of 50 pages to take two or three minutes.

## Analyzer compatibility

Before finishing, read `.ai-shared\bundles\umbrella\analyzer-compatibility.md` and build the affected projects with their installed analyzers enabled. Treat diagnostics introduced by the generated or changed code as defects in this workflow.

## Output

Report:

- the test and baseline paths, and the package version;
- how many pages were requested, how many URLs the spider found, and what is excluded and why;
- every finding with the user's decision: fixed, logged (with its ID) or accepted (with its reason);
- the result of the break check;
- what the scan doesn't cover.
