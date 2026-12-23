using System.Text.Json.Serialization;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

internal enum PackageEcosystem
{
	NuGet,
	Npm
}

internal enum VulnerabilitySeverity
{
	Low,
	Moderate,
	High,
	Critical
}

/// <summary>
/// A published advisory that applies to a package the repository resolves.
/// </summary>
/// <param name="Ecosystem">The package manager that resolved the package.</param>
/// <param name="Package">The package ID or name.</param>
/// <param name="AffectedVersion">The resolved version for NuGet, or the affected range for npm, which doesn't report the version.</param>
/// <param name="Severity">The advisory's severity.</param>
/// <param name="Advisory">The advisory's ID, such as <c>GHSA-r5w3-c3gf-w53h</c>, or its URL when it has no such ID.</param>
/// <param name="Url">The advisory's page.</param>
/// <param name="Fix">What npm offers as a fix. NuGet offers nothing.</param>
/// <param name="Projects">The projects that resolve the package.</param>
internal sealed record PackageVulnerability(
	PackageEcosystem Ecosystem,
	string Package,
	string AffectedVersion,
	VulnerabilitySeverity Severity,
	string Advisory,
	string Url,
	string? Fix,
	IReadOnlyCollection<string> Projects);

/// <summary>
/// What auditing one ecosystem found, and every reason its result can't be trusted. An audit with a problem fails: a
/// package that wasn't checked must not look like one with no vulnerabilities.
/// </summary>
internal sealed record EcosystemAudit(IReadOnlyCollection<PackageVulnerability> Vulnerabilities, IReadOnlyCollection<string> Problems)
{
	public static EcosystemAudit Empty { get; } = new([], []);

	/// <summary>
	/// The full paths of the projects the audit covers, or <see langword="null"/> when they couldn't be listed.
	/// </summary>
	public IReadOnlyCollection<string>? Projects { get; init; }
}

/// <summary>
/// An advisory, or several with the same reason, that the repository accepts in a package until a review date.
/// </summary>
internal sealed record VulnerabilityException
{
	[JsonPropertyName("package")]
	public string Package { get; init; } = "";

	[JsonPropertyName("advisories")]
	public IReadOnlyCollection<string> Advisories { get; init; } = [];

	[JsonPropertyName("reason")]
	public string Reason { get; init; } = "";

	[JsonPropertyName("reviewBy")]
	public DateOnly? ReviewBy { get; init; }

	/// <summary>
	/// The package held back by the ecosystem's upgrade exclusions that prevents the fix, if that is the reason.
	/// </summary>
	[JsonPropertyName("blockedBy")]
	public string? BlockedBy { get; init; }

	public bool Matches(PackageVulnerability vulnerability)
		=> string.Equals(Package, vulnerability.Package, StringComparison.OrdinalIgnoreCase)
			&& Advisories.Contains(vulnerability.Advisory, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The exceptions and npm projects read from the repository's upgrade policy files.
/// </summary>
internal sealed record PackageAuditPolicy(
	IReadOnlyCollection<VulnerabilityException> NuGetExceptions,
	IReadOnlyCollection<VulnerabilityException> NpmExceptions,
	IReadOnlyCollection<string>? NpmProjects,
	IReadOnlyCollection<string> Problems)
{
	public IReadOnlyCollection<VulnerabilityException> For(PackageEcosystem ecosystem)
		=> ecosystem is PackageEcosystem.NuGet ? NuGetExceptions : NpmExceptions;
}

internal sealed record AcceptedVulnerability(PackageVulnerability Vulnerability, VulnerabilityException Exception);

internal sealed record UnusedException(PackageEcosystem Ecosystem, string Package, string Advisory);

/// <summary>
/// The audit's result, sorted into what fails it and what is only reported.
/// </summary>
internal sealed record PackageAuditResult(
	IReadOnlyCollection<PackageVulnerability> Unaccepted,
	IReadOnlyCollection<AcceptedVulnerability> Expired,
	IReadOnlyCollection<AcceptedVulnerability> Accepted,
	IReadOnlyCollection<PackageVulnerability> BelowThreshold,
	IReadOnlyCollection<UnusedException> Unused,
	IReadOnlyCollection<string> Problems,
	IReadOnlyCollection<string> UnlistedNuGetProjects,
	IReadOnlyCollection<string> UnlistedNpmProjects)
{
	public bool Succeeded => Unaccepted.Count is 0 && Expired.Count is 0 && Problems.Count is 0;
}
