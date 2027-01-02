using Xunit;

namespace StreamTweak.Tests;

public sealed class DetectionAndFirewallTests
{
    [Fact]
    public void BuildExeLookup_SkipsDirectoriesAndSupportLaunchers_AndIndexesGameExePath()
    {
        var games = new[]
        {
            new GameLibraryEntry
            {
                Name = "Halo Infinite",
                Store = "Xbox",
                ExePath = @"C:\XboxGames\Halo Infinite\Content",
            },
            new GameLibraryEntry
            {
                Name = "Diablo IV",
                Store = "Battle.net",
                ExePath = @"C:\Program Files (x86)\Battle.net\Battle.net.exe",
            },
            new GameLibraryEntry
            {
                Name = "The Witcher 3",
                Store = "GOG",
                ExePath = @"C:\Program Files (x86)\GOG Galaxy\GalaxyClient.exe",
                GameExePath = @"C:\GOG Games\The Witcher 3\bin\x64\witcher3.exe",
            },
        };

        var lookup = SessionProcessMonitor.BuildExeLookup(games);
        Assert.False(lookup.ContainsKey("content"));
        Assert.False(lookup.ContainsKey("battle.net"));
        Assert.Equal("The Witcher 3", lookup["witcher3"]);
    }

    [Fact]
    public void PickServerExecutable_PrefersSunshineOverUninstallers()
    {
        var exes = new[]
        {
            @"C:\Program Files\Vibepollo\Uninstall Vibepollo.exe",
            @"C:\Program Files\Vibepollo\unins000.exe",
            @"C:\Program Files\Vibepollo\vc_redist.x64.exe",
            @"C:\Program Files\Vibepollo\sunshine.exe",
        };

        Assert.Equal(
            @"C:\Program Files\Vibepollo\sunshine.exe",
            LogParser.PickServerExecutable("Vibepollo", exes));
    }

    [Fact]
    public void BridgeFirewallRuleMatcher_ValidatesProtocolAppAndPortRanges()
    {
        const string exe = @"C:\Program Files\StreamTweak\StreamTweakUI.exe";

        // UDP-only rule on 47998 must NOT match TCP bridge traffic.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 17, "47998", null, exe));
        // Rule scoped to another executable must NOT match.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "47998", @"C:\Other\app.exe", exe));
        // Rule scoped to a same-named executable in another folder must NOT match.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "47998", @"D:\Other\StreamTweakUI.exe", exe));
        // Exact TCP port with wildcard app matches.
        Assert.True(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "47998", "*", exe));
        // Port range covering 47998 with ANY protocol matches.
        Assert.True(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 256, "47984-48010", exe, exe));
        // Outbound or Block rule must NOT match.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 2, 1, 6, "47998", exe, exe));
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 0, 6, "47998", exe, exe));
        // Range not covering 47998 must NOT match.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "48000-48010", exe, exe));
        // Generic catch-all wildcard app + wildcard port must NOT match.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 256, "*", "*", exe));
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "", "", exe));
        // Windows service rules must NOT match StreamTweakUI.exe.
        Assert.False(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "47998", null, exe, serviceName: "SharedAccess"));
        // Wildcard port scoped strictly to StreamTweakUI.exe matches.
        Assert.True(BridgeFirewallRuleMatcher.IsInboundTcpBridgeAllowed(true, 1, 1, 6, "*", exe, exe));
    }

    [Fact]
    public void LogParser_RegistryAndServiceDiscoveryHelpers_HandleSubdirsAndForks()
    {
        Assert.Equal(
            @"C:\Program Files\Sunshine\assets",
            LogParser.ExtractDirectoryFromCommand("\"C:\\Program Files\\Sunshine\\assets\\sunshine.ico\",0"));

        // Bare assets folder without server files is rejected; parent holding sunshine.exe is returned.
        Assert.Null(LogParser.NormalizeCandidateInstallDir(
            @"C:\Program Files\Sunshine\assets",
            fileExists: _ => false,
            dirExists: _ => false));
        Assert.Equal(
            @"C:\Program Files\Sunshine",
            LogParser.NormalizeCandidateInstallDir(
                @"C:\Program Files\Sunshine\assets",
                fileExists: p => p.Equals(@"C:\Program Files\Sunshine\sunshine.exe", StringComparison.OrdinalIgnoreCase),
                dirExists: _ => false));

        Assert.Equal("Apollo", LogParser.InferAppNameFromService("ApolloService", "Apollo Service", @"C:\Program Files\Apollo"));
        Assert.Equal("Sunshine", LogParser.InferAppNameFromService("SunshineService", "Sunshine Service", @"C:\Program Files\Sunshine"));
        Assert.Equal("Vibepollo", LogParser.InferAppNameFromService("ApolloService", "Apollo Service", @"C:\Program Files\Vibepollo"));
        Assert.Equal("Vibeshine", LogParser.InferAppNameFromService("SunshineService", "Vibeshine Service", @"C:\Program Files\Sunshine"));
    }
}
