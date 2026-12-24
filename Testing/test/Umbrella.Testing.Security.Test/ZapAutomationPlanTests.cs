namespace Umbrella.Testing.Security.Test;

public sealed class ZapAutomationPlanTests
{
	private static readonly Uri _site = new("http://host.testcontainers.internal:5000/");

	[Fact]
	public void RequestsHaveTheirAddressAndExpectedStatus()
	{
		string plan = Create(requests: [new("/albums?page=2"), new("/no-such-page/", 404)]);

		Assert.Contains("""
			      - url: "http://host.testcontainers.internal:5000/albums?page=2"
			        responseCode: 200
			""", plan, StringComparison.Ordinal);
		Assert.Contains("""
			      - url: "http://host.testcontainers.internal:5000/no-such-page/"
			        responseCode: 404
			""", plan, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("https://example.com/")]
	[InlineData("//example.com/")]
	[InlineData("http://host.testcontainers.internal:5001/")]
	public void RequestsToAnotherSiteAreRejected(string path)
		=> Assert.Throws<ArgumentException>(() => Create(requests: [new(path)]));

	[Fact]
	public void ExcludedPathsAreMatchedAfterTheSite()
	{
		string plan = Create(new() { ExcludedPaths = [@".*\.png$", "/admin/.*"] });

		Assert.Contains(@"excludePaths: [""http://host\\.testcontainers\\.internal:5000.*\\.png$"", ""http://host\\.testcontainers\\.internal:5000/admin/.*""]", plan, StringComparison.Ordinal);
	}

	[Fact]
	public void PagesMeantToBeUnavailableArentCountedAsRateLimited()
	{
		string plan = Create(requests: [new("/"), new("/closed for now?x=1", 503), new("/closed for now", 503), new("/busy", 429)]);

		Assert.Contains("""const unavailable = ["/closed%20for%20now","/busy"];""", plan, StringComparison.Ordinal);
	}

	[Fact]
	public void TheTimestampRuleIsOffByDefault()
		=> Assert.Contains("""rules: [{ id: 10096, threshold: "off" }]""", Create(), StringComparison.Ordinal);

	[Fact]
	public void DisabledRulesReplaceTheDefault()
	{
		Assert.Contains("""rules: [{ id: 10021, threshold: "off" }, { id: 10038, threshold: "off" }]""", Create(new() { DisabledRules = [10021, 10038] }), StringComparison.Ordinal);
		Assert.Contains("rules: []", Create(new() { DisabledRules = [] }), StringComparison.Ordinal);
	}

	[Fact]
	public void ThePassiveScannerIsWaitedForTwiceBeforeTheReports()
	{
		string[] jobs = GetJobs(Create());

		Assert.Equal(["script", "script", "passiveScan-config", "requestor", "spider", "passiveScan-wait", "delay", "passiveScan-wait", "report", "report", "report"], jobs);
	}

	private static string Create(ZapPassiveScanOptions? options = null, IReadOnlyCollection<ZapRequest>? requests = null)
		=> ZapAutomationPlan.CreatePassive(_site, requests ?? [new("/")], options ?? new());

	[Fact]
	public void AnActiveScanCreatesTheAlertListFirstAndUsesNoPassiveRules()
	{
		string plan = CreateActive();

		Assert.Equal(["script", "script", "script", "script", "passiveScan-config", "activeScan-config", "requestor", "spider", "activeScan", "report", "report", "report"], GetJobs(plan));
		Assert.Contains("disableAllRules: true", plan, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData(true, "true", 1)]
	[InlineData(false, "false", 4)]
	public void AnActiveScanSubmitsFormsFromOneThreadUnlessTurnedOff(bool submitForms, string expected, int threads)
	{
		string plan = CreateActive(new() { SubmitForms = submitForms });

		Assert.Contains($"processForm: {expected}", plan, StringComparison.Ordinal);
		Assert.Contains($"postForm: {expected}", plan, StringComparison.Ordinal);
		Assert.Contains($"threadCount: {threads}", plan, StringComparison.Ordinal);
	}

	[Fact]
	public void AnActiveScanHasItsOwnDisabledRules()
	{
		Assert.Contains("""rules: [{ id: 40026, threshold: "off" }, { id: 10104, threshold: "off" }, { id: 10106, threshold: "off" }]""", CreateActive(), StringComparison.Ordinal);
		Assert.Contains("rules: []", CreateActive(new() { DisabledRules = [] }), StringComparison.Ordinal);
	}

	private static string CreateActive(ZapActiveScanOptions? options = null) => ZapAutomationPlan.CreateActive(_site, [new("/")], options ?? new());

	private static string[] GetJobs(string plan) => [.. plan.ReplaceLineEndings("\n").Split('\n').Where(x => x.StartsWith("  - type: ", StringComparison.Ordinal)).Select(x => x[10..])];
}