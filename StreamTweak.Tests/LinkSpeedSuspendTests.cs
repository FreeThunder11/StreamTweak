using System.Net;
using Xunit;

namespace StreamTweak.Tests;

public sealed class LinkSpeedSuspendTests
{
    private sealed class MemoryStore : ILinkSpeedStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public string Get(string key, string fallback) => _values.TryGetValue(key, out var v) ? v : fallback;
        public bool GetBool(string key, bool fallback) => _values.TryGetValue(key, out var v) ? bool.Parse(v) : fallback;
        public void Set(string key, string value) => _values[key] = value;
        public void Set(string key, bool value) => _values[key] = value.ToString();
    }

    private sealed class FakeEnv : ILinkSpeedEnvironment
    {
        private static readonly List<LinkSpeedOption> Options = new()
        {
            new LinkSpeedOption(2500, true, "Auto Negotiation", "0"),
            new LinkSpeedOption(1000, true, "1.0 Gbps Full Duplex", "6"),
        };

        public long SpeedMbps { get; set; } = 2500;
        public string SettingValue { get; set; } = "0";
        public DateTime UtcNow { get; set; } = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        public List<string> AppliedValues { get; } = new();

        public long GetCurrentMbps(string adapter) => SpeedMbps;
        public List<LinkSpeedOption> GetSupportedSpeedOptions(string adapter) => Options;
        public LinkSpeedOption? GetCurrentSpeedSetting(string adapter) =>
            Options.FirstOrDefault(o => o.RegistryValue == SettingValue);
        public List<string> GetManageableAdapterNames() => new() { "Ethernet 2" };

        public bool Apply(string adapter, string registryValue)
        {
            AppliedValues.Add(registryValue);
            SettingValue = registryValue;
            SpeedMbps = registryValue == "6" ? 1000 : 2500;
            return true;
        }

        public bool IsOnManagedAdapter(string adapter, IPAddress local) => true;

        public Task Delay(int milliseconds)
        {
            UtcNow = UtcNow.AddMilliseconds(milliseconds);
            return Task.CompletedTask;
        }

        public IDisposable ScheduleOnce(TimeSpan delay, Action action) => new NoopDisposable();

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task RestoreBeforeSuspendAsync_DefersWhileSessionActive_ThenRestoresAfterSessionEnded()
    {
        var store = new MemoryStore();
        var env = new FakeEnv();
        using var manager = new LinkSpeedManager(store, env);

        Assert.Equal(SpeedRequestResult.Accepted, manager.RequestSpeed(1000, "ClientA", IPAddress.Loopback));
        var switchDeadline = DateTime.UtcNow.AddSeconds(5);
        while (manager.State == LinkSpeedState.Changing && DateTime.UtcNow < switchDeadline)
            await Task.Delay(10);
        Assert.True(manager.IsSwitched);
        Assert.Equal(LinkSpeedState.Idle, manager.State);

        manager.OnSessionStarted();

        // While SessionActive stays true (pre-fix sleep bug), suspend restore must refuse and defer.
        bool restoredWhileActive = await manager.RestoreBeforeSuspendAsync(TimeSpan.FromMilliseconds(200));
        Assert.False(restoredWhileActive);
        Assert.True(manager.IsSwitched);

        // Full teardown calls OnSessionEnded(), clearing SessionActive and firing the deferred restore.
        manager.OnSessionEnded();
        var restoreDeadline = DateTime.UtcNow.AddSeconds(5);
        while ((manager.IsSwitched || manager.State == LinkSpeedState.Changing) && DateTime.UtcNow < restoreDeadline)
            await Task.Delay(10);

        Assert.False(manager.IsSwitched);
        Assert.Equal(LinkSpeedState.Idle, manager.State);
        Assert.Equal(2500, env.SpeedMbps);
        Assert.Contains("0", env.AppliedValues);
    }
}
