using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Hydrant.Interop;

public interface ICfCallbackSink
{
    void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_FETCH_DATA parameters);
    void OnCancelFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_CANCEL parameters);
    void OnDehydrate(in CF_CALLBACK_INFO info, in CF_CALLBACK_DEHYDRATE parameters);
    void OnValidateData(in CF_CALLBACK_INFO info, in CF_CALLBACK_VALIDATE_DATA parameters) { }
    void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_FETCH_PLACEHOLDERS parameters) { }
    void OnCancelFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_CANCEL parameters) { }
    void OnFileCloseCompletion(in CF_CALLBACK_INFO info, in CF_CALLBACK_CLOSE_COMPLETION parameters) { }
    void OnRenameCompletion(in CF_CALLBACK_INFO info, in CF_CALLBACK_RENAME_COMPLETION parameters) { }
}

public static unsafe class CfCallbackBridge
{
    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> FetchDataPtr
        => &FetchDataCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> ValidateDataPtr
        => &ValidateDataCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> CancelFetchDataPtr
        => &CancelFetchDataCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> DehydratePtr
        => &DehydrateCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> FetchPlaceholdersPtr
        => &FetchPlaceholdersCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> CancelFetchPlaceholdersPtr
        => &CancelFetchPlaceholdersCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> CloseCompletionPtr
        => &CloseCompletionCallback;

    public static delegate* unmanaged[Stdcall]<CF_CALLBACK_INFO*, CF_CALLBACK_PARAMETERS*, void> RenameCompletionPtr
        => &RenameCompletionCallback;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void ValidateDataCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnValidateData(in *info, in parameters->ValidateData);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void FetchDataCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnFetchData(in *info, in parameters->FetchData);
            }
        }
        catch
        {
            // Never let managed exceptions unwind across the native cldflt.sys callback boundary.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void CancelFetchDataCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnCancelFetchData(in *info, in parameters->Cancel);
            }
        }
        catch
        {
            // Never let managed exceptions unwind across the native cldflt.sys callback boundary.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void DehydrateCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnDehydrate(in *info, in parameters->Dehydrate);
            }
        }
        catch
        {
            // Never let managed exceptions unwind across the native cldflt.sys callback boundary.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void FetchPlaceholdersCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnFetchPlaceholders(in *info, in parameters->FetchPlaceholders);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void CancelFetchPlaceholdersCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnCancelFetchPlaceholders(in *info, in parameters->Cancel);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void CloseCompletionCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnFileCloseCompletion(in *info, in parameters->CloseCompletion);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void RenameCompletionCallback(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (info == null || parameters == null || info->CallbackContext == null)
        {
            return;
        }

        try
        {
            var handle = GCHandle.FromIntPtr((nint)info->CallbackContext);
            if (handle.Target is ICfCallbackSink sink)
            {
                sink.OnRenameCompletion(in *info, in parameters->RenameCompletion);
            }
        }
        catch
        {
        }
    }
}
