using System.Runtime.InteropServices;

namespace UnitToko.Confine;

/// <summary>x86_64-only seccomp-BPF filter: one process, no network except AF_UNIX, no io_uring, no cross-process memory access.</summary>
internal static unsafe class Seccomp
{
    // linux/filter.h opcodes.
    private const ushort LoadWord = 0x20;        // BPF_LD | BPF_W | BPF_ABS
    private const ushort JumpEqual = 0x15;       // BPF_JMP | BPF_JEQ | BPF_K
    private const ushort JumpGreaterEqual = 0x35; // BPF_JMP | BPF_JGE | BPF_K
    private const ushort JumpSet = 0x45;         // BPF_JMP | BPF_JSET | BPF_K
    private const ushort Return = 0x06;          // BPF_RET | BPF_K

    // struct seccomp_data offsets; arguments are little-endian, so the low 32 bits come first.
    private const uint NumberOffset = 0, ArchOffset = 4, FirstArgumentLowOffset = 16;

    // linux/seccomp.h results and linux/audit.h architecture.
    private const uint KillProcess = 0x80000000, Allow = 0x7fff0000, ErrnoBase = 0x00050000;
    private const uint AuditArchX86_64 = 0xC000003E, X32SyscallBit = 0x40000000;
    private const uint EPERM = 1, ENOSYS = 38;
    private const uint CloneThread = 0x00010000, AfUnix = 1;

    // x86_64 syscall numbers (arch/x86/entry/syscalls/syscall_64.tbl).
    private const uint Socket = 41, Clone = 56, Fork = 57, Vfork = 58, Kill = 62, Ptrace = 101, RtSigqueueinfo = 129, Tkill = 200, Tgkill = 234,
        RtTgsigqueueinfo = 297, ProcessVmReadv = 310, ProcessVmWritev = 311, Kcmp = 312, IoUringSetup = 425, PidfdSendSignal = 424, PidfdOpen = 434, Clone3 = 435,
        PidfdGetfd = 438, ProcessMadvise = 440;
    private const long SeccompSyscall = 317;
    private const uint SetModeFilter = 1, FilterFlagTsync = 1;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Instruction(ushort Code, byte JumpTrue, byte JumpFalse, uint Value);
    [StructLayout(LayoutKind.Sequential)]
    private struct Program { public ushort Length; public Instruction* Filter; }

    private static Instruction Load(uint offset) => new(LoadWord, 0, 0, offset);
    private static Instruction If(ushort code, uint value, byte jumpTrue, byte jumpFalse) => new(code, jumpTrue, jumpFalse, value);
    private static Instruction Result(uint action) => new(Return, 0, 0, action);
    private static uint Errno(uint errno) => ErrnoBase | errno;

    // Each "If(.., 0, 1)" falls through to the Result directly below it when it matches and skips it otherwise.
    // ownPid is the launcher's pid, which execve keeps for the helper.
    private static Instruction[] Filter(uint ownPid) =>
    [
        Load(ArchOffset),
        If(JumpEqual, AuditArchX86_64, 1, 0), Result(KillProcess),          // any other ABI (i386 int 0x80 included) is killed
        Load(NumberOffset),
        If(JumpGreaterEqual, X32SyscallBit, 0, 1), Result(KillProcess),     // x32 numbers carry bit 30: killed
        If(JumpEqual, Fork, 0, 1), Result(Errno(EPERM)),                    // fork: no second process
        If(JumpEqual, Vfork, 0, 1), Result(Errno(EPERM)),                   // vfork: no second process
        If(JumpEqual, Clone3, 0, 1), Result(Errno(ENOSYS)),                 // clone3 flags live in memory BPF cannot read; libc falls back to clone
        If(JumpEqual, IoUringSetup, 0, 1), Result(Errno(EPERM)),            // io_uring would bypass the socket rule
        If(JumpEqual, Ptrace, 0, 1), Result(Errno(EPERM)),                  // no tracing
        If(JumpEqual, ProcessVmReadv, 0, 1), Result(Errno(EPERM)),          // no cross-process memory reads
        If(JumpEqual, ProcessVmWritev, 0, 1), Result(Errno(EPERM)),         // no cross-process memory writes
        If(JumpEqual, ProcessMadvise, 0, 1), Result(Errno(EPERM)),          // no cross-process memory advice
        If(JumpEqual, PidfdOpen, 0, 1), Result(Errno(EPERM)),               // no handles on other processes
        If(JumpEqual, PidfdSendSignal, 0, 1), Result(Errno(EPERM)),         // no signals through a /proc/<pid> descriptor
        If(JumpEqual, PidfdGetfd, 0, 1), Result(Errno(EPERM)),              // no stealing descriptors from other processes
        If(JumpEqual, Kcmp, 0, 1), Result(Errno(EPERM)),                    // no probing other processes' resources
        If(JumpEqual, Kill, 4, 0),                                          // signals: only to this process; arg0 is the pid (tgid for tg*)
        If(JumpEqual, Tkill, 3, 0),
        If(JumpEqual, Tgkill, 2, 0),
        If(JumpEqual, RtSigqueueinfo, 1, 0),
        If(JumpEqual, RtTgsigqueueinfo, 0, 4),
            // The kernel reads pid_t from the low word only, so the high word cannot smuggle another target;
            // 0 and negative values (process groups, -1 = everyone) never equal a real pid.
            Load(FirstArgumentLowOffset),
            If(JumpEqual, ownPid, 0, 1), Result(Allow), Result(Errno(EPERM)),
        If(JumpEqual, Clone, 0, 4),                                        // clone: only threads of this process
            Load(FirstArgumentLowOffset),
            If(JumpSet, CloneThread, 0, 1), Result(Allow), Result(Errno(EPERM)),
        If(JumpEqual, Socket, 0, 4),                                        // socket: AF_UNIX only, so no network
            Load(FirstArgumentLowOffset),
            If(JumpEqual, AfUnix, 0, 1), Result(Allow), Result(Errno(EPERM)),
        Result(Allow),                                                      // everything else
    ];

    /// <summary>Installs the filter on every thread (TSYNC); no_new_privs must already be set.</summary>
    internal static void Install()
    {
        var instructions = Filter((uint)Environment.ProcessId);
        fixed (Instruction* filter = instructions)
        {
            var program = new Program { Length = (ushort)instructions.Length, Filter = filter };
            // TSYNC returns the id of a thread it could not synchronise, so anything but 0 is a failure.
            if (syscall(SeccompSyscall, SetModeFilter, FilterFlagTsync, (long)&program) != 0) throw new InvalidOperationException("seccomp");
        }
    }

    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, long first, long second, long third);
}
