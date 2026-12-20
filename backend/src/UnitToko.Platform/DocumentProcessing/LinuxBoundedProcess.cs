using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using UnitToko.Platform.Storage;
using static UnitToko.Platform.DocumentProcessing.BoundedProcess;

namespace UnitToko.Platform.DocumentProcessing;

/// <summary>
/// Linux counterpart of <see cref="WindowsBoundedProcess"/>: the pinned launcher joins a fresh cgroup v2 group, then sets
/// RLIMIT_CPU, no_new_privs, Landlock and seccomp before it executes the helper. No delegated cgroup means no helper run.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxBoundedProcess
{
    private const string CgroupRoot = "/sys/fs/cgroup";
    private const int HelperPids = 64, MaximumPinBytes = 64 * 1024 * 1024;
    private static readonly object SweepLock = new();
    private static bool swept;

    internal static async Task<BoundedProcessResult> RunAsync(LinuxConfinementOptions? confinement, string executable, IReadOnlyList<string> args, long memoryBytes,
        TimeSpan timeout, Stream input, long maximumInputBytes, CancellationToken ct, int maximumOutputBytes = 4096, string? cgroupParent = null)
    {
        if (maximumOutputBytes is < 1 or > 131072) throw new ArgumentOutOfRangeException(nameof(maximumOutputBytes));
        return await RunConfinedAsync(confinement, cgroupParent, executable, args, memoryBytes, timeout, null, input, maximumInputBytes, null, ct, maximumOutputBytes);
    }

    internal static async Task<BoundedProcessResult> RunAsync(LinuxConfinementOptions? confinement, string executable, IReadOnlyList<string> args, long memoryBytes,
        TimeSpan timeout, VerifiedNativeOriginalHandle input, ExpectedPublication expected, long maximumInputBytes, CancellationToken ct, int maximumOutputBytes = 4096,
        string? cgroupParent = null)
    {
        ct.ThrowIfCancellationRequested();
        if (maximumOutputBytes is < 1 or > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumOutputBytes));
        if (memoryBytes <= 0 || timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentException("Native validation requires explicit finite process budgets.");
        if (input is null || expected is null) return new("invalid_media");
        VerifiedNativeOriginalHandle.NativeInputLease lease;
        try { lease = input.AcquireInput(expected, maximumInputBytes); }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidDataException) { return new("invalid_media"); }
        catch (StorageUnavailableException) { return new("decoder_error"); }
        // The lease keeps the reopened descriptor behind ChildInputPath alive until the whole group is gone.
        using (lease)
        {
            if (lease.ChildInputPath is null) return new("decoder_error");
            var result = await RunConfinedAsync(confinement, cgroupParent, executable, args, memoryBytes, timeout, lease.ChildInputPath, null, 0, lease.RequireUnchanged, ct, maximumOutputBytes);
            // These are the complete original's verified facts. Successful media decoding remains the decoder owner's responsibility.
            return result.Status == "exited" ? result with { InputLength = lease.Content.Length, InputSha256 = lease.Content.Sha256 } : result;
        }
    }

    /// <summary>The directory above this process's own cgroup, where helper groups are created; null when it cannot be derived.</summary>
    internal static string? DelegatedParent()
    {
        foreach (var line in File.ReadLines("/proc/self/cgroup"))
        {
            if (!line.StartsWith("0::/", StringComparison.Ordinal)) continue;
            var own = line[3..];
            var cut = own.LastIndexOf('/');
            return cut > 0 ? CgroupRoot + own[..cut] : null;
        }
        return null;
    }

    private static async Task<BoundedProcessResult> RunConfinedAsync(LinuxConfinementOptions? confinement, string? cgroupParent, string executable, IReadOnlyList<string> args,
        long memoryBytes, TimeSpan timeout, string? stdinPath, Stream? input, long maximumInputBytes, Action? requireUnchanged, CancellationToken ct, int maximumOutputBytes)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(timeout);
        string? group = null; Process? process = null;
        Task<(long Length, string Hash)>? writer = null; Task<string>? stdout = null, stderr = null; Task? exit = null;
        try
        {
            if (confinement is null || RuntimeInformation.ProcessArchitecture != Architecture.X64 || (stdinPath is null) == (input is null)) return new("decoder_error");
            VerifyPins(confinement);
            group = CreateGroup(cgroupParent ?? DelegatedParent() ?? throw new IOException("No cgroup parent."), memoryBytes);
            var start = new ProcessStartInfo(confinement.DotnetExecutable)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            foreach (var argument in new[] { confinement.LauncherPath, group, CpuSeconds(timeout), stdinPath ?? "-", executable }.Concat(args)) start.ArgumentList.Add(argument);
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(confinement.DotnetExecutable)!;
            start.Environment["DOTNET_EnableDiagnostics"] = "0";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            start.Environment["OMP_THREAD_LIMIT"] = "1";
            start.Environment["LC_ALL"] = "C.UTF-8";
            requireUnchanged?.Invoke(); deadline.Token.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new IOException("Launcher did not start.");
            stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, maximumOutputBytes, deadline.Token);
            stderr = ReadBoundedAsync(process.StandardError.BaseStream, 4096, deadline.Token);
            writer = input is null ? Closed(process.StandardInput.BaseStream) : SendAsync(process.StandardInput.BaseStream, input, maximumInputBytes, deadline.Token);
            exit = process.WaitForExitAsync(deadline.Token);
            // Observe any fault immediately: waiting for all of them can leave a flooding child blocked on its pipe.
            var pending = new List<Task> { writer, stdout, stderr, exit };
            while (pending.Count != 0)
            {
                var completed = await Task.WhenAny(pending).WaitAsync(deadline.Token);
                await completed; pending.Remove(completed);
            }
            requireUnchanged?.Invoke(); deadline.Token.ThrowIfCancellationRequested();
            var sent = await writer;
            return new("exited", process.ExitCode, await stdout, await stderr, sent.Length, sent.Hash, Peak(group));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("decode_timeout"); }
        catch (InputLimitException) { return new("invalid_media"); }
        catch (OperationCanceledException) { throw; }
        catch { return new("decoder_error"); }
        finally
        {
            // Kill first so pipe readers and writers cannot keep an escaped child alive after a fault.
            if (group is not null) Kill(group);
            deadline.Cancel();
            if (process is not null)
            {
                // Covers a launcher that has not joined the group yet; after that the pid is the helper itself.
                try { process.Kill(); } catch { }
                await process.WaitForExitAsync(CancellationToken.None);
                if (stdout is not null && stderr is not null && exit is not null && writer is not null)
                    try { await Task.WhenAll(writer, stdout, stderr, exit).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                process.Dispose();
            }
            if (group is not null) await RemoveAsync(group);
        }
    }

    private static Task<(long Length, string Hash)> Closed(Stream pipe) { pipe.Dispose(); return Task.FromResult((0L, "")); }
    private static string CpuSeconds(TimeSpan timeout) => Math.Max(1, (long)Math.Ceiling(timeout.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    // shortcut: hashes are checked before the run, not held across exec; safe only while the asset directories stay root-owned (Task 4).
    private static void VerifyPins(LinuxConfinementOptions confinement)
    {
        var files = confinement.Files ?? throw new InvalidDataException();
        if (!files.Any(pin => pin.Path == confinement.LauncherPath) || !files.Any(pin => pin.Path == confinement.DotnetExecutable)) throw new InvalidDataException();
        foreach (var pin in files)
        {
            if (pin is null || !Path.IsPathFullyQualified(pin.Path) || pin.Sha256 is not { Length: 64 } || pin.Sha256.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
                throw new InvalidDataException();
            using var file = new FileStream(pin.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaximumPinBytes || Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant() != pin.Sha256) throw new InvalidDataException();
        }
    }

    private static string CreateGroup(string parent, long memoryBytes)
    {
        // Delegated means the directory is ours: a root-owned tree (no Delegate=) must never be worked around.
        // Root could undo Landlock and seccomp from inside the helper, so a root service never runs one.
        if (LinuxNative.EffectiveUid() == 0) throw new IOException("Helpers never run as root.");
        if (LinuxNative.Lstat(parent, 0, out var status) != 0 || status.Type != LinuxNative.S_IFDIR || status.Uid != LinuxNative.EffectiveUid())
            throw new IOException("Cgroup parent is not delegated.");
        // Before this process creates its first group, so no group of ours can be mid-setup.
        lock (SweepLock) { if (!swept) { swept = true; RemoveLeftoverGroups(parent); } }
        var control = Path.Combine(parent, "cgroup.subtree_control");
        var enabled = File.ReadAllText(control).Split(new[] { ' ', '\n' },StringSplitOptions.RemoveEmptyEntries);
        if (!enabled.Contains("memory") || !enabled.Contains("pids")) Write(control, "+memory +pids");
        var group = Path.Combine(parent, "helper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(group);
        try
        {
            Write(Path.Combine(group, "memory.max"), memoryBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Write(Path.Combine(group, "memory.swap.max"), "0");
            Write(Path.Combine(group, "pids.max"), HelperPids.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return group;
        }
        catch { Directory.Delete(group); throw; }
    }

    private static void Write(string path, string value)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
        file.Write(System.Text.Encoding.ASCII.GetBytes(value));
    }

    private static long? Peak(string group)
    {
        try { return long.Parse(File.ReadAllText(Path.Combine(group, "memory.peak")).Trim(), System.Globalization.CultureInfo.InvariantCulture); }
        catch { return null; }
    }

    private static void Kill(string group) { try { Write(Path.Combine(group, "cgroup.kill"), "1"); } catch { } }

    /// <summary>Empty helper groups left by a crashed earlier process; rmdir only, so a group that still holds a process stays.</summary>
    internal static void RemoveLeftoverGroups(string parent)
    {
        foreach (var leftover in Directory.EnumerateDirectories(parent, "helper-*"))
            try { Directory.Delete(leftover); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static async Task RemoveAsync(string group)
    {
        // rmdir succeeds only once the group is empty; a killed process leaves it within milliseconds.
        for (var attempt = 0; attempt < 500; attempt++)
        {
            try { Directory.Delete(group); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) { Kill(group); await Task.Delay(10); }
        }
        // The group name is a random id, nothing private; the next process start removes it once it is empty.
        Console.Error.WriteLine("helper_cgroup_not_removed " + Path.GetFileName(group));
    }
}
