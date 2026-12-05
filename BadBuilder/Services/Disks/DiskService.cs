using System.Diagnostics;
using System.ComponentModel;

namespace BadBuilder.Services.Disks;

internal static partial class DiskService
{
    private const string VolumeLabel = "BADUPDATE";

    internal static List<DiskInfo> EnumerateDisks()
    {
        if (OperatingSystem.IsWindows()) return EnumerateDisksWindows();
        if (OperatingSystem.IsMacOS())   return EnumerateDisksMacOS();
        if (OperatingSystem.IsLinux())   return EnumerateDisksLinux();

        throw UnsupportedPlatform();
    }

    internal static string FormatFAT32(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);

        if (OperatingSystem.IsWindows()) return FormatFAT32Windows(disk);
        if (OperatingSystem.IsMacOS())   return FormatFAT32MacOS(disk);
        if (OperatingSystem.IsLinux())   return FormatFAT32Linux(disk);

        throw UnsupportedPlatform();
    }

    // Flushes and detaches the drive so it can be unplugged safely. Windows leaves this to the user, as before.
    internal static void Release(DiskInfo disk, string mountPoint)
    {
        if (OperatingSystem.IsMacOS()) ReleaseMacOS(disk, mountPoint);
        if (OperatingSystem.IsLinux()) ReleaseLinux(mountPoint);
    }


    private static string RunProcess(string fileName, params string[] arguments) => RunProcessWithInput(fileName, null, arguments);

    private static string RunProcessWithInput(string fileName, string? input, params string[] arguments)
    {
        ProcessStartInfo psi = new(fileName, arguments)
        {
            RedirectStandardInput  = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new IOException($"Failed to start '{fileName}'.");
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"'{fileName}' could not be started. Make sure it is installed. ({ex.Message})", ex);
        }

        using (process)
        {
            if (input is not null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }

            Task<string> stderr = process.StandardError.ReadToEndAsync();
            string stdout       = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
                throw new IOException($"'{fileName} {string.Join(' ', arguments)}' failed ({process.ExitCode}): {stderr.Result}");

            return stdout;
        }
    }

    private static PlatformNotSupportedException UnsupportedPlatform() =>
        new($"DiskService does not support this platform ({Environment.OSVersion.Platform}).");


    private sealed class RawDiskStream(Stream inner, long length, Action? onDisposed = null) : Stream
    {
        private readonly Stream _inner       = inner;
        private readonly long _length        = length;
        private readonly Action? _onDisposed = onDisposed;
        private bool _disposed;

        public override bool CanRead  => _inner.CanRead;
        public override bool CanSeek  => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length   => _length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush()                                     => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)   => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin)        => _inner.Seek(offset, origin);
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _inner.Dispose();
                _onDisposed?.Invoke();
                _disposed = true;
            }

            base.Dispose(disposing);
        }
    }
}

internal sealed record DiskInfo(
    string ID,
    string Name,
    long Size,
    DriveType Type,
    string DevicePath);
