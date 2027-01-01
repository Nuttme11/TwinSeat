using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;
using TwinSeat.Core.Updates;
using TwinSeat.Profiles;
using TwinSeat.Streaming;

namespace TwinSeat.Tests;

public sealed class CoreAndServicesTests
{
    private sealed class FakeNetworkInspector(HashSet<int> busyPorts, string? tailscaleIp = "100.82.14.27") : INetworkInspector
    {
        public string? DetectTailscaleIpv4() => tailscaleIp;
        public bool IsPortAvailable(int port) => !busyPorts.Contains(port);
    }

    [Fact]
    public async Task ConfigStore_RoundTripsAndNormalizesInvalidValues()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"twinseat-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new ConfigStore(tempFile);
            var invalid = new AppConfig
            {
                BasePort = 99999,
                TargetFps = 1000,
                GitHubRepo = "https://github.com/vladk/TwinSeat.git",
                Theme = new ThemeConfig
                {
                    Lang = "fr",
                    Accent = "not-a-color",
                    Dim = 150,
                    Blur = -4,
                    Opacity = 10,
                    PixelSize = 7
                }
            };

            var save = await store.SaveAsync(invalid);
            Assert.True(save.IsSuccess);

            var loaded = await store.LoadAsync();
            Assert.Equal(48989, loaded.BasePort);
            Assert.Equal(60, loaded.TargetFps);
            Assert.Equal("vladk/TwinSeat", loaded.GitHubRepo);
            Assert.Equal("ru", loaded.Theme.Lang);
            Assert.Equal("#b5ff7c", loaded.Theme.Accent);
            Assert.Equal(85, loaded.Theme.Dim);
            Assert.Equal(0, loaded.Theme.Blur);
            Assert.Equal(42, loaded.Theme.Opacity);
            Assert.Equal(6, loaded.Theme.PixelSize);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void PortAllocator_SkipsApolloRangeAndBusyBlocks()
    {
        var inspector = new FakeNetworkInspector([48989, 49089]);
        var allocator = new PortAllocator(inspector);

        var result = allocator.Allocate(47989);
        Assert.True(result.IsSuccess);
        Assert.Equal(49189, result.Value!.HttpPort);
        Assert.Equal(49190, result.Value.WebUiPort);
    }

    [Fact]
    public void RestartBackoff_AppliesExponentialDelayAndStopsAtMax()
    {
        var backoff = new RestartBackoff(maxRetries: 3, baseDelaySeconds: 2);
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(4), backoff.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(8), backoff.NextDelay());
        Assert.Null(backoff.NextDelay());
        Assert.False(backoff.CanRetry);

        backoff.Reset();
        Assert.True(backoff.CanRetry);
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.NextDelay());
    }

    [Fact]
    public void DwmFrameIntervalCalculator_MatchesExpectedTargets()
    {
        Assert.Equal(15, DwmFrameIntervalCalculator.CalculateMs(60));
        Assert.Equal(8, DwmFrameIntervalCalculator.CalculateMs(120));
        Assert.Equal(33, DwmFrameIntervalCalculator.CalculateMs(30));
    }

    [Fact]
    public void SunshineConfigGenerator_ProducesIsolatedTailscaleConfig()
    {
        var config = new AppConfig { PreferredAudioSink = "Remote Audio" };
        var ports = new StreamingPortBlock(48989);
        var text = SunshineConfigGenerator.Generate(config, ports, "100.82.14.27");

        Assert.Contains("port = 48989", text);
        Assert.Contains("origin_web_ui_allowed = lan", text);
        Assert.Contains("audio_sink = Remote Audio", text);
        Assert.Contains("external_ip = 100.82.14.27", text);
        Assert.Contains("upnp = disabled", text);

        var defaultText = SunshineConfigGenerator.Generate(new AppConfig(), ports, null);
        Assert.DoesNotContain("audio_sink =", defaultText);

        var isolated = SunshineConfigGenerator.Generate(new AppConfig { SunshineDirectory = @"C:\Seat2" }, ports, null);
        Assert.Contains(@"file_state = C:\Seat2\sunshine_state.json", isolated);
        Assert.Contains(@"credentials_file = C:\Seat2\sunshine_credentials.json", isolated);
        Assert.Contains(@"file_apps = C:\Seat2\apps.json", isolated);
        Assert.Contains(@"log_path = C:\Seat2\sunshine.log", isolated);
        Assert.Contains(@"pkey = C:\Seat2\sunshine.key", isolated);
        Assert.Contains(@"cert = C:\Seat2\sunshine.cert", isolated);
        Assert.Contains("keyboard = enabled", isolated);
        Assert.Contains("mouse = enabled", isolated);
        Assert.Contains("controller = enabled", isolated);
    }

    [Fact]
    public void PortAllocator_ListCandidatesAndDescribePortBlock_WorkProperly()
    {
        var allocator = new PortAllocator(new FakeNetworkInspector([48989, 48990]));
        var candidates = allocator.ListCandidates(48989, count: 5);
        Assert.Equal(5, candidates.Count);
        Assert.Contains(candidates, c => c.BasePort == 48989 && c.IsCurrent && !c.IsAllFree && c.BusyCount == 2);
        Assert.Contains(candidates, c => c.BasePort == 49089 && c.IsAllFree && !c.OverlapsApollo);

        var descriptions = PortAllocator.DescribePortBlock(new StreamingPortBlock(48989));
        Assert.Equal(7, descriptions.Count);
        Assert.Contains(descriptions, d => d.Port == 48989 && d.Protocol == "TCP" && d.Purpose.Contains("Moonlight"));
        Assert.Contains(descriptions, d => d.Port == 48990 && d.Protocol == "TCP" && d.Purpose.Contains("PIN UI"));
    }

    [Fact]
    public void SunshineHostManager_ResetWebUiCredentials_PreservesPairings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"twinseat-creds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credsPath = Path.Combine(tempDir, "sunshine_credentials.json");
            var statePath = Path.Combine(tempDir, "sunshine_state.json");
            File.WriteAllText(credsPath, """{"username":"admin","password":"hash"}""");
            File.WriteAllText(statePath, """{"root":{"uniqueid":"ABC-123","named_devices":[{"name":"Laptop"}],"username":"admin","password":"hash","salt":"xyz"}}""");

            var res = SunshineHostManager.ResetWebUiCredentials(new AppConfig { SunshineDirectory = tempDir });
            Assert.True(res.IsSuccess);
            Assert.Equal(2, res.Value);
            Assert.False(File.Exists(credsPath));

            var updated = File.ReadAllText(statePath);
            Assert.DoesNotContain("\"username\"", updated);
            Assert.DoesNotContain("\"password\"", updated);
            Assert.DoesNotContain("\"salt\"", updated);
            Assert.Contains("ABC-123", updated);
            Assert.Contains("Laptop", updated);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CliProfileIsolationProvider_ReplacesProfileDirPlaceholder()
    {
        var provider = new CliProfileIsolationProvider();
        var spec = new AppProfileSpec("chrome", "Google Chrome", AppIsolationMode.CliProfile, "chrome.exe", "--user-data-dir=\"{profileDir}\"");
        var args = provider.BuildArguments(spec, @"C:\Data\Profiles");

        Assert.Equal(@"--user-data-dir=""C:\Data\Profiles\chrome""", args);
        Assert.True(provider.Supports(AppIsolationMode.CliProfile));
        Assert.True(provider.Supports(AppIsolationMode.NativeDirect));
        Assert.False(provider.Supports(AppIsolationMode.SandboxieFuture));
    }

    [Fact]
    public void GitHubReleaseUpdater_ComparesVersionsAndParsesSha256()
    {
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("0.1.0", "v0.2.0"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("v0.1.0", "0.1.1"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("0.2.0", "0.2.0"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("1.0.0", "0.9.9"));

        const string sample = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  TwinSeat.exe\n";
        Assert.Equal(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            GitHubReleaseUpdater.ParseExpectedSha256(sample, "TwinSeat.exe"));
    }
}
