# TaskForkerLib

English | [简体中文](README.zh-CN.md)

TaskForkerLib is a cross-platform .NET 8 utility library for bidirectional RPC, remote objects and reflection, virtualized environment launching, and process supervision. The server and client use the same object channel, and either side can initiate RPC calls.

- Bidirectional method, property, event, and delegate invocation, with in-place `ref/out` updates and nested callbacks
- Remote handles for complex objects, reference counting, `DummyObject`, and `RemoteInvoker` with same-side direct invocation and cross-side RPC
- Remote reflection for constructors, indexers, generics, assemblies, modules, interface maps, generic constraints, and typed attributes
- `AutoNegotiatingTransport`, which tries Named Pipes, UDS, shared memory, Reliable UDP, and TCP loopback according to capability and priority, with automatic fallback after failures
- Shared-memory frame leases that carry complete RPC frames directly, while preserving the explicit raw lease API
- Detection and composition of Wine, WSL, Box64, and Box86, including environment variables, Ready/Ack environment handshakes, and host/guest path conversion
- Heartbeats, graceful-disconnect acknowledgement, automatic client exit, and bounded server restart with exponential backoff
- Standalone Avalonia server and client GUIs, complete `Advanced reflection` validation, and a headless two-process smoke mode

## Documentation

- [Complete multi-file usage guide (Chinese)](documents/README.md)
- [Example scenarios, GUI, and runtime validation (Chinese)](documents/20-example-scenarios.md)
- [ExampleDemo index (Chinese)](samples/ExampleDemo/README.md)
- The parent directory's `exampledemo` junction points to `Codes/samples/ExampleDemo`; this directory is the only canonical source
- [Avalonia server/client example (Chinese)](samples/ExampleDemo/README-Avalonia.md)
- [Integration tests](tests/TaskForkerLib.Tests)
- [Windows/Linux/macOS CI matrix](.github/workflows/ci.yml)

## Build and Test

```powershell
dotnet restore TaskForkerLib.sln
dotnet build TaskForkerLib.sln --no-restore --nologo
dotnet exec --roll-forward LatestMajor tests/TaskForkerLib.Tests/bin/Debug/net8.0/TaskForkerLib.Tests.dll
```

Release validation also covers `ExampleDemo.Scenario9_DummyReflection`, all eight Unified scenarios, the Scenario 2 two-process test, and the Avalonia two-process smoke test. See the [example scenarios, GUI, and runtime validation guide (Chinese)](documents/20-example-scenarios.md) for commands, success markers, and example limitations.

Run the remote reflection example independently:

```powershell
dotnet run --project samples/ExampleDemo/ExampleDemo.Scenario9_DummyReflection --no-restore
```

The success marker is `SCENARIO9_PASS`.

## Avalonia GUI

```powershell
# Terminal 1
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Server

# Terminal 2
dotnet run --project samples/ExampleDemo/ExampleDemo.Avalonia.Client
```

On headless systems, append `-- --smoke-server` and `-- --smoke-client` respectively. The client reuses the GUI's eight advanced reflection checks and reports `SMOKE_CLIENT_REFLECTION_PASS_COUNT 8` and `SMOKE_CLIENT_PASS` on success. The server reports `SMOKE_SERVER_PASS` after confirming that the same remote instance transitions from `alive` to `disposed`.

## Validation Boundaries

- `IFrameLeaseConnection` allows `ObjectChannel` to write and read complete frames directly in the shared mapped region. Explicit raw-data leases are provided by `ISharedMemoryLeaseConnection`. Background concurrent dispatch and object serialization may still copy or allocate data, so the library does not claim absolute end-to-end zero-copy behavior for every RPC path.
- Wine, WSL, Box64, and Box86 are external runtimes. They must be installed on the target machine, or their executable locations must be supplied through the client or server configuration.
- Executable validation in the current workspace was performed on Windows. Linux and macOS are covered by the CI matrix, which does not replace runtime and desktop deployment validation on corresponding physical hosts.

## Author and License

TaskForkerLib is developed and maintained by **Balthasar**.

This project is licensed under the [Apache License 2.0](LICENSE). See [NOTICE](NOTICE) for copyright and attribution information.

## Platform Testing Status

TaskForkerLib is designed for complex cross-platform interprocess RPC across multiple environments. It has not yet undergone comprehensive testing on macOS.
