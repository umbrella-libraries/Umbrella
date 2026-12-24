using System.Text.Json.Serialization;

namespace Umbrella.Testing.Security;

/// <summary>
/// What a scan found.
/// </summary>
/// <param name="Alerts">The alerts, one for each rule that found something.</param>
/// <param name="SpiderUrls">
/// How many URLs the spider found by following links. Assert a minimum: scripts and stylesheets are only scanned when the
/// spider reaches them, so a low number means they weren't.
/// </param>
public sealed record ZapScanResult(IReadOnlyCollection<ZapAlert> Alerts, int SpiderUrls)
{
	/// <summary>
	/// Gets how many attack requests an active scan sent, or 0 for a passive scan. Assert a minimum: a low number means the
	/// parameters to attack weren't found.
	/// </summary>
	public int AttackRequests { get; init; }
}

/// <summary>
/// A rule that found something, with every place it did.
/// </summary>
/// <param name="Rule">The rule's ID, such as <c>10038-1</c>.</param>
/// <param name="Name">The rule's name.</param>
/// <param name="Risk">The risk, with ZAP's confidence in it, such as <c>Medium (High)</c>.</param>
/// <param name="Instances">Every place the rule found something.</param>
public sealed record ZapAlert(
	[property: JsonPropertyName("alertRef")] string Rule,
	[property: JsonPropertyName("alert")] string Name,
	[property: JsonPropertyName("riskdesc")] string Risk,
	[property: JsonPropertyName("instances")] IReadOnlyCollection<ZapAlertInstance> Instances);

/// <summary>
/// One place a rule found something.
/// </summary>
/// <param name="Address">The address of the response.</param>
/// <param name="Parameter">The header, cookie or other item the finding is about, if there is one.</param>
/// <param name="Evidence">What ZAP quotes from the response, if anything.</param>
/// <param name="OtherInfo">ZAP's explanation, if there is one.</param>
/// <param name="Method">The request's method, such as <c>POST</c>.</param>
public sealed record ZapAlertInstance(
	[property: JsonPropertyName("uri")] Uri Address,
	[property: JsonPropertyName("param")] string? Parameter,
	[property: JsonPropertyName("evidence")] string? Evidence,
	[property: JsonPropertyName("otherinfo")] string? OtherInfo,
	[property: JsonPropertyName("method")] string? Method = null);