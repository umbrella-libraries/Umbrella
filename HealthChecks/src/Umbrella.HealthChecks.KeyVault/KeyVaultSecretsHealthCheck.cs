using Azure.Security.KeyVault.Secrets;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Umbrella.HealthChecks.KeyVault;

/// <summary>
/// A health check that verifies the secrets of an Azure Key Vault can be listed.
/// </summary>
/// <remarks>
/// <para>
/// Listing secrets proves that the vault can be reached through its firewall and that the calling identity holds a role
/// that grants it the secrets list permission on the vault, such as Key Vault Secrets User or Key Vault Secrets Officer.
/// No secret needs to be named, so the check also works on an empty vault.
/// </para>
/// <para>
/// Only the first page of secret properties is requested, with a page size hint of 1. Secret values are never read.
/// </para>
/// </remarks>
public sealed class KeyVaultSecretsHealthCheck : IHealthCheck
{
	private readonly SecretClient _secretClient;

	/// <summary>
	/// Initializes a new instance of the <see cref="KeyVaultSecretsHealthCheck"/> class.
	/// </summary>
	/// <param name="secretClient">The client for the Key Vault to check.</param>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="secretClient"/> is null.</exception>
	public KeyVaultSecretsHealthCheck(SecretClient secretClient)
	{
		Guard.IsNotNull(secretClient);

		_secretClient = secretClient;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Any failure to list secrets, such as a <see cref="Azure.RequestFailedException"/> for a 403 response or a network
	/// failure, is reported with the registration's <see cref="HealthCheckRegistration.FailureStatus"/>. An
	/// <see cref="OperationCanceledException"/> is rethrown only when <paramref name="cancellationToken"/> has been
	/// cancelled, so that the health check service can report a timeout; a timeout raised inside the Azure SDK itself
	/// is reported as a failure.
	/// </remarks>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="context"/> is null.</exception>
	public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
	{
		Guard.IsNotNull(context);

		try
		{
			await foreach (var _ in _secretClient.GetPropertiesOfSecretsAsync(cancellationToken).AsPages(pageSizeHint: 1).WithCancellation(cancellationToken).ConfigureAwait(false))
				break;

			return HealthCheckResult.Healthy();
		}
		catch (Exception exc) when (exc is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
		{
			return new HealthCheckResult(context.Registration.FailureStatus, $"The secrets in Key Vault {_secretClient.VaultUri} could not be listed.", exc);
		}
	}
}
