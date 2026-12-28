using System;
using System.Collections.Generic;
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
        string LastError = "");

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
            public required string DeviceName;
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
            public long LastPacketMs;
            public long InactiveStreamSinceMs;
            public long PacketsRx;
            public long PacketsDropped;
            public long DecodeDropped;
            public Task? ReceiveTask;
            public string? EarlyFault;
            public int Stopped;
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

        internal static MicAudioEndpoint? ResolveVirtualMicEndpoint(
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
            lock (_lock)
            {
                s = _active;
                lastEvent = _lastEvent;
                lastError = _lastError;
            }

            if (s == null)
                return new MicStatusSnapshot(Enabled, false, "", "", _udpPort == 0 ? DefaultPort : _udpPort, 0, 0, 0, lastEvent, lastError);

            long dropped = Interlocked.Read(ref s.PacketsDropped)
                         + Interlocked.Read(ref s.DecodeDropped)
                         + s.Jitter.PacketsDropped;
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
                lastError);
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
                                _active = null;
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
                            TearDown(existingToReplace, "restarted by same client");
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

            if (notifyReplaced) StateChanged?.Invoke();
            if (notifyChanged) StateChanged?.Invoke();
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

                session = new ActiveSession
                {
                    ClientId = clientId,
                    DeviceName = endpoint.Name,
                    Port = boundPort,
                    Key = key,
                    Sid = sid,
                    Gcm = gcm,
                    Udp = udp,
                    Decoder = decoder,
                    Jitter = jitter,
                    Cts = cts,
                    LastPacketMs = Environment.TickCount64,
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
                    var capture = WasapiMicBackend.FindPairedCaptureEndpoint(
                        endpoint.Name, _backend.ListCaptureEndpoints());
                    if (capture != null)
                    {
                        var snapshot = _backend.SwitchDefaultCaptureTo(capture.Value.Id);
                        if (snapshot != null)
                        {
                            bool restoreNow;
                            lock (_lock)
                            {
                                restoreNow = !ReferenceEquals(_active, created) || Volatile.Read(ref created.Stopped) != 0;
                                if (!restoreNow)
                                    created.SavedDefaultCapture = snapshot;
                            }
                            if (restoreNow)
                                _backend.RestoreDefaultCapture(snapshot);
                            else
                                activeEvent = "Active: switched default mic";
                        }
                        else
                        {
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
                {
                    toStop = _active;
                    _active = null;
                }
            }
            if (toStop != null)
            {
                TearDown(toStop, "MICEND");
                StateChanged?.Invoke();
            }
            return "{\"v\":1,\"ok\":true}";
        }

        public string HandleStatus()
        {
            var s = GetStatusSnapshot();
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
                packetsDropped = s.PacketsDropped,
                plcFrames = s.PlcFrames,
                lastEvent = s.LastEvent,
                lastError = s.LastError,
            });
        }

        public void StopSession(string reason)
        {
            ActiveSession? toStop;
            lock (_lock)
            {
                toStop = _active;
                _active = null;
            }
            if (toStop == null) return;
            TearDown(toStop, reason);
            StateChanged?.Invoke();
        }

        private void OnSinkFault(ActiveSession session, string reason)
        {
            bool removed = false;
            lock (_lock)
            {
                session.EarlyFault ??= reason;
                if (ReferenceEquals(_active, session))
                {
                    _active = null;
                    removed = true;
                }
            }
            if (!removed) return;
            TearDown(session, reason, updateDiagnostic: true, isFault: true);
            StateChanged?.Invoke();
        }

        private void StopIfSame(ActiveSession session, string reason, bool isFault = false)
        {
            bool removed = false;
            lock (_lock)
            {
                if (ReferenceEquals(_active, session))
                {
                    _active = null;
                    removed = true;
                }
            }
            if (!removed) return;
            TearDown(session, reason, updateDiagnostic: true, isFault: isFault);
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
                if (current == null) return;

                long now = Environment.TickCount64;
                if (now - Volatile.Read(ref current.LastPacketMs) > _idleTimeoutMs)
                {
                    StopIfSame(current, $"idle timeout ({_idleTimeoutMs / 1000} s)");
                    return;
                }

                var probe = IsStreamActiveProvider;
                if (probe == null) return;

                bool streamLive = true;
                try { streamLive = probe(); } catch { streamLive = true; }

                if (streamLive)
                {
                    Volatile.Write(ref current.InactiveStreamSinceMs, 0);
                    return;
                }

                long since = Volatile.Read(ref current.InactiveStreamSinceMs);
                if (since == 0)
                    Volatile.Write(ref current.InactiveStreamSinceMs, now);
                else if (now - since >= _streamGoneGraceMs)
                    StopIfSame(current, "stream inactive");
            }
            finally
            {
                Volatile.Write(ref _sweepRunning, 0);
            }
        }

        private void TearDown(ActiveSession session, string reason, bool updateDiagnostic = true, bool isFault = false)
        {
            if (Interlocked.Exchange(ref session.Stopped, 1) != 0) return;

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
            long drop = Interlocked.Read(ref session.PacketsDropped)
                      + Interlocked.Read(ref session.DecodeDropped)
                      + session.Jitter.PacketsDropped;
            DebugLogger.Log($"MicShare: stopped for {session.ClientId} ({reason}) — rx={rx}, dropped={drop}, plc={session.Jitter.PlcFrames}");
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
