using System.Runtime.ExceptionServices;

namespace Imageflow.Internal.Helpers;

internal static class DisposeHelpers
{
    // Keep the first failure and its stack, but always release the remaining siblings.
    internal static void TryDispose<T>(T child, ref Exception? failure) where T : IDisposable
    {
        try
        {
            child.Dispose();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
    }

    internal static void Rethrow(Exception? failure)
    {
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
