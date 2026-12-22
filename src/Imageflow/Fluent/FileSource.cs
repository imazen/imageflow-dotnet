namespace Imageflow.Fluent;

using System.Runtime.InteropServices;
using Imageflow.Internal.Helpers;

public sealed class FileSource : IAsyncMemorySource, IMemorySource
{
    // We use File.ReadAllBytesAsync on .net standard 2.1, falling back to     BufferedStreamSource on .net standard 2.0

    private readonly string _path;
    private IAsyncMemorySource? _underlying;
    private bool _disposed;

    public FileSource(string path)
    {
        _path = path;
    }

    public static FileSource FromPath(string path) => new(path);

    public bool AsyncPreferred => true;

    // Opens the file unbuffered, since we provide one massive buffer ourselves.
    private static FileStream ReadUnbuffered(string path)
    {
#if NET6_0_OR_GREATER
        var options = new System.IO.FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = 0,
            Options = FileOptions.Asynchronous | (IsWindows ? FileOptions.SequentialScan : FileOptions.None),
        };
        return File.Open(path, options);
#else
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | (IsWindows ? FileOptions.SequentialScan : FileOptions.None));
#endif
    }

    public async ValueTask<ReadOnlyMemory<byte>> BorrowReadOnlyMemoryAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
#if NETSTANDARD2_1_OR_GREATER
        return await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
#else
        if (_underlying == null)
        {
            var stream = ReadUnbuffered(_path);
            try
            {
                _underlying = BufferedStreamSource.UseEntireStreamAndDisposeWithSource(stream);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        return await _underlying.BorrowReadOnlyMemoryAsync(cancellationToken).ConfigureAwait(false);
#endif
    }

    public ReadOnlyMemory<byte> BorrowReadOnlyMemory()
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
        return File.ReadAllBytes(_path);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _underlying?.Dispose();
        _underlying = null;
    }

    internal static bool IsWindows =>
#if NET6_0_OR_GREATER
        OperatingSystem.IsWindows();
#else
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
#endif
}
