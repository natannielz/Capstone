using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace UnitToko.Platform.Storage;

/// <summary>x86_64 Linux libc calls for private storage. statx is used because its layout is the same on every architecture.</summary>
[SupportedOSPlatform("linux")]
internal static class LinuxNative
{
    internal const int ENOENT = 2, EACCES = 13, EEXIST = 17, ENOTDIR = 20, ELOOP = 40, EPERM = 1;
    internal const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, O_CREAT = 0x40, O_EXCL = 0x80, O_NONBLOCK = 0x800,
        O_DIRECTORY = 0x10000, O_NOFOLLOW = 0x20000, O_CLOEXEC = 0x80000, O_PATH = 0x200000;
    internal const uint S_IFMT = 0xF000, S_IFREG = 0x8000, S_IFDIR = 0x4000;
    private const int AtFdCwd = -100, AtSymlinkNoFollow = 0x100, AtEmptyPath = 0x1000;
    private const uint StatxBasic = 0x1 | 0x2 | 0x4 | 0x8 | 0x100 | 0x200; // TYPE|MODE|NLINK|UID|INO|SIZE
    internal const uint StatxMountId = 0x1000;

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong MountId;
        public readonly uint Type => Mode & S_IFMT;
        public readonly int Permissions => Mode & 0xFFF;
    }

    /// <summary>0 on success, otherwise errno; -1 when the kernel did not report every basic field.</summary>
    internal static int Lstat(string path, uint extraMask, out Statx status) =>
        Check(statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasic | extraMask, out status), status);
    internal static int Fstat(SafeFileHandle handle, out Statx status)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return Check(statx((int)handle.DangerousGetHandle(), "", AtEmptyPath, StatxBasic, out status), status);
        }
        finally { if (added) handle.DangerousRelease(); }
    }
    private static int Check(int result, Statx status) =>
        result != 0 ? Marshal.GetLastPInvokeError() : (status.Mask & StatxBasic) != StatxBasic ? -1 : 0;

    /// <summary>
    /// Walks every component from "/" with O_NOFOLLOW, so a symbolic link anywhere in the path fails instead of redirecting the open.
    /// Not openat2(RESOLVE_NO_SYMLINKS): systemd's RestrictSUIDSGID= seccomp filter answers openat2 with ENOSYS.
    /// </summary>
    internal static SafeFileHandle OpenNoLinks(string path, int flags, uint mode, out int error)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) { error = ENOENT; return Invalid(); }
        var directory = openat(AtFdCwd, "/", O_PATH | O_DIRECTORY | O_CLOEXEC, 0);
        if (directory < 0) { error = Marshal.GetLastPInvokeError(); return Invalid(); }
        try
        {
            foreach (var segment in segments[..^1])
            {
                var next = openat(directory, segment, O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
                if (next < 0) { error = Marshal.GetLastPInvokeError(); return Invalid(); }
                close(directory); directory = next;
            }
            var fd = openat(directory, segments[^1], flags | O_NOFOLLOW | O_CLOEXEC, mode);
            error = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
            return fd < 0 ? Invalid() : new SafeFileHandle(fd, ownsHandle: true);
        }
        finally { close(directory); }
    }
    private static SafeFileHandle Invalid() => new(-1, ownsHandle: false);
    /// <summary>Fresh read-only open file description of an already open file: independent offset, close-on-exec.</summary>
    internal static SafeFileHandle ReopenReadOnly(SafeFileHandle handle, out int error)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var fd = openat(AtFdCwd, "/proc/self/fd/" + (int)handle.DangerousGetHandle(), O_RDONLY | O_CLOEXEC | O_NONBLOCK, 0);
            error = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
            return fd < 0 ? Invalid() : new SafeFileHandle(fd, ownsHandle: true);
        }
        finally { if (added) handle.DangerousRelease(); }
    }
    internal static bool TryLock(SafeFileHandle handle, bool shared)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return flock((int)handle.DangerousGetHandle(), (shared ? 1 : 2) | 4) == 0; // LOCK_SH or LOCK_EX, with LOCK_NB
        }
        finally { if (added) handle.DangerousRelease(); }
    }
    internal static int Sync(SafeFileHandle handle)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return fsync((int)handle.DangerousGetHandle()) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        finally { if (added) handle.DangerousRelease(); }
    }
    internal static uint EffectiveUid() => geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out Statx status);
    // Variadic in C; on x86_64 the mode argument travels in the normal integer register.
    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int operation);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc")] private static extern uint geteuid();
}

/// <summary>The exclusive create found an existing name: the only collision the store may treat as an existing attempt.</summary>
internal sealed class StorageCollisionException() : IOException("Storage name already exists.");
