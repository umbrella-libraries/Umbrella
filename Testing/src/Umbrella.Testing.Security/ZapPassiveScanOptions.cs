namespace Umbrella.Testing.Security;

/// <summary>
/// Options for <see cref="ZapPassiveScanner"/>.
/// </summary>
public sealed record ZapPassiveScanOptions
{
	/// <summary>
	/// ZAP's timestamp disclosure rule, which is off by default. It reports any ten digits that could be a date, such as
	/// the opacity <c>0.1803921569</c> in a stylesheet, so whether it finds anything can depend on whether the front-end
	/// build was minified.
	/// </summary>
	public const int TimestampDisclosureRule = 10096;

	/// <summary>
	/// Gets regular expressions for the paths ZAP must not follow links to, each matched against the whole path. ZAP
	/// ignores the query string, so a page can't be excluded with one query and scanned with another, and an excluded page
	/// isn't checked even when it is one of the requests. The default is none.
	/// </summary>
	public IReadOnlyCollection<string> ExcludedPaths { get; init; } = [];

	/// <summary>
	/// Gets the IDs of the passive rules to turn off. The default is <see cref="TimestampDisclosureRule"/>, which a list
	/// set here replaces.
	/// </summary>
	public IReadOnlyCollection<int> DisabledRules { get; init; } = [TimestampDisclosureRule];

	/// <summary>
	/// Gets how long the scan can take, including pulling ZAP's image the first time, before it fails. The default is ten
	/// minutes.
	/// </summary>
	public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}