using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Imageflow.Bindings;
using Imageflow.Fluent;
using Imageflow.Internal.Helpers;
using Imageflow.IO;
using Xunit;

namespace Imageflow.Test;

public class LifetimeTests
{
    [Fact]
    public void EveryDisposableTypeInAssemblyIsRegisteredInContractTests()
    {
        var assembly = typeof(ImageJob).Assembly;
        var concreteTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface
                && !t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                && t.Namespace != "Imageflow.Internal.Helpers.Unused")
            .ToArray();

        // 1. Every concrete IAsyncMemorySource must be covered by DisposedSourcesRejectBothBorrowPaths.
        var discoveredSources = concreteTypes
            .Where(t => typeof(IAsyncMemorySource).IsAssignableFrom(t))
            .OrderBy(t => t.FullName)
            .ToArray();
        var testedSources = new[]
        {
            typeof(BufferedStreamSource),
            typeof(BytesSourceAdapter),
            typeof(FileSource),
            typeof(MemorySource),
        }.OrderBy(t => t.FullName).ToArray();
        Assert.Equal(testedSources, discoveredSources);

        // 2. Every concrete IOutputDestination must be covered by DisposedDestinationsCannotReopenOrFlush.
        var discoveredDestinations = concreteTypes
            .Where(t => typeof(IOutputDestination).IsAssignableFrom(t))
            .OrderBy(t => t.FullName)
            .ToArray();
        var testedDestinations = new[]
        {
            typeof(BytesDestination),
            typeof(FileDestination),
            typeof(StreamDestination),
        }.OrderBy(t => t.FullName).ToArray();
        Assert.Equal(testedDestinations, discoveredDestinations);

        // 3. Every concrete SafeHandle must have refcounting & disposal contract coverage.
        var discoveredHandles = concreteTypes
            .Where(t => typeof(SafeHandle).IsAssignableFrom(t))
            .OrderBy(t => t.FullName)
            .ToArray();
        var testedHandles = new[]
        {
            typeof(JobContextHandle),
            typeof(JsonResponseHandle),
        }.OrderBy(t => t.FullName).ToArray();
        Assert.Equal(testedHandles, discoveredHandles);

        // 4. Every concrete MemoryManager<byte> must have pin-lifetime & post-dispose contract coverage.
        var discoveredManagers = concreteTypes
            .Where(t => typeof(MemoryManager<byte>).IsAssignableFrom(t))
            .OrderBy(t => t.FullName)
            .ToArray();
        var testedManagers = new[]
        {
            typeof(SafeHandleMemoryManager),
        }.OrderBy(t => t.FullName).ToArray();
        Assert.Equal(testedManagers, discoveredManagers);

        // 5. Every concrete IDisposable in Imageflow.Net must be explicitly accounted for here so
        //    new disposable types cannot bypass double-dispose and post-dispose contract coverage.
        var discoveredDisposables = concreteTypes
            .Where(t => typeof(IDisposable).IsAssignableFrom(t))
            .OrderBy(t => t.FullName)
            .ToArray();
        var testedDisposables = testedSources
            .Concat(testedDestinations)
            .Concat(testedHandles)
            .Concat(testedManagers)
            .Concat(
            [
                typeof(JobContext),
                typeof(ImageflowJsonResponse),
                typeof(MemoryJsonResponse),
#pragma warning disable CS0618 // Legacy/obsolete disposable types remain covered until removed.
                typeof(ImageflowUnmanagedReadStream),
                typeof(FluentBuildJob),
                typeof(BytesSource),
                typeof(StreamSource),
#pragma warning restore CS0618
                typeof(ImageJob),
                typeof(FinishJobBuilder),
                typeof(ImageJob).GetNestedType("SubprocessFilesystemJob",
                    System.Reflection.BindingFlags.NonPublic)!,
                typeof(TemporaryFile),
                typeof(TemporaryMemoryFile),
            ])
            .Distinct()
            .OrderBy(t => t.FullName)
            .ToArray();

        var missing = discoveredDisposables.Except(testedDisposables).Select(t => t.FullName).ToArray();
        Assert.True(missing.Length == 0,
            $"Untested IDisposable type(s) added to Imageflow.Net: {string.Join(", ", missing)}. " +
            "Add double-dispose and post-dispose contract coverage in LifetimeTests and register the type here.");
        Assert.Equal(testedDisposables, discoveredDisposables);
    }

    [Fact]
    public async Task LegacyAndHelperDisposablesAreIdempotent()
    {
#pragma warning disable CS0618
        var bytesSource = new BytesSource(new byte[1]);
        bytesSource.Dispose();
        bytesSource.Dispose();

        using var backing = new MemoryStream(new byte[1]);
        var streamSource = new StreamSource(backing, disposeUnderlying: false);
        streamSource.Dispose();
        streamSource.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => streamSource.GetBytesAsync(default));

        var legacyJob = new FluentBuildJob();
        legacyJob.Dispose();
        legacyJob.Dispose();
        Assert.Throws<ObjectDisposedException>(() => legacyJob.Finish());
#pragma warning restore CS0618

        var memResponse = new MemoryJsonResponse(200, new byte[] { (byte)'{', (byte)'}' });
        memResponse.Dispose();
        memResponse.Dispose();

        var tempFile = TemporaryFile.CreateProvider().Create(cleanup: true, capacity: 16);
        tempFile.Dispose();
        tempFile.Dispose();
        Assert.False(File.Exists(tempFile.Path));
    }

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
