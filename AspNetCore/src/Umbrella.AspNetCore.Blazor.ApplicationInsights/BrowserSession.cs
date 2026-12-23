using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Umbrella.AspNetCore.Blazor.ApplicationInsights;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Auth providers, ID selectors and interop must not propagate failures into rendering or authentication.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD003", Justification = "Observe framework authentication tasks and serialize our own interop updates without blocking the renderer.")]
internal sealed class BrowserSession(IJSRuntime js, IServiceProvider services, ILoggerFactory factory, BrowserSettings settings)
	: IAsyncDisposable
{
	private readonly string _owner = Guid.NewGuid().ToString("N");
	private readonly Lock _gate = new();
	private AuthenticationStateProvider? _authentication;
	private IJSObjectReference? _module;
	private BrowserLoggerProvider? _logger;
	private Task? _start;
	private Task _pending = Task.CompletedTask;
	private string? _applied;
	// attach clears identity. A failed interop call can leave either state in the browser.
	private bool _known = true;
	private volatile bool _disposed;
	private long _revision;

	internal Task StartAsync()
	{
		lock (_gate)
			return _start ??= AttachAsync();
	}

	private async Task AttachAsync()
	{
		try
		{
			_module = await js.InvokeAsync<IJSObjectReference>("import", "./_content/Umbrella.ApplicationInsights.Browser/bridge.js");
			if (_disposed)
			{
				await _module.DisposeAsync();
				return;
			}

			await _module.InvokeVoidAsync("attach", _owner);
			if (_disposed)
				return;
			if (OperatingSystem.IsBrowser() && _module is IJSInProcessObjectReference sync)
				factory.AddProvider(_logger = new BrowserLoggerProvider(sync, settings.MinimumLevel));

			if (settings.UserId is null || services.GetService<AuthenticationStateProvider>() is not { } provider)
				return;
			lock (_gate)
			{
				if (_disposed)
					return;
				_authentication = provider;
				provider.AuthenticationStateChanged += Changed;
				Changed(provider.GetAuthenticationStateAsync());
			}
		}
		catch (Exception)
		{
			// Never send interop failures through our own logger.
			System.Diagnostics.Debug.WriteLine("Browser telemetry unavailable.");
		}
	}

	private void Changed(Task<AuthenticationState> state)
	{
		lock (_gate)
		{
			if (!_disposed)
				_ = ObserveAsync(state, ++_revision);
		}
	}

	private async Task ObserveAsync(Task<AuthenticationState> state, long revision)
	{
		string? id = null;
		try
		{
			var principal = (await state).User;
			if (principal.Identity?.IsAuthenticated == true)
				id = settings.UserId!(principal);
		}
		catch (Exception)
		{
			// Fail closed. An unresolved principal must never inherit the previous user's identity.
			System.Diagnostics.Debug.WriteLine("Browser telemetry identity resolution failed.");
		}

		Enqueue(string.IsNullOrWhiteSpace(id) ? null : id, revision, retry: true);
	}

	private void Enqueue(string? id, long revision, bool retry)
	{
		lock (_gate)
		{
			if (!_disposed && revision == _revision)
				_pending = ApplyAsync(_pending, id, revision, retry);
		}
	}

	private async Task ApplyAsync(Task previous, string? id, long revision, bool retry)
	{
		await previous;
		lock (_gate)
		{
			if (_disposed || revision != _revision || (_known && id == _applied))
				return;
		}

		try
		{
			await _module!.InvokeVoidAsync("identify", _owner, id);
			_applied = id;
			_known = true;
		}
		catch (Exception)
		{
			_known = false;
			System.Diagnostics.Debug.WriteLine("Browser telemetry identity update failed.");
			if (retry)
				_ = RetryAsync(id, revision);
		}
	}

	private async Task RetryAsync(string? id, long revision)
	{
		// Leave the queue free for a newer login or logout while the circuit recovers.
		await Task.Delay(TimeSpan.FromMilliseconds(500));
		Enqueue(id, revision, retry: false);
	}

	public async ValueTask DisposeAsync()
	{
		lock (_gate)
		{
			_disposed = true;
			_logger?.Dispose();
			_authentication?.AuthenticationStateChanged -= Changed;
		}

		if (_module is not null)
		{
			try
			{
				await _module.DisposeAsync();
			}
			catch (Exception ex) when (ex is JSException or OperationCanceledException or ObjectDisposedException)
			{
				// The circuit may already have disconnected.
			}
		}
	}
}
