using Microsoft.Extensions.Configuration;
using UnitToko.Platform.DocumentProcessing;
using UnitToko.Platform.Integrity;
using UnitToko.Platform.Storage;

namespace UnitToko.Platform.Operations;

/// <summary>One runtime dependency: a fixed name, its state (working, failing, notConfigured or unknown) and when it was
/// checked. Never a path, host, port, key id, connection string or error text.</summary>
public sealed record DependencyHealth(string Name, string State, DateTimeOffset CheckedAt);

public delegate Task<string> DependencyCheck(CancellationToken cancellationToken);

/// <summary>Cheap, read-only probes of what this API process uses, reusing each adapter's own readiness rules. Each check
/// answers within <see cref="Limit"/> or reads as failing, runs apart from the others, and never says why it failed.</summary>
public sealed class OperatorDependencyChecks
{
    public const string Working = "working", Failing = "failing", NotConfigured = "notConfigured", Unknown = "unknown";
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private static readonly string[] ScannerSections =
        ["Evidence:Validation:Scanner", "Evidence:ImageRevalidation:Scanner", "Evidence:VideoValidation:Scanner", "Evidence:PdfValidation:Scanner"];
    private static readonly string[] OcrSections = ["Evidence:PaymentOcr:Engine", "Evidence:SupplierDocumentOcr:Engine"];
    private readonly (string Name, DependencyCheck Check)[] checks;

    /// <summary>The sign-in provider and identity keys live in the API host; without them (identity off) they read as not configured.</summary>
    public OperatorDependencyChecks(IConfiguration configuration, IClock clock, DependencyCheck? signInProvider = null, DependencyCheck? identityKeys = null)
    {
        DependencyCheck absent = _ => Task.FromResult(NotConfigured);
        checks = [
            ("signInProvider", signInProvider ?? absent),
            ("identityKeys", identityKeys ?? absent),
            ("provenanceSeals", _ => Task.FromResult(ProvenanceSealRing.Current is not null ? Working
                : configuration.GetValue<bool>("Integrity:SealsRequired") ? Failing : NotConfigured)),
            ("evidenceStorage", Storage(() => EvidenceSections.Private(configuration))),
            ("videoStorage", Storage(() => EvidenceSections.PrivateVideo(configuration))),
            ("virusScanner", async ct => First(configuration, ScannerSections) is { } section
                ? await new LocalClamdScanner(section.Get<LocalClamdOptions>()!, clock).IsReadyAsync(ct) ? Working : Failing : NotConfigured),
            ("ocrRuntime", _ => Task.FromResult(First(configuration, OcrSections) is { } section
                ? (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && new WindowsLocalOcrEngine(section.Get<LocalOcrOptions>()!).IsInstalled() ? Working : Failing : NotConfigured)),
        ];
    }

    public Task<DependencyHealth[]> RunAsync(IClock clock, CancellationToken ct, params (string Name, DependencyCheck Check)[] more) =>
        Task.WhenAll(checks.Concat(more).Select(check => RunOneAsync(check.Name, check.Check, clock, ct)));

    private static async Task<DependencyHealth> RunOneAsync(string name, DependencyCheck check, IClock clock, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(Limit);
        string state;
        // Task.Run keeps a synchronous probe (file system) from blocking the rest; WaitAsync bounds one that ignores its token.
        try { state = await Task.Run(() => check(limit.Token), limit.Token).WaitAsync(Limit, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { state = Failing; } // errors and timeouts alike; the reason may hold a path or host, so it is not kept
        return new(name, state is Working or NotConfigured or Unknown ? state : Failing, clock.UtcNow);
    }

    private static IConfigurationSection? First(IConfiguration configuration, string[] sections) =>
        sections.Select(configuration.GetSection).FirstOrDefault(section => section.Exists());

    // The upload services' own activation (NTFS and ACLs on Windows, mount, owner and mode on Linux): root and ancestry are validated;
    // nothing is created or written. A misnamed section throws inside the check, so it reads as failing.
    private static DependencyCheck Storage(Func<IConfigurationSection> pick) => _ =>
    {
        var section = pick();
        var root = section["Root"]; var storeId = section["StoreId"];
        var operators = section.GetSection("TrustedOperatorSids").Get<string[]>() ?? [];
        if (root is null && storeId is null && operators.Length == 0) return Task.FromResult(NotConfigured);
        return Task.FromResult(!string.IsNullOrWhiteSpace(root) && !string.IsNullOrWhiteSpace(storeId) &&
            LocalPrivateEvidenceStore.TryOpen(root, storeId, operators).Store is not null ? Working : Failing);
    };
}
