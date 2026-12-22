using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Imageflow.IO;

internal sealed record ProcessResults(int ExitCode, string StandardOutput, string StandardError);

internal static class ProcessEx
{

    public static Task<ProcessResults> RunAsync(string fileName)
        => RunAsync(new ProcessStartInfo(fileName));

    public static Task<ProcessResults> RunAsync(string fileName, string arguments)
        => RunAsync(new ProcessStartInfo(fileName, arguments));

    public static Task<ProcessResults> RunAsync(ProcessStartInfo processStartInfo)
        => RunAsync(processStartInfo, CancellationToken.None);

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    public static async Task<ProcessResults> RunAsync(ProcessStartInfo processStartInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // force some settings in the start info so we can capture the output
        processStartInfo.UseShellExecute = false;
        processStartInfo.RedirectStandardOutput = true;
        processStartInfo.RedirectStandardError = true;

        using var process = new Process
        {
            StartInfo = processStartInfo,
            EnableRaisingEvents = true
        };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdout = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new StringBuilder();
        var errors = new StringBuilder();
        process.Exited += (_, _) => exited.TrySetResult(true);
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data == null) stdout.TrySetResult(true);
            else output.Append(args.Data);
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data == null) stderr.TrySetResult(true);
            else errors.Append(args.Data);
        };

        var started = false;
        try
        {
            if (process.Start() == false)
            {
                throw new InvalidOperationException("Failed to start process");
            }
            started = true;

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await WaitForExitAndDrainAsync(exited.Task, stdout.Task, stderr.Task, cancellationToken).ConfigureAwait(false);
            return new ProcessResults(process.ExitCode, output.ToString(), errors.ToString());
        }
        catch
        {
            if (started)
            {
                TryKillProcess(process);
                try
                {
                    process.WaitForExit(1000);
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
            throw;
        }
    }

    internal static async Task WaitForExitAndDrainAsync(Task exited, Task stdout, Task stderr, CancellationToken token)
    {
        // Exit and the two EOF events can arrive in any order. Registering after Start
        // also observes cancellation during startup. Only the owning catch block kills.
        var drained = Task.WhenAll(exited, stdout, stderr);
        if (token.CanBeCanceled)
        {
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => canceled.TrySetResult(true));
            await Task.WhenAny(drained, canceled.Task).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        await drained.ConfigureAwait(false);
    }
}
