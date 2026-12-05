using DiscUtils.Raw;
using DiscUtils.Fat;
using DiscUtils.Streams;
using System.Management;
using DiscUtils.Partitions;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace BadBuilder.Services.Disks;

internal static partial class DiskService
{
    [SupportedOSPlatform("windows")]
    private static string FormatFAT32Windows(DiskInfo disk)
    {
        using (RawDiskStream stream = OpenRawDiskForWrite(disk))
        using (Disk virtualDisk     = new(stream, Ownership.None))
        {
            BiosPartitionTable.Initialize(virtualDisk, WellKnownPartitionType.WindowsFat);

            using FatFileSystem fs = FatFileSystem.FormatPartition(virtualDisk, 0, "BADUPDATE  ");
            stream.Flush();
        }

        // The raw handle and the volume locks are released first: while they are held, Windows cannot mount the new volume.
        return ReassignWindows(disk);
    }

    [SupportedOSPlatform("windows")]
    private static List<DiskInfo> EnumerateDisksWindows()
    {
        List<DiskInfo> disks = [];

        using ManagementObjectSearcher searcher = new("SELECT * FROM Win32_DiskDrive");

        foreach (ManagementObject drive in searcher.Get())
        {
            int index            = Convert.ToInt32(drive["Index"]);
            string deviceId      = (string)drive["DeviceID"];
            string model         = (drive["Model"] as string)?.Trim() ?? $"Disk {index}";
            long size            = drive["Size"] is null ? 0 : Convert.ToInt64(drive["Size"]);
            string interfaceType = drive["InterfaceType"] as string ?? "";
            string mediaType     = drive["MediaType"] as string ?? "";

            bool removable =
                interfaceType.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
                mediaType.Contains("Removable", StringComparison.OrdinalIgnoreCase);

            // Internal disks and the disk holding Windows are never offered, so they cannot be erased by mistake.
            if (!removable || IsSystemDiskWindows(index))
                continue;

            disks.Add(
                new DiskInfo(
                    ID: index.ToString(),
                    Name: model,
                    Size: size,
                    Type: removable ? DriveType.Removable : DriveType.Fixed,
                    DevicePath: deviceId
                )
            );
        }

        return disks;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsSystemDiskWindows(int diskIndex)
    {
        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";

        return EnumerateDriveLetters(diskIndex).Any(letter => string.Equals(letter, systemDrive, StringComparison.OrdinalIgnoreCase));
    }

    [SupportedOSPlatform("windows")]
    private static RawDiskStream OpenRawDiskForWrite(DiskInfo disk)
    {
        int diskIndex                = int.Parse(disk.ID);
        List<VolumeLock> volumeLocks = LockAndDismountVolumes(diskIndex);
        string path                  = $@"\\.\PhysicalDrive{diskIndex}";

        SafeFileHandle handle = CreateFile(
            path,
            GENERIC_READ    | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero
        );

        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            foreach (VolumeLock l in volumeLocks) l.Dispose();
            throw new IOException($"Could not open {path} for writing (run elevated, as Administrator). Win32 error {error}.");
        }

        FileStream fileStream = new(handle, FileAccess.ReadWrite);

        return new RawDiskStream(fileStream, disk.Size, onDisposed: () =>
        {
            foreach (VolumeLock l in volumeLocks) l.Dispose();
        });
    }

    [SupportedOSPlatform("windows")]
    private static string ReassignWindows(DiskInfo disk)
    {
        int diskIndex = int.Parse(disk.ID);

        using (SafeFileHandle handle = CreateFile(
            $@"\\.\PhysicalDrive{diskIndex}",
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero
        ))
        {
            if (!handle.IsInvalid)
                DeviceIoControl(handle, IOCTL_DISK_UPDATE_PROPERTIES, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }

        // Windows mounts the new volume asynchronously: give it a few seconds to assign a letter.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            string? driveLetter = EnumerateDriveLetters(diskIndex).FirstOrDefault();
            if (driveLetter is not null)
                return driveLetter + @"\";

            Thread.Sleep(500);
        }

        throw new IOException($"Formatted PhysicalDrive{diskIndex} but no drive letter was assigned.");
    }


    [SupportedOSPlatform("windows")]
    private static List<VolumeLock> LockAndDismountVolumes(int diskIndex)
    {
        List<VolumeLock> locks = [];

        try
        {
            foreach (string driveLetter in EnumerateDriveLetters(diskIndex))
            {
                VolumeLock? volumeLock = VolumeLock.TryCreate(driveLetter);
                if (volumeLock is not null)
                    locks.Add(volumeLock);
            }
        }
        catch
        {
            foreach (VolumeLock l in locks) l.Dispose();
            throw;
        }

        return locks;
    }


    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> EnumerateDriveLetters(int diskIndex)
    {
        using ManagementObjectSearcher partitionSearcher = new(
            $"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='\\\\.\\PHYSICALDRIVE{diskIndex}'}} " +
            "WHERE AssocClass = Win32_DiskDriveToDiskPartition"
        );

        foreach (ManagementObject partition in partitionSearcher.Get())
        {
            using ManagementObjectSearcher logicalSearcher = new(
                $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partition["DeviceID"]}'}} " +
                "WHERE AssocClass = Win32_LogicalDiskToPartition"
            );

            foreach (ManagementObject logicalDisk in logicalSearcher.Get())
                yield return (string)logicalDisk["DeviceID"];
        }
    }


    private const uint GENERIC_READ                 = 0x80000000;
    private const uint GENERIC_WRITE                = 0x40000000;
    private const uint FILE_SHARE_READ              = 0x1;
    private const uint FILE_SHARE_WRITE             = 0x2;
    private const uint OPEN_EXISTING                = 3;
    private const uint FSCTL_LOCK_VOLUME            = 0x00090018;
    private const uint FSCTL_DISMOUNT_VOLUME        = 0x00090020;
    private const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);


    private sealed class VolumeLock : IDisposable
    {
        private readonly SafeFileHandle _handle;

        private VolumeLock(SafeFileHandle handle) => _handle = handle;

        public static VolumeLock? TryCreate(string driveLetter)
        {
            string path = $@"\\.\{driveLetter.TrimEnd('\\')}";

            SafeFileHandle handle = CreateFile(
                path, 
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, 
                OPEN_EXISTING, 
                0, 
                IntPtr.Zero
            );

            if (handle.IsInvalid) return null;

            // Writing raw sectors under a mounted volume corrupts it: stop if Windows refuses to lock or dismount it.
            if (!DeviceIoControl(handle, FSCTL_LOCK_VOLUME,     IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero) ||
                !DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException($"Volume {driveLetter} is in use and could not be locked. Close any program using it and try again. Win32 error {error}.");
            }

            return new VolumeLock(handle);
        }

        public void Dispose() => _handle.Dispose();
    }
}