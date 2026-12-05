using System.Collections.Concurrent;
using System.Diagnostics;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Umbrella.FileSystem.Abstractions;
using Umbrella.FileSystem.AzureStorage.Extensions;
using Umbrella.Utilities.Extensions;
using Umbrella.Utilities.Mime.Abstractions;
using Umbrella.Utilities.TypeConverters.Abstractions;

namespace Umbrella.FileSystem.AzureStorage;

/// <summary>
/// An implementation of <see cref="UmbrellaFileStorageProvider{TFileInfo, TOptions}"/> which uses Azure Blob Storage as the underlying storage mechanism.
/// </summary>
/// <seealso cref="UmbrellaAzureBlobStorageFileProvider{UmbrellaAzureBlobStorageFileProviderOptions}" />
public class UmbrellaAzureBlobStorageFileProvider : UmbrellaAzureBlobStorageFileProvider<UmbrellaAzureBlobStorageFileProviderOptions>
{
	/// <summary>
	/// Initializes a new instance of the <see cref="UmbrellaAzureBlobStorageFileProvider"/> class.
	/// </summary>
	/// <param name="loggerFactory">The logger factory.</param>
	/// <param name="mimeTypeUtility">The MIME type utility.</param>
	/// <param name="genericTypeConverter">The generic type converter.</param>
	/// <param name="authorizationHandlerRegistry">The authorization handler registry.</param>
	public UmbrellaAzureBlobStorageFileProvider(
		ILoggerFactory loggerFactory,
		IMimeTypeUtility mimeTypeUtility,
		IGenericTypeConverter genericTypeConverter,
		IUmbrellaFileAuthorizationHandlerRegistry authorizationHandlerRegistry)
		: base(loggerFactory, mimeTypeUtility, genericTypeConverter, authorizationHandlerRegistry)
	{
	}
}

/// <summary>
/// An implementation of <see cref="UmbrellaFileStorageProvider{TFileInfo, TOptions}"/> which uses Azure Blob Storage as the underlying storage mechanism.
/// </summary>
/// <typeparam name="TOptions">The type of the provider options.</typeparam>
/// <seealso cref="UmbrellaAzureBlobStorageFileProvider{UmbrellaAzureBlobStorageFileProviderOptions}" />
public class UmbrellaAzureBlobStorageFileProvider<TOptions> : UmbrellaFileStorageProvider<UmbrellaAzureBlobFileInfo, TOptions>, IUmbrellaAzureBlobFileStorageProvider, IDisposable
	where TOptions : UmbrellaAzureBlobStorageFileProviderOptions
{
	#region Constants
	private const string DirectorySeparator = "/";
	#endregion

	#region Private Static Members
	private static readonly char[] _directorySeparatorArray = ['/'];

	/// <summary>
	/// Azure guarantees a deleted container name cannot be reused for at least 30 seconds. Reads of blobs inside a
	/// container deleted by this provider are suppressed for that period because the blobs can continue to report as
	/// existing until the asynchronous deletion completes.
	/// </summary>
	private static readonly long _containerDeletionSuppressionTicks = 30 * Stopwatch.Frequency;
	#endregion

	#region Private Members
	private readonly SemaphoreSlim _containerCacheLock = new(1, 1);
	private readonly ConcurrentDictionary<string, long> _containerDeletionSuppressions = new();
	#endregion

	#region Protected Properties
	/// <summary>
	/// Gets the service client.
	/// </summary>
	protected BlobServiceClient ServiceClient { get; set; } = null!;

	/// <summary>
	/// Gets the container resolution cache.
	/// </summary>
	protected ConcurrentDictionary<string, bool>? ContainerResolutionCache { get; set; }
	#endregion

	#region Constructors
	/// <summary>
	/// Initializes a new instance of the <see cref="UmbrellaAzureBlobStorageFileProvider{TOptions}"/> class.
	/// </summary>
	/// <param name="loggerFactory">The logger factory.</param>
	/// <param name="mimeTypeUtility">The MIME type utility.</param>
	/// <param name="genericTypeConverter">The generic type converter.</param>
	/// <param name="authorizationHandlerRegistry">The authorization handler registry.</param>
	public UmbrellaAzureBlobStorageFileProvider(
		ILoggerFactory loggerFactory,
		IMimeTypeUtility mimeTypeUtility,
		IGenericTypeConverter genericTypeConverter,
		IUmbrellaFileAuthorizationHandlerRegistry authorizationHandlerRegistry)
		: base(loggerFactory.CreateLogger<UmbrellaAzureBlobStorageFileProvider>(), loggerFactory, mimeTypeUtility, genericTypeConverter, authorizationHandlerRegistry)
	{
	}
	#endregion

	#region IUmbrellaAzureBlobStorageFileProvider Members
	/// <inheritdoc />
	/// <exception cref="UmbrellaFileSystemException">There has been a problem clearing the container resolution cache.</exception>
	public void ClearContainerResolutionCache()
	{
		try
		{
			ContainerResolutionCache?.Clear();
			_containerDeletionSuppressions.Clear();
		}
		catch (Exception exc) when (exc is not OperationCanceledException && Logger.WriteError(exc))
		{
			throw new UmbrellaFileSystemException("There has been a problem clearing the container resolution cache.", exc);
		}
	}
	#endregion

	/// <inheritdoc />
	public async Task DeleteDirectoryAsync(string subpath, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		Guard.IsNotNullOrWhiteSpace(subpath);

		try
		{
			string cleanedPath = SanitizeSubPathCore(subpath);

			if (Logger.IsEnabled(LogLevel.Debug))
				Logger.WriteDebug(new { subpath, cleanedPath }, "Directory");

			string[] parts = cleanedPath.Split(_directorySeparatorArray, StringSplitOptions.RemoveEmptyEntries);

			string containerName = UmbrellaAzureBlobStorageFileProvider<TOptions>.NormalizeContainerName(parts[0]);

			BlobContainerClient container = ServiceClient.GetBlobContainerClient(containerName);

			if (!await container.ExistsAsync(cancellationToken).ConfigureAwait(false))
			{
				await DeleteDirectoryMetadataAsync(cleanedPath, cancellationToken).ConfigureAwait(false);
				return;
			}

			if (parts.Length == 1)
			{
				// Just delete the container
				_ = await container.DeleteIfExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

				// Azure removes the container asynchronously, so blobs inside it can continue to report as existing
				// for a period after this call returns. Suppress reads of them until the reuse window has elapsed.
				await SuppressContainerAsync(containerName, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				List<BlobClient> lstBlob = await container.GetBlobsByDirectoryAsync(string.Join(DirectorySeparator, parts.Skip(1)), false, cancellationToken: cancellationToken).ConfigureAwait(false);

				foreach (BlobClient blob in lstBlob)
				{
					_ = await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken).ConfigureAwait(false);
				}
			}

			await DeleteDirectoryMetadataAsync(cleanedPath, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exc) when (exc is not OperationCanceledException && Logger.WriteError(exc, new { subpath }))
		{
			throw new UmbrellaFileSystemException("There has been a problem deleting the specified directory.", exc);
		}
	}

	/// <inheritdoc />
	public async Task<IReadOnlyCollection<IUmbrellaFileInfo>> EnumerateDirectoryAsync(string subpath, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		Guard.IsNotNullOrWhiteSpace(subpath);

		try
		{
			string cleanedPath = SanitizeSubPathCore(subpath);

			if (Logger.IsEnabled(LogLevel.Debug))
				Logger.WriteDebug(new { subpath, cleanedPath }, "Directory");

			string[] parts = cleanedPath.Split(_directorySeparatorArray, StringSplitOptions.RemoveEmptyEntries);

			string containerName = UmbrellaAzureBlobStorageFileProvider<TOptions>.NormalizeContainerName(parts[0]);

			BlobContainerClient container = ServiceClient.GetBlobContainerClient(containerName);

			// Keep enumeration consistent with GetAsync and ExistsAsync while the container is being deleted.
			if (IsContainerSuppressed(containerName))
				return Array.Empty<IUmbrellaFileInfo>();

			if (!await container.ExistsAsync(cancellationToken).ConfigureAwait(false))
				return Array.Empty<IUmbrellaFileInfo>();

			List<BlobClient> lstBlob = await container.GetBlobsByDirectoryAsync(string.Join(DirectorySeparator, parts.Skip(1)), cancellationToken: cancellationToken).ConfigureAwait(false);

			UmbrellaAzureBlobFileInfo[] files = lstBlob.Select(x => new UmbrellaAzureBlobFileInfo(FileInfoLoggerInstance, MimeTypeUtility, GenericTypeConverter, SanitizeSubPathCore($"/{parts[0]}/{x.Name}"), this, AuthorizeAsync, x, false, MetadataProvider, MetadataNamespace)).ToArray();

			var lstResult = new List<UmbrellaAzureBlobFileInfo>();

			foreach (var file in files)
			{
				await file.InitializeAsync(cancellationToken).ConfigureAwait(false);

				if (await AuthorizeAsync(file, UmbrellaFileOperationType.Read, cancellationToken).ConfigureAwait(false))
					lstResult.Add(file);
				else
					_ = Logger.WriteWarning(state: new { file.SubPath }, message: "File access failed.");
			}

			return lstResult;
		}
		catch (Exception exc) when (exc is not OperationCanceledException && Logger.WriteError(exc, new { subpath }))
		{
			throw new UmbrellaFileSystemException("There has been a problem enumerating the files in the specified directory.", exc);
		}
	}

	/// <inheritdoc />
	protected override IUmbrellaFileMetadataProvider CreateDefaultMetadataProvider() => new UmbrellaAzureBlobFileMetadataProvider(GenericTypeConverter);

	/// <inheritdoc />
	protected override Task<bool> AuthorizeMissingFileDeletionAsync(IUmbrellaFileInfo fileInfo, CancellationToken cancellationToken)
		{
		Guard.IsNotNull(fileInfo);
		return ((UmbrellaAzureBlobFileInfo)fileInfo).AuthorizeMissingFileDeletionAsync(cancellationToken);
	}

	#region Overridden Methods
	/// <inheritdoc />
	protected override Task<IUmbrellaFileInfo?> GetMissingFileInfoAsync(string subpath, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		string path = SanitizeSubPathCore(subpath);
		string[] parts = path.Split(_directorySeparatorArray, StringSplitOptions.RemoveEmptyEntries);
		BlobClient blob = ServiceClient.GetBlobContainerClient(NormalizeContainerName(parts[0])).GetBlobClient(string.Join("/", parts.Skip(1)));
		return Task.FromResult<IUmbrellaFileInfo?>(new UmbrellaAzureBlobFileInfo(FileInfoLoggerInstance, MimeTypeUtility, GenericTypeConverter,
			path, this, AuthorizeAsync, blob, true, MetadataProvider, MetadataNamespace));
	}

	/// <inheritdoc />
	public override void InitializeOptions(UmbrellaFileStorageProviderOptionsBase options)
	{
		base.InitializeOptions(options);

		ServiceClient = CreateServiceClient(Options);

		if (Options.CacheContainerResolutions)
			ContainerResolutionCache = new ConcurrentDictionary<string, bool>();
	}

	/// <summary>
	/// Creates the <see cref="BlobServiceClient"/> used by this provider from the specified <paramref name="options"/>.
	/// </summary>
	/// <remarks>
	/// Uses <see cref="UmbrellaAzureBlobStorageFileProviderOptions.StorageServiceClient"/> when it is set, otherwise a client for
	/// <see cref="UmbrellaAzureBlobStorageFileProviderOptions.StorageServiceUri"/> that authenticates with
	/// <see cref="UmbrellaAzureBlobStorageFileProviderOptions.StorageCredential"/>, otherwise a client for
	/// <see cref="UmbrellaAzureBlobStorageFileProviderOptions.StorageConnectionString"/>.
	/// Override this to configure the client in another way.
	/// </remarks>
	/// <param name="options">The options.</param>
	/// <returns>The <see cref="BlobServiceClient"/>.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown if <see cref="UmbrellaAzureBlobStorageFileProviderOptions.StorageServiceUri"/> is set without
	/// <see cref="UmbrellaAzureBlobStorageFileProviderOptions.StorageCredential"/>, or if no way of reaching the storage account is set.
	/// </exception>
	protected virtual BlobServiceClient CreateServiceClient(TOptions options)
	{
		Guard.IsNotNull(options);

		if (options.StorageServiceClient is not null)
			return options.StorageServiceClient;

		if (options.StorageServiceUri is not null)
		{
			if (options.StorageCredential is null)
				ThrowHelper.ThrowArgumentException(nameof(options), $"{nameof(options.StorageCredential)} must be set when {nameof(options.StorageServiceUri)} is set.");

			return new BlobServiceClient(options.StorageServiceUri, options.StorageCredential);
		}

		if (string.IsNullOrWhiteSpace(options.StorageConnectionString))
			ThrowHelper.ThrowArgumentException(nameof(options), $"One of {nameof(options.StorageConnectionString)}, {nameof(options.StorageServiceUri)} or {nameof(options.StorageServiceClient)} must be set.");

		return new BlobServiceClient(options.StorageConnectionString);
	}

	/// <inheritdoc />
	protected override async Task<IUmbrellaFileInfo?> GetFileAsync(string subpath, bool isNew, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		Guard.IsNotNullOrWhiteSpace(subpath);

		string cleanedPath = SanitizeSubPathCore(subpath);

		if (Logger.IsEnabled(LogLevel.Debug))
			Logger.WriteDebug(new { subpath, cleanedPath }, "File");

		string[] parts = cleanedPath.Split(_directorySeparatorArray, StringSplitOptions.RemoveEmptyEntries);

		string containerName = UmbrellaAzureBlobStorageFileProvider<TOptions>.NormalizeContainerName(parts[0]);
		string blobName = string.Join("/", parts.Skip(1));

		// TODO - vFuture: This validator is being migrated by Microsoft and will be available in a future version. Uncomment when available.
		// NameValidator.ValidateContainerName(containerName);
		// NameValidator.ValidateBlobName(blobName);

		BlobContainerClient container = ServiceClient.GetBlobContainerClient(containerName);

		if (isNew && ContainerResolutionCache is not null && !ContainerResolutionCache.ContainsKey(containerName))
		{
			await _containerCacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);

			try
			{
				if (!ContainerResolutionCache.ContainsKey(containerName))
				{
					_ = await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

					// Re-creating the container supersedes any suppression recorded by an earlier delete. This runs under
					// the same lock as SuppressContainerAsync so the two cannot interleave.
					_ = _containerDeletionSuppressions.TryRemove(containerName, out _);

					// The value can be anything here but we need to use ConcurrentDictioary because there isn't a ConcurrentHashSet type.
					// Could implement our own locking mechanism around a HashSet but not worth it. Maybe consider in the future or see TODO above.
					_ = ContainerResolutionCache.TryAdd(containerName, true);
				}
			}
			finally
			{
				_ = _containerCacheLock.Release();
			}
		}

		BlobClient blob = container.GetBlobClient(blobName);

		// A container deleted through this provider is reaped asynchronously by Azure. Until that completes, blobs inside
		// it can still report as existing, so treat them as gone for the duration of the reuse window.
		if (!isNew && IsContainerSuppressed(containerName))
			return null;

		// The call to ExistsAsync should force the properties of the blob to be populated
		if (!isNew && !await blob.ExistsAsync(cancellationToken).ConfigureAwait(false))
			return null;

		var fileInfo = new UmbrellaAzureBlobFileInfo(FileInfoLoggerInstance, MimeTypeUtility, GenericTypeConverter, cleanedPath, this, AuthorizeAsync, blob, isNew, MetadataProvider, MetadataNamespace);
		await fileInfo.InitializeAsync(cancellationToken).ConfigureAwait(false);

		return await FinalizeResolvedFileAsync(fileInfo, subpath, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public override async Task<bool> ExistsAsync(string subpath, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		Guard.IsNotNullOrWhiteSpace(subpath);

		try
		{
			return await base.ExistsAsync(subpath, cancellationToken).ConfigureAwait(false);
		}
		catch (UmbrellaFileSystemException exc) when (exc.InnerException is RequestFailedException rfe && rfe.ErrorCode == BlobErrorCode.ContainerBeingDeleted)
		{
			// The container is in the process of being deleted which is fine and means the Blob is on its way to Blob heaven.
			return false;
		}
	}
	#endregion

	#region Private Methods
	private static string NormalizeContainerName(string containerName) => containerName.TrimToLowerInvariant();

	private bool IsContainerSuppressed(string containerName)
	{
		if (!_containerDeletionSuppressions.TryGetValue(containerName, out long expiresAt))
			return false;

		if (Stopwatch.GetTimestamp() < expiresAt)
			return true;

		// The reuse window has elapsed, so stop suppressing and let storage be the source of truth again. Remove only if
		// the entry still holds the timestamp just read, so a suppression written concurrently by DeleteDirectoryAsync
		// is not discarded. The ICollection form is a compare-and-remove and is the only one available on netstandard2.0.
		var expiredEntry = new KeyValuePair<string, long>(containerName, expiresAt);
		_ = ((ICollection<KeyValuePair<string, long>>)_containerDeletionSuppressions).Remove(expiredEntry);

		return false;
	}

	private async Task SuppressContainerAsync(string containerName, CancellationToken cancellationToken)
	{
		await _containerCacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = (ContainerResolutionCache?.TryRemove(containerName, out bool _));
			_containerDeletionSuppressions[containerName] = Stopwatch.GetTimestamp() + _containerDeletionSuppressionTicks;
		}
		finally
		{
			_ = _containerCacheLock.Release();
		}
	}
	#endregion

	#region IDisposable Support
	private bool _isDisposed; // To detect redundant calls

	/// <summary>
	/// Releases unmanaged and - optionally - managed resources.
	/// </summary>
	/// <param name="disposing"><c>true</c> to release both managed and unmanaged resources; <c>false</c> to release only unmanaged resources.</param>
	protected virtual void Dispose(bool disposing)
	{
		if (!_isDisposed)
		{
			if (disposing)
				_containerCacheLock.Dispose();

			_isDisposed = true;
		}
	}

	/// <inheritdoc />
	public void Dispose()
	{
		Dispose(true); //Do not change this code. Put cleanup code in Dispose(bool disposing) above.
		GC.SuppressFinalize(this);
	}
	#endregion
}