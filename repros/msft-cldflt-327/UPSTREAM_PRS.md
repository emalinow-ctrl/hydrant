# Ready-to-Submit Official Microsoft Open-Source Pull Requests

Three small, high-signal pull requests backed directly by the `<cfapi.h>` ABI check (`tests/abi-check/abi_check.cpp`) and `repros/msft-cldflt-327/repro_cldflt_327.cpp`.

---

## PR 1 — `microsoft/winget-pkgs` (`XS`, Fastest Automated Merge)

- **Target path in `microsoft/winget-pkgs`:** `manifests/e/emalinow-ctrl/Hydrant/0.8.0/`
- **Files to copy verbatim:**
  - [`packaging/winget/emalinow-ctrl.Hydrant/emalinow-ctrl.Hydrant.yaml`](../../packaging/winget/emalinow-ctrl.Hydrant/emalinow-ctrl.Hydrant.yaml)
  - [`packaging/winget/emalinow-ctrl.Hydrant/emalinow-ctrl.Hydrant.installer.yaml`](../../packaging/winget/emalinow-ctrl.Hydrant/emalinow-ctrl.Hydrant.installer.yaml)
  - [`packaging/winget/emalinow-ctrl.Hydrant/emalinow-ctrl.Hydrant.locale.en-US.yaml`](../../packaging/winget/emalinow-ctrl.Hydrant/emalinow-ctrl.Hydrant.locale.en-US.yaml)
- **Local validation before opening PR:**
  ```powershell
  winget validate --manifest .\packaging\winget\emalinow-ctrl.Hydrant
  ```
- **PR Title:** `New package: emalinow-ctrl.Hydrant version 0.8.0`

---

## PR 2 — `MicrosoftDocs/sdk-api` (`XS`, Authoritative Win32 Docs Improvement)

- **Repository:** `https://github.com/MicrosoftDocs/sdk-api` (default branch: `docs`)
- **Files to edit under `sdk-api-src/content/cfapi/`:**

### 1. `ns-cfapi-cf_operation_parameters.md` (`ParamSize` field remarks)
Add to `-description` / `-remarks`:
> `ParamSize` must be set to the exact size of the active union member using the `CF_SIZE_OF_OP_PARAM(field)` macro (for example, `CF_SIZE_OF_OP_PARAM(TransferData)`, which evaluates to `40` bytes on 64-bit Windows), **not** `sizeof(CF_OPERATION_PARAMETERS)` (`48` bytes). Passing `sizeof(CF_OPERATION_PARAMETERS)` for smaller union members causes `CfExecute` to fail with `HRESULT_FROM_WIN32(ERROR_CLOUD_FILE_INVALID_REQUEST)` (`0x8007017C`).
>
> For `CF_OPERATION_TYPE_TRANSFER_DATA`, both `TransferData.Offset` and `TransferData.Length` must be aligned to 4 KB (`4096` bytes), except when `Offset + Length` equals the logical end of the file, even when `TransferData.CompletionStatus` indicates failure (`!= STATUS_SUCCESS`).

### 2. `ne-cfapi-cf_hydration_policy_primary.md` & `ne-cfapi-cf_hydration_policy_modifier.md`
Add to `-remarks`:
> Under `CF_HYDRATION_POLICY_PARTIAL` and `CF_HYDRATION_POLICY_PROGRESSIVE` without `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`, hydrated ranges are committed to NTFS sparse extents; cached unaligned reads straddling a hydrated-to-unhydrated boundary can fail with `ERROR_OFFSET_ALIGNMENT_VIOLATION` (`327`), and overlapped (`FILE_FLAG_OVERLAPPED`) unaligned hydration reads can fail with `ERROR_CLOUD_FILE_NOT_SUPPORTED` (`379`). Providers serving callers that issue arbitrary unaligned byte-offset reads should combine `PARTIAL` or `PROGRESSIVE` with `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` or use `CF_HYDRATION_POLICY_FULL`.

- **PR Title:** `docs(cfapi): clarify CF_OPERATION_PARAMETERS.ParamSize, failed-transfer 4 KB alignment, and STREAMING_ALLOWED behavior`
- **PR Body proof:** Attach the 5-row output from `repro_cldflt_327.cpp` and `abi_check.cpp`.

---

## PR 3 — `microsoft/CsWin32` (`S`, Highest C# / .NET Interop Engineering Signal)

- **Repository:** `https://github.com/microsoft/CsWin32`
- **Problem statement (file as an Issue first, then link the PR):**
  - `<cfapi.h>` defines two essential C preprocessor macros that `win32metadata` cannot emit into `.winmd`:
    1. `#define CF_SIZE_OF_OP_PARAM(field) (FIELD_OFFSET(CF_OPERATION_PARAMETERS, field) + FIELD_SIZE(CF_OPERATION_PARAMETERS, field))`
    2. `#define CF_CALLBACK_REGISTRATION_END {CF_CALLBACK_TYPE_NONE, NULL}`
  - Without `CF_SIZE_OF_OP_PARAM`, C# developers using `CsWin32` naturally write `opParams.ParamSize = (uint)Marshal.SizeOf<CF_OPERATION_PARAMETERS>()` (`48` on x64/arm64), which causes every `PInvoke.CfExecute` `TRANSFER_DATA` (`40`), `ACK_DATA` (`32`), or `ACK_DEHYDRATE` (`32`) call to fail at runtime with `0x8007017C` (`ERROR_CLOUD_FILE_INVALID_REQUEST`).
- **Proposed `CsWin32` addition:**
  - Emit helper factory/size properties on `CF_OPERATION_PARAMETERS` when `CF_OPERATION_PARAMETERS` is generated (e.g., `unsafe uint ParamSizeOfTransferData => (uint)(Marshal.OffsetOf<CF_OPERATION_PARAMETERS>(nameof(Anonymous)) + sizeof(_Anonymous_e__Union._TransferData_e__Struct))` or a `Create(in _TransferData_e__Struct)` factory that sets `ParamSize` automatically) plus `CF_CALLBACK_REGISTRATION.End`.
  - Include an xUnit generator test asserting `40` for `TransferData` and `32` for `AckData` / `AckDehydrate` on 64-bit targets.
