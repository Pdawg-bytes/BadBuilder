using Spectre.Console;
using SharpCompress.Archives;

namespace BadBuilder.Services;

internal static class ArchiveService
{
    // extractionRoot must be unique per artifact: extractions run in parallel and each one starts by emptying its folder.
    internal static async Task<string> ExtractAsync(string archivePath, string extractionRoot, ProgressTask? progress, CancellationToken cancellationToken)
    {
        string extractionFullPath = Path.GetFullPath(extractionRoot);

        if (Directory.Exists(extractionFullPath))
            Directory.Delete(extractionFullPath, recursive: true);

        Directory.CreateDirectory(extractionFullPath);

        using IArchive archive = ArchiveFactory.OpenArchive(archivePath);

        var entries = archive.Entries.Where(entry => !entry.IsDirectory).ToList();
        progress?.MaxValue = Math.Max(1, entries.Sum(entry => Math.Max(0, entry.Size)));

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string relativePath = (entry.Key ?? string.Empty).Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidOperationException("Archive contains an entry without a path.");

            string destinationPath = Path.GetFullPath(Path.Combine(extractionFullPath, relativePath));
            if (!destinationPath.StartsWith(extractionFullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Archive contains an unsafe path: {entry.Key}");

            string? destinationDirectory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(destinationDirectory))
                Directory.CreateDirectory(destinationDirectory);

            await using Stream source          = entry.OpenEntryStream();
            await using FileStream destination = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            await FileServices.CopyAsync(source, destination, progress, cancellationToken);
        }

        // Entry sizes can be approximate in some formats: make sure the bar ends full.
        progress?.Value = progress.MaxValue;

        return extractionFullPath;
    }

    internal static IReadOnlyList<string> FindEntryPoints(string archivePath, bool rootOnly = false)
    {
        using IArchive archive = ArchiveFactory.OpenArchive(archivePath);

        return [..archive.Entries
            .Where(entry  => !entry.IsDirectory && !string.IsNullOrWhiteSpace(entry.Key))
            .Select(entry => entry.Key!.Replace('\\', '/').TrimStart('/'))
            .Where(path   => path.EndsWith(".xex", StringComparison.OrdinalIgnoreCase) && (!rootOnly || !path.Contains('/')))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)];
    }
}