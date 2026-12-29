using System.Runtime.InteropServices;
using System.Text;

namespace UnitToko.Confine;

/// <summary>x86_64 libc calls for the launcher steps that come before Landlock and seccomp.</summary>
internal static class Native
{
    private const string CgroupRoot = "/sys/fs/cgroup/";
    private const int ORdOnly = 0, OCloexec = 0x80000, RlimitCpu = 0, PrSetNoNewPrivs = 38;
    private const long CloseRangeSyscall = 436, CloseRangeCloexec = 4;

    [StructLayout(LayoutKind.Sequential)] private struct ResourceLimit { public ulong Current, Maximum; }

    internal static string?[] ParentEnvironment()
    {
        var variables = Encoding.UTF8.GetString(File.ReadAllBytes("/proc/self/environ")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return [.. variables, null];
    }

    internal static void JoinCgroup(string group)
    {
        if (!group.StartsWith(CgroupRoot, StringComparison.Ordinal) || group.Split('/').Any(segment => segment is "." or ".."))
            throw new InvalidOperationException();
        using (var procs = new FileStream(Path.Combine(group, "cgroup.procs"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0))
            procs.Write("0"u8);
        // Proof, not trust: the kernel must now report the requested group as ours.
        if (!File.ReadLines("/proc/self/cgroup").Contains("0::/" + group[CgroupRoot.Length..])) throw new InvalidOperationException();
    }

    internal static void ReplaceStdin(string path)
    {
        var fd = open(path, ORdOnly | OCloexec);
        if (fd < 0) throw new InvalidOperationException();
        try { if (dup2(fd, 0) != 0) throw new InvalidOperationException(); } // dup2 clears close-on-exec on fd 0 only
        finally { close(fd); }
    }

    /// <summary>
    /// Marks every descriptor above 2 close-on-exec instead of closing it now: runtime threads still own some of them,
    /// and execve then drops them all at once.
    /// </summary>
    internal static void CloseAboveStderr()
    {
        if (syscall(CloseRangeSyscall, 3, uint.MaxValue, CloseRangeCloexec) != 0) throw new InvalidOperationException();
    }

    /// <summary>Soft equals hard, so the kernel sends SIGKILL rather than a catchable SIGXCPU.</summary>
    internal static void LimitCpu(ulong seconds)
    {
        var limit = new ResourceLimit { Current = seconds, Maximum = seconds };
        if (setrlimit(RlimitCpu, ref limit) != 0) throw new InvalidOperationException();
    }

    /// <summary>Landlock and seccomp do not stop root from undoing the rest of the confinement.</summary>
    internal static void RequireUnprivileged()
    {
        if (geteuid() == 0) throw new InvalidOperationException();
    }

    /// <summary>Under memory pressure the kernel must pick a helper before the service; must run before Landlock denies writes.</summary>
    internal static void PreferOomKill()
    {
        using var adjust = new FileStream("/proc/self/oom_score_adj", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
        adjust.Write("1000"u8);
    }

    internal static void NoNewPrivileges()
    {
        if (prctl(PrSetNoNewPrivs, 1, 0, 0, 0) != 0) throw new InvalidOperationException();
    }

    /// <summary>Returns only on failure.</summary>
    internal static void Execute(string executable, string[] argv, string?[] environment) =>
        execve(executable, [.. argv.Select(Marshal.StringToCoTaskMemUTF8), 0], [.. environment.Select(value => value is null ? 0 : Marshal.StringToCoTaskMemUTF8(value))]);

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int dup2(int oldFd, int newFd);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, long first, long second, long third);
    [DllImport("libc", SetLastError = true)] private static extern int setrlimit(int resource, ref ResourceLimit limit);
    [DllImport("libc", SetLastError = true)] private static extern int prctl(int option, ulong second, ulong third, ulong fourth, ulong fifth);
    // NULL-terminated char* arrays built by hand; they are never freed because execve either replaces the image or the launcher exits.
    [DllImport("libc", SetLastError = true)] private static extern int execve([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint[] argv, nint[] environment);
}
