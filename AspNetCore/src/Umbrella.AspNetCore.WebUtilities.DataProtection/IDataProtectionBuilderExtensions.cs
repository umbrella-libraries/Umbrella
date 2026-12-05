using System.Text;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CommunityToolkit.Diagnostics;
using Microsoft.AspNetCore.DataProtection;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for the <see cref="IDataProtectionBuilder"/> type.
/// </summary>
public static class IDataProtectionBuilderExtensions
{
	private const string EmptyKeyRepositoryXml =
		"""
		<?xml version="1.0" encoding="utf-8"?>
		<repository>
		</repository>
		""";

	/// <summary>
	/// Persists the data protection keys to Azure Blob Storage and protects them with Azure Key Vault.
	/// </summary>
	/// <param name="builder">The <see cref="IDataProtectionBuilder"/> instance.</param>
	/// <param name="keyVaultName">The name of the Azure Key Vault.</param>
	/// <param name="storageConnectionString">The connection string for the Azure Blob Storage.</param>
	/// <param name="dpapiKeysContainerName">The name of the container in Azure Blob Storage to store the keys.</param>
	/// <param name="keysFileName">The name of the file in the container to store the keys.</param>
	/// <returns>The <see cref="IDataProtectionBuilder"/> instance.</returns>
	/// <remarks>
	/// <para>
	/// The specified Azure Blob Storage container will be created if it does not already exist.
	/// The keys file will also be created if it does not already exist in the container with an empty repository element.
	/// </para>
	/// <para>
	/// The keys are protected with the Key Vault key named <c>DataProtectionKey</c>, using a <see cref="DefaultAzureCredential"/>.
	/// To use Microsoft Entra ID for Blob Storage and choose the credential, use
	/// <see cref="PersistKeysToBlobStorageAndProtectWithKeyVault(IDataProtectionBuilder, string, BlobServiceClient, TokenCredential, string, string, string)"/>
	/// or its asynchronous equivalent instead.
	/// </para>
	/// </remarks>
	public static async Task<IDataProtectionBuilder> PersistKeysToBlobStorageAndProtectWithKeyVaultAsync(
		this IDataProtectionBuilder builder,
		string? keyVaultName,
		string? storageConnectionString,
		string dpapiKeysContainerName = "dpapi-keys",
		string keysFileName = "keys.xml")
	{
		Guard.IsNotNull(builder);
		Guard.IsNotNullOrEmpty(keyVaultName);
		Guard.IsNotNullOrEmpty(storageConnectionString);

		BlobServiceClient serviceClient = new(storageConnectionString);
		BlobContainerClient container = serviceClient.GetBlobContainerClient(dpapiKeysContainerName);
		BlobClient blobClient = container.GetBlobClient(keysFileName);

		_ = await container.CreateIfNotExistsAsync().ConfigureAwait(false);

		if (!await blobClient.ExistsAsync().ConfigureAwait(false))
		{
			_ = await blobClient.UploadAsync(new MemoryStream(Encoding.UTF8.GetBytes(EmptyKeyRepositoryXml), false), true).ConfigureAwait(false);
		}

		return builder
			.PersistKeysToAzureBlobStorage(blobClient)
			.ProtectKeysWithAzureKeyVault(new Uri($"https://{keyVaultName}.vault.azure.net/keys/DataProtectionKey"), new DefaultAzureCredential());
	}

	/// <summary>
	/// Persists the data protection keys to Azure Blob Storage using the specified <paramref name="blobServiceClient"/>, and protects
	/// them with a key in Azure Key Vault using the specified <paramref name="credential"/>.
	/// </summary>
	/// <param name="builder">The <see cref="IDataProtectionBuilder"/> instance.</param>
	/// <param name="keyVaultName">The name of the Azure Key Vault in the Azure public cloud, for example <c>indyrecords-kv</c>.</param>
	/// <param name="blobServiceClient">
	/// The client for the Blob service that stores the keys, for example <c>new BlobServiceClient(blobServiceUri, credential)</c>.
	/// </param>
	/// <param name="credential">The credential used to authenticate with Azure Key Vault.</param>
	/// <param name="dpapiKeysContainerName">The name of the container in Azure Blob Storage to store the keys.</param>
	/// <param name="keysFileName">The name of the file in the container to store the keys.</param>
	/// <param name="keyName">The name of the key in Azure Key Vault used to protect the keys.</param>
	/// <returns>The <see cref="IDataProtectionBuilder"/> instance.</returns>
	/// <remarks>
	/// <para>
	/// The specified Azure Blob Storage container will be created if it does not already exist.
	/// The keys file will also be created if it does not already exist in the container with an empty repository element.
	/// </para>
	/// <para>
	/// The identity used by <paramref name="blobServiceClient"/> needs a role such as Storage Blob Data Contributor on the storage account.
	/// The identity used by <paramref name="credential"/> needs a role such as Key Vault Crypto User on the Key Vault, which must contain
	/// a key named <paramref name="keyName"/>.
	/// </para>
	/// <para>
	/// This method makes blocking calls to Azure Blob Storage, so that it can be used while services are being registered.
	/// Use <see cref="PersistKeysToBlobStorageAndProtectWithKeyVaultAsync(IDataProtectionBuilder, string, BlobServiceClient, TokenCredential, string, string, string, CancellationToken)"/>
	/// where the call can be awaited.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="builder"/>, <paramref name="keyVaultName"/>, <paramref name="blobServiceClient"/> or <paramref name="credential"/> is null.</exception>
	/// <exception cref="ArgumentException">
	/// Thrown if <paramref name="keyVaultName"/> is empty or whitespace or contains characters other than letters, digits and hyphens,
	/// or <paramref name="dpapiKeysContainerName"/>, <paramref name="keysFileName"/> or <paramref name="keyName"/> is empty or whitespace.
	/// </exception>
	public static IDataProtectionBuilder PersistKeysToBlobStorageAndProtectWithKeyVault(
		this IDataProtectionBuilder builder,
		string keyVaultName,
		BlobServiceClient blobServiceClient,
		TokenCredential credential,
		string dpapiKeysContainerName = "dpapi-keys",
		string keysFileName = "keys.xml",
		string keyName = "DataProtectionKey")
	{
		Uri keyIdentifier = ValidateAndCreateKeyIdentifier(builder, keyVaultName, blobServiceClient, credential, dpapiKeysContainerName, keysFileName, keyName);

		BlobContainerClient container = blobServiceClient.GetBlobContainerClient(dpapiKeysContainerName);
		BlobClient blobClient = container.GetBlobClient(keysFileName);

		_ = container.CreateIfNotExists();

		if (!blobClient.Exists())
		{
			try
			{
				using var stream = new MemoryStream(Encoding.UTF8.GetBytes(EmptyKeyRepositoryXml), false);
				_ = blobClient.Upload(stream, overwrite: false);
			}
			catch (RequestFailedException exc) when (exc.ErrorCode == BlobErrorCode.BlobAlreadyExists)
			{
				// Another instance created the file first.
			}
		}

		return builder
			.PersistKeysToAzureBlobStorage(blobClient)
			.ProtectKeysWithAzureKeyVault(keyIdentifier, credential);
	}

	/// <summary>
	/// Persists the data protection keys to Azure Blob Storage using the specified <paramref name="blobServiceClient"/>, and protects
	/// them with a key in Azure Key Vault using the specified <paramref name="credential"/>.
	/// </summary>
	/// <param name="builder">The <see cref="IDataProtectionBuilder"/> instance.</param>
	/// <param name="keyVaultName">The name of the Azure Key Vault in the Azure public cloud, for example <c>indyrecords-kv</c>.</param>
	/// <param name="blobServiceClient">
	/// The client for the Blob service that stores the keys, for example <c>new BlobServiceClient(blobServiceUri, credential)</c>.
	/// </param>
	/// <param name="credential">The credential used to authenticate with Azure Key Vault.</param>
	/// <param name="dpapiKeysContainerName">The name of the container in Azure Blob Storage to store the keys.</param>
	/// <param name="keysFileName">The name of the file in the container to store the keys.</param>
	/// <param name="keyName">The name of the key in Azure Key Vault used to protect the keys.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>The <see cref="IDataProtectionBuilder"/> instance.</returns>
	/// <remarks>
	/// <para>
	/// The specified Azure Blob Storage container will be created if it does not already exist.
	/// The keys file will also be created if it does not already exist in the container with an empty repository element.
	/// </para>
	/// <para>
	/// The identity used by <paramref name="blobServiceClient"/> needs a role such as Storage Blob Data Contributor on the storage account.
	/// The identity used by <paramref name="credential"/> needs a role such as Key Vault Crypto User on the Key Vault, which must contain
	/// a key named <paramref name="keyName"/>.
	/// </para>
	/// <para>
	/// Await the returned task before the application is built. A discarded task lets startup continue before the keys are configured,
	/// and hides any exception it throws.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException">Thrown if <paramref name="builder"/>, <paramref name="keyVaultName"/>, <paramref name="blobServiceClient"/> or <paramref name="credential"/> is null.</exception>
	/// <exception cref="ArgumentException">
	/// Thrown if <paramref name="keyVaultName"/> is empty or whitespace or contains characters other than letters, digits and hyphens,
	/// or <paramref name="dpapiKeysContainerName"/>, <paramref name="keysFileName"/> or <paramref name="keyName"/> is empty or whitespace.
	/// </exception>
	public static async Task<IDataProtectionBuilder> PersistKeysToBlobStorageAndProtectWithKeyVaultAsync(
		this IDataProtectionBuilder builder,
		string keyVaultName,
		BlobServiceClient blobServiceClient,
		TokenCredential credential,
		string dpapiKeysContainerName = "dpapi-keys",
		string keysFileName = "keys.xml",
		string keyName = "DataProtectionKey",
		CancellationToken cancellationToken = default)
	{
		Uri keyIdentifier = ValidateAndCreateKeyIdentifier(builder, keyVaultName, blobServiceClient, credential, dpapiKeysContainerName, keysFileName, keyName);

		BlobContainerClient container = blobServiceClient.GetBlobContainerClient(dpapiKeysContainerName);
		BlobClient blobClient = container.GetBlobClient(keysFileName);

		_ = await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

		if (!await blobClient.ExistsAsync(cancellationToken).ConfigureAwait(false))
		{
			try
			{
				using var stream = new MemoryStream(Encoding.UTF8.GetBytes(EmptyKeyRepositoryXml), false);
				_ = await blobClient.UploadAsync(stream, overwrite: false, cancellationToken).ConfigureAwait(false);
			}
			catch (RequestFailedException exc) when (exc.ErrorCode == BlobErrorCode.BlobAlreadyExists)
			{
				// Another instance created the file first.
			}
		}

		return builder
			.PersistKeysToAzureBlobStorage(blobClient)
			.ProtectKeysWithAzureKeyVault(keyIdentifier, credential);
	}

	private static Uri ValidateAndCreateKeyIdentifier(
		IDataProtectionBuilder builder,
		string keyVaultName,
		BlobServiceClient blobServiceClient,
		TokenCredential credential,
		string dpapiKeysContainerName,
		string keysFileName,
		string keyName)
	{
		Guard.IsNotNull(builder);
		Guard.IsNotNullOrWhiteSpace(keyVaultName);
		Guard.IsNotNull(blobServiceClient);
		Guard.IsNotNull(credential);
		Guard.IsNotNullOrWhiteSpace(dpapiKeysContainerName);
		Guard.IsNotNullOrWhiteSpace(keysFileName);
		Guard.IsNotNullOrWhiteSpace(keyName);

		keyVaultName = keyVaultName.Trim();

		if (!keyVaultName.All(x => x is '-' || char.IsAsciiLetterOrDigit(x)))
			ThrowHelper.ThrowArgumentException(nameof(keyVaultName), $"The Key Vault name '{keyVaultName}' must contain only letters, digits and hyphens.");

		return new Uri($"https://{keyVaultName}.vault.azure.net/keys/{Uri.EscapeDataString(keyName.Trim())}");
	}
}
