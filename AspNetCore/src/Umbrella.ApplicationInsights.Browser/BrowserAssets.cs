namespace Umbrella.ApplicationInsights.Browser;

/// <summary>Shared host defaults. Paths are relative to the application base URI.</summary>
public static class BrowserAssets
{
	/// <summary>The self-hosted SDK and bootstrap script.</summary>
	public const string Script = "_content/Umbrella.ApplicationInsights.Browser/dist/insights.js";

	/// <summary>The default browser-facing ingestion route.</summary>
	public const string RelayPath = "telemetry/v2/track";
}
