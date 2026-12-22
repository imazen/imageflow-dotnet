using System.Buffers;
using Imageflow.Fluent;
using Xunit;

namespace Imageflow.Test;

public class LifetimeTests
{
    [Fact]
    public async Task JobDisposesEveryChildOnceEvenIfSeveralThrow()
    {
        var first = new Owner(new IOException("input"));
        var second = new Owner();
        var output = new FailingStream();
        var last = new MemoryStream();
        var job = new ImageJob();
        job.Decode(MemorySource.TakeOwnership(first, MemoryLifetimePromise.MemoryOwnerDisposedByMemorySource));
        job.Decode(MemorySource.TakeOwnership(second, MemoryLifetimePromise.MemoryOwnerDisposedByMemorySource));
        job.AddOutput(2, new StreamDestination(output, true));
        job.AddOutput(3, new StreamDestination(last, true));
        using var finish = job.Finish();

        Assert.Same(first.Error, Assert.Throws<IOException>(job.Dispose));
        job.Dispose();
        Assert.Equal(1, first.Disposals);
        Assert.Equal(1, second.Disposals);
        Assert.Equal(1, output.Disposals);
        Assert.False(last.CanWrite);
        Assert.Throws<ObjectDisposedException>(() => job.Decode(new byte[1]));
        Assert.Throws<ObjectDisposedException>(() => job.Finish());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => finish.InProcessAsync());
    }

    [Fact]
    public async Task DisposedSourcesRejectBothBorrowPaths()
    {
        var owner = new Owner();
        using var stream = new MemoryStream();
        IAsyncMemorySource[] sources =
        [
            MemorySource.TakeOwnership(owner, MemoryLifetimePromise.MemoryOwnerDisposedByMemorySource),
            MemorySource.Borrow(new byte[1]),
            BufferedStreamSource.BorrowStreamRemainder(stream),
#pragma warning disable CS0618 // The adapter still accepts the legacy source type.
            new BytesSourceAdapter(new BytesSource(new byte[1])),
#pragma warning restore CS0618
            FileSource.FromPath("never-opened")
        ];

        foreach (var source in sources)
        {
            source.Dispose();
            source.Dispose();
            Assert.Throws<ObjectDisposedException>(() => ((IMemorySource)source).BorrowReadOnlyMemory());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => source.BorrowReadOnlyMemoryAsync(default).AsTask());
        }
        Assert.True(stream.CanRead);
        Assert.Equal(1, owner.Disposals);
    }

    [Fact]
    public async Task DisposedDestinationsCannotReopenOrFlush()
    {
        var bytes = new BytesDestination();
        var file = FileDestination.ToPath("never-opened");
        var stream = new FailingStream();
        var destination = new StreamDestination(stream, true);
        Assert.Throws<IOException>(destination.Dispose);
        foreach (var sink in new IOutputDestination[] { bytes, file, destination })
        {
            sink.Dispose();
            sink.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => sink.RequestCapacityAsync(1));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => sink.FlushAsync(default));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => sink.WriteAsync(new ArraySegment<byte>([1]), default));
        }
        Assert.Equal(1, stream.Disposals);
        foreach (var sink in new IOutputSink[] { bytes, file })
        {
            Assert.Throws<ObjectDisposedException>(() => sink.SetHints(new OutputSinkHints(1, false, false)));
            Assert.Throws<ObjectDisposedException>(sink.Finished);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => ((IAsyncOutputSink)sink).FinishedAsync(default).AsTask());
        }
    }

    [Fact]
    public async Task DisposedBuilderCannotStartWorkOrCreateAnotherTimeout()
    {
        using var job = new ImageJob();
        var finish = job.Finish().WithCancellationTimeout(Timeout.Infinite);
        finish.Dispose();
        finish.Dispose();
        Assert.Throws<ObjectDisposedException>(() => finish.SetCancellationTimeout(100));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => finish.InProcessAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => finish.InSubprocessAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void FileBufferIsBoundedRegardlessOfSizeHint(bool? multipleWrites)
    {
        var hints = new OutputSinkHints(long.MaxValue, multipleWrites, true);
        Assert.InRange(FileDestination.GetBufferSize(hints), 1, 80 * 1024);
    }

    private sealed class Owner(IOException? error = null) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory { get; } = new byte[1];
        public int Disposals { get; private set; }
        public IOException? Error => error;
        public void Dispose()
        {
            Disposals++;
            if (error != null) throw error;
        }
    }

    private sealed class FailingStream : MemoryStream
    {
        public int Disposals { get; private set; }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            Disposals++;
            throw new IOException("output");
        }
    }
}
