using System.Runtime.InteropServices;

using Imageflow.Internal.Helpers;

namespace Imageflow.Fluent;

/// <summary>
/// Represents a image source that is backed by a Stream.
/// </summary>
[Obsolete("Use BufferedStreamSource.UseStreamRemainderAndDispose() or BufferedStreamSource.BorrowStreamRemainder() instead")]
public class StreamSource(Stream underlying, bool disposeUnderlying) : IBytesSource
{
    private IAsyncMemorySource? _copy;
    private Stream? _underlying = underlying;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _underlying == null) return;
        var stream = _underlying;
        _underlying = null;
        using var copy = _copy;
        _copy = null;
        if (disposeUnderlying)
        {
            stream.Dispose();
        }
    }

    /// <summary>
    /// Note that bytes will not be valid after StreamSource is disposed
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="OverflowException"></exception>
    public async Task<ArraySegment<byte>> GetBytesAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedHelper.ThrowIf(_underlying == null, this);
        if (_underlying is MemoryStream underlyingMemoryStream &&
            underlyingMemoryStream.TryGetBufferSliceAllWrittenData(out var underlyingBuffer))
        {
            return underlyingBuffer;
        }

        // Use the same partial-read recovery and pooled-buffer lifetime as the modern API.
        _copy ??= BufferedStreamSource.BorrowStreamRemainder(_underlying);
        var memory = await _copy.BorrowReadOnlyMemoryAsync(cancellationToken).ConfigureAwait(false);
        return MemoryMarshal.TryGetArray(memory, out var segment) ? segment : new ArraySegment<byte>(memory.ToArray());
    }

    internal bool AsyncPreferred => _copy != null && _underlying is not MemoryStream && _underlying is not UnmanagedMemoryStream;

    public static implicit operator BytesSourceAdapter(StreamSource source)
    {
        return new BytesSourceAdapter(source);
    }
}
