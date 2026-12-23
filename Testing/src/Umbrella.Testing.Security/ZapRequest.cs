namespace Umbrella.Testing.Security;

/// <summary>
/// A path ZAP requests, and the status it must answer with.
/// </summary>
/// <param name="Path">The path on the site under test, with any query string.</param>
/// <param name="Status">The status code the path must answer with. Any other fails the scan.</param>
public sealed record ZapRequest(string Path, int Status = 200);