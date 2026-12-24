using System.Security.Cryptography;
using System.Text;
using UnitToko.Platform.Storage;

namespace UnitToko.Platform.DocumentProcessing;

/// <summary>Linux helper confinement: the pinned dotnet host and <c>UnitToko.Confine</c> launcher, hash-checked before each run.</summary>
public sealed record LinuxConfinementOptions(string DotnetExecutable, string LauncherPath, IReadOnlyList<OcrFilePin> Files);

/// <summary>One dispatch point per OS. Windows runs the existing job-object code unchanged; Linux requires <see cref="LinuxConfinementOptions"/>.</summary>
internal static class BoundedProcess
{
    /// <summary>Pin path equality: Windows paths ignore case, but on Linux two case variants are two files and both must be pinned.</summary>
    internal static StringComparer PinPaths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static Task<BoundedProcessResult> RunAsync(string executable, IReadOnlyList<string> args, long memoryBytes, TimeSpan timeout,
        Stream input, long maximumInputBytes, CancellationToken ct, int maximumOutputBytes = 4096, LinuxConfinementOptions? linux = null)
    {
        if (OperatingSystem.IsWindows()) return WindowsBoundedProcess.RunAsync(executable, args, memoryBytes, timeout, input, maximumInputBytes, ct, maximumOutputBytes);
        if (OperatingSystem.IsLinux()) return LinuxBoundedProcess.RunAsync(linux, executable, args, memoryBytes, timeout, input, maximumInputBytes, ct, maximumOutputBytes);
        return Task.FromResult(new BoundedProcessResult("decoder_error"));
    }

    internal static Task<BoundedProcessResult> RunAsync(string executable, IReadOnlyList<string> args, long memoryBytes, TimeSpan timeout,
        VerifiedNativeOriginalHandle input, ExpectedPublication expected, long maximumInputBytes, CancellationToken ct, int maximumOutputBytes = 4096,
        LinuxConfinementOptions? linux = null)
    {
        if (OperatingSystem.IsWindows()) return WindowsBoundedProcess.RunAsync(executable, args, memoryBytes, timeout, input, expected, maximumInputBytes, ct, maximumOutputBytes);
        if (OperatingSystem.IsLinux()) return LinuxBoundedProcess.RunAsync(linux, executable, args, memoryBytes, timeout, input, expected, maximumInputBytes, ct, maximumOutputBytes);
        return Task.FromResult(new BoundedProcessResult("decoder_error"));
    }

    internal static async Task<(long Length, string Hash)> SendAsync(Stream pipe, Stream source, long maximum, CancellationToken ct) {
        try {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var bytes = new byte[65536]; long total = 0;
            while (true) {
                var read = await source.ReadAsync(bytes.AsMemory(0, (int)Math.Min(bytes.Length, maximum - total + 1)), ct);
                if (read == 0) break; total += read;
                if (total > maximum) throw new InputLimitException();
                digest.AppendData(bytes, 0, read); await pipe.WriteAsync(bytes.AsMemory(0, read), ct);
            }
            await pipe.FlushAsync(ct); return (total, Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant());
        } finally { pipe.Dispose(); }
    }
    internal static async Task<string> ReadBoundedAsync(Stream stream, int maximum, CancellationToken ct) {
        var bytes = new byte[maximum + 1]; var total = 0;
        while (total < bytes.Length) { var read = await stream.ReadAsync(bytes.AsMemory(total), ct); if (read == 0) return new UTF8Encoding(false, true).GetString(bytes, 0, total); total += read; }
        throw new InvalidDataException("Decoder output exceeded its envelope");
    }
    internal sealed class InputLimitException : IOException;
}
