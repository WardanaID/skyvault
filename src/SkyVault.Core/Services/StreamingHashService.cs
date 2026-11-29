using System.Buffers;
using System.Security.Cryptography;
using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed class StreamingHashService
{
    private const int BufferSize = 1024 * 1024; // 1 MB streaming buffer
    private readonly SkyVaultDatabase _database;

    public StreamingHashService(SkyVaultDatabase database)
    {
        _database = database;
    }

    public async Task<string> GetOrComputeMd5Async(
        ScannedLocalFootage item,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var cached = await _database.TryGetCachedMd5Async(
            item.VolumeId,
            item.RelativePath,
            item.SizeBytes,
            item.LastWriteUtcTicks);

        if (!string.IsNullOrWhiteSpace(cached))
        {
            item.Md5Checksum = cached;
            progress?.Report(100.0);
            return cached;
        }

        var computed = await ComputeFileMd5Async(item.PrimaryFilePath, progress, cancellationToken);
        item.Md5Checksum = computed;

        await _database.UpsertCachedMd5Async(
            item.VolumeId,
            item.RelativePath,
            item.SizeBytes,
            item.LastWriteUtcTicks,
            computed);

        return computed;
    }

    public static async Task<string> ComputeFileMd5Async(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var fileInfo = new FileInfo(filePath);
        long totalBytes = fileInfo.Length;
        long bytesReadTotal = 0;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken)) > 0)
            {
                md5.AppendData(buffer, 0, read);
                bytesReadTotal += read;

                if (totalBytes > 0)
                {
                    progress?.Report((bytesReadTotal * 100.0) / totalBytes);
                }
            }

            Span<byte> hashBytes = stackalloc byte[16];
            md5.GetHashAndReset(hashBytes);
            return Convert.ToHexStringLower(hashBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
