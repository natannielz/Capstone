using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using UnitToko.Modules.Documents;
using UnitToko.Platform.DocumentProcessing;

namespace UnitToko.Tests.Documents;

public sealed class LinuxConfinementConfigurationTests
{
    private sealed record Probe(LinuxConfinementOptions? Linux);
    private static readonly string Hash = new('a', 64);
    private static LinuxConfinementOptions Confinement() => new("/opt/dotnet/dotnet", "/opt/app/UnitToko.Confine.dll", [new OcrFilePin("/opt/app/UnitToko.Confine.dll", Hash)]);

    [Fact]
    public void Gate_switches_a_pipeline_off_only_on_Linux_and_only_without_confinement()
    {
        var bare = new Probe(null); var confined = new Probe(Confinement());
        Assert.Null(LinuxConfinementGate.Require<Probe>(null, true, p => p.Linux));
        Assert.Null(LinuxConfinementGate.Require(bare, true, p => p.Linux));
        Assert.Same(confined, LinuxConfinementGate.Require(confined, true, p => p.Linux));
        Assert.Same(bare, LinuxConfinementGate.Require(bare, false, p => p.Linux)); // other hosts keep their own confinement
        Assert.Null(LinuxConfinementGate.Require(bare, true, p => Confinement(), p => p.Linux)); // every helper of a pipeline needs it
    }

    [Fact]
    public void Worker_reads_the_Linux_section_for_raster_and_engine_and_binds_it()
    {
        var actual = Assert.IsType<PdfDocumentOcrRuntimeOptions>(Read(Config(Fields(Confinement(), Confinement())), "ReadSupplierInvoice"));
        Assert.Equal("/opt/app/UnitToko.Confine.dll", actual.Raster.Linux!.LauncherPath);
        Assert.Equal("/opt/dotnet/dotnet", actual.Engine.Linux!.DotnetExecutable);
        Assert.Equal(Hash, actual.Engine.Linux.Files.Single().Sha256);
    }

    [Fact]
    public void Worker_still_reads_a_config_without_it_and_rejects_a_malformed_Linux_section()
    {
        Assert.NotNull(Read(Config(Fields(null, null)), "ReadSupplierInvoice"));
        foreach (var (key, value) in new (string?, string?)[] {
            ("Evidence:SupplierDocumentPdfOcr:Raster:Linux:Extra", "x"),
            ("Evidence:SupplierDocumentPdfOcr:Engine:Linux:LauncherPath", null),
            ("Evidence:SupplierDocumentPdfOcr:Engine:Linux:Files:0:Path", null),
            ("Evidence:SupplierDocumentPdfOcr:Raster:Linux:Files:2:Path", "/gap") }) {
            var fields = Fields(Confinement(), Confinement());
            if (value is null) fields.Remove(key!); else fields[key!] = value;
            var error = Assert.Throws<TargetInvocationException>(() => Read(Config(fields), "ReadSupplierInvoice"));
            Assert.IsType<InvalidOperationException>(error.InnerException);
        }
        // The same optional section is accepted by the PDF validation reader and still bound.
        var pdf = Assert.IsType<PdfEvidenceValidationRuntimeOptions>(ReadPdf(Config(PdfFields(Confinement()))));
        Assert.Equal("/opt/dotnet/dotnet", pdf.Raster.Linux!.DotnetExecutable);
    }

    private static IConfiguration Config(Dictionary<string, string?> fields) => new ConfigurationBuilder().AddInMemoryCollection(fields).Build();

    private static Dictionary<string, string?> Flatten(object value, string section)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { [section.Split(':')[0]] = new Dictionary<string, object> { [section.Split(':')[1]] = value } }));
        return new ConfigurationBuilder().AddJsonStream(stream).Build().AsEnumerable().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    // Configuration-only: these paths and approvals authorize no native runtime.
    private static Dictionary<string, string?> Fields(LinuxConfinementOptions? raster, LinuxConfinementOptions? engine) => Flatten(
        new PdfDocumentOcrRuntimeOptions("synthetic-root", "synthetic-store", ["S-1-5-18"], "synthetic-supplier-pdf", "synthetic-host-approval", "synthetic-model-approval", "synthetic-raster-approval",
            Raster(raster), new("synthetic-python", "synthetic-ocr-helper", "synthetic-package", "synthetic-pillow", "synthetic-model", "synthetic-version",
                [new("synthetic-ocr-file", Hash)], new EvidenceLimits(10 * 1024 * 1024, 32768, 32768, 25_000_000), 128L * 1024 * 1024, TimeSpan.FromSeconds(30), engine)),
        "Evidence:SupplierDocumentPdfOcr");

    private static Dictionary<string, string?> PdfFields(LinuxConfinementOptions raster) => Flatten(
        new PdfEvidenceValidationRuntimeOptions("synthetic-root", "synthetic-store", ["S-1-5-18"], "synthetic-pdf", "synthetic-host-approval", "synthetic-clamd-approval",
            Raster(raster), new LocalClamdOptions(3310, "synthetic-engine", 1, TimeSpan.FromHours(24), 1024, TimeSpan.FromSeconds(10))),
        "Evidence:PdfValidation");

    private static PdfEvidenceRasterOptions Raster(LinuxConfinementOptions? linux) => new("synthetic-python", "synthetic-raster-helper", "synthetic-package", "synthetic-pillow",
        "synthetic-wheel", "synthetic-version", [new("synthetic-raster-file", Hash)], 10, 4_000_000, 25_000_000, 12 * 1024 * 1024, 128L * 1024 * 1024, TimeSpan.FromSeconds(30), linux);

    private static object? Read(IConfiguration configuration, string method) => Invoke("UnitToko.Worker.PdfDocumentOcrWorkerConfiguration", method, configuration);
    private static object? ReadPdf(IConfiguration configuration) => Invoke("UnitToko.Worker.PdfEvidenceWorkerConfiguration", "Read", configuration);
    private static object? Invoke(string type, string method, IConfiguration configuration)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "MigrationWorker", "UnitToko.Worker.dll"));
        return assembly.GetType(type, throwOnError: true)!.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [configuration]);
    }
}
