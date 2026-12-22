# Imageflow.Net reliability checks

Use the .NET 10 SDK from the repository root. Run these before handing off changes.

```sh
dotnet build src/Imageflow/Imageflow.Net.csproj -c Release
dotnet test tests/Imageflow.Test/Imageflow.Test.csproj -c Release --filter "Category!=LeakTest"
```

Windows also runs net481. For interop changes run the fast suite with `-f net8.0 --arch x86` on Windows. The build packs and validates against 0.10.2. Keep both shipped packages' dependency groups unchanged. Fix SDK analyzer errors in `src/Imageflow` at the source.

## Invariants

- Keep Imageflow imports in `NativeMethods`. Use Cdecl, I1 for C bool only, UIntPtr for size_t and out long for int64_t*. Reject empty inputs and null pins before native calls. `NativeAbiTests` checks every import offline. When changing the supported ABI, refresh `tests/Imageflow.Test/imageflow_abi_3_1.h` from the tagged upstream header, record its revision and review both sides. The 3.2 header includes two exports beyond our 3.1 minimum.
- Acquire the parent SafeHandle reference before publishing a child pointer. Roll back failed acquisitions and release in reverse order. Pin each managed input once. Never dispose copies of the same MemoryHandle. A pin keeps native owners alive through the last Unpin. Coordinate ordinary spans with disposal and never finalize a MemoryManager (CA2015).
- Give each disposable one owner. Use `using` or an explicit ownership transfer, including writers, pooled streams, responses, processes and timer sources. Mark disposed before child cleanup, release every sibling even on failure, tolerate repeated disposal and reject further work with ObjectDisposedException. `LifetimeTests` enforces assembly-wide coverage of all `IDisposable`, `SafeHandle`, `MemoryManager<byte>`, source and destination types. CA2000 and CA2213 cannot infer every factory or ownership transfer.
- Preserve segment offsets and lengths, terminate strings at the encoded length and bound file buffers independently of size hints. Publish a pooled copy only on success. Restore seekable inputs on failure and reject retries on consumed non-seekable inputs.
- Serialize cancellation with the start of termination. Keep copy gates alive through all waiters. Await process exit and both pipe EOFs with cancellation active. Extend `TestMemorySafety`, `TestAuditFixes0152`, `LifetimeTests` or `ImageJobSubprocessTests` with counters and explicit gates. Use timeouts only as deadlock limits.
