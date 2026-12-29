using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using UnitToko.Modules.Documents;
using UnitToko.Platform.DocumentProcessing;

namespace UnitToko.Tests.Documents;

/// <summary>Linux counterpart of <see cref="LocalOcrTests"/>: same synthetic fixtures and expectations, helper started through the confining launcher.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxLocalOcrTests
{
    [LinuxOcrFact]
    public async Task Actual_local_candidate_recognizes_synthetic_payment_and_preserves_exact_original_provenance() {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(Environment.GetEnvironmentVariable("UNITTOKO_OCR_FIXTURES")!, "payment.png"));
        var options = Options(); var engine = new WindowsLocalOcrEngine(options); var watch = Stopwatch.StartNew();
        using var input = new MemoryStream(bytes); var result = await engine.ExtractAsync("synthetic-payment", Ref(bytes), ExtractionPurpose.Payment, input, default);
        Assert.True(result.Status == "succeeded", result.FailureCode); Assert.Null(result.FailureCode); Assert.Equal(Ref(bytes), result.Evidence);
        Assert.Equal("1234567.89", Field(result, "amount").Value); Assert.Equal("IDR", Field(result, "currency").Value);
        Assert.Equal("2026-09-30", Field(result, "transfer_date").Value); Assert.Equal("DEMO-20260930-1", Field(result, "reference").Value);
        Assert.Equal(engine.Provenance, result.Provenance); Assert.NotEmpty(result.Lines);
        Assert.All(result.Lines, line => Assert.InRange(line.Confidence, 0m, 1m));
        Assert.True(watch.Elapsed < options.Timeout + TimeSpan.FromSeconds(4));
    }
    [LinuxOcrFact]
    public async Task Empty_actual_image_returns_unknowns_and_no_money() {
        var bytes = LinuxImageDecoderTests.Png(100, 100); using var input = new MemoryStream(bytes);
        var result = await new WindowsLocalOcrEngine(Options()).ExtractAsync("synthetic-empty", Ref(bytes), ExtractionPurpose.Payment, input, default);
        Assert.Equal("succeeded", result.Status); Assert.All(result.Fields, field => Assert.Null(field.Value)); Assert.Contains("no_text", result.QualityFlags);
    }
    [LinuxOcrFact]
    public async Task Bounded_preprocessing_recovers_rotations_and_contrast_with_boxes_on_the_unchanged_original() {
        var engine = new WindowsLocalOcrEngine(Options());
        foreach (var (file, rotation) in new[] { ("quarter-turn.png", 270), ("upside-down.png", 180), ("clockwise.png", 90), ("rotated.png", 0), ("low-contrast.png", 0) }) {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(Environment.GetEnvironmentVariable("UNITTOKO_OCR_FIXTURES")!, file));
            using var input = new MemoryStream(bytes);
            var result = await engine.ExtractAsync(file, Ref(bytes), ExtractionPurpose.Payment, input, default);
            Assert.True(result.Status == "succeeded", file + ": " + result.FailureCode); Assert.Equal(Ref(bytes), result.Evidence);
            Assert.Equal("1234567.89", Field(result, "amount").Value); Assert.Equal("DEMO-20260930-1", Field(result, "reference").Value);
            var diagnostics = Assert.IsType<LocalOcrPreprocessing>(engine.LastPreprocessing);
            Assert.Equal(rotation, diagnostics.OrientationDegrees);
            Assert.StartsWith(WindowsLocalOcrEngine.ImagePreprocessing + "/", result.Provenance.PreprocessingVersion);
            Assert.InRange((long)diagnostics.WorkingWidth * diagnostics.WorkingHeight, 1, 5_500_000);
            var reference = Assert.Single(result.Lines, line => line.Text.Contains("DEMO-20260930-1", StringComparison.Ordinal)).Box;
            // Same input-orientation expectations as the Windows test.
            if (file == "quarter-turn.png") Assert.InRange(reference.X, .70m, .83m);
            if (file == "clockwise.png") Assert.InRange(reference.X, .15m, .30m);
            if (file == "upside-down.png") Assert.InRange(reference.Y, .15m, .30m);
            if (file == "rotated.png") Assert.InRange(diagnostics.DeskewDegrees, -9m, -7m);
            if (file == "low-contrast.png") Assert.True(diagnostics.ContrastApplied);
        }
    }
    [LinuxOcrFact]
    public async Task Ambiguous_orientation_keeps_all_fields_unknown_for_manual_review() {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(Environment.GetEnvironmentVariable("UNITTOKO_OCR_FIXTURES")!, "ambiguous-orientation.png"));
        var engine = new WindowsLocalOcrEngine(Options()); using var input = new MemoryStream(bytes);
        var result = await engine.ExtractAsync("ambiguous-orientation", Ref(bytes), ExtractionPurpose.Payment, input, default);
        Assert.Equal("succeeded", result.Status); Assert.Empty(result.Lines); Assert.All(result.Fields, field => Assert.Null(field.Value));
        Assert.Contains("orientation_unresolved", Assert.IsType<LocalOcrPreprocessing>(engine.LastPreprocessing).ReviewReasons);
        Assert.Equal(Ref(bytes), result.Evidence);
    }
    [LinuxOcrFact]
    public async Task Pin_mismatch_and_missing_pin_refuse_before_reading_private_stream() {
        var options = Options();
        foreach (var path in new[] { options.HelperPath, options.PythonExecutable, Path.Combine(options.ModelRoot, "ind.traineddata") }) {
            var changed = options with { Files = options.Files.Select(p => p.Path == path ? p with { Sha256 = new string('0', 64) } : p).ToArray() };
            using var input = new MemoryStream([1, 2, 3]); var result = await new WindowsLocalOcrEngine(changed).ExtractAsync("bad-pin", Ref([1, 2, 3]), ExtractionPurpose.Payment, input, default);
            Assert.Equal("ocr_unavailable", result.FailureCode); Assert.Equal(0, input.Position); Assert.Empty(result.Lines);
        }
        using var source = new MemoryStream([1, 2, 3]);
        var missing = options with { Files = options.Files.Where(p => p.Path != options.HelperPath).ToArray() };
        Assert.Equal("ocr_unavailable", (await new WindowsLocalOcrEngine(missing).ExtractAsync("missing-pin", Ref([1, 2, 3]), ExtractionPurpose.Payment, source, default)).FailureCode);
        Assert.Equal(0, source.Position);
    }
    [LinuxOcrFact]
    public async Task Missing_confinement_options_make_the_engine_unavailable_and_never_read_the_stream() {
        using var source = new MemoryStream([1, 2, 3]);
        var result = await new WindowsLocalOcrEngine(Options() with { Linux = null }).ExtractAsync("unconfined", Ref([1, 2, 3]), ExtractionPurpose.Payment, source, default);
        Assert.Equal("ocr_unavailable", result.FailureCode); Assert.Equal(0, source.Position);
    }
    [LinuxOcrFact]
    public async Task Different_original_invalid_media_and_resource_limits_cannot_return_success() {
        var bytes = LinuxImageDecoderTests.Png(100, 100); var options = Options(); var engine = new WindowsLocalOcrEngine(options);
        using var source = new MemoryStream(bytes);
        Assert.Equal("ocr_integrity_mismatch", (await engine.ExtractAsync("wrong-original", new(1, 1, new string('0', 64)), ExtractionPurpose.Payment, source, default)).FailureCode);
        using var invalid = new MemoryStream("not an image"u8.ToArray());
        Assert.Equal("ocr_invalid_media", (await engine.ExtractAsync("bad-media", Ref(invalid.ToArray()), ExtractionPurpose.Payment, invalid, default)).FailureCode);
        using var large = new MemoryStream(bytes);
        Assert.Equal("ocr_invalid_media", (await new WindowsLocalOcrEngine(options with { Limits = new(100000, 99, 100, 10000) }).ExtractAsync("dimensions", Ref(bytes), ExtractionPurpose.Payment, large, default)).FailureCode);
        using var lowMemory = new MemoryStream(bytes);
        Assert.Equal("failed", (await new WindowsLocalOcrEngine(options with { MaximumMemoryBytes = 16 * 1024 * 1024 }).ExtractAsync("memory", Ref(bytes), ExtractionPurpose.Payment, lowMemory, default)).Status);
    }
    [LinuxOcrFact]
    public async Task Unsupported_purpose_does_not_read_and_cancellation_does_not_succeed() {
        var engine = new WindowsLocalOcrEngine(Options()); using var input = new MemoryStream([1, 2, 3]);
        Assert.Equal("ocr_unsupported_purpose", (await engine.ExtractAsync("supplier", Ref([1, 2, 3]), ExtractionPurpose.SupplierInvoice, input, default)).FailureCode);
        Assert.Equal(0, input.Position); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ExtractAsync("canceled", Ref([1, 2, 3]), ExtractionPurpose.Payment, input, cancellation.Token));
    }
    [LinuxOcrFact]
    public async Task Stalled_input_is_killed_at_the_actual_process_deadline() {
        var watch = Stopwatch.StartNew(); using var input = new StalledStream();
        var result = await new WindowsLocalOcrEngine(Options() with { Timeout = TimeSpan.FromSeconds(2) }).ExtractAsync("stalled", new(1, 1, new string('0', 64)), ExtractionPurpose.Payment, input, default);
        Assert.Equal("ocr_timeout", result.FailureCode); Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8)); Assert.Empty(result.Lines);
    }
    [LinuxOcrFact]
    public async Task Duplicate_json_keys_wrong_engine_and_excess_output_never_escape_the_private_protocol() {
        var options = Options(); var directory = Path.Combine(Environment.GetEnvironmentVariable("UNITTOKO_EVIDENCE_TEST_PARENT")!, "protocol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); var helper = Path.Combine(directory, "local_ocr.py"); var bytes = new byte[] { 1, 2, 3 };
        var diagnostics = "{\"version\":\"" + WindowsLocalOcrEngine.ImagePreprocessing + "\",\"orientationDegrees\":0,\"deskewDegrees\":0,\"contrastApplied\":false,\"workingWidth\":0,\"workingHeight\":0,\"orientationScore\":0,\"orientationMargin\":0,\"reviewReasons\":[\"no_text\"]}";
        var valid = "{\"engine\":\"" + WindowsLocalOcrEngine.Engine + "\",\"height\":1,\"width\":1,\"length\":3,\"lines\":[],\"preprocessing\":" + diagnostics + ",\"sha256\":\"" + Hash(bytes) + "\",\"status\":\"succeeded\"}";
        try {
            foreach (var output in new[] { valid.Replace("\"lines\":[]", "\"lines\":[],\"lines\":[]", StringComparison.Ordinal), valid.Replace(WindowsLocalOcrEngine.Engine, "unapproved-engine", StringComparison.Ordinal),
                valid.Replace("\"orientationDegrees\":0", "\"orientationDegrees\":45", StringComparison.Ordinal),
                valid.Replace("\"deskewDegrees\":0", "\"deskewDegrees\":11", StringComparison.Ordinal),
                valid.Replace("\"reviewReasons\":[\"no_text\"]", "\"reviewReasons\":[\"unknown\"]", StringComparison.Ordinal), new string('a', 131073) }) {
                await File.WriteAllTextAsync(helper, "import sys,base64\nsys.stdin.buffer.read()\nsys.stdout.buffer.write(base64.b64decode('" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(output)) + "'))\n");
                var pins = options.Files.Where(p => p.Path != options.HelperPath).Append(new OcrFilePin(helper, Hash(await File.ReadAllBytesAsync(helper)))).ToArray();
                using var source = new MemoryStream(bytes);
                var result = await new WindowsLocalOcrEngine(options with { HelperPath = helper, Files = pins, Timeout = TimeSpan.FromSeconds(3) })
                    .ExtractAsync("protocol", Ref(bytes), ExtractionPurpose.Payment, source, default);
                Assert.Equal("failed", result.Status); Assert.Empty(result.Lines); Assert.Empty(result.Fields);
                if (output.Length < 131073) Assert.Equal("ocr_invalid_output", result.FailureCode);
            }
        } finally { File.Delete(helper); Directory.Delete(directory, recursive: false); }
    }
    [LinuxOcrFact]
    public void Extra_library_file_differing_from_a_pinned_one_only_in_case_is_refused() {
        var options = Options(); var packages = Path.Combine(Environment.GetEnvironmentVariable("UNITTOKO_EVIDENCE_TEST_PARENT")!, "case-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(packages); var pinned = Path.Combine(packages, "module.py");
        try {
            File.WriteAllText(pinned, "x = 1\n");
            var files = options.Files.Where(p => !p.Path.StartsWith(options.PackageRoot + "/", StringComparison.Ordinal)).Append(new OcrFilePin(pinned, Hash(File.ReadAllBytes(pinned)))).ToArray();
            var engine = new WindowsLocalOcrEngine(options with { PackageRoot = packages, Files = files });
            Assert.True(engine.IsInstalled());
            File.WriteAllText(Path.Combine(packages, "Module.py"), "x = 2\n");
            Assert.False(engine.IsInstalled());
        } finally { Directory.Delete(packages, recursive: true); }
    }
    internal static LocalOcrOptions Options() {
        // Synthetic local test pin generation only. Production pins must come from a reviewed release manifest.
        var python = Environment.GetEnvironmentVariable("UNITTOKO_OCR_PYTHON")!;
        var helper = Environment.GetEnvironmentVariable("UNITTOKO_OCR_HELPER")!;
        var packages = Environment.GetEnvironmentVariable("UNITTOKO_OCR_PACKAGES")!;
        var pillow = Environment.GetEnvironmentVariable("UNITTOKO_OCR_PILLOW")!;
        var models = Environment.GetEnvironmentVariable("UNITTOKO_OCR_MODELS")!;
        var paths = new HashSet<string>(StringComparer.Ordinal) { python, helper, Path.Combine(models, "eng.traineddata"), Path.Combine(models, "ind.traineddata") };
        // Linux wheels carry their shared libraries next to the package (tesserocr.libs, pillow.libs): pin every executable file in both roots.
        foreach (var root in new[] { packages, pillow })
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(p => Path.GetExtension(p) is ".py" or ".pyc" or ".so" || Path.GetFileName(p).Contains(".so.", StringComparison.Ordinal))) paths.Add(path);
        return new(python, helper, packages, pillow, models, "tessdata-fast-87416418657359cb625c412a48b6e1d6d41c29bd-ind+eng",
            paths.Select(p => new OcrFilePin(p, Hash(File.ReadAllBytes(p)))).ToArray(), new(10 * 1024 * 1024, 32768, 32768, 25_000_000), 512 * 1024 * 1024, TimeSpan.FromSeconds(50),
            LinuxBoundedProcessTests.Confinement());
    }
    private static FieldCandidate Field(ExtractionResult result, string field) => Assert.Single(result.Fields, f => f.Field == field);
    private static EvidenceRef Ref(byte[] bytes) => new(1, 1, Hash(bytes));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

public sealed class LinuxOcrFactAttribute : FactAttribute
{
    public LinuxOcrFactAttribute()
    {
        var variables = new[] { "PYTHON", "HELPER", "PACKAGES", "PILLOW", "MODELS", "FIXTURES" }.Select(name => "UNITTOKO_OCR_" + name).ToArray();
        var gate = new LinuxHelperFactAttribute(variables);
        Skip = gate.Skip;
    }
}
