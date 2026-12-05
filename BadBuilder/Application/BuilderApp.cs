using BadBuilder.UI;
using BadBuilder.Services;
using BadBuilder.Configuration;
using BadBuilder.Services.Disks;

namespace BadBuilder.Application;

internal static partial class BuilderApp
{
    private static readonly BuilderConfig Config = new(ArtifactCatalog.Homebrew);

    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        bool running = true;
        while (running && !cancellationToken.IsCancellationRequested)
        {
            Controls.RenderHeader();
            Controls.ShowConfigurationSummary(Config);

            List<MenuOption<RootAction>> options =
            [
                new MenuOption<RootAction>(RootAction.ConfigureDrive,     "Target drive"),
                new MenuOption<RootAction>(RootAction.ConfigureExploit,   "Exploit"),
                new MenuOption<RootAction>(RootAction.ConfigureBootstrap, "Post-exploit bootstrap"),
                new MenuOption<RootAction>(RootAction.ConfigureHomebrew,  "Homebrew"),
                new MenuOption<RootAction>(RootAction.UpdateXbox,         "Update Xbox Dashboard"),
                new MenuOption<RootAction>(RootAction.Install,            "Install"),
                new MenuOption<RootAction>(RootAction.Exit,               "Exit")
            ];

            if (Config.FirmwareUpdateEnabled)
                options.RemoveAll(item => item.Value is not (RootAction.ConfigureDrive or RootAction.UpdateXbox or RootAction.Install or RootAction.Exit));

            switch (Controls.PromptSelection("Select an action", options))
            {
                case RootAction.ConfigureDrive:
                    ConfigureDrive();
                    break;
                case RootAction.ConfigureExploit:
                    ConfigureExploit();
                    break;
                case RootAction.ConfigureBootstrap:
                    ConfigureBootstrap();
                    break;
                case RootAction.ConfigureHomebrew:
                    ConfigureHomebrew();
                    break;
                case RootAction.UpdateXbox:
                    PromptUpdate();
                    break;
                case RootAction.Install:
                    await InstallAsync(cancellationToken);
                    break;
                case RootAction.Exit:
                    running = false;
                    break;
            }
        }
    }

    private static async Task InstallAsync(CancellationToken cancellationToken)
    {
        Controls.RenderHeader();
        Controls.ShowConfigurationSummary(Config);

        try
        {
            if (Config.TargetDisk is null)
                throw new InvalidOperationException("Select a target drive.");

            if (Config.LaunchHomebrew is not null)
            {
                if (Config.SelectedBootstrap != BootstrapOption.XeUnshackle)
                    throw new InvalidOperationException("Automatic homebrew launch requires the XeUnshackle bootstrap.");

                if (Config.LaunchHomebrew.EntryPointRelativePath is null)
                    throw new InvalidOperationException("The selected default homebrew has no valid entry point.");
            }

            bool format = Controls.Confirm($"Are you sure you would like to format [bold]{Config.TargetDisk.Name}[/]? All data on this drive will be lost.", false, warning: true);
            Controls.PadLine();

            if (!format)
                return;

            // Everything is downloaded and extracted before the drive is touched, so a network or archive failure never leaves it erased.
            var artifacts       = ArtifactCatalog.GetSelectedArtifacts(Config);
            string workRoot     = Path.Combine(AppContext.BaseDirectory, "Work");
            string downloadRoot = Path.Combine(workRoot, "Downloads");
            string stagingRoot  = Path.Combine(workRoot, "Staging");

            Directory.CreateDirectory(downloadRoot);
            Controls.PadLine();
            DownloadResult download = await DownloadService.DownloadAsync(artifacts, downloadRoot, cancellationToken);

            if (download.DownloadedCount > 0) Controls.WriteSuccess($"[bold]{download.DownloadedCount}[/] download(s) completed.");
            else                              Controls.WriteSuccess("All downloads are already up to date.");

            Controls.PadLine();
            Controls.WriteInfo("Extracting files.");
            Directory.CreateDirectory(stagingRoot);

            // One bar per archive: extractions run in parallel.
            var staged = new (ArtifactDefinition Artifact, string StagingPath)[download.Artifacts.Count];

            await Controls.RunProgressAsync(
                [..download.Artifacts.Select((item, index) => new ProgressOperation(
                    item.Artifact.DisplayName,
                    async (progress, token) => staged[index] = (item.Artifact, await ArchiveService.ExtractAsync(item.ArchivePath, Path.Combine(stagingRoot, item.Artifact.ID), progress, token))))],
                cancellationToken);

            Controls.WriteSuccess("Files extracted.");
            Controls.PadLine();

            DiskInfo targetDisk = Config.TargetDisk;
            Config.MountPoint = Controls.RunWithSpinner("Formatting drive...", () => DiskService.FormatFAT32(targetDisk));
            Controls.WriteSuccess("Drive formatted.");
            Controls.PadLine();

            Controls.WriteInfo("Copying files.");

            string configText = $"Configuration:\n{Config}";

            List<InstallOperation> extraOperations =
            [
                new(InstallOperationKind.WriteFile, "name.txt", Contents: "USB Storage Device"),
                new(InstallOperationKind.WriteFile, "info.txt", Contents: "This drive was created with BadBuilder by Pdawg.\nFind more info here: https://github.com/Pdawg-bytes/BadBuilder" + $"\n\n{configText}")
            ];

            string mountPoint = Config.MountPoint;

            await Controls.RunProgressAsync(
                [new ProgressOperation("Copying files", (progress, token) => InstallService.ExecuteAsync(staged, extraOperations, mountPoint, progress, token))],
                cancellationToken);

            Controls.PadLine();

            if (Config.LaunchHomebrew is not null)
            {
                string iniPath = Path.Combine(Config.MountPoint, "launch.ini");

                if (File.Exists(iniPath))
                {
                    // The console expects backslashes, whatever separator the archive used.
                    List<string> lines    = [..File.ReadAllLines(iniPath)];
                    string entryPoint     = Config.LaunchHomebrew.EntryPointRelativePath!.Replace('/', '\\');
                    string newDefaultPath = $"Usb:\\Apps\\{Config.LaunchHomebrew.Artifact.DisplayName}\\{entryPoint}";

                    for (int i = 0; i < lines.Count; i++)
                    {
                        if (lines[i].Trim().StartsWith("Default", StringComparison.OrdinalIgnoreCase))
                        {
                            lines[i] = $"Default = {newDefaultPath}";
                            break;
                        }
                    }

                    // Keep Windows line endings on every host, as Dashlaunch's own launch.ini uses them.
                    File.WriteAllText(iniPath, string.Join("\r\n", lines) + "\r\n");
                }
                else
                {
                    Controls.WriteWarning("launch.ini file not found at the specified mount point. Dashlaunch will not automatically launch your selected homebrew.");
                    Controls.Pause();
                }
            }

            // The files are already written: an eject failure only means the user has to eject the drive themselves.
            try
            {
                Controls.RunWithSpinner("Ejecting drive...", () => { DiskService.Release(targetDisk, mountPoint); return true; });
            }
            catch (IOException ex)
            {
                Controls.WriteWarning($"The drive could not be ejected automatically, eject it before unplugging it: {Spectre.Console.Markup.Escape(ex.Message)}");
            }

            Controls.WriteSuccess("Your USB drive is ready for use.");

            Controls.Pause("Press enter to exit...");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            // Tool output (diskutil, sfdisk...) can contain [brackets], which Spectre would read as markup.
            Controls.WriteError($"Install failed: {Spectre.Console.Markup.Escape(ex.Message)}");
            Controls.Pause();
        }
    }
}

internal enum RootAction
{
    ConfigureDrive,
    ConfigureExploit,
    ConfigureBootstrap,
    ConfigureHomebrew,
    UpdateXbox,
    Install,
    Exit,
}