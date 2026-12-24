using System.Runtime.InteropServices;
using System.Text;
using UnitToko.Confine;

// dotnet UnitToko.Confine.dll <cgroupDir> <cpuSeconds> <stdinPath|-> <executable> <args...>
// Every step must succeed before the helper starts: any failure exits 126 and the helper never runs unconfined.
// All steps run synchronously on this thread because Landlock binds the calling thread and execve keeps it.
const int Unconfined = 126;
string step = "arguments";
try
{
    if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || args.Length < 4 ||
        !ulong.TryParse(args[1], System.Globalization.NumberStyles.None, null, out var cpuSeconds) || cpuSeconds == 0)
        return Fail();
    // /proc/self/environ is exactly what the parent passed; the runtime's own changes never reach it.
    step = "root"; Native.RequireUnprivileged();
    step = "environment"; var environment = Native.ParentEnvironment();
    step = "cgroup"; Native.JoinCgroup(args[0]);
    if (args[2] != "-") { step = "stdin"; Native.ReplaceStdin(args[2]); }
    step = "descriptors"; Native.CloseAboveStderr();
    step = "cpu"; Native.LimitCpu(cpuSeconds);
    step = "oom"; Native.PreferOomKill();
    step = "no_new_privs"; Native.NoNewPrivileges();
    step = "landlock"; Landlock.DenyWrites();
    step = "seccomp"; Seccomp.Install();
    step = "execve"; Native.Execute(args[3], args[3..], environment);
    return Fail();
}
catch (Exception exception) { return Fail(exception.GetType().Name); }

int Fail(string? exception = null)
{
    // Step name with errno or exception type only: no paths, input bytes or exception text cross back to the parent.
    try { using var error = Console.OpenStandardError(); error.Write(Encoding.ASCII.GetBytes("confine_failed:" + step + ":" + (exception ?? "errno " + Marshal.GetLastPInvokeError()))); } catch { }
    return Unconfined;
}
