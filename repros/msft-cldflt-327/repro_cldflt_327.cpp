/*
 * repro_cldflt_327.cpp
 *
 * Zero-dependency standalone Win32 / <cfapi.h> C++ reproduction for two Windows 11
 * cldflt.sys partial-hydration defects:
 *
 *   1. Win32 Error 327 (ERROR_OFFSET_ALIGNMENT_VIOLATION / STATUS_INVALID_OFFSET_ALIGNMENT):
 *      Synchronous ReadFile at an odd offset (42,905) crossing from a previously-hydrated
 *      4 KB NTFS sparse extent ([28,672..45,056)) into unhydrated space on a 73,729-byte
 *      placeholder fails in the caller with error 327 AFTER CfExecute(TRANSFER_DATA)
 *      succeeds with S_OK. Control reads at 42,904 (% 4 == 0) and 45,056 (% 4096 == 0) pass.
 *
 *   2. Win32 Error 327 / 379 (ERROR_CLOUD_FILE_NOT_SUPPORTED / STATUS_CLOUD_FILE_NOT_SUPPORTED):
 *      Overlapped (FILE_FLAG_OVERLAPPED) unaligned ReadFile calls crossing into unhydrated
 *      ranges on partially-hydrated non-4KB-multiple placeholders (4,097 B and 250,007 B)
 *      fail with error 327 or 379 under persistent PARTIAL and PROGRESSIVE policies.
 *
 *   Both defects disappear completely when CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED
 *   is set on the sync root (or under CF_HYDRATION_POLICY_FULL), isolating the bug to
 *   cldflt.sys's persistent NTFS sparse-extent read-stitching / completion path.
 *
 * Build (MSVC x64 Developer Command Prompt):
 *   cl.exe /nologo /W4 /WX /EHsc /O2 repro_cldflt_327.cpp /link cldapi.lib
 *
 * Usage:
 *   repro_cldflt_327.exe [--log <diag-log-path>] [--root <base-dir>]
 *
 *   stdout carries the policy matrix only (format unchanged). Per-event diagnostics go to the
 *   diag log (default: repro_cldflt_327.diag.log in the current directory), written by both the
 *   provider process and every reader child, each line stamped with a QueryPerformanceCounter
 *   time in microseconds (system-wide, so lines from different processes can be ordered):
 *     - FETCH_DATA   one line per callback: requesting ProcessId + ImagePath
 *                    (CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO), RequiredFileOffset/RequiredLength,
 *                    the 4 KB-aligned range transferred and the CfExecute HRESULT.
 *     - RANGES       CfGetPlaceholderRangeInfo(CF_PLACEHOLDER_RANGE_INFO_ONDISK, 0, fileSize)
 *                    in the reader child at point (i) immediately after the second CreateFileW
 *                    returns and point (ii) immediately before the test ReadFile.
 *     - CASE / READER markers for each matrix cell (child PID, open/read/close results).
 *   --root sets the directory under which the per-row sync roots are created
 *   (default: %TEMP%), so a single antivirus path exclusion can cover exactly the test roots.
 */

#define WIN32_LEAN_AND_MEAN
#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
typedef LONG NTSTATUS;
#include <ntstatus.h>
#include <cfapi.h>

#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#ifndef CF_SIZE_OF_OP_PARAM
#define CF_SIZE_OF_OP_PARAM(field) \
    (FIELD_OFFSET(CF_OPERATION_PARAMETERS, field) + sizeof(((CF_OPERATION_PARAMETERS*)0)->field))
#endif

namespace {

constexpr DWORD kPageSize = 4096;

/* ---- Diagnostics log (shared by the provider process and reader children) ---- */

HANDLE g_diag = INVALID_HANDLE_VALUE;
const char* g_role = "provider";
LONGLONG g_qpcFreq = 0;

void DiagOpen(const std::wstring& path) {
    LARGE_INTEGER f = {};
    QueryPerformanceFrequency(&f);
    g_qpcFreq = f.QuadPart;
    g_diag = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
                         nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
}

LONGLONG DiagNowMicros() {
    LARGE_INTEGER c = {};
    QueryPerformanceCounter(&c);
    if (g_qpcFreq <= 0) {
        return 0;
    }
    return (c.QuadPart / g_qpcFreq) * 1000000LL + ((c.QuadPart % g_qpcFreq) * 1000000LL) / g_qpcFreq;
}

/* One WriteFile per line on an append-only handle, so lines from concurrent processes do not interleave. */
void DiagLog(const char* fmt, ...) {
    if (g_diag == INVALID_HANDLE_VALUE) {
        return;
    }
    char line[2048];
    int n = std::snprintf(line, sizeof(line), "t_us=%lld pid=%lu tid=%lu %s ",
                          DiagNowMicros(),
                          static_cast<unsigned long>(GetCurrentProcessId()),
                          static_cast<unsigned long>(GetCurrentThreadId()),
                          g_role);
    if (n < 0) {
        return;
    }
    size_t used = static_cast<size_t>(n);
    va_list ap;
    va_start(ap, fmt);
    int m = std::vsnprintf(line + used, sizeof(line) - used, fmt, ap);
    va_end(ap);
    if (m > 0) {
        used += static_cast<size_t>(m);
    }
    if (used > sizeof(line) - 3) {
        used = sizeof(line) - 3;
    }
    line[used++] = '\r';
    line[used++] = '\n';
    DWORD written = 0;
    WriteFile(g_diag, line, static_cast<DWORD>(used), &written, nullptr);
}

/* Prints every on-disk (hydrated) range of the placeholder behind `h`. */
void LogOnDiskRanges(HANDLE h, LONGLONG fileSize, const char* point) {
    CF_FILE_RANGE ranges[128] = {};
    DWORD returned = 0;
    LARGE_INTEGER start = {};
    LARGE_INTEGER len = {};
    start.QuadPart = 0;
    len.QuadPart = fileSize;
    HRESULT hr = CfGetPlaceholderRangeInfo(h, CF_PLACEHOLDER_RANGE_INFO_ONDISK, start, len,
                                           ranges, static_cast<DWORD>(sizeof(ranges)), &returned);
    DWORD count = returned / static_cast<DWORD>(sizeof(CF_FILE_RANGE));
    if (count > 128) {
        count = 128;
    }
    DiagLog("RANGES point=%s class=ONDISK query=[0,%lld) hr=0x%08lX returnedBytes=%lu count=%lu",
            point, fileSize, static_cast<unsigned long>(hr),
            static_cast<unsigned long>(returned), static_cast<unsigned long>(count));
    for (DWORD i = 0; i < count; ++i) {
        LONGLONG s0 = ranges[i].StartingOffset.QuadPart;
        LONGLONG l0 = ranges[i].Length.QuadPart;
        DiagLog("RANGE  point=%s #%lu [%lld, %lld) len=%lld",
                point, static_cast<unsigned long>(i), s0, s0 + l0, l0);
    }
}

struct BlobFixture {
    const wchar_t* name;
    std::vector<uint8_t> bytes;
};

struct ProviderContext {
    std::vector<BlobFixture> files;
    const char* rowLabel = "";
    volatile LONG fetchCount = 0;
    volatile LONG lastCfExecuteHr = 0;
};

std::vector<uint8_t> MakeDeterministicBytes(size_t size, uint32_t seed) {
    std::vector<uint8_t> out(size);
    uint32_t x = seed ? seed : 0x12345678u;
    for (size_t i = 0; i < size; ++i) {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        out[i] = static_cast<uint8_t>(x & 0xFFu);
    }
    return out;
}

void CALLBACK OnFetchData(
    _In_ CONST CF_CALLBACK_INFO* info,
    _In_ CONST CF_CALLBACK_PARAMETERS* params)
{
    auto* ctx = static_cast<ProviderContext*>(const_cast<void*>(info->CallbackContext));
    InterlockedIncrement(&ctx->fetchCount);

    uint32_t fileIdx = 0;
    if (info->FileIdentity != nullptr && info->FileIdentityLength >= sizeof(uint32_t)) {
        std::memcpy(&fileIdx, info->FileIdentity, sizeof(uint32_t));
    }

    const std::vector<uint8_t>& src = ctx->files[fileIdx].bytes;
    const LONGLONG fileSize = static_cast<LONGLONG>(src.size());

    LONGLONG reqOff = params->FetchData.RequiredFileOffset.QuadPart;
    LONGLONG reqLen = params->FetchData.RequiredLength.QuadPart;
    if (reqOff < 0) reqOff = 0;
    if (reqLen < 0 || reqOff + reqLen > fileSize) {
        reqLen = fileSize - reqOff;
    }

    /* 4 KB outward alignment, clamped to exact EOF at the tail (cfapi contract). */
    LONGLONG alignedStart = (reqOff / kPageSize) * kPageSize;
    LONGLONG rawEnd = reqOff + reqLen;
    LONGLONG alignedEnd = ((rawEnd + kPageSize - 1) / kPageSize) * kPageSize;
    if (alignedEnd > fileSize) {
        alignedEnd = fileSize;
    }
    LONGLONG transferLen = (alignedEnd > alignedStart) ? (alignedEnd - alignedStart) : 0;

    CF_OPERATION_INFO opInfo = {};
    opInfo.StructSize = sizeof(opInfo);
    opInfo.Type = CF_OPERATION_TYPE_TRANSFER_DATA;
    opInfo.ConnectionKey = info->ConnectionKey;
    opInfo.TransferKey = info->TransferKey;
    opInfo.RequestKey = info->RequestKey;

    CF_OPERATION_PARAMETERS opParams = {};
    opParams.ParamSize = static_cast<DWORD>(CF_SIZE_OF_OP_PARAM(TransferData));
    opParams.TransferData.Flags = CF_OPERATION_TRANSFER_DATA_FLAG_NONE;
    opParams.TransferData.CompletionStatus = STATUS_SUCCESS;
    opParams.TransferData.Buffer = (transferLen > 0) ? (src.data() + alignedStart) : nullptr;
    opParams.TransferData.Offset.QuadPart = alignedStart;
    opParams.TransferData.Length.QuadPart = transferLen;

    HRESULT hr = CfExecute(&opInfo, &opParams);
    InterlockedExchange(&ctx->lastCfExecuteHr, static_cast<LONG>(hr));

    unsigned long reqPid = 0;
    const wchar_t* reqImage = L"(no ProcessInfo)";
    if (info->ProcessInfo != nullptr) {
        reqPid = static_cast<unsigned long>(info->ProcessInfo->ProcessId);
        if (info->ProcessInfo->ImagePath != nullptr) {
            reqImage = info->ProcessInfo->ImagePath;
        } else {
            reqImage = L"(null ImagePath)";
        }
    }
    DiagLog("FETCH_DATA row=\"%s\" file=%ls fileSize=%lld requestingPid=%lu requestingImage=\"%ls\" "
            "RequiredFileOffset=%lld RequiredLength=%lld transfer=[%lld, %lld) CfExecute=0x%08lX",
            ctx->rowLabel, ctx->files[fileIdx].name, fileSize, reqPid, reqImage,
            params->FetchData.RequiredFileOffset.QuadPart,
            params->FetchData.RequiredLength.QuadPart,
            alignedStart, alignedStart + transferLen,
            static_cast<unsigned long>(hr));
}

void DeleteTreeBestEffort(const std::wstring& dir) {
    std::wstring pattern = dir + L"\\*";
    WIN32_FIND_DATAW fd = {};
    HANDLE hFind = FindFirstFileW(pattern.c_str(), &fd);
    if (hFind != INVALID_HANDLE_VALUE) {
        do {
            if (std::wcscmp(fd.cFileName, L".") == 0 || std::wcscmp(fd.cFileName, L"..") == 0) {
                continue;
            }
            std::wstring child = dir + L"\\" + fd.cFileName;
            SetFileAttributesW(child.c_str(), FILE_ATTRIBUTE_NORMAL);
            DeleteFileW(child.c_str());
        } while (FindNextFileW(hFind, &fd));
        FindClose(hFind);
    }
    RemoveDirectoryW(dir.c_str());
}

struct CaseResult {
    bool passed;
    DWORD win32Err;
    HRESULT lastCfExecHr;
};

CaseResult RunSyncReadAtOffset(
    const std::wstring& path,
    const std::vector<uint8_t>& expected,
    LONGLONG hydrateOff,
    DWORD hydrateLen,
    LONGLONG testOff,
    DWORD testLen,
    ProviderContext& ctx)
{
    /* Step 1: hydrate an initial 4 KB-aligned sparse extent. */
    {
        HANDLE h1 = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h1 == INVALID_HANDLE_VALUE) {
            return { false, GetLastError(), S_OK };
        }
        LARGE_INTEGER pos;
        pos.QuadPart = hydrateOff;
        SetFilePointerEx(h1, pos, nullptr, FILE_BEGIN);
        std::vector<uint8_t> buf1(hydrateLen);
        DWORD got1 = 0;
        BOOL ok1 = ReadFile(h1, buf1.data(), hydrateLen, &got1, nullptr);
        DWORD err1 = ok1 ? 0 : GetLastError();
        DiagLog("READER step1 ReadFile offset=%lld len=%lu ok=%d got=%lu err=%lu",
                hydrateOff, static_cast<unsigned long>(hydrateLen), ok1 ? 1 : 0,
                static_cast<unsigned long>(got1), static_cast<unsigned long>(err1));
        CloseHandle(h1);
        DiagLog("READER step1 handle closed");
        if (!ok1 || got1 != hydrateLen) {
            return { false, err1 ? err1 : ERROR_READ_FAULT, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
        }
    }

    /* Step 2: open a fresh handle and read across the hydrated -> unhydrated boundary. */
    HANDLE h2 = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                            OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h2 == INVALID_HANDLE_VALUE) {
        DWORD openErr = GetLastError();
        DiagLog("READER step2 CreateFileW FAILED err=%lu", static_cast<unsigned long>(openErr));
        return { false, openErr, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
    }
    DiagLog("READER step2 CreateFileW returned (cached synchronous handle)");
    LogOnDiskRanges(h2, static_cast<LONGLONG>(expected.size()), "i_after_second_CreateFileW");
    LARGE_INTEGER pos2;
    pos2.QuadPart = testOff;
    SetFilePointerEx(h2, pos2, nullptr, FILE_BEGIN);
    std::vector<uint8_t> buf2(testLen);
    DWORD got2 = 0;
    LogOnDiskRanges(h2, static_cast<LONGLONG>(expected.size()), "ii_before_ReadFile");
    BOOL ok2 = ReadFile(h2, buf2.data(), testLen, &got2, nullptr);
    DWORD err2 = ok2 ? 0 : GetLastError();
    DiagLog("READER step2 ReadFile offset=%lld len=%lu ok=%d got=%lu err=%lu",
            testOff, static_cast<unsigned long>(testLen), ok2 ? 1 : 0,
            static_cast<unsigned long>(got2), static_cast<unsigned long>(err2));
    CloseHandle(h2);

    HRESULT cfHr = static_cast<HRESULT>(ctx.lastCfExecuteHr);
    if (!ok2) {
        return { false, err2, cfHr };
    }
    size_t want = static_cast<size_t>(testLen);
    if (static_cast<size_t>(testOff) + want > expected.size()) {
        want = expected.size() - static_cast<size_t>(testOff);
    }
    if (got2 != want || std::memcmp(buf2.data(), expected.data() + testOff, want) != 0) {
        DiagLog("READER step2 DATA MISMATCH got=%lu want=%zu", static_cast<unsigned long>(got2), want);
        return { false, ERROR_DATA_CHECKSUM_ERROR, cfHr };
    }
    return { true, 0, cfHr };
}

CaseResult RunSyncPReadWithOverlappedStruct(
    const std::wstring& path,
    const std::vector<uint8_t>& expected,
    LONGLONG hydrateOff,
    DWORD hydrateLen,
    LONGLONG testOff,
    DWORD testLen,
    ProviderContext& ctx)
{
    {
        HANDLE h1 = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h1 == INVALID_HANDLE_VALUE) {
            return { false, GetLastError(), S_OK };
        }
        OVERLAPPED ov1 = {};
        ov1.Offset = static_cast<DWORD>(hydrateOff & 0xFFFFFFFFULL);
        ov1.OffsetHigh = static_cast<DWORD>((static_cast<uint64_t>(hydrateOff) >> 32) & 0xFFFFFFFFULL);
        std::vector<uint8_t> buf1(hydrateLen);
        DWORD got1 = 0;
        BOOL ok1 = ReadFile(h1, buf1.data(), hydrateLen, &got1, &ov1);
        DWORD err1 = ok1 ? 0 : GetLastError();
        DiagLog("READER step1 ReadFile(&ov) offset=%lld len=%lu ok=%d got=%lu err=%lu",
                hydrateOff, static_cast<unsigned long>(hydrateLen), ok1 ? 1 : 0,
                static_cast<unsigned long>(got1), static_cast<unsigned long>(err1));
        CloseHandle(h1);
        DiagLog("READER step1 handle closed");
        if (!ok1 || got1 != hydrateLen) {
            return { false, err1 ? err1 : ERROR_READ_FAULT, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
        }
    }

    /* Synchronous handle + explicit OVERLAPPED offset (exact pattern used by .NET FileStream / RandomAccess.Read). */
    HANDLE h2 = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                            OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h2 == INVALID_HANDLE_VALUE) {
        DWORD openErr = GetLastError();
        DiagLog("READER step2 CreateFileW FAILED err=%lu", static_cast<unsigned long>(openErr));
        return { false, openErr, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
    }
    DiagLog("READER step2 CreateFileW returned (cached synchronous handle)");
    LogOnDiskRanges(h2, static_cast<LONGLONG>(expected.size()), "i_after_second_CreateFileW");
    OVERLAPPED ov2 = {};
    ov2.Offset = static_cast<DWORD>(testOff & 0xFFFFFFFFULL);
    ov2.OffsetHigh = static_cast<DWORD>((static_cast<uint64_t>(testOff) >> 32) & 0xFFFFFFFFULL);
    std::vector<uint8_t> buf2(testLen);
    DWORD got2 = 0;
    LogOnDiskRanges(h2, static_cast<LONGLONG>(expected.size()), "ii_before_ReadFile");
    BOOL ok2 = ReadFile(h2, buf2.data(), testLen, &got2, &ov2);
    DWORD err2 = ok2 ? 0 : GetLastError();
    DiagLog("READER step2 ReadFile(&ov) offset=%lld len=%lu ok=%d got=%lu err=%lu",
            testOff, static_cast<unsigned long>(testLen), ok2 ? 1 : 0,
            static_cast<unsigned long>(got2), static_cast<unsigned long>(err2));
    CloseHandle(h2);

    HRESULT cfHr = static_cast<HRESULT>(ctx.lastCfExecuteHr);
    if (!ok2) {
        return { false, err2, cfHr };
    }
    size_t want = static_cast<size_t>(testLen);
    if (static_cast<size_t>(testOff) + want > expected.size()) {
        want = expected.size() - static_cast<size_t>(testOff);
    }
    if (got2 != want || std::memcmp(buf2.data(), expected.data() + testOff, want) != 0) {
        DiagLog("READER step2 DATA MISMATCH got=%lu want=%zu", static_cast<unsigned long>(got2), want);
        return { false, ERROR_DATA_CHECKSUM_ERROR, cfHr };
    }
    return { true, 0, cfHr };
}

CaseResult RunOverlappedOddRead(
    const std::wstring& path,
    const std::vector<uint8_t>& expected,
    LONGLONG hydrateOff,
    DWORD hydrateLen,
    LONGLONG testOff,
    DWORD testLen,
    ProviderContext& ctx)
{
    {
        HANDLE h1 = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h1 == INVALID_HANDLE_VALUE) {
            return { false, GetLastError(), S_OK };
        }
        LARGE_INTEGER pos;
        pos.QuadPart = hydrateOff;
        SetFilePointerEx(h1, pos, nullptr, FILE_BEGIN);
        std::vector<uint8_t> buf1(hydrateLen);
        DWORD got1 = 0;
        BOOL ok1 = ReadFile(h1, buf1.data(), hydrateLen, &got1, nullptr);
        DWORD err1 = ok1 ? 0 : GetLastError();
        DiagLog("READER step1 ReadFile offset=%lld len=%lu ok=%d got=%lu err=%lu",
                hydrateOff, static_cast<unsigned long>(hydrateLen), ok1 ? 1 : 0,
                static_cast<unsigned long>(got1), static_cast<unsigned long>(err1));
        CloseHandle(h1);
        DiagLog("READER step1 handle closed");
        if (!ok1 || got1 != hydrateLen) {
            return { false, err1 ? err1 : ERROR_READ_FAULT, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
        }
    }

    HANDLE h2 = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                            OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
    if (h2 == INVALID_HANDLE_VALUE) {
        DWORD openErr = GetLastError();
        DiagLog("READER step2 CreateFileW FAILED err=%lu", static_cast<unsigned long>(openErr));
        return { false, openErr, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
    }
    DiagLog("READER step2 CreateFileW returned (FILE_FLAG_OVERLAPPED handle)");
    LogOnDiskRanges(h2, static_cast<LONGLONG>(expected.size()), "i_after_second_CreateFileW");
    HANDLE hEvt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    OVERLAPPED ov = {};
    ov.Offset = static_cast<DWORD>(testOff & 0xFFFFFFFFULL);
    ov.OffsetHigh = static_cast<DWORD>((static_cast<uint64_t>(testOff) >> 32) & 0xFFFFFFFFULL);
    ov.hEvent = hEvt;

    std::vector<uint8_t> buf2(testLen);
    DWORD got2 = 0;
    LogOnDiskRanges(h2, static_cast<LONGLONG>(expected.size()), "ii_before_ReadFile");
    BOOL ok2 = ReadFile(h2, buf2.data(), testLen, &got2, &ov);
    DWORD err2 = 0;
    if (!ok2) {
        err2 = GetLastError();
        if (err2 == ERROR_IO_PENDING) {
            if (GetOverlappedResult(h2, &ov, &got2, TRUE)) {
                ok2 = TRUE;
                err2 = 0;
            } else {
                err2 = GetLastError();
            }
        }
    }
    DiagLog("READER step2 ReadFile(overlapped) offset=%lld len=%lu ok=%d got=%lu err=%lu",
            testOff, static_cast<unsigned long>(testLen), ok2 ? 1 : 0,
            static_cast<unsigned long>(got2), static_cast<unsigned long>(err2));
    CloseHandle(hEvt);
    CloseHandle(h2);

    HRESULT cfHr = static_cast<HRESULT>(ctx.lastCfExecuteHr);
    if (!ok2) {
        return { false, err2, cfHr };
    }
    size_t want = static_cast<size_t>(testLen);
    if (static_cast<size_t>(testOff) + want > expected.size()) {
        want = expected.size() - static_cast<size_t>(testOff);
    }
    if (got2 != want || std::memcmp(buf2.data(), expected.data() + testOff, want) != 0) {
        DiagLog("READER step2 DATA MISMATCH got=%lu want=%zu", static_cast<unsigned long>(got2), want);
        return { false, ERROR_DATA_CHECKSUM_ERROR, cfHr };
    }
    return { true, 0, cfHr };
}

std::wstring g_diagPath;
std::wstring g_rootBase;

CaseResult SpawnReaderChild(
    const wchar_t* mode,
    const std::wstring& path,
    LONGLONG hydrateOff,
    DWORD hydrateLen,
    LONGLONG testOff,
    DWORD testLen,
    uint32_t seed,
    size_t fileSize,
    ProviderContext& ctx)
{
    wchar_t selfExe[MAX_PATH] = {};
    GetModuleFileNameW(nullptr, selfExe, MAX_PATH);

    wchar_t cmdLine[2048] = {};
    std::swprintf(cmdLine, 2048,
                  L"\"%s\" --reader %s \"%s\" %lld %lu %lld %lu %u %zu \"%s\"",
                  selfExe, mode, path.c_str(),
                  hydrateOff, static_cast<unsigned long>(hydrateLen),
                  testOff, static_cast<unsigned long>(testLen),
                  seed, fileSize, g_diagPath.c_str());

    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = {};
    if (!CreateProcessW(selfExe, cmdLine, nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
        DWORD spawnErr = GetLastError();
        DiagLog("CASE row=\"%s\" mode=%ls file=%ls CreateProcessW FAILED err=%lu",
                ctx.rowLabel, mode, path.c_str(), static_cast<unsigned long>(spawnErr));
        return { false, spawnErr, static_cast<HRESULT>(ctx.lastCfExecuteHr) };
    }
    DiagLog("CASE begin row=\"%s\" mode=%ls file=%ls readerPid=%lu hydrate=[%lld, %lld) test=[%lld, %lld) fileSize=%zu",
            ctx.rowLabel, mode, path.c_str(), static_cast<unsigned long>(pi.dwProcessId),
            hydrateOff, hydrateOff + static_cast<LONGLONG>(hydrateLen),
            testOff, testOff + static_cast<LONGLONG>(testLen), fileSize);
    WaitForSingleObject(pi.hProcess, 30000);
    DWORD exitCode = ERROR_GEN_FAILURE;
    GetExitCodeProcess(pi.hProcess, &exitCode);
    DiagLog("CASE end   row=\"%s\" mode=%ls file=%ls readerPid=%lu exitCode=%lu lastCfExecute=0x%08lX",
            ctx.rowLabel, mode, path.c_str(), static_cast<unsigned long>(pi.dwProcessId),
            static_cast<unsigned long>(exitCode),
            static_cast<unsigned long>(ctx.lastCfExecuteHr));
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);

    HRESULT cfHr = static_cast<HRESULT>(ctx.lastCfExecuteHr);
    return { exitCode == 0, exitCode, cfHr };
}
void FormatCell(const CaseResult& r, char* out, size_t outCap) {
    if (r.passed) {
        std::snprintf(out, outCap, "PASS (0x%08lX)", static_cast<unsigned long>(r.lastCfExecHr));
    } else {
        std::snprintf(out, outCap, "FAIL=%lu (0x%08lX)",
                      static_cast<unsigned long>(r.win32Err),
                      static_cast<unsigned long>(r.lastCfExecHr));
    }
}

void RunPolicyMatrixRow(
    const char* label,
    CF_HYDRATION_POLICY_PRIMARY primary,
    CF_HYDRATION_POLICY_MODIFIER modifier,
    int rowIndex)
{
    wchar_t rootDir[MAX_PATH] = {};
    std::swprintf(rootDir, MAX_PATH, L"%scldflt-repro-%lu-%d",
                  g_rootBase.c_str(), GetCurrentProcessId(), rowIndex);
    DeleteTreeBestEffort(rootDir);
    CreateDirectoryW(rootDir, nullptr);

    ProviderContext ctx;
    ctx.rowLabel = label;
    ctx.files.push_back({ L"repro327_odd.bin",   MakeDeterministicBytes(73729,  327u) });
    ctx.files.push_back({ L"repro327_pread.bin", MakeDeterministicBytes(73729,  329u) });
    ctx.files.push_back({ L"repro327_even.bin",  MakeDeterministicBytes(73729,  328u) });
    ctx.files.push_back({ L"repro379_tail.bin",  MakeDeterministicBytes(4097,   379u) });
    ctx.files.push_back({ L"repro379_mid.bin",   MakeDeterministicBytes(250007, 380u) });

    /* Unique ProviderId per run so concurrent/stale registrations never collide. */
    GUID providerId = { 0x91B23270u + static_cast<uint32_t>(rowIndex), 0x4C11, 0x4E8A,
                        { 0x9A, 0x22, 0x55, 0x10, 0x32, 0x70, 0x00, static_cast<uint8_t>(rowIndex) } };
    const char syncId[] = "cldflt-repro-327";

    CF_SYNC_REGISTRATION reg = {};
    reg.StructSize = sizeof(reg);
    reg.ProviderName = L"CldFltRepro327";
    reg.ProviderVersion = L"1.0";
    reg.SyncRootIdentity = syncId;
    reg.SyncRootIdentityLength = sizeof(syncId);
    reg.ProviderId = providerId;

    CF_SYNC_POLICIES policies = {};
    policies.StructSize = sizeof(policies);
    policies.Hydration.Primary = primary;
    policies.Hydration.Modifier = modifier;
    policies.Population.Primary = CF_POPULATION_POLICY_FULL;
    policies.InSync = CF_INSYNC_POLICY_NONE;
    policies.HardLink = CF_HARDLINK_POLICY_NONE;
    policies.PlaceholderManagement = CF_PLACEHOLDER_MANAGEMENT_POLICY_DEFAULT;

    HRESULT hr = CfRegisterSyncRoot(rootDir, &reg, &policies, CF_REGISTER_FLAG_NONE);
    DiagLog("ROW begin row=\"%s\" syncRoot=%ls primary=%d modifier=0x%X CfRegisterSyncRoot=0x%08lX",
            label, rootDir, static_cast<int>(primary), static_cast<unsigned>(modifier),
            static_cast<unsigned long>(hr));
    if (FAILED(hr)) {
        std::printf("| %-30s | CfRegisterSyncRoot FAILED (0x%08lX) |\n",
                    label, static_cast<unsigned long>(hr));
        DeleteTreeBestEffort(rootDir);
        return;
    }

    CF_CALLBACK_REGISTRATION table[] = {
        { CF_CALLBACK_TYPE_FETCH_DATA, OnFetchData },
        CF_CALLBACK_REGISTRATION_END
    };

    CF_CONNECTION_KEY connKey = {};
    hr = CfConnectSyncRoot(rootDir, table, &ctx, CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO, &connKey);
    if (FAILED(hr)) {
        std::printf("| %-30s | CfConnectSyncRoot FAILED (0x%08lX) |\n",
                    label, static_cast<unsigned long>(hr));
        CfUnregisterSyncRoot(rootDir);
        DeleteTreeBestEffort(rootDir);
        return;
    }

    SYSTEMTIME st = { 2026, 12, 0, 28, 12, 0, 0, 0 };
    FILETIME ft = {};
    SystemTimeToFileTime(&st, &ft);
    LARGE_INTEGER liTime = {};
    liTime.LowPart = ft.dwLowDateTime;
    liTime.HighPart = static_cast<LONG>(ft.dwHighDateTime);

    uint32_t ids[5] = { 0, 1, 2, 3, 4 };
    CF_PLACEHOLDER_CREATE_INFO creates[5] = {};
    for (int i = 0; i < 5; ++i) {
        creates[i].RelativeFileName = ctx.files[i].name;
        creates[i].FsMetadata.BasicInfo.CreationTime = liTime;
        creates[i].FsMetadata.BasicInfo.LastAccessTime = liTime;
        creates[i].FsMetadata.BasicInfo.LastWriteTime = liTime;
        creates[i].FsMetadata.BasicInfo.ChangeTime = liTime;
        creates[i].FsMetadata.BasicInfo.FileAttributes = FILE_ATTRIBUTE_NORMAL;
        creates[i].FsMetadata.FileSize.QuadPart = static_cast<LONGLONG>(ctx.files[i].bytes.size());
        creates[i].FileIdentity = &ids[i];
        creates[i].FileIdentityLength = sizeof(uint32_t);
        creates[i].Flags = CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC;
    }

    DWORD processed = 0;
    hr = CfCreatePlaceholders(rootDir, creates, 5, CF_CREATE_FLAG_NONE, &processed);
    if (FAILED(hr)) {
        std::printf("| %-30s | CfCreatePlaceholders FAILED (0x%08lX) |\n",
                    label, static_cast<unsigned long>(hr));
        CfDisconnectSyncRoot(connKey);
        CfUnregisterSyncRoot(rootDir);
        DeleteTreeBestEffort(rootDir);
        return;
    }

    std::wstring fOdd   = std::wstring(rootDir) + L"\\repro327_odd.bin";
    std::wstring fPRead = std::wstring(rootDir) + L"\\repro327_pread.bin";
    std::wstring fEven  = std::wstring(rootDir) + L"\\repro327_even.bin";
    std::wstring fTail  = std::wstring(rootDir) + L"\\repro379_tail.bin";
    std::wstring fMid   = std::wstring(rootDir) + L"\\repro379_mid.bin";

    CaseResult rOdd   = SpawnReaderChild(L"sync",  fOdd,   28672, 16384, 42905, 6622, 327u, 73729,  ctx);
    CaseResult rPRead = SpawnReaderChild(L"pread", fPRead, 28672, 16384, 42905, 6622, 329u, 73729,  ctx);
    CaseResult rEven  = SpawnReaderChild(L"sync",  fEven,  28672, 16384, 42904, 6622, 328u, 73729,  ctx);
    CaseResult rTail  = SpawnReaderChild(L"async", fTail,  0,     4096,  3901,  200,  379u, 4097,   ctx);
    CaseResult rMid   = SpawnReaderChild(L"async", fMid,   0,     36864, 37391, 2921, 380u, 250007, ctx);

    char cOdd[64], cPRead[64], cEven[64], cTail[64], cMid[64];
    FormatCell(rOdd,   cOdd,   sizeof(cOdd));
    FormatCell(rPRead, cPRead, sizeof(cPRead));
    FormatCell(rEven,  cEven,  sizeof(cEven));
    FormatCell(rTail,  cTail,  sizeof(cTail));
    FormatCell(rMid,   cMid,   sizeof(cMid));

    std::printf("| %-24s | %-22s | %-22s | %-15s | %-22s | %-22s |\n",
                label, cOdd, cPRead, cEven, cTail, cMid);

    CfDisconnectSyncRoot(connKey);
    CfUnregisterSyncRoot(rootDir);
    DeleteTreeBestEffort(rootDir);
}

} // namespace

int wmain(int argc, wchar_t* argv[]) {
    if (argc == 11 && std::wcscmp(argv[1], L"--reader") == 0) {
        g_role = "reader";
        DiagOpen(argv[10]);
        const wchar_t* mode = argv[2];
        std::wstring path = argv[3];
        LONGLONG hydOff = _wtoi64(argv[4]);
        DWORD hydLen = static_cast<DWORD>(_wtoi(argv[5]));
        LONGLONG testOff = _wtoi64(argv[6]);
        DWORD testLen = static_cast<DWORD>(_wtoi(argv[7]));
        uint32_t seed = static_cast<uint32_t>(_wtoi(argv[8]));
        size_t fileSize = static_cast<size_t>(_wtoi64(argv[9]));

        std::vector<uint8_t> expected = MakeDeterministicBytes(fileSize, seed);
        DiagLog("READER start mode=%ls file=%ls", mode, path.c_str());
        ProviderContext dummy;
        CaseResult res;
        if (std::wcscmp(mode, L"async") == 0) {
            res = RunOverlappedOddRead(path, expected, hydOff, hydLen, testOff, testLen, dummy);
        } else if (std::wcscmp(mode, L"pread") == 0) {
            res = RunSyncPReadWithOverlappedStruct(path, expected, hydOff, hydLen, testOff, testLen, dummy);
        } else {
            res = RunSyncReadAtOffset(path, expected, hydOff, hydLen, testOff, testLen, dummy);
        }
        DiagLog("READER exit passed=%d win32Err=%lu", res.passed ? 1 : 0,
                static_cast<unsigned long>(res.win32Err));
        return res.passed ? 0 : static_cast<int>(res.win32Err ? res.win32Err : ERROR_GEN_FAILURE);
    }

    std::wstring diagPath = L"repro_cldflt_327.diag.log";
    std::wstring rootBase;
    for (int i = 1; i + 1 < argc; i += 2) {
        if (std::wcscmp(argv[i], L"--log") == 0) {
            diagPath = argv[i + 1];
        } else if (std::wcscmp(argv[i], L"--root") == 0) {
            rootBase = argv[i + 1];
        }
    }
    {
        wchar_t full[MAX_PATH] = {};
        if (GetFullPathNameW(diagPath.c_str(), MAX_PATH, full, nullptr) != 0) {
            diagPath = full;
        }
    }
    if (rootBase.empty()) {
        wchar_t tempBase[MAX_PATH] = {};
        GetTempPathW(MAX_PATH, tempBase);
        rootBase = tempBase;
    } else {
        CreateDirectoryW(rootBase.c_str(), nullptr);
    }
    if (rootBase.back() != L'\\') {
        rootBase += L'\\';
    }
    g_diagPath = diagPath;
    g_rootBase = rootBase;
    DiagOpen(g_diagPath);
    OSVERSIONINFOEXW osvi = {};
    osvi.dwOSVersionInfoSize = sizeof(osvi);
    typedef LONG(WINAPI* RtlGetVersionFn)(PRTL_OSVERSIONINFOW);
    HMODULE hNtdll = GetModuleHandleW(L"ntdll.dll");
    if (hNtdll != nullptr) {
        auto fn = reinterpret_cast<RtlGetVersionFn>(GetProcAddress(hNtdll, "RtlGetVersion"));
        if (fn != nullptr) {
            fn(reinterpret_cast<PRTL_OSVERSIONINFOW>(&osvi));
        }
    }

    DiagLog("PROVIDER start kernel=%lu.%lu.%lu rootBase=%ls",
            osvi.dwMajorVersion, osvi.dwMinorVersion, osvi.dwBuildNumber, g_rootBase.c_str());

    std::printf("cldflt.sys Partial-Hydration Unaligned Read Repro (pure Win32 + cfapi.h / cldapi.lib)\n");
    std::printf("Windows Kernel Version: %lu.%lu.%lu\n\n",
                osvi.dwMajorVersion, osvi.dwMinorVersion, osvi.dwBuildNumber);

    std::printf("| %-24s | %-22s | %-22s | %-15s | %-22s | %-22s |\n",
                "Hydration Policy",
                "Sync Seek @42905",
                "Sync &ov @42905",
                "Ctrl @42904",
                "Async Tail @3901",
                "Async Mid @37391");
    std::printf("|--------------------------|------------------------|------------------------|-----------------|------------------------|------------------------|\n");

    RunPolicyMatrixRow(
        "PARTIAL (persistent)",
        CF_HYDRATION_POLICY_PARTIAL,
        CF_HYDRATION_POLICY_MODIFIER_NONE,
        1);

    RunPolicyMatrixRow(
        "PROGRESSIVE (persistent)",
        CF_HYDRATION_POLICY_PROGRESSIVE,
        CF_HYDRATION_POLICY_MODIFIER_NONE,
        2);

    RunPolicyMatrixRow(
        "PARTIAL + STREAMING",
        CF_HYDRATION_POLICY_PARTIAL,
        CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED,
        3);

    RunPolicyMatrixRow(
        "PROGRESSIVE + STREAMING",
        CF_HYDRATION_POLICY_PROGRESSIVE,
        CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED,
        4);

    RunPolicyMatrixRow(
        "FULL (control)",
        CF_HYDRATION_POLICY_FULL,
        CF_HYDRATION_POLICY_MODIFIER_NONE,
        5);

    std::printf("\nNote: If an alignment minifilter (e.g. hydrantflt.sys) is attached above CldFlt,\n");
    std::printf("unload it first ('fltmc unload hydrantflt') to observe raw cldflt.sys behavior.\n");
    return 0;
}
