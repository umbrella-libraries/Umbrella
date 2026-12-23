namespace Umbrella.ApplicationInsights.Browser;

/// <summary>Shared host defaults. Paths are relative to the application base URI.</summary>
public static class BrowserAssets
{
	/// <summary>The self-hosted SDK and bootstrap script.</summary>
	public const string Script = "_content/Umbrella.ApplicationInsights.Browser/dist/insights.js";

	/// <summary>Static, self-contained startup code to render under the host's script nonce.</summary>
	public static string EarlyScript { get; } = LoadEarlyScript();

	private static string LoadEarlyScript()
	{
		using Stream? stream = typeof(BrowserAssets).Assembly.GetManifestResourceStream("Umbrella.ApplicationInsights.Browser.early.js");
		if (stream is null)
			return string.Empty;

		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	}

	/// <summary>The default browser-facing ingestion route.</summary>
	public const string RelayPath = "telemetry/v2/track";
}
