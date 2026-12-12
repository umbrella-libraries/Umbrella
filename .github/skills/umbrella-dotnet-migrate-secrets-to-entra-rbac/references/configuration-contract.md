# Configuration Contract

The keys below are what the deployed environment and the committed development settings provide. Use these names exactly unless the consuming repo's own infrastructure, pipeline or `appsettings` files use different ones (Preflight step 3). In that case use the repo's names and report the difference.

Environment variables and App Service settings use `__` for the section separator: `KeyVault__Name` is `KeyVault:Name`.

## Keys

| Key | Type | Development | Deployed | Notes |
|---|---|---|---|---|
| `KeyVault:Name` | `string` | Not used | App Service setting `KeyVault__Name` | The application Key Vault. Loaded as a configuration source only outside Development. Required there. Also used for the data protection key URI. |
| `KeyVault:DevelopmentVaultNames` | `string[]` (JSON array) | Committed in `appsettings.Development.json` | Not used | Development vault names, loaded **in order**: the shared or integration vault first, then any branch vault. Later vaults win. Not secret. Usually one entry; two only in connection strings mode. |
| `ConnectionStrings:ApplicationDatabaseConnection` | `string` | Committed in `appsettings.Development.json` (Entra mode) | App Service setting or connection string | Default key name; use the repo's actual key. Entra format below. No `User Id` or `Password`. |
| `FileSystem:AzureBlobServiceUri` | `Uri` | Committed in `appsettings.Development.json` | App Service setting `FileSystem__AzureBlobServiceUri` | For example `https://<account>.blob.core.windows.net/`. **Replaces** `FileSystem:AzureConnectionString`, which is removed from options classes and every settings file. |
| Mail and other third-party secrets | as before | Development vault secrets | Supplied by infrastructure or the application vault | Ordinary configuration keys; only where the value comes from changes. Never in committed JSON. |

## Entra SQL connection string

```text
Server=tcp:<server>.database.windows.net,1433;Initial Catalog=<db>;Authentication=Active Directory Default;MultipleActiveResultSets=True;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;
```

- No `User Id`, `Password`, `UID` or `PWD`.
- Requires `Microsoft.Data.SqlClient` 5.x or later. From 7.0, also `Microsoft.Data.SqlClient.Extensions.Azure` at the matching version (`1.0.0` for SqlClient 7.0.0 and 7.0.1, the same version as SqlClient from 7.0.2); without it the first connection throws `Cannot find an authentication provider for 'ActiveDirectoryDefault'`.
- Keep any extra keywords the repo already relies on (for example `Application Name`) unless they conflict.

## `appsettings.Development.json` shape (Entra mode)

```json
{
	"ConnectionStrings": {
		"ApplicationDatabaseConnection": "Server=tcp:indyrecords-dev-sql.database.windows.net,1433;Initial Catalog=indyrecords-dev;Authentication=Active Directory Default;MultipleActiveResultSets=True;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;"
	},
	"FileSystem": {
		"AzureBlobServiceUri": "https://indyrecordsdevstorage.blob.core.windows.net/"
	},
	"KeyVault": {
		"DevelopmentVaultNames": [ "indyrecords-dev-kv" ]
	}
}
```

In connection strings mode, `ConnectionStrings` and the storage connection string are absent from this file. `KeyVault:DevelopmentVaultNames` lists two vaults: `[ "indyrecords-dev-kv", "indyrecords-dev-feature-kv" ]`. The second (branch) vault holds the connection strings as secrets.

If the repo's pipeline writes this file, its output is authoritative. Match its layout and key order so a regenerated file produces no diff.

## Key Vault secret names

Key Vault secret names allow only letters, digits and hyphens. Use `--` for the section separator:

| Configuration key | Environment variable | Key Vault secret |
|---|---|---|
| `Smtp:Password` | `Smtp__Password` | `Smtp--Password` |
| `ConnectionStrings:ApplicationDatabaseConnection` | `ConnectionStrings__ApplicationDatabaseConnection` | `ConnectionStrings--ApplicationDatabaseConnection` |
| `CatalogueApi:ApiKey` | `CatalogueApi__ApiKey` | `CatalogueApi--ApiKey` |

`:`, `.` and `__` separators all become `--`. The default Key Vault configuration provider maps `--` back to `:` only. So a key whose segment contains a `.` (for example `Mail.Settings:Password`) does not round-trip: rename the section, or report it so the team can decide.

## Modes

| | Entra mode | Connection strings mode |
|---|---|---|
| SQL locally | Entra connection string in `appsettings.Development.json` | Classic connection string as secret `ConnectionStrings--<Name>` in the branch vault |
| Blob locally | `FileSystem:AzureBlobServiceUri` in `appsettings.Development.json` | Storage connection string as a secret in the branch vault |
| `KeyVault:DevelopmentVaultNames` | `[ "<shared>" ]` | `[ "<shared>", "<branch>" ]` |
| App code | Shared `TokenCredential` for SQL (through the connection string) and Blob | Same, except SQL and Blob clients are built from connection strings |
| Deployed | App Service settings above, managed identity | Connection strings from the application vault or App Service settings |

## Role and identity summary

| Principal | Scope | Role or permission |
|---|---|---|
| Developers' Entra group | Each development vault | Key Vault Secrets Officer |
| Developers' Entra group | Development database | Contained user `WITH SID = <objectId bytes>, TYPE = X`, `db_owner` |
| Developers' Entra group | Development storage account | Storage Blob Data Contributor |
| App's system-assigned identity | Application database | Contained user `WITH SID = <clientId bytes>, TYPE = E`, `db_datareader`, `db_datawriter` |
| App's system-assigned identity | Storage account | Storage Blob Data Contributor |
| App's system-assigned identity | Application vault | Key Vault Secrets User, Key Vault Crypto User |
