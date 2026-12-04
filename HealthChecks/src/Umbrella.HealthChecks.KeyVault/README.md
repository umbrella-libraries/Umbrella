# Umbrella.HealthChecks.KeyVault

`KeyVaultSecretsHealthCheck` checks that an Azure Key Vault's secrets can be
listed. A successful listing proves two things: the vault is reachable through
its firewall, and the calling identity has a role with permission to list its
secrets, such as Key Vault Secrets User or Key Vault Secrets Officer.

The check doesn't need a secret name, so it works on an empty vault. It
requests one page of secret properties, with a page size hint of 1, and never
reads a secret value.

Other Key Vault health checks only contact the vault when you name a secret or
key. With nothing named, they report healthy without calling the vault.

## Registering the check

```csharp
TokenCredential credential = new DefaultAzureCredential();

builder.Services.AddHealthChecks()
	// Vault URI. The check is named "Key Vault (indyrecords-dev.vault.azure.net)".
	.AddUmbrellaKeyVaultSecrets(new Uri("https://indyrecords-dev.vault.azure.net"), credential)

	// Vault name in the Azure public cloud, resolved to https://vinylvault-dev.vault.azure.net.
	.AddUmbrellaKeyVaultSecrets("vinylvault-dev", credential, failureStatus: HealthStatus.Degraded, tags: ["ready"])

	// A SecretClient from the container. The name is required.
	.AddUmbrellaKeyVaultSecrets(sp => sp.GetRequiredService<SecretClient>(), "Key Vault (app secrets)", timeout: TimeSpan.FromSeconds(10));
```

To check several development vaults, register one check per vault:

```csharp
foreach (string vaultName in builder.Configuration.GetSection("KeyVault:DevelopmentVaultNames").Get<string[]>() ?? [])
	healthChecksBuilder.AddUmbrellaKeyVaultSecrets(vaultName, credential);
```

## Results

- **Healthy**: the first page of secret properties was returned, even if it was empty.
- **The registration's failure status** (`Unhealthy` unless you set another):
  listing failed. For example, the vault returned a `RequestFailedException`
  with status 403, or the vault couldn't be reached. The exception and the
  vault URI are included in the result.
- **Cancellation**: when the health check service cancels the check, for
  example because its timeout passed, the `OperationCanceledException` is
  rethrown so that the service reports a timeout. A timeout inside the Azure
  SDK is reported as a failure.
