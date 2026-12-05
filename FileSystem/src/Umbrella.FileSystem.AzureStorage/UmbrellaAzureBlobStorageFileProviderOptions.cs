using Azure.Core;
using Azure.Storage.Blobs;
using CommunityToolkit.Diagnostics;
using Umbrella.FileSystem.Abstractions;
using Umbrella.Utilities.Options.Abstractions;

namespace Umbrella.FileSystem.AzureStorage;

/// <summary>
/// The options for the UmbrellaAzureBlobStorageFileProvider.
/// </summary>
/// <remarks>
/// Set exactly one way of reaching the storage account:
/// <list type="bullet">
/// <item><see cref="StorageConnectionString"/>, which usually contains an account key or SAS token;</item>
/// <item><see cref="StorageServiceUri"/> with <see cref="StorageCredential"/>, to authenticate with Microsoft Entra ID and Azure RBAC, with no secret in configuration;</item>
/// <item><see cref="StorageServiceClient"/>, an existing client, for example one shared with health checks and data protection.</item>
/// </list>
/// </remarks>
public class UmbrellaAzureBlobStorageFileProviderOptions : UmbrellaFileStorageProviderOptionsBase, ISanitizableUmbrellaOptions, IValidatableUmbrellaOptions
{
	/// <summary>
	/// Gets or sets the connection string for the Azure storage account in which the blobs will be stored.
	/// </summary>
	/// <remarks>
	/// Leave this unset when <see cref="StorageServiceUri"/> or <see cref="StorageServiceClient"/> is set.
	/// </remarks>
	public string? StorageConnectionString { get; set; }

	/// <summary>
	/// Gets or sets the URI of the Blob service of the Azure storage account in which the blobs will be stored,
	/// for example <c>https://indyrecords.blob.core.windows.net/</c>.
	/// </summary>
	/// <remarks>
	/// Requires <see cref="StorageCredential"/>. The identity the credential authenticates as needs a role such as
	/// Storage Blob Data Contributor on the storage account.
	/// </remarks>
	public Uri? StorageServiceUri { get; set; }

	/// <summary>
	/// Gets or sets the credential used to authenticate with the Blob service at <see cref="StorageServiceUri"/>,
	/// for example a managed identity credential.
	/// </summary>
	public TokenCredential? StorageCredential { get; set; }

	/// <summary>
	/// Gets or sets an existing <see cref="BlobServiceClient"/> to use for the Azure storage account in which the blobs will be stored.
	/// </summary>
	/// <remarks>
	/// Use this to share one client with other services, or to configure <see cref="BlobClientOptions"/>.
	/// </remarks>
	public BlobServiceClient? StorageServiceClient { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to cache the result of calls which check if a Blob container exists.
	/// This is to improve efficiency by preventing repeated redundant calls out to the Azure Storage service when in reality
	/// we only need to make this call once per container. Defaults to <see langword="true" />.
	/// </summary>
	public bool CacheContainerResolutions { get; set; } = true;

	/// <summary>
	/// Sanitizes this instance.
	/// </summary>
	/// <remarks>
	/// Trims <see cref="StorageConnectionString"/>, and clears it when it is empty or whitespace, which is how configuration binding
	/// supplies a key that is present but has no value.
	/// </remarks>
	public void Sanitize() => StorageConnectionString = string.IsNullOrWhiteSpace(StorageConnectionString) ? null : StorageConnectionString!.Trim();

	/// <summary>
	/// Validates this instance.
	/// </summary>
	/// <exception cref="ArgumentException">
	/// Thrown if none, or more than one, of <see cref="StorageConnectionString"/>, <see cref="StorageServiceUri"/> and
	/// <see cref="StorageServiceClient"/> is set; if <see cref="StorageServiceUri"/> is not an absolute URI or is set without
	/// <see cref="StorageCredential"/>; or if <see cref="StorageCredential"/> is set without <see cref="StorageServiceUri"/>.
	/// </exception>
	public void Validate()
	{
		int count = (string.IsNullOrWhiteSpace(StorageConnectionString) ? 0 : 1) + (StorageServiceUri is null ? 0 : 1) + (StorageServiceClient is null ? 0 : 1);

		if (count is not 1)
			ThrowHelper.ThrowArgumentException($"Exactly one of {nameof(StorageConnectionString)}, {nameof(StorageServiceUri)} or {nameof(StorageServiceClient)} must be set.");

		if (StorageServiceUri is not null)
		{
			Guard.IsTrue(StorageServiceUri.IsAbsoluteUri, nameof(StorageServiceUri), "The storage service URI must be an absolute URI.");

			if (StorageCredential is null)
				ThrowHelper.ThrowArgumentException(nameof(StorageCredential), $"{nameof(StorageCredential)} must be set when {nameof(StorageServiceUri)} is set.");
		}
		else if (StorageCredential is not null)
		{
			ThrowHelper.ThrowArgumentException(nameof(StorageCredential), $"{nameof(StorageCredential)} is only used with {nameof(StorageServiceUri)}.");
		}
	}
}
