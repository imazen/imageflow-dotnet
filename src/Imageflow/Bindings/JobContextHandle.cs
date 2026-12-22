using System.Runtime.ConstrainedExecution;

using Imageflow.Internal.Helpers;

using Microsoft.Win32.SafeHandles;

namespace Imageflow.Bindings;

/// <summary>
/// The handle is ready even if there is an error condition stored in the context.
///
/// AddRef and Release should be called.
/// </summary>
internal sealed class JobContextHandle : SafeHandleZeroOrMinusOneIsInvalid, IAssertReady
{
    public JobContextHandle()
        : base(true)
    {
        //TODO: On .NET 6+, we could use AssemblyLoadContext.ResolvingUnmanagedDll event instead...
        //But most likely, it's only happening on .NET Framework anyway.
        //var timer = Stopwatch.StartNew();
        var ptr = NativeLibraryLoader.FixDllNotFoundException("imageflow", () => NativeMethods.imageflow_context_create(NativeMethods.ABI_MAJOR, NativeMethods.ABI_MINOR));
        //timer.Stop();
        //Debug.WriteLine($"{timer.ElapsedMilliseconds}ms"); //4ms (when pinvoke 'just' works) to 27ms (when we have to go looking for the binary)
        if (ptr == IntPtr.Zero)
        {

            if (NativeMethods.imageflow_abi_compatible(NativeMethods.ABI_MAJOR, NativeMethods.ABI_MINOR))
            {
                throw new ImageflowException("Failed to create Imageflow JobContext (yet other calls succeed); this may indicate an out-of-memory condition.");
            }
            var major = NativeMethods.imageflow_abi_version_major();
            var minor = NativeMethods.imageflow_abi_version_minor();
            throw new NotSupportedException(
                $"Upgrade the Imageflow.NativeRuntime.** packages: these Imageflow.Net bindings only support ABI {NativeMethods.ABI_MAJOR}.{NativeMethods.ABI_MINOR} and higher minor versions. libimageflow ABI {major}.{minor} is installed and loaded.");
        }
        SetHandle(ptr);
    }

    // A child reference can keep the native allocation alive after logical disposal.
    internal volatile bool Terminating;
    public bool IsValid => !IsInvalid && !IsClosed;

    public void AssertReady()
    {
        ObjectDisposedHelper.ThrowIf(Terminating || !IsValid, this);
    }

    public Exception? DisposeAllowingException()
    {
        if (!IsValid)
        {
            return null;
        }

        try
        {
            if (!NativeMethods.imageflow_context_begin_terminate(this))
            {
                return ImageflowException.FromContext(this);
            }
        }
        finally
        {
            Dispose();
        }
        return null;
    }

#pragma warning disable SYSLIB0004
    [ReliabilityContract(Consistency.WillNotCorruptState, Cer.Success)]
#pragma warning restore SYSLIB0004
    protected override bool ReleaseHandle()
    {
        NativeMethods.imageflow_context_destroy(handle);
        return true;
    }
}
