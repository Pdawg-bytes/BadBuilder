using Spectre.Console;
using BadBuilder.Configuration;

namespace BadBuilder.Services;

internal static class InstallService
{
    internal static async Task ExecuteAsync(
        IReadOnlyList<(ArtifactDefinition Artifact, string StagingPath)> artifacts,
        IReadOnlyList<InstallOperation> extraOperations,
        string targetRoot,
        ProgressTask? progress,
        CancellationToken cancellationToken)
    {
        progress?.MaxValue = Math.Max(1, MeasureCopiedBytes(artifacts));

        foreach (var (artifact, stagingPath) in artifacts)
        {
            if (artifact.Operations is null) continue;

            progress?.Description = $"Copying {Markup.Escape(artifact.DisplayName)}";

            foreach (var operation in artifact.Operations)
                await ExecuteOperationAsync(operation, stagingPath, targetRoot, progress, cancellationToken);
        }

        foreach (var operation in extraOperations)
            await ExecuteOperationAsync(operation, string.Empty, targetRoot, progress, cancellationToken);

        progress?.Description = "Files copied";
        progress?.Value       = progress.MaxValue;
    }

    // Total size of what the copy operations will write, so the bar moves with the bytes and not with the file count.
    private static long MeasureCopiedBytes(IReadOnlyList<(ArtifactDefinition Artifact, string StagingPath)> artifacts)
    {
        long total = 0;

        foreach (var (artifact, stagingPath) in artifacts)
        {
            foreach (var operation in artifact.Operations ?? [])
            {
                try
                {
                    string source = operation.Kind switch
                    {
                        InstallOperationKind.CopyDirectory or InstallOperationKind.CopyFile => ResolveSource(stagingPath, operation),
                        _ => string.Empty,
                    };

                    if (Directory.Exists(source))
                        total += Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
                    else if (File.Exists(source))
                        total += new FileInfo(source).Length;
                }
                catch (InvalidOperationException)
                {
                    // The operation itself reports the error with full context when it runs.
                }
            }
        }

        return total;
    }

    private static async Task ExecuteOperationAsync(InstallOperation operation, string stagingPath, string targetRoot, ProgressTask? progress, CancellationToken cancellationToken)
    {
        string destination = ResolveInside(targetRoot, operation.DestinationPath);

        switch (operation.Kind)
        {
            case InstallOperationKind.CopyDirectory:
                await CopyDirectoryAsync(ResolveSource(stagingPath, operation), destination, progress, cancellationToken);
                break;
            case InstallOperationKind.CopyFile:
                {
                    string source = ResolveSource(stagingPath, operation);
                    FileServices.EnsureFile(source);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await FileServices.CopyFileAsync(source, destination, progress, cancellationToken);
                    break;
                }
            case InstallOperationKind.WriteFile:
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await File.WriteAllTextAsync(destination, operation.Contents ?? string.Empty, cancellationToken);
                break;
            case InstallOperationKind.RenameFile:
                {
                    string source = ResolveInside(targetRoot, operation.SourcePath
                        ?? throw new InvalidOperationException($"{operation.Kind} requires a source path."));

                    FileServices.EnsureFile(source);
                    File.Move(source, destination, overwrite: true);
                    break;
                }
            default:
                throw new InvalidOperationException($"Unsupported install operation: {operation.Kind}.");
        }
    }

    private static async Task CopyDirectoryAsync(string source, string destination, ProgressTask? progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException($"Staged directory not found: {source}");

        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destinationFile = ResolveInside(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            await FileServices.CopyFileAsync(file, destinationFile, progress, cancellationToken);
        }
    }


    private static string ResolveSource(string stagingPath, InstallOperation operation) => operation.SourcePath is null
        ? throw new InvalidOperationException($"{operation.Kind} requires a source path.")
        : ResolveInside(stagingPath, operation.SourcePath);

    private static string ResolveInside(string root, string relativePath)
    {
        string fullRoot = Path.GetFullPath(root);
        string current  = fullRoot;

        foreach (string component in relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (component == ".")
                continue;

            if (component.Equals("<SUBFOLDER>", StringComparison.OrdinalIgnoreCase))
            {
                // The folder order on disk is not guaranteed: only an unambiguous single folder is accepted.
                string[] subfolders = Directory.GetDirectories(current);

                current = subfolders.Length == 1
                    ? subfolders[0]
                    : throw new InvalidOperationException($"Expected exactly one folder inside {current} to resolve <SUBFOLDER>, found {subfolders.Length}.");
            }
            else
                current = Path.Combine(current, component);
        }

        string fullPath = Path.GetFullPath(current);

        bool isInside =
            fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(
                fullRoot.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar
                )
                + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            );

        if (!isInside)
        {
            throw new InvalidOperationException(
                $"Install path escapes its root: {relativePath}.");
        }

        return fullPath;
    }
}