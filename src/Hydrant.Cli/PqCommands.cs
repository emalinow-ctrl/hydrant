using System.Runtime.Versioning;
using Hydrant.Core;

namespace Hydrant.Cli;

internal static class PqCommands
{
    public static int KeygenPq(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: hydrant keygen-pq <outPrefix>   (writes <outPrefix>.pqkey, <outPrefix>.pqpub, <outPrefix>.sigkey, <outPrefix>.sigpub)");
            return 1;
        }
        string prefix = args[0];
        var kem = PqKeyMaterial.Generate();
        File.WriteAllBytes(prefix + ".pqkey", kem.Serialize());
        File.WriteAllBytes(prefix + ".pqpub", kem.PublicOnly().Serialize());
        var sig = HybridSigningKey.Generate();
        File.WriteAllBytes(prefix + ".sigkey", sig.Serialize());
        File.WriteAllBytes(prefix + ".sigpub", sig.PublicOnly().Serialize());
        Console.WriteLine($"Wrote hybrid ML-KEM-768+ECDH-P-384 keys ({prefix}.pqkey / .pqpub) and ML-DSA-65+ECDSA-P-384 keys ({prefix}.sigkey / .sigpub).");
        return 0;
    }

    public static int PackPq(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: hydrant pack-pq <inputFile> <outputFile.hpq> <recipient.pqpub> [--chunk-kb 64]");
            return 1;
        }
        var pub = PqKeyMaterial.Deserialize(File.ReadAllBytes(args[2]));
        int chunk = Program.GetIntOption(args, "--chunk-kb", 64) * 1024;
        using var input = File.OpenRead(args[0]);
        using var output = File.Create(args[1]);
        long size = PqContainer.Pack(input, output, pub, Path.GetFileName(args[0]), chunk);
        Console.WriteLine($"Packed {size:N0} plaintext bytes into '{args[1]}' ({output.Length:N0} bytes, {chunk / 1024} KB AES-256-GCM chunks, hybrid ML-KEM-768 + ECDH P-384).");
        return 0;
    }

    public static int Sign(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant sign <file> <signer.sigkey>   (writes <file>.sig)");
            return 1;
        }
        var key = HybridSigningKey.Deserialize(File.ReadAllBytes(args[1]));
        byte[] sig = key.Sign(File.ReadAllBytes(args[0]));
        File.WriteAllBytes(args[0] + ".sig", sig);
        Console.WriteLine($"Wrote hybrid ML-DSA-65 + ECDSA P-384 signature ({sig.Length:N0} bytes) to '{args[0]}.sig'.");
        return 0;
    }

    public static int Verify(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant verify <file> <signer.sigpub> [--sig file.sig]");
            return 1;
        }
        string sigPath = Program.FindOptionValue(args, "--sig") ?? args[0] + ".sig";
        var key = HybridSigningKey.Deserialize(File.ReadAllBytes(args[1]));
        bool ok = key.Verify(File.ReadAllBytes(args[0]), File.ReadAllBytes(sigPath));
        Console.WriteLine(ok ? "VERIFIED: both ML-DSA-65 and ECDSA P-384 signatures are valid." : "FAILED: signature invalid.");
        return ok ? 0 : 2;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    public static int MountPq(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: hydrant mount-pq <file.hpq|https://url/file.hpq> <syncRootPath> <recipient.pqkey> [--policy partial|progressive|full] [--token BEARER]");
            return 1;
        }
        var key = PqKeyMaterial.Deserialize(File.ReadAllBytes(args[2]));
        IRangeSource source = Uri.TryCreate(args[0], UriKind.Absolute, out Uri? uri) &&
                              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? HttpRangeSource.OpenAsync(uri, bearerToken: Program.FindOptionValue(args, "--token")).GetAwaiter().GetResult()
            : new FileRangeSource(args[0]);

        using var store = PqContainerBlobStore.OpenAsync(source, key).GetAwaiter().GetResult();
        Console.WriteLine($"Opened post-quantum container '{store.FileName}' ({store.PlainSize:N0} bytes); only 64 KB ciphertext pages touched by reads will be fetched.");
        return Program.ServeSyncRootPublic(args[1], store, store.Manifest, args);
    }
}
