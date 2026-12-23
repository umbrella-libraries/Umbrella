namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// Writes the result for a person to read. In Azure Pipelines each failure is also logged as an error on the build, and
/// each thing to follow up as a warning.
/// </summary>
internal static class PackageAuditReport
{
	private const int ReviewSoonDays = 30;

	public static async Task WriteAsync(PackageAuditResult result, VulnerabilitySeverity failOn, DateOnly today, bool isAzurePipelines, TextWriter writer)
	{
		string threshold = failOn.ToString().ToLowerInvariant();

		await WriteSectionAsync("Not accepted", result.Unaccepted.Select(Describe), "error");
		await WriteSectionAsync("Accepted, but past the review date", result.Expired.Select(x => $"{Describe(x.Vulnerability)}{Environment.NewLine}      Review was due {x.Exception.ReviewBy:yyyy-MM-dd}: {x.Exception.Reason}"), "error");
		await WriteSectionAsync("Audit problems", result.Problems, "error");
		await WriteSectionAsync($"Below {threshold} severity, so not failing the audit", result.BelowThreshold.Select(Describe), null);
		await WriteSectionAsync("Accepted", result.Accepted.Select(x => $"{Describe(x.Vulnerability)}{Environment.NewLine}      Until {x.Exception.ReviewBy:yyyy-MM-dd}: {x.Exception.Reason}"), null);
		await WriteSectionAsync("Review due soon", result.Accepted.Where(x => x.Exception.ReviewBy <= today.AddDays(ReviewSoonDays)).Select(x => $"{x.Vulnerability.Package} {x.Vulnerability.Advisory}, by {x.Exception.ReviewBy:yyyy-MM-dd}"), "warning");
		await WriteSectionAsync("Exceptions no longer needed, to remove", result.Unused.Select(x => $"{x.Ecosystem} {x.Package} {x.Advisory}"), "warning");

		await WriteSectionAsync(".NET projects not audited, because the solution doesn't have them", result.UnlistedNuGetProjects, "warning");
		await WriteSectionAsync($"npm projects not audited, because {PackageAuditPolicyReader.NpmPolicyFileName} doesn't list them", result.UnlistedNpmProjects, null);

		await writer.WriteLineAsync(result.Succeeded
			? $"The package audit passed: no unaccepted vulnerabilities of {threshold} severity or above."
			: $"The package audit failed. Upgrade the packages, or, if that would break the application, accept each advisory in vulnerabilityExceptions with a reason and a review date: {PackageAuditPolicyReader.NuGetPolicyFileName} for NuGet, upgradePolicy in {PackageAuditPolicyReader.NpmPolicyFileName} for npm.");

		async Task WriteSectionAsync(string title, IEnumerable<string> lines, string? issueType)
		{
			string[] items = [.. lines];

			if (items.Length is 0)
				return;

			await writer.WriteLineAsync($"{title} ({items.Length}):");

			foreach (string item in items)
			{
				await writer.WriteLineAsync($"  - {item}");

				if (isAzurePipelines && issueType is not null)
					await writer.WriteLineAsync($"##vso[task.logissue type={issueType}]{title}: {item.Split('\n')[0].Trim()}");
			}

			await writer.WriteLineAsync();
		}
	}

	private static string Describe(PackageVulnerability vulnerability)
		=> $"{vulnerability.Severity} {vulnerability.Ecosystem} {vulnerability.Package} {vulnerability.AffectedVersion} {vulnerability.Url} in {string.Join(", ", vulnerability.Projects)}{(vulnerability.Fix is null ? "" : $" (fix: {vulnerability.Fix})")}";
}
