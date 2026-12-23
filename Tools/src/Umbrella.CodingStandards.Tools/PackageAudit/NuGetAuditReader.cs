using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.VisualStudio.SolutionPersistence.Model;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// Reads the result of NuGet's own audit, which every restore writes to each project's <c>project.assets.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each project's audit settings are written there too, and are checked: a project that turns the audit off, leaves out
/// transitive packages or suppresses an advisory in MSBuild would otherwise look clean.
/// </para>
/// <para>
/// The messages can be localised, so only the warning codes, the package IDs and the advisories' URLs are read from them.
/// </para>
/// </remarks>
internal static partial class NuGetAuditReader
{
	private static readonly IReadOnlyCollection<string> _projectExtensions = [".csproj", ".fsproj", ".vbproj"];

	public static async Task<EcosystemAudit> ReadAsync(string solutionPath, bool restore, VulnerabilitySeverity failOn, ProcessRunner run, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		string solutionDirectory = Path.GetDirectoryName(solutionPath)!;

		if (restore)
		{
			// A restore with nothing to do repeats the last audit, so force a new one.
			ProcessOutput restored = await run("dotnet", ["restore", solutionPath, "--force"], solutionDirectory, cancellationToken);

			// When warnings are errors, a vulnerable package fails the restore, accepted or not. The audit is still written.
			if (restored.ExitCode is not 0 && !FailedOnlyForVulnerabilities(restored.StandardOutput + restored.StandardError))
				return new EcosystemAudit([], [$"NuGet: the restore failed, so the packages can't be audited.{Environment.NewLine}{restored.StandardOutput}{restored.StandardError}"]);
		}

		// Not "dotnet sln list", which writes in the console's code page, and so can lose characters of a path.
		if (SolutionSerializers.GetSerializerByMoniker(solutionPath) is not { } serializer)
			return new EcosystemAudit([], [$"NuGet: {Path.GetFileName(solutionPath)} isn't a .sln or .slnx file, so its projects can't be listed."]);

		SolutionModel solution;

		try
		{
			solution = await serializer.OpenAsync(solutionPath, cancellationToken);
		}
		catch (Exception exc) when (exc is SolutionException or XmlException)
		{
			return new EcosystemAudit([], [$"NuGet: the projects in {Path.GetFileName(solutionPath)} can't be listed: {exc.Message}"]);
		}

		string[] projects = [.. solution.SolutionProjects
			.Select(x => x.FilePath)
			.Where(IsProject)
			.Select(x => Path.GetFullPath(Path.Combine(solutionDirectory, x.Replace('\\', Path.DirectorySeparatorChar))))];

		List<string> problems = [];
		List<(string Project, PackageVulnerability Vulnerability)> found = [];
		List<(string Project, string[] ConfigPaths, string[] Sources)> restoredFrom = [];

		if (projects.Length is 0)
			problems.Add($"NuGet: {Path.GetFileName(solutionPath)} has no projects to audit.");

		// The assets file isn't always in obj: UseArtifactsOutput and MSBuildProjectExtensionsPath move it, so ask MSBuild.
		var located = new ProcessOutput[projects.Length];

		await Parallel.ForAsync(
			0,
			projects.Length,
			new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) },
			async (i, token) => located[i] = await run("dotnet", ["msbuild", projects[i], "-getProperty:ProjectAssetsFile", "-nologo"], solutionDirectory, token));

		foreach ((string project, ProcessOutput location) in projects.Zip(located))
		{
			string name = Path.GetFileNameWithoutExtension(project);
			string assetsPath = location.StandardOutput.Trim();

			if (location.ExitCode is not 0 || assetsPath.Length is 0)
			{
				problems.Add($"NuGet: {name} can't be read, so its packages weren't audited.{Environment.NewLine}{location.StandardOutput}{location.StandardError}".TrimEnd());

				continue;
			}

			assetsPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, assetsPath));

			if (!File.Exists(assetsPath))
			{
				problems.Add($"NuGet: {name} hasn't been restored, so its packages weren't audited ({assetsPath} doesn't exist).");

				continue;
			}

			using FileStream stream = File.OpenRead(assetsPath);
			using JsonDocument assets = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

			CheckSettings(name, assets.RootElement, failOn, problems);
			ReadLogs(name, assets.RootElement, found, problems);

			// Without packages there is nothing to audit, whatever the sources provide.
			if (HasPackages(assets.RootElement))
			{
				JsonElement? settings = Get(Get(assets.RootElement, "project"), "restore");

				restoredFrom.Add((name, GetStrings(settings, "configFilePaths"), GetPropertyNames(settings, "sources")));
			}
		}

		// Most projects of a solution share their sources, so ask each set once.
		foreach (var group in restoredFrom.GroupBy(x => string.Join('\n', [.. x.ConfigPaths, "", .. x.Sources]), StringComparer.Ordinal))
		{
			(_, string[] configPaths, string[] sources) = group.First();

			if (await NuGetVulnerabilitySources.FindProblemAsync(configPaths, sources, cancellationToken) is { } problem)
				problems.Add($"NuGet: {string.Join(", ", group.Select(x => x.Project))} couldn't be audited. {problem}");
		}

		return new EcosystemAudit(
			[.. found
				.GroupBy(x => (x.Vulnerability.Package, x.Vulnerability.AffectedVersion, x.Vulnerability.Advisory))
				.Select(x => x.First().Vulnerability with { Projects = [.. x.Select(y => y.Project).Distinct().Order(StringComparer.Ordinal)] })],
			problems)
		{
			Projects = projects
		};
	}

	public static bool IsProject(string path)
		=> _projectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

	private static bool FailedOnlyForVulnerabilities(string output)
	{
		string[] codes = [.. ErrorCode().Matches(output).Select(x => x.Groups["code"].Value)];

		return codes.Length > 0 && codes.All(x => ToSeverity(x) is not null);
	}

	private static void CheckSettings(string project, JsonElement assets, VulnerabilitySeverity failOn, List<string> problems)
	{
		JsonElement? restore = Get(Get(assets, "project"), "restore");
		JsonElement? audit = Get(restore, "restoreAuditProperties");

		// NuGet's own values for on. "default" is what it uses when the project sets nothing.
		if (GetString(audit, "enableAudit")?.ToLowerInvariant() is not ("true" or "enable" or "default"))
		{
			problems.Add($"NuGet: {project} doesn't audit its packages. Set NuGetAudit to true, in Directory.Build.props for every project.");

			return;
		}

		if (!string.Equals(GetString(audit, "auditMode"), "all", StringComparison.OrdinalIgnoreCase))
			problems.Add($"NuGet: {project} only audits the packages it references directly. Set NuGetAuditMode to all, in Directory.Build.props for every project.");

		if (Enum.TryParse(GetString(audit, "auditLevel"), ignoreCase: true, out VulnerabilitySeverity auditLevel) && auditLevel > failOn)
			problems.Add($"NuGet: {project} only audits for {ToText(auditLevel)} severity and above. Lower NuGetAuditLevel to {ToText(failOn)} or below.");

		if (Get(audit, "suppressedAdvisories") is { ValueKind: JsonValueKind.Object } suppressed && suppressed.EnumerateObject().Any())
			problems.Add($"NuGet: {project} suppresses advisories with NuGetAuditSuppress ({string.Join(", ", suppressed.EnumerateObject().Select(x => AdvisoryId.FromUrl(x.Name)))}). Move them to vulnerabilityExceptions in {PackageAuditPolicyReader.NuGetPolicyFileName}, with a reason and a review date.");

		if (HasSuppressedWarnings(Get(restore, "warningProperties")) || HasPackageWithSuppressedWarnings(Get(assets, "project")))
			problems.Add($"NuGet: {project} hides NuGet audit warnings (NU1900 to NU1905) with NoWarn. Remove it, and use vulnerabilityExceptions in {PackageAuditPolicyReader.NuGetPolicyFileName} instead.");
	}

	private static bool HasPackageWithSuppressedWarnings(JsonElement? project)
		=> Get(project, "frameworks") is { ValueKind: JsonValueKind.Object } frameworks
			&& frameworks.EnumerateObject()
				.Select(x => Get(x.Value, "dependencies"))
				.OfType<JsonElement>()
				.Where(x => x.ValueKind is JsonValueKind.Object)
				.SelectMany(x => x.EnumerateObject())
				.Any(x => HasSuppressedWarnings(x.Value));

	private static bool HasSuppressedWarnings(JsonElement? element)
		=> Get(element, "noWarn") is { ValueKind: JsonValueKind.Array } noWarn && noWarn.EnumerateArray().Any(x => IsAuditCode(x.GetString()));

	private static void ReadLogs(string project, JsonElement assets, List<(string, PackageVulnerability)> found, List<string> problems)
	{
		if (Get(assets, "logs") is not { ValueKind: JsonValueKind.Array } logs)
			return;

		foreach (JsonElement log in logs.EnumerateArray())
		{
			string? code = GetString(log, "code");

			string message = GetString(log, "message") ?? "";

			if (!IsAuditCode(code))
			{
				// A failed restore still writes what it resolved, without the packages it couldn't.
				if (string.Equals(GetString(log, "level"), "Error", StringComparison.OrdinalIgnoreCase))
					problems.Add($"NuGet: the last restore of {project} failed ({code}), so not all its packages were audited: {message}");

				continue;
			}

			VulnerabilitySeverity? severity = ToSeverity(code);

			if (severity is null)
			{
				// NU1900: a source's vulnerability data couldn't be read. NU1905: one of auditSources has none. NuGet doesn't
				// report that for package sources, which it uses when there are no audit sources: FindProblemAsync does.
				problems.Add($"NuGet: {project} couldn't be audited ({code}): {message}");

				continue;
			}

			string package = GetString(log, "libraryId") ?? "";
			string url = AdvisoryUrl().Match(message).Value;

			if (package.Length is 0 || url.Length is 0)
			{
				problems.Add($"NuGet: {project} has an audit warning that can't be read ({code}): {message}");

				continue;
			}

			foreach (string version in GetResolvedVersions(assets, package))
			{
				found.Add((project, new PackageVulnerability(PackageEcosystem.NuGet, package, version, severity.Value, AdvisoryId.FromUrl(url), url, null, [])));
			}
		}
	}

	private static IReadOnlyCollection<string> GetResolvedVersions(JsonElement assets, string package)
	{
		string[] versions = Get(assets, "libraries") is { ValueKind: JsonValueKind.Object } libraries
			? [.. libraries.EnumerateObject()
				.Where(x => x.Name.StartsWith(package + "/", StringComparison.OrdinalIgnoreCase))
				.Select(x => x.Name[(package.Length + 1)..])]
			: [];

		return versions.Length > 0 ? [string.Join(", ", versions)] : ["unknown version"];
	}

	private static VulnerabilitySeverity? ToSeverity(string? code) => code switch
	{
		"NU1901" => VulnerabilitySeverity.Low,
		"NU1902" => VulnerabilitySeverity.Moderate,
		"NU1903" => VulnerabilitySeverity.High,
		"NU1904" => VulnerabilitySeverity.Critical,
		_ => null
	};

	private static bool IsAuditCode(string? code)
		=> code is "NU1900" or "NU1901" or "NU1902" or "NU1903" or "NU1904" or "NU1905";

	private static JsonElement? Get(JsonElement? element, string name)
		=> element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out JsonElement property) ? property : null;

	private static string? GetString(JsonElement? element, string name)
		=> Get(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

	private static bool HasPackages(JsonElement assets)
		=> Get(assets, "libraries") is { ValueKind: JsonValueKind.Object } libraries
			&& libraries.EnumerateObject().Any(x => GetString(x.Value, "type") is not "project");

	private static string[] GetStrings(JsonElement? element, string name)
		=> Get(element, name) is { ValueKind: JsonValueKind.Array } values ? [.. values.EnumerateArray().Select(x => x.GetString()).OfType<string>()] : [];

	private static string[] GetPropertyNames(JsonElement? element, string name)
		=> Get(element, name) is { ValueKind: JsonValueKind.Object } value ? [.. value.EnumerateObject().Select(x => x.Name)] : [];

	private static string ToText(VulnerabilitySeverity severity) => severity.ToString().ToLowerInvariant();

	[GeneratedRegex(@"https?://\S+[^\s.,;)]", RegexOptions.CultureInvariant)]
	private static partial Regex AdvisoryUrl();

	// MSBuild's "origin : error CODE: text", which it doesn't localise. An error without a code matches with an empty one.
	[GeneratedRegex(@"(?:^|:)\s*error\s*(?<code>[A-Z]+[0-9]+)?\s*:", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
	private static partial Regex ErrorCode();
}
