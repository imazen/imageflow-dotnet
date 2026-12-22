using System.Runtime.InteropServices;
using Imageflow.Bindings;
using Imageflow.Fluent;
using Imageflow.Internal.Helpers;
using Xunit;

namespace Imageflow.Test;

public class TestAuditFixes0152
{
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGMAAQAABQABDQottAAAAABJRU5ErkJggg==");

    [Fact]
    public void MemoryStream_NonZeroOffset_SlicesRespectBufferOffset()
    {
        var backing = new byte[40];
        for (var i = 0; i < backing.Length; i++)
        {
            backing[i] = (byte)(i + 1);
        }

        // Slice [16..26) -> values 17..26
        using var ms = new MemoryStream(backing, index: 16, count: 10, writable: false, publiclyVisible: true);

        Assert.True(ms.TryGetBufferSliceAllWrittenData(out var all));
        Assert.Equal(16, all.Offset);
        Assert.Equal(10, all.Count);
        Assert.Equal(17, all.Array![all.Offset]);
        Assert.Equal(26, all.Array![all.Offset + all.Count - 1]);

        ms.Position = 3;
        Assert.True(ms.TryGetBufferSliceAfterPosition(out var rem));
        Assert.Equal(19, rem.Offset);
        Assert.Equal(7, rem.Count);
        Assert.Equal(20, rem.Array![rem.Offset]);
        Assert.Equal(26, rem.Array![rem.Offset + rem.Count - 1]);

        // At EOF and past EOF should return empty segment, not throw
        ms.Position = 10;
        Assert.True(ms.TryGetBufferSliceAfterPosition(out var atEnd));
        Assert.Equal(26, atEnd.Offset);
        Assert.Equal(0, atEnd.Count);

        ms.Position = 15;
        Assert.True(ms.TryGetBufferSliceAfterPosition(out var pastEnd));
        Assert.Equal(26, pastEnd.Offset);
        Assert.Equal(0, pastEnd.Count);
    }

    [Fact]
    public async Task BufferedStreamSource_NonZeroOffsetMemoryStream_DecodesPng()
    {
        var prefix = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11, 0x22, 0x33 };
        var backing = new byte[prefix.Length + TinyPng.Length + 8];
        Buffer.BlockCopy(prefix, 0, backing, 0, prefix.Length);
        Buffer.BlockCopy(TinyPng, 0, backing, prefix.Length, TinyPng.Length);

        using var ms = new MemoryStream(backing, prefix.Length, TinyPng.Length, writable: false, publiclyVisible: true);
        using var job = new ImageJob();
        var result = await job.Decode(BufferedStreamSource.BorrowEntireStream(ms))
            .ConstrainWithin(1, 1)
            .EncodeToBytes(new GifEncoder())
            .Finish()
            .InProcessAsync();

        Assert.NotNull(result.First);
        Assert.Equal(1, result.First!.Width);
        Assert.Equal(1, result.First!.Height);
    }

    [Fact]
    public void TextHelpers_LargerDestinationBuffer_NullTerminatesReturnedSlice()
    {
        Span<byte> buf = stackalloc byte[32];
        buf.Fill(0xFF);

        Assert.True(TextHelpers.TryEncodeAsciiNullTerminated("v1/test".AsSpan(), buf, out var slice));
        Assert.Equal(8, slice.Length);
        Assert.Equal(0, slice[^1]);
        Assert.Equal(0xFF, buf[slice.Length]);
        Assert.Equal(0xFF, buf[^1]);
        Assert.Equal("v1/test", System.Text.Encoding.ASCII.GetString(slice[..^1].ToArray()));
    }

    [Fact]
    public void SafeHandleMemoryManager_ThrowsObjectDisposedException_AfterDispose()
    {
        using var ctx = new JobContext();
        ctx.AddInputBytesPinned(0, TinyPng);
        ctx.AddOutputBuffer(1);
        using (ctx.ExecuteImageResizer4CommandStringInternal(0, 1, "w=1&h=1&format=png"))
        {
        }

        var memOwner = ctx.BorrowOutputBufferMemoryAndAddReference(1);
        Assert.True(memOwner.Memory.Length > 0);

        memOwner.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = memOwner.Memory.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => memOwner.Memory.Pin());
    }

    [Fact]
    public void SafeHandleMemoryManager_PinRetainsHandleOwnershipUntilUnpin()
    {
        using var handle = new TrackingSafeHandle();
        var unmanaged = Marshal.AllocHGlobal(16);
        try
        {
            var manager = SafeHandleMemoryManager.BorrowFromHandle(handle, unmanaged, 16);
            var pin = manager.Pin();

            // Disposing the manager and the handle while pinned must NOT release the native handle yet.
            ((IDisposable)manager).Dispose();
            handle.Dispose();
            Assert.False(handle.Released);

            // Further GetSpan/Pin after Dispose must throw ObjectDisposedException.
            Assert.Throws<ObjectDisposedException>(() => _ = manager.GetSpan().Length);
            Assert.Throws<ObjectDisposedException>(() => manager.Pin());

            // Unpinning releases the retained reference and frees the underlying handle.
            pin.Dispose();
            Assert.True(handle.Released);

            // An unmatched Unpin must fail loudly rather than hiding pin-count bugs.
            Assert.Throws<InvalidOperationException>(() => manager.Unpin());
        }
        finally
        {
            Marshal.FreeHGlobal(unmanaged);
        }
    }

    [Fact]
    public async Task BufferedStreamSource_MemoryStreamFastPath_DoesNotAllocateCopyGate()
    {
        using var ms = new MemoryStream(TinyPng, 0, TinyPng.Length, writable: false, publiclyVisible: true);
        using var source = BufferedStreamSource.BorrowEntireStream(ms);

        var bytes = await source.BorrowReadOnlyMemoryAsync(CancellationToken.None);
        Assert.Equal(TinyPng, bytes.ToArray());

        var gateField = typeof(BufferedStreamSource).GetField("_copyGate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.Null(gateField.GetValue(source));
    }

    [Fact]
    public unsafe void PinsKeepBothHandlesAliveUntilLastUnpin()
    {
        using var outer = new TrackingSafeHandle();
        using var inner = new TrackingSafeHandle();
        byte* bytes = stackalloc byte[4];
        using var manager = SafeHandleMemoryManager.BorrowFromHandles(outer, inner, (IntPtr)bytes, 4);
        var view = manager.Memory.Slice(2);
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.Pin(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.Pin(5));
        var first = manager.Pin();
        var second = view.Pin();
        Assert.Equal((IntPtr)(bytes + 2), (IntPtr)second.Pointer);

        outer.Dispose();
        inner.Dispose();
        ((IDisposable)manager).Dispose();
        first.Dispose();
        Assert.False(outer.Released);
        Assert.False(inner.Released);
        Assert.Throws<ObjectDisposedException>(() => _ = view.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => view.Pin());
        second.Dispose();
        Assert.True(inner.Released);
        Assert.True(outer.Released);
    }

    [Fact]
    public void FailedInnerReferenceRollsBackOuterReference()
    {
        using var outer = new TrackingSafeHandle();
        using var inner = new TrackingSafeHandle();
        inner.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
            SafeHandleMemoryManager.BorrowFromHandles(outer, inner, new IntPtr(1), 1));
        outer.Dispose();
        Assert.True(outer.Released);
    }

    [Fact]
    public void JobContext_AcceptsCancellationOnlyBeforeTermination()
    {
        using var ctx = new JobContext();
        Assert.True(ctx.TryRequestCancellation());
        ctx.Dispose();
        Assert.False(ctx.TryRequestCancellation());
    }

    [Fact]
    public void JobContext_RejectsCancellationAndCallsWhileResponseKeepsHandleAlive()
    {
        using var ctx = new JobContext();
        using var response = ctx.Invoke("v0.1/get_version_info");
        Assert.Equal(200, response.ImageflowErrorCode);
        ctx.Dispose();

        Assert.True(ctx.IsDisposed);
        Assert.False(ctx.TryRequestCancellation());
        Assert.Throws<ObjectDisposedException>(ctx.AssertReady);
        Assert.Throws<ObjectDisposedException>(() => ctx.HasError);
        Assert.Throws<ObjectDisposedException>(() => response.ImageflowErrorCode);
        Assert.Throws<ObjectDisposedException>(() => response.CopyBytes());
        response.Dispose();
        Assert.False(ctx.TryRequestCancellation());
    }

    [Fact]
    public void DisposingResponseRejectsReadsEvenWithOutstandingMemory()
    {
        using var ctx = new JobContext();
        using var response = (ImageflowJsonResponse)ctx.Invoke("v0.1/get_version_info");
        using var lease = response.BorrowMemory();
        Assert.Equal(200, response.ImageflowErrorCode);
        response.Dispose();
        Assert.Throws<ObjectDisposedException>(() => response.ImageflowErrorCode);
        Assert.Throws<ObjectDisposedException>(() => response.BorrowMemory());
        Assert.Throws<ObjectDisposedException>(() => response.CopyString());
    }

    [Fact]
    public void InvalidResponseCannotLeakAParentReference()
    {
        using var parent = new JobContextHandle();
        Assert.Throws<ImageflowAssertionFailed>(() => JsonResponseHandle.Create(parent, IntPtr.Zero));
        parent.Dispose();
        Assert.True(parent.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => JsonResponseHandle.Create(parent, new IntPtr(1)));
    }

    [Fact]
    public void JobContext_EmptyInput_RejectedBeforeNative_ContextRemainsHealthy()
    {
        using var ctx = new JobContext();

        Assert.Throws<ArgumentException>(() => ctx.AddInputBytes(0, Array.Empty<byte>(), 0, 0));
        Assert.False(ctx.HasError);

        Assert.Throws<ArgumentException>(() => ctx.AddInputBytes(0, ReadOnlySpan<byte>.Empty));
        Assert.False(ctx.HasError);

        Assert.Throws<ArgumentException>(() => ctx.AddInputBytesPinned(0, Array.Empty<byte>(), 0, 0));
        Assert.False(ctx.HasError);

        Assert.Throws<ArgumentException>(() => ctx.AddInputBytesPinned(0, ReadOnlyMemory<byte>.Empty,
            MemoryLifetimePromise.MemoryValidUntilAfterJobDisposed));
        Assert.False(ctx.HasError);

        var emptyTail = new ArraySegment<byte>(TinyPng, TinyPng.Length, 0);
        Assert.Throws<ArgumentException>(() => ctx.AddInputBytes(0, emptyTail));
        Assert.Throws<ArgumentException>(() => ctx.AddInputBytesPinned(0, emptyTail));
        Assert.Throws<ArgumentException>(() => ctx.Invoke("v0.1/get_version_info", ReadOnlySpan<byte>.Empty));
        Assert.False(ctx.ContainsIoId(0));
        Assert.False(ctx.HasError);

        // Context is still usable for real data after rejected empty calls.
        ctx.AddInputBytes(0, TinyPng);
        var info = ctx.GetImageInfo(0);
        Assert.Equal(1, info.ImageWidth);
        Assert.Equal(1, info.ImageHeight);
    }

    [Fact]
    public async Task FinishJobBuilder_InProcessAndDisposeAsync_DisposesTimeoutCts()
    {
        using var job = new ImageJob();
        var builder = job.Decode(TinyPng)
            .ConstrainWithin(1, 1)
            .EncodeToBytes(new GifEncoder())
            .Finish()
            .WithCancellationTimeout(60_000);

        var token = builder.Token;

        await builder.InProcessAndDisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => token.WaitHandle);
    }

    [Fact]
    public async Task FinishJobBuilder_InProcessAndDisposeAsync_DisposesTimeoutCts_WhenJobDisposeThrows()
    {
        var throwingStream = new ThrowingDisposeMemoryStream(TinyPng);
        var job = new ImageJob();
        var builder = job.Decode(throwingStream, disposeStream: true)
            .ConstrainWithin(1, 1)
            .EncodeToBytes(new GifEncoder())
            .Finish()
            .WithCancellationTimeout(60_000);

        var token = builder.Token;

        await Assert.ThrowsAsync<IOException>(() => builder.InProcessAndDisposeAsync());
        Assert.Throws<ObjectDisposedException>(() => token.WaitHandle);
    }

    [Fact]
    public async Task FileDestination_LargeExpectedSizeHint_DoesNotOverallocateBuffer()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"imageflow-hint-test-{Guid.NewGuid():N}.bin");
        try
        {
            using (var dest = FileDestination.ToPath(tempPath))
            {
                dest.SetHints(new OutputSinkHints(
                    ExpectedSize: 3L * 1024 * 1024 * 1024, // 3 GiB hint must not allocate a 2 GiB managed buffer
                    MultipleWritesExpected: false,
                    Asynchronous: true));
                await dest.FastWriteAsync(TinyPng, CancellationToken.None);
                await dest.FinishedAsync(CancellationToken.None);
            }

            Assert.Equal(TinyPng, File.ReadAllBytes(tempPath));
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task BytesDestination_FlushAsync_ThrowsObjectDisposedAfterDispose()
    {
        var dest = new BytesDestination();
        dest.RequestCapacity(16);
        dest.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => dest.FlushAsync(CancellationToken.None));
    }

    [Fact]
    public void MemorySource_BorrowArraySegment_RejectsOwnerDisposedPromise()
    {
        var segment = new ArraySegment<byte>(new byte[8]);
        Assert.Throws<ArgumentException>(() =>
            MemorySource.Borrow(segment, MemoryLifetimePromise.MemoryOwnerDisposedByMemorySource));
    }

    [Fact]
    public void BufferedStreamSource_NullStream_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => BufferedStreamSource.BorrowEntireStream(null!));
        Assert.Throws<ArgumentNullException>(() => BufferedStreamSource.BorrowStreamRemainder(null!));
    }

    [Fact]
    public async Task BufferedStreamSource_CancelledAfterPartialRead_SeekableRestoresPosition()
    {
        var data = new byte[] { 10, 20, 30, 40, 50, 60 };
        using var cts = new CancellationTokenSource();
        using var stream = new PartialCancelStream(data, canSeek: true, cancelAfterFirstChunk: cts);
        stream.Position = 1; // Remainder is [20, 30, 40, 50, 60]

        using var source = BufferedStreamSource.BorrowStreamRemainder(stream);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => source.BorrowReadOnlyMemoryAsync(cts.Token).AsTask());

        Assert.False(stream.CopyDestination!.CanRead);
        Assert.Equal(1, stream.Position);

        var recovered = await source.BorrowReadOnlyMemoryAsync(CancellationToken.None);
        Assert.Equal(new byte[] { 20, 30, 40, 50, 60 }, recovered.ToArray());
    }

    [Fact]
    public async Task BufferedStreamSource_CancelledAfterPartialRead_NonSeekableFailsInsteadOfTruncating()
    {
        var data = new byte[] { 10, 20, 30, 40, 50, 60 };
        using var cts = new CancellationTokenSource();
        using var stream = new PartialCancelStream(data, canSeek: false, cancelAfterFirstChunk: cts);

        using var source = BufferedStreamSource.BorrowStreamRemainder(stream);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => source.BorrowReadOnlyMemoryAsync(cts.Token).AsTask());

        Assert.False(stream.CopyDestination!.CanRead);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.BorrowReadOnlyMemoryAsync(CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BufferedStreamSource_PartialSyncFailureRestoresOrRejectsRetry(bool seekable)
    {
        using var stream = new PartialCancelStream([10, 20, 30, 40], seekable, null);
        if (seekable) stream.Position = 1;
        using var source = (IMemorySource)BufferedStreamSource.BorrowStreamRemainder(stream);
        Assert.Throws<IOException>(() => source.BorrowReadOnlyMemory());
        if (seekable)
        {
            Assert.Equal(1, stream.Position);
            Assert.Equal(new byte[] { 20, 30, 40 }, source.BorrowReadOnlyMemory().ToArray());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => source.BorrowReadOnlyMemory());
        }
    }

    [Fact(Timeout = 10000)]
    public async Task BufferedStreamSource_ConcurrentBorrows_CopyOnceAndShareResult()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new GatedNonSeekableStream(TinyPng, release.Task);
        using var source = BufferedStreamSource.BorrowStreamRemainder(stream);

        var t1 = source.BorrowReadOnlyMemoryAsync(CancellationToken.None).AsTask();
        await stream.EnteredFirstRead.ConfigureAwait(true);
        using var cancel = new CancellationTokenSource();
        var waiter = source.BorrowReadOnlyMemoryAsync(cancel.Token).AsTask();
        var t2 = source.BorrowReadOnlyMemoryAsync(CancellationToken.None).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        release.SetResult(true);

        var results = await Task.WhenAll(t1, t2).ConfigureAwait(true);
        Assert.Equal(1, stream.CopyStarts);
        Assert.Equal(TinyPng, results[0].ToArray());
        Assert.Equal(results[0], results[1]);
    }

    [Fact(Timeout = 10000)]
    public async Task BufferedStreamSource_DisposedDuringCopy_DoesNotLeakCopy()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new GatedNonSeekableStream(TinyPng, release.Task);
        var source = BufferedStreamSource.BorrowStreamRemainder(stream);

        var borrowTask = source.BorrowReadOnlyMemoryAsync(CancellationToken.None).AsTask();
        await stream.EnteredFirstRead.ConfigureAwait(true);

        var waiter = source.BorrowReadOnlyMemoryAsync(CancellationToken.None).AsTask();
        source.Dispose();
        release.SetResult(true);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => borrowTask);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter);
        Assert.False(stream.CopyDestination!.CanRead);
        Assert.Equal(1, stream.CopyStarts);
    }

    [Fact]
    public async Task BufferedStreamSource_ThrowingOwnedStreamDoesNotLeakPooledCopy()
    {
        var stream = new GatedNonSeekableStream(TinyPng, Task.CompletedTask) { ThrowOnDispose = true };
        var source = BufferedStreamSource.UseStreamRemainderAndDisposeWithSource(stream);
        await source.BorrowReadOnlyMemoryAsync(default);
        Assert.True(stream.CopyDestination!.CanRead);
        Assert.Throws<IOException>(source.Dispose);
        Assert.False(stream.CopyDestination.CanRead);
        source.Dispose();
    }

    [Fact]
    public async Task ImageJob_CanvasOnly_WriteJsonJobAndInputs_Succeeds()
    {
        using var job = new ImageJob();
        using var prepared = await job.CreateCanvasBgra32(2, 2, AnyColor.Black)
            .EncodeToBytes(new GifEncoder())
            .Finish()
            .WriteJsonJobAndInputs(deleteFilesOnDispose: true);

        Assert.True(File.Exists(prepared.JsonPath));
    }

    private sealed class TrackingSafeHandle : SafeHandle
    {
        public bool Released { get; private set; }
        public TrackingSafeHandle() : base(IntPtr.Zero, ownsHandle: true) => SetHandle(new IntPtr(1));
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle()
        {
            Released = true;
            return true;
        }
    }

    private sealed class ThrowingDisposeMemoryStream(byte[] data) : MemoryStream(data)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                throw new IOException("simulated close failure");
            }
        }
    }

    private sealed class PartialCancelStream(byte[] data, bool canSeek, CancellationTokenSource? cancelAfterFirstChunk) : Stream
    {
        private int _pos;
        private bool _canceledOnce;

        public override bool CanRead => true;
        public override bool CanSeek => canSeek;
        public override bool CanWrite => false;
        public override long Length => canSeek ? data.Length : throw new NotSupportedException();
        public override long Position
        {
            get => canSeek ? _pos : throw new NotSupportedException();
            set
            {
                if (!canSeek) throw new NotSupportedException();
                _pos = (int)value;
            }
        }
        public override void Flush() { }
        public Stream? CopyDestination { get; private set; }
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            CopyDestination = destination;
            return base.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        private bool _failNextRead;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_failNextRead)
            {
                _failNextRead = false;
                throw new IOException("Read failed after first chunk");
            }
            return ReadChunk(buffer.AsSpan(offset, count), default);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(ReadChunk(buffer.AsSpan(offset, count), cancellationToken));
        }
#if NETCOREAPP
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask<int>(ReadChunk(buffer.Span, cancellationToken));
        }
#endif
        private int ReadChunk(Span<byte> dest, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pos >= data.Length) return 0;

            if (!_canceledOnce)
            {
                _canceledOnce = true;
                var n = Math.Min(2, Math.Min(dest.Length, data.Length - _pos));
                data.AsSpan(_pos, n).CopyTo(dest);
                _pos += n;
                if (cancelAfterFirstChunk == null) _failNextRead = true;
                else cancelAfterFirstChunk.Cancel();
                return n;
            }

            var rem = Math.Min(dest.Length, data.Length - _pos);
            data.AsSpan(_pos, rem).CopyTo(dest);
            _pos += rem;
            return rem;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!canSeek) throw new NotSupportedException();
            _pos = origin switch
            {
                SeekOrigin.Begin => (int)offset,
                SeekOrigin.Current => _pos + (int)offset,
                SeekOrigin.End => data.Length + (int)offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return _pos;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class GatedNonSeekableStream(byte[] data, Task gate) : Stream
    {
        private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pos;
        public int CopyStarts;
        public Task EnteredFirstRead => _entered.Task;
        public Stream? CopyDestination { get; private set; }
        public bool ThrowOnDispose { get; set; }

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            CopyDestination = destination;
            return base.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && ThrowOnDispose) throw new IOException("Close failed");
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_pos == 0)
            {
                Interlocked.Increment(ref CopyStarts);
                _entered.TrySetResult(true);
                await gate.ConfigureAwait(false);
            }
            if (_pos >= data.Length) return 0;
            var n = Math.Min(count, data.Length - _pos);
            Buffer.BlockCopy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
#if NETCOREAPP
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos == 0)
            {
                Interlocked.Increment(ref CopyStarts);
                _entered.TrySetResult(true);
                await gate.ConfigureAwait(false);
            }
            if (_pos >= data.Length) return 0;
            var n = Math.Min(buffer.Length, data.Length - _pos);
            data.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return n;
        }
#endif
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
