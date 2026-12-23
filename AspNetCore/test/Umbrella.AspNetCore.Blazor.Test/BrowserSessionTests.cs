using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Umbrella.AspNetCore.Blazor.ApplicationInsights;

namespace Umbrella.AspNetCore.Blazor.Test;

public sealed class BrowserSessionTests
{
	[Fact]
	public async Task SharedRootsIgnoreStaleAndDuplicateIdentitiesAndStopOnDisposal()
	{
		using var js = new Bridge();
		var auth = new Auth();
		await using var services = CreateServices(js, auth);
		await using (var scope = services.CreateAsyncScope())
		{
			var session = scope.ServiceProvider.GetRequiredService<BrowserSession>();
			await session.StartAsync();
			await scope.ServiceProvider.GetRequiredService<BrowserSession>().StartAsync();
			auth.Change("42");
			auth.Change("42");
			var stale = new TaskCompletionSource<AuthenticationState>();
			auth.Notify(stale.Task);
			auth.Change("43");
			stale.SetResult(Auth.State("old"));
			js.Fail = true;
			auth.Change("44");
			js.Fail = false;
			auth.Change("44");
			auth.Change("44");
			auth.Change(null);
			auth.Change(null);
		}

		auth.Change("45");
		Assert.Equal(1, js.Attaches);
		Assert.Equal(["42", "43", "44", "44", null], js.Identities);
	}

	[Fact]
	public async Task FailedLogoutRetriesWithoutAnotherNotification()
	{
		using var js = new Bridge();
		var auth = new Auth();
		await using var services = CreateServices(js, auth);
		await services.GetRequiredService<BrowserSession>().StartAsync();
		auth.Change("42");
		js.Fail = true;
		auth.Change(null);
		js.Fail = false;
		await js.Cleared.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
		Assert.Equal(["42", null, null], js.Identities);
	}

	[Fact]
	public async Task LatestFailureClearsIdentityButStaleFailuresDoNot()
	{
		using var js = new Bridge();
		var auth = new Auth();
		await using var services = CreateServices(js, auth);
		await services.GetRequiredService<BrowserSession>().StartAsync();
		auth.Change("42");
		var stale = new TaskCompletionSource<AuthenticationState>();
		auth.Notify(stale.Task);
		auth.Change("43");
		stale.SetException(new InvalidOperationException());
		Assert.Equal(["42", "43"], js.Identities);
		auth.Change("broken");
		auth.Change("44");
		auth.Notify(Task.FromException<AuthenticationState>(new InvalidOperationException()));
		Assert.Equal(["42", "43", null, "44", null], js.Identities);
	}

	private static ServiceProvider CreateServices(Bridge js, Auth auth)
		=> new ServiceCollection()
			.AddSingleton<IJSRuntime>(js)
			.AddSingleton<AuthenticationStateProvider>(auth)
			.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
			.AddUmbrellaBrowserInsights(user => user.FindFirst(ClaimTypes.NameIdentifier)?.Value is "broken"
				? throw new InvalidOperationException()
				: user.FindFirst(ClaimTypes.NameIdentifier)?.Value)
			.BuildServiceProvider();

	[Fact]
	public void LoggerFiltersInformationAndSurvivesInteropFailure()
	{
		using var js = new Bridge();
		using var provider = new BrowserLoggerProvider(js, LogLevel.Warning);
		var logger = provider.CreateLogger("fixture");
		Assert.False(logger.IsEnabled(LogLevel.Information));
		Assert.True(logger.IsEnabled(LogLevel.Warning));
		js.Fail = true;
		logger.Log(LogLevel.Warning, default, "warning", null, static (state, _) => state);
		js.Fail = false;
		logger.Log(LogLevel.Error, default, "error", new InvalidOperationException(), static (state, _) => state);
		Assert.Equal([2, 3], js.Levels);
	}

	private sealed class Auth : AuthenticationStateProvider
	{
		internal static AuthenticationState State(string? id)
			=> new(new ClaimsPrincipal(id is null ? new ClaimsIdentity() : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test")));

		public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(State(null));
		internal void Change(string? id) => Notify(Task.FromResult(State(id)));
		internal void Notify(Task<AuthenticationState> state) => NotifyAuthenticationStateChanged(state);
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Interop", "BL0016", Justification = "The test fake deliberately propagates failures to the system under test.")]
	private sealed class Bridge : IJSRuntime, IJSInProcessObjectReference
	{
		internal int Attaches { get; private set; }
		internal List<string?> Identities { get; } = [];
		internal List<int> Levels { get; } = [];
		internal bool Fail { get; set; }
		internal TaskCompletionSource Cleared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public T Invoke<T>(string identifier, object?[]? args) => Record<T>(identifier, args);

		private T Record<T>(string identifier, object?[]? args)
		{
			switch (identifier)
			{
				case "import": return (T)(object)this;
				case "attach": Attaches++; break;
				case "identify": Identities.Add((string?)args![1]); break;
				case "log": Levels.Add((int)args![0]!); break;
				default: throw new InvalidOperationException(identifier);
			}

			if (Fail)
				throw new JSException("Offline");
			if (identifier == "identify" && args![1] is null)
				_ = Cleared.TrySetResult();
			return default!;
		}

		public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult(Record<T>(identifier, args));
		public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(Record<T>(identifier, args));
		public void Dispose() { }
		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
