using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using UnitToko.Platform.Storage;

namespace UnitToko.Tests.Documents;

[SupportedOSPlatform("linux")]
public sealed class LinuxPrivateEvidenceStorageTests
{
    private const string StoreId = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string StageKey = "2222222222222222222222222222222222222222222222222222222222222222";
    private const string Generation = "3333333333333333333333333333333333333333333333333333333333333333";
    private const string AbcHash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private static StorageAttempt Attempt() => new(StoreId, 1, 2, 1, StageKey, Generation);
    private static ExpectedPublication Expected() => new(Attempt(), 1, new StorageContent(3, AbcHash));
    private static StorageIoBudget Budget(long bytes = 100) => new(bytes, TimeSpan.FromSeconds(10), 128);

    [LinuxStorageFact]
    public async Task Complete_stage_publish_and_exact_read_preserve_original_bytes()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        using var input = new MemoryStream("abc"u8.ToArray());
        var staged = Assert.IsType<StageOutcome.Sealed>(await store.StageAsync(Attempt(), input, Budget(), default));
        Assert.Equal(AbcHash, staged.Stage.Content.Sha256);
        Assert.Equal(InspectionState.Matching, (await store.InspectStageAsync(Expected(), Budget(), default)).State);
        Assert.Equal(PublishState.Published, (await store.PublishAsync(Expected(), Budget(), default)).State);
        Assert.Equal(InspectionState.Matching, (await store.InspectOriginalAsync(Expected(), Budget(), default)).State);
        var opened = Assert.IsType<OpenOutcome.Opened>(await store.OpenVerifiedAsync(Expected(), Budget(), default));
        await using (opened.Handle)
        {
            Assert.False(opened.Handle.Stream.CanWrite);
            using var output = new MemoryStream();
            await opened.Handle.Stream.CopyToAsync(output);
            Assert.Equal("abc"u8.ToArray(), output.ToArray());
        }
        foreach (var file in new[] { root.Part, root.Ready, root.Original })
            Assert.Equal(PrivateFile, File.GetUnixFileMode(file));
        Assert.Equal(PublishState.ExistingIdentical, (await store.PublishAsync(Expected(), Budget(), default)).State);
        Assert.Equal("abc", File.ReadAllText(root.Original));
    }

    [LinuxStorageFact]
    public async Task Repeated_stage_does_not_consume_replacement_source()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        Assert.IsType<StageOutcome.Sealed>(await store.StageAsync(Attempt(), new MemoryStream("abc"u8.ToArray()), Budget(), default));
        using var replacement = new TrackingSource("xyz"u8.ToArray());
        Assert.IsType<StageOutcome.ExistingAttempt>(await store.StageAsync(Attempt(), replacement, Budget(), default));
        Assert.Equal(0, replacement.Reads);
        Assert.Equal("abc", File.ReadAllText(root.Part));
        Assert.Equal("abc", File.ReadAllText(root.Ready));
    }

    [LinuxStorageFact]
    public async Task Corrupted_sealed_stage_cannot_publish()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        Assert.IsType<StageOutcome.Sealed>(await store.StageAsync(Attempt(), new MemoryStream("abc"u8.ToArray()), Budget(), default));
        File.WriteAllText(root.Ready, "xyz");
        Assert.Equal(PublishState.Conflict, (await store.PublishAsync(Expected(), Budget(), default)).State);
        Assert.False(File.Exists(root.Original));
        Assert.Equal("xyz", File.ReadAllText(root.Ready));
    }

    [LinuxStorageTheory]
    [InlineData("", 3)]
    [InlineData("abcd", 3)]
    public async Task Empty_or_oversized_source_never_seals(string input, long limit)
    {
        using var root = new LinuxRoot();
        var result = await root.Open().StageAsync(Attempt(), new MemoryStream(Encoding.UTF8.GetBytes(input)), Budget(limit), default);
        Assert.IsType<StageOutcome.Interrupted>(result);
        Assert.True(File.Exists(root.Part));
        Assert.True(new FileInfo(root.Part).Length <= limit);
        Assert.False(File.Exists(root.Ready));
    }

    [LinuxStorageFact]
    public async Task Deadline_cancels_cooperative_source_and_preserves_attempt()
    {
        using var root = new LinuxRoot();
        var budget = new StorageIoBudget(10, TimeSpan.FromMilliseconds(1000), 16);
        var result = Assert.IsType<StageOutcome.Interrupted>(await root.Open().StageAsync(Attempt(), new WaitingSource(), budget, default));
        Assert.Equal("storage_cancelled_or_deadline", result.Reason);
        Assert.True(File.Exists(root.Part));
        Assert.False(File.Exists(root.Ready));
    }

    [LinuxStorageFact]
    public async Task Native_capability_exposes_readonly_proc_path_and_detects_identity_change()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        Assert.IsType<StageOutcome.Sealed>(await store.StageAsync(Attempt(), new MemoryStream("abc"u8.ToArray()), Budget(), default));
        Assert.Equal(PublishState.Published, (await store.PublishAsync(Expected(), Budget(), default)).State);
        var opened = Assert.IsType<NativeOpenOutcome.Opened>(await store.OpenVerifiedForNativeValidationAsync(Expected(), Budget(), default));
        await using var capability = opened.Handle;
        Assert.Throws<InvalidDataException>(() => capability.AcquireInput(Expected(), 2));
        using (var lease = capability.AcquireInput(Expected(), 100))
        {
            Assert.Matches(@"^/proc/\d+/fd/\d+$", lease.ChildInputPath);
            Assert.Equal("abc", File.ReadAllText(lease.ChildInputPath!));
            lease.RequireUnchanged();
            using (var writer = new FileStream(root.Original, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) writer.WriteByte((byte)'d');
            var changed = Assert.Throws<StorageUnavailableException>(lease.RequireUnchanged);
            Assert.Equal("storage_native_identity_changed", changed.Message);
        }
    }

    [LinuxStorageFact]
    public void Symlinked_root_is_denied()
    {
        using var root = new LinuxRoot();
        var target = root.Directory("target");
        var link = System.IO.Path.Combine(root.Path, "link");
        Directory.CreateSymbolicLink(link, target);
        Assert.Equal("storage_namespace_unsafe", LinuxRoot.Activate(link).Reason);
    }

    [LinuxStorageFact]
    public void Symlinked_ancestor_is_denied()
    {
        using var root = new LinuxRoot();
        var real = root.Directory("real");
        LinuxRoot.CreateDirectory(System.IO.Path.Combine(real, "evidence"), PrivateDirectory);
        var alias = System.IO.Path.Combine(root.Path, "alias");
        Directory.CreateSymbolicLink(alias, real);
        Assert.NotNull(LinuxRoot.Activate(System.IO.Path.Combine(real, "evidence")).Store);
        Assert.Equal("storage_namespace_unsafe", LinuxRoot.Activate(System.IO.Path.Combine(alias, "evidence")).Reason);
    }

    [LinuxStorageFact]
    public async Task Symlinked_leaf_is_rejected_without_following_target()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        var target = System.IO.Path.Combine(root.Path, "target");
        LinuxRoot.WritePrivate(target, "abc");
        File.CreateSymbolicLink(root.Original, target);
        var inspection = await store.InspectOriginalAsync(Expected(), Budget(), default);
        Assert.Equal(InspectionState.Unavailable, inspection.State);
        Assert.Equal("storage_namespace_unsafe", inspection.Reason);
        var rejected = Assert.IsType<OpenOutcome.Rejected>(await store.OpenVerifiedAsync(Expected(), Budget(), default));
        Assert.Equal("storage_namespace_unsafe", rejected.Inspection.Reason);
    }

    [LinuxStorageFact]
    public async Task Hard_linked_leaf_is_rejected()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        LinuxRoot.WritePrivate(root.Original, "abc");
        Assert.Equal(0, link(root.Original, System.IO.Path.Combine(root.Path, "second-name")));
        var inspection = await store.InspectOriginalAsync(Expected(), Budget(), default);
        Assert.Equal(InspectionState.Unavailable, inspection.State);
        Assert.Equal("storage_namespace_unsafe", inspection.Reason);
    }

    [LinuxStorageFact]
    public void Root_readable_by_group_is_denied()
    {
        using var root = new LinuxRoot();
        File.SetUnixFileMode(root.Path, PrivateDirectory | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        Assert.Equal("storage_acl_unsafe", LinuxRoot.Activate(root.Path).Reason);
    }

    [LinuxStorageFact]
    public async Task World_readable_file_is_rejected()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        LinuxRoot.WritePrivate(root.Original, "abc");
        File.SetUnixFileMode(root.Original, PrivateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var inspection = await store.InspectOriginalAsync(Expected(), Budget(), default);
        Assert.Equal(InspectionState.Unavailable, inspection.State);
        Assert.Equal("storage_acl_unsafe", inspection.Reason);
    }

    [LinuxStorageFact]
    public void World_writable_ancestor_is_denied()
    {
        using var root = new LinuxRoot();
        var open = root.Directory("open");
        File.SetUnixFileMode(open, (UnixFileMode)0b111_111_111);
        LinuxRoot.CreateDirectory(System.IO.Path.Combine(open, "evidence"), PrivateDirectory);
        Assert.Equal("storage_acl_unsafe", LinuxRoot.Activate(System.IO.Path.Combine(open, "evidence")).Reason);
    }

    [LinuxStorageFact]
    public void Root_on_tmpfs_is_denied()
    {
        var path = "/dev/shm/unittoko-storage-test-" + Guid.NewGuid().ToString("N");
        LinuxRoot.CreateDirectory(path, PrivateDirectory);
        try { Assert.Equal("storage_filesystem_unsupported", LinuxRoot.Activate(path).Reason); }
        finally { Directory.Delete(path); }
    }

    [LinuxStorageTheory]
    [InlineData("relative/evidence")]
    [InlineData("/")]
    [InlineData("/var/./evidence")]
    [InlineData("/var/../evidence")]
    [InlineData("/var//evidence")]
    [InlineData("/var/evidence/")]
    public void Relative_or_noncanonical_root_is_denied(string path) =>
        Assert.Equal("storage_root_invalid", LinuxRoot.Activate(path).Reason);

    [LinuxStorageFact]
    public void Trusted_operator_list_is_unsupported_on_linux()
    {
        using var root = new LinuxRoot();
        var activation = LocalPrivateEvidenceStore.TryOpen(root.Path, StoreId, ["S-1-5-18"]);
        Assert.Null(activation.Store);
        Assert.Equal("storage_operator_unsupported", activation.Reason);
    }

    [LinuxStorageFact]
    public async Task Publish_waits_out_a_reader_that_locked_the_new_original_first()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        Assert.IsType<StageOutcome.Sealed>(await store.StageAsync(Attempt(), new MemoryStream("abc"u8.ToArray()), Budget(), default));
        Task? released = null;
        LinuxPrivateStorageRoot.AfterExclusiveCreate.Value = path =>
        {
            if (!path.EndsWith(".original", StringComparison.Ordinal) || released is not null) return;
            var reader = SharedLock(path);
            released = Task.Delay(300).ContinueWith(_ => reader.Dispose());
        };
        try
        {
            Assert.Equal(PublishState.Published, (await store.PublishAsync(Expected(), Budget(), default)).State);
        }
        finally { LinuxPrivateStorageRoot.AfterExclusiveCreate.Value = null; }
        Assert.NotNull(released);
        await released!;
        Assert.Equal("abc", File.ReadAllText(root.Original));
    }

    [LinuxStorageFact]
    public async Task Publish_fails_closed_when_a_reader_keeps_the_new_original_locked_past_the_deadline()
    {
        using var root = new LinuxRoot();
        var store = root.Open();
        Assert.IsType<StageOutcome.Sealed>(await store.StageAsync(Attempt(), new MemoryStream("abc"u8.ToArray()), Budget(), default));
        FileStream? reader = null;
        LinuxPrivateStorageRoot.AfterExclusiveCreate.Value = path =>
        {
            if (path.EndsWith(".original", StringComparison.Ordinal)) reader ??= SharedLock(path);
        };
        try
        {
            var outcome = await store.PublishAsync(Expected(), new StorageIoBudget(100, TimeSpan.FromSeconds(1), 128), default);
            Assert.NotEqual(PublishState.Published, outcome.State);
            Assert.NotEqual(PublishState.ExistingIdentical, outcome.State);
            Assert.Equal("storage_cancelled_or_deadline", outcome.Reason);
        }
        finally { LinuxPrivateStorageRoot.AfterExclusiveCreate.Value = null; reader?.Dispose(); }
        Assert.NotNull(reader);
        Assert.Equal(0, new FileInfo(root.Original).Length);
        Assert.Equal(PublishState.Incomplete, (await store.PublishAsync(Expected(), Budget(), default)).State);
    }

    private static FileStream SharedLock(string path)
    {
        var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (flock((int)reader.SafeFileHandle.DangerousGetHandle(), 1 | 4) != 0) { reader.Dispose(); throw new IOException("Test reader could not take LOCK_SH."); }
        return reader;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operation);

    [DllImport("libc", SetLastError = true)]
    private static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string created);

    private sealed class LinuxRoot : IDisposable
    {
        public string Path { get; }
        public string Part => System.IO.Path.Combine(Path, StageKey + ".part");
        public string Ready => System.IO.Path.Combine(Path, StageKey + ".ready");
        public string Original => System.IO.Path.Combine(Path, Generation + ".original");

        public LinuxRoot()
        {
            var parent = Environment.GetEnvironmentVariable("UNITTOKO_EVIDENCE_TEST_PARENT");
            if (parent is null || !System.IO.Path.IsPathFullyQualified(parent) || !System.IO.Directory.Exists(parent))
                throw new InvalidOperationException("Evidence test parent must be an existing absolute directory.");
            Path = System.IO.Path.Combine(parent, ".storage-test-" + Guid.NewGuid().ToString("N"));
            CreateDirectory(Path, PrivateDirectory);
        }
        public string Directory(string name)
        {
            var path = System.IO.Path.Combine(Path, name);
            CreateDirectory(path, PrivateDirectory);
            return path;
        }
        public static void CreateDirectory(string path, UnixFileMode mode)
        {
            System.IO.Directory.CreateDirectory(path, mode);
            File.SetUnixFileMode(path, mode); // Exact mode regardless of umask.
        }
        public static void WritePrivate(string path, string text)
        {
            File.WriteAllText(path, text);
            File.SetUnixFileMode(path, PrivateFile);
        }
        public static StoreActivation Activate(string path) => LocalPrivateEvidenceStore.TryOpen(path, StoreId, []);
        public IPrivateEvidenceStore Open()
        {
            var activation = Activate(Path);
            Assert.True(activation.Store is not null, activation.Reason);
            return activation.Store!;
        }
        public void Dispose()
        {
            // Restore traversal on directories a test opened up or locked down, then remove links without following them.
            foreach (var directory in System.IO.Directory.EnumerateDirectories(Path, "*", SearchOption.AllDirectories))
                if (new DirectoryInfo(directory).LinkTarget is null) File.SetUnixFileMode(directory, PrivateDirectory);
            File.SetUnixFileMode(Path, PrivateDirectory);
            System.IO.Directory.Delete(Path, true);
        }
    }

    private sealed class TrackingSource(byte[] bytes) : Stream
    {
        private int position;
        public int Reads { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            var count = Math.Min(buffer.Length, bytes.Length - position);
            bytes.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return ValueTask.FromResult(count);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class WaitingSource : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
public sealed class LinuxStorageFactAttribute : FactAttribute
{
    public LinuxStorageFactAttribute() { if (!OperatingSystem.IsLinux()) Skip = "Requires real Linux ownership, mode and mount behavior."; }
}
public sealed class LinuxStorageTheoryAttribute : TheoryAttribute
{
    public LinuxStorageTheoryAttribute() { if (!OperatingSystem.IsLinux()) Skip = "Requires real Linux ownership, mode and mount behavior."; }
}
