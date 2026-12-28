using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Hydrant.Core;

/// <summary>
/// Cryptographic byte-range verifier for <c>CF_CALLBACK_TYPE_VALIDATE_DATA</c>.
/// Verifies hydrated 64 KB chunks against registered <see cref="MerkleTree"/> inclusion proofs
/// in O(log N) without disk/network I/O, or against the authoritative <see cref="IBlobStore"/>
/// (and root digest when full-file) with constant-time comparisons.
/// </summary>
public sealed class DataValidationVerifier
{
    public const int ChunkSize = CryptoAgility.DefaultMerkleChunkSize;

    private readonly IBlobStore _store;
    private readonly ConcurrentDictionary<string, MerkleTree> _merkleTrees = new(StringComparer.OrdinalIgnoreCase);
    private long _verifiedChunks;
    private long _failedValidations;

    public long VerifiedChunks => Interlocked.Read(ref _verifiedChunks);
    public long FailedValidations => Interlocked.Read(ref _failedValidations);

    public DataValidationVerifier(IBlobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    public void RegisterMerkleTree(string blobIdHex, MerkleTree tree)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobIdHex);
        ArgumentNullException.ThrowIfNull(tree);
        _merkleTrees[blobIdHex] = tree;
    }

    /// <summary>
    /// Verifies a hydrated byte slice retrieved from <c>cldflt.sys</c> at <paramref name="offset"/>.
    /// Returns <see cref="CloudStatus.STATUS_SUCCESS"/> when authentic or
    /// <see cref="CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED"/> on any tamper or mismatch.
    /// </summary>
    public async ValueTask<int> VerifyHydratedRangeAsync(
        FileIdentity identity,
        long offset,
        ReadOnlyMemory<byte> hydratedBytes,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0 || offset + hydratedBytes.Length > identity.FileSize)
        {
            Interlocked.Increment(ref _failedValidations);
            return CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED;
        }

        if (hydratedBytes.IsEmpty)
        {
            return CloudStatus.STATUS_SUCCESS;
        }

        string blobId = identity.Sha256Hex;

        // Fast path 1: Registered Merkle tree inclusion proof (0 store reads) when aligned to Merkle chunk boundaries
        if (_merkleTrees.TryGetValue(blobId, out MerkleTree? tree) &&
            offset % tree.ChunkSize == 0 &&
            (hydratedBytes.Length % tree.ChunkSize == 0 || offset + hydratedBytes.Length == identity.FileSize))
        {
            int pos = 0;
            while (pos < hydratedBytes.Length)
            {
                int chunkIdx = (int)((offset + pos) / tree.ChunkSize);
                int len = Math.Min(tree.ChunkSize, hydratedBytes.Length - pos);
                byte[] proof = tree.GetInclusionProof(chunkIdx);
                bool ok = MerkleTree.VerifyChunkWithProof(
                    hydratedBytes.Span.Slice(pos, len),
                    chunkIdx,
                    tree.LeafCount,
                    proof,
                    tree.RootHash,
                    tree.Algorithm);
                if (!ok)
                {
                    Interlocked.Increment(ref _failedValidations);
                    return CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED;
                }
                Interlocked.Increment(ref _verifiedChunks);
                HydrantMetrics.Shared.RecordVerifiedBlock();
                pos += len;
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        // Fast path 2: Authoritative store slice comparison (decrypts & AEAD-authenticates for PqContainerBlobStore)
        byte[] expectedBuf = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            int pos = 0;
            while (pos < hydratedBytes.Length)
            {
                int sliceLen = Math.Min(ChunkSize, hydratedBytes.Length - pos);
                int got = await _store.ReadRangeAsync(
                    blobId,
                    offset + pos,
                    expectedBuf.AsMemory(0, sliceLen),
                    cancellationToken).ConfigureAwait(false);

                if (got != sliceLen ||
                    !CryptographicOperations.FixedTimeEquals(
                        hydratedBytes.Span.Slice(pos, sliceLen),
                        expectedBuf.AsSpan(0, sliceLen)))
                {
                    Interlocked.Increment(ref _failedValidations);
                    return CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED;
                }

                Interlocked.Increment(ref _verifiedChunks);
                HydrantMetrics.Shared.RecordVerifiedBlock();
                pos += sliceLen;
            }

            return CloudStatus.STATUS_SUCCESS;
        }
        catch (CloudStoreException)
        {
            Interlocked.Increment(ref _failedValidations);
            return CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(expectedBuf);
        }
    }
}
