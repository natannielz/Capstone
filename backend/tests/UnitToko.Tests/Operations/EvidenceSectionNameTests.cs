using Microsoft.Extensions.Configuration;
using UnitToko.Platform.Operations;

namespace UnitToko.Tests.Operations;

public sealed class EvidenceSectionNameTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    // The overloads take the OS as a flag so every outcome is proved on whichever host runs the tests.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void New_names_are_read_on_both_systems(bool windows)
    {
        var config = Config(("Evidence:Private:Root", "/a"), ("Evidence:PrivateVideo:Root", "/v"));
        Assert.Equal("/a", EvidenceSections.Private(config, windows)["Root"]);
        Assert.Equal("/v", EvidenceSections.PrivateVideo(config, windows)["Root"]);
    }

    [Fact]
    public void Old_names_still_work_on_Windows()
    {
        var config = Config(("Evidence:PrivateWindows:Root", "C:\\a"), ("Evidence:PrivateVideoWindows:Root", "C:\\v"));
        Assert.Equal("C:\\a", EvidenceSections.Private(config, windows: true)["Root"]);
        Assert.Equal("C:\\v", EvidenceSections.PrivateVideo(config, windows: true)["Root"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Both_names_together_stop_startup(bool windows)
    {
        Assert.Throws<InvalidOperationException>(() => EvidenceSections.Private(
            Config(("Evidence:Private:Root", "/a"), ("Evidence:PrivateWindows:Root", "C:\\a")), windows));
        Assert.Throws<InvalidOperationException>(() => EvidenceSections.PrivateVideo(
            Config(("Evidence:PrivateVideo:Root", "/v"), ("Evidence:PrivateVideoWindows:Root", "C:\\v")), windows));
    }

    [Fact]
    public void Old_names_on_Linux_stop_startup()
    {
        Assert.Throws<InvalidOperationException>(() => EvidenceSections.Private(Config(("Evidence:PrivateWindows:Root", "/a")), windows: false));
        Assert.Throws<InvalidOperationException>(() => EvidenceSections.PrivateVideo(Config(("Evidence:PrivateVideoWindows:Root", "/v")), windows: false));
    }

    [Fact]
    public void Trusted_operator_SIDs_are_refused_on_Linux_only()
    {
        var config = Config(("Evidence:Private:Root", "/a"), ("Evidence:Private:TrustedOperatorSids:0", "S-1-5-18"),
            ("Evidence:PrivateVideo:Root", "/v"), ("Evidence:PrivateVideo:TrustedOperatorSids:0", "S-1-5-18"));
        Assert.Throws<InvalidOperationException>(() => EvidenceSections.Private(config, windows: false));
        Assert.Throws<InvalidOperationException>(() => EvidenceSections.PrivateVideo(config, windows: false));
        Assert.Equal("/a", EvidenceSections.Private(config, windows: true)["Root"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_section_stays_unconfigured(bool windows)
    {
        Assert.False(EvidenceSections.Private(Config(), windows).Exists());
        Assert.False(EvidenceSections.PrivateVideo(Config(), windows).Exists());
    }

    [Fact]
    public void Host_overloads_use_the_running_system()
    {
        var config = Config(("Evidence:Private:Root", "/a"), ("Evidence:PrivateVideo:Root", "/v"));
        Assert.Equal("/a", EvidenceSections.Private(config)["Root"]);
        Assert.Equal("/v", EvidenceSections.PrivateVideo(config)["Root"]);
    }
}
