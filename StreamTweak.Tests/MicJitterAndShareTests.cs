using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Concentus;
using Concentus.Enums;
using Xunit;

namespace StreamTweak.Tests
{
    public sealed class MicJitterAndShareTests
    {
        private sealed class FakeMicAudioBackend : IMicAudioBackend
        {
            public List<MicAudioEndpoint> RenderEndpoints { get; set; } = new();
            public List<MicAudioEndpoint> CaptureEndpoints { get; set; } = new();
            public List<MicAudioEndpoint> DisabledRenderEndpoints { get; set; } = new();
            public List<MicAudioEndpoint> DisabledCaptureEndpoints { get; set; } = new();
            public int TryEnableCalls { get; private set; }
            public string? CurrentDefaultCaptureId { get; set; } = "c-headset";
            public List<string> SwitchedTo { get; } = new();
            public List<DefaultCaptureSnapshot> Restored { get; } = new();
            public Func<Span<short>, bool>? ActiveFillCallback { get; private set; }
            public int SinkDisposeCount { get; private set; }

            public IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints() => RenderEndpoints;
            public IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints() => CaptureEndpoints;

            public int TryEnableDisabledVirtualMic()
            {
                TryEnableCalls++;
                var rendersToEnable = DisabledRenderEndpoints.FindAll(ep => WasapiMicBackend.IsKnownVirtualMicEndpointName(ep.Name));
                foreach (var ep in rendersToEnable)
                {
                    DisabledRenderEndpoints.Remove(ep);
                    RenderEndpoints.Add(ep);
                }

                var capturesToEnable = DisabledCaptureEndpoints.FindAll(ep => WasapiMicBackend.IsKnownVirtualMicEndpointName(ep.Name));
                foreach (var ep in capturesToEnable)
                {
                    DisabledCaptureEndpoints.Remove(ep);
                    CaptureEndpoints.Add(ep);
                }

                return rendersToEnable.Count + capturesToEnable.Count;
            }

            public bool FailOpenRenderSink { get; set; }
            public string? FailOpenRenderSinkError { get; set; }
            public string? SyncEarlyFaultReason { get; set; }

            public IDisposable? OpenRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault, out string? error)
            {
                if (FailOpenRenderSink)
                {
                    error = FailOpenRenderSinkError;
                    return null;
                }
                error = null;
                ActiveFillCallback = fillPcmFrame;
                if (SyncEarlyFaultReason != null)
                    onFault(SyncEarlyFaultReason);
                return new FakeSink(() =>
                {
                    SinkDisposeCount++;
                    ActiveFillCallback = null;
                });
            }

            public SteamMicConfigState? InspectSteamStreamingMicrophone() => null;
            public bool TrySetEndpointDeviceFormat(string deviceId, int channels, int sampleRate, int bitsPerSample, uint channelMask, out string error)
            {
                error = "";
                return false;
            }
            public bool TryDisableExclusiveMode(string deviceId, out string error)
            {
                error = "";
                return false;
            }
            public bool TrySetCaptureGainDb(string captureDeviceId, float targetDb, out float? previousDb, out string error)
            {
                previousDb = null;
                error = "";
                return false;
            }

            public List<(MicAudioEndpoint Render, MicAudioEndpoint? Capture)> EnsureLevelsCalls { get; } = new();
            public DefaultCaptureState? ForcedDefaultCaptureState { get; set; }
            public bool SonarRunning { get; set; }
            public float? RenderPeakValue { get; set; } = 0.0f;
            public float? CapturePeakValue { get; set; } = 0.0f;
            public int LoopbackCalls { get; private set; }
            public LoopbackTestResult? NextLoopbackResult { get; set; }

            public VirtualMicVolumeReport EnsureVirtualMicLevels(MicAudioEndpoint renderEndpoint, MicAudioEndpoint? captureEndpoint)
            {
                EnsureLevelsCalls.Add((renderEndpoint, captureEndpoint));
                bool skipped = !WasapiMicBackend.IsKnownVirtualMicEndpointName(renderEndpoint.Name);
                return new VirtualMicVolumeReport(
                    skipped,
                    new AudioVolumeLevel(false, 1.0f, 0.0f),
                    new AudioVolumeLevel(false, 1.0f, 0.0f),
                    captureEndpoint != null ? new AudioVolumeLevel(false, 1.0f, 0.0f) : null,
                    captureEndpoint != null ? new AudioVolumeLevel(false, 1.0f, 0.0f) : null);
            }

            public EndpointDiagnosticSnapshot? InspectEndpoint(string deviceId)
            {
                var ep = RenderEndpoints.Find(e => e.Id == deviceId);
                if (string.IsNullOrEmpty(ep.Id)) ep = CaptureEndpoints.Find(e => e.Id == deviceId);
                return string.IsNullOrEmpty(ep.Id)
                    ? null
                    : new EndpointDiagnosticSnapshot(ep.Id, ep.Name, new AudioEndpointFormat(2, 48000, 32, true, 0x3), false, new AudioVolumeLevel(false, 1.0f, 0.0f));
            }

            public float? ReadEndpointPeak(string deviceId) =>
                RenderEndpoints.Exists(e => e.Id == deviceId) ? RenderPeakValue : CapturePeakValue;

            public DefaultCaptureState GetDefaultCaptureState()
            {
                if (ForcedDefaultCaptureState.HasValue) return ForcedDefaultCaptureState.Value;
                if (string.IsNullOrEmpty(CurrentDefaultCaptureId)) return default;
                var ep = CaptureEndpoints.Find(e => e.Id == CurrentDefaultCaptureId);
                string name = string.IsNullOrEmpty(ep.Id) ? CurrentDefaultCaptureId : ep.Name;
                var def = new MicAudioEndpoint(CurrentDefaultCaptureId, name);
                return new DefaultCaptureState(def, def);
            }

            public bool IsSonarRunning() => SonarRunning;

            public LoopbackTestResult RunLoopbackTest(MicAudioEndpoint renderEndpoint, MicAudioEndpoint captureEndpoint)
            {
                LoopbackCalls++;
                return NextLoopbackResult ?? new LoopbackTestResult(
                    LoopbackTestStatus.Passed,
                    renderEndpoint.Name,
                    captureEndpoint.Name,
                    0.25f,
                    -12.0,
                    14400,
                    "Loopback OK (-12.0 dB)");
            }

            public DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId)
            {
                if (string.Equals(CurrentDefaultCaptureId, captureDeviceId, StringComparison.OrdinalIgnoreCase))
                    return null;
                var prev = new DefaultCaptureSnapshot(CurrentDefaultCaptureId, CurrentDefaultCaptureId, CurrentDefaultCaptureId);
                SwitchedTo.Add(captureDeviceId);
                CurrentDefaultCaptureId = captureDeviceId;
                return prev;
            }

            public void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot)
            {
                Restored.Add(snapshot);
                CurrentDefaultCaptureId = snapshot.ConsoleId;
            }

            private sealed class FakeSink : IDisposable
            {
                private readonly Action _onDispose;
                public FakeSink(Action onDispose) => _onDispose = onDispose;
                public void Dispose() => _onDispose();
            }
        }

        private static byte[] EncodeSineOpusFrame(IOpusEncoder encoder, int sampleOffset)
        {
            short[] pcm = new short[MicShare.FrameSamples];
            for (int i = 0; i < pcm.Length; i++)
                pcm[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * (sampleOffset + i) / MicShare.SampleRate) * 10000);
            byte[] encoded = new byte[MicCrypto.MaxCiphertextSize];
            int n = encoder.Encode(pcm, MicShare.FrameSamples, encoded, encoded.Length);
            return encoded.AsSpan(0, n).ToArray();
        }

        [Fact]
        public void JitterBuffer_ClampsDelay_Reorders_HandlesFecPlcAndKeepalive()
        {
            Assert.Equal(2, new MicJitterBuffer(20).TargetFrames);
            Assert.Equal(8, new MicJitterBuffer(200).TargetFrames);

            var jb = new MicJitterBuffer(40); // 2 frames
            jb.Push(1, false, new byte[] { 1 });
            jb.PopFrame(out MicJitterAction a0, out _);
            Assert.Equal(MicJitterAction.Silence, a0); // still pre-buffering

            jb.Push(3, false, new byte[] { 3 });
            jb.PopFrame(out MicJitterAction a1, out byte[]? p1);
            Assert.Equal(MicJitterAction.DecodeVoice, a1);
            Assert.Equal(new byte[] { 1 }, p1);

            // seq 2 is missing while seq 3 is queued -> DecodeFec using seq 3
            jb.PopFrame(out MicJitterAction a2, out byte[]? p2);
            Assert.Equal(MicJitterAction.DecodeFec, a2);
            Assert.Equal(new byte[] { 3 }, p2);
            Assert.Equal(1, jb.PlcFrames);

            // seq 3 itself is still played normally
            jb.PopFrame(out MicJitterAction a3, out byte[]? p3);
            Assert.Equal(MicJitterAction.DecodeVoice, a3);
            Assert.Equal(new byte[] { 3 }, p3);

            // Missing frames with no successor -> PLC up to MaxConsecutivePlc, then Silence
            for (int i = 0; i < MicJitterBuffer.MaxConsecutivePlc; i++)
            {
                jb.PopFrame(out MicJitterAction plc, out _);
                Assert.Equal(MicJitterAction.ConcealPlc, plc);
            }
            jb.PopFrame(out MicJitterAction silenceAfterPlc, out _);
            Assert.Equal(MicJitterAction.Silence, silenceAfterPlc);

            // Keepalive must never trigger PLC or start playout
            long plcBefore = jb.PlcFrames;
            jb.Push(20, true, ReadOnlySpan<byte>.Empty);
            jb.PopFrame(out MicJitterAction keepAct, out _);
            Assert.Equal(MicJitterAction.Silence, keepAct);
            Assert.Equal(plcBefore, jb.PlcFrames);
        }

        [Fact]
        public void JitterBuffer_DropsOverflow()
        {
            var jb = new MicJitterBuffer(40);
            for (uint i = 1; i <= 20; i++)
                jb.Push(i, false, new byte[] { (byte)i });
            Assert.True(jb.PacketsDropped > 0);
        }

        [Fact]
        public void Concentus_PureManaged_RoundTripsVoipOpusAndPlc()
        {
            OpusCodecFactory.AttemptToUseNativeLibrary = false;
            using IOpusEncoder enc = OpusCodecFactory.CreateEncoder(MicShare.SampleRate, MicShare.Channels, OpusApplication.OPUS_APPLICATION_VOIP);
            enc.Bitrate = 64000;
            enc.UseInbandFEC = true;
            enc.PacketLossPercent = 10;

            using IOpusDecoder dec = OpusCodecFactory.CreateDecoder(MicShare.SampleRate, MicShare.Channels);
            byte[] frame1 = EncodeSineOpusFrame(enc, 0);
            byte[] frame2 = EncodeSineOpusFrame(enc, MicShare.FrameSamples);

            short[] outPcm = new short[MicShare.FrameSamples];
            int n1 = dec.Decode(frame1, outPcm, MicShare.FrameSamples, decode_fec: false);
            int nPlc = dec.Decode(ReadOnlySpan<byte>.Empty, outPcm, MicShare.FrameSamples, decode_fec: false);
            int n2 = dec.Decode(frame2, outPcm, MicShare.FrameSamples, decode_fec: false);

            Assert.Equal(MicShare.FrameSamples, n1);
            Assert.Equal(MicShare.FrameSamples, nPlc);
            Assert.Equal(MicShare.FrameSamples, n2);
        }

        [Fact]
        public void EndpointResolution_AndPairedCapture_FollowPriorityOrder()
        {
            var renders = new List<MicAudioEndpoint>
            {
                new("r-sp", "Realtek Speakers"),
                new("r-cable", "CABLE Input (VB-Audio Virtual Cable)"),
                new("r-steam", "Speakers (Steam Streaming Microphone)"),
            };
            var captures = new List<MicAudioEndpoint>
            {
                new("c-headset", "Microphone (USB Headset)"),
                new("c-cable", "CABLE Output (VB-Audio Virtual Cable)"),
                new("c-steam", "Microphone (Steam Streaming Microphone)"),
            };

            Assert.Equal("r-steam", MicShare.ResolveVirtualMicEndpoint("", renders)?.Id);
            Assert.Equal("r-cable", MicShare.ResolveVirtualMicEndpoint("CABLE Input", renders)?.Id);
            Assert.Equal("r-cable", MicShare.ResolveVirtualMicEndpoint("", new[] { renders[0], renders[1] })?.Id);
            Assert.Null(MicShare.ResolveVirtualMicEndpoint("", new[] { renders[0] }));

            Assert.Equal("c-steam", WasapiMicBackend.FindPairedCaptureEndpoint("Speakers (Steam Streaming Microphone)", captures)?.Id);
            Assert.Equal("c-cable", WasapiMicBackend.FindPairedCaptureEndpoint("CABLE Input (VB-Audio Virtual Cable)", captures)?.Id);

            // Missing virtual capture must NOT fall back to physical microphones containing generic words.
            var physicalOnly = new List<MicAudioEndpoint>
            {
                new("c-phys-mic", "Microphone"),
                new("c-phys-audio", "Audio"),
                new("c-phys-input", "Input"),
            };
            Assert.Null(WasapiMicBackend.FindPairedCaptureEndpoint("Speakers (Steam Streaming Microphone)", physicalOnly));
            Assert.Null(WasapiMicBackend.FindPairedCaptureEndpoint("CABLE Input (VB-Audio Virtual Cable)", physicalOnly));
        }

        [Fact]
        public async Task MicShare_StateMachine_Errors_UdpDecrypt_AndAutoRestore()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;
            int prevJitter = MicShare.JitterBufferMs;

            try
            {
                MicShare.Enabled = false;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";
                MicShare.JitterBufferMs = 40;

                var backend = new FakeMicAudioBackend();
                bool streamActive = false;
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 10_000)
                {
                    IsStreamActiveProvider = () => streamActive,
                };

                byte[]? capturedKey = null;
                string? Wrap(byte[] key)
                {
                    capturedKey = (byte[])key.Clone();
                    return Convert.ToBase64String(key);
                }

                // disabled
                Assert.Contains("\"err\":\"disabled\"", mic.HandleStart("client-a", Wrap));

                // no_stream
                MicShare.Enabled = true;
                Assert.Contains("\"err\":\"no_stream\"", mic.HandleStart("client-a", Wrap));

                // no_virtual_mic
                streamActive = true;
                Assert.Contains("\"err\":\"no_virtual_mic\"", mic.HandleStart("client-a", Wrap));

                backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
                backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-headset", "Microphone (USB Headset)"));
                backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));

                // no_cert
                Assert.Contains("\"err\":\"no_cert\"", mic.HandleStart("client-a", _ => null));

                // Success start
                string startJson = mic.HandleStart("client-a", Wrap);
                using var doc = JsonDocument.Parse(startJson);
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.Equal(1, root.GetProperty("v").GetInt32());
                int port = root.GetProperty("port").GetInt32();
                string sidHex = root.GetProperty("sid").GetString()!;
                Assert.Equal(16, sidHex.Length);
                Assert.Equal(sidHex.ToLowerInvariant(), sidHex);
                Assert.Equal("opus", root.GetProperty("codec").GetString());
                Assert.Equal(48000, root.GetProperty("rate").GetInt32());
                Assert.Equal(1, root.GetProperty("channels").GetInt32());
                Assert.Equal(20, root.GetProperty("frameMs").GetInt32());
                Assert.Equal("Speakers (Steam Streaming Microphone)", root.GetProperty("device").GetString());
                Assert.Equal("c-steam", backend.CurrentDefaultCaptureId);
                Assert.NotNull(capturedKey);

                // Busy for second client
                Assert.Contains("\"err\":\"busy\"", mic.HandleStart("client-b", Wrap));

                // Send 2 valid encrypted Opus frames + 1 forged packet via UDP
                OpusCodecFactory.AttemptToUseNativeLibrary = false;
                using IOpusEncoder enc = OpusCodecFactory.CreateEncoder(MicShare.SampleRate, MicShare.Channels, OpusApplication.OPUS_APPLICATION_VOIP);
                byte[] sid = Convert.FromHexString(sidHex);
                byte[] wire = new byte[MicCrypto.MaxPacketSize];
                using (var sender = new UdpClient())
                {
                    byte[] f1 = EncodeSineOpusFrame(enc, 0);
                    int l1 = MicCrypto.Seal(capturedKey!, sid, 1, MicCrypto.FlagOpusFrame, f1, wire);
                    await sender.SendAsync(wire.AsMemory(0, l1), new IPEndPoint(IPAddress.Loopback, port));

                    byte[] f2 = EncodeSineOpusFrame(enc, MicShare.FrameSamples);
                    int l2 = MicCrypto.Seal(capturedKey!, sid, 2, MicCrypto.FlagOpusFrame, f2, wire);
                    await sender.SendAsync(wire.AsMemory(0, l2), new IPEndPoint(IPAddress.Loopback, port));

                    // Forged packet
                    wire[l2 - 1] ^= 0xFF;
                    await sender.SendAsync(wire.AsMemory(0, l2), new IPEndPoint(IPAddress.Loopback, port));
                }

                // Wait briefly for UDP receive loop on CI runner
                var deadline = DateTime.UtcNow.AddSeconds(3);
                long rx = 0, dropped = 0;
                while (DateTime.UtcNow < deadline)
                {
                    using var stDoc = JsonDocument.Parse(mic.HandleStatus());
                    rx = stDoc.RootElement.GetProperty("packetsRx").GetInt64();
                    dropped = stDoc.RootElement.GetProperty("packetsDropped").GetInt64();
                    if (rx >= 2 && dropped >= 1) break;
                    await Task.Delay(25);
                }
                Assert.Equal(2, rx);
                Assert.Equal(1, dropped);

                // Pull decoded PCM through the fake render callback
                short[] pcmOut = new short[MicShare.FrameSamples];
                Assert.NotNull(backend.ActiveFillCallback);
                Assert.True(backend.ActiveFillCallback!(pcmOut));

                // Cross-client MICEND must NOT stop active session
                Assert.Contains("\"ok\":true", mic.HandleEnd("client-b"));
                Assert.Contains("\"active\":true", mic.HandleStatus());

                // Owning client MICEND stops session and restores default capture device
                Assert.Contains("\"ok\":true", mic.HandleEnd("client-a"));
                Assert.Contains("\"active\":false", mic.HandleStatus());
                Assert.Equal("c-headset", backend.CurrentDefaultCaptureId);
                Assert.Equal(1, backend.SinkDisposeCount);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
                MicShare.JitterBufferMs = prevJitter;
            }
        }

        [Fact]
        public async Task MicShare_UdpBindFailed_AndIdleTimeoutRestore()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)") },
                };

                // Pre-bind a UDP port to force udp_bind_failed.
                using var occupier = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                int busyPort = ((IPEndPoint)occupier.Client.LocalEndPoint!).Port;
                using var busyMic = new MicShare(backend, busyPort, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => true,
                };
                Assert.Contains("\"err\":\"udp_bind_failed\"", busyMic.HandleStart("client-a", k => Convert.ToBase64String(k)));

                // Idle timeout automatically stops session and restores default capture.
                using var idleMic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 250)
                {
                    IsStreamActiveProvider = () => true,
                };
                Assert.Contains("\"ok\":true", idleMic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal("c-cable", backend.CurrentDefaultCaptureId);

                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && idleMic.GetStatusSnapshot().Active)
                    await Task.Delay(40);

                Assert.False(idleMic.GetStatusSnapshot().Active);
                Assert.Equal("c-headset", backend.CurrentDefaultCaptureId);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void MicShare_SameClientRestartFailure_NotifiesAndRestores()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)") },
                };

                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 10_000)
                {
                    IsStreamActiveProvider = () => true,
                };

                int stateChanges = 0;
                mic.StateChanged += () => stateChanges++;

                Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal("c-steam", backend.CurrentDefaultCaptureId);
                Assert.Equal(1, stateChanges);

                // Restart by same client fails on missing cert -> prior session stopped, restored, UI notified.
                Assert.Contains("\"err\":\"no_cert\"", mic.HandleStart("client-a", _ => null));
                Assert.False(mic.GetStatusSnapshot().Active);
                Assert.Equal("c-headset", backend.CurrentDefaultCaptureId);
                Assert.Equal(2, stateChanges);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        private sealed class DelayedSinkBackend : IMicAudioBackend
        {
            private readonly int _delayMs;
            public DelayedSinkBackend(int delayMs) => _delayMs = delayMs;
            public IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints() =>
                new[] { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") };
            public IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints() => Array.Empty<MicAudioEndpoint>();
            public int TryEnableDisabledVirtualMic() => 0;
            public IDisposable? OpenRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault, out string? error)
            {
                error = null;
                Thread.Sleep(_delayMs);
                return new NoopSink();
            }
            public SteamMicConfigState? InspectSteamStreamingMicrophone() => null;
            public bool TrySetEndpointDeviceFormat(string deviceId, int channels, int sampleRate, int bitsPerSample, uint channelMask, out string error)
            {
                error = "";
                return false;
            }
            public bool TryDisableExclusiveMode(string deviceId, out string error)
            {
                error = "";
                return false;
            }
            public bool TrySetCaptureGainDb(string captureDeviceId, float targetDb, out float? previousDb, out string error)
            {
                previousDb = null;
                error = "";
                return false;
            }
            public VirtualMicVolumeReport EnsureVirtualMicLevels(MicAudioEndpoint renderEndpoint, MicAudioEndpoint? captureEndpoint) =>
                new(false, default, default, null, null);
            public EndpointDiagnosticSnapshot? InspectEndpoint(string deviceId) => null;
            public float? ReadEndpointPeak(string deviceId) => null;
            public DefaultCaptureState GetDefaultCaptureState() => default;
            public bool IsSonarRunning() => false;
            public LoopbackTestResult RunLoopbackTest(MicAudioEndpoint renderEndpoint, MicAudioEndpoint captureEndpoint) =>
                new(LoopbackTestStatus.Failed, renderEndpoint.Name, captureEndpoint.Name, 0f, null, 0, "not supported");
            public DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId) => null;
            public void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot) { }
            private sealed class NoopSink : IDisposable { public void Dispose() { } }
        }

        [Fact]
        public void JitterBuffer_ShortBurstBeforeKeepalive_PlaysTailWithoutCorruptingNextUtterance()
        {
            var jb = new MicJitterBuffer(40); // TargetFrames = 2
            jb.Push(100, false, new byte[] { 100 });
            jb.Push(101, true, ReadOnlySpan<byte>.Empty);

            jb.PopFrame(out MicJitterAction tail, out byte[]? tailPayload);
            Assert.Equal(MicJitterAction.DecodeVoice, tail);
            Assert.Equal(new byte[] { 100 }, tailPayload);

            jb.PopFrame(out MicJitterAction mute, out _);
            Assert.Equal(MicJitterAction.Silence, mute);
            Assert.Equal(0, jb.PlcFrames);

            // Next utterance after silence starts cleanly at seq 600.
            jb.Push(600, false, new byte[] { 1 });
            jb.Push(601, false, new byte[] { 2 });
            jb.PopFrame(out MicJitterAction next1, out byte[]? nextPayload1);
            Assert.Equal(MicJitterAction.DecodeVoice, next1);
            Assert.Equal(new byte[] { 1 }, nextPayload1);

            // Stale single prebuffered frame is flushed when a far-ahead frame arrives without keepalive.
            var jb2 = new MicJitterBuffer(40);
            jb2.Push(10, false, new byte[] { 10 });
            jb2.Push(50, false, new byte[] { 50 });
            jb2.Push(51, false, new byte[] { 51 });
            jb2.PopFrame(out MicJitterAction fresh, out byte[]? freshPayload);
            Assert.Equal(MicJitterAction.DecodeVoice, fresh);
            Assert.Equal(new byte[] { 50 }, freshPayload);
            Assert.Equal(1, jb2.PacketsDropped);
        }

        [Fact]
        public async Task MicShare_ConcurrentHandleStart_ReturnsBusyNotUdpBindFailed()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = false;
                MicShare.TargetDevice = "";

                int freePort;
                using (var probe = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
                    freePort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

                using var mic = new MicShare(new DelayedSinkBackend(50), freePort, idleTimeoutMs: 10_000)
                {
                    IsStreamActiveProvider = () => true,
                };

                Task<string> t1 = Task.Run(() => mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Task<string> t2 = Task.Run(() => mic.HandleStart("client-b", k => Convert.ToBase64String(k)));
                string[] results = await Task.WhenAll(t1, t2);

                Assert.Single(results, r => r.Contains("\"ok\":true"));
                Assert.Single(results, r => r.Contains("\"err\":\"busy\""));
                Assert.DoesNotContain(results, r => r.Contains("udp_bind_failed"));
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public async Task MicShare_StreamBecomesInactive_StopsEvenWithKeepalives()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)") },
                };

                bool streamActive = true;
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 10_000, streamGoneGraceMs: 250)
                {
                    IsStreamActiveProvider = () => streamActive,
                };

                byte[]? key = null;
                string startJson = mic.HandleStart("client-a", k =>
                {
                    key = (byte[])k.Clone();
                    return Convert.ToBase64String(k);
                });
                using var doc = JsonDocument.Parse(startJson);
                int port = doc.RootElement.GetProperty("port").GetInt32();
                byte[] sid = Convert.FromHexString(doc.RootElement.GetProperty("sid").GetString()!);
                Assert.Equal("c-steam", backend.CurrentDefaultCaptureId);

                streamActive = false;
                byte[] wire = new byte[MicCrypto.MaxPacketSize];
                using var sender = new UdpClient();
                var deadline = DateTime.UtcNow.AddSeconds(3);
                uint seq = 1;
                while (DateTime.UtcNow < deadline && mic.GetStatusSnapshot().Active)
                {
                    int len = MicCrypto.Seal(key!, sid, seq++, MicCrypto.FlagKeepalive, ReadOnlySpan<byte>.Empty, wire);
                    await sender.SendAsync(wire.AsMemory(0, len), new IPEndPoint(IPAddress.Loopback, port));
                    await Task.Delay(60);
                }

                Assert.False(mic.GetStatusSnapshot().Active);
                Assert.Equal("c-headset", backend.CurrentDefaultCaptureId);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void MicShare_HandleStart_AutoEnablesDisabledVirtualMic_AndIgnoresPhysicalDevices()
        {
            Assert.True(WasapiMicBackend.IsKnownVirtualMicEndpointName("Speakers (Steam Streaming Microphone)"));
            Assert.True(WasapiMicBackend.IsKnownVirtualMicEndpointName("CABLE Input (VB-Audio Virtual Cable)"));
            Assert.True(WasapiMicBackend.IsKnownVirtualMicEndpointName("CABLE Output (VB-Audio Virtual Cable)"));
            Assert.False(WasapiMicBackend.IsKnownVirtualMicEndpointName("Realtek Speakers"));
            Assert.False(WasapiMicBackend.IsKnownVirtualMicEndpointName("Microphone (USB Headset)"));

            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = false;
                MicShare.TargetDevice = "";

                // Physical-only disabled device must never be enabled or selected.
                var physicalBackend = new FakeMicAudioBackend
                {
                    DisabledRenderEndpoints = { new MicAudioEndpoint("r-realtek", "Realtek Speakers") },
                };
                using var physicalMic = new MicShare(physicalBackend, udpPort: 0, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => true,
                };
                Assert.Contains("\"err\":\"no_virtual_mic\"", physicalMic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal(1, physicalBackend.TryEnableCalls);
                Assert.Single(physicalBackend.DisabledRenderEndpoints);

                // Disabled Steam Streaming Microphone is enabled once and immediately used.
                var backend = new FakeMicAudioBackend
                {
                    DisabledRenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                };
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => true,
                };
                string startJson = mic.HandleStart("client-a", k => Convert.ToBase64String(k));
                Assert.Contains("\"ok\":true", startJson);
                Assert.Contains("Speakers (Steam Streaming Microphone)", startJson);
                Assert.Equal(1, backend.TryEnableCalls);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void MicShare_HandleStart_EnablesDisabledCaptureWhenRenderAlreadyActive()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)") },
                    DisabledCaptureEndpoints = { new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)") },
                };
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => true,
                };

                string startJson = mic.HandleStart("client-a", k => Convert.ToBase64String(k));
                Assert.Contains("\"ok\":true", startJson);
                Assert.Equal(1, backend.TryEnableCalls);
                Assert.Equal("c-cable", backend.CurrentDefaultCaptureId);
                Assert.Empty(backend.DisabledCaptureEndpoints);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void MicShare_Diagnostics_RecordDeclinedSinkFailureActiveAndStopped()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = false;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend();
                bool streamActive = false;
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => streamActive,
                };

                int stateChanges = 0;
                mic.StateChanged += () => stateChanges++;

                Assert.Equal("No MICSTART received yet", mic.GetStatusSnapshot().LastEvent);
                Assert.Equal("", mic.GetStatusSnapshot().LastError);

                // disabled
                Assert.Contains("\"err\":\"disabled\"", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal("Declined: disabled", mic.GetStatusSnapshot().LastEvent);
                Assert.Equal("disabled", mic.GetStatusSnapshot().LastError);
                Assert.Equal(1, stateChanges);

                // no_stream
                MicShare.Enabled = true;
                Assert.Contains("\"err\":\"no_stream\"", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal("Declined: no_stream", mic.GetStatusSnapshot().LastEvent);
                Assert.Equal("no_stream", mic.GetStatusSnapshot().LastError);
                Assert.Equal(2, stateChanges);

                // sink_init_failed (must NOT be overwritten by TearDown)
                streamActive = true;
                backend.RenderEndpoints.Add(new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)"));
                backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
                backend.FailOpenRenderSink = true;
                backend.FailOpenRenderSinkError = "0x88890008";

                Assert.Contains("\"err\":\"no_virtual_mic\"", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal("Declined: audio sink init failed (0x88890008)", mic.GetStatusSnapshot().LastEvent);
                Assert.Contains("sink_init_failed", mic.GetStatusSnapshot().LastError);
                Assert.Contains("0x88890008", mic.GetStatusSnapshot().LastError);
                Assert.Equal(3, stateChanges);

                // Active with switched default mic
                backend.FailOpenRenderSink = false;
                Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal("Active: switched default mic", mic.GetStatusSnapshot().LastEvent);
                Assert.Equal("", mic.GetStatusSnapshot().LastError);

                using var statusDoc = JsonDocument.Parse(mic.HandleStatus());
                Assert.Equal("Active: switched default mic", statusDoc.RootElement.GetProperty("lastEvent").GetString());
                Assert.Equal("", statusDoc.RootElement.GetProperty("lastError").GetString());

                // Stopped by MICEND
                Assert.Contains("\"ok\":true", mic.HandleEnd("client-a"));
                Assert.Equal("Stopped: MICEND", mic.GetStatusSnapshot().LastEvent);
                Assert.Equal("", mic.GetStatusSnapshot().LastError);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void LogParser_PickStreamingServerExecutable_PrefersSunshineOverUninstallerForVibepollo()
        {
            string[] vibepolloFiles =
            {
                @"C:\Program Files\Vibepollo\uninstall.exe",
                @"C:\Program Files\Vibepollo\audio-info.exe",
                @"C:\Program Files\Vibepollo\sunshine.exe",
            };
            Assert.Equal(@"C:\Program Files\Vibepollo\sunshine.exe",
                LogParser.PickStreamingServerExecutable("Vibepollo", vibepolloFiles));

            string[] onlyUninstaller = { @"C:\Program Files\Vibepollo\unins000.exe" };
            Assert.Null(LogParser.PickStreamingServerExecutable("Vibepollo", onlyUninstaller));

            string[] customBinary =
            {
                @"C:\Program Files\Vibepollo\uninstall.exe",
                @"C:\Program Files\Vibepollo\vibepollo.exe",
            };
            Assert.Equal(@"C:\Program Files\Vibepollo\vibepollo.exe",
                LogParser.PickStreamingServerExecutable("Vibepollo", customBinary));
        }

        [Fact]
        public void LogParser_ExtractDirFromDisplayIcon_AndStreamingServerInstallDirOf()
        {
            Assert.Equal(@"C:\Program Files\Vibepollo",
                LogParser.ExtractDirFromDisplayIcon("\"C:\\Program Files\\Vibepollo\\sunshine.exe\",0"));
            Assert.Equal(@"C:\Program Files\Apollo",
                LogParser.ExtractDirFromDisplayIcon(@"C:\Program Files\Apollo\sunshine.exe,0"));
            Assert.Null(LogParser.ExtractDirFromDisplayIcon(""));

            Assert.Equal(@"C:\Program Files\Vibepollo",
                StreamingServer.InstallDirOf("\"C:\\Program Files\\Vibepollo\\tools\\sunshinesvc.exe\" --service"));
            Assert.Equal(@"C:\Program Files\Sunshine",
                StreamingServer.InstallDirOf(@"C:\Program Files\Sunshine\tools\sunshinesvc.exe --service"));
            Assert.Null(StreamingServer.InstallDirOf(@"C:\Program Files\Other\other.exe"));
        }

        [Fact]
        public void JitterBuffer_PrebufferKeepalive_IgnoresLateAndDropsStaleWithoutPlc()
        {
            // Late keepalive (seq <= first) must not start playout before TargetFrames accumulate.
            var jbLate = new MicJitterBuffer(40); // TargetFrames = 2
            jbLate.Push(10, false, new byte[] { 10 });
            jbLate.Push(9, true, ReadOnlySpan<byte>.Empty);
            jbLate.PopFrame(out MicJitterAction a1, out _);
            Assert.Equal(MicJitterAction.Silence, a1);
            Assert.Equal(0, jbLate.PlcFrames);

            // Equal seq keepalive must also be ignored.
            jbLate.Push(10, true, ReadOnlySpan<byte>.Empty);
            jbLate.PopFrame(out MicJitterAction a2, out _);
            Assert.Equal(MicJitterAction.Silence, a2);
            Assert.Equal(0, jbLate.PlcFrames);

            // Far-ahead keepalive clears stale prebuffer and increments PacketsDropped without PLC.
            var jbFar = new MicJitterBuffer(40);
            jbFar.Push(10, false, new byte[] { 10 });
            jbFar.Push(50, true, ReadOnlySpan<byte>.Empty);
            jbFar.PopFrame(out MicJitterAction a3, out _);
            Assert.Equal(MicJitterAction.Silence, a3);
            Assert.Equal(1, jbFar.PacketsDropped);
            Assert.Equal(0, jbFar.PlcFrames);
        }

        [Fact]
        public void MicShare_EarlySinkFaultBeforeActive_AbortsStartWithoutSwitchingDefaultMic()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)") },
                    SyncEarlyFaultReason = "audio device lost (0x88890004)",
                };
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => true,
                };

                string reply = mic.HandleStart("client-a", k => Convert.ToBase64String(k));
                Assert.Contains("\"err\":\"no_virtual_mic\"", reply);
                Assert.False(mic.GetStatusSnapshot().Active);
                Assert.Equal("c-headset", backend.CurrentDefaultCaptureId);
                Assert.Empty(backend.SwitchedTo);
                Assert.Equal(1, backend.SinkDisposeCount);
                Assert.Contains("0x88890004", mic.GetStatusSnapshot().LastEvent);
                Assert.Contains("sink_init_failed", mic.GetStatusSnapshot().LastError);
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void MicShare_HandleStart_AutoUnmutesVirtualMicOnly_NeverTouchesPhysicalSpeakers()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;

                // Known virtual mic calls EnsureVirtualMicLevels with both render and paired capture.
                MicShare.TargetDevice = "";
                var virtualBackend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)") },
                };
                using (var mic = new MicShare(virtualBackend, udpPort: 0, idleTimeoutMs: 5_000) { IsStreamActiveProvider = () => true })
                {
                    Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                    Assert.Single(virtualBackend.EnsureLevelsCalls);
                    Assert.Equal("r-steam", virtualBackend.EnsureLevelsCalls[0].Render.Id);
                    Assert.Equal("c-steam", virtualBackend.EnsureLevelsCalls[0].Capture?.Id);
                    mic.HandleEnd("client-a");
                }

                // Explicit physical speakers must never trigger EnsureVirtualMicLevels.
                MicShare.TargetDevice = "Realtek Speakers";
                var physicalBackend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-realtek", "Realtek Speakers") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-headset", "Microphone (USB Headset)") },
                };
                using (var mic = new MicShare(physicalBackend, udpPort: 0, idleTimeoutMs: 5_000) { IsStreamActiveProvider = () => true })
                {
                    Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                    Assert.Empty(physicalBackend.EnsureLevelsCalls);
                    mic.HandleEnd("client-a");
                }
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public async Task MicShare_PeakRmsAndSilenceDetection_CountsVoiceKeepaliveAndTriggersWarning()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;
            int prevJitter = MicShare.JitterBufferMs;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = false;
                MicShare.TargetDevice = "";
                MicShare.JitterBufferMs = 40;

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)") },
                };
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 10_000)
                {
                    IsStreamActiveProvider = () => true,
                };

                byte[]? key = null;
                string startJson = mic.HandleStart("client-a", k =>
                {
                    key = (byte[])k.Clone();
                    return Convert.ToBase64String(k);
                });
                using var startDoc = JsonDocument.Parse(startJson);
                int port = startDoc.RootElement.GetProperty("port").GetInt32();
                byte[] sid = Convert.FromHexString(startDoc.RootElement.GetProperty("sid").GetString()!);

                OpusCodecFactory.AttemptToUseNativeLibrary = false;
                using IOpusEncoder enc = OpusCodecFactory.CreateEncoder(MicShare.SampleRate, MicShare.Channels, OpusApplication.OPUS_APPLICATION_VOIP);
                byte[] wire = new byte[MicCrypto.MaxPacketSize];
                byte[] encoded = new byte[MicCrypto.MaxCiphertextSize];
                short[] silentPcm = new short[MicShare.FrameSamples];
                short[] outPcm = new short[MicShare.FrameSamples];
                uint seq = 1;

                using var sender = new UdpClient();
                var endpoint = new IPEndPoint(IPAddress.Loopback, port);

                // Send 2 keepalive packets first.
                for (int i = 0; i < 2; i++)
                {
                    int kaLen = MicCrypto.Seal(key!, sid, seq++, MicCrypto.FlagKeepalive, ReadOnlySpan<byte>.Empty, wire);
                    await sender.SendAsync(wire.AsMemory(0, kaLen), endpoint);
                }

                // Send 104 silent Opus frames in small batches so the jitter buffer never overflows.
                int sentVoice = 0;
                while (sentVoice < 104)
                {
                    int batch = Math.Min(4, 104 - sentVoice);
                    for (int i = 0; i < batch; i++)
                    {
                        int n = enc.Encode(silentPcm, MicShare.FrameSamples, encoded, encoded.Length);
                        int len = MicCrypto.Seal(key!, sid, seq++, MicCrypto.FlagOpusFrame, encoded.AsSpan(0, n), wire);
                        await sender.SendAsync(wire.AsMemory(0, len), endpoint);
                        sentVoice++;
                    }

                    var deadline = DateTime.UtcNow.AddSeconds(2);
                    while (DateTime.UtcNow < deadline && mic.GetStatusSnapshot().VoicePacketsRx < sentVoice)
                        await Task.Delay(5);

                    for (int i = 0; i < batch; i++)
                        backend.ActiveFillCallback!(outPcm);
                }

                var silentSnap = mic.GetStatusSnapshot();
                Assert.Equal(2, silentSnap.KeepalivePacketsRx);
                Assert.True(silentSnap.VoicePacketsRx > MicShare.SilenceWarningMinVoicePackets);
                Assert.True(silentSnap.DecodedFrames >= 100);
                Assert.True(silentSnap.DecodedPeakAbs < MicShare.SilencePeakThreshold);
                Assert.True(silentSnap.ClientSilenceWarning);

                // Before enough frames are decoded, silence warning must stay off even with >100 voice packets.
                var undecodedSnap = new MicStatusSnapshot(
                    Enabled: true,
                    Active: true,
                    ClientId: "client-a",
                    DeviceName: "Speakers (Steam Streaming Microphone)",
                    Port: 47997,
                    PacketsRx: 120,
                    PacketsDropped: 0,
                    PlcFrames: 0,
                    VoicePacketsRx: 120,
                    DecodedFrames: 0,
                    DecodedPeakAbs: 0);
                Assert.False(undecodedSnap.ClientSilenceWarning);

                using (var stDoc = JsonDocument.Parse(mic.HandleStatus()))
                {
                    Assert.True(stDoc.RootElement.GetProperty("clientSilenceWarning").GetBoolean());
                    Assert.Equal(2, stDoc.RootElement.GetProperty("keepalivePacketsRx").GetInt64());
                }

                // Now send 4 loud sine frames and verify peak/RMS jump and silence warning clears.
                for (int i = 0; i < 4; i++)
                {
                    byte[] frame = EncodeSineOpusFrame(enc, i * MicShare.FrameSamples);
                    int len = MicCrypto.Seal(key!, sid, seq++, MicCrypto.FlagOpusFrame, frame, wire);
                    await sender.SendAsync(wire.AsMemory(0, len), endpoint);
                }

                var loudDeadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < loudDeadline && mic.GetStatusSnapshot().VoicePacketsRx < 108)
                    await Task.Delay(5);

                for (int i = 0; i < 6; i++)
                    backend.ActiveFillCallback!(outPcm);

                var loudSnap = mic.GetStatusSnapshot();
                Assert.True(loudSnap.DecodedNonSilentFrames >= 1);
                Assert.True(loudSnap.DecodedPeakAbs > 1000);
                Assert.True(loudSnap.DecodedRmsAbs > 500);
                Assert.False(loudSnap.ClientSilenceWarning);

                using (var stDoc = JsonDocument.Parse(mic.HandleStatus()))
                {
                    Assert.False(stDoc.RootElement.GetProperty("clientSilenceWarning").GetBoolean());
                    Assert.True(stDoc.RootElement.GetProperty("decodedPeakDbfs").GetDouble() < 0.0);
                    Assert.True(stDoc.RootElement.GetProperty("decodedRmsDbfs").GetDouble() < 0.0);
                }

                mic.HandleEnd("client-a");
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
                MicShare.JitterBufferMs = prevJitter;
            }
        }

        [Fact]
        public async Task MicShare_DefaultCaptureHijackDetection_DetectsSonarAndRecovery()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = true;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints =
                    {
                        new MicAudioEndpoint("c-headset", "Microphone (USB Headset)"),
                        new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"),
                        new MicAudioEndpoint("c-sonar", "SteelSeries Sonar - Microphone"),
                    },
                    SonarRunning = true,
                };
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 5_000, streamGoneGraceMs: 200)
                {
                    IsStreamActiveProvider = () => true,
                };

                int stateChanges = 0;
                mic.StateChanged += () => stateChanges++;

                Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                Assert.Equal(1, stateChanges);
                Assert.False(mic.GetStatusSnapshot().DefaultCaptureHijacked);

                // Simulate SteelSeries Sonar stealing default capture.
                var sonarEp = new MicAudioEndpoint("c-sonar", "SteelSeries Sonar - Microphone");
                backend.ForcedDefaultCaptureState = new DefaultCaptureState(sonarEp, sonarEp);

                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < deadline && !mic.GetStatusSnapshot().DefaultCaptureHijacked)
                    await Task.Delay(25);

                var hijackedSnap = mic.GetStatusSnapshot();
                Assert.True(hijackedSnap.DefaultCaptureHijacked);
                Assert.Equal("SteelSeries Sonar - Microphone", hijackedSnap.HijackedByDevice);
                Assert.True(hijackedSnap.SonarRunning);
                Assert.Equal(2, stateChanges);

                // Simulate default capture returning to expected Steam Mic.
                var steamEp = new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)");
                backend.ForcedDefaultCaptureState = new DefaultCaptureState(steamEp, steamEp);

                deadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < deadline && mic.GetStatusSnapshot().DefaultCaptureHijacked)
                    await Task.Delay(25);

                Assert.False(mic.GetStatusSnapshot().DefaultCaptureHijacked);
                Assert.Equal(3, stateChanges);
                mic.HandleEnd("client-a");

                // With AutoSwitchDefaultMic off, hijack detection stays inactive.
                MicShare.AutoSwitchDefaultMic = false;
                backend.ForcedDefaultCaptureState = new DefaultCaptureState(sonarEp, sonarEp);
                Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                await Task.Delay(250);
                Assert.False(mic.GetStatusSnapshot().DefaultCaptureHijacked);
                mic.HandleEnd("client-a");
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }

        [Fact]
        public void MicShare_RunLoopbackSelfTest_EnforcesIdleSessionAndVirtualMicOnly()
        {
            bool prevEnabled = MicShare.Enabled;
            bool prevAuto = MicShare.AutoSwitchDefaultMic;
            string prevTarget = MicShare.TargetDevice;

            try
            {
                MicShare.Enabled = true;
                MicShare.AutoSwitchDefaultMic = false;
                MicShare.TargetDevice = "";

                var backend = new FakeMicAudioBackend
                {
                    RenderEndpoints = { new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)") },
                    CaptureEndpoints = { new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)") },
                };
                using var mic = new MicShare(backend, udpPort: 0, idleTimeoutMs: 5_000)
                {
                    IsStreamActiveProvider = () => true,
                };

                // Passed when idle and virtual pair exists.
                var okRes = mic.RunLoopbackSelfTest();
                Assert.Equal(LoopbackTestStatus.Passed, okRes.Status);
                Assert.Equal(1, backend.LoopbackCalls);

                // Silent result propagates cleanly.
                backend.NextLoopbackResult = new LoopbackTestResult(
                    LoopbackTestStatus.Silent,
                    "Speakers (Steam Streaming Microphone)",
                    "Microphone (Steam Streaming Microphone)",
                    0.0f,
                    null,
                    14400,
                    "Loopback SILENT — try VB-CABLE");
                var silentRes = mic.RunLoopbackSelfTest();
                Assert.Equal(LoopbackTestStatus.Silent, silentRes.Status);
                Assert.Equal(2, backend.LoopbackCalls);

                // Physical speakers are strictly rejected without calling backend.
                backend.RenderEndpoints.Add(new MicAudioEndpoint("r-realtek", "Realtek Speakers"));
                var physRes = mic.RunLoopbackSelfTest("Realtek Speakers");
                Assert.Equal(LoopbackTestStatus.RejectedNonVirtual, physRes.Status);
                Assert.Equal(2, backend.LoopbackCalls);

                // Missing paired capture is rejected without calling backend.
                backend.CaptureEndpoints.Clear();
                var noCapRes = mic.RunLoopbackSelfTest();
                Assert.Equal(LoopbackTestStatus.MissingPairedCapture, noCapRes.Status);
                Assert.Equal(2, backend.LoopbackCalls);

                // Active session blocks loopback test.
                backend.CaptureEndpoints.Add(new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)"));
                Assert.Contains("\"ok\":true", mic.HandleStart("client-a", k => Convert.ToBase64String(k)));
                var busyRes = mic.RunLoopbackSelfTest();
                Assert.Equal(LoopbackTestStatus.RejectedActiveSession, busyRes.Status);
                Assert.Equal(2, backend.LoopbackCalls);
                mic.HandleEnd("client-a");
            }
            finally
            {
                MicShare.Enabled = prevEnabled;
                MicShare.AutoSwitchDefaultMic = prevAuto;
                MicShare.TargetDevice = prevTarget;
            }
        }
    }
}
