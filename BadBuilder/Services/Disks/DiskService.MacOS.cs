using System.Xml.Linq;
using System.Runtime.Versioning;

namespace BadBuilder.Services.Disks;

internal static partial class DiskService
{
    // Only external physical disks are listed, so the Mac's internal disk can never be selected.
    [SupportedOSPlatform("macos")]
    private static List<DiskInfo> EnumerateDisksMacOS()
    {
        XElement list = ReadPlist(RunProcess("diskutil", "list", "-plist", "external", "physical"));

        List<DiskInfo> disks = [];

        foreach (string identifier in GetArray(list, "WholeDisks").Select(element => element.Value))
        {
            XElement info = ReadPlist(RunProcess("diskutil", "info", "-plist", identifier));

            if (GetValue(info, "Internal")?.Name.LocalName == "true")
                continue;

            disks.Add(
                new DiskInfo(
                    ID: identifier,
                    Name: GetValue(info, "MediaName")?.Value.Trim() is { Length: > 0 } name ? name : identifier,
                    Size: long.TryParse(GetValue(info, "TotalSize")?.Value, out long size) ? size : 0,
                    Type: DriveType.Removable,
                    DevicePath: GetValue(info, "DeviceNode")?.Value ?? $"/dev/{identifier}"
                )
            );
        }

        return disks;
    }

    // diskutil writes an MBR partition table with a single FAT32 partition, as the Xbox 360 expects, then mounts it.
    [SupportedOSPlatform("macos")]
    private static string FormatFAT32MacOS(DiskInfo disk)
    {
        RunProcess("diskutil", "eraseDisk", "FAT32", VolumeLabel, "MBRFormat", disk.DevicePath);

        XElement partition = ReadPlist(RunProcess("diskutil", "info", "-plist", $"{disk.DevicePath}s1"));
        string? mountPoint = GetValue(partition, "MountPoint")?.Value;

        if (string.IsNullOrWhiteSpace(mountPoint))
            throw new IOException($"Formatted {disk.DevicePath} but the new volume was not mounted.");

        // Spotlight would otherwise index the fresh volume, fill it with metadata and keep it busy at eject time.
        File.WriteAllText(Path.Combine(mountPoint, ".metadata_never_index"), string.Empty);

        return mountPoint;
    }

    [SupportedOSPlatform("macos")]
    private static void ReleaseMacOS(DiskInfo disk, string mountPoint)
    {
        // FAT32 cannot hold macOS extended attributes, so Finder-style copies leave a "._name" AppleDouble file next to
        // each file. The console has no use for them: dot_clean -m deletes them.
        RunProcess("dot_clean", "-m", mountPoint);

        // A background process (fseventsd, Spotlight) can briefly hold the volume right after the copy.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                RunProcess("diskutil", "eject", disk.DevicePath);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(2000);
            }
        }
    }


    private static XElement ReadPlist(string xml) =>
        XDocument.Parse(xml).Root?.Element("dict") ?? throw new IOException("diskutil returned an unexpected plist.");

    private static XElement? GetValue(XElement dict, string key) =>
        dict.Elements("key").FirstOrDefault(element => element.Value == key)?.ElementsAfterSelf().FirstOrDefault();

    private static IEnumerable<XElement> GetArray(XElement dict, string key) =>
        GetValue(dict, key)?.Elements() ?? [];
}
