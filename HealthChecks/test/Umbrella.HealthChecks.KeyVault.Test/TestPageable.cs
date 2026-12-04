using System.Runtime.CompilerServices;
using Azure;
using Azure.Security.KeyVault.Secrets;
using Moq;

namespace Umbrella.HealthChecks.KeyVault.Test;

/// <summary>
/// An <see cref="AsyncPageable{T}"/> of secret properties that records how it was enumerated and can fail, or wait for
/// cancellation, when its first page is requested, as the Key Vault service does.
/// </summary>
internal sealed class TestPageable : AsyncPageable<SecretProperties>
{
	private readonly IReadOnlyList<Page<SecretProperties>> _pages;
	private readonly Exception? _exception;
	private readonly bool _waitForCancellation;

	private TestPageable(IReadOnlyList<Page<SecretProperties>> pages, Exception? exception, bool waitForCancellation)
	{
		_pages = pages;
		_exception = exception;
		_waitForCancellation = waitForCancellation;
	}

	public int? RequestedPageSizeHint { get; private set; }

	public int PagesEnumerated { get; private set; }

	public static TestPageable FromPagesAsync(params IReadOnlyList<SecretProperties>[] pages)
		=> new([.. pages.Select((x, i) => Page<SecretProperties>.FromValues(x, i < pages.Length - 1 ? $"page-{i + 1}" : null, Mock.Of<Response>()))], null, false);

	public static TestPageable EmptyVaultAsync() => FromPagesAsync(Array.Empty<SecretProperties>());

	public static TestPageable ThrowingAsync(Exception exception) => new([], exception, false);

	public static TestPageable WaitingForCancellationAsync() => new([], null, true);

	public override IAsyncEnumerable<Page<SecretProperties>> AsPages(string? continuationToken = null, int? pageSizeHint = null)
	{
		RequestedPageSizeHint = pageSizeHint;

		return EnumerateAsync();
	}

	private async IAsyncEnumerable<Page<SecretProperties>> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		// The Azure SDK pipeline checks the token before it sends each request.
		cancellationToken.ThrowIfCancellationRequested();

		if (_waitForCancellation)
			await Task.Delay(Timeout.Infinite, cancellationToken);

		if (_exception is not null)
			throw _exception;

		foreach (Page<SecretProperties> page in _pages)
		{
			PagesEnumerated++;

			yield return page;
		}
	}
}
