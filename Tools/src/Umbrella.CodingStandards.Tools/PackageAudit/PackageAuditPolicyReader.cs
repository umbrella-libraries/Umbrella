using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// Reads the accepted vulnerabilities from the files the upgrade skills already use: <c>nuget-upgrade-exclusions.json</c>
/// for NuGet and <c>upgradePolicy</c> in <c>umbrella-frontend.json</c> for npm. Both files are optional.
/// </summary>
/// <remarks>
/// An upgrade exclusion on its own accepts nothing. It says a package is held back, not that its vulnerabilities are
/// understood, and a new advisory for a held-back package has to be seen. An exception can name the exclusion that
/// prevents its fix (<c>blockedBy</c>), and stops being valid when that exclusion is removed.
/// </remarks>
internal static class PackageAuditPolicyReader
{
	internal const string NuGetPolicyFileName = "nuget-upgrade-exclusions.json";
	internal const string NpmPolicyFileName = "umbrella-frontend.json";

	private static readonly JsonSerializerOptions _jsonOptions = new()
	{
		AllowTrailingCommas = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		RespectNullableAnnotations = true,
		RespectRequiredConstructorParameters = true
	};

	public static async Task<PackageAuditPolicy> ReadAsync(string rootDirectory, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		List<string> problems = [];

		NuGetPolicyFile nuGet = await ReadFileAsync<NuGetPolicyFile>(rootDirectory, NuGetPolicyFileName, problems, cancellationToken) ?? new();
		NpmPolicyFile npm = await ReadFileAsync<NpmPolicyFile>(rootDirectory, NpmPolicyFileName, problems, cancellationToken) ?? new();

		Validate(nuGet.VulnerabilityExceptions, NuGetPolicyFileName, x => IsExcludedFromNuGetUpgrades(nuGet, x), problems);
		Validate(npm.UpgradePolicy.VulnerabilityExceptions, NpmPolicyFileName, x => npm.UpgradePolicy.ExcludedPackages.Contains(x, StringComparer.OrdinalIgnoreCase), problems);

		return new PackageAuditPolicy(
			nuGet.VulnerabilityExceptions,
			npm.UpgradePolicy.VulnerabilityExceptions,
			npm.Projects is null ? null : [.. npm.Projects.Select(x => x.LockOwner ?? NpmAuditReader.FindLockOwner(rootDirectory, x.PackagePath)).Distinct(StringComparer.Ordinal)],
			problems);
	}

	private static async Task<T?> ReadFileAsync<T>(string rootDirectory, string fileName, List<string> problems, CancellationToken cancellationToken)
		where T : class
	{
		string path = Path.Combine(rootDirectory, fileName);

		if (!File.Exists(path))
			return null;

		try
		{
			string json = await File.ReadAllTextAsync(path, cancellationToken);
			using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

			// The serializer checks properties for null, but not the items of a list.
			return HasNullItem(document.RootElement)
				? throw new JsonException("A list contains null.")
				: document.RootElement.Deserialize<T>(_jsonOptions);
		}
		catch (JsonException exc)
		{
			problems.Add($"{fileName} can't be read: {exc.Message}");

			return null;
		}
	}

	private static bool HasNullItem(JsonElement element) => element.ValueKind switch
	{
		JsonValueKind.Array => element.EnumerateArray().Any(x => x.ValueKind is JsonValueKind.Null || HasNullItem(x)),
		JsonValueKind.Object => element.EnumerateObject().Any(x => HasNullItem(x.Value)),
		_ => false
	};

	private static void Validate(IReadOnlyCollection<VulnerabilityException> exceptions, string fileName, Func<string, bool> isExcludedFromUpgrades, List<string> problems)
	{
		foreach (VulnerabilityException exception in exceptions)
		{
			string name = $"{fileName}: the vulnerability exception for '{exception.Package}'";

			if (string.IsNullOrWhiteSpace(exception.Package))
				problems.Add($"{fileName}: a vulnerability exception has no package.");

			if (exception.Advisories.Count is 0 || exception.Advisories.Any(string.IsNullOrWhiteSpace))
				problems.Add($"{name} has no advisories. List each one it accepts, such as GHSA-xxxx-xxxx-xxxx.");

			if (string.IsNullOrWhiteSpace(exception.Reason))
				problems.Add($"{name} has no reason.");

			if (exception.ReviewBy is null)
				problems.Add($"{name} has no reviewBy date.");

			if (exception.BlockedBy is { } blockedBy && !isExcludedFromUpgrades(blockedBy))
				problems.Add($"{name} is blocked by '{blockedBy}', which is no longer excluded from upgrades. Upgrade it and remove the exception, or correct blockedBy.");
		}
	}

	private static bool IsExcludedFromNuGetUpgrades(NuGetPolicyFile policy, string package)
		=> policy.Packages.Any(x => string.Equals(x.Id, package, StringComparison.OrdinalIgnoreCase))
			|| policy.Patterns.Any(x => string.Equals(x.Pattern, package, StringComparison.OrdinalIgnoreCase) || IsWildcardMatch(package, x.Pattern));

	private static bool IsWildcardMatch(string value, string pattern)
		=> Regex.IsMatch(value, $"^{Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal)}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	private sealed record NuGetPolicyFile
	{
		[JsonPropertyName("packages")]
		public IReadOnlyCollection<ExcludedPackage> Packages { get; init; } = [];

		[JsonPropertyName("patterns")]
		public IReadOnlyCollection<ExcludedPattern> Patterns { get; init; } = [];

		[JsonPropertyName("vulnerabilityExceptions")]
		public IReadOnlyCollection<VulnerabilityException> VulnerabilityExceptions { get; init; } = [];
	}

	private sealed record ExcludedPackage([property: JsonPropertyName("id")] string Id);

	private sealed record ExcludedPattern([property: JsonPropertyName("pattern")] string Pattern);

	private sealed record NpmPolicyFile
	{
		[JsonPropertyName("projects")]
		public IReadOnlyCollection<NpmProject>? Projects { get; init; }

		[JsonPropertyName("upgradePolicy")]
		public NpmUpgradePolicy UpgradePolicy { get; init; } = new();
	}

	private sealed record NpmProject(
		[property: JsonPropertyName("packagePath")] string PackagePath,
		[property: JsonPropertyName("lockOwner")] string? LockOwner = null);

	private sealed record NpmUpgradePolicy
	{
		[JsonPropertyName("excludedPackages")]
		public IReadOnlyCollection<string> ExcludedPackages { get; init; } = [];

		[JsonPropertyName("vulnerabilityExceptions")]
		public IReadOnlyCollection<VulnerabilityException> VulnerabilityExceptions { get; init; } = [];
	}
}
