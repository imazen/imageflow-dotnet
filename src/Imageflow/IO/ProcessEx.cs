using System.ComponentModel;
using System.Diagnostics;
using System.Text;

using Microsoft.IO;

namespace Imageflow.IO;

internal sealed
    class ProcessResults : IDisposable
{
    public ProcessResults(Process process, string[] standardOutput, string[] standardError)
    {
        Process = process;
        ExitCode = process.ExitCode;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    public Process Process { get; }
    public int ExitCode { get; }
    public string[] StandardOutput { get; }
    public string[] StandardError { get; }
    public void Dispose() { Process.Dispose(); }

    public MemoryStream GetBufferedOutputStream() => GetStreamForStrings(StandardOutput);
    public MemoryStream GetBufferedErrorStream() => GetStreamForStrings(StandardError);

    public string GetStandardOutputString() => string.Join("", StandardOutput);
    public string GetStandardErrorString() => string.Join("", StandardError);

    private static readonly RecyclableMemoryStreamManager Mgr = new RecyclableMemoryStreamManager();
    static MemoryStream GetStreamForStrings(string[] strings)
    {
        // Initial alloc is optimized for ascii
        var stream = Mgr.GetStream("stdout bytes", strings.Sum(s => s.Length));
        var utf8NoBom = new UTF8Encoding(false);
        using (var streamWriter = new StreamWriter(stream, utf8NoBom, 4096, true))
        {
            foreach (var str in strings)
            {
                streamWriter.Write(str);
            }
            streamWriter.Flush();
        }
        stream.Seek(0, SeekOrigin.Begin);
        return stream;
    }
}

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

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var standardOutput = new List<string>();
        var standardError = new List<string>();

        var process = new Process
        {
            StartInfo = processStartInfo,
            EnableRaisingEvents = true
        };

        var standardOutputResults = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data != null)
            {
                standardOutput.Add(args.Data);
            }
            else
            {
                standardOutputResults.TrySetResult(standardOutput.ToArray());
            }
        };

        var standardErrorResults = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data != null)
            {
                standardError.Add(args.Data);
            }
            else
            {
                standardErrorResults.TrySetResult(standardError.ToArray());
            }
        };

        process.Exited += (_, args) =>
        {
            tcs.TrySetResult(true);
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

            using (cancellationToken.Register(
                callback: () =>
                {
                    tcs.TrySetCanceled(cancellationToken);
                    standardOutputResults.TrySetCanceled(cancellationToken);
                    standardErrorResults.TrySetCanceled(cancellationToken);
                    TryKillProcess(process);
                }))
            {
                await tcs.Task.ConfigureAwait(false);
                var stdout = await standardOutputResults.Task.ConfigureAwait(false);
                var stderr = await standardErrorResults.Task.ConfigureAwait(false);
                return new ProcessResults(process, stdout, stderr);
            }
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
            process.Dispose();
            throw;
        }
    }
}
