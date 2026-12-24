namespace Umbrella.Testing.Security;

/// <summary>
/// Options for <see cref="ZapActiveScanner"/>.
/// </summary>
public sealed record ZapActiveScanOptions
{
	/// <summary>
	/// ZAP's DOM cross-site scripting rule, which is off by default. It loads every page in a browser again and again, which
	/// takes far longer than all the other rules together.
	/// </summary>
	public const int DomCrossSiteScriptingRule = 40026;

	/// <summary>
	/// ZAP's user agent rule, which is off by default. It only compares pages requested as different browsers, and its
	/// findings are informational.
	/// </summary>
	public const int UserAgentRule = 10104;

	/// <summary>
	/// ZAP's HTTP only site rule, which is off by default. It reports a site served over plain HTTP, as a site under
	/// test usually is.
	/// </summary>
	public const int HttpOnlySiteRule = 10106;

	/// <summary>
	/// Gets regular expressions for the paths ZAP must neither follow links to nor attack, each matched against the
	/// whole path. ZAP ignores the query string, so a page can't be excluded with one query and attacked with another, and an
	/// excluded page isn't attacked even when it is one of the requests. The default is none.
	/// </summary>
	public IReadOnlyCollection<string> ExcludedPaths { get; init; } = [];

	/// <summary>
	/// Gets the IDs of the active rules to turn off. The default is <see cref="DomCrossSiteScriptingRule"/>,
	/// <see cref="UserAgentRule"/> and <see cref="HttpOnlySiteRule"/>, which a list set here replaces.
	/// </summary>
	public IReadOnlyCollection<int> DisabledRules { get; init; } = [DomCrossSiteScriptingRule, UserAgentRule, HttpOnlySiteRule];

	/// <summary>
	/// Gets a value indicating whether ZAP submits the forms it finds, and so attacks what receives them. The default is
	/// <see langword="true"/>.
	/// </summary>
	public bool SubmitForms { get; init; } = true;

	/// <summary>
	/// Gets how long the scan can take, including pulling ZAP's image the first time, before it fails. The default is
	/// thirty minutes.
	/// </summary>
	public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
}