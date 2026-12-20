using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UnitToko.Modules.Documents;

namespace UnitToko.Platform.DocumentProcessing;

public sealed record OcrFilePin(string Path, string Sha256);
public sealed record LocalOcrOptions(string PythonExecutable, string HelperPath, string PackageRoot, string PillowRoot,
    string ModelRoot, string ModelVersion, IReadOnlyList<OcrFilePin> Files, EvidenceLimits Limits, long MaximumMemoryBytes, TimeSpan Timeout,
    LinuxConfinementOptions? Linux = null);
internal sealed record LocalOcrMeasurement(TimeSpan Elapsed, long? PeakJobMemoryBytes);
internal sealed record LocalOcrPreprocessing(int OrientationDegrees, decimal DeskewDegrees, bool ContrastApplied,
    int WorkingWidth, int WorkingHeight, decimal OrientationScore, decimal OrientationMargin, IReadOnlyList<string> ReviewReasons);

/// <summary>Selected pinned offline Tesseract engine. Host/egress approval and representative-document acceptance remain separate release gates.</summary>
internal sealed class WindowsLocalOcrEngine : ILocalOcrEngine
{
    internal const string Engine = LocalOcrProtocol.Engine;
    internal const string ImagePreprocessing = LocalOcrProtocol.ImagePreprocessing;
    internal const string Preprocessing = LocalOcrProtocol.PaymentPreprocessing;
    private readonly LocalOcrOptions options;
    private readonly ExtractionPurpose purpose;
    public ExtractionProvenance Provenance { get; }
    internal LocalOcrMeasurement? LastMeasurement { get; private set; }
    // Private protocol diagnostics for local measurements; not business facts or persisted reviewed fields.
    internal LocalOcrPreprocessing? LastPreprocessing { get; private set; }
    internal WindowsLocalOcrEngine(LocalOcrOptions options, ExtractionPurpose purpose = ExtractionPurpose.Payment) {
        ArgumentNullException.ThrowIfNull(options);
        if (purpose is not (ExtractionPurpose.Payment or ExtractionPurpose.SupplierInvoice)) throw new ArgumentException("Unsupported OCR purpose", nameof(purpose));
        this.purpose = purpose;
        // Freeze the configuration; a mutable collection supplied by composition cannot change an in-flight model.
        this.options = options with { Files = Array.AsReadOnly(options.Files.ToArray()) };
        var models = this.options.Files.Where(f => Path.GetDirectoryName(f.Path) == options.ModelRoot).OrderBy(f => Path.GetFileName(f.Path), StringComparer.Ordinal).ToArray();
        if (models.Length != 2 || !models.Select(f => Path.GetFileName(f.Path)).SequenceEqual(new[] { "eng.traineddata", "ind.traineddata" })) throw new ArgumentException("OCR language pins are incomplete");
        Provenance = new(Engine, options.ModelVersion, Digest(models.Select(f => Path.GetFileName(f.Path) + ":" + f.Sha256)),
            Digest(this.options.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => f.Path + ":" + f.Sha256)),
            purpose == ExtractionPurpose.Payment ? Preprocessing : ImagePreprocessing + "/" + SupplierDocumentFieldExtractor.Version);
    }
    public async Task<ExtractionResult> ExtractAsync(string jobId, EvidenceRef evidence, ExtractionPurpose purpose, Stream validatedBytes, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        LastMeasurement = null;
        LastPreprocessing = null;
        if (purpose != this.purpose) return Failed("ocr_unsupported_purpose");
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) || RuntimeInformation.ProcessArchitecture != Architecture.X64) return Failed("ocr_unavailable");
        var pins = new List<FileStream>(); var elapsed = Stopwatch.StartNew();
        try {
            ValidateConfiguration();
            foreach (var pin in options.Files) {
                cancellationToken.ThrowIfCancellationRequested();
                LocalPath(pin.Path);
                if (pin.Sha256.Length != 64 || pin.Sha256.Any(c => c is not (>= 'a' and <= 'f') and not (>= '0' and <= '9'))) throw new InvalidDataException();
                var file = new FileStream(pin.Path, FileMode.Open, FileAccess.Read, FileShare.Read); pins.Add(file);
                if (file.Length > 64 * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant() != pin.Sha256) return Failed("ocr_unavailable");
                if (elapsed.Elapsed >= options.Timeout) return Failed("ocr_timeout");
            }
            var args = new[] { "-I", "-S", "-B", options.HelperPath, options.PackageRoot, options.PillowRoot, options.ModelRoot,
                options.Limits.MaximumBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), options.Limits.MaximumWidth.ToString(System.Globalization.CultureInfo.InvariantCulture),
                options.Limits.MaximumHeight.ToString(System.Globalization.CultureInfo.InvariantCulture), options.Limits.MaximumPixels.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            var result = await BoundedProcess.RunAsync(options.PythonExecutable, args, options.MaximumMemoryBytes, options.Timeout - elapsed.Elapsed,
                validatedBytes, options.Limits.MaximumBytes, cancellationToken, 131072, options.Linux);
            LastMeasurement = new(elapsed.Elapsed, result.PeakJobMemoryBytes);
            cancellationToken.ThrowIfCancellationRequested();
            if (elapsed.Elapsed >= options.Timeout) return Failed("ocr_timeout");
            if (result.Status == "decode_timeout") return Failed("ocr_timeout");
            if (result.Status == "invalid_media") return Failed("ocr_invalid_media");
            if (result.Status != "exited") return Failed("ocr_unavailable");
            if (result.ExitCode == 2 && result.Output == "{\"status\":\"invalid_media\"}") return Failed("ocr_invalid_media");
            if (result.ExitCode != 0) return Failed("ocr_unavailable");
            if (result.InputSha256 != evidence.Sha256) return Failed("ocr_integrity_mismatch");
            return Parse(result);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return Failed("ocr_unavailable"); }
        finally { foreach (var pin in pins) await pin.DisposeAsync(); }

        ExtractionResult Failed(string code) => new(jobId, evidence, purpose, Provenance, "failed", code, []);
        ExtractionResult Parse(BoundedProcessResult result) {
            try {
                using var json = JsonDocument.Parse(result.Output, new() { MaxDepth = 6 }); var root = json.RootElement;
                Shape(root, "engine", "height", "length", "lines", "preprocessing", "sha256", "status", "width");
                if (root.GetProperty("status").GetString() != "succeeded" || root.GetProperty("engine").GetString() != Engine ||
                    root.GetProperty("length").GetInt64() != result.InputLength || root.GetProperty("sha256").GetString() != evidence.Sha256 ||
                    !options.Limits.AcceptsImage(result.InputLength, root.GetProperty("width").GetInt32(), root.GetProperty("height").GetInt32(), 1, 1)) return Failed("ocr_invalid_output");
                var values = root.GetProperty("lines"); if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 128) return Failed("ocr_invalid_output");
                var preprocessing = ParsePreprocessing(root.GetProperty("preprocessing"), values.GetArrayLength());
                var lines = new List<RecognizedLine>();
                foreach (var line in values.EnumerateArray()) {
                    Shape(line, "box", "confidence", "text"); var box = line.GetProperty("box");
                    if (box.ValueKind != JsonValueKind.Array || box.GetArrayLength() != 4) return Failed("ocr_invalid_output");
                    lines.Add(new(line.GetProperty("text").GetString()!, line.GetProperty("confidence").GetDecimal(),
                        new(box[0].GetDecimal(), box[1].GetDecimal(), box[2].GetDecimal(), box[3].GetDecimal())));
                }
                var parsed = new ExtractionResult(jobId, evidence, purpose, Provenance, "succeeded", null, lines);
                LastPreprocessing = preprocessing;
                return parsed;
            } catch { return Failed("ocr_invalid_output"); }
        }
    }
    private static LocalOcrPreprocessing ParsePreprocessing(JsonElement value, int lineCount) {
        Shape(value, "contrastApplied", "deskewDegrees", "orientationDegrees", "orientationMargin", "orientationScore", "reviewReasons", "version", "workingHeight", "workingWidth");
        var orientation = value.GetProperty("orientationDegrees").GetInt32(); var angle = value.GetProperty("deskewDegrees").GetDecimal();
        var width = value.GetProperty("workingWidth").GetInt32(); var height = value.GetProperty("workingHeight").GetInt32();
        var score = value.GetProperty("orientationScore").GetDecimal(); var margin = value.GetProperty("orientationMargin").GetDecimal();
        var reasons = value.GetProperty("reviewReasons").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        if (value.GetProperty("version").GetString() != ImagePreprocessing || orientation is not (0 or 90 or 180 or 270) ||
            angle is < -10 or > 10 || angle * 4 != decimal.Truncate(angle * 4) || width is < 0 or > 4800 || height is < 0 or > 4800 ||
            (long)width * height > 5_500_000 || score is < 0 or > 1 || margin < 0 || margin > score || reasons.Length > 1 ||
            reasons.Any(reason => reason is not ("no_text" or "orientation_unresolved" or "skew_out_of_range" or "low_text_confidence"))) throw new InvalidDataException();
        var fallback = reasons.Any(reason => reason is "orientation_unresolved" or "skew_out_of_range") || width == 0 || height == 0;
        if (fallback ? lineCount != 0 || width != 0 || height != 0 || orientation != 0 || angle != 0 || reasons.Length != 1 :
            score < .65m || margin < .10m || (lineCount == 0) != reasons.Contains("no_text")) throw new InvalidDataException();
        return new(orientation, angle, value.GetProperty("contrastApplied").GetBoolean(), width, height, score, margin, Array.AsReadOnly(reasons));
    }
    private void ValidateConfiguration() {
        if (options.Limits.MaximumBytes > 10 * 1024 * 1024 || options.Limits.MaximumWidth > 32768 || options.Limits.MaximumHeight > 32768 || options.Limits.MaximumPixels > 25_000_000 ||
            options.MaximumMemoryBytes is < 16 * 1024 * 1024 or > 1024L * 1024 * 1024 || options.Timeout < TimeSpan.FromMilliseconds(100) || options.Timeout > TimeSpan.FromMinutes(1) ||
            options.Files.Count is < 5 or > 256 || options.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Files.Count ||
            Path.GetFileName(options.PythonExecutable) != (OperatingSystem.IsWindows() ? "python.exe" : "python3.12") || Path.GetFileName(options.HelperPath) != "local_ocr.py") throw new InvalidDataException();
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { options.PythonExecutable, options.HelperPath };
        // Linux Python is statically linked, so the interpreter is the only runtime file; Windows also loads its runtime DLLs.
        if (OperatingSystem.IsWindows()) foreach (var name in new[] { "python312.dll", "python3.dll", "vcruntime140.dll", "vcruntime140_1.dll" }) expected.Add(Path.Combine(Path.GetDirectoryName(options.PythonExecutable)!, name));
        // Only these local application directories are added to isolated Python's import path. Pin all executable library code,
        // including optional image plugins, and reject missing/extra code. Standard library/OS acceptance remains a host gate.
        foreach (var root in CodeRoots(options)) {
            LocalPath(root);
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(IsLibraryCode)) expected.Add(path);
        }
        expected.Add(Path.Combine(options.ModelRoot, "eng.traineddata")); expected.Add(Path.Combine(options.ModelRoot, "ind.traineddata"));
        if (!expected.SetEquals(options.Files.Select(f => f.Path))) throw new InvalidDataException();
    }
    // Operator health probe: the pinned runtime is complete and every pinned file is present. Hashes stay with each job
    // (hashing the models on every page read is not cheap); nothing is started or written.
    internal bool IsInstalled() {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) || RuntimeInformation.ProcessArchitecture != Architecture.X64) return false;
        if (OperatingSystem.IsLinux() && options.Linux is null) return false; // jobs would refuse to run unconfined
        try { ValidateConfiguration(); foreach (var pin in options.Files) LocalPath(pin.Path); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return false; }
    }
    // Linux wheels keep their bundled shared libraries in sibling "*.libs" directories, so the whole package root is walked there.
    internal static string[] CodeRoots(LocalOcrOptions options) => OperatingSystem.IsWindows()
        ? [Path.Combine(options.PackageRoot, "tesserocr"), Path.Combine(options.PillowRoot, "PIL")] : [options.PackageRoot, options.PillowRoot];
    internal static bool IsLibraryCode(string path) => OperatingSystem.IsWindows()
        ? Path.GetExtension(path) is ".py" or ".pyc" or ".pyd" or ".dll"
        : Path.GetExtension(path) is ".py" or ".pyc" or ".so" || Path.GetFileName(path).Contains(".so.", StringComparison.Ordinal);
    private static void LocalPath(string path) {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetFullPath(path) != path) throw new InvalidDataException();
        FileSystemInfo? item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        for (; item is not null; item = item is FileInfo leaf ? leaf.Directory : ((DirectoryInfo)item).Parent)
            if (!item.Exists || item.LinkTarget is not null || (item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }
    private static void Shape(JsonElement value, params string[] names) {
        if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(names)) throw new InvalidDataException();
    }
    private static string Digest(IEnumerable<string> lines) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();
}
