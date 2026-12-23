using System.CommandLine;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// The <c>audit-packages</c> command: fails when a NuGet or npm package has a known vulnerability the repository hasn't
/// accepted.
/// </summary>
internal static class PackageAuditCommand
{
	/// <param name="rootDirOption">The root command's option. Its value is <see langword="null"/> when it isn't given.</param>
	public static Command Create(Option<string> rootDirOption)
	{
		var solutionOption = new Option<string?>("--solution", "-s")
		{
			Description = "The solution whose projects are audited. Only needed when the root directory has more than one."
		};

		var failOnOption = new Option<VulnerabilitySeverity>("--fail-on")
		{
			Description = "The lowest severity that fails the audit.",
			DefaultValueFactory = _ => VulnerabilitySeverity.High
		};

		var noRestoreOption = new Option<bool>("--no-restore")
		{
			Description = "Use the audit from the last restore, such as one an earlier build step has just done, instead of restoring again."
		};

		var command = new Command("audit-packages", $"Fails when a NuGet or npm package has a known vulnerability that isn't accepted in {PackageAuditPolicyReader.NuGetPolicyFileName} or {PackageAuditPolicyReader.NpmPolicyFileName}.")
		{
			solutionOption,
			failOnOption,
			noRestoreOption
		};

		command.SetAction(async (parseResult, cancellationToken) =>
		{
			VulnerabilitySeverity failOn = parseResult.GetValue(failOnOption);
			var today = DateOnly.FromDateTime(DateTime.UtcNow);

			PackageAuditResult result = await RunAsync(
				Path.GetFullPath(parseResult.GetValue(rootDirOption) ?? Directory.GetCurrentDirectory()),
				parseResult.GetValue(solutionOption),
				failOn,
				restore: !parseResult.GetValue(noRestoreOption),
				today,
				ProcessRunners.RunAsync,
				cancellationToken);

			await PackageAuditReport.WriteAsync(result, failOn, today, string.Equals(Environment.GetEnvironmentVariable("TF_BUILD"), "true", StringComparison.OrdinalIgnoreCase), Console.Out);

			return result.Succeeded ? 0 : 1;
		});

		return command;
	}

	internal static async Task<PackageAuditResult> RunAsync(string rootDirectory, string? solution, VulnerabilitySeverity failOn, bool restore, DateOnly today, ProcessRunner run, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (!Directory.Exists(rootDirectory))
			throw new DirectoryNotFoundException($"The root directory '{rootDirectory}' doesn't exist.");

		PackageAuditPolicy policy = await PackageAuditPolicyReader.ReadAsync(rootDirectory, cancellationToken);
		IReadOnlyCollection<string> foundNpmProjects = NpmAuditReader.FindProjects(rootDirectory);
		IReadOnlyCollection<string> npmProjects = policy.NpmProjects ?? foundNpmProjects;

		string[] solutions = solution is not null
			? [Path.GetFullPath(Path.Combine(rootDirectory, solution))]
			: [.. RepositoryFolders.EnumerateFiles(rootDirectory).Where(IsSolution)];

		EcosystemAudit nuGet = solutions switch
		{
			[var path] when File.Exists(path) => await NuGetAuditReader.ReadAsync(path, restore, failOn, run, cancellationToken),
			[var path] => new EcosystemAudit([], [$"NuGet: the solution '{path}' doesn't exist."]),
			[] when FindDotNetFiles(rootDirectory) is { Count: > 0 } files => new EcosystemAudit([], [$"NuGet: '{rootDirectory}' has no solution, but there are .NET projects below it ({string.Join(", ", files.Take(5))}{(files.Count > 5 ? ", …" : "")}). Choose a solution that has them all with --solution."]),
			[] when npmProjects.Count > 0 => EcosystemAudit.Empty,
			[] => new EcosystemAudit([], [$"There is nothing to audit: '{rootDirectory}' has no solution and no npm project."]),
			_ => new EcosystemAudit([], [$"NuGet: there is more than one solution ({string.Join(", ", solutions.Select(Path.GetFileName))}). Choose one with --solution."])
		};

		EcosystemAudit npm = await NpmAuditReader.ReadAsync(rootDirectory, npmProjects, run, cancellationToken);

		string[] unlistedNuGetProjects = nuGet.Projects is null
			? []
			: [.. FindDotNetFiles(rootDirectory)
				.Where(NuGetAuditReader.IsProject)
				.Where(x => !nuGet.Projects.Contains(Path.GetFullPath(Path.Combine(rootDirectory, x)), StringComparer.OrdinalIgnoreCase))];

		return PackageAuditor.Evaluate(nuGet, npm, policy, unlistedNuGetProjects, [.. foundNpmProjects.Except(npmProjects, StringComparer.OrdinalIgnoreCase)], failOn, today);
	}

	// Solutions first, because they are what --solution takes.
	private static IReadOnlyList<string> FindDotNetFiles(string rootDirectory)
		=> [.. RepositoryFolders.Enumerate(rootDirectory)
			.SelectMany(RepositoryFolders.EnumerateFiles)
			.Where(x => IsSolution(x) || NuGetAuditReader.IsProject(x))
			.OrderByDescending(IsSolution)
			.ThenBy(x => x, StringComparer.Ordinal)
			.Select(x => Path.GetRelativePath(rootDirectory, x).Replace('\\', '/'))];

	private static bool IsSolution(string path) => Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";
}
