namespace UnitToko.Platform.DocumentProcessing;

/// <summary>Fail-closed switch for helper pipelines: on Linux a pipeline whose helper has no <see cref="LinuxConfinementOptions"/> is not started,
/// so no job is claimed only to be refused. Other hosts pass through unchanged.</summary>
public static class LinuxConfinementGate
{
    public static T? Require<T>(T? options, params Func<T, LinuxConfinementOptions?>[] confinements) where T : class =>
        Require(options, OperatingSystem.IsLinux(), confinements);

    internal static T? Require<T>(T? options, bool linux, params Func<T, LinuxConfinementOptions?>[] confinements) where T : class =>
        options is null || !linux || confinements.All(confinement => confinement(options) is not null) ? options : null;
}
