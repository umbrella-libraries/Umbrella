using Azure.Core;
using Azure.Security.KeyVault.Secrets;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Umbrella.HealthChecks.KeyVault;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods used to register the <see cref="KeyVaultSecretsHealthCheck"/> with a specified
/// <see cref="IHealthChecksBuilder"/>.
/// </summary>
public static class IHealthChecksBuilderExtensions
{
	/// <summary>
	/// Adds a <see cref="KeyVaultSecretsHealthCheck"/> that lists the secrets of the Key Vault at <paramref name="vaultUri"/>
	/// using the specified <paramref name="credential"/>.
	/// </summary>
	/// <param name="builder">The health checks builder.</param>
	/// <param name="vaultUri">The URI of the Key Vault, for example <c>https://indyrecords-dev.vault.azure.net</c>.</param>
	/// <param name="credential">The credential used to authenticate with the Key Vault.</param>
	/// <param name="name">
	/// The name of the health check. Defaults to <c>Key Vault ({host})</c>, where <c>{host}</c> is the host of <paramref name="vaultUri"/>.
	/// </param>
	/// <param name="failureStatus">
	/// The <see cref="HealthStatus"/> reported when the secrets cannot be listed. Defaults to <see cref="HealthStatus.Unhealthy"/>.
	/// </param>
	/// <param name="tags">The tags used to filter the health check.</param>
	/// <param name="timeout">The timeout for the health check. Defaults to no timeout.</param>
	/// <returns>The <see cref="IHealthChecksBuilder"/>.</returns>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="builder"/>, <paramref name="vaultUri"/> or <paramref name="credential"/> is null.</exception>
	/// <exception cref="ArgumentException">Thrown if <paramref name="vaultUri"/> is not an absolute URI, or <paramref name="name"/> is empty or whitespace.</exception>
	public static IHealthChecksBuilder AddUmbrellaKeyVaultSecrets(
		this IHealthChecksBuilder builder,
		Uri vaultUri,
		TokenCredential credential,
		string? name = null,
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null,
		TimeSpan? timeout = null)
	{
		Guard.IsNotNull(builder);
		Guard.IsNotNull(vaultUri);
		Guard.IsTrue(vaultUri.IsAbsoluteUri, nameof(vaultUri), "The vault URI must be an absolute URI.");
		Guard.IsNotNull(credential);

		if (name is not null)
			Guard.IsNotNullOrWhiteSpace(name);

		var healthCheck = new KeyVaultSecretsHealthCheck(new SecretClient(vaultUri, credential));

		return builder.Add(new HealthCheckRegistration(name ?? CreateDefaultName(vaultUri), healthCheck, failureStatus, tags, timeout));
	}

	/// <summary>
	/// Adds a <see cref="KeyVaultSecretsHealthCheck"/> that lists the secrets of the Key Vault named <paramref name="vaultName"/>
	/// in the Azure public cloud, at <c>https://{vaultName}.vault.azure.net</c>, using the specified <paramref name="credential"/>.
	/// </summary>
	/// <remarks>
	/// For a vault in a sovereign cloud, use the overload that accepts the vault URI.
	/// </remarks>
	/// <param name="builder">The health checks builder.</param>
	/// <param name="vaultName">The name of the Key Vault, for example <c>indyrecords-dev</c>.</param>
	/// <param name="credential">The credential used to authenticate with the Key Vault.</param>
	/// <param name="name">
	/// The name of the health check. Defaults to <c>Key Vault ({vaultName}.vault.azure.net)</c>.
	/// </param>
	/// <param name="failureStatus">
	/// The <see cref="HealthStatus"/> reported when the secrets cannot be listed. Defaults to <see cref="HealthStatus.Unhealthy"/>.
	/// </param>
	/// <param name="tags">The tags used to filter the health check.</param>
	/// <param name="timeout">The timeout for the health check. Defaults to no timeout.</param>
	/// <returns>The <see cref="IHealthChecksBuilder"/>.</returns>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="builder"/>, <paramref name="vaultName"/> or <paramref name="credential"/> is null.</exception>
	/// <exception cref="ArgumentException">Thrown if <paramref name="vaultName"/> is empty or whitespace or contains characters other than letters, digits and hyphens, or <paramref name="name"/> is empty or whitespace.</exception>
	public static IHealthChecksBuilder AddUmbrellaKeyVaultSecrets(
		this IHealthChecksBuilder builder,
		string vaultName,
		TokenCredential credential,
		string? name = null,
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null,
		TimeSpan? timeout = null)
	{
		Guard.IsNotNull(builder);
		Guard.IsNotNullOrWhiteSpace(vaultName);

		vaultName = vaultName.Trim();

		if (!vaultName.All(x => x is '-' || char.IsAsciiLetterOrDigit(x)))
			ThrowHelper.ThrowArgumentException(nameof(vaultName), $"The vault name '{vaultName}' must contain only letters, digits and hyphens.");

		var vaultUri = new Uri($"https://{vaultName}.vault.azure.net");

		return builder.AddUmbrellaKeyVaultSecrets(vaultUri, credential, name, failureStatus, tags, timeout);
	}

	/// <summary>
	/// Adds a <see cref="KeyVaultSecretsHealthCheck"/> that lists the secrets of the Key Vault reached by the <see cref="SecretClient"/>
	/// that <paramref name="secretClientFactory"/> creates.
	/// </summary>
	/// <remarks>
	/// The factory is called each time the health check runs, so it should return a shared client rather than create a new one,
	/// for example <c>serviceProvider => serviceProvider.GetRequiredService&lt;SecretClient&gt;()</c> for a client registered with
	/// <c>services.AddAzureClients(x => x.AddSecretClient(vaultUri))</c>. Use this overload to configure <see cref="SecretClientOptions"/>.
	/// </remarks>
	/// <param name="builder">The health checks builder.</param>
	/// <param name="secretClientFactory">The factory that creates the <see cref="SecretClient"/> for the Key Vault.</param>
	/// <param name="name">
	/// The name of the health check. A name is required because the vault is not known until the factory runs.
	/// </param>
	/// <param name="failureStatus">
	/// The <see cref="HealthStatus"/> reported when the secrets cannot be listed. Defaults to <see cref="HealthStatus.Unhealthy"/>.
	/// </param>
	/// <param name="tags">The tags used to filter the health check.</param>
	/// <param name="timeout">The timeout for the health check. Defaults to no timeout.</param>
	/// <returns>The <see cref="IHealthChecksBuilder"/>.</returns>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="builder"/>, <paramref name="secretClientFactory"/> or <paramref name="name"/> is null.</exception>
	/// <exception cref="ArgumentException">Thrown if <paramref name="name"/> is empty or whitespace.</exception>
	public static IHealthChecksBuilder AddUmbrellaKeyVaultSecrets(
		this IHealthChecksBuilder builder,
		Func<IServiceProvider, SecretClient> secretClientFactory,
		string name,
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null,
		TimeSpan? timeout = null)
	{
		Guard.IsNotNull(builder);
		Guard.IsNotNull(secretClientFactory);
		Guard.IsNotNullOrWhiteSpace(name);

		return builder.Add(new HealthCheckRegistration(name, serviceProvider => new KeyVaultSecretsHealthCheck(secretClientFactory(serviceProvider)), failureStatus, tags, timeout));
	}

	private static string CreateDefaultName(Uri vaultUri) => $"Key Vault ({vaultUri.Host})";
}
