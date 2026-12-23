using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Umbrella.AspNetCore.Blazor.ApplicationInsights;

internal sealed class BrowserLoggerProvider(IJSInProcessObjectReference module, LogLevel minimum) : ILoggerProvider
{
	private bool _writing;
	private bool _disposed;

	public ILogger CreateLogger(string categoryName) => new BrowserLogger(this, categoryName);
	public void Dispose() => _disposed = true;

	private sealed class BrowserLogger(BrowserLoggerProvider owner, string category) : ILogger
	{
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => owner.Enabled(logLevel);

		[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A formatter or SDK failure must not propagate back through ILogger.")]
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			if (!IsEnabled(logLevel))
				return;
			owner._writing = true;
			try
			{
				owner.Send(category, logLevel, formatter(state, exception), exception);
			}
			catch (Exception)
			{
				// Logging must never break the application or recursively report interop failures.
			}
			finally
			{
				owner._writing = false;
			}
		}
	}

	private bool Enabled(LogLevel level) => !_disposed && !_writing && level >= minimum && level < LogLevel.None;

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Interop", "BL0016", Justification = "The only call site is the protected logger boundary.")]
	private void Send(string category, LogLevel level, string message, Exception? exception)
		=> module.InvokeVoid("log", Math.Max(0, (int)level - 1), category, message, exception?.ToString());
}
