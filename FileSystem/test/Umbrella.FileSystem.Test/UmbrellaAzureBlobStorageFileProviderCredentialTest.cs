using Azure.Core;
using Azure.Storage.Blobs;
using Umbrella.FileSystem.Abstractions;
using Umbrella.FileSystem.AzureStorage;
using Umbrella.Internal.Mocks;

namespace Umbrella.FileSystem.Test;

public class UmbrellaAzureBlobStorageFileProviderCredentialTest : IClassFixture<FileSystemAzuriteContainerFixture>
{
	private static readonly Uri _serviceUri = new("https://indyrecords.blob.core.windows.net/");

	private readonly FileSystemAzuriteContainerFixture _fixture;

	public UmbrellaAzureBlobStorageFileProviderCredentialTest(FileSystemAzuriteContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_fixture = fixture;
	}

	[Fact]
	public void Validate_ConnectionStringOnly_Succeeds()
		=> new UmbrellaAzureBlobStorageFileProviderOptions { StorageConnectionString = "UseDevelopmentStorage=true" }.Validate();

	[Fact]
	public void Validate_ServiceUriAndCredential_Succeeds()
		=> new UmbrellaAzureBlobStorageFileProviderOptions { StorageServiceUri = _serviceUri, StorageCredential = new RecordingTokenCredential() }.Validate();

	[Fact]
	public void Validate_ServiceClientOnly_Succeeds()
		=> new UmbrellaAzureBlobStorageFileProviderOptions { StorageServiceClient = new BlobServiceClient(_serviceUri, new RecordingTokenCredential()) }.Validate();

	public static TheoryData<string> InvalidOptionNames => ["None", "ConnectionStringAndUri", "ConnectionStringAndClient", "UriAndClient", "UriWithoutCredential", "CredentialWithoutUri", "RelativeUri"];

	[Theory]
	[MemberData(nameof(InvalidOptionNames))]
	public void Validate_InvalidCombination_Throws(string name)
	{
		var credential = new RecordingTokenCredential();
		var client = new BlobServiceClient(_serviceUri, credential);

		UmbrellaAzureBlobStorageFileProviderOptions options = name switch
		{
			"None" => new(),
			"ConnectionStringAndUri" => new() { StorageConnectionString = "UseDevelopmentStorage=true", StorageServiceUri = _serviceUri, StorageCredential = credential },
			"ConnectionStringAndClient" => new() { StorageConnectionString = "UseDevelopmentStorage=true", StorageServiceClient = client },
			"UriAndClient" => new() { StorageServiceUri = _serviceUri, StorageCredential = credential, StorageServiceClient = client },
			"UriWithoutCredential" => new() { StorageServiceUri = _serviceUri },
			"CredentialWithoutUri" => new() { StorageConnectionString = "UseDevelopmentStorage=true", StorageCredential = credential },
			"RelativeUri" => new() { StorageServiceUri = new Uri("/blobs", UriKind.Relative), StorageCredential = credential },
			_ => throw new ArgumentOutOfRangeException(nameof(name))
		};

		_ = Assert.ThrowsAny<ArgumentException>(options.Validate);
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	public void Sanitize_BlankConnectionString_ClearsIt(string connectionString)
	{
		var options = new UmbrellaAzureBlobStorageFileProviderOptions { StorageConnectionString = connectionString, StorageServiceUri = _serviceUri, StorageCredential = new RecordingTokenCredential() };

		options.Sanitize();

		Assert.Null(options.StorageConnectionString);
		options.Validate();
	}

	[Fact]
	public void Sanitize_ConnectionString_TrimsIt()
	{
		var options = new UmbrellaAzureBlobStorageFileProviderOptions { StorageConnectionString = "  UseDevelopmentStorage=true  " };

		options.Sanitize();

		Assert.Equal("UseDevelopmentStorage=true", options.StorageConnectionString);
	}

	[Fact]
	public async Task InitializeOptions_ServiceUriAndCredential_AuthenticatesWithTheCredentialAsync()
	{
		var credential = new RecordingTokenCredential();
		using var provider = CreateProvider(new UmbrellaAzureBlobStorageFileProviderOptions
		{
			StorageServiceUri = _serviceUri,
			StorageCredential = credential,
			AllowUnhandledFileAuthorizationChecks = true
		});

		// The credential throws, so no request leaves the machine: the token is requested before the request is sent.
		Exception exception = await Assert.ThrowsAnyAsync<Exception>(() => provider.ExistsAsync("/credential-test/file.txt", TestContext.Current.CancellationToken));

		Assert.Contains(credential.RequestedScopes, x => x.Contains("https://storage.azure.com/.default", StringComparer.Ordinal));
		Assert.True(ContainsException<CredentialCalledException>(exception), exception.ToString());
	}

	[Fact]
	public async Task InitializeOptions_ServiceClient_UsesTheClientAsync()
	{
		var client = new BlobServiceClient(_fixture.ConnectionString);
		using var provider = CreateProvider(new UmbrellaAzureBlobStorageFileProviderOptions
		{
			StorageServiceClient = client,
			AllowUnhandledFileAuthorizationChecks = true
		});

		byte[] bytes = [1, 2, 3, 4];
		_ = await provider.SaveAsync("/credential-test/client.png", bytes, cancellationToken: TestContext.Current.CancellationToken);

		// Read back through the same client, independently of the provider.
		var content = await client.GetBlobContainerClient("credential-test").GetBlobClient("client.png").DownloadContentAsync(TestContext.Current.CancellationToken);
		Assert.Equal(bytes, content.Value.Content.ToArray());

		_ = await provider.DeleteAsync("/credential-test/client.png", TestContext.Current.CancellationToken);
	}

	[Fact]
	public void InitializeOptions_NothingSet_Throws()
	{
#pragma warning disable CA2000 // Dispose objects before losing scope
		var provider = new UmbrellaAzureBlobStorageFileProvider(
			CoreUtilitiesMocks.CreateLoggerFactory<UmbrellaAzureBlobStorageFileProvider>(),
			CoreUtilitiesMocks.CreateMimeTypeUtility(("png", "image/png")),
			CoreUtilitiesMocks.CreateGenericTypeConverter(),
			new UmbrellaFileAuthorizationHandlerRegistry([]));
#pragma warning restore CA2000 // Dispose objects before losing scope

		using (provider)
			_ = Assert.ThrowsAny<ArgumentException>(() => provider.InitializeOptions(new UmbrellaAzureBlobStorageFileProviderOptions()));
	}

	private static UmbrellaAzureBlobStorageFileProvider CreateProvider(UmbrellaAzureBlobStorageFileProviderOptions options)
	{
#pragma warning disable CA2000 // Dispose objects before losing scope
		var provider = new UmbrellaAzureBlobStorageFileProvider(
			CoreUtilitiesMocks.CreateLoggerFactory<UmbrellaAzureBlobStorageFileProvider>(),
			CoreUtilitiesMocks.CreateMimeTypeUtility(("png", "image/png"), ("txt", "text/plain")),
			CoreUtilitiesMocks.CreateGenericTypeConverter(),
			new UmbrellaFileAuthorizationHandlerRegistry([]));
#pragma warning restore CA2000 // Dispose objects before losing scope

		provider.InitializeOptions(options);

		return provider;
	}

	private static bool ContainsException<TException>(Exception? exception)
		where TException : Exception
	{
		for (; exception is not null; exception = exception.InnerException)
		{
			if (exception is TException)
				return true;

			if (exception is AggregateException aggregate && aggregate.InnerExceptions.Any(ContainsException<TException>))
				return true;
		}

		return false;
	}

	private sealed class CredentialCalledException : Exception
	{
		public CredentialCalledException()
			: base("The test credential was asked for a token.")
		{
		}

		public CredentialCalledException(string message)
			: base(message)
		{
		}

		public CredentialCalledException(string message, Exception innerException)
			: base(message, innerException)
		{
		}
	}

	private sealed class RecordingTokenCredential : TokenCredential
	{
		public List<string[]> RequestedScopes { get; } = [];

		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
		{
			lock (RequestedScopes)
				RequestedScopes.Add(requestContext.Scopes);

			throw new CredentialCalledException();
		}

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
			=> ValueTask.FromResult(GetToken(requestContext, cancellationToken));
	}
}
