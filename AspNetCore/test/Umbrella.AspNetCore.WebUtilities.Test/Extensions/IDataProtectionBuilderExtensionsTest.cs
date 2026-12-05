using System.Text;
using Azure.Core;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Testcontainers.Azurite;

namespace Umbrella.AspNetCore.WebUtilities.Test.Extensions;

public sealed class DataProtectionAzuriteContainerFixture : IAsyncLifetime
{
	private readonly AzuriteContainer _container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.37.0")
		.WithInMemoryPersistence()
		// Azure Storage SDK releases can request API versions newer than Azurite supports.
		.WithCommand("--skipApiVersionCheck")
		.Build();

	public string ConnectionString => _container.GetConnectionString();

	public async ValueTask InitializeAsync() => await _container.StartAsync();

	public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

public class IDataProtectionBuilderExtensionsTest : IClassFixture<DataProtectionAzuriteContainerFixture>
{
	private static readonly TokenCredential _credential = new UnusedTokenCredential();

	private readonly DataProtectionAzuriteContainerFixture _fixture;

	public IDataProtectionBuilderExtensionsTest(DataProtectionAzuriteContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_fixture = fixture;
	}

	[Fact]
	public void PersistKeysToBlobStorageAndProtectWithKeyVault_CreatesKeysFileAndConfiguresKeyManagement()
	{
		var blobServiceClient = new BlobServiceClient(_fixture.ConnectionString);
		string containerName = CreateContainerName();
		var services = new ServiceCollection();

		_ = services.AddDataProtection().PersistKeysToBlobStorageAndProtectWithKeyVault("indyrecords-kv", blobServiceClient, _credential, containerName, "keys.xml", "IndyRecordsKey");

		AssertEmptyKeyRepository(blobServiceClient, containerName, "keys.xml");
		AssertKeyManagementConfigured(services);
	}

	[Fact]
	public async Task PersistKeysToBlobStorageAndProtectWithKeyVaultAsync_CreatesKeysFileAndConfiguresKeyManagementAsync()
	{
		var blobServiceClient = new BlobServiceClient(_fixture.ConnectionString);
		string containerName = CreateContainerName();
		var services = new ServiceCollection();

		_ = await services.AddDataProtection().PersistKeysToBlobStorageAndProtectWithKeyVaultAsync("indyrecords-kv", blobServiceClient, _credential, containerName, cancellationToken: TestContext.Current.CancellationToken);

		AssertEmptyKeyRepository(blobServiceClient, containerName, "keys.xml");
		AssertKeyManagementConfigured(services);
	}

	[Fact]
	public async Task PersistKeysToBlobStorageAndProtectWithKeyVault_ExistingKeysFile_IsKeptAsync()
	{
		var blobServiceClient = new BlobServiceClient(_fixture.ConnectionString);
		string containerName = CreateContainerName();
		BlobContainerClient container = blobServiceClient.GetBlobContainerClient(containerName);
		_ = await container.CreateAsync(cancellationToken: TestContext.Current.CancellationToken);
		const string existingXml = "<repository><key id=\"existing\" /></repository>";
		_ = await container.GetBlobClient("keys.xml").UploadAsync(BinaryData.FromString(existingXml), TestContext.Current.CancellationToken);

#pragma warning disable CA1849 // Both overloads are exercised against the same existing file.
		_ = new ServiceCollection().AddDataProtection().PersistKeysToBlobStorageAndProtectWithKeyVault("indyrecords-kv", blobServiceClient, _credential, containerName);
#pragma warning restore CA1849
		_ = await new ServiceCollection().AddDataProtection().PersistKeysToBlobStorageAndProtectWithKeyVaultAsync("indyrecords-kv", blobServiceClient, _credential, containerName, cancellationToken: TestContext.Current.CancellationToken);

		var content = await container.GetBlobClient("keys.xml").DownloadContentAsync(TestContext.Current.CancellationToken);
		Assert.Equal(existingXml, content.Value.Content.ToString());
	}

	public static TheoryData<string> InvalidKeyVaultNames => ["", "   ", "indyrecords.kv", "https://indyrecords-kv.vault.azure.net", "indyrecords kv"];

	[Theory]
	[MemberData(nameof(InvalidKeyVaultNames))]
	public void PersistKeysToBlobStorageAndProtectWithKeyVault_InvalidKeyVaultName_Throws(string keyVaultName)
	{
		var blobServiceClient = new BlobServiceClient(new Uri("https://indyrecords.blob.core.windows.net/"), _credential);

		_ = Assert.ThrowsAny<ArgumentException>(() => new ServiceCollection().AddDataProtection().PersistKeysToBlobStorageAndProtectWithKeyVault(keyVaultName, blobServiceClient, _credential));
	}

	[Fact]
	public void PersistKeysToBlobStorageAndProtectWithKeyVault_NullArguments_Throw()
	{
		var blobServiceClient = new BlobServiceClient(new Uri("https://indyrecords.blob.core.windows.net/"), _credential);
		IDataProtectionBuilder builder = new ServiceCollection().AddDataProtection();

		_ = Assert.Throws<ArgumentNullException>(() => IDataProtectionBuilderExtensions.PersistKeysToBlobStorageAndProtectWithKeyVault(null!, "indyrecords-kv", blobServiceClient, _credential));
		_ = Assert.Throws<ArgumentNullException>(() => builder.PersistKeysToBlobStorageAndProtectWithKeyVault("indyrecords-kv", null!, _credential));
		_ = Assert.Throws<ArgumentNullException>(() => builder.PersistKeysToBlobStorageAndProtectWithKeyVault("indyrecords-kv", blobServiceClient, null!));
		_ = Assert.ThrowsAny<ArgumentException>(() => builder.PersistKeysToBlobStorageAndProtectWithKeyVault("indyrecords-kv", blobServiceClient, _credential, keyName: " "));
	}

	private static string CreateContainerName() => $"dpapi-{Guid.NewGuid():N}";

	private static void AssertEmptyKeyRepository(BlobServiceClient blobServiceClient, string containerName, string keysFileName)
	{
		var content = blobServiceClient.GetBlobContainerClient(containerName).GetBlobClient(keysFileName).DownloadContent(TestContext.Current.CancellationToken);
		string xml = Encoding.UTF8.GetString(content.Value.Content.ToArray());

		Assert.Contains("<repository>", xml, StringComparison.Ordinal);
		Assert.DoesNotContain("<key", xml, StringComparison.Ordinal);
	}

	private static void AssertKeyManagementConfigured(ServiceCollection services)
	{
		using ServiceProvider serviceProvider = services.BuildServiceProvider();
		KeyManagementOptions options = serviceProvider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

		Assert.NotNull(options.XmlRepository);
		Assert.Contains("AzureBlob", options.XmlRepository.GetType().Name, StringComparison.Ordinal);
		Assert.NotNull(options.XmlEncryptor);
		Assert.Contains("KeyVault", options.XmlEncryptor.GetType().Name, StringComparison.Ordinal);
	}

	// Configuring key management never asks for a token; only protecting a key does.
	private sealed class UnusedTokenCredential : TokenCredential
	{
		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
			=> throw new InvalidOperationException("The test credential must not be used.");

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
			=> throw new InvalidOperationException("The test credential must not be used.");
	}
}
