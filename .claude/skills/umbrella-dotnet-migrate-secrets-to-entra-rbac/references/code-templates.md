# Code Templates

Adapt these to the repo's structure: if startup is split into extension methods, keep that split and pass `azureCredential`, the vault names and the `BlobServiceClient` to the methods that need them. `IndyRecords` stands for the application's name.

## Credential

```csharp
using Azure.Core;
using Azure.Identity;

// One credential for configuration, Blob Storage, data protection and health checks.
// Deployed apps use their system-assigned managed identity, so AZURE_CLIENT_ID is never set.
TokenCredential azureCredential = builder.Environment.IsDevelopment()
	? new ChainedTokenCredential(new VisualStudioCredential(), new AzureCliCredential())
	: new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);
```

`new ManagedIdentityCredential(string clientId)` is obsolete (CS0618). Use the `ManagedIdentityId` overload.

## Configuration layering

```csharp
using Microsoft.EntityFrameworkCore;

// Set only by test hosts (UseSetting), never by an appsettings file or a deployed environment.
bool keyVaultDisabled = builder.Configuration.GetValue<bool>("KeyVault:Disabled");

// App Service sets WEBSITE_INSTANCE_ID on every instance; use the platform's own variable on other hosts
// (CONTAINER_APP_NAME on Container Apps). Without this guard a deployed app with the switch set would skip its vault,
// the vault health check and the shared data-protection key ring, and could still start.
if (keyVaultDisabled && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID")))
	throw new InvalidOperationException("KeyVault:Disabled is only for test hosts and must not be set on a deployed app.");

IReadOnlyList<string> developmentVaultNames = [];
string? keyVaultName = null;

if (!keyVaultDisabled)
{
	if (builder.Environment.IsDevelopment())
	{
		// dotnet ef builds this host as Development with nobody signed in (CI runs "dotnet ef migrations script"),
		// so design-time builds never contact a vault.
		string[] configuredNames = EF.IsDesignTime
			? []
			: builder.Configuration.GetSection("KeyVault:DevelopmentVaultNames").Get<string[]>() ?? [];

		developmentVaultNames = [.. configuredNames.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())];

		// In order: the shared vault first, then any branch vault. Later sources win.
		foreach (string vaultName in developmentVaultNames)
			_ = builder.Configuration.AddAzureKeyVault(new Uri($"https://{vaultName}.vault.azure.net"), azureCredential);

		if (developmentVaultNames.Count > 0)
		{
			// Keep environment variables (for example from an Aspire AppHost) and command-line arguments above the vaults.
			_ = builder.Configuration.AddEnvironmentVariables();
			_ = builder.Configuration.AddCommandLine(args);
		}
	}
	else
	{
		keyVaultName = builder.Configuration["KeyVault:Name"];

		if (string.IsNullOrWhiteSpace(keyVaultName))
			throw new InvalidOperationException("KeyVault:Name must be set outside Development. Deployed apps get it from the App Service setting KeyVault__Name.");

		_ = builder.Configuration.AddAzureKeyVault(new Uri($"https://{keyVaultName}.vault.azure.net"), azureCredential);
	}
}
```

`EF.IsDesignTime` is in EF Core 7 and later. Do not replace it with a check of the entry assembly's name: design-time hosts with other names, such as migration bundles, would load the vaults. Confirm the guard by running the repo's `dotnet ef` command signed out.

Remove `GetDebugView()` and any configuration dump. They print every secret the vaults supply.

## Options

```csharp
public sealed class KeyVaultOptions
{
	public string? Name { get; init; }

	// IReadOnlyList rather than an array (CA1819). Bound from the JSON array in appsettings.Development.json.
	public IReadOnlyList<string> DevelopmentVaultNames { get; init; } = [];
}

public sealed class FileSystemOptions
{
	// Replaces AzureConnectionString. For example https://indyrecordsstorage.blob.core.windows.net/
	[Required]
	public Uri AzureBlobServiceUri { get; init; } = null!;
}
```

Keep the repo's own class names, other properties and validation registration.

## Blob Storage

```csharp
using Azure.Storage.Blobs;

Uri blobServiceUri = builder.Configuration.GetValue<Uri>("FileSystem:AzureBlobServiceUri")
	?? throw new InvalidOperationException("FileSystem:AzureBlobServiceUri must be set.");

var blobServiceClient = new BlobServiceClient(blobServiceUri, azureCredential);
_ = builder.Services.AddSingleton(blobServiceClient);
```

### Umbrella blob file provider

Umbrella versions with credential support (`UmbrellaAzureBlobStorageFileProviderOptions.StorageServiceClient` exists):

```csharp
_ = builder.Services.AddUmbrellaAzureBlobFileStorageProvider((serviceProvider, options) =>
{
	// Exactly one of StorageServiceClient, StorageServiceUri (with StorageCredential) or StorageConnectionString.
	options.StorageServiceClient = serviceProvider.GetRequiredService<BlobServiceClient>();
	// Keep the repo's existing options (CacheContainerResolutions, AllowUnhandledFileAuthorizationChecks, and so on).
});
```

`options.StorageServiceUri = blobServiceUri; options.StorageCredential = azureCredential;` works too, but builds a second client; prefer the shared one. Remove any `StorageConnectionString` assignment, including one bound from configuration.

### Umbrella blob file provider (older versions: connection string only)

In older versions, `UmbrellaAzureBlobStorageFileProvider` builds its `BlobServiceClient` from `StorageConnectionString` in `InitializeOptions`, and its options validation requires that string. Subclass both:

```csharp
using Azure.Storage.Blobs;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Umbrella.FileSystem.Abstractions;
using Umbrella.FileSystem.AzureStorage;
using Umbrella.Utilities.Mime.Abstractions;
using Umbrella.Utilities.Options.Abstractions;
using Umbrella.Utilities.TypeConverters.Abstractions;

public sealed class IndyRecordsBlobStorageFileProviderOptions : UmbrellaAzureBlobStorageFileProviderOptions, IValidatableUmbrellaOptions
{
	// The shared client built from FileSystem:AzureBlobServiceUri and the app's TokenCredential.
	public BlobServiceClient BlobServiceClient { get; set; } = null!;

	// Replaces the base validation, which requires a connection string.
	void IValidatableUmbrellaOptions.Validate() => Guard.IsNotNull(BlobServiceClient);
}

public sealed class IndyRecordsBlobStorageFileProvider : UmbrellaAzureBlobStorageFileProvider<IndyRecordsBlobStorageFileProviderOptions>
{
	public IndyRecordsBlobStorageFileProvider(
		ILoggerFactory loggerFactory,
		IMimeTypeUtility mimeTypeUtility,
		IGenericTypeConverter genericTypeConverter,
		IUmbrellaFileAuthorizationHandlerRegistry authorizationHandlerRegistry)
		: base(loggerFactory, mimeTypeUtility, genericTypeConverter, authorizationHandlerRegistry)
	{
	}

	public override void InitializeOptions(UmbrellaFileStorageProviderOptionsBase options)
	{
		var providerOptions = (IndyRecordsBlobStorageFileProviderOptions)options;

		// The base class can only build a client from a connection string. An endpoint-only connection string
		// carries no secret and is parsed without a network call; the client built from it is replaced below.
		providerOptions.StorageConnectionString = $"BlobEndpoint={providerOptions.BlobServiceClient.Uri.AbsoluteUri}";

		base.InitializeOptions(options);

		ServiceClient = providerOptions.BlobServiceClient;
	}
}
```

Register it with the generic overload:

```csharp
_ = builder.Services.AddUmbrellaAzureBlobFileStorageProvider<IndyRecordsBlobStorageFileProvider, IndyRecordsBlobStorageFileProviderOptions>((serviceProvider, options) =>
{
	options.BlobServiceClient = serviceProvider.GetRequiredService<BlobServiceClient>();
	// Keep the repo's existing options (CacheContainerResolutions, AllowUnhandledFileAuthorizationChecks, and so on).
});
```

Check the namespaces of `IMimeTypeUtility`, `IGenericTypeConverter` and `IValidatableUmbrellaOptions` against the Umbrella version the repo uses. When the repo later moves to an Umbrella version with credential support, delete both classes and use the registration above.

## Data protection

Outside Development, with an Umbrella version that has the credential overloads:

```csharp
if (keyVaultName is not null)
{
	// Keep the repo's existing container, blob and key names so existing keys still load.
	_ = builder.Services.AddDataProtection()
		.PersistKeysToBlobStorageAndProtectWithKeyVault(keyVaultName, blobServiceClient, azureCredential, "dpapi-keys", "keys.xml", "DataProtectionKey");
}
```

It creates the container and an empty `keys.xml` when missing, persists keys to that blob, and protects them with `https://{keyVaultName}.vault.azure.net/keys/{keyName}` using the credential. `PersistKeysToBlobStorageAndProtectWithKeyVaultAsync(..., cancellationToken)` does the same where the call can be awaited; await it before `builder.Build()`.

With older Umbrella versions, use the Azure SDK directly:

```csharp
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.DataProtection;

if (keyVaultName is not null)
{
	// Keep the repo's existing container, blob and key names so existing keys still load.
	BlobContainerClient keysContainer = blobServiceClient.GetBlobContainerClient("dpapi-keys");
	_ = keysContainer.CreateIfNotExists();

	_ = builder.Services.AddDataProtection()
		.PersistKeysToAzureBlobStorage(keysContainer.GetBlobClient("keys.xml"))
		.ProtectKeysWithAzureKeyVault(new Uri($"https://{keyVaultName}.vault.azure.net/keys/DataProtectionKey"), azureCredential);
}
```

Keep any existing `SetApplicationName(...)` and key lifetime settings in the chain. This replaces the older connection-string `PersistKeysToBlobStorageAndProtectWithKeyVaultAsync(keyVaultName, storageConnectionString, ...)`, which always uses `DefaultAzureCredential`. A missing `keys.xml` blob is fine: the key ring creates it on first write.

Replace discarded async calls such as `_ = builder.Services.AddDataProtection().PersistKeysToBlobStorageAndProtectWithKeyVaultAsync(...)`: the discarded task let startup continue before the key ring was configured and swallowed its exceptions.

## SQL

With `Microsoft.Data.SqlClient` 7.0 or later, the `Active Directory *` authentication modes need the Azure extension package:

| Resolved `Microsoft.Data.SqlClient` | `Microsoft.Data.SqlClient.Extensions.Azure` |
|---|---|
| 5.x or 6.x | None: the provider is in the core package |
| 7.0.0 or 7.0.1 | `1.0.0` |
| 7.0.2 or later | The same version as SqlClient |

A multi-targeted app whose target frameworks resolve different SqlClient lines needs the target-framework condition on both the central version and the app's reference. Here `net8.0` resolves SqlClient 6.1 and `net10.0` resolves 7.1.1:

```xml
<!-- Directory.Packages.props: in the group that sets, or matches, that target's SqlClient version -->
<ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
	<PackageVersion Include="Microsoft.Data.SqlClient.Extensions.Azure" Version="7.1.1" />
</ItemGroup>

<!-- App .csproj: the same condition, no Version attribute -->
<ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
	<PackageReference Include="Microsoft.Data.SqlClient.Extensions.Azure" />
</ItemGroup>
```

Without the condition on the reference, restore fails with NU1010 on `net8.0`, which has no central version for the package. When every target framework resolves SqlClient 7.0 or later, the reference can be unconditioned. It registers its provider itself; add no `SqlAuthenticationProvider` code.

## Health checks

```csharp
IHealthChecksBuilder healthChecks = builder.Services.AddHealthChecks()
	.AddAzureBlobStorage(_ => blobServiceClient, name: "Storage");

// One check per development vault that was loaded. Default name: "Key Vault (<vault>.vault.azure.net)".
foreach (string vaultName in developmentVaultNames)
	_ = healthChecks.AddUmbrellaKeyVaultSecrets(vaultName, azureCredential);

if (keyVaultName is not null)
	_ = healthChecks.AddUmbrellaKeyVaultSecrets(keyVaultName, azureCredential);
```

For the application vault, an existing `AspNetCore.HealthChecks.AzureKeyVault` check can stay if it names at least one secret or key; convert it to the `(Uri, TokenCredential, ...)` overload. With nothing named, that check reports healthy without contacting the vault, so replace it with `AddUmbrellaKeyVaultSecrets`, keeping its name and tags.

`AddUmbrellaKeyVaultSecrets` also has a `(Uri vaultUri, TokenCredential credential, ...)` overload for sovereign clouds and a `(Func<IServiceProvider, SecretClient>, string name, ...)` overload for a `SecretClient` registered in the container. All take optional `failureStatus`, `tags` and `timeout`.

Package references, central package management:

```xml
<!-- Directory.Packages.props, beside the other Umbrella.* entries and on the same version line -->
<PackageVersion Include="Umbrella.HealthChecks.KeyVault" Version="$(UmbrellaVersion)" />

<!-- App .csproj: no Version attribute -->
<PackageReference Include="Umbrella.HealthChecks.KeyVault" />
```

Use whatever the repo's other `Umbrella.*` entries use (a property or a literal version), inside the same target-framework-conditioned `<ItemGroup>` when the repo has them.

## Test hosts

Every `WebApplicationFactory` used by tests that must not reach Azure:

```csharp
protected override void ConfigureWebHost(IWebHostBuilder builder)
{
	base.ConfigureWebHost(builder);

	// Startup reads this before builder.Build(); only host settings reach it there, and no appsettings file sets this key.
	_ = builder.UseSetting("KeyVault:Disabled", "true");
}
```

For an `UmbrellaWebApplicationFactory<TProgram>`, put it in `ConfigureWebHostBuilder`. Then supply blob storage from the test's own storage (for example Azurite in a container) through the factory's configuration overrides, and replace the credential-based client:

```csharp
_ = builder.ConfigureServices(services =>
{
	_ = services.RemoveAll<BlobServiceClient>();
	_ = services.AddSingleton(new BlobServiceClient(_azuriteContainer.GetConnectionString()));
});
```

The Azurite connection string uses the emulator's published development account key, which is not a secret. A `BlobServiceClient` built in `Program` before `Build()` is not affected by `ConfigureServices`; if startup captures the client in closures (health checks, data protection), have it resolve the client from the container instead, or skip those registrations when `KeyVault:Disabled` is true.

## Developer setup text

```markdown
## Local configuration

No secrets are stored in this repo or in user secrets. To run locally:

1. Sign in to Azure with Visual Studio (Tools > Options > Azure Service Authentication) or run `az login`.
2. Be on the office network or VPN; the development Key Vaults only accept connections from it.
3. Run the app. It reads shared secrets from the vaults listed in `KeyVault:DevelopmentVaultNames` in `appsettings.Development.json`, and connects to SQL and Blob Storage as you.

Access comes from membership of the developers' Entra group. If a health check reports 403, ask for the group's roles to be checked.
```
