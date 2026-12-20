using Microsoft.Extensions.Configuration;

namespace UnitToko.Platform.Operations;

/// <summary>The one place that picks the private evidence settings: <c>Evidence:Private</c> / <c>Evidence:PrivateVideo</c> everywhere,
/// the older <c>...Windows</c> names only on Windows. Anything ambiguous stops startup.</summary>
public static class EvidenceSections
{
    public static IConfigurationSection Private(IConfiguration configuration) => Private(configuration, OperatingSystem.IsWindows());
    public static IConfigurationSection PrivateVideo(IConfiguration configuration) => PrivateVideo(configuration, OperatingSystem.IsWindows());

    internal static IConfigurationSection Private(IConfiguration configuration, bool windows) =>
        Pick(configuration, "Evidence:Private", "Evidence:PrivateWindows", windows);
    internal static IConfigurationSection PrivateVideo(IConfiguration configuration, bool windows) =>
        Pick(configuration, "Evidence:PrivateVideo", "Evidence:PrivateVideoWindows", windows);

    private static IConfigurationSection Pick(IConfiguration configuration, string name, string legacyName, bool windows)
    {
        var current = configuration.GetSection(name); var legacy = configuration.GetSection(legacyName);
        // Never message with a path or value: only the section names.
        if (current.Exists() && legacy.Exists()) throw new InvalidOperationException($"{name} and {legacyName} are both set; keep only {name}.");
        if (legacy.Exists() && !windows) throw new InvalidOperationException($"{legacyName} is only read on Windows; use {name}.");
        var section = legacy.Exists() ? legacy : current;
        // Linux trusts only root and the service account, so a Windows SID list there is a configuration mistake.
        if (!windows && section.GetSection("TrustedOperatorSids").GetChildren().Any())
            throw new InvalidOperationException($"{name}:TrustedOperatorSids must be empty on Linux.");
        return section;
    }
}
