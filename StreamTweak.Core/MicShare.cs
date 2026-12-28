using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Concentus;

namespace StreamTweak
{
    public enum MicJitterAction
    {
        Silence,
        DecodeVoice,
        DecodeFec,
        ConcealPlc,
    }

    /// <summary>
    /// Sequence-ordered jitter buffer for 20 ms Opus microphone frames with in-band FEC and PLC hints.
    /// Keepalive packets keep the session alive without starting voice playout or triggering PLC.
    /// </summary>
    public sealed class MicJitterBuffer
    {
        public const int FrameMs = 20;
        public const int MinDelayMs = 40;
        public const int MaxDelayMs = 160;
        public const int DefaultDelayMs = 40;
        public const int MaxConsecutivePlc = 5;

        private readonly record struct Entry(bool IsKeepalive, byte[]? Payload);

        private readonly object _lock = new();
        private readonly SortedDictionary<uint, Entry> _queue = new();
        private readonly int _maxBufferedFrames;
        private uint _nextSeq;
        private bool _started;
        private int _consecutivePlc;
        private long _packetsDropped;
        private long _plcFrames;

        public int TargetFrames { get; }
        public long PacketsDropped => Interlocked.Read(ref _packetsDropped);
        public long PlcFrames => Interlocked.Read(ref _plcFrames);

        public MicJitterBuffer(int targetDelayMs = DefaultDelayMs)
        {
            int clamped = Math.Clamp(targetDelayMs, MinDelayMs, MaxDelayMs);
            TargetFrames = Math.Max(MinDelayMs / FrameMs, clamped / FrameMs);
            _maxBufferedFrames = Math.Max(TargetFrames + 4, 10);
        }

        public bool Push(uint seq, bool isKeepalive, ReadOnlySpan<byte> payload)
        {
            byte[]? copy = isKeepalive ? null : payload.ToArray();
            lock (_lock)
            {
                if (!_started)
                {
                    if (isKeepalive)
                    {
                        if (_queue.Count > 0)
                        {
                            uint first = FirstKey();
                            if (seq <= first)
                                return true;
                            if (seq - first > (uint)_maxBufferedFrames)
                            {
                                Interlocked.Add(ref _packetsDropped, _queue.Count);
                                _queue.Clear();
                                return true;
                            }
                            // Flush a short prebuffered tail so it cannot linger into the next utterance.
                            _queue[seq] = new Entry(true, null);
                            _nextSeq = first;
                            _started = true;
                            _consecutivePlc = 0;
                        }
                        return true;
                    }
                    if (_queue.Count > 0)
                    {
                        uint first = FirstKey();
                        if (seq < first || seq - first > (uint)_maxBufferedFrames)
                        {
                            Interlocked.Add(ref _packetsDropped, _queue.Count);
                            _queue.Clear();
                        }
                    }
                    _queue[seq] = new Entry(false, copy);
                    TrimOverflow();
                    if (_queue.Count >= TargetFrames)
                    {
                        _nextSeq = FirstKey();
                        _started = true;
                        _consecutivePlc = 0;
                    }
                    return true;
                }

                if (seq < _nextSeq)
                {
                    Interlocked.Increment(ref _packetsDropped);
                    return false;
                }

                if (seq - _nextSeq > (uint)(_maxBufferedFrames * 2))
                {
                    Interlocked.Add(ref _packetsDropped, _queue.Count);
                    _queue.Clear();
                    if (isKeepalive)
                    {
                        _started = false;
                        _consecutivePlc = 0;
                    }
                    else
                    {
                        _queue[seq] = new Entry(false, copy);
                        _nextSeq = seq;
                        _consecutivePlc = 0;
                    }
                    return true;
                }

                _queue[seq] = new Entry(isKeepalive, copy);
                TrimOverflow();
                return true;
            }
        }

        public void PopFrame(out MicJitterAction action, out byte[]? payload)
        {
            lock (_lock)
            {
                if (!_started)
                {
                    if (_queue.Count >= TargetFrames)
                    {
                        _nextSeq = FirstKey();
                        _started = true;
                        _consecutivePlc = 0;
                    }
                    else
                    {
                        action = MicJitterAction.Silence;
                        payload = null;
                        return;
                    }
                }

                if (_queue.Remove(_nextSeq, out Entry pkt))
                {
                    _nextSeq++;
                    _consecutivePlc = 0;
                    if (pkt.IsKeepalive)
                    {
                        if (_queue.Count == 0) _started = false;
                        action = MicJitterAction.Silence;
                        payload = null;
                        return;
                    }
                    action = MicJitterAction.DecodeVoice;
                    payload = pkt.Payload;
                    return;
                }

                if (_queue.TryGetValue(_nextSeq + 1, out Entry nextPkt) && !nextPkt.IsKeepalive)
                {
                    _nextSeq++;
                    _consecutivePlc++;
                    Interlocked.Increment(ref _plcFrames);
                    action = MicJitterAction.DecodeFec;
                    payload = nextPkt.Payload;
                    return;
                }

                if (_consecutivePlc < MaxConsecutivePlc)
                {
                    _nextSeq++;
                    _consecutivePlc++;
                    Interlocked.Increment(ref _plcFrames);
                    action = MicJitterAction.ConcealPlc;
                    payload = null;
                    return;
                }

                if (_queue.Count > 0)
                {
                    _nextSeq = FirstKey();
                    _consecutivePlc = 0;
                }
                else
                {
                    _started = false;
                }
                action = MicJitterAction.Silence;
                payload = null;
            }
        }

        private void TrimOverflow()
        {
            while (_queue.Count > _maxBufferedFrames)
            {
                uint first = FirstKey();
                _queue.Remove(first);
                Interlocked.Increment(ref _packetsDropped);
                if (_started && _nextSeq <= first)
                    _nextSeq = first + 1;
            }
        }

        private uint FirstKey()
        {
            using var it = _queue.Keys.GetEnumerator();
            it.MoveNext();
            return it.Current;
        }
    }

    public readonly record struct MicStatusSnapshot(
        bool Enabled,
        bool Active,
        string ClientId,
        string DeviceName,
        int Port,
        long PacketsRx,
        long PacketsDropped,
        long PlcFrames,
        string LastEvent = "",
        string LastError = "",
        long VoicePacketsRx = 0,
        long KeepalivePacketsRx = 0,
        long DecodedFrames = 0,
        long DecodedNonSilentFrames = 0,
        int DecodedPeakAbs = 0,
        int DecodedRmsAbs = 0,
        int RecentDecodedPeakAbs = 0,
        int RecentDecodedRmsAbs = 0,
        float? RenderPeak = null,
        float? CapturePeak = null,
        bool DefaultCaptureHijacked = false,
        string HijackedByDevice = "",
        string ExpectedCaptureDevice = "",
        bool SonarRunning = false)
    {
        public bool ClientSilenceWarning =>
            Active && VoicePacketsRx > MicShare.SilenceWarningMinVoicePackets && DecodedFrames >= 50 && DecodedPeakAbs < MicShare.SilencePeakThreshold;
        public double? DecodedPeakDbfs => DecodedPeakAbs > 0 ? MicShare.PeakAbsToDbfs(DecodedPeakAbs) : null;
        public double? DecodedRmsDbfs => DecodedRmsAbs > 0 ? MicShare.PeakAbsToDbfs(DecodedRmsAbs) : null;
    }

    /// <summary>
    /// Host side of encrypted client-to-host microphone passthrough over UDP 47997.
    /// Control commands (MICSTART, MICEND, MICSTATUS) run over the authenticated TCP 47998 bridge.
    /// Nothing here logs audio payloads, decoded PCM, or session keys — only counters and status.
    /// </summary>
    public sealed class MicShare : IDisposable
    {
        public const int DefaultPort = 47997;
        public const int SampleRate = WasapiMicBackend.PcmSampleRate;
        public const int Channels = WasapiMicBackend.PcmChannels;
        public const int FrameMs = 20;
        public const int FrameSamples = WasapiMicBackend.PcmFrameSamples;
        public const int DefaultJitterBufferMs = MicJitterBuffer.DefaultDelayMs;
        public const int DefaultIdleTimeoutMs = 15_000;
        public const int SilencePeakThreshold = 16;
        public const long SilenceWarningMinVoicePackets = 100;
        private const int DiagLogPeriodMs = 5_000;
        private const int RecentPeakWindowMs = 500;
        private const int RecentPeakDecayMs = 1_500;

        public static double PeakAbsToDbfs(int peakAbs) =>
            peakAbs <= 0 ? double.NegativeInfinity : 20.0 * Math.Log10(Math.Clamp(peakAbs, 1, 32767) / 32767.0);

        public static string FormatPeakDbfs(int peakAbs) =>
            peakAbs <= 0 ? "-inf dBFS" : $"{PeakAbsToDbfs(peakAbs).ToString("0.0", CultureInfo.InvariantCulture)} dBFS";

        public static bool Enabled { get; set; } = true;
        public static bool AutoSwitchDefaultMic { get; set; } = true;
        public static string TargetDevice { get; set; } = "";

        private static int _jitterBufferMs = DefaultJitterBufferMs;
        public static int JitterBufferMs
        {
            get => _jitterBufferMs;
            set => _jitterBufferMs = Math.Clamp(value, MicJitterBuffer.MinDelayMs, MicJitterBuffer.MaxDelayMs);
        }

        private sealed class ActiveSession
        {
            public required string ClientId;
            public required string RenderDeviceId;
            public required string DeviceName;
            public string CaptureDeviceId = "";
            public string ExpectedCaptureId = "";
            public string ExpectedCaptureName = "";
            public required int Port;
            public required byte[] Key;
            public required byte[] Sid;
            public required AesGcm Gcm;
            public required UdpClient Udp;
            public required IOpusDecoder Decoder;
            public required MicJitterBuffer Jitter;
            public required CancellationTokenSource Cts;
            public IDisposable? Sink;
            public DefaultCaptureSnapshot? SavedDefaultCapture;
            public MicReplayWindow Replay;
            public long StartedMs;
            public long LastDiagLogMs;
            public long LastPacketMs;
            public long InactiveStreamSinceMs;
            public long PacketsRx;
            public long VoicePacketsRx;
            public long KeepalivePacketsRx;
            public long PacketsDropped;
            public long DecodeDropped;
            public long DecodedFrames;
            public long DecodedNonSilentFrames;
            public int DecodedPeakAbs;
            public int DecodedRmsAbs;
            public int RecentDecodedPeakAbs;
            public int RecentDecodedRmsAbs;
            public long RecentDecodedPeakMs;
            public int LastRenderPeakBits = BitConverter.SingleToInt32Bits(float.NaN);
            public int LastCapturePeakBits = BitConverter.SingleToInt32Bits(float.NaN);
            public int MaxRenderPeakBits = BitConverter.SingleToInt32Bits(-1.0f);
            public int MaxCapturePeakBits = BitConverter.SingleToInt32Bits(-1.0f);
            public bool DefaultCaptureHijacked;
            public string HijackedByDevice = "";
            public bool SonarRunning;
            public bool LoggedCaptureZeroNote;
            public Task? ReceiveTask;
            public string? EarlyFault;
            public int Stopped;
            public readonly ManualResetEventSlim TearDownDone = new(false);
        }

        private readonly IMicAudioBackend _backend;
        private readonly int _udpPort;
        private readonly int _idleTimeoutMs;
        private readonly int _streamGoneGraceMs;
        private readonly object _lock = new();
        // Serializes HandleStart without blocking HandleEnd/StopSession/GetStatusSnapshot on _lock.
        private readonly object _startLock = new();
        private readonly Timer _sweepTimer;
        private ActiveSession? _active;
        private string _lastEvent = "No MICSTART received yet";
        private string _lastError = "";
        private int _sweepRunning;
        private bool _disposed;

        /// <summary>Fail-closed active-stream check wired in App.xaml.cs.</summary>
        public Func<bool>? IsStreamActiveProvider { get; set; }

        /// <summary>Raised when a microphone session starts or stops.</summary>
        public event Action? StateChanged;

        public MicShare() : this(new WasapiMicBackend(DebugLogger.Log), DefaultPort, DefaultIdleTimeoutMs, 3_000) { }

        internal MicShare(IMicAudioBackend backend, int udpPort, int idleTimeoutMs)
            : this(backend, udpPort, idleTimeoutMs, Math.Min(3_000, idleTimeoutMs)) { }

        internal MicShare(IMicAudioBackend backend, int udpPort, int idleTimeoutMs, int streamGoneGraceMs)
        {
            _backend = backend;
            _udpPort = udpPort;
            _idleTimeoutMs = idleTimeoutMs;
            _streamGoneGraceMs = Math.Max(50, streamGoneGraceMs);
            int sweepPeriodMs = Math.Min(1_000, Math.Max(50, Math.Min(idleTimeoutMs, _streamGoneGraceMs) / 2));
            _sweepTimer = new Timer(_ => SweepIdle(), null, sweepPeriodMs, sweepPeriodMs);
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        public static MicAudioEndpoint? ResolveVirtualMicEndpoint(
            string? preferredDevice,
            IReadOnlyList<MicAudioEndpoint> renderEndpoints)
            => ResolveVirtualMicEndpoint(preferredDevice, renderEndpoints, captureEndpoints: null);

        public static MicAudioEndpoint? ResolveVirtualMicEndpoint(
            string? preferredDevice,
            IReadOnlyList<MicAudioEndpoint> renderEndpoints,
            IReadOnlyList<MicAudioEndpoint>? captureEndpoints)
        {
            if (renderEndpoints.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(preferredDevice))
            {
                string trimmed = preferredDevice.Trim();
                var exact = renderEndpoints.FirstOrDefault(e =>
                    string.Equals(e.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(exact.Id)) return exact;

                var sub = renderEndpoints.FirstOrDefault(e =>
                    e.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(sub.Id)) return sub;
            }

            return WasapiMicBackend.FindKnownVirtualMicRenderEndpoint(renderEndpoints, captureEndpoints);
        }

        public IReadOnlyList<string> ListRenderDeviceNames()
            => _backend.ListRenderEndpoints().Select(e => e.Name).ToList();

        public IReadOnlyList<string> ListCaptureDeviceNames()
            => _backend.ListCaptureEndpoints().Select(e => e.Name).ToList();

        public SteamMicConfigState? InspectSteamMicConfig()
            => _backend.InspectSteamStreamingMicrophone();

        private void SetDiagnostic(string lastEvent, string lastError)
        {
            lock (_lock)
            {
                _lastEvent = lastEvent;
                _lastError = lastError;
            }
        }

        public MicStatusSnapshot GetStatusSnapshot()
        {
            ActiveSession? s;
            string lastEvent;
            string lastError;
            bool hijacked = false;
            string hijackedBy = "";
            string expectedCap = "";
            bool sonarRunning = false;
            lock (_lock)
            {
                s = _active;
                lastEvent = _lastEvent;
                lastError = _lastError;
                if (s != null)
                {
                    hijacked = s.DefaultCaptureHijacked;
                    hijackedBy = s.HijackedByDevice;
                    expectedCap = s.ExpectedCaptureName;
                    sonarRunning = s.SonarRunning;
                }
            }

            if (s == null)
                return new MicStatusSnapshot(Enabled, false, "", "", _udpPort == 0 ? DefaultPort : _udpPort, 0, 0, 0, lastEvent, lastError);

            long dropped = Interlocked.Read(ref s.PacketsDropped)
                         + Interlocked.Read(ref s.DecodeDropped)
                         + s.Jitter.PacketsDropped;
            long now = Environment.TickCount64;
            bool recentFresh = now - Volatile.Read(ref s.RecentDecodedPeakMs) <= RecentPeakDecayMs;
            int recentPeak = recentFresh ? Volatile.Read(ref s.RecentDecodedPeakAbs) : 0;
            int recentRms = recentFresh ? Volatile.Read(ref s.RecentDecodedRmsAbs) : 0;

            return new MicStatusSnapshot(
                Enabled,
                true,
                s.ClientId,
                s.DeviceName,
                s.Port,
                Interlocked.Read(ref s.PacketsRx),
                dropped,
                s.Jitter.PlcFrames,
                lastEvent,
                lastError,
                Interlocked.Read(ref s.VoicePacketsRx),
                Interlocked.Read(ref s.KeepalivePacketsRx),
                Interlocked.Read(ref s.DecodedFrames),
                Interlocked.Read(ref s.DecodedNonSilentFrames),
                Volatile.Read(ref s.DecodedPeakAbs),
                Volatile.Read(ref s.DecodedRmsAbs),
                recentPeak,
                recentRms,
                ReadNullablePeak(Volatile.Read(ref s.LastRenderPeakBits)),
                ReadNullablePeak(Volatile.Read(ref s.LastCapturePeakBits)),
                hijacked,
                hijackedBy,
                expectedCap,
                sonarRunning);
        }

        public LoopbackTestResult RunLoopbackSelfTest(string? preferredDevice = null)
        {
            lock (_startLock)
            {
                lock (_lock)
                {
                    if (_disposed || _active != null)
                    {
                        return new LoopbackTestResult(
                            LoopbackTestStatus.RejectedActiveSession,
                            "",
                            "",
                            0f,
                            null,
                            0,
                            "Stop the active microphone session before running the loopback test.");
                    }
                }

                string target = preferredDevice ?? TargetDevice;
                var renders = _backend.ListRenderEndpoints();
                var captures = _backend.ListCaptureEndpoints();
                MicAudioEndpoint? endpoint = ResolveVirtualMicEndpoint(target, renders, captures)
                    ?? ResolveVirtualMicEndpoint(target, renders);
                if (endpoint == null)
                {
                    return new LoopbackTestResult(
                        LoopbackTestStatus.MissingVirtualMic,
                        "",
                        "",
                        0f,
                        null,
                        0,
                        "No virtual microphone found. Install Steam Streaming Microphone or VB-CABLE.");
                }

                if (!WasapiMicBackend.IsKnownVirtualMicEndpointName(endpoint.Value.Name))
                {
                    DebugLogger.Log($"MicShare: loopback self-test blocked for non-virtual device '{endpoint.Value.Name}'");
                    return new LoopbackTestResult(
                        LoopbackTestStatus.RejectedNonVirtual,
                        endpoint.Value.Name,
                        "",
                        0f,
                        null,
                        0,
                        "Loopback test is only allowed for Steam Streaming Microphone or VB-CABLE.");
                }

                var pairedCapture = WasapiMicBackend.FindPairedCaptureEndpoint(endpoint.Value.Name, captures);
                if (pairedCapture == null)
                {
                    return new LoopbackTestResult(
                        LoopbackTestStatus.MissingPairedCapture,
                        endpoint.Value.Name,
                        "",
                        0f,
                        null,
                        0,
                        $"No paired capture microphone found for '{endpoint.Value.Name}'.");
                }

                if (!WasapiMicBackend.IsKnownVirtualMicEndpointName(pairedCapture.Value.Name))
                {
                    return new LoopbackTestResult(
                        LoopbackTestStatus.RejectedNonVirtual,
                        endpoint.Value.Name,
                        pairedCapture.Value.Name,
                        0f,
                        null,
                        0,
                        "Loopback test is only allowed for Steam Streaming Microphone or VB-CABLE.");
                }

                return _backend.RunLoopbackTest(endpoint.Value, pairedCapture.Value);
            }
        }

        public string HandleStart(string clientId, Func<byte[], string?> wrapForClient)
        {
            bool notifyReplaced = false;
            bool notifyChanged = false;
            string reply;

            lock (_startLock)
            {
                if (_disposed || !Enabled)
                {
                    SetDiagnostic("Declined: disabled", "disabled");
                    DebugLogger.Log($"MicShare: MICSTART declined for {clientId} (disabled)");
                    notifyChanged = true;
                    reply = ErrorJson("disabled");
                }
                else if (IsStreamActiveProvider == null || !IsStreamActiveProvider())
                {
                    SetDiagnostic("Declined: no_stream", "no_stream");
                    DebugLogger.Log($"MicShare: MICSTART declined for {clientId} (no_stream)");
                    notifyChanged = true;
                    reply = ErrorJson("no_stream");
                }
                else
                {
                    ActiveSession? existingToReplace = null;
                    bool busy = false;
                    lock (_lock)
                    {
                        if (_active != null)
                        {
                            if (!string.Equals(_active.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                            {
                                busy = true;
                            }
                            else
                            {
                                existingToReplace = _active;
                            }
                        }
                    }

                    if (busy)
                    {
                        DebugLogger.Log($"MicShare: MICSTART declined for {clientId} (busy)");
                        reply = ErrorJson("busy");
                    }
                    else
                    {
                        if (existingToReplace != null)
                        {
                            if (!TearDown(existingToReplace, "restarted by same client"))
                                existingToReplace.TearDownDone.Wait(2000);
                            notifyReplaced = true;
                        }

                        var renders = _backend.ListRenderEndpoints();
                        var captures = _backend.ListCaptureEndpoints();
                        MicAudioEndpoint? endpoint = ResolveVirtualMicEndpoint(TargetDevice, renders, captures);
                        bool needsCaptureEnable = endpoint != null
                            && WasapiMicBackend.IsKnownVirtualMicEndpointName(endpoint.Value.Name)
                            && WasapiMicBackend.FindPairedCaptureEndpoint(endpoint.Value.Name, captures) == null;
                        if (endpoint == null || needsCaptureEnable)
                        {
                            int enabled = 0;
                            try { enabled = _backend.TryEnableDisabledVirtualMic(); } catch { }
                            if (enabled > 0)
                            {
                                for (int i = 0; i <= 5; i++)
                                {
                                    if (i > 0) Thread.Sleep(100);
                                    renders = _backend.ListRenderEndpoints();
                                    captures = _backend.ListCaptureEndpoints();
                                    endpoint = ResolveVirtualMicEndpoint(TargetDevice, renders, captures);
                                    if (endpoint != null
                                        && (!WasapiMicBackend.IsKnownVirtualMicEndpointName(endpoint.Value.Name)
                                            || WasapiMicBackend.FindPairedCaptureEndpoint(endpoint.Value.Name, captures) != null))
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        // Fallback to render-only when no paired capture exists (e.g. AutoSwitchDefaultMic off).
                        endpoint ??= ResolveVirtualMicEndpoint(TargetDevice, _backend.ListRenderEndpoints());
                        if (endpoint == null)
                        {
                            SetDiagnostic("Declined: no_virtual_mic", "no_virtual_mic");
                            DebugLogger.Log($"MicShare: MICSTART declined for {clientId} (no_virtual_mic)");
                            notifyChanged = true;
                            reply = ErrorJson("no_virtual_mic");
                        }
                        else
                        {
                            reply = StartSessionLocked(clientId, endpoint.Value, wrapForClient, out notifyChanged);
                        }
                    }
                }
            }

            if (notifyReplaced || notifyChanged) StateChanged?.Invoke();
            return reply;
        }

        private string StartSessionLocked(string clientId, MicAudioEndpoint endpoint, Func<byte[], string?> wrapForClient, out bool notifyChanged)
        {
            notifyChanged = true;
            byte[] key = RandomNumberGenerator.GetBytes(MicCrypto.KeySize);
            byte[] sid = RandomNumberGenerator.GetBytes(MicCrypto.SessionIdSize);
            string? wrappedKey = wrapForClient(key);
            if (string.IsNullOrWhiteSpace(wrappedKey))
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(sid);
                SetDiagnostic("Declined: no_cert", "no_cert");
                DebugLogger.Log($"MicShare: MICSTART declined for {clientId} (no_cert)");
                return ErrorJson("no_cert");
            }

            UdpClient? udp = null;
            try
            {
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, _udpPort));
                udp.Client.ReceiveBufferSize = 262_144;
            }
            catch (SocketException ex)
            {
                DebugLogger.Log($"MicShare: UDP bind failed on port {_udpPort}: {ex.Message}");
                udp?.Dispose();
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(sid);
                SetDiagnostic("Declined: udp_bind_failed", "udp_bind_failed");
                return ErrorJson("udp_bind_failed");
            }

            int boundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            AesGcm? gcm = null;
            IOpusDecoder? decoder = null;
            CancellationTokenSource? cts = null;
            ActiveSession? session = null;

            try
            {
                // Force pure managed Concentus decoder — never probe or load native opus.dll.
                OpusCodecFactory.AttemptToUseNativeLibrary = false;
                decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
                var jitter = new MicJitterBuffer(JitterBufferMs);
                gcm = new AesGcm(key, MicCrypto.TagSize);
                cts = new CancellationTokenSource();

                var captures = _backend.ListCaptureEndpoints();
                var pairedCapture = WasapiMicBackend.FindPairedCaptureEndpoint(endpoint.Name, captures);

                // Strictly unmute/normalize levels only for known virtual microphones, never physical speakers.
                if (WasapiMicBackend.IsKnownVirtualMicEndpointName(endpoint.Name))
                    _backend.EnsureVirtualMicLevels(endpoint, pairedCapture);

                DefaultCaptureState prevDefault = _backend.GetDefaultCaptureState();
                bool sonarRunning = _backend.IsSonarRunning();
                long nowMs = Environment.TickCount64;

                session = new ActiveSession
                {
                    ClientId = clientId,
                    RenderDeviceId = endpoint.Id,
                    DeviceName = endpoint.Name,
                    CaptureDeviceId = pairedCapture?.Id ?? "",
                    Port = boundPort,
                    Key = key,
                    Sid = sid,
                    Gcm = gcm,
                    Udp = udp,
                    Decoder = decoder,
                    Jitter = jitter,
                    Cts = cts,
                    StartedMs = nowMs,
                    LastDiagLogMs = nowMs,
                    LastPacketMs = nowMs,
                    SonarRunning = sonarRunning,
                };

                var created = session;
                IDisposable? sink = _backend.OpenRenderSink(
                    endpoint,
                    pcmOut => FillPcmFrame(created, pcmOut),
                    reason => OnSinkFault(created, reason),
                    out string? sinkError);

                if (sink == null)
                {
                    string evt = string.IsNullOrWhiteSpace(sinkError)
                        ? "Declined: audio sink init failed"
                        : $"Declined: audio sink init failed ({sinkError})";
                    string err = string.IsNullOrWhiteSpace(sinkError)
                        ? "sink_init_failed"
                        : $"sink_init_failed: {sinkError}";
                    SetDiagnostic(evt, err);
                    TearDown(created, "audio sink init failed", updateDiagnostic: false);
                    return ErrorJson("no_virtual_mic");
                }
                created.Sink = sink;

                CancellationToken ct = created.Cts.Token;
                bool raceLost = false;
                string? earlyFault = null;
                lock (_lock)
                {
                    if (created.EarlyFault != null)
                    {
                        earlyFault = created.EarlyFault;
                    }
                    else if (_disposed || _active != null)
                    {
                        raceLost = true;
                    }
                    else
                    {
                        _active = created;
                        created.ReceiveTask = Task.Run(() => ReceiveLoopAsync(created, ct));
                    }
                }

                if (earlyFault != null)
                {
                    SetDiagnostic($"Declined: audio sink faulted ({earlyFault})", $"sink_init_failed: {earlyFault}");
                    TearDown(created, $"early fault: {earlyFault}", updateDiagnostic: false);
                    return ErrorJson("no_virtual_mic");
                }

                if (raceLost)
                {
                    string reason = _disposed ? "disabled" : "busy";
                    SetDiagnostic($"Declined: {reason}", reason);
                    TearDown(created, _disposed ? "disposed" : "concurrent start", updateDiagnostic: false);
                    return ErrorJson(reason);
                }

                string activeEvent = "Active: streaming (auto-switch off)";
                if (AutoSwitchDefaultMic)
                {
                    if (pairedCapture != null)
                    {
                        bool alreadyDefault = prevDefault.Console != null
                            && string.Equals(prevDefault.Console.Value.Id, pairedCapture.Value.Id, StringComparison.OrdinalIgnoreCase)
                            && (prevDefault.Communications == null
                                || string.Equals(prevDefault.Communications.Value.Id, pairedCapture.Value.Id, StringComparison.OrdinalIgnoreCase));

                        var snapshot = _backend.SwitchDefaultCaptureTo(pairedCapture.Value.Id);
                        if (snapshot != null)
                        {
                            bool restoreNow;
                            lock (_lock)
                            {
                                restoreNow = !ReferenceEquals(_active, created) || Volatile.Read(ref created.Stopped) != 0;
                                if (!restoreNow)
                                {
                                    created.SavedDefaultCapture = snapshot;
                                    created.ExpectedCaptureId = pairedCapture.Value.Id;
                                    created.ExpectedCaptureName = pairedCapture.Value.Name;
                                }
                            }
                            if (restoreNow)
                                _backend.RestoreDefaultCapture(snapshot);
                            else
                                activeEvent = "Active: switched default mic";
                        }
                        else
                        {
                            if (alreadyDefault)
                            {
                                lock (_lock)
                                {
                                    if (ReferenceEquals(_active, created) && Volatile.Read(ref created.Stopped) == 0)
                                    {
                                        created.ExpectedCaptureId = pairedCapture.Value.Id;
                                        created.ExpectedCaptureName = pairedCapture.Value.Name;
                                    }
                                }
                            }
                            activeEvent = "Active: default mic unchanged";
                        }
                    }
                    else
                    {
                        activeEvent = "Active: no paired capture mic";
                    }
                }
                lock (_lock)
                {
                    if (ReferenceEquals(_active, created) && Volatile.Read(ref created.Stopped) == 0)
                    {
                        _lastEvent = activeEvent;
                        _lastError = "";
                    }
                }

                EndpointDiagnosticSnapshot? renderDiag = _backend.InspectEndpoint(endpoint.Id);
                EndpointDiagnosticSnapshot? captureDiag = pairedCapture != null ? _backend.InspectEndpoint(pairedCapture.Value.Id) : null;
                string prevDefaultName = prevDefault.Console?.Name ?? prevDefault.Communications?.Name ?? "none";
                string targetCaptureName = AutoSwitchDefaultMic && pairedCapture != null
                    ? pairedCapture.Value.Name
                    : "(auto-switch off)";

                DebugLogger.Log(
                    $"MicShare: diag start — render='{endpoint.Name}' fmt={renderDiag?.Format?.ToString() ?? "?"} " +
                    $"excl={renderDiag?.ExclusiveAllowed?.ToString() ?? "?"} vol=({FormatVolumeDiag(renderDiag?.Volume)}) | " +
                    $"capture='{(pairedCapture?.Name ?? "none")}' fmt={captureDiag?.Format?.ToString() ?? "?"} " +
                    $"excl={captureDiag?.ExclusiveAllowed?.ToString() ?? "?"} vol=({FormatVolumeDiag(captureDiag?.Volume)}) | " +
                    $"default='{prevDefaultName}' -> '{targetCaptureName}' | sonarRunning={sonarRunning}");
                DebugLogger.Log($"MicShare: started for {clientId} on UDP {boundPort} -> '{endpoint.Name}'");

                return JsonSerializer.Serialize(new
                {
                    v = 1,
                    ok = true,
                    port = boundPort,
                    sid = Convert.ToHexString(sid).ToLowerInvariant(),
                    key = wrappedKey,
                    codec = "opus",
                    rate = SampleRate,
                    channels = Channels,
                    frameMs = FrameMs,
                    device = endpoint.Name,
                });
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"MicShare: start failed: {ex.Message}");
                SetDiagnostic($"Declined: start failed ({ex.Message})", $"start_failed: {ex.Message}");
                if (session != null)
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_active, session)) _active = null;
                    }
                    TearDown(session, "start exception", updateDiagnostic: false);
                }
                else
                {
                    cts?.Dispose();
                    decoder?.Dispose();
                    gcm?.Dispose();
                    udp.Dispose();
                    CryptographicOperations.ZeroMemory(key);
                    CryptographicOperations.ZeroMemory(sid);
                }
                return ErrorJson("no_virtual_mic");
            }
        }

        public string HandleEnd(string clientId)
        {
            ActiveSession? toStop = null;
            lock (_lock)
            {
                if (_active != null && string.Equals(_active.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                    toStop = _active;
            }
            if (toStop != null)
            {
                if (TearDown(toStop, "MICEND"))
                    StateChanged?.Invoke();
                else
                    toStop.TearDownDone.Wait(2000);
            }
            return "{\"v\":1,\"ok\":true}";
        }

        public string HandleStatus()
        {
            var s = GetStatusSnapshot();
            double? peakDbfs = s.DecodedPeakDbfs is { } pd && double.IsFinite(pd) ? Math.Round(pd, 1) : null;
            double? rmsDbfs = s.DecodedRmsDbfs is { } rd && double.IsFinite(rd) ? Math.Round(rd, 1) : null;
            float? renderPeak = s.RenderPeak is { } rp && float.IsFinite(rp) ? rp : null;
            float? capturePeak = s.CapturePeak is { } cp && float.IsFinite(cp) ? cp : null;
            return JsonSerializer.Serialize(new
            {
                v = 1,
                ok = true,
                enabled = s.Enabled,
                active = s.Active,
                client = s.ClientId,
                device = s.DeviceName,
                port = s.Port,
                packetsRx = s.PacketsRx,
                voicePacketsRx = s.VoicePacketsRx,
                keepalivePacketsRx = s.KeepalivePacketsRx,
                packetsDropped = s.PacketsDropped,
                plcFrames = s.PlcFrames,
                decodedFrames = s.DecodedFrames,
                decodedNonSilentFrames = s.DecodedNonSilentFrames,
                decodedPeakAbs = s.DecodedPeakAbs,
                decodedPeakDbfs = peakDbfs,
                decodedRmsAbs = s.DecodedRmsAbs,
                decodedRmsDbfs = rmsDbfs,
                recentDecodedPeakAbs = s.RecentDecodedPeakAbs,
                recentDecodedRmsAbs = s.RecentDecodedRmsAbs,
                renderPeak,
                capturePeak,
                clientSilenceWarning = s.ClientSilenceWarning,
                defaultCaptureHijacked = s.DefaultCaptureHijacked,
                hijackedByDevice = s.HijackedByDevice,
                sonarRunning = s.SonarRunning,
                lastEvent = s.LastEvent,
                lastError = s.LastError,
            });
        }

        public void StopSession(string reason)
        {
            ActiveSession? toStop;
            lock (_lock) toStop = _active;
            if (toStop == null) return;
            if (TearDown(toStop, reason))
                StateChanged?.Invoke();
            else
                toStop.TearDownDone.Wait(2000);
        }

        private void OnSinkFault(ActiveSession session, string reason)
        {
            bool isActive;
            lock (_lock)
            {
                session.EarlyFault ??= reason;
                isActive = ReferenceEquals(_active, session);
            }
            if (!isActive) return;
            if (TearDown(session, reason, updateDiagnostic: true, isFault: true))
                StateChanged?.Invoke();
        }

        private void StopIfSame(ActiveSession session, string reason, bool isFault = false)
        {
            bool isActive;
            lock (_lock) isActive = ReferenceEquals(_active, session);
            if (!isActive) return;
            if (TearDown(session, reason, updateDiagnostic: true, isFault: isFault))
                StateChanged?.Invoke();
        }

        private static bool FillPcmFrame(ActiveSession session, Span<short> pcmOut)
        {
            session.Jitter.PopFrame(out MicJitterAction action, out byte[]? payload);
            if (action == MicJitterAction.Silence)
            {
                pcmOut.Clear();
                return false;
            }

            try
            {
                int decoded = action switch
                {
                    MicJitterAction.DecodeVoice => session.Decoder.Decode(payload!, pcmOut, FrameSamples, decode_fec: false),
                    MicJitterAction.DecodeFec   => session.Decoder.Decode(payload!, pcmOut, FrameSamples, decode_fec: true),
                    _                           => session.Decoder.Decode(ReadOnlySpan<byte>.Empty, pcmOut, FrameSamples, decode_fec: false),
                };
                if (decoded <= 0)
                {
                    pcmOut.Clear();
                    return false;
                }
                if (decoded < pcmOut.Length)
                    pcmOut.Slice(decoded).Clear();

                var (framePeak, frameRms) = PcmFormatConverter.ComputePeakAndRmsAbs(pcmOut.Slice(0, decoded));
                Interlocked.Increment(ref session.DecodedFrames);
                if (framePeak >= SilencePeakThreshold)
                    Interlocked.Increment(ref session.DecodedNonSilentFrames);
                UpdateMax(ref session.DecodedPeakAbs, framePeak);
                UpdateMax(ref session.DecodedRmsAbs, frameRms);

                long now = Environment.TickCount64;
                int prevRecent = Volatile.Read(ref session.RecentDecodedPeakAbs);
                long prevRecentMs = Volatile.Read(ref session.RecentDecodedPeakMs);
                if (framePeak >= prevRecent || now - prevRecentMs >= RecentPeakWindowMs)
                {
                    Volatile.Write(ref session.RecentDecodedPeakAbs, framePeak);
                    Volatile.Write(ref session.RecentDecodedRmsAbs, frameRms);
                    Volatile.Write(ref session.RecentDecodedPeakMs, now);
                }
                return true;
            }
            catch
            {
                pcmOut.Clear();
                if (action == MicJitterAction.DecodeVoice)
                    Interlocked.Increment(ref session.DecodeDropped);
                return false;
            }
        }

        private static async Task ReceiveLoopAsync(ActiveSession session, CancellationToken ct)
        {
            byte[] plainBuf = new byte[MicCrypto.MaxCiphertextSize];

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    UdpReceiveResult result = await session.Udp.ReceiveAsync(ct).ConfigureAwait(false);
                    if (!MicCrypto.TryOpen(
                            session.Gcm,
                            session.Sid,
                            result.Buffer,
                            ref session.Replay,
                            plainBuf,
                            out byte flags,
                            out uint seq,
                            out int plainLen))
                    {
                        Interlocked.Increment(ref session.PacketsDropped);
                        continue;
                    }

                    Interlocked.Increment(ref session.PacketsRx);
                    if (flags == MicCrypto.FlagKeepalive)
                        Interlocked.Increment(ref session.KeepalivePacketsRx);
                    else
                        Interlocked.Increment(ref session.VoicePacketsRx);
                    Volatile.Write(ref session.LastPacketMs, Environment.TickCount64);
                    session.Jitter.Push(seq, flags == MicCrypto.FlagKeepalive, plainBuf.AsSpan(0, plainLen));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            catch (Exception ex)
            {
                DebugLogger.Log($"MicShare: UDP receive loop stopped: {ex.Message}");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBuf);
            }
        }

        private void SweepIdle()
        {
            if (Interlocked.Exchange(ref _sweepRunning, 1) != 0) return;
            try
            {
                ActiveSession? current;
                lock (_lock) current = _active;
                if (current == null || Volatile.Read(ref current.Stopped) != 0) return;

                long now = Environment.TickCount64;
                if (now - Volatile.Read(ref current.LastPacketMs) > _idleTimeoutMs)
                {
                    StopIfSame(current, $"idle timeout ({_idleTimeoutMs / 1000} s)");
                    return;
                }

                var probe = IsStreamActiveProvider;
                if (probe != null)
                {
                    bool streamLive = true;
                    try { streamLive = probe(); } catch { streamLive = true; }

                    if (streamLive)
                    {
                        Volatile.Write(ref current.InactiveStreamSinceMs, 0);
                    }
                    else
                    {
                        long since = Volatile.Read(ref current.InactiveStreamSinceMs);
                        if (since == 0)
                        {
                            Volatile.Write(ref current.InactiveStreamSinceMs, now);
                        }
                        else if (now - since >= _streamGoneGraceMs)
                        {
                            StopIfSame(current, "stream inactive");
                            return;
                        }
                    }
                }

                PollSessionDiagnostics(current, now);
            }
            finally
            {
                Volatile.Write(ref _sweepRunning, 0);
            }
        }

        private void PollSessionDiagnostics(ActiveSession session, long now)
        {
            float? renderPeak = null;
            float? capturePeak = null;
            try { renderPeak = _backend.ReadEndpointPeak(session.RenderDeviceId); } catch { }
            if (!string.IsNullOrEmpty(session.CaptureDeviceId))
            {
                try { capturePeak = _backend.ReadEndpointPeak(session.CaptureDeviceId); } catch { }
            }
            UpdatePeakBits(ref session.LastRenderPeakBits, ref session.MaxRenderPeakBits, renderPeak);
            UpdatePeakBits(ref session.LastCapturePeakBits, ref session.MaxCapturePeakBits, capturePeak);

            bool stateChanged = false;
            string expectedId;
            string expectedName;
            lock (_lock)
            {
                if (!ReferenceEquals(_active, session) || Volatile.Read(ref session.Stopped) != 0)
                    return;
                expectedId = session.ExpectedCaptureId;
                expectedName = session.ExpectedCaptureName;
            }

            string currentDefaultName = expectedName;
            bool hijackedNow = false;
            if (AutoSwitchDefaultMic && !string.IsNullOrEmpty(expectedId))
            {
                DefaultCaptureState def = default;
                try { def = _backend.GetDefaultCaptureState(); } catch { }

                MicAudioEndpoint? hijacker = null;
                if (def.Console != null && !string.Equals(def.Console.Value.Id, expectedId, StringComparison.OrdinalIgnoreCase))
                    hijacker = def.Console.Value;
                else if (def.Communications != null && !string.Equals(def.Communications.Value.Id, expectedId, StringComparison.OrdinalIgnoreCase))
                    hijacker = def.Communications.Value;

                bool sonarRunning = false;
                if (hijacker != null)
                {
                    try { sonarRunning = _backend.IsSonarRunning(); } catch { }
                }

                lock (_lock)
                {
                    if (!ReferenceEquals(_active, session) || Volatile.Read(ref session.Stopped) != 0)
                        return;

                    if (hijacker != null)
                    {
                        hijackedNow = true;
                        currentDefaultName = hijacker.Value.Name;
                        if (!session.DefaultCaptureHijacked ||
                            !string.Equals(session.HijackedByDevice, hijacker.Value.Name, StringComparison.Ordinal))
                        {
                            DebugLogger.Log(
                                $"MicShare: default capture hijacked — expected '{expectedName}', now '{hijacker.Value.Name}' (sonarRunning={sonarRunning})");
                            stateChanged = true;
                        }
                        session.DefaultCaptureHijacked = true;
                        session.HijackedByDevice = hijacker.Value.Name;
                        session.SonarRunning = sonarRunning;
                    }
                    else if (session.DefaultCaptureHijacked)
                    {
                        session.DefaultCaptureHijacked = false;
                        session.HijackedByDevice = "";
                        DebugLogger.Log($"MicShare: default capture back on '{expectedName}'");
                        stateChanged = true;
                    }
                }
            }
            else if (string.IsNullOrEmpty(currentDefaultName))
            {
                currentDefaultName = "(auto-switch off)";
            }

            if (stateChanged)
                StateChanged?.Invoke();

            long nonSilent = Interlocked.Read(ref session.DecodedNonSilentFrames);
            int peakAbs = Volatile.Read(ref session.DecodedPeakAbs);
            if (nonSilent >= 50 &&
                peakAbs >= 64 &&
                now - session.StartedMs >= DiagLogPeriodMs &&
                renderPeak is >= 0.005f &&
                capturePeak is <= 0.0005f)
            {
                bool logNote = false;
                lock (_lock)
                {
                    if (!session.LoggedCaptureZeroNote && ReferenceEquals(_active, session))
                    {
                        session.LoggedCaptureZeroNote = true;
                        logNote = true;
                    }
                }
                if (logNote)
                {
                    DebugLogger.Log(
                        "MicShare: diag note — decoded/render audio is active, capturePeak=0.000 " +
                        "(no app recording or virtual loopback driver silent; run Test loopback when idle)");
                }
            }

            if (now - Volatile.Read(ref session.LastDiagLogMs) >= DiagLogPeriodMs)
            {
                Volatile.Write(ref session.LastDiagLogMs, now);
                long voice = Interlocked.Read(ref session.VoicePacketsRx);
                long ka = Interlocked.Read(ref session.KeepalivePacketsRx);
                long drop = Interlocked.Read(ref session.PacketsDropped)
                          + Interlocked.Read(ref session.DecodeDropped)
                          + session.Jitter.PacketsDropped;
                long decoded = Interlocked.Read(ref session.DecodedFrames);
                int rmsAbs = Volatile.Read(ref session.DecodedRmsAbs);
                bool recentFresh = now - Volatile.Read(ref session.RecentDecodedPeakMs) <= RecentPeakDecayMs;
                int recentPeak = recentFresh ? Volatile.Read(ref session.RecentDecodedPeakAbs) : 0;
                int recentRms = recentFresh ? Volatile.Read(ref session.RecentDecodedRmsAbs) : 0;

                DebugLogger.Log(
                    $"MicShare: diag 5s — voice={voice}, keepalive={ka}, drop={drop}, plc={session.Jitter.PlcFrames}, " +
                    $"decoded={decoded} (nonSilent={nonSilent}), peak={peakAbs} ({FormatPeakDbfs(peakAbs)}), " +
                    $"rms={rmsAbs} ({FormatPeakDbfs(rmsAbs)}), recentPeak={recentPeak}, recentRms={recentRms}, " +
                    $"renderPeak={FormatMeter(renderPeak)}, capturePeak={FormatMeter(capturePeak)}, " +
                    $"default='{currentDefaultName}', hijacked={hijackedNow}");
            }
        }

        private static void UpdateMax(ref int target, int value)
        {
            while (true)
            {
                int current = Volatile.Read(ref target);
                if (value <= current) return;
                if (Interlocked.CompareExchange(ref target, value, current) == current) return;
            }
        }

        private static void UpdatePeakBits(ref int lastBits, ref int maxBits, float? value)
        {
            if (!value.HasValue || !float.IsFinite(value.Value)) return;
            float clamped = Math.Clamp(value.Value, 0f, 1f);
            int bits = BitConverter.SingleToInt32Bits(clamped);
            Volatile.Write(ref lastBits, bits);
            while (true)
            {
                int currentBits = Volatile.Read(ref maxBits);
                float current = BitConverter.Int32BitsToSingle(currentBits);
                if (clamped <= current) return;
                if (Interlocked.CompareExchange(ref maxBits, bits, currentBits) == currentBits) return;
            }
        }

        private static float? ReadNullablePeak(int bits)
        {
            float v = BitConverter.Int32BitsToSingle(bits);
            return float.IsFinite(v) && v >= 0f ? v : null;
        }

        private static string FormatMeter(float? peak) =>
            peak.HasValue && float.IsFinite(peak.Value)
                ? peak.Value.ToString("0.000", CultureInfo.InvariantCulture)
                : "n/a";

        private static string FormatVolumeDiag(AudioVolumeLevel? vol) =>
            vol.HasValue ? WasapiMicBackend.FormatVolumeLevel(vol.Value) : "n/a";

        private bool TearDown(ActiveSession session, string reason, bool updateDiagnostic = true, bool isFault = false)
        {
            if (Interlocked.Exchange(ref session.Stopped, 1) != 0) return false;

            try
            {
                if (updateDiagnostic && !string.Equals(reason, "restarted by same client", StringComparison.Ordinal))
                {
                    if (isFault)
                        SetDiagnostic($"Fault: {reason}", reason);
                    else
                        SetDiagnostic($"Stopped: {reason}", "");
                }

                try { session.Cts.Cancel(); } catch { }
                try { session.Udp.Dispose(); } catch { }
                if (session.ReceiveTask != null)
                {
                    try { session.ReceiveTask.Wait(500); } catch { }
                }
                try { session.Sink?.Dispose(); } catch { }

                DefaultCaptureSnapshot? snap;
                lock (_lock)
                {
                    snap = session.SavedDefaultCapture;
                    session.SavedDefaultCapture = null;
                }
                if (snap != null)
                {
                    try { _backend.RestoreDefaultCapture(snap); } catch { }
                }

                try { session.Decoder.Dispose(); } catch { }
                try { session.Gcm.Dispose(); } catch { }
                try { session.Cts.Dispose(); } catch { }

                CryptographicOperations.ZeroMemory(session.Key);
                CryptographicOperations.ZeroMemory(session.Sid);

                long rx = Interlocked.Read(ref session.PacketsRx);
                long voice = Interlocked.Read(ref session.VoicePacketsRx);
                long ka = Interlocked.Read(ref session.KeepalivePacketsRx);
                long drop = Interlocked.Read(ref session.PacketsDropped)
                          + Interlocked.Read(ref session.DecodeDropped)
                          + session.Jitter.PacketsDropped;
                long decoded = Interlocked.Read(ref session.DecodedFrames);
                long nonSilent = Interlocked.Read(ref session.DecodedNonSilentFrames);
                int peakAbs = Volatile.Read(ref session.DecodedPeakAbs);
                int rmsAbs = Volatile.Read(ref session.DecodedRmsAbs);
                float? maxRenderPeak = ReadNullablePeak(Volatile.Read(ref session.MaxRenderPeakBits));
                float? maxCapturePeak = ReadNullablePeak(Volatile.Read(ref session.MaxCapturePeakBits));
                bool hijacked;
                lock (_lock) hijacked = session.DefaultCaptureHijacked;
                DebugLogger.Log(
                    $"MicShare: stopped for {session.ClientId} ({reason}) — rx={rx} (voice={voice}, keepalive={ka}), " +
                    $"dropped={drop}, plc={session.Jitter.PlcFrames}, decoded={decoded} (nonSilent={nonSilent}), " +
                    $"peak={peakAbs} ({FormatPeakDbfs(peakAbs)}), rms={rmsAbs} ({FormatPeakDbfs(rmsAbs)}), " +
                    $"maxRenderPeak={FormatMeter(maxRenderPeak)}, maxCapturePeak={FormatMeter(maxCapturePeak)}, " +
                    $"defaultHijacked={hijacked}");
                return true;
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_active, session))
                        _active = null;
                }
                session.TearDownDone.Set();
            }
        }

        private void OnProcessExit(object? sender, EventArgs e)
        {
            try { StopSession("process exit"); } catch { }
        }

        private static string ErrorJson(string err)
            => $"{{\"v\":1,\"ok\":false,\"err\":\"{err}\"}}";

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _sweepTimer.Dispose();
            StopSession("disposed");
        }
    }
}
