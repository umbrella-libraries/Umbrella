using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Xunit;

namespace Umbrella.Testing.Security;

/// <summary>
/// Compares what a ZAP scan found with the approved baseline of accepted findings, so a test fails only when a change
/// introduces a new one.
/// </summary>
/// <remarks>
/// <para>
/// The baseline (<c>{name}.json</c>) has an entry for each rule and target: what the rule found, such as a cookie's name
/// or a script tag. An entry accepts its finding on the paths it lists, or on every path (<c>*</c>), and must say why
/// (<c>reason</c>): an entry without a reason fails the test, so nothing is accepted without a decision. An entry for a
/// request other than a <c>GET</c> says so (<c>method</c>), because a form is handled by other code than its page.
/// </para>
/// <para>
/// A missing baseline, a new finding or a fixed one writes the current findings to <c>{name}.received.json</c> in the
/// artifacts folder, with the reasons already given. Review it, write a reason for each new entry and copy it over the
/// baseline to approve it. Baselines are never updated automatically.
/// </para>
/// <para>
/// Informational alerts are left out: they describe the site (it uses JavaScript, it has a session cookie) rather than
/// report a weakness. ZAP's own report has them.
/// </para>
/// </remarks>
public static partial class SecurityFindingsBaseline
{
	private const string EveryPath = "*";

	// A finding on more paths than this is taken to be on every page when the received file is written.
	private const int MostPathsListed = 10;

	private static readonly JsonSerializerOptions _jsonOptions = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		RespectNullableAnnotations = true,
		RespectRequiredConstructorParameters = true,
	};

	/// <summary>
	/// Fails the test if the scan found anything the baseline doesn't accept, or if an accepted finding has no reason.
	/// Accepted findings that no longer occur are reported in the test output.
	/// </summary>
	/// <param name="result">What the scan found.</param>
	/// <param name="baselineName">The baseline's file name, without its extension.</param>
	/// <param name="artifactDirectory">The folder the received file is written to: the one given to the scanner, so ZAP's report is beside it.</param>
	/// <param name="baselineDirectory">The folder with the baseline, or <see langword="null"/> for the <c>Baselines</c> folder beside the calling source file.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <param name="callerFilePath">The calling source file. The compiler supplies it.</param>
	/// <returns>A task that completes when the findings have been compared.</returns>
	public static async Task AssertNoNewFindingsAsync(
		ZapScanResult result,
		string baselineName,
		string artifactDirectory,
		string? baselineDirectory = null,
		CancellationToken cancellationToken = default,
		[CallerFilePath] string callerFilePath = "")
	{
		cancellationToken.ThrowIfCancellationRequested();

		ArgumentNullException.ThrowIfNull(result);
		ArgumentException.ThrowIfNullOrWhiteSpace(baselineName);
		ArgumentException.ThrowIfNullOrWhiteSpace(artifactDirectory);

		string baselinePath = Path.Combine(baselineDirectory ?? Path.Combine(Path.GetDirectoryName(callerFilePath)!, "Baselines"), $"{baselineName}.json");
		string receivedPath = Path.Combine(artifactDirectory, $"{baselineName}.received.json");
		_ = Directory.CreateDirectory(artifactDirectory);
		File.Delete(receivedPath);

		bool hasBaseline = File.Exists(baselinePath);
		Finding[] actual = GetFindings(result);
		AcceptedFinding[] baseline = hasBaseline ? await ReadBaselineAsync(baselinePath, cancellationToken) : [];

		Finding[] added = [.. actual.Where(x => !baseline.Any(b => b.Accepts(x)))];
		AcceptedFinding[] unused = [.. baseline.Where(b => !actual.Any(b.Accepts))];
		AcceptedFinding[] unexplained = [.. baseline.Where(x => string.IsNullOrWhiteSpace(x.Reason))];

		if (added.Length > 0 || unused.Length > 0 || !hasBaseline)
			await File.WriteAllTextAsync(receivedPath, JsonSerializer.Serialize(Summarise(actual, baseline), _jsonOptions), cancellationToken);

		if (unused.Length > 0)
		{
			TestContext.Current.TestOutputHelper?.WriteLine(
				$"{unused.Length} accepted finding(s) no longer occur. Approve {receivedPath} as the new baseline:{Environment.NewLine}{string.Join(Environment.NewLine, unused.Select(x => $"    {x.Rule} {x.Name}: {x.Target}"))}");
		}

		Assert.True(added.Length is 0,
			$"New security findings, not in {baselinePath}:{Environment.NewLine}{Describe(added)}{Environment.NewLine}" +
			$"Fix them, or, if they are accepted, approve {receivedPath} as the new baseline with a reason for each. ZAP's report, zap-report.html beside it, explains each rule.");
		Assert.True(unexplained.Length is 0,
			$"{unexplained.Length} finding(s) in {baselinePath} have no reason for accepting them: {string.Join(", ", unexplained.Select(x => $"{x.Rule} {x.Target}"))}");
		Assert.True(hasBaseline, $"There is no baseline at {baselinePath}. The scan found nothing, so approve {receivedPath}, which is empty.");
	}

	private static Finding[] GetFindings(ZapScanResult result) => [.. result.Alerts
		.Where(x => !x.Risk.StartsWith("Informational", StringComparison.Ordinal))
		.SelectMany(x => x.Instances.Select(i => new Finding(x.Rule, x.Name, x.Risk, GetTarget(i), i.Address.AbsolutePath, GetMethod(i))))
		.Distinct()
		.OrderBy(x => x.Rule, StringComparer.Ordinal)
		.ThenBy(x => x.Target, StringComparer.Ordinal)
		.ThenBy(x => x.Method, StringComparer.Ordinal)
		.ThenBy(x => x.Path, StringComparer.Ordinal)];

	private static async Task<AcceptedFinding[]> ReadBaselineAsync(string path, CancellationToken cancellationToken)
	{
		try
		{
			return JsonSerializer.Deserialize<AcceptedFinding[]>(await File.ReadAllTextAsync(path, cancellationToken), _jsonOptions) ?? [];
		}
		catch (JsonException ex)
		{
			throw new InvalidOperationException($"{path} isn't a valid baseline: {ex.Message}", ex);
		}
	}

	private static IEnumerable<AcceptedFinding> Summarise(Finding[] actual, AcceptedFinding[] baseline) => actual
		.GroupBy(x => (x.Rule, x.Name, x.Risk, x.Target, x.Method))
		.Select(group =>
		{
			AcceptedFinding[] accepted = [.. baseline.Where(b => group.Any(b.Accepts))];
			string[] paths = [.. group.Select(x => x.Path)];

			return new AcceptedFinding(
				group.Key.Rule,
				group.Key.Name,
				group.Key.Risk,
				group.Key.Target,
				paths.Length > MostPathsListed || accepted.Any(x => x.Paths.Contains(EveryPath)) ? [EveryPath] : paths,
				string.Join(" ", accepted.Select(x => x.Reason).Distinct()),
				group.Key.Method);
		});

	private static string Describe(Finding[] findings) => string.Join(Environment.NewLine, findings
		.GroupBy(x => (x.Rule, x.Name, x.Risk, x.Target, x.Method))
		.Select(x => $"    {x.Key.Risk}: {x.Key.Rule} {x.Key.Name}{Environment.NewLine}        {x.Key.Target} on {x.Count()} {(x.Key.Method is null ? "" : $"{x.Key.Method} ")}path(s): {string.Join(", ", x.Take(3).Select(f => f.Path))}"));

	// Null for a GET, so that baselines only say so for the others.
	private static string? GetMethod(ZapAlertInstance instance) => instance.Method is null or "GET" ? null : instance.Method;

	// What the rule found: the header, cookie or script it names, or the markup it quotes without the nonce, which is new in
	// every response. A rule about a whole response has neither, and its path says which. For the Content Security Policy,
	// the header alone would let an accepted weakness hide another one the same rule finds, so the target is the first line
	// of ZAP's explanation, which names the directives. The lines after it quote the policy, with its nonce.
	private static string GetTarget(ZapAlertInstance instance) => instance switch
	{
		{ Parameter: "Content-Security-Policy", OtherInfo.Length: > 0 } => instance.OtherInfo.Split('\n')[0].Trim(),
		{ Parameter.Length: > 0 } => instance.Parameter,
		_ => NonceRegex().Replace(instance.Evidence ?? string.Empty, string.Empty),
	};

	[GeneratedRegex(@"\s+nonce=""[^""]*""")]
	private static partial Regex NonceRegex();

	// The path is without its query string, which on a script is usually a hash of its content.
	private sealed record Finding(string Rule, string Name, string Risk, string Target, string Path, string? Method);

	private sealed record AcceptedFinding(string Rule, string Name, string Risk, string Target, IReadOnlyCollection<string> Paths, string? Reason = null, string? Method = null)
	{
		public bool Accepts(Finding finding)
			=> finding.Rule == Rule && finding.Target == Target && finding.Method == Method && (Paths.Contains(EveryPath) || Paths.Contains(finding.Path));
	}
}