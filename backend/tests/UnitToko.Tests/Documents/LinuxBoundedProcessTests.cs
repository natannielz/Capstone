using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using UnitToko.Platform.DocumentProcessing;
using UnitToko.Platform.Storage;

namespace UnitToko.Tests.Documents;

[SupportedOSPlatform("linux")]
public sealed class LinuxBoundedProcessTests
{
    private const long Memory = 256L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static string Python => Environment.GetEnvironmentVariable("UNITTOKO_OCR_PYTHON")!;

    [LinuxConfinementFact]
    public async Task Echo_returns_output_and_the_sent_input_facts()
    {
        var result = await Run("import sys; sys.stdout.buffer.write(sys.stdin.buffer.read())", "hello"u8.ToArray());
        Assert.Equal("exited", result.Status);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.Error}");
        Assert.Equal("hello", result.Output);
        Assert.Equal(5, result.InputLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData("hello"u8)).ToLowerInvariant(), result.InputSha256);
        Assert.True(result.PeakJobMemoryBytes > 0);
    }

    [LinuxConfinementFact]
    public async Task Input_over_the_limit_is_invalid_media() =>
        Assert.Equal("invalid_media", (await Run("import sys; sys.stdin.buffer.read()", new byte[2000], maximumInput: 1000)).Status);

    [LinuxConfinementFact]
    public async Task Output_over_the_envelope_is_a_decoder_error() =>
        Assert.Equal("decoder_error", (await Run("import sys; sys.stdout.write('x' * 5000)", [], maximumOutput: 4096)).Status);

    [LinuxConfinementFact]
    public async Task Cpu_limit_equals_the_timeout_and_a_busy_loop_does_not_succeed()
    {
        var limit = await Run("import resource; print(resource.getrlimit(resource.RLIMIT_CPU))", [], timeout: TimeSpan.FromSeconds(3));
        Assert.Equal("(3, 3)", limit.Output.Trim());
        var watch = Stopwatch.StartNew();
        var busy = await Run("while True: pass", [], timeout: TimeSpan.FromSeconds(1));
        Assert.False(busy.Status == "exited" && busy.ExitCode == 0);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }

    [LinuxConfinementFact]
    public async Task Allocating_twice_the_memory_limit_fails_and_the_group_is_removed()
    {
        var result = await Run("b = b'x' * (512 * 1024 * 1024); print(len(b))", []);
        Assert.False(result.Status == "exited" && result.ExitCode == 0, result.Output);
        Assert.Empty(HelperGroups());
    }

    [LinuxConfinementFact]
    public async Task Fork_is_denied() =>
        Assert.Equal("denied", (await Run(Guarded("import os; os.fork()"), [])).Output.Trim());

    [LinuxConfinementFact]
    public async Task Inet_socket_is_denied() =>
        Assert.Equal("denied", (await Run(Guarded("import socket; socket.socket(socket.AF_INET, socket.SOCK_STREAM)"), [])).Output.Trim());

    [LinuxConfinementFact]
    public async Task Unix_socket_is_allowed() =>
        Assert.Equal("allowed", (await Run(Guarded("import socket; socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)"), [])).Output.Trim());

    [LinuxConfinementFact]
    public async Task Signals_and_process_handles_reach_only_the_helper_itself()
    {
        Assert.Equal("denied", (await Run(Guarded("os.kill(os.getppid(), 0)"), [])).Output.Trim());
        Assert.Equal("denied", (await Run(Guarded("os.kill(-1, 0)"), [])).Output.Trim());
        Assert.Equal("denied", (await Run(Guarded("os.kill(0, 0)"), [])).Output.Trim());
        Assert.Equal("denied", (await Run(Guarded("os.pidfd_open(os.getppid())"), [])).Output.Trim());
        // A /proc/<pid> directory descriptor is also a pidfd for pidfd_send_signal.
        Assert.Equal("denied", (await Run(Guarded("import signal; signal.pidfd_send_signal(os.open(f'/proc/{os.getppid()}', os.O_RDONLY | os.O_DIRECTORY), 0)"), [])).Output.Trim());
        Assert.Equal("allowed", (await Run(Guarded("os.kill(os.getpid(), 0)"), [])).Output.Trim());
        Assert.Equal("allowed", (await Run(Guarded("import signal; signal.signal(signal.SIGUSR1, lambda *_: None); signal.raise_signal(signal.SIGUSR1)"), [])).Output.Trim());
    }

    [LinuxConfinementFact]
    public async Task Helper_is_the_first_choice_of_the_oom_killer() =>
        Assert.Equal("1000", (await Run("print(open('/proc/self/oom_score_adj').read().strip())", [])).Output.Trim());

    [LinuxConfinementFact]
    public void Leftover_sweep_removes_only_empty_helper_groups()
    {
        var parent = Directory.CreateDirectory(Path.Combine(LinuxBoundedProcess.DelegatedParent()!, "sweep-" + Guid.NewGuid().ToString("N"))).FullName;
        var empty = Directory.CreateDirectory(Path.Combine(parent, "helper-empty")).FullName;
        var busy = Directory.CreateDirectory(Path.Combine(parent, "helper-busy")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(parent, "other")).FullName;
        using var sleeper = Process.Start("sleep", "60");
        try
        {
            using (var procs = new FileStream(Path.Combine(busy, "cgroup.procs"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0))
                procs.Write(Encoding.ASCII.GetBytes(sleeper.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            LinuxBoundedProcess.RemoveLeftoverGroups(parent);
            Assert.False(Directory.Exists(empty));
            Assert.True(Directory.Exists(busy));
            Assert.True(Directory.Exists(other));
        }
        finally
        {
            sleeper.Kill(); sleeper.WaitForExit();
            foreach (var group in new[] { busy, other, empty, parent })
                for (var attempt = 0; Directory.Exists(group) && attempt < 100; attempt++)
                    try { Directory.Delete(group); } catch (IOException) { Thread.Sleep(10); }
        }
    }

    [LinuxConfinementFact]
    public async Task Sleeping_past_the_wall_deadline_times_out_and_the_group_is_removed()
    {
        var watch = Stopwatch.StartNew();
        Assert.Equal("decode_timeout", (await Run("import time; time.sleep(30)", [], timeout: TimeSpan.FromSeconds(2))).Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Empty(HelperGroups());
    }

    [LinuxConfinementFact]
    public async Task Verified_handle_child_reads_and_seeks_the_full_original()
    {
        using var evidence = await Evidence.CreateAsync();
        var result = await evidence.RunAsync("import sys, os, hashlib\na = sys.stdin.buffer.read()\nos.lseek(0, 0, 0)\nb = os.read(0, 1 << 20)\n" +
            "print(len(a), hashlib.sha256(a).hexdigest(), a == b)");
        Assert.Equal("exited", result.Status);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.Error}");
        Assert.Equal($"{Evidence.Bytes.Length} {Evidence.Sha256} True", result.Output.Trim());
        Assert.Equal(Evidence.Bytes.Length, result.InputLength);
        Assert.Equal(Evidence.Sha256, result.InputSha256);
    }

    [LinuxConfinementFact]
    public async Task Parent_outside_a_delegated_cgroup_never_runs_the_helper()
    {
        var undelegated = Path.GetDirectoryName(LinuxBoundedProcess.DelegatedParent()!)!;
        var result = await Run("print('ran')", [], cgroupParent: undelegated);
        Assert.Equal("decoder_error", result.Status);
        Assert.Equal("", result.Output);
    }

    [LinuxConfinementFact]
    public async Task Tampered_launcher_hash_never_runs_the_helper()
    {
        var confinement = Confinement();
        var tampered = confinement with { Files = confinement.Files.Select(pin => pin.Path == confinement.LauncherPath ? pin with { Sha256 = Flip(pin.Sha256) } : pin).ToArray() };
        var result = await Run("print('ran')", [], confinement: tampered);
        Assert.Equal("decoder_error", result.Status);
        Assert.Equal("", result.Output);
    }

    [LinuxConfinementFact]
    public async Task Child_cannot_create_a_file_in_a_directory_it_owns()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Parent(), "confine-" + Guid.NewGuid().ToString("N")));
        try
        {
            var target = Path.Combine(directory.FullName, "created");
            Assert.Equal("denied", (await Run(Guarded($"open({Literal(target)}, 'w')"), [])).Output.Trim());
            Assert.False(File.Exists(target));
        }
        finally { directory.Delete(true); }
    }

    [LinuxConfinementFact]
    public async Task Child_cannot_open_an_existing_own_file_for_writing()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Parent(), "confine-" + Guid.NewGuid().ToString("N")));
        try
        {
            var target = Path.Combine(directory.FullName, "kept");
            File.WriteAllText(target, "keep");
            Assert.Equal("denied", (await Run(Guarded($"open({Literal(target)}, 'r+')"), [])).Output.Trim());
            Assert.Equal("denied", (await Run(Guarded($"open({Literal(target)}, 'a')"), [])).Output.Trim());
            Assert.Equal("denied", (await Run(Guarded($"os.truncate({Literal(target)}, 0)"), [])).Output.Trim());
            Assert.Equal("keep", File.ReadAllText(target));
        }
        finally { directory.Delete(true); }
    }

    [LinuxConfinementFact]
    public async Task Child_cannot_reopen_its_verified_stdin_for_writing()
    {
        using var evidence = await Evidence.CreateAsync();
        var result = await evidence.RunAsync(Guarded("open('/proc/self/fd/0', 'r+b')"));
        Assert.Equal("denied", result.Output.Trim());
        Assert.Equal(Evidence.Bytes, File.ReadAllBytes(evidence.OriginalPath));
    }

    [LinuxConfinementFact]
    public async Task Child_can_still_write_stdout_and_dev_null()
    {
        var result = await Run("import sys\nwith open('/dev/null', 'w') as sink: sink.write('x')\nsys.stdout.write('ok')", []);
        Assert.Equal("exited", result.Status);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.Error}");
        Assert.Equal("ok", result.Output);
    }

    private static async Task<BoundedProcessResult> Run(string script, byte[] input, long maximumInput = 1 << 20, int maximumOutput = 4096,
        TimeSpan? timeout = null, LinuxConfinementOptions? confinement = null, string? cgroupParent = null)
    {
        var result = await LinuxBoundedProcess.RunAsync(confinement ?? Confinement(), Python, ["-I", "-S", "-B", "-c", script], Memory, timeout ?? Timeout,
            new MemoryStream(input), maximumInput, default, maximumOutput, cgroupParent);
        Assert.Empty(HelperGroups());
        return result;
    }

    private static string Guarded(string statement) =>
        "import os\ntry:\n    " + statement + "\n    print('allowed')\nexcept PermissionError:\n    print('denied')";

    private static string Literal(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
    private static string Flip(string hash) => (hash[0] == '0' ? '1' : '0') + hash[1..];
    private static string Parent() => Environment.GetEnvironmentVariable("UNITTOKO_EVIDENCE_TEST_PARENT")!;
    private static string[] HelperGroups() => Directory.GetDirectories(LinuxBoundedProcess.DelegatedParent()!, "helper-*");

    internal static LinuxConfinementOptions Confinement()
    {
        var dotnet = Environment.GetEnvironmentVariable("UNITTOKO_CONFINE_DOTNET")!;
        var launcher = Environment.GetEnvironmentVariable("UNITTOKO_CONFINE_LAUNCHER")!;
        var files = new[] { dotnet, launcher, Path.ChangeExtension(launcher, ".runtimeconfig.json"), Path.ChangeExtension(launcher, ".deps.json") };
        return new(dotnet, launcher, files.Select(path => new OcrFilePin(path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant())).ToArray());
    }

    private sealed class Evidence : IDisposable
    {
        private const string StoreId = "1111111111111111111111111111111111111111111111111111111111111111";
        internal static readonly byte[] Bytes = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("evidence-bytes-", 400)));
        internal static readonly string Sha256 = Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant();
        private static readonly StorageAttempt Attempt = new(StoreId, 1, 2, 1, new string('2', 64), new string('3', 64));
        private static readonly ExpectedPublication Expected = new(Attempt, 1, new StorageContent(Bytes.Length, Sha256));
        private static readonly StorageIoBudget Budget = new(1 << 20, TimeSpan.FromSeconds(10), 4096);
        private readonly string root;
        private VerifiedNativeOriginalHandle? handle;
        internal string OriginalPath => Path.Combine(root, Attempt.Generation + ".original");
        private Evidence(string root) => this.root = root;

        internal static async Task<Evidence> CreateAsync()
        {
            var root = Path.Combine(Parent(), ".confine-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var evidence = new Evidence(root);
            var activation = LocalPrivateEvidenceStore.TryOpen(root, StoreId, []);
            Assert.True(activation.Store is not null, activation.Reason);
            Assert.IsType<StageOutcome.Sealed>(await activation.Store!.StageAsync(Attempt, new MemoryStream(Bytes), Budget, default));
            Assert.Equal(PublishState.Published, (await activation.Store.PublishAsync(Expected, Budget, default)).State);
            evidence.handle = Assert.IsType<NativeOpenOutcome.Opened>(await activation.Store.OpenVerifiedForNativeValidationAsync(Expected, Budget, default)).Handle;
            return evidence;
        }

        internal async Task<BoundedProcessResult> RunAsync(string script)
        {
            var result = await LinuxBoundedProcess.RunAsync(Confinement(), Python, ["-I", "-S", "-B", "-c", script], Memory, Timeout,
                handle!, Expected, 1 << 20, default, 4096);
            Assert.Empty(HelperGroups());
            return result;
        }

        public void Dispose()
        {
            handle?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(root, true);
        }
    }
}

public sealed class LinuxConfinementFactAttribute : FactAttribute
{
    public LinuxConfinementFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Requires Linux cgroup v2, Landlock and seccomp.";
        else if (Environment.GetEnvironmentVariable("UNITTOKO_CONFINE_DOTNET") is null || Environment.GetEnvironmentVariable("UNITTOKO_CONFINE_LAUNCHER") is null ||
            Environment.GetEnvironmentVariable("UNITTOKO_OCR_PYTHON") is null || Environment.GetEnvironmentVariable("UNITTOKO_EVIDENCE_TEST_PARENT") is null)
            Skip = "Requires UNITTOKO_CONFINE_DOTNET, UNITTOKO_CONFINE_LAUNCHER, UNITTOKO_OCR_PYTHON and UNITTOKO_EVIDENCE_TEST_PARENT.";
        else if (LinuxBoundedProcess.DelegatedParent() is null) Skip = "Requires a delegated cgroup v2 parent.";
    }
}
