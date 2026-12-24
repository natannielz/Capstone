using System.Runtime.Versioning;

namespace UnitToko.Platform.Storage;

/// <summary>Explicit local construction only; production registration remains unavailable.</summary>
internal static class LocalPrivateEvidenceStore
{
    internal static StoreActivation TryOpen(string root, string storeId, IReadOnlyCollection<string> trustedOperatorSids) =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? LocalEvidenceStore.TryOpen(root, storeId, trustedOperatorSids) :
            new(null, "storage_platform_unsupported");
}

/// <summary>Windows-only entry point kept for existing callers.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsLocalEvidenceStore
{
    internal static StoreActivation TryOpen(string root, string storeId, IReadOnlyCollection<string> trustedOperatorSids) =>
        OperatingSystem.IsWindows() ? LocalEvidenceStore.TryOpen(root, storeId, trustedOperatorSids) : new(null, "storage_platform_unsupported");
}
