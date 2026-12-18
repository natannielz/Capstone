using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using static UnitToko.Platform.Storage.LinuxNative;

namespace UnitToko.Platform.Storage;

/// <summary>Trusts only uid 0 and the service account; no repair, any deviation makes storage unavailable.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxPrivateStorageRoot : IPrivateStorageRoot
{
    private const int PrivateDirectory = 0b111_000_000, PrivateFile = 0b110_000_000, GroupOrOtherWrite = 0b000_010_010;
    private readonly uint serviceUid = EffectiveUid();
    /// <summary>Test seam between the exclusive create and its lock; async-local so it never leaks across callers.</summary>
    internal static readonly AsyncLocal<Action<string>?> AfterExclusiveCreate = new();
    public string Path { get; }
    internal LinuxPrivateStorageRoot(string path, IReadOnlyCollection<string> trustedOperatorSids)
    {
        ArgumentNullException.ThrowIfNull(trustedOperatorSids);
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains('\0') || path[1..].Split('/').Any(segment => segment is "" or "." or ".."))
            throw new StorageUnavailableException("storage_root_invalid");
        if (trustedOperatorSids.Count != 0) throw new StorageUnavailableException("storage_operator_unsupported");
        Path = path;
        Validate();
    }

    public void Validate()
    {
        if (Lstat(Path, StatxMountId, out var root) is var error && error != 0)
            throw new StorageUnavailableException(error is ENOENT or ENOTDIR ? "storage_namespace_unsafe" : "storage_namespace_unavailable");
        if ((root.Mask & StatxMountId) == 0 || FilesystemType(root.MountId) is not ("ext4" or "xfs"))
            throw new StorageUnavailableException("storage_filesystem_unsupported");
        var segments = Path.Split('/');
        for (var depth = 1; depth <= segments.Length; depth++)
        {
            var component = depth == 1 ? "/" : string.Join('/', segments[..depth]);
            if (Lstat(component, 0, out var status) is var componentError && componentError != 0)
                throw new StorageUnavailableException(componentError is ENOENT or ENOTDIR ? "storage_namespace_unsafe" : "storage_namespace_unavailable");
            if (status.Type != S_IFDIR) throw new StorageUnavailableException("storage_namespace_unsafe");
            if ((status.Uid != 0 && status.Uid != serviceUid) || (status.Permissions & GroupOrOtherWrite) != 0)
                throw new StorageUnavailableException("storage_acl_unsafe");
        }
        if (root.Uid != serviceUid || root.Permissions != PrivateDirectory) throw new StorageUnavailableException("storage_acl_unsafe");
    }

    public bool ValidateLeaf(string path)
    {
        if (!string.Equals(System.IO.Path.GetDirectoryName(path), Path, StringComparison.Ordinal))
            throw new StorageUnavailableException("storage_namespace_unsafe");
        var error = Lstat(path, 0, out var status);
        if (error == ENOENT) return false;
        if (error != 0) throw new StorageUnavailableException("storage_namespace_unavailable");
        if (status.Type != S_IFREG) throw new StorageUnavailableException("storage_namespace_unsafe");
        return true;
    }

    public void ValidateFile(FileStream file)
    {
        if (Fstat(file.SafeFileHandle, out var status) != 0) throw new StorageUnavailableException("storage_namespace_unavailable");
        if (status.Type != S_IFREG || status.Links != 1) throw new StorageUnavailableException("storage_namespace_unsafe");
        if (status.Uid != serviceUid || status.Permissions != PrivateFile) throw new StorageUnavailableException("storage_acl_unsafe");
    }

    public FileStream Open(string path, FileMode mode, FileAccess access, bool shareRead, int bufferBytes, CancellationToken deadline)
    {
        var flags = O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | access switch
        {
            FileAccess.Read => O_RDONLY, FileAccess.Write => O_WRONLY, _ => O_RDWR
        };
        if (mode == FileMode.CreateNew) flags |= O_CREAT | O_EXCL;
        else if (mode != FileMode.Open) throw new ArgumentOutOfRangeException(nameof(mode));
        var handle = OpenNoLinks(path, flags, mode == FileMode.CreateNew ? (uint)PrivateFile : 0, out var error);
        try
        {
            if (handle.IsInvalid) throw error switch
            {
                EEXIST => new StorageCollisionException(),
                ENOENT => new FileNotFoundException("Storage file is absent."),
                ELOOP or ENOTDIR => new StorageUnavailableException("storage_namespace_unsafe"),
                EACCES or EPERM => new UnauthorizedAccessException("Storage file access denied."),
                _ => new IOException("Storage open failed: errno " + error)
            };
            // Advisory only: the 0700 root keeps out everyone except root and the service account.
            if (mode == FileMode.CreateNew)
            {
                AfterExclusiveCreate.Value?.Invoke(path);
                // Create and lock are two steps: another publisher may lock the new empty file first. Giving up would strand an
                // empty name that can never be overwritten, so the creator waits until the operation deadline instead.
                while (!TryLock(handle, shareRead))
                {
                    deadline.ThrowIfCancellationRequested();
                    deadline.WaitHandle.WaitOne(5);
                }
            }
            else if (!TryLock(handle, shareRead)) throw new IOException("Storage file is in use.");
            return new FileStream(handle, access, bufferBytes);
        }
        catch { handle.Dispose(); throw; }
    }

    public bool IsCollision(IOException exception) => exception is StorageCollisionException;

    public void FlushDirectory()
    {
        using SafeFileHandle directory = OpenNoLinks(Path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0, out var error);
        if (directory.IsInvalid) throw new IOException("Storage directory open failed: errno " + error);
        if (Sync(directory) is var syncError && syncError != 0) throw new IOException("Storage directory sync failed: errno " + syncError);
    }

    private static string? FilesystemType(ulong mountId)
    {
        foreach (var line in File.ReadLines("/proc/self/mountinfo"))
        {
            var separator = line.IndexOf(" - ", StringComparison.Ordinal);
            var id = line.AsSpan(0, Math.Max(0, line.IndexOf(' ')));
            if (separator >= 0 && ulong.TryParse(id, out var lineId) && lineId == mountId) return line[(separator + 3)..].Split(' ')[0];
        }
        return null;
    }
}
