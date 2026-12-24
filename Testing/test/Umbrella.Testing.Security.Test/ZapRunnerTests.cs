using System.Text;

namespace Umbrella.Testing.Security.Test;

public sealed class ZapRunnerTests
{
	[Fact]
	public void AlertsAreReadFromEverySite()
	{
		IReadOnlyCollection<ZapAlert> alerts = ZapRunner.ReadAlerts(Encoding.UTF8.GetBytes("""
			{ "site": [
				{ "alerts": [{ "alertRef": "10021", "alert": "First", "riskdesc": "Low (Medium)", "instances": [{ "uri": "http://site/a", "param": "x", "evidence": "", "otherinfo": "" }] }] },
				{ "alerts": [{ "alertRef": "10038-1", "alert": "Second", "riskdesc": "Medium (High)", "instances": [{ "uri": "http://site/b" }] }] }
			] }
			"""));

		Assert.Equal(["10021", "10038-1"], alerts.Select(x => x.Rule));
		Assert.Equal("/b", Assert.Single(alerts.Last().Instances).Address.AbsolutePath);
	}

	[Fact]
	public void ReportWithoutSitesIsRejected()
		=> Assert.ThrowsAny<System.Text.Json.JsonException>(() => ZapRunner.ReadAlerts("{}"u8.ToArray()));

	[Fact]
	public void SpiderCountMustBeInTheLog()
	{
		Assert.Equal(12, ZapRunner.ReadSpiderUrls("Job spider started\nJob spider found 12 URLs\nJob spider finished"));
		_ = Assert.Throws<InvalidOperationException>(() => ZapRunner.ReadSpiderUrls("Job spider started"));
	}

	[Theory]
	[InlineData("""{ "stats.network.send.success": 2000, "stats.umbrella.responses": 2000, "stats.ascan.urls": 1800 }""", 1800)]
	[InlineData("""{ "stats.network.send.success": 9990, "stats.network.send.failure": 10, "stats.umbrella.responses": 9995, "stats.umbrella.ratelimited": 10, "stats.ascan.urls": 900 }""", 900)]
	[InlineData("""{ "stats.network.send.success": 50, "stats.umbrella.responses": 50 }""", 0)]
	public void AttackRequestsAreReadWhenAlmostEveryRequestWasAnswered(string statistics, int expected)
		=> Assert.Equal(expected, ZapRunner.ReadAttackRequests(Statistics(statistics)));

	[Theory]
	[InlineData("""{ "stats.network.send.success": 9989, "stats.umbrella.responses": 9989, "stats.network.send.failure": 11 }""", "11 of ZAP's 10000 requests got no answer")]
	[InlineData("""{ "stats.network.send.success": 201, "stats.umbrella.responses": 201, "stats.network.send.failure": 1 }""", "1 of ZAP's 202 requests got no answer")]
	[InlineData("""{ "stats.network.send.failure": 5 }""", "5 of ZAP's 5 requests got no answer")]
	[InlineData("""{ "stats.network.send.success": 10000, "stats.umbrella.responses": 10000, "stats.umbrella.ratelimited": 11 }""", "11 of ZAP's 10000 requests were answered with status 429 or 503")]
	[InlineData("""{ "stats.network.send.success": 100, "stats.umbrella.responses": 99 }""", "Only 99 of ZAP's 100 responses were checked")]
	[InlineData("""{ "stats.network.send.success": 100 }""", "Only 0 of ZAP's 100 responses were checked")]
	public void IncompleteScanFails(string statistics, string expected)
	{
		InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => ZapRunner.ReadAttackRequests(Statistics(statistics)));

		Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task RelayThatCantBeReachedFailsAtOnceWhenEnabled()
	{
		ZapTests.SkipUnlessEnabled();
		DirectoryInfo artifacts = Directory.CreateTempSubdirectory("umbrella-zap-");

		try
		{
			ZapSiteRelay relay = await ZapSiteRelay.StartAsync(new("http://127.0.0.1:1/"), TestContext.Current.CancellationToken);
			await relay.DisposeAsync();

			InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ZapRunner.ScanAsync(relay, "jobs: []", artifacts.FullName, TestContext.Current.CancellationToken));

			Assert.Contains($"can't connect to port {relay.Port}", failure.Message, StringComparison.Ordinal);
		}
		finally
		{
			artifacts.Delete(recursive: true);
		}
	}

	[Fact]
	public void ReportWithoutStatisticsIsRejected()
		=> Assert.ThrowsAny<System.Text.Json.JsonException>(() => ZapRunner.ReadAttackRequests("{}"u8.ToArray()));

	private static byte[] Statistics(string statistics) => Encoding.UTF8.GetBytes($$"""{ "site": [], "statistics": {{statistics}} }""");
}