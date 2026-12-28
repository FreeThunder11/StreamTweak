using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StreamTweak.Tests
{
    public sealed class VirtualMicProvisionerTests
    {
        private sealed class FakeMicBackend : IMicAudioBackend
        {
            public List<MicAudioEndpoint> RenderEndpoints { get; } = new();
            public List<MicAudioEndpoint> CaptureEndpoints { get; } = new();
            public SteamMicConfigState? SteamConfig { get; set; }
            public Func<int>? OnTryEnable { get; set; }
            public int TryEnableCalls { get; private set; }
            public List<string> FormatUpdatedDeviceIds { get; } = new();
            public List<string> ExclusiveDisabledDeviceIds { get; } = new();
            public List<(string Id, float Db)> GainUpdated { get; } = new();

            public IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints() => RenderEndpoints;
            public IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints() => CaptureEndpoints;

            public int TryEnableDisabledVirtualMic()
            {
                TryEnableCalls++;
                return OnTryEnable?.Invoke() ?? 0;
            }

            public IDisposable? OpenRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault, out string? error)
            {
                error = null;
                return null;
            }

            public DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId) => null;
            public void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot) { }

            public SteamMicConfigState? InspectSteamStreamingMicrophone() => SteamConfig;

            public bool TrySetEndpointDeviceFormat(string deviceId, int channels, int sampleRate, int bitsPerSample, uint channelMask, out string error)
            {
                error = "";
                FormatUpdatedDeviceIds.Add(deviceId);
                if (SteamConfig == null)
                {
                    error = "missing state";
                    return false;
                }
                var updated = new AudioEndpointFormat(channels, sampleRate, bitsPerSample, IsPcm: true, channelMask);
                if (string.Equals(SteamConfig.RenderId, deviceId, StringComparison.OrdinalIgnoreCase))
                    SteamConfig = SteamConfig with { RenderFormat = updated };
                else if (string.Equals(SteamConfig.CaptureId, deviceId, StringComparison.OrdinalIgnoreCase))
                    SteamConfig = SteamConfig with { CaptureFormat = updated };
                return true;
            }

            public bool TryDisableExclusiveMode(string deviceId, out string error)
            {
                error = "";
                ExclusiveDisabledDeviceIds.Add(deviceId);
                if (SteamConfig != null)
                {
                    if (string.Equals(SteamConfig.RenderId, deviceId, StringComparison.OrdinalIgnoreCase))
                        SteamConfig = SteamConfig with { RenderExclusiveAllowed = false };
                    else if (string.Equals(SteamConfig.CaptureId, deviceId, StringComparison.OrdinalIgnoreCase))
                        SteamConfig = SteamConfig with { CaptureExclusiveAllowed = false };
                }
                return true;
            }

            public bool TrySetCaptureGainDb(string captureDeviceId, float targetDb, out float? previousDb, out string error)
            {
                error = "";
                previousDb = SteamConfig?.CaptureGainDb;
                GainUpdated.Add((captureDeviceId, targetDb));
                if (SteamConfig != null)
                    SteamConfig = SteamConfig with { CaptureGainDb = targetDb };
                return true;
            }

            public VirtualMicVolumeReport EnsureVirtualMicLevels(MicAudioEndpoint renderEndpoint, MicAudioEndpoint? captureEndpoint) =>
                new(false, default, default, null, null);
            public EndpointDiagnosticSnapshot? InspectEndpoint(string deviceId) => null;
            public float? ReadEndpointPeak(string deviceId) => null;
            public DefaultCaptureState GetDefaultCaptureState() => default;
            public bool IsSonarRunning() => false;
            public LoopbackTestResult RunLoopbackTest(MicAudioEndpoint renderEndpoint, MicAudioEndpoint captureEndpoint) =>
                new(LoopbackTestStatus.Failed, renderEndpoint.Name, captureEndpoint.Name, 0f, null, 0, "not supported");
        }

        private static SteamMicConfigState ReadySteamConfig(string rId = "r-steam", string cId = "c-steam")
        {
            var target = new AudioEndpointFormat(2, 48000, 32, IsPcm: true, 0x3);
            return new SteamMicConfigState(rId, "Speakers (Steam Streaming Microphone)", cId, "Microphone (Steam Streaming Microphone)",
                target, target, RenderExclusiveAllowed: false, CaptureExclusiveAllowed: false, CaptureGainDb: 0.0f);
        }

        private sealed class FakePlatform : IVirtualMicPlatform
        {
            public string? SteamInfPath { get; set; }
            public Func<string, string, (bool Ok, bool Reboot, string Error)>? OnInstallSteam { get; set; }
            public Func<string, string, long, Task>? OnDownloadVbCable { get; set; }
            public Func<string, IReadOnlyList<string>, (bool Ok, string Detail)>? OnVerifySignature { get; set; }
            public Func<string, string, string, int>? OnRunInstaller { get; set; }

            public int FindSteamCalls { get; private set; }
            public int InstallSteamCalls { get; private set; }
            public int RestartAudioCalls { get; private set; }
            public int DownloadCalls { get; private set; }
            public int VerifyCalls { get; private set; }
            public int RunInstallerCalls { get; private set; }
            public List<string> DeletedDirs { get; } = new();
            public string? LastTempDir { get; private set; }

            public string? FindSteamMicInfPath()
            {
                FindSteamCalls++;
                return SteamInfPath;
            }

            public bool TryInstallSteamMicDriver(string infPath, string hardwareId, CancellationToken ct, out bool rebootRequired, out string error)
            {
                InstallSteamCalls++;
                var res = OnInstallSteam?.Invoke(infPath, hardwareId) ?? (false, false, "not configured");
                rebootRequired = res.Reboot;
                error = res.Error;
                return res.Ok;
            }

            public bool RestartAudioResult { get; set; } = true;

            public bool TryRestartWindowsAudioServices(CancellationToken ct, out string error)
            {
                RestartAudioCalls++;
                error = RestartAudioResult ? "" : "service restart failed";
                return RestartAudioResult;
            }

            public Task DownloadVbCableZipAsync(string url, string destZipPath, long maxBytes, CancellationToken ct)
            {
                DownloadCalls++;
                return OnDownloadVbCable != null
                    ? OnDownloadVbCable(url, destZipPath, maxBytes)
                    : Task.CompletedTask;
            }

            public bool VerifyAuthenticodeSignature(string filePath, IReadOnlyList<string> expectedSubjectSubstrings, out string detail)
            {
                VerifyCalls++;
                var res = OnVerifySignature?.Invoke(filePath, expectedSubjectSubstrings) ?? (false, "unsigned");
                detail = res.Detail;
                return res.Ok;
            }

            public int RunInstallerProcess(string exePath, string arguments, string workingDirectory, int timeoutMs, CancellationToken ct)
            {
                RunInstallerCalls++;
                return OnRunInstaller?.Invoke(exePath, arguments, workingDirectory) ?? 0;
            }

            public string CreateSecureTempDirectory()
            {
                string dir = Path.Combine(Path.GetTempPath(), "StreamTweakTests_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                LastTempDir = dir;
                return dir;
            }

            public void SafeDeleteDirectory(string path)
            {
                DeletedDirs.Add(path);
                try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
            }

            public Task DelayAsync(int milliseconds, CancellationToken ct) => Task.CompletedTask;
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "StreamTweakTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void WriteValidZip(string zipPath, params (string Name, byte[] Data)[] entries)
        {
            using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
            foreach (var (name, data) in entries)
            {
                var e = zip.CreateEntry(name);
                using var s = e.Open();
                s.Write(data, 0, data.Length);
            }
        }

        private static string WriteSteamInfPackage(string dir)
        {
            string inf = Path.Combine(dir, "SteamStreamingMicrophone.inf");
            File.WriteAllText(inf, """
                [Version]
                Signature="$WINDOWS NT$"
                CatalogFile=SteamStreamingMicrophone.cat

                [Manufacturer]
                %MfgName%=Valve,NTamd64

                [Valve.NTamd64]
                %DeviceName%=SteamMicInstall, ROOT\SteamStreamingMicrophone ; comment

                [Strings]
                MfgName="Valve Corporation"
                DeviceName="Steam Streaming Microphone"
                """);
            File.WriteAllBytes(Path.Combine(dir, "SteamStreamingMicrophone.cat"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(dir, "SteamStreamingMicrophone.sys"), new byte[] { 1 });
            return inf;
        }

        [Fact]
        public void ParseHardwareIdFromInf_ParsesSteamAndVbCable_RejectsX86OnlyAndEmpty()
        {
            string steamInf = """
                [Manufacturer]
                %Valve%=ValveMfg,NTx86,NTamd64

                [ValveMfg.NTx86]
                %Desc%=Inst, ROOT\WrongX86

                [ValveMfg.NTamd64]
                %Desc%=Inst, ROOT\SteamStreamingMicrophone ; trailing comment

                [Strings]
                Valve="Valve"
                Desc="Steam Streaming Microphone"
                """;
            Assert.Equal(@"ROOT\SteamStreamingMicrophone", VirtualMicProvisioner.ParseHardwareIdFromInf(steamInf));

            string vbCableStyleInf = """
                [Manufacturer]
                %ManufacturerName%=VBAudioVACWDM,NTamd64.10.0...16299,NTARM64.10.0...16299

                [VBAudioVACWDM.NTamd64.10.0...16299]
                %DeviceName%=VBCableInst.NTamd64,%HardwareId%

                [Strings]
                ManufacturerName="VB-Audio Software"
                DeviceName="VB-Audio Virtual Cable"
                HardwareId="VBAudioVACWDM"
                """;
            Assert.Equal("VBAudioVACWDM", VirtualMicProvisioner.ParseHardwareIdFromInf(vbCableStyleInf));

            string x86Only = """
                [Manufacturer]
                %Valve%=ValveMfg,NTx86

                [ValveMfg.NTx86]
                %Desc%=Inst, ROOT\OnlyX86
                """;
            Assert.Null(VirtualMicProvisioner.ParseHardwareIdFromInf(x86Only));
            Assert.Null(VirtualMicProvisioner.ParseHardwareIdFromInf(""));
            Assert.Null(VirtualMicProvisioner.ParseHardwareIdFromInf("[Version]\nSignature=\"$WINDOWS NT$\""));
        }

        [Fact]
        public void HasRequiredInfCompanionFiles_RequiresCatalogAndSys()
        {
            string dir = CreateTempDir();
            try
            {
                string inf = WriteSteamInfPackage(dir);
                Assert.True(VirtualMicProvisioner.HasRequiredInfCompanionFiles(inf));

                File.Delete(Path.Combine(dir, "SteamStreamingMicrophone.sys"));
                Assert.False(VirtualMicProvisioner.HasRequiredInfCompanionFiles(inf));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Provision_AlreadyReady_PerformsNoActions()
        {
            // Configured Steam Streaming Microphone
            var backend = new FakeMicBackend { SteamConfig = ReadySteamConfig() };
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
            var platform = new FakePlatform();

            var prov = new VirtualMicProvisioner(backend, platform);
            var res = await prov.ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.AlreadyReady, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal(0, backend.TryEnableCalls);
            Assert.Empty(backend.FormatUpdatedDeviceIds);
            Assert.Equal(0, platform.RestartAudioCalls);
            Assert.Equal(0, platform.FindSteamCalls);
            Assert.Equal(0, platform.DownloadCalls);

            // VB-CABLE already ready
            var cableBackend = new FakeMicBackend();
            cableBackend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
            cableBackend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
            var cableRes = await new VirtualMicProvisioner(cableBackend, platform).ProvisionAsync(allowVbCable: true);
            Assert.Equal(VirtualMicProvisionStatus.AlreadyReady, cableRes.Status);
            Assert.Equal(0, platform.RestartAudioCalls);
        }

        [Fact]
        public void SteamMicNeedsConfiguration_DetectsAllRawDefaultsAndMismatches()
        {
            var ready = ReadySteamConfig();
            Assert.False(VirtualMicProvisioner.SteamMicNeedsConfiguration(ready));
            Assert.False(VirtualMicProvisioner.SteamMicNeedsConfiguration(ready with { CaptureGainDb = 1.0f }));
            Assert.False(VirtualMicProvisioner.SteamMicNeedsConfiguration(ready with { CaptureGainDb = null }));

            // 8ch render
            var ch8 = ready with { RenderFormat = new AudioEndpointFormat(8, 48000, 32, true, 0x63F) };
            Assert.True(VirtualMicProvisioner.SteamMicNeedsConfiguration(ch8));
            Assert.Contains("8ch", VirtualMicProvisioner.DescribeSteamMicIssues(ch8));

            // 16-bit vs 32-bit mismatch
            var bitMismatch = ready with { RenderFormat = new AudioEndpointFormat(2, 48000, 16, true, 0x3) };
            Assert.True(VirtualMicProvisioner.SteamMicNeedsConfiguration(bitMismatch));
            Assert.True(bitMismatch.RenderFormatNeedsFix);
            Assert.False(bitMismatch.CaptureFormatNeedsFix);

            // 44.1 kHz vs 48 kHz mismatch
            var rateMismatch = ready with { CaptureFormat = new AudioEndpointFormat(2, 44100, 32, true, 0x3) };
            Assert.True(VirtualMicProvisioner.SteamMicNeedsConfiguration(rateMismatch));

            // Exclusive mode on
            Assert.True(VirtualMicProvisioner.SteamMicNeedsConfiguration(ready with { RenderExclusiveAllowed = true }));
            Assert.True(VirtualMicProvisioner.SteamMicNeedsConfiguration(ready with { CaptureExclusiveAllowed = true }));

            // +30 dB capture gain
            var gainBoost = ready with { CaptureGainDb = 30.0f };
            Assert.True(VirtualMicProvisioner.SteamMicNeedsConfiguration(gainBoost));
            Assert.Contains("30.0 dB", VirtualMicProvisioner.DescribeSteamMicIssues(gainBoost));
        }

        [Fact]
        public async Task Provision_ActiveSteamMicNeedsConfig_ConfiguresOnlyDifferingEndpointAndRestartsOnce()
        {
            var backend = new FakeMicBackend
            {
                SteamConfig = new SteamMicConfigState(
                    "r-steam",
                    "Speakers (Steam Streaming Microphone)",
                    "c-steam",
                    "Microphone (Steam Streaming Microphone)",
                    new AudioEndpointFormat(8, 48000, 32, true, 0x63F),
                    new AudioEndpointFormat(2, 48000, 32, true, 0x3), // already target — must NOT call SetDeviceFormat!
                    RenderExclusiveAllowed: true,
                    CaptureExclusiveAllowed: true,
                    CaptureGainDb: 30.0f),
            };
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
            var platform = new FakePlatform();

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.ConfiguredSteamMic, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal(new[] { "r-steam" }, backend.FormatUpdatedDeviceIds);
            Assert.Equal(1, platform.RestartAudioCalls);
            Assert.Equal(new[] { "r-steam", "c-steam" }, backend.ExclusiveDisabledDeviceIds);
            Assert.Single(backend.GainUpdated);
            Assert.Equal(0.0f, backend.GainUpdated[0].Db);
            Assert.False(backend.SteamConfig!.NeedsConfiguration);
        }

        [Fact]
        public async Task Provision_ActiveSteamMicOnlyExclusiveAndGain_DoesNotRestartAudioServices()
        {
            var backend = new FakeMicBackend
            {
                SteamConfig = ReadySteamConfig() with
                {
                    RenderExclusiveAllowed = true,
                    CaptureGainDb = 24.0f,
                },
            };
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
            var platform = new FakePlatform();

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.ConfiguredSteamMic, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Empty(backend.FormatUpdatedDeviceIds);
            Assert.Equal(0, platform.RestartAudioCalls);
            Assert.Equal(new[] { "r-steam" }, backend.ExclusiveDisabledDeviceIds);
            Assert.Single(backend.GainUpdated);
        }

        [Fact]
        public async Task Provision_ActiveSteamMicConfigFails_ReturnsFailedWithoutDownloadingVbCable()
        {
            var backend = new FakeMicBackend
            {
                SteamConfig = ReadySteamConfig() with
                {
                    RenderFormat = new AudioEndpointFormat(8, 48000, 16, true, 0x63F),
                },
            };
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
            var platform = new FakePlatform { RestartAudioResult = false };

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.Failed, res.Status);
            Assert.Equal(1, res.ExitCode);
            Assert.Equal(1, platform.RestartAudioCalls);
            Assert.Equal(0, platform.DownloadCalls);
        }

        [Fact]
        public async Task Provision_OrphanSteamRenderWithPairedVbCable_SelectsVbCableAsAlreadyReady()
        {
            var backend = new FakeMicBackend();
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
            var platform = new FakePlatform();

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.AlreadyReady, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal("CABLE Input (VB-Audio Virtual Cable)", res.DeviceName);
            Assert.Equal(0, platform.RestartAudioCalls);
            Assert.Equal(0, platform.DownloadCalls);
        }

        [Fact]
        public async Task Provision_ActiveRenderWithDisabledCapture_EnablesCaptureInsteadOfAlreadyReady()
        {
            var backend = new FakeMicBackend();
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
            backend.OnTryEnable = () =>
            {
                backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
                return 1;
            };
            var platform = new FakePlatform();

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.EnabledExisting, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal(1, backend.TryEnableCalls);
            Assert.Equal(0, platform.FindSteamCalls);
            Assert.Equal(0, platform.DownloadCalls);
        }

        [Fact]
        public async Task Provision_EnabledExisting_EnablesDisabledVirtualMic()
        {
            var backend = new FakeMicBackend();
            backend.OnTryEnable = () =>
            {
                backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
                backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
                return 1;
            };
            var platform = new FakePlatform();

            var prov = new VirtualMicProvisioner(backend, platform);
            var res = await prov.ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.EnabledExisting, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal(1, backend.TryEnableCalls);
            Assert.Equal(0, platform.FindSteamCalls);
            Assert.Equal(0, platform.DownloadCalls);
        }

        [Fact]
        public async Task Provision_InstalledSteamMic_DoesNotFallbackToVbCable()
        {
            string dir = CreateTempDir();
            try
            {
                string inf = WriteSteamInfPackage(dir);
                var backend = new FakeMicBackend();
                var platform = new FakePlatform
                {
                    SteamInfPath = inf,
                    OnInstallSteam = (_, hwid) =>
                    {
                        Assert.Equal(@"ROOT\SteamStreamingMicrophone", hwid);
                        backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
                        backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
                        backend.SteamConfig = new SteamMicConfigState(
                            "r-steam", "Speakers (Steam Streaming Microphone)",
                            "c-steam", "Microphone (Steam Streaming Microphone)",
                            new AudioEndpointFormat(8, 48000, 16, true, 0x63F),
                            new AudioEndpointFormat(2, 44100, 32, true, 0x3),
                            RenderExclusiveAllowed: true,
                            CaptureExclusiveAllowed: true,
                            CaptureGainDb: 30.0f);
                        return (true, false, "");
                    },
                };

                var prov = new VirtualMicProvisioner(backend, platform);
                var res = await prov.ProvisionAsync(allowVbCable: true);

                Assert.Equal(VirtualMicProvisionStatus.InstalledSteamMic, res.Status);
                Assert.Equal(0, res.ExitCode);
                Assert.Equal(1, platform.InstallSteamCalls);
                Assert.Equal(0, platform.DownloadCalls);
                Assert.Equal(new[] { "r-steam", "c-steam" }, backend.FormatUpdatedDeviceIds);
                Assert.Equal(1, platform.RestartAudioCalls);
                Assert.False(backend.SteamConfig!.NeedsConfiguration);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Provision_SteamInstallFails_FallsBackToVbCableWhenAllowed()
        {
            string dir = CreateTempDir();
            try
            {
                string inf = WriteSteamInfPackage(dir);
                var backend = new FakeMicBackend();
                var platform = new FakePlatform
                {
                    SteamInfPath = inf,
                    OnInstallSteam = (_, _) => (false, false, "driver error"),
                    OnDownloadVbCable = (_, dest, _) =>
                    {
                        WriteValidZip(dest, ("VBCABLE_Setup_x64.exe", new byte[] { 0x4D, 0x5A }));
                        return Task.CompletedTask;
                    },
                    OnVerifySignature = (_, _) => (true, "O=VB-Audio Software"),
                    OnRunInstaller = (_, args, _) =>
                    {
                        Assert.Equal("-h -i", args);
                        backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
                        backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
                        return 0;
                    },
                };

                var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true);
                Assert.Equal(VirtualMicProvisionStatus.InstalledVbCable, res.Status);
                Assert.Equal(0, res.ExitCode);
                Assert.Equal(1, platform.InstallSteamCalls);
                Assert.Equal(1, platform.DownloadCalls);
                Assert.Single(platform.DeletedDirs);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Provision_SteamUnexpectedHardwareId_RejectedWithoutInstalling()
        {
            string dir = CreateTempDir();
            try
            {
                string inf = Path.Combine(dir, "SteamStreamingMicrophone.inf");
                File.WriteAllText(inf, """
                    [Manufacturer]
                    %MfgName%=Valve,NTamd64

                    [Valve.NTamd64]
                    %DeviceName%=Inst, ROOT\OtherDriver

                    [Strings]
                    MfgName="Valve"
                    DeviceName="Other"
                    """);

                var backend = new FakeMicBackend();
                var platform = new FakePlatform { SteamInfPath = inf };
                var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: false);

                Assert.Equal(VirtualMicProvisionStatus.Failed, res.Status);
                Assert.Equal(1, res.ExitCode);
                Assert.Equal(0, platform.InstallSteamCalls);
                Assert.Contains("Unexpected Hardware ID", res.Reason);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Provision_SteamMicNeedsReboot_Returns3010WithoutInstallingVbCable()
        {
            string dir = CreateTempDir();
            try
            {
                string inf = WriteSteamInfPackage(dir);
                var backend = new FakeMicBackend();
                var platform = new FakePlatform
                {
                    SteamInfPath = inf,
                    OnInstallSteam = (_, _) => (true, true, ""),
                };

                var prov = new VirtualMicProvisioner(backend, platform);
                var res = await prov.ProvisionAsync(allowVbCable: true);

                Assert.Equal(VirtualMicProvisionStatus.RebootRequired, res.Status);
                Assert.Equal(3010, res.ExitCode);
                Assert.Equal(0, platform.DownloadCalls);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Provision_VbCable_InstalledAndRebootRequired_AndTempCleaned()
        {
            var backend = new FakeMicBackend();
            var platform = new FakePlatform
            {
                OnDownloadVbCable = (_, dest, _) =>
                {
                    WriteValidZip(dest, ("VBCABLE_Setup_x64.exe", new byte[] { 0x4D, 0x5A }));
                    return Task.CompletedTask;
                },
                OnVerifySignature = (_, _) => (true, "O=BUREL VINCENT Entrepreneur individuel"),
                OnRunInstaller = (_, args, _) =>
                {
                    Assert.Equal("-h -i", args);
                    backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
                    backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
                    return 0;
                },
            };

            var prov = new VirtualMicProvisioner(backend, platform);
            var installed = await prov.ProvisionAsync(allowVbCable: true);

            Assert.Equal(VirtualMicProvisionStatus.InstalledVbCable, installed.Status);
            Assert.Equal(0, installed.ExitCode);
            Assert.Single(platform.DeletedDirs);
            Assert.False(Directory.Exists(platform.LastTempDir));

            // Reboot required when installer returns 0/3010 but endpoint is not yet active.
            var backend2 = new FakeMicBackend();
            var platform2 = new FakePlatform
            {
                OnDownloadVbCable = (_, dest, _) =>
                {
                    WriteValidZip(dest, ("VBCABLE_Setup_x64.exe", new byte[] { 0x4D, 0x5A }));
                    return Task.CompletedTask;
                },
                OnVerifySignature = (_, _) => (true, "O=VB-Audio Software"),
                OnRunInstaller = (_, _, _) => 3010,
            };

            var reboot = await new VirtualMicProvisioner(backend2, platform2).ProvisionAsync(allowVbCable: true);
            Assert.Equal(VirtualMicProvisionStatus.RebootRequired, reboot.Status);
            Assert.Equal(3010, reboot.ExitCode);
            Assert.Single(platform2.DeletedDirs);
        }

        [Fact]
        public async Task Provision_SkippedAndFailed_PathsAndUnsignedInstallerRejected()
        {
            var backend = new FakeMicBackend();

            // Skipped when Steam INF missing and VB-CABLE disabled (also exercises sync Provision wrapper).
            var skipPlatform = new FakePlatform();
            var skipped = new VirtualMicProvisioner(backend, skipPlatform).Provision(allowVbCable: false);
            Assert.Equal(VirtualMicProvisionStatus.Skipped, skipped.Status);
            Assert.Equal(2, skipped.ExitCode);

            // Failed when Steam INF install fails and VB-CABLE disabled.
            string infDir = CreateTempDir();
            try
            {
                string inf = WriteSteamInfPackage(infDir);
                var steamFailPlatform = new FakePlatform
                {
                    SteamInfPath = inf,
                    OnInstallSteam = (_, _) => (false, false, "access denied"),
                };
                var steamFailed = await new VirtualMicProvisioner(backend, steamFailPlatform).ProvisionAsync(allowVbCable: false);
                Assert.Equal(VirtualMicProvisionStatus.Failed, steamFailed.Status);
                Assert.Equal(1, steamFailed.ExitCode);
            }
            finally
            {
                try { Directory.Delete(infDir, recursive: true); } catch { }
            }

            // Unsigned/untrusted VB-CABLE installer must NEVER be launched and temp dir must be cleaned.
            var unsignedPlatform = new FakePlatform
            {
                OnDownloadVbCable = (_, dest, _) =>
                {
                    WriteValidZip(dest, ("VBCABLE_Setup_x64.exe", new byte[] { 0x4D, 0x5A }));
                    return Task.CompletedTask;
                },
                OnVerifySignature = (_, _) => (false, "WinVerifyTrust failed (0x800B0100)"),
                OnRunInstaller = (_, _, _) => throw new InvalidOperationException("must not execute unsigned installer"),
            };
            var rejected = await new VirtualMicProvisioner(backend, unsignedPlatform).ProvisionAsync(allowVbCable: true);
            Assert.Equal(VirtualMicProvisionStatus.Failed, rejected.Status);
            Assert.Equal(1, rejected.ExitCode);
            Assert.Equal(1, unsignedPlatform.VerifyCalls);
            Assert.Equal(0, unsignedPlatform.RunInstallerCalls);
            Assert.Single(unsignedPlatform.DeletedDirs);
            Assert.False(Directory.Exists(unsignedPlatform.LastTempDir));
        }

        [Theory]
        [InlineData("../evil.exe")]
        [InlineData(@"..\evil.exe")]
        [InlineData("/abs/evil.exe")]
        [InlineData(@"C:\evil.exe")]
        public void ExtractZipSafely_RejectsZipSlipEntries(string entryName)
        {
            string root = CreateTempDir();
            try
            {
                string zipPath = Path.Combine(root, "bad.zip");
                string destDir = Path.Combine(root, "out");
                WriteValidZip(zipPath, (entryName, new byte[] { 1, 2, 3 }));

                Assert.Throws<InvalidDataException>(() => VirtualMicProvisioner.ExtractZipSafely(zipPath, destDir));
                Assert.False(File.Exists(Path.Combine(root, "evil.exe")));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ExtractZipSafely_EnforcesSizeLimit_AndExtractsValidArchive()
        {
            string root = CreateTempDir();
            try
            {
                string bigZip = Path.Combine(root, "big.zip");
                WriteValidZip(bigZip, ("payload.bin", new byte[1024]));
                Assert.Throws<InvalidDataException>(() =>
                    VirtualMicProvisioner.ExtractZipSafely(bigZip, Path.Combine(root, "bigout"), maxTotalBytes: 128));

                string okZip = Path.Combine(root, "ok.zip");
                string okOut = Path.Combine(root, "okout");
                WriteValidZip(okZip, ("sub/file.txt", new byte[] { 65, 66, 67 }));
                VirtualMicProvisioner.ExtractZipSafely(okZip, okOut);
                Assert.Equal(new byte[] { 65, 66, 67 }, File.ReadAllBytes(Path.Combine(okOut, "sub", "file.txt")));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Win32InteropStructs_HaveExpectedX64Sizes()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
            Assert.Equal(32, Marshal.SizeOf<WindowsVirtualMicPlatform.SP_DEVINFO_DATA>());
            Assert.Equal(8, Marshal.SizeOf<WindowsVirtualMicPlatform.SP_CLASSINSTALL_HEADER>());
            Assert.Equal(20, Marshal.SizeOf<WindowsVirtualMicPlatform.SP_PROPCHANGE_PARAMS>());
            Assert.Equal(32, Marshal.SizeOf<WindowsVirtualMicPlatform.WINTRUST_FILE_INFO>());
            Assert.Equal(88, Marshal.SizeOf<WindowsVirtualMicPlatform.WINTRUST_DATA>());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(@"\\server\share\Steam")]
        [InlineData(@"drivers\x64")]
        public void IsSafeLocalFixedPath_RejectsUncRelativeAndEmpty(string? path)
        {
            Assert.False(VirtualMicProvisioner.IsSafeLocalFixedPath(path));
        }

        [Fact]
        public void CreateSecureTempDirectory_SetsAdminOnlyAcl()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

            var platform = new WindowsVirtualMicPlatform();
            string dir = platform.CreateSecureTempDirectory();
            try
            {
                Assert.True(Directory.Exists(dir));
                DirectorySecurity sec = new DirectoryInfo(dir).GetAccessControl();
                Assert.True(sec.AreAccessRulesProtected);

                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                Assert.NotEmpty(rules);
                foreach (FileSystemAccessRule rule in rules)
                {
                    Assert.True(rule.IdentityReference.Equals(systemSid) || rule.IdentityReference.Equals(adminsSid),
                        $"Unexpected ACL SID: {rule.IdentityReference.Value}");
                }
            }
            finally
            {
                platform.SafeDeleteDirectory(dir);
            }
        }

        [Fact]
        public void WinVerifyTrust_RejectsUnsignedBinary_AndChecksPublisherSubject()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

            string tempDir = CreateTempDir();
            try
            {
                string fakeExe = Path.Combine(tempDir, "unsigned.exe");
                File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

                bool unsignedOk = WindowsVirtualMicPlatform.VerifyAuthenticodeSignatureStatic(
                    fakeExe, VirtualMicProvisioner.VbCableAllowedSigners, out string unsignedDetail);
                Assert.False(unsignedOk);
                Assert.NotEmpty(unsignedDetail);

                string? dotnetExe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(dotnetExe) && File.Exists(dotnetExe) &&
                    Path.GetFileName(dotnetExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    bool wrongPublisher = WindowsVirtualMicPlatform.VerifyAuthenticodeSignatureStatic(
                        dotnetExe, VirtualMicProvisioner.VbCableAllowedSigners, out string wrongDetail);
                    Assert.False(wrongPublisher);
                    Assert.Contains("Unexpected certificate subject", wrongDetail);

                    bool msOk = WindowsVirtualMicPlatform.VerifyAuthenticodeSignatureStatic(
                        dotnetExe, new[] { "Microsoft" }, out string msDetail);
                    Assert.True(msOk, msDetail);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Provision_ForceVbCable_InstallsVbCableEvenWhenSteamMicAlreadyReady()
        {
            var backend = new FakeMicBackend { SteamConfig = ReadySteamConfig() };
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));

            var platform = new FakePlatform
            {
                OnDownloadVbCable = (_, dest, _) =>
                {
                    WriteValidZip(dest, ("VBCABLE_Setup_x64.exe", new byte[] { 0x4D, 0x5A }));
                    return Task.CompletedTask;
                },
                OnVerifySignature = (_, _) => (true, "O=VB-Audio Software"),
                OnRunInstaller = (_, args, _) =>
                {
                    Assert.Equal("-h -i", args);
                    backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
                    backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
                    return 0;
                },
            };

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true, forceVbCable: true);
            Assert.Equal(VirtualMicProvisionStatus.InstalledVbCable, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal(1, platform.DownloadCalls);
            Assert.Equal(1, platform.RunInstallerCalls);
            Assert.Equal(0, platform.InstallSteamCalls);
            Assert.Single(platform.DeletedDirs);
        }

        [Fact]
        public async Task Provision_ForceVbCable_WhenVbCableAlreadyActive_ReturnsAlreadyReady()
        {
            var backend = new FakeMicBackend();
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
            backend.RenderEndpoints.Add(new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)"));
            backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)"));
            var platform = new FakePlatform();

            var res = await new VirtualMicProvisioner(backend, platform).ProvisionAsync(allowVbCable: true, forceVbCable: true);
            Assert.Equal(VirtualMicProvisionStatus.AlreadyReady, res.Status);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal("CABLE Input (VB-Audio Virtual Cable)", res.DeviceName);
            Assert.Equal(0, platform.DownloadCalls);
            Assert.Equal(0, platform.RunInstallerCalls);
        }
    }
}
