# Your first Cloud Files provider

This walks through [`samples/HelloProvider`](../samples/HelloProvider/Program.cs), the smallest useful provider: a folder with one file, `hello.txt`, whose bytes live in memory until a program reads them. It's about 200 lines, and every Windows call it makes comes from `Hydrant.CfApi` (the `src/Hydrant.Interop` project), so you can copy it as the start of your own provider.

You need Windows 10 1709 or later, an NTFS drive, and the .NET 11 SDK.

## Run it

```powershell
dotnet run --project samples/HelloProvider -- C:\HelloRoot
```

Open `C:\HelloRoot` in Explorer. `hello.txt` is there at full size, but takes no space on disk. Open it, and the sample prints the request Windows sent. Press Enter in the terminal to stop; the folder is cleaned up.

## The five steps

### 1. Register the folder as a sync root

`CfRegisterSyncRoot` tells the Cloud Files driver (`cldflt.sys`) that a folder belongs to a provider. You give it a name, a version, an identity blob of your choosing, a provider GUID, and policies:

- **Hydration policy** says how much of a file Windows asks for. The sample uses `FULL`, the simplest. Hydrant uses `PARTIAL` so it can serve exact byte ranges.
- **Population policy** says whether Windows asks you for folder contents on demand. `ALWAYS_FULL` means you create every placeholder yourself, up front.

### 2. Connect

`CfConnectSyncRoot` registers your callbacks and returns a connection key. The callbacks are native function pointers. `CfCallbackBridge` provides them, and routes each call back to your object through the `GCHandle` you pass as the callback context. Your object implements `ICfCallbackSink`.

Never let an exception escape a callback: it would unwind into the kernel's caller. `CfCallbackBridge` catches everything for you.

### 3. Create placeholders

`CfCreatePlaceholders` makes files that have a name, size and timestamps but no data. Each one carries a **file identity**: up to 4 KB of bytes you choose, handed back to you in every callback for that file. Hydrant stores the file's size and SHA-256 there; the sample stores its name.

### 4. Answer FETCH_DATA

When a program reads a placeholder, Windows calls your fetch callback with the range it needs. You answer with `CfExecute` and a `TRANSFER_DATA` operation. Three rules catch almost everyone:

- **4 KB alignment.** Every transfer must start on a 4 KB boundary, and its length must be a multiple of 4 KB unless it ends at end of file. The sample's file is smaller than 4 KB, so one transfer from offset 0 is legal.
- **`ParamSize` is 40, not 48.** Use `CfAbi.TransferDataParamSize`, which matches the SDK's `CF_SIZE_OF_OP_PARAM` macro.
- **The correlation vector dies with the callback.** The sample answers inside the callback, so passing `info.CorrelationVector` is fine. If you answer later from another thread, as Hydrant does, pass `null`.

### 5. Acknowledge dehydration

When someone picks "Free up space", Windows asks first. Answer with `ACK_DEHYDRATE` and a success status, or refuse with a `STATUS_CLOUD_FILE_*` code.

## Where to go next

- Serve bigger files in 4 KB-aligned chunks. `RangeMath` in `Hydrant.Core` does the arithmetic.
- Answer from a worker thread instead of the callback, so slow sources don't block Windows. `HydrationCoordinator` shows how, including partial cancels.
- Read [the `cldflt.sys` Field Guide](cldflt-field-guide.md) before you ship. Each of its traps cost a real bug.
