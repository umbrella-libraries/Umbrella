namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// Compares what the audits found with the exceptions the repository accepts.
/// </summary>
internal static class PackageAuditor
{
	public static PackageAuditResult Evaluate(EcosystemAudit nuGet, EcosystemAudit npm, PackageAuditPolicy policy, IReadOnlyCollection<string> unlistedNuGetProjects, IReadOnlyCollection<string> unlistedNpmProjects, VulnerabilitySeverity failOn, DateOnly today)
	{
		List<PackageVulnerability> unaccepted = [];
		List<PackageVulnerability> belowThreshold = [];
		List<AcceptedVulnerability> accepted = [];
		List<AcceptedVulnerability> expired = [];

		foreach (PackageVulnerability vulnerability in nuGet.Vulnerabilities.Concat(npm.Vulnerabilities)
			.OrderByDescending(x => x.Severity)
			.ThenBy(x => x.Package, StringComparer.OrdinalIgnoreCase)
			.ThenBy(x => x.Advisory, StringComparer.Ordinal))
		{
			VulnerabilityException[] matches = [.. policy.For(vulnerability.Ecosystem).Where(x => x.Matches(vulnerability)).OrderByDescending(x => x.ReviewBy)];

			if (matches.Length > 0 && matches[0].ReviewBy >= today)
				accepted.Add(new AcceptedVulnerability(vulnerability, matches[0]));
			else if (vulnerability.Severity < failOn)
				belowThreshold.Add(vulnerability);
			else if (matches.Length > 0)
				expired.Add(new AcceptedVulnerability(vulnerability, matches[0]));
			else
				unaccepted.Add(vulnerability);
		}

		return new PackageAuditResult(
			unaccepted,
			expired,
			accepted,
			belowThreshold,
			[.. GetUnused(PackageEcosystem.NuGet, nuGet, policy), .. GetUnused(PackageEcosystem.Npm, npm, policy)],
			[.. policy.Problems, .. nuGet.Problems, .. npm.Problems],
			unlistedNuGetProjects,
			unlistedNpmProjects);
	}

	// An audit that didn't check everything can't show that an exception is no longer needed.
	private static IEnumerable<UnusedException> GetUnused(PackageEcosystem ecosystem, EcosystemAudit audit, PackageAuditPolicy policy)
		=> audit.Problems.Count > 0
			? []
			: policy.For(ecosystem)
				.SelectMany(x => x.Advisories.Select(advisory => new UnusedException(ecosystem, x.Package, advisory)))
				.Where(x => !audit.Vulnerabilities.Any(y =>
					string.Equals(x.Package, y.Package, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Advisory, y.Advisory, StringComparison.OrdinalIgnoreCase)));
}
