using System.Runtime.InteropServices;

namespace UnitToko.Confine;

/// <summary>Removes every filesystem write right except writing /dev/null. Reads and execution stay as the account allows.</summary>
internal static unsafe class Landlock
{
    // x86_64 syscall numbers.
    private const long CreateRuleset = 444, AddRule = 445, RestrictSelf = 446;
    private const long CreateRulesetVersion = 1, RulePathBeneath = 1;

    // linux/landlock.h filesystem rights.
    private const ulong WriteFile = 1UL << 1, RemoveDir = 1UL << 4, RemoveFile = 1UL << 5, MakeChar = 1UL << 6, MakeDir = 1UL << 7,
        MakeReg = 1UL << 8, MakeSock = 1UL << 9, MakeFifo = 1UL << 10, MakeBlock = 1UL << 11, MakeSym = 1UL << 12,
        Refer = 1UL << 13, Truncate = 1UL << 14;
    private const ulong WriteRights = WriteFile | RemoveDir | RemoveFile | MakeChar | MakeDir | MakeReg | MakeSock | MakeFifo | MakeBlock | MakeSym | Refer | Truncate;
    // ABI 3 is the first that governs truncate(2); below it a helper could still empty a file it can name.
    private const long MinimumAbi = 3;
    private const int ORdOnly = 0, OPath = 0x200000, OCloexec = 0x80000;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PathBeneath { public ulong AllowedAccess; public int ParentFd; }

    /// <summary>Applies to the calling thread and everything it executes; the caller must execve from this same thread.</summary>
    internal static void DenyWrites()
    {
        var abi = syscall(CreateRuleset, 0, 0, CreateRulesetVersion);
        if (abi < MinimumAbi) throw new InvalidOperationException("landlock_unavailable");
        var handled = WriteRights;
        // Passing only the filesystem field keeps the size valid on every ABI; the kernel zero-extends the rest.
        var ruleset = (int)syscall(CreateRuleset, (long)&handled, sizeof(ulong), 0);
        if (ruleset < 0) throw new InvalidOperationException("landlock_ruleset");
        var devNull = -1;
        try
        {
            devNull = open("/dev/null", OPath | OCloexec | ORdOnly);
            if (devNull < 0) throw new InvalidOperationException("landlock_dev_null");
            // O_TRUNC on /dev/null needs the truncate right too ("> /dev/null", Python's open(..., 'w')).
            var rule = new PathBeneath { AllowedAccess = WriteFile | Truncate, ParentFd = devNull };
            if (syscall(AddRule, ruleset, RulePathBeneath, (long)&rule, 0) != 0) throw new InvalidOperationException("landlock_rule");
            if (syscall(RestrictSelf, ruleset, 0, 0) != 0) throw new InvalidOperationException("landlock_restrict");
        }
        finally
        {
            if (devNull >= 0) close(devNull);
            close(ruleset);
        }
    }

    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, long first, long second, long third);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, long first, long second, long third, long fourth);
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc")] private static extern int close(int fd);
}
