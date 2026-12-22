using Imageflow.Internal.Helpers;

using Microsoft.IO;

namespace Imageflow.Fluent;

public sealed class BufferedStreamSource : IAsyncMemorySource, IMemorySource
{
    private BufferedStreamSource(Stream stream, bool disposeUnderlying, bool seekToStart)
    {
        Argument.ThrowIfNull(stream);
        if (!stream.CanSeek && seekToStart)
        {
            throw new ArgumentException("Stream must be seekable if seekToStart is true");
        }
        var length = stream.CanSeek ? stream.Length : 0;
        if (length >= int.MaxValue)
        {
            throw new OverflowException("Streams cannot exceed 2GB");
        }

        _underlying = stream;
        _disposeUnderlying = disposeUnderlying;
        _seekToStart = seekToStart;
    }

    private readonly bool _seekToStart;
    private readonly object _sync = new();
    // Lazily allocated only when a non-MemoryStream copy is needed.
    private SemaphoreSlim? _copyGate;
    // Includes queued waiters. SemaphoreSlim.Dispose cannot race WaitAsync or Release.
    private int _gateUsers;
    private Stream? _underlying;
    private readonly bool _disposeUnderlying;
    private bool _disposed;
    private bool _copyFailed;

    private static readonly RecyclableMemoryStreamManager Mgr
        = new();

    private RecyclableMemoryStream? _copy;

    public void Dispose()
    {
        Stream? underlyingToDispose = null;
        RecyclableMemoryStream? copyToDispose;
        SemaphoreSlim? gateToDispose = null;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_gateUsers == 0)
            {
                gateToDispose = _copyGate;
                _copyGate = null;
            }

            if (_disposeUnderlying)
            {
                underlyingToDispose = _underlying;
            }
            _underlying = null;

            copyToDispose = _copy;
            _copy = null;
        }

        using (gateToDispose)
        using (copyToDispose)
        {
            underlyingToDispose?.Dispose();
        }
    }

    private void LeaveCopyGate(SemaphoreSlim gate, bool entered)
    {
        if (entered) gate.Release();
        SemaphoreSlim? gateToDispose = null;
        lock (_sync)
        {
            if (--_gateUsers == 0 && _disposed)
            {
                gateToDispose = _copyGate;
                _copyGate = null;
            }
        }
        gateToDispose?.Dispose();
    }

    private bool TryGetWrittenMemoryLocked(out ReadOnlyMemory<byte> memory)
    {
        ObjectDisposedHelper.ThrowIf(_disposed, this);
        var memStream = _copy ?? _underlying as MemoryStream;
        if (memStream != null)
        {
            // If it's a recyclable memory stream, it will cache the buffer no matter how many times we call it.
            if (_seekToStart ? memStream.TryGetBufferSliceAllWrittenData(out var segment)
                    : memStream.TryGetBufferSliceAfterPosition(out segment))
            {
                memory = segment;
                return true;
            }
        }
        memory = default;
        return false;
    }

    private bool TryGetCachedOrAcquireGate(out ReadOnlyMemory<byte> cached, out SemaphoreSlim? gate)
    {
        lock (_sync)
        {
            ObjectDisposedHelper.ThrowIf(_disposed, this);
            if (_copyFailed)
            {
                throw new InvalidOperationException("Previous stream copy failed or was canceled on a non-seekable stream.");
            }
            if (TryGetWrittenMemoryLocked(out cached))
            {
                gate = null;
                return true;
            }
            gate = _copyGate ??= new SemaphoreSlim(1, 1);
            _gateUsers++;
            return false;
        }
    }

    private bool TryGetCachedOrUnderlyingLocked(out ReadOnlyMemory<byte> cached, out Stream? underlying)
    {
        lock (_sync)
        {
            ObjectDisposedHelper.ThrowIf(_disposed, this);
            if (_copyFailed)
            {
                throw new InvalidOperationException("Previous stream copy failed or was canceled on a non-seekable stream.");
            }
            if (TryGetWrittenMemoryLocked(out cached))
            {
                underlying = null;
                return true;
            }
            underlying = _underlying!;
            return false;
        }
    }

    private ReadOnlyMemory<byte> PublishCopy(ref RecyclableMemoryStream? copy)
    {
        lock (_sync)
        {
            ObjectDisposedHelper.ThrowIf(_disposed, this);
            _copy = copy;
            copy = null;
            if (!TryGetWrittenMemoryLocked(out var segment))
            {
                throw new InvalidOperationException("Could not get RecyclableMemoryStream buffer; please report this bug to support@imazen.io");
            }
            return segment;
        }
    }

    /// <summary>
    /// Note that bytes will not be valid after BufferedStreamSource is disposed
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="OverflowException"></exception>
    public async ValueTask<ReadOnlyMemory<byte>> BorrowReadOnlyMemoryAsync(CancellationToken cancellationToken)
    {
        if (TryGetCachedOrAcquireGate(out var cached, out var gate))
        {
            return cached;
        }

        var entered = false;
        try
        {
            await gate!.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (TryGetCachedOrUnderlyingLocked(out cached, out var underlying))
            {
                return cached;
            }

            long? originalPosition = underlying!.CanSeek ? underlying.Position : null;
            if (_seekToStart)
            {
                underlying.Seek(0, SeekOrigin.Begin);
            }

            RecyclableMemoryStream? copy = new RecyclableMemoryStream(Mgr, "BufferedStreamSource: IAsyncMemorySource", underlying.CanSeek ? underlying.Length : 0);
            var copied = false;
            try
            {
                await underlying.CopyToAsync(copy, 81920, cancellationToken).ConfigureAwait(false);
                copy.Seek(0, SeekOrigin.Begin);
                copied = true;
                return PublishCopy(ref copy);
            }
            catch
            {
                if (!copied) TryRestoreOrMarkFailed(underlying, originalPosition);
                throw;
            }
            finally
            {
                copy?.Dispose();
            }
        }
        finally
        {
            LeaveCopyGate(gate!, entered);
        }
    }

    public ReadOnlyMemory<byte> BorrowReadOnlyMemory()
    {
        if (TryGetCachedOrAcquireGate(out var cached, out var gate))
        {
            return cached;
        }

        var entered = false;
        try
        {
            gate!.Wait();
            entered = true;
            if (TryGetCachedOrUnderlyingLocked(out cached, out var underlying))
            {
                return cached;
            }

            long? originalPosition = underlying!.CanSeek ? underlying.Position : null;
            if (_seekToStart)
            {
                underlying.Seek(0, SeekOrigin.Begin);
            }

            RecyclableMemoryStream? copy = new RecyclableMemoryStream(Mgr, "BufferedStreamSource: IMemorySource", underlying.CanSeek ? underlying.Length : 0);
            var copied = false;
            try
            {
                underlying.CopyTo(copy);
                copy.Seek(0, SeekOrigin.Begin);
                copied = true;
                return PublishCopy(ref copy);
            }
            catch
            {
                if (!copied) TryRestoreOrMarkFailed(underlying, originalPosition);
                throw;
            }
            finally
            {
                copy?.Dispose();
            }
        }
        finally
        {
            LeaveCopyGate(gate!, entered);
        }
    }

    private void TryRestoreOrMarkFailed(Stream underlying, long? originalPosition)
    {
        if (originalPosition.HasValue && underlying.CanSeek)
        {
            try
            {
                underlying.Position = originalPosition.Value;
                return;
            }
            catch (ObjectDisposedException)
            {
                // Underlying was disposed concurrently; nothing to restore.
                return;
            }
            catch
            {
                // Fall through and mark failed if restoring position failed.
            }
        }

        lock (_sync)
        {
            _copyFailed = true;
        }
    }

    public bool AsyncPreferred => _underlying is not MemoryStream && _underlying is not UnmanagedMemoryStream;

    /// <summary>
    /// Seeks to the beginning of the stream before reading.
    /// You swear not to close, dispose, or reuse the stream or its underlying memory/stream until after this wrapper and the job are disposed.
    /// <strong>You remain responsible for disposing and cleaning up the stream after the job is disposed.</strong>
    /// </summary>
    /// <param name="stream"></param>
    /// <returns></returns>
    public static IAsyncMemorySource BorrowEntireStream(Stream stream)
    {
        return new BufferedStreamSource(stream, false, true);
    }
    /// <summary>
    /// <strong>You remain responsible for disposing and cleaning up the stream after the job is disposed.</strong>
    /// Only reads from the current position to the end of the image file.
    /// You swear not to close, dispose, or reuse the stream or its underlying memory/stream until after this wrapper and the job are disposed.
    /// </summary>
    /// <param name="stream"></param>
    /// <returns></returns>
    public static IAsyncMemorySource BorrowStreamRemainder(Stream stream)
    {
        return new BufferedStreamSource(stream, false, false);
    }

    /// <summary>
    /// The stream will be closed and disposed with the BufferedStreamSource. You must not close, dispose, or reuse the stream or its underlying streams/buffers until after the job and the owning objects are disposed.
    /// <remarks>You must not close, dispose, or reuse the stream or its underlying streams/buffers until after the job and the owning objects are disposed. <br/>
    ///
    /// The BufferedStreamSource will still need to be disposed after the job, either with a using declaration or by transferring ownership of it to the job (which should be in a using declaration).</remarks>
    /// </summary>
    /// <param name="stream"></param>
    /// <returns></returns>
    public static IAsyncMemorySource UseEntireStreamAndDisposeWithSource(Stream stream)
    {
        return new BufferedStreamSource(stream, true, true);
    }

    /// <summary>
    /// The stream will be closed and disposed with the BufferedStreamSource.
    /// <remarks>You must not close, dispose, or reuse the stream or its underlying streams/buffers until after the job and the owning objects are disposed.
    /// The BufferedStreamSource will still need to be disposed after the job, either with a using declaration or by transferring ownership of it to the job (which should be in a using declaration).</remarks>
    /// </summary>
    /// <param name="stream"></param>
    /// <returns></returns>
    public static IAsyncMemorySource UseStreamRemainderAndDisposeWithSource(Stream stream)
    {
        return new BufferedStreamSource(stream, true, false);
    }
}
