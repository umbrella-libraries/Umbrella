using System.Text.RegularExpressions;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

internal static partial class AdvisoryId
{
	/// <summary>
	/// Gets the ID in an advisory's URL, such as <c>GHSA-r5w3-c3gf-w53h</c>, or the URL itself when it has none.
	/// </summary>
	public static string FromUrl(string url)
	{
		Match match = GitHubAdvisory().Match(url);

		return match.Success ? match.Value : url;
	}

	[GeneratedRegex("GHSA(-[0-9a-z]{4}){3}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex GitHubAdvisory();
}
