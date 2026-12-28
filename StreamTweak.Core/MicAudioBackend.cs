using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace StreamTweak
{
    public readonly record struct MicAudioEndpoint(string Id, string Name);

    public sealed record DefaultCaptureSnapshot(string? ConsoleId, string? MultimediaId, string? CommunicationsId);

    public interface IMicAudioBackend
    {
        IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints();
        IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints();
        int TryEnableDisabledVirtualMic();
        IDisposable? OpenRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault);
        DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId);
        void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot);
    }

    /// <summary>
    /// Direct Windows Core Audio / WASAPI COM backend for microphone passthrough.
    /// No external native DLLs — uses inbox MMDevice, AudioClient, and PolicyConfig COM classes.
    /// Never logs audio samples.
    /// </summary>
    public sealed class WasapiMicBackend : IMicAudioBackend
    {
        internal const int PcmSampleRate = 48000;
        internal const int PcmChannels = 1;
        internal const int PcmFrameSamples = 960;

        private const int ERender = 0;
        private const int ECapture = 1;
        private const uint DeviceStateActive = 0x00000001;
        private const uint DeviceStateDisabled = 0x00000002;
        private const uint ClsCtxAll = 0x00000017;
        private const uint StgmRead = 0;

        private const int AudClntShareModeShared = 0;
        private const uint AudClntStreamFlagsEventCallback = 0x00040000;
        private const uint AudClntStreamFlagsAutoConvertPcm = 0x80000000;
        private const uint AudClntStreamFlagsSrcDefaultQuality = 0x08000000;
        private const uint AudClntBufferFlagsSilent = 0x2;

        // 60 ms render buffer in 100-ns units (3 x 20 ms Opus frames).
        private const long RenderBufferDurationHns = 600_000;

        private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid ClsidCPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
        private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

        private static readonly PropertyKey PkeyDeviceFriendlyName = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14,
        };

        private readonly Action<string>? _log;

        public WasapiMicBackend(Action<string>? log = null) => _log = log;

        private void Log(string message) => _log?.Invoke(message);

        public IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints() => ListEndpoints(ERender, DeviceStateActive);

        public IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints() => ListEndpoints(ECapture, DeviceStateActive);

        internal static bool IsKnownVirtualMicEndpointName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);
        }

        internal static MicAudioEndpoint? FindKnownVirtualMicRenderEndpoint(IReadOnlyList<MicAudioEndpoint> renderEndpoints)
        {
            var steam = renderEndpoints.FirstOrDefault(e =>
                e.Name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(steam.Id)) return steam;

            var cable = renderEndpoints.FirstOrDefault(e =>
                e.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrEmpty(cable.Id) ? null : cable;
        }

        public int TryEnableDisabledVirtualMic()
        {
            var candidates = new List<MicAudioEndpoint>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ep in ListEndpoints(ERender, DeviceStateDisabled))
            {
                if (IsKnownVirtualMicEndpointName(ep.Name) && seenIds.Add(ep.Id))
                    candidates.Add(ep);
            }
            foreach (var ep in ListEndpoints(ECapture, DeviceStateDisabled))
            {
                if (IsKnownVirtualMicEndpointName(ep.Name) && seenIds.Add(ep.Id))
                    candidates.Add(ep);
            }

            if (candidates.Count == 0) return 0;

            int enabled = 0;
            object? policyObj = null;
            try
            {
                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy) return 0;

                foreach (var ep in candidates)
                {
                    int hr = policy.SetEndpointVisibility(ep.Id, 1);
                    if (hr >= 0)
                    {
                        enabled++;
                        Log($"MicShare: enabled disabled virtual endpoint '{ep.Name}'");
                    }
                    else
                    {
                        Log($"MicShare: SetEndpointVisibility failed for '{ep.Name}' (0x{hr:X8})");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"MicShare: TryEnableDisabledVirtualMic failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(policyObj);
            }
            return enabled;
        }

        public IDisposable? OpenRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault)
        {
            var sink = new WasapiRenderSink(endpoint, fillPcmFrame, onFault, _log);
            if (!sink.Start())
            {
                sink.Dispose();
                return null;
            }
            return sink;
        }

        public DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId)
        {
            if (string.IsNullOrWhiteSpace(captureDeviceId)) return null;
            object? enumObj = null;
            object? policyObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return null;

                string? prevConsole = GetDefaultEndpointId(enumerator, ECapture, ERole.Console);
                string? prevMultimedia = GetDefaultEndpointId(enumerator, ECapture, ERole.Multimedia);
                string? prevComm = GetDefaultEndpointId(enumerator, ECapture, ERole.Communications);

                if (string.Equals(prevConsole, captureDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prevMultimedia, captureDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prevComm, captureDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy) return null;

                int hrConsole = policy.SetDefaultEndpoint(captureDeviceId, ERole.Console);
                int hrMulti = policy.SetDefaultEndpoint(captureDeviceId, ERole.Multimedia);
                int hrComm = policy.SetDefaultEndpoint(captureDeviceId, ERole.Communications);

                if (hrConsole < 0 && hrMulti < 0 && hrComm < 0)
                {
                    Log($"MicShare: SetDefaultEndpoint failed (0x{hrConsole:X8})");
                    return null;
                }

                Log($"MicShare: default capture switched (console=0x{hrConsole:X8}, comm=0x{hrComm:X8})");
                return new DefaultCaptureSnapshot(prevConsole, prevMultimedia, prevComm);
            }
            catch (Exception ex)
            {
                Log($"MicShare: SwitchDefaultCaptureTo failed: {ex.Message}");
                return null;
            }
            finally
            {
                ReleaseCom(policyObj);
                ReleaseCom(enumObj);
            }
        }

        public void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot)
        {
            object? policyObj = null;
            try
            {
                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy) return;

                if (!string.IsNullOrWhiteSpace(snapshot.ConsoleId))
                    policy.SetDefaultEndpoint(snapshot.ConsoleId, ERole.Console);
                if (!string.IsNullOrWhiteSpace(snapshot.MultimediaId))
                    policy.SetDefaultEndpoint(snapshot.MultimediaId, ERole.Multimedia);
                if (!string.IsNullOrWhiteSpace(snapshot.CommunicationsId))
                    policy.SetDefaultEndpoint(snapshot.CommunicationsId, ERole.Communications);

                Log("MicShare: default capture restored");
            }
            catch (Exception ex)
            {
                Log($"MicShare: RestoreDefaultCapture failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(policyObj);
            }
        }

        public static MicAudioEndpoint? FindPairedCaptureEndpoint(string renderName, IReadOnlyList<MicAudioEndpoint> captureEndpoints)
        {
            if (string.IsNullOrWhiteSpace(renderName) || captureEndpoints.Count == 0) return null;

            if (renderName.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase))
            {
                var steam = captureEndpoints.FirstOrDefault(d =>
                    d.Name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(steam.Id)) return steam;
            }

            if (renderName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
            {
                var cable = captureEndpoints.FirstOrDefault(d =>
                    d.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(cable.Id)) return cable;
            }

            int inputIdx = renderName.IndexOf("Input", StringComparison.OrdinalIgnoreCase);
            if (inputIdx >= 0)
            {
                string swapped = string.Concat(renderName.AsSpan(0, inputIdx), "Output", renderName.AsSpan(inputIdx + 5));
                var match = captureEndpoints.FirstOrDefault(d =>
                    string.Equals(d.Name, swapped, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(match.Id)) return match;
            }

            int lp = renderName.IndexOf('(');
            int rp = lp >= 0 ? renderName.IndexOf(')', lp + 1) : -1;
            if (lp >= 0 && rp > lp + 1)
            {
                string tag = renderName.Substring(lp, rp - lp + 1);
                var byTag = captureEndpoints.FirstOrDefault(d =>
                    d.Name.Contains(tag, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(byTag.Id)) return byTag;
            }

            var sub = captureEndpoints.FirstOrDefault(d =>
                d.Name.Contains(renderName, StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrEmpty(sub.Id) ? null : sub;
        }

        private List<MicAudioEndpoint> ListEndpoints(int dataFlow, uint stateMask)
        {
            var result = new List<MicAudioEndpoint>();
            object? enumObj = null;
            IMMDeviceCollection? collection = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return result;

                int hr = enumerator.EnumAudioEndpoints(dataFlow, stateMask, out collection);
                if (hr < 0 || collection == null) return result;

                if (collection.GetCount(out uint count) < 0) return result;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice? device = null;
                    IPropertyStore? store = null;
                    try
                    {
                        if (collection.Item(i, out device) < 0 || device == null) continue;
                        if (device.GetId(out string id) < 0 || string.IsNullOrEmpty(id)) continue;

                        string name = id;
                        if (device.OpenPropertyStore(StgmRead, out store) >= 0 && store != null)
                        {
                            var key = PkeyDeviceFriendlyName;
                            var prop = default(PropVariant);
                            try
                            {
                                if (store.GetValue(ref key, out prop) >= 0 && prop.vt == 31 && prop.ptr != IntPtr.Zero)
                                    name = Marshal.PtrToStringUni(prop.ptr) ?? id;
                            }
                            finally
                            {
                                PropVariantClear(ref prop);
                            }
                        }

                        result.Add(new MicAudioEndpoint(id, name));
                    }
                    finally
                    {
                        ReleaseCom(store);
                        ReleaseCom(device);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"MicShare: ListEndpoints({dataFlow}, 0x{stateMask:X}) failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(collection);
                ReleaseCom(enumObj);
            }
            return result;
        }

        private static string? GetDefaultEndpointId(IMMDeviceEnumerator enumerator, int dataFlow, ERole role)
        {
            IMMDevice? dev = null;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(dataFlow, role, out dev) < 0 || dev == null)
                    return null;
                return dev.GetId(out string id) >= 0 ? id : null;
            }
            finally
            {
                ReleaseCom(dev);
            }
        }

        private static object? CreateComInstance(Guid clsid)
        {
            Type? type = Type.GetTypeFromCLSID(clsid, throwOnError: false);
            return type == null ? null : Activator.CreateInstance(type);
        }

        private static void ReleaseCom(object? obj)
        {
            if (obj == null) return;
            try
            {
                if (Marshal.IsComObject(obj))
                    Marshal.FinalReleaseComObject(obj);
            }
            catch { }
        }

        // ── Render thread ─────────────────────────────────────────────────────

        private sealed class WasapiRenderSink : IDisposable
        {
            private readonly MicAudioEndpoint _endpoint;
            private readonly Func<Span<short>, bool> _fillPcmFrame;
            private readonly Action<string> _onFault;
            private readonly Action<string>? _log;
            private readonly ManualResetEvent _stopEvent = new(false);
            private readonly ManualResetEventSlim _initDone = new(false);
            private readonly Thread _thread;
            private volatile bool _initOk;
            private int _disposed;
            // Both Run() and Dispose() touch wait handles; the last one to finish disposes them.
            private int _handleUsers = 2;

            public WasapiRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault, Action<string>? log)
            {
                _endpoint = endpoint;
                _fillPcmFrame = fillPcmFrame;
                _onFault = onFault;
                _log = log;
                _thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "MicShareRender",
                    Priority = ThreadPriority.AboveNormal,
                };
                _thread.SetApartmentState(ApartmentState.MTA);
            }

            public bool Start()
            {
                _thread.Start();
                if (!_initDone.Wait(3000))
                {
                    _log?.Invoke($"MicShare: WASAPI init timed out for '{_endpoint.Name}'");
                    return false;
                }
                return _initOk;
            }

            private void Run()
            {
                object? enumObj = null;
                IMMDevice? device = null;
                object? clientObj = null;
                IAudioClient? audioClient = null;
                object? renderObj = null;
                IAudioRenderClient? renderClient = null;
                AutoResetEvent? bufferReady = null;
                IntPtr fmtPtr = IntPtr.Zero;
                bool started = false;
                bool faulted = false;
                string faultReason = "";

                try
                {
                    enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                    if (enumObj is not IMMDeviceEnumerator enumerator)
                        throw new InvalidOperationException("MMDeviceEnumerator unavailable");

                    int hr = enumerator.GetDevice(_endpoint.Id, out device);
                    if (hr < 0 || device == null)
                        throw new COMException("GetDevice failed", hr);

                    Guid iidClient = IidIAudioClient;
                    hr = device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out clientObj);
                    if (hr < 0 || clientObj is not IAudioClient ac)
                        throw new COMException("Activate IAudioClient failed", hr);
                    audioClient = ac;

                    var fmt = new WaveFormatEx
                    {
                        wFormatTag = 1, // WAVE_FORMAT_PCM
                        nChannels = PcmChannels,
                        nSamplesPerSec = PcmSampleRate,
                        wBitsPerSample = 16,
                        nBlockAlign = PcmChannels * 2,
                        nAvgBytesPerSec = PcmSampleRate * PcmChannels * 2,
                        cbSize = 0,
                    };
                    fmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
                    Marshal.StructureToPtr(fmt, fmtPtr, fDeleteOld: false);

                    bool eventDriven = true;
                    uint eventFlags = AudClntStreamFlagsEventCallback | AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality;
                    hr = audioClient.Initialize(AudClntShareModeShared, eventFlags, RenderBufferDurationHns, 0, fmtPtr, IntPtr.Zero);
                    if (hr >= 0)
                    {
                        bufferReady = new AutoResetEvent(false);
                        hr = audioClient.SetEventHandle(bufferReady.SafeWaitHandle.DangerousGetHandle());
                    }

                    if (hr < 0)
                    {
                        eventDriven = false;
                        bufferReady?.Dispose();
                        bufferReady = null;

                        // Never call Initialize twice on one IAudioClient instance per WASAPI contract.
                        ReleaseCom(audioClient);
                        ReleaseCom(clientObj);
                        audioClient = null;
                        clientObj = null;

                        hr = device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out clientObj);
                        if (hr < 0 || clientObj is not IAudioClient retryClient)
                            throw new COMException("Re-activate IAudioClient failed", hr);
                        audioClient = retryClient;

                        uint pollFlags = AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality;
                        hr = audioClient.Initialize(AudClntShareModeShared, pollFlags, RenderBufferDurationHns, 0, fmtPtr, IntPtr.Zero);
                        if (hr < 0)
                            throw new COMException("IAudioClient.Initialize failed", hr);
                    }

                    hr = audioClient.GetBufferSize(out uint bufferFrames);
                    if (hr < 0 || bufferFrames == 0)
                        throw new COMException("GetBufferSize failed", hr);

                    Guid iidRender = IidIAudioRenderClient;
                    hr = audioClient.GetService(ref iidRender, out renderObj);
                    if (hr < 0 || renderObj is not IAudioRenderClient rc)
                        throw new COMException("GetService IAudioRenderClient failed", hr);
                    renderClient = rc;

                    // Pre-fill initial buffer with silence before starting playback.
                    hr = renderClient.GetBuffer(bufferFrames, out _);
                    if (hr < 0)
                        throw new COMException("Initial GetBuffer failed", hr);
                    hr = renderClient.ReleaseBuffer(bufferFrames, AudClntBufferFlagsSilent);
                    if (hr < 0)
                        throw new COMException("Initial ReleaseBuffer failed", hr);

                    hr = audioClient.Start();
                    if (hr < 0)
                        throw new COMException("IAudioClient.Start failed", hr);
                    started = true;

                    _initOk = true;
                    _initDone.Set();

                    short[] pcmBuf = new short[PcmFrameSamples];
                    int pcmOffset = 0;
                    int pcmRemaining = 0;
                    bool pcmActive = false;

                    WaitHandle[] waits = bufferReady != null
                        ? new WaitHandle[] { _stopEvent, bufferReady }
                        : Array.Empty<WaitHandle>();

                    while (!_stopEvent.WaitOne(0))
                    {
                        if (eventDriven)
                        {
                            int idx = WaitHandle.WaitAny(waits, 50);
                            if (idx == 0) break;
                        }
                        else
                        {
                            if (_stopEvent.WaitOne(10)) break;
                        }

                        hr = audioClient.GetCurrentPadding(out uint padding);
                        if (hr < 0)
                        {
                            faulted = true;
                            faultReason = $"audio device lost (0x{hr:X8})";
                            break;
                        }

                        uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                        if (available == 0) continue;

                        hr = renderClient.GetBuffer(available, out IntPtr dataPtr);
                        if (hr < 0)
                        {
                            faulted = true;
                            faultReason = $"GetBuffer failed (0x{hr:X8})";
                            break;
                        }

                        int written = 0;
                        bool anyNonSilent = false;
                        while (written < (int)available)
                        {
                            if (pcmRemaining == 0)
                            {
                                pcmActive = _fillPcmFrame(pcmBuf);
                                pcmOffset = 0;
                                pcmRemaining = pcmBuf.Length;
                            }

                            int chunk = Math.Min((int)available - written, pcmRemaining);
                            Marshal.Copy(pcmBuf, pcmOffset, dataPtr + (written * 2), chunk);
                            anyNonSilent |= pcmActive;
                            pcmOffset += chunk;
                            pcmRemaining -= chunk;
                            written += chunk;
                        }

                        uint releaseFlags = anyNonSilent ? 0u : AudClntBufferFlagsSilent;
                        hr = renderClient.ReleaseBuffer(available, releaseFlags);
                        if (hr < 0)
                        {
                            faulted = true;
                            faultReason = $"ReleaseBuffer failed (0x{hr:X8})";
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_initOk)
                    {
                        _log?.Invoke($"MicShare: WASAPI render init failed for '{_endpoint.Name}': {ex.Message}");
                    }
                    else
                    {
                        faulted = true;
                        faultReason = ex.Message;
                    }
                }
                finally
                {
                    if (!_initDone.IsSet) _initDone.Set();
                    if (started && audioClient != null)
                    {
                        try { audioClient.Stop(); } catch { }
                    }
                    if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
                    bufferReady?.Dispose();
                    ReleaseCom(renderClient);
                    ReleaseCom(renderObj);
                    ReleaseCom(audioClient);
                    ReleaseCom(clientObj);
                    ReleaseCom(device);
                    ReleaseCom(enumObj);
                    ReleaseHandles();
                }

                if (faulted && Volatile.Read(ref _disposed) == 0)
                    _onFault(faultReason);
            }

            private void ReleaseHandles()
            {
                if (Interlocked.Decrement(ref _handleUsers) != 0) return;
                try { _stopEvent.Dispose(); } catch { }
                try { _initDone.Dispose(); } catch { }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { _stopEvent.Set(); } catch { }
                if (_thread.IsAlive && Thread.CurrentThread != _thread)
                    _thread.Join(1500);
                ReleaseHandles();
            }
        }

        // ── COM interop definitions ───────────────────────────────────────────

        private enum ERole : uint
        {
            Console = 0,
            Multimedia = 1,
            Communications = 2,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptr;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection? ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, ERole role, out IMMDevice? ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint pcDevices);
            [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
            [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore? ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out uint pdwState);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant propvar);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig] int GetStreamLatency(out long phnsLatency);
            [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioRenderClient
        {
            [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
            [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
        }

        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat();
            [PreserveSig] int GetDeviceFormat();
            [PreserveSig] int ResetDeviceFormat();
            [PreserveSig] int SetDeviceFormat();
            [PreserveSig] int GetProcessingPeriod();
            [PreserveSig] int SetProcessingPeriod();
            [PreserveSig] int GetShareMode();
            [PreserveSig] int SetShareMode();
            [PreserveSig] int GetPropertyValue();
            [PreserveSig] int SetPropertyValue();
            [PreserveSig] int SetDefaultEndpoint([In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [In, MarshalAs(UnmanagedType.U4)] ERole role);
            [PreserveSig] int SetEndpointVisibility([In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [In] int bVisible);
        }
    }
}
