using Umbrella.CodingStandards.Tools.PackageAudit;

namespace Umbrella.CodingStandards.Tools.Test;

/// <summary>
/// Runs the audit over a small repository on disk: real solution, policy and NuGet assets files, with <c>npm audit</c>'s
/// recorded output standing in for the npm registry, whose advisories change.
/// </summary>
public sealed class PackageAuditTest : IDisposable
{
	private const string YamlAdvisory = "GHSA-r5w3-c3gf-w53h";
	private const string NpmAdvisory = "GHSA-3ppc-4f35-3m26";

	private static readonly DateOnly _today = new(2026, 12, 23);

	private readonly string _root = Path.Combine(Path.GetTempPath(), "Umbrella.CodingStandards.Tools.Test", Guid.NewGuid().ToString("N"));

	private readonly List<string> _npmArguments = [];

	private string _npmOutput = NpmReport("high");
	private ProcessOutput? _restoreOutput;

	public PackageAuditTest()
	{
		_ = Directory.CreateDirectory(_root);
	}

	public void Dispose() => Directory.Delete(_root, recursive: true);

	[Theory]
	[InlineData("NU1901", "Low", false)]
	[InlineData("NU1902", "Moderate", false)]
	[InlineData("NU1903", "High", true)]
	[InlineData("NU1904", "Critical", true)]
	public async Task NuGetAVulnerablePackageFailsFromHighSeverity(string code, string severity, bool fails)
	{
		await WriteSolutionAsync(AssetsWith(Log(code)));

		PackageAuditResult result = await AuditAsync();

		Assert.Equal(!fails, result.Succeeded);
		PackageVulnerability found = Assert.Single(fails ? result.Unaccepted : result.BelowThreshold);
		Assert.Equal(("YamlDotNet", "18.1.0", YamlAdvisory, severity), (found.Package, found.AffectedVersion, found.Advisory, found.Severity.ToString()));
		Assert.Equal(["Example"], found.Projects);
	}

	[Fact]
	public async Task NuGetALowerThresholdFailsOnLowerSeverities()
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1902")));

		Assert.False((await AuditAsync(failOn: VulnerabilitySeverity.Moderate)).Succeeded);
	}

	[Fact]
	public async Task NuGetNoVulnerabilitiesPasses()
	{
		await WriteSolutionAsync(AssetsWith());

		PackageAuditResult result = await AuditAsync();

		Assert.True(result.Succeeded);
		Assert.Empty(result.BelowThreshold);
	}

	[Theory]
	[InlineData("YamlDotNet", YamlAdvisory, "2026-12-23", 1, 0, 0)]
	[InlineData("yamldotnet", "ghsa-r5w3-c3gf-w53h", "2027-06-30", 1, 0, 0)]
	[InlineData("YamlDotNet", YamlAdvisory, "2026-12-22", 0, 1, 0)]
	[InlineData("YamlDotNet", "GHSA-aaaa-bbbb-cccc", "2027-06-30", 0, 0, 1)]
	[InlineData("AnotherPackage", YamlAdvisory, "2027-06-30", 0, 0, 1)]
	public async Task NuGetAnExceptionAcceptsItsAdvisoryInItsPackageUntilTheReviewDate(string package, string advisory, string reviewBy, int accepted, int expired, int unaccepted)
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1903")));
		await WriteNuGetPolicyAsync(Exception(package, advisory, reviewBy));

		PackageAuditResult result = await AuditAsync();

		Assert.Equal((accepted, expired, unaccepted), (result.Accepted.Count, result.Expired.Count, result.Unaccepted.Count));
		Assert.Equal(accepted is 1, result.Succeeded);
	}

	[Fact]
	public async Task NuGetAnUpgradeExclusionAloneDoesNotAcceptAVulnerability()
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1903")));
		await WriteNuGetPolicyAsync("", exclusions: """{ "id": "YamlDotNet", "reason": "Held back." }""");

		Assert.Equal(YamlAdvisory, Assert.Single((await AuditAsync()).Unaccepted).Advisory);
	}

	[Theory]
	[InlineData("Example.Parent", true)]
	[InlineData("Example.Family.Child", true)]
	[InlineData("Example.Upgraded", false)]
	public async Task NuGetAnExceptionBlockedByAPackageIsOnlyValidWhileThatPackageIsExcluded(string blockedBy, bool valid)
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1903")));
		await WriteNuGetPolicyAsync(
			Exception("YamlDotNet", YamlAdvisory, "2027-06-30", blockedBy),
			exclusions: """{ "id": "Example.Parent", "reason": "Held back." }""",
			patterns: """{ "pattern": "Example.Family.*", "reason": "Held back." }""");

		PackageAuditResult result = await AuditAsync();

		Assert.Equal(valid, result.Succeeded);

		if (!valid)
			Assert.Contains("no longer excluded", Assert.Single(result.Problems), StringComparison.Ordinal);
	}

	[Fact]
	public async Task NuGetAnExceptionThatIsNoLongerNeededIsReportedWithoutFailing()
	{
		await WriteSolutionAsync(AssetsWith());
		await WriteNuGetPolicyAsync(Exception("YamlDotNet", YamlAdvisory, "2027-06-30"));

		PackageAuditResult result = await AuditAsync();

		Assert.True(result.Succeeded);
		Assert.Equal(new UnusedException(PackageEcosystem.NuGet, "YamlDotNet", YamlAdvisory), Assert.Single(result.Unused));
	}

	[Theory]
	[InlineData("""{ "package": "A", "advisories": ["GHSA-aaaa-bbbb-cccc"], "reviewBy": "2027-06-30" }""", "no reason")]
	[InlineData("""{ "package": "A", "advisories": ["GHSA-aaaa-bbbb-cccc"], "reason": "Because." }""", "no reviewBy date")]
	[InlineData("""{ "package": "A", "advisories": [], "reason": "Because.", "reviewBy": "2027-06-30" }""", "no advisories")]
	[InlineData("""{ "package": "A", "advisories": ["GHSA-aaaa-bbbb-cccc"], "reason": "Because.", "reviewBy": "soon" }""", "can't be read")]
	public async Task NuGetAnIncompleteExceptionFails(string exception, string problem)
	{
		await WriteSolutionAsync(AssetsWith());
		await WriteNuGetPolicyAsync(exception);

		Assert.Contains(problem, Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("""{ "enableAudit": "false", "auditLevel": "low", "auditMode": "all" }""", "[]", "doesn't audit")]
	[InlineData("null", "[]", "doesn't audit")]
	[InlineData("""{ "enableAudit": "true", "auditLevel": "low", "auditMode": "direct" }""", "[]", "NuGetAuditMode")]
	[InlineData("""{ "enableAudit": "true", "auditLevel": "critical", "auditMode": "all" }""", "[]", "NuGetAuditLevel")]
	[InlineData("""{ "enableAudit": "true", "auditLevel": "low", "auditMode": "all", "suppressedAdvisories": { "https://github.com/advisories/GHSA-r5w3-c3gf-w53h": null } }""", "[]", "NuGetAuditSuppress (GHSA-r5w3-c3gf-w53h)")]
	[InlineData("""{ "enableAudit": "true", "auditLevel": "low", "auditMode": "all" }""", """["NU1903"]""", "NoWarn")]
	public async Task NuGetAProjectThatHidesVulnerabilitiesFails(string audit, string noWarn, string problem)
	{
		await WriteSolutionAsync(AssetsWith([], audit, noWarn));

		Assert.Contains(problem, Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("NU1900")]
	[InlineData("NU1905")]
	public async Task NuGetAnAuditThatCouldNotReadItsSourcesFailsAndKeepsItsExceptions(string code)
	{
		await WriteSolutionAsync(AssetsWith($$"""{ "code": "{{code}}", "message": "No vulnerability data." }"""));
		await WriteNuGetPolicyAsync(Exception("YamlDotNet", YamlAdvisory, "2027-06-30"));

		PackageAuditResult result = await AuditAsync();

		Assert.Contains(code, Assert.Single(result.Problems), StringComparison.Ordinal);
		Assert.Empty(result.Unused);
	}

	[Fact]
	public async Task NuGetAProjectThatWasNotRestoredFails()
	{
		await WriteSolutionAsync(assets: null);

		Assert.Contains("hasn't been restored", Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("true", true)]
	[InlineData("enable", true)]
	[InlineData("default", true)]
	[InlineData("false", false)]
	[InlineData("disable", false)]
	public async Task NuGetEachValueNuGetAcceptsForTheAuditIsRead(string enableAudit, bool audited)
	{
		await WriteSolutionAsync(AssetsWith([], $$"""{ "enableAudit": "{{enableAudit}}", "auditLevel": "low", "auditMode": "all" }""", "[]"));

		Assert.Equal(audited, (await AuditAsync()).Succeeded);
	}

	[Theory]
	[InlineData("App.csproj : error NU1903: Warning As Error: Package 'YamlDotNet' 18.1.0 has a known high severity vulnerability", true)]
	[InlineData("App.csproj : error NU1903: Warning As Error: a\nApp.csproj : error NU1101: Unable to find package B.", false)]
	[InlineData("App.csproj : error NU1903: Warning As Error: a\nMSBUILD : error : Something else.", false)]
	[InlineData("App.csproj : error NU1900: Warning As Error: No vulnerability data.", false)]
	[InlineData("It stopped.", false)]
	public async Task NuGetARestoreThatFailedOnlyForVulnerabilitiesStillAppliesTheExceptions(string output, bool audited)
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1903").Replace("\"Warning\"", "\"Error\"", StringComparison.Ordinal)));
		await WriteNuGetPolicyAsync(Exception("YamlDotNet", YamlAdvisory, "2027-06-30"));
		_restoreOutput = new ProcessOutput(1, output, "");

		PackageAuditResult result = await AuditAsync(restore: true);

		Assert.Equal(audited, result.Succeeded);

		if (audited)
			_ = Assert.Single(result.Accepted);
		else
			Assert.Contains("the restore failed", Assert.Single(result.Problems), StringComparison.Ordinal);
	}

	[Fact]
	public async Task NuGetPackagesLeftOutByAFailedRestoreFail()
	{
		await WriteSolutionAsync(AssetsWith("""{ "code": "NU1101", "level": "Error", "libraryId": "Missing", "message": "Unable to find package Missing." }"""));

		Assert.Contains("NU1101", Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("<UseArtifactsOutput>true</UseArtifactsOutput>", "artifacts/obj/Example")]
	[InlineData("<MSBuildProjectExtensionsPath>$(MSBuildThisFileDirectory)elsewhere/</MSBuildProjectExtensionsPath>", "elsewhere")]
	public async Task NuGetTheAssetsAreReadFromWhereTheProjectPutsThem(string property, string folder)
	{
		await WriteSolutionAsync(assets: null);
		await WriteAsync("Directory.Build.props", $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");
		await WriteAsync($"{folder}/project.assets.json", AssetsWith(Log("NU1903")));

		PackageAuditResult result = await AuditAsync();

		Assert.Empty(result.Problems);
		_ = Assert.Single(result.Unaccepted);
	}

	[Theory]
	[InlineData("src/App.slnx")]
	[InlineData("src/App/App.csproj")]
	public async Task NuGetDotNetProjectsBelowARootWithoutASolutionFail(string path)
	{
		await WriteNpmProjectAsync("web");
		await WriteAsync(path, "");
		await WriteNuGetPolicyAsync(Exception("YamlDotNet", YamlAdvisory, "2027-06-30"));

		PackageAuditResult result = await AuditAsync();

		Assert.Contains(path, Assert.Single(result.Problems), StringComparison.Ordinal);
		Assert.Empty(result.Unused);
	}

	[Theory]
	[InlineData("nuget-upgrade-exclusions.json", """{ "vulnerabilityExceptions": null }""")]
	[InlineData("nuget-upgrade-exclusions.json", """{ "vulnerabilityExceptions": [null] }""")]
	[InlineData("nuget-upgrade-exclusions.json", """{ "vulnerabilityExceptions": [{ "package": "A", "advisories": null }] }""")]
	[InlineData("nuget-upgrade-exclusions.json", """{ "patterns": [{ "reason": "No pattern." }] }""")]
	[InlineData("umbrella-frontend.json", """{ "upgradePolicy": null }""")]
	[InlineData("umbrella-frontend.json", """{ "upgradePolicy": { "excludedPackages": null } }""")]
	[InlineData("umbrella-frontend.json", """{ "projects": [{}] }""")]
	public async Task APolicyFileWithMissingValuesFailsAndIsNamed(string file, string content)
	{
		await WriteSolutionAsync(AssetsWith());
		await WriteAsync(file, content);

		Assert.StartsWith($"{file} can't be read", Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);
	}

	[Fact]
	public async Task AProgramThatIsNotInstalledIsReportedAsAFailure()
	{
		ProcessOutput output = await ProcessRunners.RunAsync("umbrella-no-such-program", [], _root, TestContext.Current.CancellationToken);

		Assert.NotEqual(0, output.ExitCode);
		Assert.Contains("umbrella-no-such-program", output.StandardError, StringComparison.Ordinal);
	}

	[Fact]
	public async Task NpmEveryKindOfDependencyIsAudited()
	{
		await WriteNpmProjectAsync("web");

		_ = await AuditAsync();

		Assert.Equal(["--include=dev", "--include=optional", "--include=peer"], _npmArguments.Where(x => x.StartsWith("--include", StringComparison.Ordinal)));
	}

	[Theory]
	[InlineData("""{ "packages": { "": {}, "packages/a": {} } }""", true)]
	[InlineData("""{ "packages": { "": {} } }""", false)]
	public async Task NpmAWorkspaceMemberIsAuditedThroughTheLockFileThatIncludesIt(string lockFile, bool covered)
	{
		await WriteAsync("package.json", "{}");
		await WriteAsync("package-lock.json", lockFile);
		await WriteAsync("packages/a/package.json", "{}");
		await WriteNpmPolicyAsync(["packages/a"], "");

		PackageAuditResult result = await AuditAsync();

		if (covered)
		{
			Assert.Equal(["."], Assert.Single(result.Unaccepted).Projects);
			Assert.Empty(result.UnlistedNpmProjects);
		}
		else
		{
			Assert.Contains("set lockOwner", Assert.Single(result.Problems), StringComparison.Ordinal);
		}
	}

	[Fact]
	public async Task NpmALinkBackToAParentFolderIsNotFollowed()
	{
		await WriteNpmProjectAsync("web");
		string link = Path.Combine(_root, "web", "link");
		string target = Path.Combine(_root, "web");

		// A junction needs no privilege on Windows, unlike a symbolic link.
		if (OperatingSystem.IsWindows())
			Assert.Equal(0, (await ProcessRunners.RunAsync("cmd.exe", ["/d", "/c", "mklink", "/J", link, target], _root, TestContext.Current.CancellationToken)).ExitCode);
		else
			_ = Directory.CreateSymbolicLink(link, target);

		try
		{
			Assert.Equal(["web"], NpmAuditReader.FindProjects(_root));
		}
		finally
		{
			Directory.Delete(link);
		}
	}

	[Fact]
	public async Task NpmAVulnerablePackageFailsWithItsFix()
	{
		await WriteNpmProjectAsync("web");

		PackageVulnerability found = Assert.Single((await AuditAsync()).Unaccepted);

		Assert.Equal(("minimatch", "<=3.1.3", NpmAdvisory, "gulp 6.0.0, a breaking change"), (found.Package, found.AffectedVersion, found.Advisory, found.Fix));
		Assert.Equal(["web"], found.Projects);
	}

	[Fact]
	public async Task NpmAnExceptionInTheUpgradePolicyAcceptsItsAdvisory()
	{
		await WriteNpmProjectAsync("web");
		await WriteNpmPolicyAsync(["web"], Exception("minimatch", NpmAdvisory, "2027-06-30", "gulp"), """ "gulp" """);

		PackageAuditResult result = await AuditAsync();

		Assert.True(result.Succeeded);
		_ = Assert.Single(result.Accepted);
	}

	[Fact]
	public async Task NpmAnExceptionInTheNuGetPolicyDoesNotAcceptAnNpmAdvisory()
	{
		await WriteNpmProjectAsync("web");
		await WriteNuGetPolicyAsync(Exception("minimatch", NpmAdvisory, "2027-06-30"));

		_ = Assert.Single((await AuditAsync()).Unaccepted);
	}

	[Theory]
	[InlineData("")]
	[InlineData("""{ "message": "503 Service Unavailable", "error": { "code": "E503" } }""")]
	[InlineData("""{ "vulnerabilities": { "minimatch": { "via": [{ "severity": "high" }] } } }""")]
	public async Task NpmAnAuditThatFailedFails(string output)
	{
		await WriteNpmProjectAsync("web");
		_npmOutput = output;

		PackageAuditResult result = await AuditAsync();

		Assert.False(result.Succeeded);
		Assert.Contains("the audit of web failed", Assert.Single(result.Problems), StringComparison.Ordinal);
	}

	[Fact]
	public async Task NpmAnUnknownSeverityIsTreatedAsCritical()
	{
		await WriteNpmProjectAsync("web");
		_npmOutput = NpmReport("catastrophic");

		Assert.Equal(VulnerabilitySeverity.Critical, Assert.Single((await AuditAsync()).Unaccepted).Severity);
	}

	[Fact]
	public async Task NpmWithNoProjectsListedFindsThemButNotInstalledPackagesOrNestedWorktrees()
	{
		await WriteNpmProjectAsync("web");
		await WriteNpmProjectAsync("web/node_modules/dependency");
		await WriteNpmProjectAsync(".claude/worktrees/other/web");
		await WriteNpmProjectAsync("nested");
		await File.WriteAllTextAsync(Path.Combine(_root, "nested", ".git"), "gitdir: elsewhere", TestContext.Current.CancellationToken);

		Assert.Equal(["web"], NpmAuditReader.FindProjects(_root));
	}

	[Fact]
	public async Task NpmAProjectThePolicyDoesNotListIsReportedButNotAudited()
	{
		await WriteNpmProjectAsync("vendored");
		await WriteNpmProjectAsync("web");
		await WriteNpmPolicyAsync(["web"], "");

		PackageAuditResult result = await AuditAsync();

		Assert.Equal(["web"], Assert.Single(result.Unaccepted).Projects);
		Assert.Equal(["vendored"], result.UnlistedNpmProjects);
	}

	[Fact]
	public async Task NpmAListedProjectWithoutALockFileFails()
	{
		await WriteNpmPolicyAsync(["missing"], "");

		Assert.Contains("missing has no lock file", Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);
	}

	[Fact]
	public async Task ARepositoryWithNothingToAuditFails()
		=> Assert.Contains("nothing to audit", Assert.Single((await AuditAsync()).Problems), StringComparison.Ordinal);

	[Fact]
	public async Task TheReportLogsFailuresToAzurePipelinesAndNamesThePolicyFiles()
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1903")));

		string report = await ReportAsync(isAzurePipelines: true);

		Assert.Contains("##vso[task.logissue type=error]Not accepted: High NuGet YamlDotNet 18.1.0", report, StringComparison.Ordinal);
		Assert.Contains("nuget-upgrade-exclusions.json", report, StringComparison.Ordinal);
		Assert.DoesNotContain("##vso", await ReportAsync(isAzurePipelines: false), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("2027-01-22", true)]
	[InlineData("2027-01-23", false)]
	public async Task TheReportWarnsThirtyDaysBeforeAReviewIsDue(string reviewBy, bool warns)
	{
		await WriteSolutionAsync(AssetsWith(Log("NU1903")));
		await WriteNuGetPolicyAsync(Exception("YamlDotNet", YamlAdvisory, reviewBy));

		string report = await ReportAsync(isAzurePipelines: true);

		Assert.Equal(warns, report.Contains("type=warning]Review due soon: YamlDotNet", StringComparison.Ordinal));
		Assert.Contains("The package audit passed", report, StringComparison.Ordinal);
	}

	private async Task<string> ReportAsync(bool isAzurePipelines)
	{
		using var writer = new StringWriter();
		await PackageAuditReport.WriteAsync(await AuditAsync(), VulnerabilitySeverity.High, _today, isAzurePipelines, writer);

		return writer.ToString();
	}

	private Task<PackageAuditResult> AuditAsync(VulnerabilitySeverity failOn = VulnerabilitySeverity.High, bool restore = false)
		=> PackageAuditCommand.RunAsync(
			_root,
			solution: null,
			failOn,
			restore,
			_today,
			RunProcessAsync,
			TestContext.Current.CancellationToken);

	private Task<ProcessOutput> RunProcessAsync(string fileName, IReadOnlyCollection<string> arguments, string workingDirectory, CancellationToken cancellationToken)
	{
		if (fileName is "npm")
		{
			_npmArguments.AddRange(arguments);

			return Task.FromResult(new ProcessOutput(1, _npmOutput, ""));
		}

		return arguments.First() is "restore" && _restoreOutput is not null
			? Task.FromResult(_restoreOutput)
			: ProcessRunners.RunAsync(fileName, arguments, workingDirectory, cancellationToken);
	}

	private async Task WriteSolutionAsync(string? assets)
	{
		await WriteAsync("Example.slnx", """<Solution><Project Path="src/Example/Example.csproj" /></Solution>""");
		await WriteAsync("src/Example/Example.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");

		if (assets is not null)
			await WriteAsync("src/Example/obj/project.assets.json", assets);
	}

	private Task WriteNuGetPolicyAsync(string exceptions, string exclusions = "", string patterns = "")
		=> WriteAsync("nuget-upgrade-exclusions.json", $$"""{ "packages": [{{exclusions}}], "patterns": [{{patterns}}], "vulnerabilityExceptions": [{{exceptions}}] }""");

	private Task WriteNpmPolicyAsync(IReadOnlyCollection<string> projects, string exceptions, string excluded = "")
		=> WriteAsync("umbrella-frontend.json", $$"""{ "projects": [{{string.Join(",", projects.Select(x => $$"""{ "packagePath": "{{x}}" }"""))}}], "upgradePolicy": { "excludedPackages": [{{excluded}}], "vulnerabilityExceptions": [{{exceptions}}] } }""");

	private async Task WriteNpmProjectAsync(string path)
	{
		await WriteAsync($"{path}/package.json", "{}");
		await WriteAsync($"{path}/package-lock.json", "{}");
	}

	private async Task WriteAsync(string path, string content)
	{
		string fullPath = Path.Combine(_root, path);
		_ = Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
		await File.WriteAllTextAsync(fullPath, content, TestContext.Current.CancellationToken);
	}

	private static string Exception(string package, string advisory, string reviewBy, string? blockedBy = null)
		=> $$"""{ "package": "{{package}}", "advisories": ["{{advisory}}"], "reason": "Fixed only in a version that breaks the application.", "reviewBy": "{{reviewBy}}"{{(blockedBy is null ? "" : $", \"blockedBy\": \"{blockedBy}\"")}} }""";

	private static string AssetsWith(params string[] logs)
		=> AssetsWith(logs, """{ "enableAudit": "true", "auditLevel": "low", "auditMode": "all" }""", "[]");

	private static string AssetsWith(IReadOnlyCollection<string> logs, string audit, string noWarn) => $$"""
		{
		  "libraries": { "YamlDotNet/18.1.0": {}, "YamlDotNet.Other/2.0.0": {} },
		  "project": { "restore": { "restoreAuditProperties": {{audit}}, "warningProperties": { "noWarn": {{noWarn}} } } },
		  "logs": [{{string.Join(",", logs)}}]
		}
		""";

	private static string Log(string code)
		=> $$"""{ "code": "{{code}}", "level": "Warning", "libraryId": "YamlDotNet", "message": "Package 'YamlDotNet' 18.1.0 has a known vulnerability, https://github.com/advisories/{{YamlAdvisory}}" }""";

	private static string NpmReport(string severity) => $$"""
		{
		  "vulnerabilities": {
		    "gulp": { "via": ["minimatch"], "fixAvailable": true },
		    "minimatch": {
		      "via": [{ "url": "https://github.com/advisories/{{NpmAdvisory}}", "severity": "{{severity}}", "range": "<=3.1.3" }],
		      "fixAvailable": { "name": "gulp", "version": "6.0.0", "isSemVerMajor": true }
		    }
		  }
		}
		""";
}
