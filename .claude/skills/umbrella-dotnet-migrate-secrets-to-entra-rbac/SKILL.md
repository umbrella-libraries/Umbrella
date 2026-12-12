---
name: umbrella-dotnet-migrate-secrets-to-entra-rbac
description: 'Migrate an ASP.NET Core application from secrets in configuration (SQL and Blob Storage connection strings with passwords or keys, third-party secrets in appsettings*.json or user secrets) to Entra ID and Azure RBAC: one TokenCredential (developer sign-in locally, system-assigned managed identity when deployed), development Key Vaults listed in KeyVault:DevelopmentVaultNames, the application Key Vault from KeyVault:Name, an Entra SQL connection string, FileSystem:AzureBlobServiceUri instead of a storage connection string, data protection keys in Blob Storage protected by Key Vault, and one Umbrella.HealthChecks.KeyVault check per development vault. Audits first, applies after confirmation, and reports the roles, settings and credential rotations the infrastructure and team still owe.'
---

# Migrate Secrets to Entra ID and RBAC

## Purpose

Remove every secret from an application's committed and per-developer configuration. Afterwards:

- **Local development**: each developer signs in as themselves (Visual Studio or `az login`) and the app reads shared secrets from IP-restricted development Key Vaults.
- **Deployed**: the app authenticates as its system-assigned managed identity to SQL, Blob Storage and its application Key Vault.
- Nothing secret is left in `appsettings*.json`, user secrets, or source control.

This skill changes application code and configuration only. It never creates Azure resources, role assignments, database users or Key Vault secrets. It checks and reports those as prerequisites.

Before acting, read:

- `.claude\skills\umbrella-dotnet-migrate-secrets-to-entra-rbac\references\configuration-contract.md` (exact key names, defaults and secret naming). Follow it exactly: repos whose infrastructure writes these settings must work without further changes.
- `.claude\skills\umbrella-dotnet-migrate-secrets-to-entra-rbac\references\code-templates.md` (startup, options, blob, data protection, health check and test host code).
- `.ai-shared\bundles\umbrella\analyzer-compatibility.md`.

## Modes

Ask the user which mode applies to each executable app. Recommend **Entra mode** unless the app cannot use Entra for SQL or Blob Storage.

| Mode | SQL and Blob | Development vaults | When |
|---|---|---|---|
| **Entra** (default) | Entra connection string (`Authentication=Active Directory Default`) and `FileSystem:AzureBlobServiceUri` with the shared `TokenCredential` | Usually one: the shared development vault | Any app whose SQL and storage code you control |
| **Connection strings** | Classic connection strings, unchanged in shape | Two: the shared vault first, then a branch vault holding the connection strings | Platforms that build their own SQL or storage clients from a connection string, such as some CMS products |

Both modes use the same credential, configuration layering, Key Vault loading, data protection and health check code. They differ only in how the SQL and Blob clients are built. In connection strings mode, nothing secret is committed either: locally the connection strings come from the branch development vault, and when deployed from the application vault or App Service settings.

## Preflight (read-only audit)

Make no edits during preflight. Record findings for the audit report in Step 0.

1. **Confirm the working tree is clean** (`git status`) and note the branch.
2. **Find the executable apps.** List every project with `Microsoft.NET.Sdk.Web` (and any worker or function host) that reads configuration. Find each one's startup code: `Program.cs` and any startup extension methods it calls, such as `AddIndyRecordsServices(...)`.
3. **Discover the configuration contract from the repo itself.** Search the repo's infrastructure and pipeline files for the key names the deployed environment provides: `*.bicep`, `*.bicepparam`, `*.tf`, ARM `*.json` templates, `azure-pipelines*.yml` and other pipeline YAML, and deployment scripts (`*.ps1`, `*.sh`). Look for:
   - `KeyVault__Name`, `KeyVault:DevelopmentVaultNames`, `DevelopmentVaultNames`;
   - `FileSystem__AzureBlobServiceUri`;
   - `ConnectionStrings__<name>`, `connectionStrings` blocks, and `SQLAZURECONNSTR_` / `SQLCONNSTR_` entries;
   - steps that write `appsettings.Development.json`, or that run `dotnet ef migrations script`.

   Use the names you find. Where the repo has none, use the defaults in `references\configuration-contract.md`. Record each key, where it was found (or "default"), and which environment sets it.
4. **Inventory secrets.** In every `appsettings*.json`, `launchSettings.json`, `secrets.json` template, `.env*` file, pipeline variable file and user-secrets init script, find:
   - `Password=`, `Pwd=`, `User Id=`, `UID=` in SQL connection strings;
   - `AccountKey=`, `SharedAccessSignature=`, `sig=`, `DefaultEndpointsProtocol=` in storage connection strings;
   - keys named `*Password`, `*Secret`, `*Key`, `*Token`, `ApiKey`, `ClientSecret`, `ConnectionString`, SMTP credentials, and any base64 or GUID values on such keys.

   For each, record the file, the configuration key, its classification (SQL, Blob, data protection, mail, other third party) and whether git history contains it. Check history with `git log --all --oneline -G "<pattern>" -- <file>` for each pattern. Never print secret values in output or the report; refer to them by key.
5. **Inventory user-secrets reliance.** Find `UserSecretsId` in project files, `AddUserSecrets` calls, and scripts that seed user secrets (for example `init-user-secrets.ps1`, `setup.ps1`, README steps running `dotnet user-secrets set`).
6. **Inventory current Azure code.** Find:
   - every `TokenCredential` construction: `DefaultAzureCredential`, `ManagedIdentityCredential` (including the obsolete `string` constructor that raises CS0618), `AZURE_CLIENT_ID` usage;
   - every `AddAzureKeyVault` call and Key Vault options class (`KeyVaultOptions` or similar);
   - every `BlobServiceClient`, `BlobContainerClient` and `BlobClient` construction, and what it is built from;
   - `AddUmbrellaAzureBlobFileStorageProvider` registrations and the `StorageConnectionString` value they set;
   - `AddDataProtection()` chains, `PersistKeysToAzureBlobStorage`, `ProtectKeysWithAzureKeyVault`, and Umbrella's `PersistKeysToBlobStorageAndProtectWithKeyVaultAsync`, with the container, blob and key names used;
   - discarded async calls (`_ = SomethingAsync(...)`) in startup, especially around data protection;
   - health check registrations for SQL, Blob Storage and Key Vault;
   - `GetDebugView()` calls and any code that logs or prints configuration.
7. **Check the SQL client.** Find the resolved `Microsoft.Data.SqlClient` version (directly or through EF Core) with `dotnet list <project> package --include-transitive`. It must be 5.x or later for `Authentication=Active Directory Default` with this credential flow. From 7.0 the Entra authentication modes ship in a separate package, `Microsoft.Data.SqlClient.Extensions.Azure`, which the app needs at the version that matches the resolved `Microsoft.Data.SqlClient`: `1.0.0` for SqlClient 7.0.0 and 7.0.1, and the same version as SqlClient from 7.0.2. Without it the app builds, and the first SQL connection throws `Cannot find an authentication provider for 'ActiveDirectoryDefault'`. EF Core 11 and ASP.NET Core 11 bring in 7.x transitively. A multi-targeted app can resolve a different version per framework, so check each one. Note whether the extension package is referenced, and at what version. Note `System.Data.SqlClient` usage: it does not support Entra authentication and must be replaced.
8. **Check EF Core.** Note the EF Core version. `EF.IsDesignTime` exists from EF Core 7, so use it directly on EF Core 7 and later. EF Core 6 and earlier have no such flag: report it, and offer to move EF Core to a supported version with `umbrella-nuget-safe-upgrade` before this migration. EF Core 7 is also out of support, so recommend an upgrade there too, but it does not block this migration. Do not replace the flag with an entry-assembly name check, which misses design-time hosts with other names, such as migration bundles. Note whether CI runs `dotnet ef migrations script` or `dotnet ef database update` against this host.
9. **Check package management.** Open `Directory.Packages.props`:
   - real central package management (`ManagePackageVersionsCentrally=true` and `<PackageVersion>` items), or
   - a shared file of `<PackageReference>` items imported into every project.

   Note the version line the repo uses for `Umbrella.*` packages: a literal version, an MSBuild property such as `$(UmbrellaVersion)`, or target-framework-conditioned `<ItemGroup>` blocks. Note whether `Umbrella.HealthChecks.KeyVault` is available on the repo's feeds at that version (`dotnet package search Umbrella.HealthChecks.KeyVault --exact-match --prerelease`, or the repo's feed). If the repo's Umbrella version predates the package, do not mix versions: report it and offer to move the whole Umbrella line with `umbrella-nuget-safe-upgrade` first.
10. **Inventory test hosts.** Find `WebApplicationFactory<T>` and `UmbrellaWebApplicationFactory<T>` subclasses, the environment each uses (`UseEnvironment`), and how they override configuration (`UseSetting`, `ConfigureAppConfiguration`, in-memory collections). Startup reads `KeyVault:DevelopmentVaultNames` before `builder.Build()`, so overrides added through `ConfigureAppConfiguration` do not reach it. Only host settings (`UseSetting`) reach it, and only for keys no loaded `appsettings` file sets.
11. **Check the shape of the options.** Find the options classes that bind `KeyVault` and `FileSystem` sections (or the repo's equivalents), their validation attributes, and any `"TODO"` or placeholder defaults.

## Step 0 -- Report the audit and confirm

Present the audit before editing anything:

- the apps and the mode recommended for each;
- the discovered configuration contract: each key, its source and where each environment sets it;
- the secrets inventory, by key and file, with "in git history: yes/no" (no values);
- the code changes planned, file by file;
- the Umbrella API gaps that apply (see Step 4);
- the prerequisites from the Prerequisites section, each marked met, not met or unknown;
- the infrastructure settings the deployed environment must provide but the repo's IaC does not yet produce.

Ask the user to confirm the mode for each app, the development vault names (`KeyVault:DevelopmentVaultNames`), the SQL server and database names for the development connection string, and the development storage account. Do not guess resource names. Then apply Steps 1 to 9.

## Step 1 -- One credential

Replace every credential construction in the app with one `TokenCredential` built at the top of startup, and pass it to everything that talks to Azure: configuration, Blob Storage, data protection and health checks. See "Credential" in `references\code-templates.md`.

- Development: `new ChainedTokenCredential(new VisualStudioCredential(), new AzureCliCredential())`.
- Elsewhere: `new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)`. Use the `ManagedIdentityId` overload; the `string` constructor is obsolete (CS0618).
- Remove `DefaultAzureCredential` and any `AZURE_CLIENT_ID` setting or code. Remove `AZURE_CLIENT_ID` from launch profiles, pipelines and IaC app settings in this repo, and report any you cannot remove.
- Add `Azure.Identity` through the repo's package-management pattern if it is not already referenced.

## Step 2 -- Configuration layering

Load Key Vaults as configuration sources in startup, before anything reads the secrets. See "Configuration layering" in `references\code-templates.md`.

- **Development**: read `KeyVault:DevelopmentVaultNames` as a `string[]`, but use an empty list when `EF.IsDesignTime` is true. CI runs `dotnet ef migrations script`, which builds this host as Development with nobody signed in, and contacting a vault there fails the build. Add each non-blank name, in order, with `AddAzureKeyVault(new Uri($"https://{name}.vault.azure.net"), azureCredential)`. Later vaults override earlier ones, so the shared vault comes first and a branch vault second. If any vault was added, re-add `AddEnvironmentVariables()` and `AddCommandLine(args)` so environment variables (for example from an Aspire AppHost) and command-line arguments stay on top.
- **Not Development**: require `KeyVault:Name` and fail at startup with a clear message when it is missing. Add `AddAzureKeyVault(new Uri($"https://{keyVaultName}.vault.azure.net"), azureCredential)`.
- **Test hosts**: honour the test switch from Step 8, so test hosts never contact a vault. Refuse the switch on a deployed host (Step 8).
- Remove `GetDebugView()` calls and any code that logs, prints or returns configuration values. Report each one removed.
- Add `Azure.Extensions.AspNetCore.Configuration.Secrets` if it is not already referenced.

Keep the repo's existing structure. If startup is split into extension methods, put the layering where configuration is built (it must run before `builder.Build()` and before any options are read), and pass the credential and the vault names to the methods that need them.

## Step 3 -- Options classes

See "Options" in `references\code-templates.md`.

- **Key Vault options**: add `public IReadOnlyList<string> DevelopmentVaultNames { get; init; } = [];`. Use `IReadOnlyList<string>`, not an array (CA1819). Keep `Name`.
- **File system options** (Entra mode): add `[Required] public Uri AzureBlobServiceUri { get; init; } = null!;` and delete `AzureConnectionString`, including any `"TODO"` default. Remove the deleted key from every `appsettings*.json`, launch profile, pipeline variable file and test configuration override in this repo.
- Connection strings mode: keep the connection string property, and remove its value from every committed file.
- Keep the repo's existing options validation (`ValidateDataAnnotations().ValidateOnStart()`, `IValidatableUmbrellaOptions`, or similar). Do not add a second validation mechanism.

## Step 4 -- Blob Storage

Entra mode. See "Blob Storage" in `references\code-templates.md`.

- Build one `BlobServiceClient` from `FileSystem:AzureBlobServiceUri` and the shared credential: `new BlobServiceClient(options.AzureBlobServiceUri, azureCredential)`. Register it as a singleton and reuse it for the file provider, data protection and the health check.
- Replace every construction from a connection string, including Umbrella's file provider and data protection helpers.

Check which Umbrella APIs the consuming repo's Umbrella version has before choosing how. After `dotnet restore`, search the package XML docs in the NuGet cache: `%USERPROFILE%\.nuget\packages\umbrella.filesystem.azurestorage\<version>\lib\<tfm>\Umbrella.FileSystem.AzureStorage.xml` for `StorageServiceUri`, and `umbrella.aspnetcore.webutilities.dataprotection\<version>\lib\<tfm>\Umbrella.AspNetCore.WebUtilities.DataProtection.xml` for `PersistKeysToBlobStorageAndProtectWithKeyVault(`.

| Umbrella API | Versions with credential support | Older versions |
|---|---|---|
| `UmbrellaAzureBlobStorageFileProviderOptions` / `AddUmbrellaAzureBlobFileStorageProvider` (`Umbrella.FileSystem.AzureStorage`) | Set `StorageServiceClient` to the shared client (preferred), or `StorageServiceUri` with `StorageCredential`. Leave `StorageConnectionString` unset: validation requires exactly one of the three. | Only `StorageConnectionString`. Use the subclass in `references\code-templates.md`: it passes an endpoint-only connection string (`BlobEndpoint=<uri>`, which carries no secret) so the base class can initialize, then replaces the protected `ServiceClient` with the shared credential-based client. |
| Data protection helper (`Umbrella.AspNetCore.WebUtilities.DataProtection`) | `PersistKeysToBlobStorageAndProtectWithKeyVault(keyVaultName, blobServiceClient, azureCredential, container, keysFile, keyName)`, or its `Async` overload with a `CancellationToken`. | Only the connection-string `PersistKeysToBlobStorageAndProtectWithKeyVaultAsync`, which always uses `new DefaultAzureCredential()`. Stop calling it and use the Azure SDK chain in Step 5 directly. |

Prefer the Umbrella APIs when the repo's version has them. Do not upgrade Umbrella only for this unless the user agrees (use `umbrella-nuget-safe-upgrade`). Say in the report which path was used. If any other library in the app accepts only a connection string, say so in the report and use the direct Azure SDK equivalent. Never leave a secret in place to keep an API working.

Connection strings mode: leave the storage connection string code as it is, and make sure its value comes only from the branch development vault locally, and from the application vault or App Service settings when deployed.

## Step 5 -- Data protection

Outside Development, persist keys to Blob Storage and protect them with the application Key Vault, using the shared client and credential. See "Data protection" in `references\code-templates.md`.

- Keep the repo's existing container name, blob name, Key Vault key name and `SetApplicationName` value, so existing keys still load and existing cookies and tokens stay valid. Use `dpapi-keys`, `keys.xml` and `DataProtectionKey` only when the repo has no existing names.
- When the repo's Umbrella version has it (Step 4), use `PersistKeysToBlobStorageAndProtectWithKeyVault(keyVaultName, blobServiceClient, azureCredential, ...)`; it creates the container and an empty keys file when they are missing. Otherwise use the Azure SDK chain, and create the container if it does not exist.
- Fix discarded async calls (`_ = ...Async(...)`) on this path: call the synchronous method, or await it.
- Leave Development on the default local key ring unless the repo already does something else.
- For the Azure SDK chain, add `Azure.Extensions.AspNetCore.DataProtection.Blobs` and `Azure.Extensions.AspNetCore.DataProtection.Keys` if not referenced, and remove `Umbrella.AspNetCore.WebUtilities.DataProtection` if nothing else uses it.

## Step 6 -- SQL

Entra mode:

- Set the development connection string in `appsettings.Development.json` under the discovered key (default `ConnectionStrings:ApplicationDatabaseConnection`), in the exact format in `references\configuration-contract.md`: `Authentication=Active Directory Default`, with no `User Id` or `Password`.
- Remove the connection string from `appsettings.json` and every other committed file. Deployed environments supply it as an App Service setting.
- If the resolved `Microsoft.Data.SqlClient` is older than 5.x, raise it through the repo's package-management pattern (prefer `umbrella-nuget-safe-upgrade`). Replace `System.Data.SqlClient` usage.
- If the resolved `Microsoft.Data.SqlClient` is 7.0 or later, add the matching `Microsoft.Data.SqlClient.Extensions.Azure`: `1.0.0` for SqlClient 7.0.0 and 7.0.1, and the same version as SqlClient from 7.0.2, to the app project through the repo's package-management pattern. With central package management, put its `PackageVersion` in the same target-framework-conditioned group as the SqlClient version it must match, once per framework when they resolve different versions. When some target frameworks resolve SqlClient 7.0 or later and others resolve 5.x or 6.x, condition the app's `PackageReference` on the same target frameworks too: an unconditioned reference has no central version on the older targets and fails restore with NU1010. It needs no registration code. On 5.x and 6.x the Entra providers are in the core package, so do not add it there. See "SQL" in `references\code-templates.md`.
- Do not add a `SqlAuthenticationProvider` or token callback when the connection string already says `Active Directory Default`. `Active Directory Default` uses `DefaultAzureCredential` inside SqlClient: locally it finds the same Visual Studio or Azure CLI sign-in, and in App Service the system-assigned identity, because `AZURE_CLIENT_ID` is not set.

Connection strings mode: remove the connection string from every committed file. It comes from the branch development vault locally (secret `ConnectionStrings--<Name>`).

## Step 7 -- Health checks

See "Health checks" in `references\code-templates.md`.

- Blob Storage: `.AddAzureBlobStorage(_ => blobServiceClient, name: "Storage")`, with the shared client. Keep the repo's existing check name if it has one.
- Application vault (not Development): keep the existing Key Vault check and convert it to take the shared credential. If there is none, add `AddUmbrellaKeyVaultSecrets(keyVaultName, azureCredential)`.
- **Development: one `Umbrella.HealthChecks.KeyVault` check per development vault that was loaded**, with the package's extension method `AddUmbrellaKeyVaultSecrets(vaultName, azureCredential)`. Its default name is `Key Vault (<vault>.vault.azure.net)`. Register checks only for the vaults actually added in Step 2, so design-time and test hosts register none.
- SQL: keep the existing check. It uses the connection string, so it follows the change in Step 6.
- Keep the repo's existing tags, failure statuses and endpoint mappings.

Add `Umbrella.HealthChecks.KeyVault` through the repo's package-management pattern, on the same version line as its other `Umbrella.*` packages:

- Central package management: a `<PackageVersion Include="Umbrella.HealthChecks.KeyVault" Version="..." />` entry next to the other `Umbrella.*` entries, using the same version or property and the same target-framework conditions, and an unversioned `<PackageReference Include="Umbrella.HealthChecks.KeyVault" />` in the app project. No `Version=` in the `.csproj`.
- Shared-reference pattern: follow how the app's other `Umbrella.*` packages are referenced, with the same version source.

Run `dotnet restore` and confirm the package resolves at that version.

## Step 8 -- Test hosts

Test hosts must never contact a Key Vault or Azure resource unless a live-test project chose to.

- If tests run in the Development environment, the committed `KeyVault:DevelopmentVaultNames` makes the host load the development vaults, which needs a sign-in that CI does not have.
- If tests run in another environment, startup requires `KeyVault:Name`.

Use the repo's existing switch if it has one. Otherwise add the `KeyVault:Disabled` switch from "Test hosts" in `references\code-templates.md`:

- Startup reads it before `builder.Build()` and skips all vault loading and vault health checks when it is true.
- Each test factory sets it with `builder.UseSetting("KeyVault:Disabled", "true")`. A host setting reaches startup before `Build()`, and no `appsettings` file sets this key, so nothing overrides it.
- Startup throws when the switch is set on a deployed host. Detect the host from a variable the platform sets on every instance: `WEBSITE_INSTANCE_ID` on App Service, `CONTAINER_APP_NAME` on Container Apps, or the repo's own marker. Otherwise a deployed app with the switch set skips its vault, the vault health check and the shared data-protection key ring, and can still start if App Service supplies the other settings. Its instances then cannot read each other's cookies.
- Never set it in any `appsettings*.json`, App Service setting or pipeline variable.

Also make sure test configuration overrides supply `FileSystem:AzureBlobServiceUri` (for example the Azurite blob endpoint) instead of `FileSystem:AzureConnectionString`. A credential-based client cannot authenticate to Azurite: give the test host an Azurite-backed `BlobServiceClient` built from Azurite's well-known development connection string, which is public and not a secret. If the repo uses `umbrella-dotnet-configure-integration-test-isolation`, follow its override layer and record the change there.

Live-service test projects that deliberately read the development vaults may leave the switch off; report which ones do.

## Step 9 -- Configuration files and scripts

- `appsettings.Development.json`: the Entra connection string (Entra mode), `FileSystem:AzureBlobServiceUri`, `KeyVault:DevelopmentVaultNames` (an array, in load order), and no secrets. If the repo's pipeline writes this file, keep its key names and layout so the pipeline's output and the committed file agree.
- Every `appsettings*.json`: remove passwords, account keys, SAS tokens and third-party secrets. Keep non-secret settings (hosts, ports, sender addresses, feature flags). Keep secret keys absent rather than set to empty strings or `"TODO"`, so required-option validation reports a missing secret clearly.
- Mail and other third-party secrets stay ordinary configuration keys. Locally they become development vault secrets named with `--` (for example `Smtp--Password`). When deployed, infrastructure or the application vault supplies them. List each secret the development vault needs, by name, in the report; do not create them.
- User secrets: stop relying on them. Make any seeding script optional (it may still set personal overrides), and remove README steps that make it required. Leave `UserSecretsId` in place unless the user asks to remove it.
- Update the repo's README or developer setup docs: sign in with Visual Studio or `az login`, be on the network the development vaults allow, and nothing else is needed.

## Prerequisites (check and report, never perform)

Report each as met, not met or unknown. Check what the repo shows (IaC role assignments, SQL scripts, pipeline steps). Do not query Azure unless the user asks.

**Developers**

- Sign in with Visual Studio (Tools > Options > Azure Service Authentication) or `az login`, to the tenant that owns the resources.
- Work from the office or VPN network that the development vaults' firewalls allow.
- The developers' Entra group has:
  - **Key Vault Secrets Officer** on each development vault;
  - `db_owner` on the development database, through a contained user created from the group's **object ID**: `CREATE USER [<group name>] WITH SID = <objectId bytes>, TYPE = X;` then `ALTER ROLE db_owner ADD MEMBER [<group name>];`;
  - **Storage Blob Data Contributor** on the development storage account.

**Deployed app (system-assigned managed identity)**

- A contained database user created from the identity's **client ID** (application ID): `CREATE USER [<app name>] WITH SID = <clientId bytes>, TYPE = E;`, with `db_datareader` and `db_datawriter`. Add `db_ddladmin` only if the app applies migrations at startup.
- **Storage Blob Data Contributor** on the storage account.
- **Key Vault Secrets User** and **Key Vault Crypto User** on the application vault (secrets for configuration, the key for data protection).
- The data protection key (default `DataProtectionKey`) exists in the application vault.
- The SQL server has an Entra admin, and its firewall or network rules admit the App Service.

`<... bytes>` is the GUID as a `varbinary(16)` literal. Compute it with `SELECT CONVERT(varbinary(16), CAST('<guid>' AS uniqueidentifier));` and paste the `0x...` result.

**Infrastructure settings**

If the repo's IaC or pipelines do not yet produce a setting from `references\configuration-contract.md` for an environment, list exactly which setting, its value shape, and which role assignments are missing, so the infrastructure can be updated. Do not edit IaC in this skill unless the user asks.

## Rules

- Never print, log, copy or move a secret value. Refer to secrets by configuration key and Key Vault secret name only.
- Never create Azure resources, role assignments, database users or Key Vault secrets.
- Never leave a secret in a committed file or required in user secrets to keep a library working. Use the Azure SDK directly instead, and report the gap.
- Never guess resource names; take them from the repo or the user.
- Keep the repo's existing key names, container and blob names, data protection key and application names, health check names and tags.
- Keep `KeyVault:DevelopmentVaultNames` an array, loaded in order, Development only.
- Recommend rotating every credential found in git history. Removing it from the files does not remove it from history.

## Validation

```powershell
dotnet restore
dotnet build --no-restore
dotnet test --no-build
```

On the .NET 10 SDK, `dotnet test` runs Microsoft Testing Platform projects only when `global.json` contains `"test": { "runner": "Microsoft.Testing.Platform" }`; without it, use `dotnet run --project "<TestProject>"`.

Then:

1. `dotnet ef migrations script --idempotent --project <DataProject> --startup-project <AppProject>` (or the repo's CI command) runs with nobody signed in. If it can, run it from a shell where `az account show` fails, or with network access to the vaults blocked.
2. Grep the repo for `Password=`, `Pwd=`, `AccountKey=`, `SharedAccessSignature=`, `sig=`, `AzureConnectionString`, `DefaultAzureCredential`, `AZURE_CLIENT_ID` and `GetDebugView`. Only expected matches remain (for example the Azurite development connection string in test code), each listed in the report.
3. If the developer is signed in and on the allowed network, run the app in Development and check the health endpoint: the SQL, `Storage` and `Key Vault (<vault>.vault.azure.net)` checks are healthy. If they are not, report what the check said; most failures are missing roles or firewall rules from the Prerequisites.
4. `dotnet list <AppProject> package --include-transitive` shows `Umbrella.HealthChecks.KeyVault` at the repo's Umbrella version and `Microsoft.Data.SqlClient` 5.x or later for every target framework. Where `Microsoft.Data.SqlClient` is 7.0 or later, `Microsoft.Data.SqlClient.Extensions.Azure` is listed at the matching version (`1.0.0` for SqlClient 7.0.0 and 7.0.1, otherwise the same version). Where it is 5.x or 6.x, the extension package is not listed. A build does not catch a missing extension package: only this check, or a real Entra connection in check 3, does.
5. Startup refuses the test switch on a deployed host. Run the app with `ASPNETCORE_ENVIRONMENT=Production`, `KeyVault__Disabled=true` and the deployed-host variable from Step 8 (for example `WEBSITE_INSTANCE_ID=local-check`), and confirm startup stops with the `KeyVault:Disabled` error before it contacts anything.

## Analyzer compatibility

Build the changed projects with their installed analyzers enabled. Treat diagnostics introduced by the changed code (CA1819, CS0618, IDE0058 discarded results and Umbrella `UA*` rules) as defects in this workflow.

## Related skills

- `umbrella-nuget-safe-upgrade`: move the Umbrella version line or `Microsoft.Data.SqlClient` before this migration when needed.
- `umbrella-dotnet-configure-integration-test-isolation`: the override layer test hosts use; record the Key Vault switch and blob override there.
- `umbrella-dotnet-audit-server-bootstrap`: review the rest of the startup code afterwards.

## References

- `references\configuration-contract.md`
- `references\code-templates.md`

## Output

Report:

- the mode chosen for each app, and the configuration contract used: each key, its source (repo file or default) and where each environment sets it;
- files changed, grouped by step;
- secrets removed, by key and file (no values), and **which credentials were ever committed to git and must be rotated**: SQL passwords, storage account keys (rotate the key and regenerate any SAS), and third-party API keys and passwords. Rotate them even though they are now gone from the files;
- the Key Vault secrets each development vault needs, by secret name (`Section--Key`), for the team to create;
- for the blob file provider and data protection, whether the Umbrella credential APIs or the workaround for older versions was used (Step 4), and any other connection-string-only library found;
- the test host switch and blob override, and any live-test project that still reads the vaults;
- prerequisites, each met, not met or unknown, and the infrastructure settings and role assignments still missing;
- validation results, including the design-time `dotnet ef` run and the secret grep.
