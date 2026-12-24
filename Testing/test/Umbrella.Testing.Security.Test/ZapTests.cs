namespace Umbrella.Testing.Security.Test;

internal static class ZapTests
{
	public static void SkipUnlessEnabled()
	{
		if (!string.Equals(Environment.GetEnvironmentVariable("UMBRELLA_RUN_TESTCONTAINERS"), "true", StringComparison.OrdinalIgnoreCase))
			Assert.Skip("Set UMBRELLA_RUN_TESTCONTAINERS=true to run this Docker-backed smoke test.");
	}
}