using Imageflow.Internal.Helpers;

namespace Imageflow.Fluent;

/// <summary>
/// Allows job execution in a fluent way
/// </summary>
public class FinishJobBuilder : IDisposable
{
    private readonly ImageJob _builder;
    private CancellationToken _token;
    private CancellationTokenSource? _tokenSource;
    private SecurityOptions? _security;
    private bool _disposed;

    internal FinishJobBuilder(ImageJob imageJob, CancellationToken cancellationToken)
    {
        _builder = imageJob;
        _token = cancellationToken;
    }

    public FinishJobBuilder SetSecurityOptions(SecurityOptions securityOptions) => WithSecurityOptions(securityOptions);

    public FinishJobBuilder WithSecurityOptions(SecurityOptions securityOptions)
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
        _security = securityOptions;
        return this;
    }

    /// <summary>
    /// Replaces the cancellation token
    /// </summary>
    /// <param name="token"></param>
    /// <returns></returns>
    public FinishJobBuilder WithCancellationToken(CancellationToken token)
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
        _tokenSource?.Dispose();
        _tokenSource = null;
        _token = token;
        return this;
    }
    /// <summary>
    /// Replaces the cancellation token
    /// </summary>
    /// <param name="token"></param>
    /// <returns></returns>
    public FinishJobBuilder SetCancellationToken(CancellationToken token) => WithCancellationToken(token);

    /// <summary>
    /// Replaces the CancellationToken with a timeout
    /// </summary>
    /// <param name="milliseconds"></param>
    /// <returns></returns>
    public FinishJobBuilder WithCancellationTimeout(int milliseconds)
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
        var timeout = new CancellationTokenSource(milliseconds);
        _tokenSource?.Dispose();
        _tokenSource = timeout;
        _token = timeout.Token;
        return this;
    }
    /// <summary>
    /// Replaces the CancellationToken with a timeout
    /// </summary>
    /// <param name="milliseconds"></param>
    /// <returns></returns>
    public FinishJobBuilder SetCancellationTimeout(int milliseconds) => WithCancellationTimeout(milliseconds);

    internal CancellationToken Token
    {
        get
        {
            ObjectDisposedHelper.ThrowIf(_disposed, this);
            return _token;
        }
    }

    public Task<BuildJobResult> InProcessAsync() => _builder.FinishAsync(new JobExecutionOptions(), _security, Token);

    /// <summary>
    /// Will auto-discover imageflow_tool if imageflowToolPath is null, looking in a number of directories
    /// </summary>
    /// <param name="imageflowToolPath"></param>
    /// <param name="outputBufferCapacity"></param>
    /// <returns></returns>
    public Task<BuildJobResult> InSubprocessAsync(string? imageflowToolPath = null, long? outputBufferCapacity = null) =>
        _builder.FinishInSubprocessAsync(_security, imageflowToolPath, outputBufferCapacity, Token);

    /// <summary>
    /// Returns a prepared job that can be executed with `imageflow_tool --json [job.JsonPath]`. Supporting input/output files are also created.
    /// If deleteFilesOnDispose is true, then the files will be deleted when the job is disposed.
    /// </summary>
    /// <returns></returns>
    public Task<IPreparedFilesystemJob> WriteJsonJobAndInputs(bool deleteFilesOnDispose) =>
        _builder.WriteJsonJobAndInputs(Token, _security, deleteFilesOnDispose);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _disposed) return;
        _disposed = true;
        _tokenSource?.Dispose();
        _tokenSource = null;
    }

    internal string ToJsonDebug(SecurityOptions? securityOptions = null) => _builder.ToJsonDebug(securityOptions);

    public async Task<BuildJobResult> InProcessAndDisposeAsync()
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
        BuildJobResult r;
        try
        {
            r = await InProcessAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _builder.Dispose();
            }
            finally
            {
                Dispose();
            }
        }

        return r;
    }

}
