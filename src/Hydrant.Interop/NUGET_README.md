# Hydrant.CfApi

Zero-dependency, NativeAOT-ready `.NET 11` C# bindings for the Windows Cloud Files API (`cfapi.h` / `cldapi.dll` / `cldflt.sys`), verified byte-for-byte in CI against MSVC `<cfapi.h>` struct sizes, field offsets, and `CF_SIZE_OF_OP_PARAM` union headers.

## Features

- Pure `[LibraryImport("cldapi.dll")]` P/Invokes (`CfNative`) — zero `[ComImport]`, zero reflection, zero marshalling allocations.
- `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]` native callback bridge (`CfCallbackBridge` + `ICfCallbackSink`) that catches managed exceptions before the kernel callback boundary.
- Exact `CF_SIZE_OF_OP_PARAM` calculations via `CfAbi.TransferDataParamSize`, `RetrieveDataParamSize`, `AckDataParamSize`, `TransferPlaceholdersParamSize`, and `AckDehydrateParamSize`.
- Built-in `CfAbi.DumpAbiLayout()` helper for diffing struct layouts against native C++ `<cfapi.h>`.

## Repository & Field Guide

- Source & CLI engine: [https://github.com/emalinow-ctrl/hydrant](https://github.com/emalinow-ctrl/hydrant)
- Kernel traps & reference: [The Unofficial `cldflt.sys` Field Guide](https://github.com/emalinow-ctrl/hydrant/blob/main/docs/cldflt-field-guide.md)
