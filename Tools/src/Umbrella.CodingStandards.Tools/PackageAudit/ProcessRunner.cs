using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Umbrella.CodingStandards.Tools.PackageAudit;

internal sealed record ProcessOutput(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// Runs <c>dotnet</c> and <c>npm</c>. Tests replace it to supply recorded output.
/// </summary>
internal delegate Task<ProcessOutput> ProcessRunner(string fileName, IReadOnlyCollection<string> arguments, string workingDirectory, CancellationToken cancellationToken);

internal static class ProcessRunners
{
	public static async Task<ProcessOutput> RunAsync(string fileName, IReadOnlyCollection<string> arguments, string workingDirectory, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		// On Windows npm is a command script, which only a command interpreter can start.
		bool useCommandInterpreter = OperatingSystem.IsWindows() && fileName is "npm";

		var startInfo = new ProcessStartInfo(useCommandInterpreter ? "cmd.exe" : fileName)
		{
			WorkingDirectory = workingDirectory,
			RedirectStandardError = true,
			RedirectStandardOutput = true,
			// MSBuild and npm write UTF-8 whatever the console's code page is.
			StandardErrorEncoding = Encoding.UTF8,
			StandardOutputEncoding = Encoding.UTF8,
			UseShellExecute = false
		};

		if (useCommandInterpreter)
		{
			startInfo.ArgumentList.Add("/d");
			startInfo.ArgumentList.Add("/c");
			startInfo.ArgumentList.Add(fileName);
		}

		foreach (string argument in arguments)
		{
			startInfo.ArgumentList.Add(argument);
		}

		using var process = new Process { StartInfo = startInfo };

		try
		{
			_ = process.Start();
		}
		catch (Win32Exception exc)
		{
			// Most likely it isn't installed. The caller reports it with whatever else the audit finds.
			return new ProcessOutput(-1, "", $"'{fileName}' can't be started: {exc.Message}");
		}

		try
		{
			Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
			Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);

			await process.WaitForExitAsync(cancellationToken);

			return new ProcessOutput(process.ExitCode, await standardOutput, await standardError);
		}
		catch (OperationCanceledException)
		{
			process.Kill(entireProcessTree: true);

			throw;
		}
	}
}
