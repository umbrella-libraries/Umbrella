using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Umbrella.HealthChecks.KeyVault.Test;

public class IHealthChecksBuilderExtensionsTest
{
	private static readonly Uri _vaultUri = new("https://indyrecords-dev.vault.azure.net/");
	private static readonly TokenCredential _credential = Mock.Of<TokenCredential>();

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_Uri_Defaults()
	{
		HealthCheckRegistration registration = Register(x => x.AddUmbrellaKeyVaultSecrets(_vaultUri, _credential));

		Assert.Equal("Key Vault (indyrecords-dev.vault.azure.net)", registration.Name);
		Assert.Equal(HealthStatus.Unhealthy, registration.FailureStatus);
		Assert.Empty(registration.Tags);
		Assert.Equal(Timeout.InfiniteTimeSpan, registration.Timeout);
		_ = Assert.IsType<KeyVaultSecretsHealthCheck>(registration.Factory(new ServiceCollection().BuildServiceProvider()));
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_Uri_Options()
	{
		HealthCheckRegistration registration = Register(x => x.AddUmbrellaKeyVaultSecrets(_vaultUri, _credential, "Secrets", HealthStatus.Degraded, ["ready", "keyvault"], TimeSpan.FromSeconds(10)));

		Assert.Equal("Secrets", registration.Name);
		Assert.Equal(HealthStatus.Degraded, registration.FailureStatus);
		Assert.True(registration.Tags.SetEquals(["ready", "keyvault"]));
		Assert.Equal(TimeSpan.FromSeconds(10), registration.Timeout);
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_Uri_MultipleVaults_RegistersOneCheckEach()
	{
		var services = new ServiceCollection();

		_ = services.AddHealthChecks()
			.AddUmbrellaKeyVaultSecrets(new Uri("https://indyrecords-dev.vault.azure.net"), _credential)
			.AddUmbrellaKeyVaultSecrets(new Uri("https://vinylvault-dev.vault.azure.net"), _credential);

		Assert.Equal(
			["Key Vault (indyrecords-dev.vault.azure.net)", "Key Vault (vinylvault-dev.vault.azure.net)"],
			GetRegistrations(services).Select(x => x.Name));
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_Uri_InvalidArguments_Throw()
	{
		IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

		_ = Assert.Throws<ArgumentNullException>("builder", () => IHealthChecksBuilderExtensions.AddUmbrellaKeyVaultSecrets(null!, _vaultUri, _credential));
		_ = Assert.Throws<ArgumentNullException>("vaultUri", () => builder.AddUmbrellaKeyVaultSecrets((Uri)null!, _credential));
		_ = Assert.Throws<ArgumentException>("vaultUri", () => builder.AddUmbrellaKeyVaultSecrets(new Uri("/relative", UriKind.Relative), _credential));
		_ = Assert.Throws<ArgumentNullException>("credential", () => builder.AddUmbrellaKeyVaultSecrets(_vaultUri, null!));
		_ = Assert.Throws<ArgumentException>("name", () => builder.AddUmbrellaKeyVaultSecrets(_vaultUri, _credential, " "));
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_VaultName_Defaults()
	{
		HealthCheckRegistration registration = Register(x => x.AddUmbrellaKeyVaultSecrets("indyrecords-dev", _credential));

		Assert.Equal("Key Vault (indyrecords-dev.vault.azure.net)", registration.Name);
		Assert.Equal(HealthStatus.Unhealthy, registration.FailureStatus);
		_ = Assert.IsType<KeyVaultSecretsHealthCheck>(registration.Factory(new ServiceCollection().BuildServiceProvider()));
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_VaultName_Options()
	{
		HealthCheckRegistration registration = Register(x => x.AddUmbrellaKeyVaultSecrets(" indyrecords-dev ", _credential, "Secrets", HealthStatus.Degraded, ["ready"], TimeSpan.FromSeconds(5)));

		Assert.Equal("Secrets", registration.Name);
		Assert.Equal(HealthStatus.Degraded, registration.FailureStatus);
		Assert.Equal(["ready"], registration.Tags);
		Assert.Equal(TimeSpan.FromSeconds(5), registration.Timeout);
	}

	[Theory]
	[InlineData("")]
	[InlineData(" ")]
	[InlineData("indyrecords.dev")]
	[InlineData("indyrecords/dev")]
	[InlineData("https://indyrecords-dev.vault.azure.net")]
	public void AddUmbrellaKeyVaultSecrets_VaultName_Invalid_Throws(string vaultName)
	{
		IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

		_ = Assert.Throws<ArgumentException>(nameof(vaultName), () => builder.AddUmbrellaKeyVaultSecrets(vaultName, _credential));
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_VaultName_Null_Throws()
	{
		IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();

		_ = Assert.Throws<ArgumentNullException>("vaultName", () => builder.AddUmbrellaKeyVaultSecrets((string)null!, _credential));
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_Factory_RegistersWithOptions_AndResolvesClientFromServiceProvider()
	{
		SecretClient secretClient = KeyVaultSecretsHealthCheckTest.CreateSecretClient(TestPageable.EmptyVaultAsync()).Object;
		var services = new ServiceCollection();
		_ = services.AddSingleton(secretClient);
		IServiceProvider? factoryServiceProvider = null;

		_ = services.AddHealthChecks().AddUmbrellaKeyVaultSecrets(
			serviceProvider =>
			{
				factoryServiceProvider = serviceProvider;
				return serviceProvider.GetRequiredService<SecretClient>();
			},
			"Key Vault (shared client)",
			HealthStatus.Degraded,
			["ready"],
			TimeSpan.FromSeconds(3));

		HealthCheckRegistration registration = Assert.Single(GetRegistrations(services));

		Assert.Equal("Key Vault (shared client)", registration.Name);
		Assert.Equal(HealthStatus.Degraded, registration.FailureStatus);
		Assert.Equal(["ready"], registration.Tags);
		Assert.Equal(TimeSpan.FromSeconds(3), registration.Timeout);

		using ServiceProvider serviceProvider = services.BuildServiceProvider();
		_ = Assert.IsType<KeyVaultSecretsHealthCheck>(registration.Factory(serviceProvider));
		Assert.Same(serviceProvider, factoryServiceProvider);
	}

	[Fact]
	public void AddUmbrellaKeyVaultSecrets_Factory_InvalidArguments_Throw()
	{
		IHealthChecksBuilder builder = new ServiceCollection().AddHealthChecks();
		static SecretClient Factory(IServiceProvider _) => throw new InvalidOperationException();

		_ = Assert.Throws<ArgumentNullException>("builder", () => IHealthChecksBuilderExtensions.AddUmbrellaKeyVaultSecrets(null!, Factory, "Key Vault"));
		_ = Assert.Throws<ArgumentNullException>("secretClientFactory", () => builder.AddUmbrellaKeyVaultSecrets((Func<IServiceProvider, SecretClient>)null!, "Key Vault"));
		_ = Assert.Throws<ArgumentNullException>("name", () => builder.AddUmbrellaKeyVaultSecrets(Factory, null!));
		_ = Assert.Throws<ArgumentException>("name", () => builder.AddUmbrellaKeyVaultSecrets(Factory, " "));
	}

	[Fact]
	public async Task HealthCheckService_ReportsEachVaultUnderItsNameAndFailureStatusAsync()
	{
		var forbidden = new RequestFailedException(403, "Caller is not authorized to perform action on resource.", "Forbidden", null);
		SecretClient reachable = KeyVaultSecretsHealthCheckTest.CreateSecretClient(TestPageable.EmptyVaultAsync()).Object;
		SecretClient denied = KeyVaultSecretsHealthCheckTest.CreateSecretClient(TestPageable.ThrowingAsync(forbidden)).Object;

		var services = new ServiceCollection();
		_ = services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
		_ = services.AddHealthChecks()
			.AddUmbrellaKeyVaultSecrets(_ => reachable, "Key Vault (reachable)")
			.AddUmbrellaKeyVaultSecrets(_ => denied, "Key Vault (denied)", HealthStatus.Degraded);

		await using ServiceProvider serviceProvider = services.BuildServiceProvider();
		HealthReport report = await serviceProvider.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestContext.Current.CancellationToken);

		Assert.Equal(HealthStatus.Degraded, report.Status);
		Assert.Equal(HealthStatus.Healthy, report.Entries["Key Vault (reachable)"].Status);
		Assert.Equal(HealthStatus.Degraded, report.Entries["Key Vault (denied)"].Status);
		Assert.Same(forbidden, report.Entries["Key Vault (denied)"].Exception);
	}

	private static HealthCheckRegistration Register(Action<IHealthChecksBuilder> register)
	{
		var services = new ServiceCollection();
		register(services.AddHealthChecks());

		return Assert.Single(GetRegistrations(services));
	}

	private static IList<HealthCheckRegistration> GetRegistrations(IServiceCollection services)
	{
		using ServiceProvider serviceProvider = services.BuildServiceProvider();

		return [.. serviceProvider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations];
	}
}
