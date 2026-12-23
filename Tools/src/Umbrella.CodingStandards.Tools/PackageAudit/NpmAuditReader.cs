using System.Text.Json;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// Runs <c>npm audit</c> for each npm project from its lock file, so nothing needs to be installed first.
/// </summary>
internal static class NpmAuditReader
{
	// npm reads the first when a folder has both.
	private static readonly IReadOnlyCollection<string> _lockFiles = ["npm-shrinkwrap.json", "package-lock.json"];

	private static readonly IReadOnlyCollection<string> _dependencyProperties = ["dependencies", "devDependencies", "optionalDependencies", "peerDependencies"];

	/// <summary>
	/// Finds the npm projects of a repository that doesn't list them: every folder with a manifest and a lock file, and every
	/// other one whose manifest has dependencies that no lock file above it covers, such as a Yarn or pnpm project. Those
	/// can't be audited, so they fail the audit rather than being left out.
	/// </summary>
	public static IReadOnlyCollection<string> FindProjects(string rootDirectory)
		=> [.. RepositoryFolders.Enumerate(rootDirectory)
			.Where(x => File.Exists(Path.Combine(x, "package.json")))
			.Select(x => (Directory: x, Project: ToProjectPath(rootDirectory, x)))
			.Where(x => GetLockFile(x.Directory) is not null
				|| (HasDependencies(Path.Combine(x.Directory, "package.json")) && FindLockOwner(rootDirectory, x.Project) == x.Project))
			.Select(x => x.Project)
			.Order(StringComparer.Ordinal)];

	/// <summary>
	/// Returns the project whose lock file covers a listed one: itself, or the npm workspace root above it whose lock file
	/// includes it. A project that no lock file covers is returned as it is, and fails the audit.
	/// </summary>
	public static string FindLockOwner(string rootDirectory, string project)
	{
		string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(rootDirectory, project)));

		if (GetLockFile(directory) is not null)
			return project;

		string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));

		for (string? parent = directory; parent is not null && !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase);)
		{
			parent = Path.GetDirectoryName(parent);

			if (parent is not null && GetLockFile(parent) is { } lockFile && HasWorkspace(lockFile, ToProjectPath(parent, directory)))
				return ToProjectPath(rootDirectory, parent);
		}

		return project;
	}

	public static async Task<EcosystemAudit> ReadAsync(string rootDirectory, IReadOnlyCollection<string> projects, ProcessRunner run, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		List<string> problems = [];
		List<(string Project, PackageVulnerability Vulnerability)> found = [];

		foreach (string project in projects)
		{
			string directory = Path.GetFullPath(Path.Combine(rootDirectory, project));

			if (GetLockFile(directory) is null)
			{
				problems.Add($"npm: {project} has no npm lock file, so its packages can't be audited. If another folder's lock file covers it, set lockOwner to that folder in {PackageAuditPolicyReader.NpmPolicyFileName}. If it isn't one of the repository's own projects, list only those there.");

				continue;
			}

			// npm exits with an error both when it finds vulnerabilities and when the audit fails, so read what it wrote.
			// NODE_ENV and npm's own settings can leave out kinds of dependency, so ask for each kind. When npm is set to work
			// offline it doesn't ask the registry and reports no vulnerabilities, so turn that off.
			ProcessOutput output = await run("npm", ["audit", "--json", "--package-lock-only", "--include=dev", "--include=optional", "--include=peer", "--offline=false"], directory, cancellationToken);

			if (!TryRead(project, output.StandardOutput, found))
				problems.Add($"npm: the audit of {project} failed.{Environment.NewLine}{output.StandardOutput}{output.StandardError}".TrimEnd());
		}

		return new EcosystemAudit(
			[.. found
				.GroupBy(x => (x.Vulnerability.Package, x.Vulnerability.Advisory))
				.Select(x => x.First().Vulnerability with { Projects = [.. x.Select(y => y.Project).Distinct().Order(StringComparer.Ordinal)] })],
			problems);
	}

	private static bool TryRead(string project, string json, List<(string, PackageVulnerability)> found)
	{
		try
		{
			using var report = JsonDocument.Parse(json);

			if (report.RootElement.ValueKind is not JsonValueKind.Object || !report.RootElement.TryGetProperty("vulnerabilities", out JsonElement vulnerabilities))
				return false;

			List<(string, PackageVulnerability)> read = [];

			foreach (JsonProperty package in vulnerabilities.EnumerateObject())
			{
				string? fix = GetFix(package.Value);

				// A string in "via" is another vulnerable package that this one depends on, which has an entry of its own.
				foreach (JsonElement advisory in package.Value.GetProperty("via").EnumerateArray().Where(x => x.ValueKind is JsonValueKind.Object))
				{
					string url = advisory.GetProperty("url").GetString() ?? "";

					read.Add((project, new PackageVulnerability(
						PackageEcosystem.Npm,
						package.Name,
						advisory.GetProperty("range").GetString() ?? "",
						ToSeverity(advisory.GetProperty("severity").GetString()),
						AdvisoryId.FromUrl(url),
						url,
						fix,
						[])));
				}
			}

			found.AddRange(read);

			return true;
		}
		catch (Exception exc) when (exc is JsonException or KeyNotFoundException or InvalidOperationException)
		{
			return false;
		}
	}

	private static string? GetFix(JsonElement vulnerability)
		=> vulnerability.TryGetProperty("fixAvailable", out JsonElement fix)
			? fix.ValueKind switch
			{
				JsonValueKind.True => "npm audit fix",
				JsonValueKind.Object => $"{fix.GetProperty("name").GetString()} {fix.GetProperty("version").GetString()}{(fix.TryGetProperty("isSemVerMajor", out JsonElement major) && major.ValueKind is JsonValueKind.True ? ", a breaking change" : "")}",
				_ => "none available"
			}
			: null;

	// A severity npm adds later is treated as critical rather than ignored.
	private static VulnerabilitySeverity ToSeverity(string? severity) => severity switch
	{
		"info" or "low" => VulnerabilitySeverity.Low,
		"moderate" => VulnerabilitySeverity.Moderate,
		"high" => VulnerabilitySeverity.High,
		_ => VulnerabilitySeverity.Critical
	};

	// A manifest that can't be read might have some.
	private static bool HasDependencies(string manifest)
	{
		try
		{
			using var content = JsonDocument.Parse(File.ReadAllText(manifest));

			return content.RootElement.ValueKind is not JsonValueKind.Object
				|| _dependencyProperties.Any(x => content.RootElement.TryGetProperty(x, out JsonElement dependencies)
					&& dependencies.ValueKind is JsonValueKind.Object
					&& dependencies.EnumerateObject().Any());
		}
		catch (JsonException)
		{
			return true;
		}
	}

	private static bool HasWorkspace(string lockFile, string workspace)
	{
		try
		{
			using var content = JsonDocument.Parse(File.ReadAllText(lockFile));

			return content.RootElement.ValueKind is JsonValueKind.Object
				&& content.RootElement.TryGetProperty("packages", out JsonElement packages)
				&& packages.ValueKind is JsonValueKind.Object
				&& packages.TryGetProperty(workspace, out _);
		}
		catch (JsonException)
		{
			return false;
		}
	}

	private static string? GetLockFile(string directory)
		=> _lockFiles.Select(x => Path.Combine(directory, x)).FirstOrDefault(File.Exists);

	private static string ToProjectPath(string rootDirectory, string directory)
		=> Path.GetRelativePath(rootDirectory, directory).Replace('\\', '/');
}
