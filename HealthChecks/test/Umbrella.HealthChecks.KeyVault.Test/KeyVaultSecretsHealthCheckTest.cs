using System.Net.Http;
using Azure;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moq;

namespace Umbrella.HealthChecks.KeyVault.Test;

public class KeyVaultSecretsHealthCheckTest
{
	private static readonly Uri _vaultUri = new("https://indyrecords-dev.vault.azure.net/");

	[Fact]
	public void Constructor_NullSecretClient_Throws()
		=> Assert.Throws<ArgumentNullException>("secretClient", () => new KeyVaultSecretsHealthCheck(null!));

	[Fact]
	public async Task CheckHealthAsync_NullContext_ThrowsAsync()
	{
		var healthCheck = new KeyVaultSecretsHealthCheck(CreateSecretClient(TestPageable.EmptyVaultAsync()).Object);

		_ = await Assert.ThrowsAsync<ArgumentNullException>("context", () => healthCheck.CheckHealthAsync(null!, TestContext.Current.CancellationToken));
	}

	[Fact]
	public async Task CheckHealthAsync_FirstPageListed_IsHealthy_AndRequestsOnlyOnePageOfOneSecretAsync()
	{
		var pageable = TestPageable.FromPagesAsync(
			[SecretModelFactory.SecretProperties(name: "indyrecords-first")],
			[SecretModelFactory.SecretProperties(name: "indyrecords-second")]);

		Mock<SecretClient> secretClient = CreateSecretClient(pageable);

		HealthCheckResult result = await RunAsync(secretClient.Object, HealthStatus.Unhealthy);

		Assert.Equal(HealthStatus.Healthy, result.Status);
		Assert.Null(result.Exception);
		Assert.Equal(1, pageable.RequestedPageSizeHint);
		Assert.Equal(1, pageable.PagesEnumerated);

		// Only the secret properties are listed: no secret value is read.
		secretClient.Verify(x => x.GetPropertiesOfSecretsAsync(It.IsAny<CancellationToken>()), Times.Once);
		secretClient.VerifyNoOtherCalls();
	}

	[Fact]
	public async Task CheckHealthAsync_EmptyVault_IsHealthyAsync()
	{
		var pageable = TestPageable.EmptyVaultAsync();

		HealthCheckResult result = await RunAsync(CreateSecretClient(pageable).Object, HealthStatus.Unhealthy);

		Assert.Equal(HealthStatus.Healthy, result.Status);
		Assert.Equal(1, pageable.PagesEnumerated);
	}

	[Fact]
	public async Task CheckHealthAsync_NoPages_IsHealthyAsync()
	{
		var pageable = TestPageable.FromPagesAsync();

		HealthCheckResult result = await RunAsync(CreateSecretClient(pageable).Object, HealthStatus.Unhealthy);

		Assert.Equal(HealthStatus.Healthy, result.Status);
		Assert.Equal(0, pageable.PagesEnumerated);
	}

	[Theory]
	[InlineData(HealthStatus.Unhealthy)]
	[InlineData(HealthStatus.Degraded)]
	public async Task CheckHealthAsync_Forbidden_ReportsFailureStatusAsync(HealthStatus failureStatus)
	{
		var exception = new RequestFailedException(403, "Caller is not authorized to perform action on resource.", "Forbidden", null);

		HealthCheckResult result = await RunAsync(CreateSecretClient(TestPageable.ThrowingAsync(exception)).Object, failureStatus);

		Assert.Equal(failureStatus, result.Status);
		Assert.Same(exception, result.Exception);
		Assert.Contains(_vaultUri.ToString(), result.Description, StringComparison.Ordinal);
	}

	[Fact]
	public async Task CheckHealthAsync_NetworkFailure_ReportsFailureStatusAsync()
	{
		var exception = new RequestFailedException("No such host is known.", new HttpRequestException("No such host is known."));

		HealthCheckResult result = await RunAsync(CreateSecretClient(TestPageable.ThrowingAsync(exception)).Object, HealthStatus.Degraded);

		Assert.Equal(HealthStatus.Degraded, result.Status);
		Assert.Same(exception, result.Exception);
	}

	[Fact]
	public async Task CheckHealthAsync_RetriesExhausted_ReportsFailureStatusAsync()
	{
		var exception = new AggregateException("Retry failed after 4 tries.", new HttpRequestException("A connection attempt failed."));

		HealthCheckResult result = await RunAsync(CreateSecretClient(TestPageable.ThrowingAsync(exception)).Object, HealthStatus.Unhealthy);

		Assert.Equal(HealthStatus.Unhealthy, result.Status);
		Assert.Same(exception, result.Exception);
	}

	[Fact]
	public async Task CheckHealthAsync_SdkTimeoutWithoutCancellation_ReportsFailureStatusAsync()
	{
		var exception = new TaskCanceledException("The operation was cancelled because it exceeded the configured timeout of 0:01:40.");

		HealthCheckResult result = await RunAsync(CreateSecretClient(TestPageable.ThrowingAsync(exception)).Object, HealthStatus.Unhealthy);

		Assert.Equal(HealthStatus.Unhealthy, result.Status);
		Assert.Same(exception, result.Exception);
	}

	[Fact]
	public async Task CheckHealthAsync_Cancelled_PropagatesCancellationAsync()
	{
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		var healthCheck = new KeyVaultSecretsHealthCheck(CreateSecretClient(TestPageable.WaitingForCancellationAsync()).Object);

		cts.CancelAfter(TimeSpan.FromMilliseconds(50));

		_ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => healthCheck.CheckHealthAsync(CreateContext(healthCheck, HealthStatus.Unhealthy), cts.Token));
	}

	[Fact]
	public async Task CheckHealthAsync_AlreadyCancelled_PropagatesCancellationAsync()
	{
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		var healthCheck = new KeyVaultSecretsHealthCheck(CreateSecretClient(TestPageable.EmptyVaultAsync()).Object);

		_ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => healthCheck.CheckHealthAsync(CreateContext(healthCheck, HealthStatus.Unhealthy), cts.Token));
	}

	internal static Mock<SecretClient> CreateSecretClient(TestPageable pageable)
	{
		var secretClient = new Mock<SecretClient>(MockBehavior.Strict);
		_ = secretClient.SetupGet(x => x.VaultUri).Returns(_vaultUri);
		_ = secretClient.Setup(x => x.GetPropertiesOfSecretsAsync(It.IsAny<CancellationToken>())).Returns(pageable);

		return secretClient;
	}

	private static Task<HealthCheckResult> RunAsync(SecretClient secretClient, HealthStatus failureStatus)
	{
		var healthCheck = new KeyVaultSecretsHealthCheck(secretClient);

		return healthCheck.CheckHealthAsync(CreateContext(healthCheck, failureStatus), TestContext.Current.CancellationToken);
	}

	private static HealthCheckContext CreateContext(IHealthCheck healthCheck, HealthStatus failureStatus)
		=> new() { Registration = new HealthCheckRegistration("Key Vault", healthCheck, failureStatus, null) };
}
