using System.Diagnostics;
using System.Text;
using LocalDrive.Core.Interfaces;

namespace LocalDrive.Infrastructure.Rclone;

/// <summary>
/// Executes child processes strictly using ProcessStartInfo.ArgumentList (never shell command concatenation)
/// to eliminate command injection and quoting vulnerabilities.
/// </summary>
public static class SafeProcessRunner
{
    public static async Task<RcloneCommandResult> RunAsync(
        string executablePath,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        Action<string>? onStdErrLine = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (environmentVariables is not null)
        {
            foreach (var kv in environmentVariables)
            {
                psi.Environment[kv.Key] = kv.Value;
            }
        }

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdOutBuilder = new StringBuilder();
        var stdErrBuilder = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stdOutBuilder)
                {
                    stdOutBuilder.AppendLine(e.Data);
                }
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stdErrBuilder)
                {
                    stdErrBuilder.AppendLine(e.Data);
                }
                onStdErrLine?.Invoke(e.Data);
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to launch process '{executablePath}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            TryTerminateProcessTree(process);
            throw;
        }

        return new RcloneCommandResult(
            process.ExitCode,
            stdOutBuilder.ToString(),
            stdErrBuilder.ToString());
    }

    public static void TryTerminateProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore race if process already exited
        }
    }
}
