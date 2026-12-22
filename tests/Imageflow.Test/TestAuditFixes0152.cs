using System.Reflection;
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
        Assert.Equal(0, atEnd.Count);

        ms.Position = 15;
        Assert.True(ms.TryGetBufferSliceAfterPosition(out var pastEnd));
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
    public void JobContext_RequestCancellation_AfterDispose_DoesNotThrow()
    {
        var ctx = new JobContext();
        var requestCancel = typeof(JobContext).GetMethod("RequestCancellation",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        ctx.Dispose();

        var ex = Record.Exception(() => requestCancel.Invoke(ctx, null));
        Assert.Null(ex);
    }

    [Fact]
    public void JobContext_AddInputBytes_EmptyArrayOffsetZeroCountZero_DoesNotThrowArgumentOutOfRange()
    {
        using var ctx = new JobContext();
        // Should pass bounds validation (native side may accept or reject 0-byte input,
        // but managed bounds check must not throw ArgumentOutOfRangeException).
        var ex = Record.Exception(() => ctx.AddInputBytes(0, Array.Empty<byte>(), 0, 0));
        Assert.IsNotType<ArgumentOutOfRangeException>(ex);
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

        var field = typeof(FinishJobBuilder).GetField("_tokenSource",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var cts = (CancellationTokenSource)field.GetValue(builder)!;

        await builder.InProcessAndDisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => cts.Cancel());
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
    public async Task BufferedStreamSource_CancelledCopy_DoesNotLeavePartialBuffer()
    {
        using var cts = new CancellationTokenSource();
        using var failing = new CancellingStream(cts);
        using var source = BufferedStreamSource.BorrowStreamRemainder(failing);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => source.BorrowReadOnlyMemoryAsync(cts.Token).AsTask());

        var copyField = typeof(BufferedStreamSource).GetField("_copy",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Null(copyField.GetValue(source));
    }

    private sealed class CancellingStream(CancellationTokenSource cts) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }
#if NETCOREAPP
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(0);
        }
#endif
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
