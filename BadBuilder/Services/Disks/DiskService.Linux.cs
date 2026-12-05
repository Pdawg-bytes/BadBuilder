using System.Text.Json;
using System.Runtime.Versioning;

namespace BadBuilder.Services.Disks;

internal static partial class DiskService
{
    // Mount points that mean a disk holds the running system: such a disk is never offered, even over USB (e.g. a Raspberry Pi booting from USB).
    private static readonly string[] LinuxSystemMountPoints = ["/", "/boot", "/usr", "/var", "/home", "/opt", "/srv", "[SWAP]"];

    // Only USB or removable whole disks are listed (requires util-linux's lsblk).
    [SupportedOSPlatform("linux")]
    private static List<DiskInfo> EnumerateDisksLinux()
    {
        using JsonDocument document = ReadLsblk("PATH,NAME,SIZE,MODEL,TRAN,RM,TYPE,MOUNTPOINT");

        List<DiskInfo> disks = [];

        foreach (JsonElement device in document.RootElement.GetProperty("blockdevices").EnumerateArray())
        {
            if (GetJsonString(device, "type") != "disk")
                continue;

            bool isUsb       = string.Equals(GetJsonString(device, "tran"), "usb", StringComparison.OrdinalIgnoreCase);
            bool isRemovable = GetJsonBool(device, "rm");

            if (!(isUsb || isRemovable) || HostsSystemMount(device))
                continue;

            string path = GetJsonString(device, "path") ?? $"/dev/{GetJsonString(device, "name")}";

            disks.Add(
                new DiskInfo(
                    ID: path,
                    Name: GetJsonString(device, "model")?.Trim() is { Length: > 0 } model ? model : path,
                    Size: GetJsonLong(device, "size"),
                    Type: DriveType.Removable,
                    DevicePath: path
                )
            );
        }

        return disks;
    }

    // Writes an MBR table with one FAT32 (LBA) partition, as the Xbox 360 expects, then mounts it in a temporary folder.
    // Requires root and util-linux (lsblk, sfdisk, umount, mount) plus dosfstools (mkfs.fat).
    [SupportedOSPlatform("linux")]
    private static string FormatFAT32Linux(DiskInfo disk)
    {
        UnmountAllLinux(disk.DevicePath);

        RunProcessWithInput("sfdisk", "label: dos\n,,c\n", "--wipe", "always", "--wipe-partitions", "always", disk.DevicePath);

        string partition = WaitForFirstPartitionLinux(disk.DevicePath);
        UnmountAllLinux(disk.DevicePath);

        RunProcess("mkfs.fat", "-F", "32", "-n", VolumeLabel, partition);

        string mountPoint = Directory.CreateTempSubdirectory("badbuilder-").FullName;
        RunProcess("mount", "-t", "vfat", partition, mountPoint);

        return mountPoint;
    }

    [SupportedOSPlatform("linux")]
    private static void ReleaseLinux(string mountPoint)
    {
        RunProcess("sync");
        RunProcess("umount", mountPoint);
        Directory.Delete(mountPoint);
    }


    [SupportedOSPlatform("linux")]
    private static void UnmountAllLinux(string devicePath)
    {
        using JsonDocument document = ReadLsblk("PATH,MOUNTPOINT", devicePath);

        foreach (string mountPoint in EnumerateMountPoints(document.RootElement.GetProperty("blockdevices")))
            RunProcess("umount", mountPoint);
    }

    // The kernel and udev may take a moment to expose the new partition node.
    [SupportedOSPlatform("linux")]
    private static string WaitForFirstPartitionLinux(string devicePath)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try { RunProcess("udevadm", "settle"); }
            catch (IOException) { /* udevadm is optional: the polling below still waits for the node. */ }

            using JsonDocument document = ReadLsblk("PATH,TYPE", devicePath);

            string? partition = document.RootElement.GetProperty("blockdevices").EnumerateArray()
                .SelectMany(device => device.TryGetProperty("children", out JsonElement children) ? children.EnumerateArray() : [])
                .Where(child => GetJsonString(child, "type") == "part")
                .Select(child => GetJsonString(child, "path"))
                .FirstOrDefault();

            if (partition is not null && File.Exists(partition))
                return partition;

            Thread.Sleep(250);
        }

        throw new IOException($"The new partition on {devicePath} did not appear.");
    }


    private static JsonDocument ReadLsblk(string columns, string? devicePath = null)
    {
        string[] arguments = devicePath is null
            ? ["--json", "--bytes", "--output", columns]
            : ["--json", "--bytes", "--output", columns, devicePath];

        return JsonDocument.Parse(RunProcess("lsblk", arguments));
    }

    private static bool HostsSystemMount(JsonElement device) =>
        EnumerateMountPoints(device).Any(mountPoint => LinuxSystemMountPoints.Any(system =>
            mountPoint == system || (system != "/" && mountPoint.StartsWith(system + "/", StringComparison.Ordinal))));

    // Walks a device (or an array of devices) and its partitions, returning every mount point.
    private static IEnumerable<string> EnumerateMountPoints(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().SelectMany(EnumerateMountPoints);

        IEnumerable<string> own = GetJsonString(element, "mountpoint") is { Length: > 0 } mountPoint ? [mountPoint] : [];

        return element.TryGetProperty("children", out JsonElement children)
            ? own.Concat(EnumerateMountPoints(children))
            : own;
    }

    // Older lsblk versions print every value as a string, newer ones use JSON numbers and booleans.
    private static string? GetJsonString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool GetJsonBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind switch
        {
            JsonValueKind.True   => true,
            JsonValueKind.String => value.GetString() == "1",
            JsonValueKind.Number => value.GetInt32() != 0,
            _                    => false,
        };

    private static long GetJsonLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
            return 0;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
            return number;

        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out long parsed) ? parsed : 0;
    }
}
