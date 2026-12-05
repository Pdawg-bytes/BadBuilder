using Spectre.Console;
using System.Security.Cryptography;

namespace BadBuilder.Services;

internal static class FileServices
{
    private const int CopyBufferSize = 1024 * 1024;

    // Copies a stream chunk by chunk so a progress bar can follow the bytes written.
    internal static async Task CopyAsync(Stream source, Stream destination, ProgressTask? progress, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[CopyBufferSize];
        int bytesRead;

        while ((bytesRead = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            progress?.Increment(bytesRead);
        }
    }

    // Only the file contents are copied: on FAT32, macOS would turn copied extended attributes into "._" files.
    internal static async Task CopyFileAsync(string source, string destination, ProgressTask? progress, CancellationToken cancellationToken)
    {
        await using FileStream input  = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, useAsync: true);
        await using FileStream output = new(destination, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true);

        await CopyAsync(input, output, progress, cancellationToken);
    }

    internal static string ComputeSHA256(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash             = SHA256.HashData(stream);

        return Convert.ToHexString(hash);
    }

    internal static string NormalizeUserPath(string path) => path.Trim().Trim('"', '\'');

    internal static void EnsureFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Staged file not found: {path}", path);
    }
}