using System.Globalization;

namespace UnitToko.ImageDecoder;

/// <summary>Linux counterpart of the job-object self-check: the launcher must have applied every limit before this process decodes anything.</summary>
internal static class LinuxConfinement
{
    private const long Gibibyte = 1024L * 1024 * 1024;

    internal static void RequireBoundedGroup()
    {
        var own = File.ReadLines("/proc/self/cgroup").FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal))?[3..] ?? throw Rejected();
        var group = "/sys/fs/cgroup" + own;
        if (Limit(Path.Combine(group, "memory.max")) is not (> 0 and <= Gibibyte) || Limit(Path.Combine(group, "pids.max")) is not > 0) throw Rejected();
        var status = File.ReadLines("/proc/self/status").ToArray();
        if (!status.Any(line => line.Replace('\t', ' ').StartsWith("NoNewPrivs: 1", StringComparison.Ordinal)) ||
            !status.Any(line => line.Replace('\t', ' ').StartsWith("Seccomp: 2", StringComparison.Ordinal))) throw Rejected();
        var cpu = File.ReadLines("/proc/self/limits").FirstOrDefault(line => line.StartsWith("Max cpu time", StringComparison.Ordinal)) ?? throw Rejected();
        var soft = cpu["Max cpu time".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (!long.TryParse(soft, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds is <= 0 or > 60) throw Rejected();
    }

    // "max" or anything else unparsable is unlimited and therefore rejected by the callers' range checks.
    private static long Limit(string path) =>
        long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;

    private static InvalidOperationException Rejected() => new("Enforced decoder group is required");
}
