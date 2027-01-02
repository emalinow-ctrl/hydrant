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
            Console.Error.WriteLine("Usage: hydrant sign <fileOrStoreDir> <signer.sigkey>   (writes <target>.sig)");
            return 1;
        }
        string target = Directory.Exists(args[0]) ? Path.Combine(args[0], "manifest.json") : args[0];
        var key = HybridSigningKey.Deserialize(File.ReadAllBytes(args[1]));
        byte[] sig = key.Sign(File.ReadAllBytes(target));
        File.WriteAllBytes(target + ".sig", sig);
        Console.WriteLine($"Wrote hybrid ML-DSA-65 + ECDSA P-384 signature ({sig.Length:N0} bytes) to '{target}.sig'.");
        return 0;
    }

    public static int Verify(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: hydrant verify <fileOrStoreDir> <signer.sigpub> [--sig file.sig]");
            return 1;
        }
        string target = Directory.Exists(args[0]) ? Path.Combine(args[0], "manifest.json") : args[0];
        string sigPath = Program.FindOptionValue(args, "--sig") ?? target + ".sig";
        bool ok = HybridSigningKey.VerifyDetachedFiles(target, args[1], sigPath);
        Console.WriteLine(ok ? "VERIFIED: both ML-DSA-65 and ECDSA P-384 signatures are valid." : "FAILED: signature invalid.");
        return ok ? 0 : 2;
    }

    /// <summary>
    /// Enforces <c>--require-signature &lt;signer.sigpub&gt;</c> at mount time before connecting to <c>cldflt.sys</c>.
    /// </summary>
    public static bool EnforceMountSignatureIfRequired(string artifactOrStorePath, string[] args)
    {
        string? sigPub = Program.FindOptionValue(args, "--require-signature");
        if (string.IsNullOrWhiteSpace(sigPub))
        {
            return true;
        }

        string target = Directory.Exists(artifactOrStorePath)
            ? Path.Combine(artifactOrStorePath, "manifest.json")
            : artifactOrStorePath;
        string? explicitSig = Program.FindOptionValue(args, "--sig");

        if (Uri.TryCreate(target, UriKind.Absolute, out Uri? remoteUri) &&
            (remoteUri.Scheme == Uri.UriSchemeHttp || remoteUri.Scheme == Uri.UriSchemeHttps))
        {
            // For remote HTTP targets, fetch <url> and <url>.sig (or --sig local file) when verifying manifest/container
            try
            {
                using var http = HttpRangeBlobStore.CreateDefaultHttpClient(Program.FindOptionValue(args, "--token"));
                byte[] payload = http.GetByteArrayAsync(remoteUri).GetAwaiter().GetResult();
                byte[] sigBytes = !string.IsNullOrWhiteSpace(explicitSig) && File.Exists(explicitSig)
                    ? File.ReadAllBytes(explicitSig)
                    : http.GetByteArrayAsync(new Uri(remoteUri.AbsoluteUri + ".sig")).GetAwaiter().GetResult();
                var key = HybridSigningKey.Deserialize(File.ReadAllBytes(sigPub));
                if (key.Verify(payload, sigBytes))
                {
                    Console.WriteLine($"Verified hybrid ML-DSA-65 + ECDSA P-384 signature for '{remoteUri}'.");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"SIGNATURE VERIFICATION FAILED for '{remoteUri}': {ex.Message}");
                return false;
            }
            Console.Error.WriteLine($"SIGNATURE VERIFICATION FAILED for '{remoteUri}' (STATUS_CLOUD_FILE_AUTHENTICATION_FAILED).");
            return false;
        }

        if (!HybridSigningKey.VerifyDetachedFiles(target, sigPub, explicitSig))
        {
            Console.Error.WriteLine($"SIGNATURE VERIFICATION FAILED for '{target}' (STATUS_CLOUD_FILE_AUTHENTICATION_FAILED). Refusing to mount.");
            return false;
        }

        Console.WriteLine($"Verified hybrid ML-DSA-65 + ECDSA P-384 signature for '{target}'.");
        return true;
    }

    [SupportedOSPlatform("windows10.0.16299")]
    public static int MountPq(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: hydrant mount-pq <file.hpq|https://url/file.hpq> <syncRootPath> <recipient.pqkey> [--policy auto|full|partial|progressive] [--unsafe-on-demand] [--token BEARER] [--require-signature signer.sigpub]");
            return 1;
        }
        return Program.RunSingleMountCommand("mount-pq", args);
    }

    [SupportedOSPlatform("windows10.0.16299")]
    internal static (PqContainerBlobStore Store, string SourceLabel, string SyncRoot) OpenPqStore(string[] args)
    {
        if (args.Length < 3)
        {
            throw new ArgumentException("Usage: mount-pq <file.hpq|https://url/file.hpq> <syncRootPath> <recipient.pqkey>");
        }
        if (!EnforceMountSignatureIfRequired(args[0], args))
        {
            throw new InvalidOperationException("Signature verification failed.");
        }
        var key = PqKeyMaterial.Deserialize(File.ReadAllBytes(args[2]));
        IRangeSource source = Uri.TryCreate(args[0], UriKind.Absolute, out Uri? uri) &&
                              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? HttpRangeSource.OpenAsync(uri, bearerToken: Program.FindOptionValue(args, "--token")).GetAwaiter().GetResult()
            : new FileRangeSource(args[0]);

        var store = PqContainerBlobStore.OpenAsync(source, key).GetAwaiter().GetResult();
        Console.WriteLine($"Opened post-quantum container '{store.FileName}' ({store.PlainSize:N0} bytes); only 64 KB ciphertext pages touched by reads will be fetched.");
        return (store, args[0], args[1]);
    }
}
