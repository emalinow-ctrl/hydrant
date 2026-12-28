// The smallest useful Cloud Files provider: one placeholder file whose bytes come from memory.
// Walkthrough: docs/your-first-provider.md
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Hydrant.Interop;

if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
{
    Console.Error.WriteLine("HelloProvider needs Windows 10 1709 or later.");
    return 1;
}

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: HelloProvider <empty-folder-on-NTFS> [--seconds N]");
    return 1;
}

string root = Path.GetFullPath(args[0]);
int seconds = args.Length >= 3 && args[1] == "--seconds" ? int.Parse(args[2]) : 0;
return HelloProvider.Run(root, seconds);

[SupportedOSPlatform("windows10.0.16299")]
internal sealed unsafe class HelloProvider : ICfCallbackSink
{
    // The "cloud": the only file this provider serves.
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("Hello from a Cloud Files placeholder!\r\n");
    private static readonly Guid ProviderId = new("5B0F5C2E-8B7A-4C1E-9A43-6D2B3E5F7A11");

    public static int Run(string root, int seconds)
    {
        Directory.CreateDirectory(root);

        // Step 1: register the folder as a sync root.
        Check(Register(root), "CfRegisterSyncRoot");
        try
        {
            // Step 2: connect, so Windows knows which process answers for this folder.
            var provider = new HelloProvider();
            GCHandle self = GCHandle.Alloc(provider);
            long connectionKey = Connect(root, self);
            try
            {
                // Step 3: create a placeholder. It has a size but no bytes on disk yet.
                CreatePlaceholder(root, "hello.txt", Content.Length);
                Console.WriteLine($"Mounted {root}. Open hello.txt; its bytes are fetched on first read.");

                if (seconds > 0)
                {
                    Thread.Sleep(TimeSpan.FromSeconds(seconds));
                }
                else
                {
                    Console.WriteLine("Press Enter to stop.");
                    Console.ReadLine();
                }
            }
            finally
            {
                CfNative.CfDisconnectSyncRoot(connectionKey);
                self.Free();
            }
        }
        finally
        {
            // Unregistering turns hydrated placeholders back into normal files and removes the rest.
            CfNative.CfUnregisterSyncRoot(root);
        }
        return 0;
    }

    private static int Register(string root)
    {
        byte[] identity = Encoding.UTF8.GetBytes("hello-provider");
        fixed (char* name = "HelloProvider")
        fixed (char* version = "1.0")
        fixed (byte* id = identity)
        {
            var registration = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)sizeof(CF_SYNC_REGISTRATION),
                ProviderName = name,
                ProviderVersion = version,
                SyncRootIdentity = id,
                SyncRootIdentityLength = (uint)identity.Length,
                ProviderId = ProviderId,
            };
            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)sizeof(CF_SYNC_POLICIES),
                Hydration = new CF_HYDRATION_POLICY { Primary = CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
                Population = new CF_POPULATION_POLICY { Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_ALWAYS_FULL },
            };
            return CfNative.CfRegisterSyncRoot(
                root,
                &registration,
                &policies,
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT |
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT);
        }
    }

    private static long Connect(string root, GCHandle self)
    {
        var callbacks = stackalloc CF_CALLBACK_REGISTRATION[4];
        callbacks[0] = new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = CfCallbackBridge.FetchDataPtr };
        callbacks[1] = new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = CfCallbackBridge.CancelFetchDataPtr };
        callbacks[2] = new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DEHYDRATE, Callback = CfCallbackBridge.DehydratePtr };
        callbacks[3] = CF_CALLBACK_REGISTRATION.End;

        // CfCallbackBridge turns the native callback back into this object through the GCHandle.
        Check(
            CfNative.CfConnectSyncRoot(root, callbacks, (void*)GCHandle.ToIntPtr(self), CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE, out long key),
            "CfConnectSyncRoot");
        return key;
    }

    private static void CreatePlaceholder(string root, string fileName, long size)
    {
        byte[] identity = Encoding.UTF8.GetBytes(fileName);
        long now = DateTime.UtcNow.ToFileTimeUtc();
        fixed (char* name = fileName)
        fixed (byte* id = identity)
        {
            var info = new CF_PLACEHOLDER_CREATE_INFO
            {
                RelativeFileName = name,
                FsMetadata = new CF_FS_METADATA
                {
                    BasicInfo = new FILE_BASIC_INFO
                    {
                        CreationTime = now,
                        LastAccessTime = now,
                        LastWriteTime = now,
                        ChangeTime = now,
                        FileAttributes = 0x80, // FILE_ATTRIBUTE_NORMAL
                    },
                    FileSize = size,
                },
                FileIdentity = id,
                FileIdentityLength = (uint)identity.Length,
                Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC |
                        CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_SUPERSEDE,
            };
            Check(CfNative.CfCreatePlaceholders(root, &info, 1, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out _), "CfCreatePlaceholders");
        }
    }

    // Step 4: when a program reads the file, Windows asks for bytes. Answer with TRANSFER_DATA.
    public void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_FETCH_DATA parameters)
    {
        // This file is smaller than 4 KB, so the whole file is one legal transfer: it starts at
        // offset 0 (4 KB aligned) and ends at end of file. Bigger files must send 4 KB-aligned
        // pieces; see RangeMath in Hydrant.Core.
        fixed (byte* buffer = Content)
        {
            var op = new CF_OPERATION_INFO
            {
                StructSize = (uint)sizeof(CF_OPERATION_INFO),
                Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                ConnectionKey = info.ConnectionKey,
                TransferKey = info.TransferKey,
                CorrelationVector = info.CorrelationVector, // Safe here: we're still inside the callback.
                RequestKey = info.RequestKey,
            };
            var opParams = default(CF_OPERATION_PARAMETERS);
            opParams.ParamSize = CfAbi.TransferDataParamSize; // 40 on x64, not sizeof(CF_OPERATION_PARAMETERS)
            opParams.TransferData = new CF_OPERATION_TRANSFER_DATA
            {
                CompletionStatus = 0, // STATUS_SUCCESS
                Buffer = buffer,
                Offset = 0,
                Length = Content.Length,
            };
            int hr = CfNative.CfExecute(&op, &opParams);
            Console.WriteLine($"FETCH_DATA offset={parameters.RequiredFileOffset} length={parameters.RequiredLength} -> sent {Content.Length} bytes (hr=0x{hr:X8})");
        }
    }

    public void OnCancelFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_CANCEL parameters)
    {
        // Nothing to cancel: this provider answers immediately.
    }

    // Step 5: Windows asks before freeing up space. Say yes.
    public void OnDehydrate(in CF_CALLBACK_INFO info, in CF_CALLBACK_DEHYDRATE parameters)
    {
        var op = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DEHYDRATE,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            CorrelationVector = info.CorrelationVector,
            RequestKey = info.RequestKey,
        };
        var opParams = default(CF_OPERATION_PARAMETERS);
        opParams.ParamSize = CfAbi.AckDehydrateParamSize;
        opParams.AckDehydrate = new CF_OPERATION_ACK_DEHYDRATE { CompletionStatus = 0 };
        CfNative.CfExecute(&op, &opParams);
    }

    private static void Check(int hr, string call)
    {
        if (hr < 0)
        {
            throw new InvalidOperationException($"{call} failed: 0x{unchecked((uint)hr):X8}");
        }
    }
}
