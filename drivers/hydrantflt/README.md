# `hydrantflt.sys` (Experimental Cloud Files Read-Alignment Minifilter)

`hydrantflt.sys` is an experimental Windows File System Minifilter (`fltmgr.sys`) attached at altitude **`370050`** (`FSFilter Activity Monitor`) — strictly above Microsoft's `cldflt.sys` (`180451`) — to eliminate Win32 Error `327` (`STATUS_INVALID_OFFSET_ALIGNMENT`) on persistent `CF_HYDRATION_POLICY_PARTIAL` and `PROGRESSIVE` placeholders.

> **Note:** You don't need this driver for correct reads: Hydrant's default, `--policy auto`, always uses full hydration, which never fails odd-offset reads but makes the first read of a file wait for the whole file. This driver only matters if you choose `--policy partial --unsafe-on-demand` or `--policy progressive --unsafe-on-demand`. It removes the Win32 `327` and `379` errors there, but it hasn't been shown to prevent the zero-filled reads those policies can return. `hydrant doctor` shows whether the service is running.

## How It Works

1. **`HydrantInstanceSetup`:** Attaches only to NTFS volumes (where `cldflt.sys` runs).
2. **`HydrantPostCreate`:** Queries `FileAttributeTagInformation` once per file stream. Only files marked with `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` or a Cloud Files reparse tag (`0x9000001A..0x9000F01A`) receive a `HYDRANT_STREAM_CONTEXT`. All other files on the system take an immediate pass-through path.
3. **`HydrantPreRead`:** For unaligned cached reads (`PASSIVE_LEVEL`, non-paging, non-`IRP_NOCACHE`, `<= 4 MiB`) on marked cloud placeholders:
   - Disallows Fast I/O (`FLT_PREOP_DISALLOW_FASTIO`) so the I/O Manager reissues a standard `IRP_MJ_READ`.
   - Rounds the offset and length outward to 4 KB boundaries and calls `FltReadFile` downward into `cldflt.sys` (strictly below `hydrantflt.sys` — zero recursion).
   - Copies the exact requested slice into the caller's locked buffer, advances `CurrentByteOffset` for synchronous handles, and completes the IRP with `FLT_PREOP_COMPLETE`.

## Building

Requires Visual Studio 2022 C++ Build Tools and the Windows Driver Kit (WDK):

```powershell
.\drivers\hydrantflt\build.ps1
```

To also test-sign `hydrantflt.sys` with a local self-signed certificate:

```powershell
.\drivers\hydrantflt\build.ps1 -TestSign
```

## Live Verification (Windows 11 `10.0.26200`)

With `hydrantflt.sys` attached at altitude `370050` above `CldFlt` (`180451`) on persistent `--policy partial` (no `--streaming`):

```text
Repro327 (persistent partial, sync odd offset 42905): PASS
Repro379 (persistent partial, async odd offset 3901): PASS
Stress200 (200 random odd sync+async reads, 250,007 B persistent partial): PASS (200/200 byte-exact)
```

## Testing Safely (VM or Test-Signing Machine)

1. Enable Test Signing (elevated PowerShell, then reboot):
   ```powershell
   bcdedit /set testsigning on
   ```
2. Trust the test certificate in `LocalMachine\Root` and `LocalMachine\TrustedPublisher`.
3. Enable Driver Verifier on `hydrantflt.sys` to catch any pool leaks, IRQL violations, or buffer bugs:
   ```powershell
   verifier /standard /driver hydrantflt.sys
   ```
4. Install and start on demand (`StartType = 3`, never auto-loads at boot):
   ```powershell
   Start-Process rundll32.exe -ArgumentList "setupapi,InstallHinfSection DefaultInstall 132 `"$PWD\drivers\hydrantflt\bin\x64\hydrantflt.inf`"" -Wait
   fltmc load hydrantflt
   fltmc instances   # verify HydrantFlt Instance at altitude 370050 above cldflt (180451)
   ```
5. Unload cleanly when finished:
   ```powershell
   fltmc unload hydrantflt
   ```
