using System.Runtime.ConstrainedExecution;

using Imageflow.Internal.Helpers;

using Microsoft.Win32.SafeHandles;

namespace Imageflow.Bindings;

/// <summary>
/// A child SafeHandle that increments the reference count on JobContextHandle when created and decrements it when disposed.
///
/// </summary>
internal sealed class JsonResponseHandle : SafeHandleZeroOrMinusOneIsInvalid, IAssertReady
{
    internal static JsonResponseHandle Create(JobContextHandle parent, IntPtr ptr)
    {
        if (ptr == IntPtr.Zero || ptr == new IntPtr(-1))
        {
            throw new ImageflowAssertionFailed("Native code returned an invalid JSON response");
        }

        // The constructor cannot publish a pointer before acquiring the parent.
        var response = new JsonResponseHandle(parent);
        response.SetHandle(ptr);
        return response;
    }

    private JsonResponseHandle(JobContextHandle parent)
        : base(true)
    {
        ParentContext = parent ?? throw new ArgumentNullException(nameof(parent));
        parent.AssertReady();

        var addRefSucceeded = false;
        parent.DangerousAddRef(ref addRefSucceeded);
        if (!addRefSucceeded)
        {
            throw new ArgumentException("SafeHandle.DangerousAddRef failed", nameof(parent));
        }
    }

    public JobContextHandle ParentContext { get; }

    public bool IsValid => !IsInvalid && !IsClosed && !ParentContext.Terminating && ParentContext.IsValid;

    public void AssertReady()
    {
        ObjectDisposedHelper.ThrowIf(!ParentContext.IsValid, ParentContext);
        ObjectDisposedHelper.ThrowIf(!IsValid, this);
    }

#pragma warning disable SYSLIB0004
    [ReliabilityContract(Consistency.WillNotCorruptState, Cer.Success)]
#pragma warning restore SYSLIB0004
    protected override bool ReleaseHandle()
    {
        // SafeHandle calls ReleaseHandle once, only for a published, valid pointer.
        try
        {
            NativeMethods.imageflow_json_response_destroy(ParentContext, handle);
        }
        finally
        {
            ParentContext.DangerousRelease();
        }
        return true;
    }
}
