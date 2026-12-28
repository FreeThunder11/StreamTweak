using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using StreamTweak.Services;

namespace StreamTweak.ViewModels
{
    public sealed class SettingsViewModel : ViewModelBase
    {
        public SettingsViewModel()
        {
            // Re-fire INotifyPropertyChanged on the InfoBar-bound properties whenever
            // AppStateService publishes a new GitHub-release poll result.
            AppStateService.Instance.UpdateAvailabilityChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(IsUpdateAvailable));
                OnPropertyChanged(nameof(UpdateMessage));
            };
        }

        // ── About ─────────────────────────────────────────────────────────────

        public string AppVersion { get; } =
            Assembly.GetExecutingAssembly().GetName().Version is { } v
                ? $"{v.Major}.{v.Minor}.{v.Build}"
                : "10.6.2";

        // ── Update notice (mirrors AppStateService) ───────────────────────────
        // Rebroadcasts the centralized GitHub-release poll into properties the
        // SettingsView InfoBar can bind to. Constructor subscribes to the
        // singleton event; no unsubscribe needed because SettingsViewModel and
        // AppStateService both live for the entire app lifetime.

        public bool   IsUpdateAvailable => AppStateService.Instance.UpdateAvailable;
        public string UpdateMessage     =>
            AppStateService.Instance.UpdateAvailable
                ? $"Version {AppStateService.Instance.LatestVersion} is available on GitHub."
                : string.Empty;

        private string _streamLightVersion = "Checking…";
        public string StreamLightVersion
        {
            get => _streamLightVersion;
            private set => SetProperty(ref _streamLightVersion, value);
        }

        // ── Paths ─────────────────────────────────────────────────────────────

        public string DataFolderPath { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StreamTweak");

        // Settings → Data (04/12/2026, Marcello: «Data deve mostrare i link a tutte le cartelle che
        // possono essere utili»). Wallpapers and logos are not files here: GAMEART hands StreamLight
        // their addresses (gameart.json), and StreamLight downloads them on the client.
        public string CoversFolderPath => Path.Combine(DataFolderPath, "covers");
        public string SentinelFolderPath => Path.Combine(DataFolderPath, "nvidia-sentinel");
        public string DebugLogPath => Path.Combine(DataFolderPath, "debug.log");
        // The service's own log (10.3.0): made by the setup, users may read it but not delete it.
        public string ServiceLogFolderPath { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "FoggyBytes", "StreamTweak", "logs");

        private string _coversSummary = "";
        public string CoversSummary
        {
            get => _coversSummary;
            private set => SetProperty(ref _coversSummary, value);
        }

        // The Delete logs and cache row says what goes: the covers only while the library syncs by
        // itself (11/12/2026, Marcello) — see ClearLogsAndCache.
        private string _clearDescription = "";
        public string ClearDescription
        {
            get => _clearDescription;
            private set => SetProperty(ref _clearDescription, value);
        }

        private string _logsSummary = "";
        public string LogsSummary
        {
            get => _logsSummary;
            private set => SetProperty(ref _logsSummary, value);
        }

        private string _logFolderPath = "Not detected";
        public string LogFolderPath
        {
            get => _logFolderPath;
            private set => SetProperty(ref _logFolderPath, value);
        }

        // ── Streaming server ──────────────────────────────────────────────────

        private static readonly Dictionary<string, string> _serverRepos = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Sunshine"]  = "https://github.com/LizardByte/Sunshine",
            ["Apollo"]    = "https://github.com/ClassicOldSong/Apollo",
            ["Vibeshine"] = "https://github.com/Nonary/vibeshine",
            ["Vibepollo"] = "https://github.com/Nonary/Vibepollo",
        };

        private string _serverName = "Not detected";
        public string ServerName
        {
            get => _serverName;
            private set
            {
                if (SetProperty(ref _serverName, value))
                {
                    OnPropertyChanged(nameof(ServerRepoUrl));
                    OnPropertyChanged(nameof(HasServerRepo));
                }
            }
        }

        public string ServerRepoUrl =>
            _serverRepos.TryGetValue(_serverName, out var url) ? url : string.Empty;

        public bool HasServerRepo => !string.IsNullOrEmpty(ServerRepoUrl);

        // ── Behavior ──────────────────────────────────────────────────────────

        // Startup is a three-way choice, not a switch plus a switch: "priority on, autostart
        // off" is not a state that means anything, and two toggles would let the user build it.
        // StartupModeManager owns both mechanisms and keeps exactly one of them installed.

        /// <summary>
        /// Bound to the ComboBox by index, so it matches <see cref="StartupMode"/> one for one:
        /// 0 Off, 1 Normal, 2 Priority.
        /// </summary>
        public int StartupModeIndex
        {
            get => (int)StartupModeManager.Current;
            set
            {
                var requested = (StartupMode)value;
                if (requested == StartupModeManager.Current) return;

                if (StartupModeManager.TryApply(requested, out string error))
                {
                    ShowStatus(requested switch
                    {
                        StartupMode.Priority => "StreamTweak will start at sign-in, ahead of the startup queue.",
                        StartupMode.Normal   => "StreamTweak will start with the other startup apps.",
                        _                    => "StreamTweak will no longer start automatically.",
                    }, isError: false);
                }
                else
                {
                    ShowStatus($"Could not update startup setting: {error}", isError: true);
                }

                // Always re-read: on failure the mode is whatever is still installed, and the
                // ComboBox must snap back to it rather than show a choice that did not take.
                OnPropertyChanged();
                OnPropertyChanged(nameof(StartupModeDescription));
            }
        }

        public string StartupModeDescription => StartupModeManager.Current switch
        {
            StartupMode.Priority => "Starts at sign-in, ahead of the Windows startup queue.",
            StartupMode.Normal   => "Starts with the other startup apps.",
            _                    => "Does not start automatically.",
        };

        // ── Session history ───────────────────────────────────────────────────

        // The static on SessionLogger is the single source of truth (it is what the
        // close paths read); this property only mirrors it and persists the choice.
        public bool RecordOnlyGameSessions
        {
            get => SessionLogger.RecordOnlyGameSessions;
            set
            {
                if (SessionLogger.RecordOnlyGameSessions == value) return;
                SessionLogger.RecordOnlyGameSessions = value;
                ConfigService.Set("RecordOnlyGameSessions", value);
                OnPropertyChanged();
            }
        }

        // ── Title bar ─────────────────────────────────────────────────────────

        /// <summary>LAN and Tailscale addresses in the title bar (on by default). Off keeps the link
        /// speed and hides both addresses — for screenshots and streams of the desktop.</summary>
        public bool ShowTitleBarAddresses
        {
            get => ConfigService.GetBool("ShowTitleBarAddresses", true);
            set
            {
                if (ShowTitleBarAddresses == value) return;
                ConfigService.Set("ShowTitleBarAddresses", value);
                OnPropertyChanged();
                App.MainWindow?.ApplyTitleBarAddresses(value);   // at once, not on the next tick
            }
        }

        // ── Clipboard shared with StreamLight (Clients page) ──────────────────

        // Same shape as RecordOnlyGameSessions: the static on ClipboardShare is what the bridge
        // reads, this only mirrors it and persists the choice.
        public bool ShareClipboard
        {
            get => ClipboardShare.Enabled;
            set
            {
                if (ClipboardShare.Enabled == value) return;
                ClipboardShare.Enabled = value;
                ConfigService.Set("ShareClipboard", value);
                OnPropertyChanged();
            }
        }

        // ── Microphone passthrough (Clients page) ─────────────────────────────

        public const string AutoMicDeviceLabel = "Auto (Steam Streaming Microphone / CABLE Input)";

        public bool ShareMicrophone
        {
            get => MicShare.Enabled;
            set
            {
                if (MicShare.Enabled == value) return;
                MicShare.Enabled = value;
                ConfigService.Set("ShareMicrophone", value);
                if (!value) AppStateService.Instance.MicShare?.StopSession("disabled by user");
                OnPropertyChanged();
                RefreshMicStatus();
            }
        }

        public bool AutoSwitchDefaultMic
        {
            get => MicShare.AutoSwitchDefaultMic;
            set
            {
                if (MicShare.AutoSwitchDefaultMic == value) return;
                MicShare.AutoSwitchDefaultMic = value;
                ConfigService.Set("MicAutoSwitchDefault", value);
                OnPropertyChanged();
            }
        }

        public ObservableCollection<string> MicDevices { get; } = new();

        private string? _selectedMicDevice = AutoMicDeviceLabel;
        public string? SelectedMicDevice
        {
            get => _selectedMicDevice;
            set
            {
                if (string.IsNullOrEmpty(value) || !SetProperty(ref _selectedMicDevice, value)) return;
                string stored = value == AutoMicDeviceLabel ? "" : value;
                MicShare.TargetDevice = stored;
                ConfigService.Set("MicTargetDevice", stored);
                AppStateService.Instance.LastLoopbackTestResult = null;
                AppStateService.Instance.VirtualMicSetupMessage = null;
                RefreshMicStatus();
            }
        }

        private string _micStatusPillText = "Ready";
        public string MicStatusPillText
        {
            get => _micStatusPillText;
            private set => SetProperty(ref _micStatusPillText, value);
        }

        private string _micStatusPillColorHex = "#9E9E9E";
        public string MicStatusPillColorHex
        {
            get => _micStatusPillColorHex;
            private set => SetProperty(ref _micStatusPillColorHex, value);
        }

        private string _micStatusPillBgHex = "#1A9E9E9E";
        public string MicStatusPillBgHex
        {
            get => _micStatusPillBgHex;
            private set => SetProperty(ref _micStatusPillBgHex, value);
        }

        private string _micStatusPillBorderHex = "#409E9E9E";
        public string MicStatusPillBorderHex
        {
            get => _micStatusPillBorderHex;
            private set => SetProperty(ref _micStatusPillBorderHex, value);
        }

        private string _micStatusDetailText = "Checking virtual microphone devices…";
        public string MicStatusDetailText
        {
            get => _micStatusDetailText;
            private set => SetProperty(ref _micStatusDetailText, value);
        }

        private bool _hasMicSilenceWarning;
        public bool HasMicSilenceWarning
        {
            get => _hasMicSilenceWarning;
            private set => SetProperty(ref _hasMicSilenceWarning, value);
        }

        private string _micSilenceWarningText = "";
        public string MicSilenceWarningText
        {
            get => _micSilenceWarningText;
            private set => SetProperty(ref _micSilenceWarningText, value);
        }

        private bool _hasMicHijackWarning;
        public bool HasMicHijackWarning
        {
            get => _hasMicHijackWarning;
            private set => SetProperty(ref _hasMicHijackWarning, value);
        }

        private string _micHijackWarningText = "";
        public string MicHijackWarningText
        {
            get => _micHijackWarningText;
            private set => SetProperty(ref _micHijackWarningText, value);
        }

        public bool IsTestingMicLoopback => AppStateService.Instance.IsTestingMicLoopback;

        private bool _canTestMicLoopback;
        public bool CanTestMicLoopback
        {
            get => _canTestMicLoopback;
            private set => SetProperty(ref _canTestMicLoopback, value);
        }

        private string _testLoopbackTooltip = "Plays a 300 ms 1 kHz tone inside the virtual microphone to check loopback";
        public string TestLoopbackTooltip
        {
            get => _testLoopbackTooltip;
            private set => SetProperty(ref _testLoopbackTooltip, value);
        }

        private bool _hasLoopbackTestResult;
        public bool HasLoopbackTestResult
        {
            get => _hasLoopbackTestResult;
            private set => SetProperty(ref _hasLoopbackTestResult, value);
        }

        private string _loopbackResultText = "";
        public string LoopbackResultText
        {
            get => _loopbackResultText;
            private set => SetProperty(ref _loopbackResultText, value);
        }

        private string _loopbackResultColorHex = "#9E9E9E";
        public string LoopbackResultColorHex
        {
            get => _loopbackResultColorHex;
            private set => SetProperty(ref _loopbackResultColorHex, value);
        }

        private bool _showVbCableActionButton;
        public bool ShowVbCableActionButton
        {
            get => _showVbCableActionButton;
            private set => SetProperty(ref _showVbCableActionButton, value);
        }

        private string _vbCableActionButtonText = "Install VB-CABLE";
        public string VbCableActionButtonText
        {
            get => _vbCableActionButtonText;
            private set => SetProperty(ref _vbCableActionButtonText, value);
        }

        public bool IsSettingUpVirtualMic => AppStateService.Instance.IsSettingUpVirtualMic;

        private bool _showSetupVirtualMic;
        public bool ShowSetupVirtualMicButton => _showSetupVirtualMic || IsSettingUpVirtualMic;
        public bool CanSetupVirtualMic => !IsSettingUpVirtualMic && !IsTestingMicLoopback;

        private void SetShowSetupVirtualMic(bool show)
        {
            if (_showSetupVirtualMic == show) return;
            _showSetupVirtualMic = show;
            OnPropertyChanged(nameof(ShowSetupVirtualMicButton));
        }

        public void SyncVirtualMicSetupState()
        {
            OnPropertyChanged(nameof(IsSettingUpVirtualMic));
            OnPropertyChanged(nameof(IsTestingMicLoopback));
            OnPropertyChanged(nameof(CanSetupVirtualMic));
            OnPropertyChanged(nameof(ShowSetupVirtualMicButton));
            RefreshMicStatus();
        }

        private IReadOnlyList<string> _cachedMicRenderNames = Array.Empty<string>();
        private IReadOnlyList<string> _cachedMicCaptureNames = Array.Empty<string>();
        private SteamMicConfigState? _cachedSteamMicConfig;
        private bool _micDevicesLoaded;
        private int _micRefreshGen;

        public async Task RefreshMicDevicesAsync(bool clearTransientMessage = false)
        {
            if (clearTransientMessage)
                AppStateService.Instance.VirtualMicSetupMessage = null;

            int gen = ++_micRefreshGen;
            var mic = AppStateService.Instance.MicShare;
            var (names, captureNames, steamCfg) = mic == null
                ? ((IReadOnlyList<string>)Array.Empty<string>(), (IReadOnlyList<string>)Array.Empty<string>(), (SteamMicConfigState?)null)
                : await Task.Run(() => (mic.ListRenderDeviceNames(), mic.ListCaptureDeviceNames(), mic.InspectSteamMicConfig()));

            if (gen != _micRefreshGen) return;

            _cachedMicRenderNames = names;
            _cachedMicCaptureNames = captureNames;
            _cachedSteamMicConfig = steamCfg;
            _micDevicesLoaded = true;

            var renderEps = names.Select(n => new MicAudioEndpoint(n, n)).ToList();
            var captureEps = captureNames.Select(n => new MicAudioEndpoint(n, n)).ToList();
            bool hasPairedVbCable = names.Any(n =>
                WasapiMicBackend.IsVbCableRenderName(n) &&
                WasapiMicBackend.FindPairedCaptureEndpoint(n, captureEps) != null);

            var state = AppStateService.Instance;
            if (state.VirtualMicSetupRebootRequired)
            {
                bool rebootSatisfied = state.VirtualMicSetupRebootForVbCable
                    ? hasPairedVbCable
                    : !string.IsNullOrEmpty(MicShare.ResolveVirtualMicEndpoint(MicShare.TargetDevice, renderEps, captureEps)?.Name);
                if (rebootSatisfied)
                {
                    state.VirtualMicSetupRebootRequired = false;
                    state.VirtualMicSetupRebootForVbCable = false;
                }
            }

            if (state.VirtualMicSetupPendingVerify && !state.IsSettingUpVirtualMic)
            {
                state.VirtualMicSetupPendingVerify = false;
                bool forcedVbCable = state.VirtualMicSetupForceVbCable;
                state.VirtualMicSetupForceVbCable = false;

                if (state.SelectVbCableAfterSetup)
                {
                    state.SelectVbCableAfterSetup = false;
                    string? cableName = names.FirstOrDefault(n =>
                        WasapiMicBackend.IsVbCableRenderName(n) &&
                        WasapiMicBackend.FindPairedCaptureEndpoint(n, captureEps) != null);
                    if (!string.IsNullOrEmpty(cableName))
                    {
                        MicShare.TargetDevice = cableName;
                        ConfigService.Set("MicTargetDevice", cableName);
                        state.LastLoopbackTestResult = null;
                        state.VirtualMicSetupMessage = null;
                    }
                    else if (forcedVbCable)
                    {
                        state.VirtualMicSetupMessage = "VB-CABLE setup finished, but CABLE Input/Output is not active yet. Try restarting Windows.";
                    }
                }
                else
                {
                    string? resName = MicShare.ResolveVirtualMicEndpoint(MicShare.TargetDevice, renderEps, captureEps)?.Name;
                    bool steamNeedsSetup = !string.IsNullOrEmpty(resName)
                        && resName.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                        && (steamCfg == null || steamCfg.NeedsConfiguration);
                    if (string.IsNullOrEmpty(resName) || steamNeedsSetup)
                        state.VirtualMicSetupMessage = "Setup finished, but the virtual microphone is not ready yet. Try restarting Windows.";
                }
            }

            MicDevices.Clear();
            MicDevices.Add(AutoMicDeviceLabel);
            foreach (var name in names)
                MicDevices.Add(name);

            string saved = MicShare.TargetDevice;
            if (!string.IsNullOrWhiteSpace(saved) && !MicDevices.Contains(saved))
                MicDevices.Add(saved);

            _selectedMicDevice = string.IsNullOrWhiteSpace(saved) ? AutoMicDeviceLabel : saved;
            OnPropertyChanged(nameof(SelectedMicDevice));
            RefreshMicStatus();
        }

        public Task SetupVirtualMicAsync() => SetupVirtualMicAsync(forceVbCable: false);

        public async Task SetupVirtualMicAsync(bool forceVbCable)
        {
            var state = AppStateService.Instance;
            if (state.IsSettingUpVirtualMic || state.IsTestingMicLoopback) return;

            state.VirtualMicSetupMessage = null;
            state.VirtualMicSetupRebootRequired = false;
            state.VirtualMicSetupRebootForVbCable = false;
            state.VirtualMicSetupPendingVerify = false;
            state.VirtualMicSetupForceVbCable = forceVbCable;
            if (!forceVbCable)
                state.SelectVbCableAfterSetup = false;
            state.IsSettingUpVirtualMic = true;
            state.RaiseVirtualMicSetupStateChanged();

            try
            {
                string serviceExe = Path.Combine(AppContext.BaseDirectory, "StreamTweakService.exe");
                if (!File.Exists(serviceExe))
                {
                    state.VirtualMicSetupForceVbCable = false;
                    state.SelectVbCableAfterSetup = false;
                    state.VirtualMicSetupMessage = "StreamTweakService.exe was not found in the application folder.";
                    return;
                }

                string args = forceVbCable
                    ? "--provision-virtual-mic --allow-vbcable --force-vbcable"
                    : "--provision-virtual-mic --allow-vbcable";
                var psi = new ProcessStartInfo
                {
                    FileName = serviceExe,
                    Arguments = args,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };

                using var proc = await Task.Run(() => Process.Start(psi));
                if (proc == null)
                {
                    state.VirtualMicSetupForceVbCable = false;
                    state.SelectVbCableAfterSetup = false;
                    state.VirtualMicSetupMessage = "Failed to start virtual microphone setup.";
                    return;
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
                await proc.WaitForExitAsync(cts.Token);

                int exitCode = proc.ExitCode;
                if (exitCode == 3010)
                {
                    state.VirtualMicSetupForceVbCable = false;
                    state.SelectVbCableAfterSetup = false;
                    state.VirtualMicSetupRebootRequired = true;
                    state.VirtualMicSetupRebootForVbCable = forceVbCable;
                }
                else if (exitCode == 0)
                {
                    state.VirtualMicSetupPendingVerify = true;
                }
                else if (exitCode == 2)
                {
                    state.VirtualMicSetupForceVbCable = false;
                    state.SelectVbCableAfterSetup = false;
                    state.VirtualMicSetupMessage = "No virtual microphone driver was installed.";
                }
                else
                {
                    state.VirtualMicSetupForceVbCable = false;
                    state.SelectVbCableAfterSetup = false;
                    state.VirtualMicSetupMessage = $"Virtual microphone setup failed (code {exitCode}). Check service.log for details.";
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                state.VirtualMicSetupForceVbCable = false;
                state.SelectVbCableAfterSetup = false;
                state.VirtualMicSetupMessage = "Setup cancelled (administrator permission required).";
            }
            catch (OperationCanceledException)
            {
                state.VirtualMicSetupForceVbCable = false;
                state.SelectVbCableAfterSetup = false;
                state.VirtualMicSetupMessage = "Virtual microphone setup timed out. Check service.log for details.";
            }
            catch (Exception ex)
            {
                state.VirtualMicSetupForceVbCable = false;
                state.SelectVbCableAfterSetup = false;
                state.VirtualMicSetupMessage = $"Virtual microphone setup failed: {ex.Message}";
            }
            finally
            {
                state.IsSettingUpVirtualMic = false;
                state.RaiseVirtualMicSetupStateChanged();
            }
        }

        public async Task TestMicLoopbackAsync()
        {
            var state = AppStateService.Instance;
            var mic = state.MicShare;
            if (state.IsTestingMicLoopback || state.IsSettingUpVirtualMic || mic == null) return;

            state.IsTestingMicLoopback = true;
            state.LastLoopbackTestResult = null;
            state.RaiseVirtualMicSetupStateChanged();

            try
            {
                LoopbackTestResult result = await Task.Run(() => mic.RunLoopbackSelfTest());
                state.LastLoopbackTestResult = result;
            }
            catch (Exception ex)
            {
                state.LastLoopbackTestResult = new LoopbackTestResult(
                    LoopbackTestStatus.Failed,
                    "",
                    "",
                    0f,
                    null,
                    0,
                    $"Loopback test failed: {ex.Message}");
            }
            finally
            {
                state.IsTestingMicLoopback = false;
                state.RaiseVirtualMicSetupStateChanged();
            }
        }

        public async Task SwitchOrInstallVbCableAsync()
        {
            var state = AppStateService.Instance;
            if (state.IsSettingUpVirtualMic || state.IsTestingMicLoopback || state.MicShare?.GetStatusSnapshot().Active == true)
                return;

            string? existingCable = _cachedMicRenderNames.FirstOrDefault(WasapiMicBackend.IsVbCableRenderName);
            if (!string.IsNullOrEmpty(existingCable))
            {
                SelectedMicDevice = existingCable;
                state.LastLoopbackTestResult = null;
                state.VirtualMicSetupMessage = null;
                RefreshMicStatus();
                return;
            }

            state.SelectVbCableAfterSetup = true;
            await SetupVirtualMicAsync(forceVbCable: true);
        }

        private static string FormatMeterLevel(float? peak) =>
            peak.HasValue && float.IsFinite(peak.Value)
                ? peak.Value.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)
                : "n/a";

        private void SetMicPill(string text, string colorHex, string bgHex, string borderHex, string detail)
        {
            MicStatusPillText = text;
            MicStatusPillColorHex = colorHex;
            MicStatusPillBgHex = bgHex;
            MicStatusPillBorderHex = borderHex;
            MicStatusDetailText = detail;
        }

        public void RefreshMicStatus()
        {
            var state = AppStateService.Instance;
            var mic = state.MicShare;
            MicStatusSnapshot s = mic != null
                ? mic.GetStatusSnapshot()
                : new MicStatusSnapshot(false, false, "", "", MicShare.DefaultPort, 0, 0, 0);

            var renderEps = _cachedMicRenderNames.Select(n => new MicAudioEndpoint(n, n)).ToList();
            var captureEps = _cachedMicCaptureNames.Select(n => new MicAudioEndpoint(n, n)).ToList();
            string? pairedResolved = _micDevicesLoaded
                ? MicShare.ResolveVirtualMicEndpoint(MicShare.TargetDevice, renderEps, captureEps)?.Name
                : null;
            string? resolved = _micDevicesLoaded
                ? (pairedResolved ?? MicShare.ResolveVirtualMicEndpoint(MicShare.TargetDevice, renderEps)?.Name)
                : null;
            bool isKnownVirtual = WasapiMicBackend.IsKnownVirtualMicEndpointName(resolved);
            bool hasPairedCapture = !string.IsNullOrEmpty(resolved)
                && WasapiMicBackend.FindPairedCaptureEndpoint(resolved, captureEps) != null;

            CanTestMicLoopback = mic != null
                && !s.Active
                && !state.IsSettingUpVirtualMic
                && !state.IsTestingMicLoopback
                && _micDevicesLoaded
                && isKnownVirtual
                && hasPairedCapture;
            TestLoopbackTooltip = state.IsSettingUpVirtualMic
                ? "Setting up virtual microphone…"
                : state.IsTestingMicLoopback
                    ? "Running loopback self-test…"
                    : s.Active
                        ? "Stop the active microphone session first"
                        : !_micDevicesLoaded
                            ? "Checking virtual microphone devices…"
                            : !isKnownVirtual
                                ? "Available only for Steam Streaming Microphone or VB-CABLE (blocked for physical speakers)"
                                : !hasPairedCapture
                                    ? "Paired capture microphone is missing or disabled"
                                    : "Plays a 300 ms 1 kHz tone inside the virtual microphone to check loopback";

            var testRes = state.LastLoopbackTestResult;
            if (state.IsTestingMicLoopback)
            {
                HasLoopbackTestResult = true;
                LoopbackResultText = "Testing virtual loopback (1 kHz tone)…";
                LoopbackResultColorHex = "#9E9E9E";
                ShowVbCableActionButton = false;
            }
            else if (testRes != null)
            {
                HasLoopbackTestResult = true;
                LoopbackResultText = testRes.Message;
                LoopbackResultColorHex = testRes.Status switch
                {
                    LoopbackTestStatus.Passed => "#4ade80",
                    LoopbackTestStatus.Silent or LoopbackTestStatus.RejectedActiveSession or LoopbackTestStatus.RejectedNonVirtual => "#f59e0b",
                    _ => "#ef4444",
                };
                ShowVbCableActionButton = testRes.Status == LoopbackTestStatus.Silent
                    && !WasapiMicBackend.IsVbCableRenderName(testRes.RenderDeviceName)
                    && !s.Active
                    && !state.IsSettingUpVirtualMic
                    && !state.IsTestingMicLoopback;
                VbCableActionButtonText = _cachedMicRenderNames.Any(WasapiMicBackend.IsVbCableRenderName)
                    ? "Switch to VB-CABLE"
                    : "Install VB-CABLE";
            }
            else
            {
                HasLoopbackTestResult = false;
                LoopbackResultText = "";
                LoopbackResultColorHex = "#9E9E9E";
                ShowVbCableActionButton = false;
            }

            if (state.IsSettingUpVirtualMic)
            {
                HasMicSilenceWarning = false;
                HasMicHijackWarning = false;
                SetMicPill("Setting up…", "#9E9E9E", "#1A9E9E9E", "#409E9E9E", "Setting up virtual microphone (Steam Streaming Microphone or VB-CABLE)…");
                return;
            }

            if (mic == null)
            {
                HasMicSilenceWarning = false;
                HasMicHijackWarning = false;
                SetShowSetupVirtualMic(false);
                SetMicPill("Unavailable", "#9E9E9E", "#1A9E9E9E", "#409E9E9E", "Microphone passthrough service is not running.");
                return;
            }

            string diagSuffix = string.IsNullOrWhiteSpace(s.LastEvent) ? "" : $" · {s.LastEvent}";
            if (!s.Enabled)
            {
                HasMicSilenceWarning = false;
                HasMicHijackWarning = false;
                SetShowSetupVirtualMic(false);
                SetMicPill("Disabled", "#9E9E9E", "#1A9E9E9E", "#409E9E9E", "Disabled. Approved clients cannot stream microphone audio to this host.");
                return;
            }

            if (s.Active)
            {
                SetShowSetupVirtualMic(false);
                string who = StripStreamLightPrefix(state.BridgeAuth?.GetClientName(s.ClientId) ?? s.ClientId);
                string levelText = $"in {MicShare.FormatPeakDbfs(s.RecentDecodedPeakAbs)} (max {MicShare.FormatPeakDbfs(s.DecodedPeakAbs)}, RMS {MicShare.FormatPeakDbfs(s.DecodedRmsAbs)}) · meter out {FormatMeterLevel(s.RenderPeak)} / mic {FormatMeterLevel(s.CapturePeak)}";
                SetMicPill(
                    "Active",
                    "#4ade80",
                    "#214ade80",
                    "#594ade80",
                    $"Streaming from {who} → {s.DeviceName} · {s.VoicePacketsRx} voice / {s.KeepalivePacketsRx} ka (drop {s.PacketsDropped}, PLC {s.PlcFrames}) · {levelText}{diagSuffix}");

                HasMicSilenceWarning = s.ClientSilenceWarning;
                MicSilenceWarningText = s.ClientSilenceWarning
                    ? $"Receiving voice packets from {who} ({s.VoicePacketsRx} pkts), but decoded audio is silent (peak {s.DecodedPeakAbs}). Check the microphone, hardware mute, and privacy settings on {who}."
                    : "";

                HasMicHijackWarning = s.DefaultCaptureHijacked;
                MicHijackWarningText = s.DefaultCaptureHijacked
                    ? $"Another app{(s.SonarRunning ? " (SteelSeries Sonar running)" : "")} switched Windows default microphone to '{s.HijackedByDevice}'. Select '{s.ExpectedCaptureDevice}' directly in your app/Discord, or disable Backup Device Switch in SteelSeries Sonar."
                    : "";
                return;
            }

            HasMicSilenceWarning = false;
            HasMicHijackWarning = false;

            if (state.VirtualMicSetupPendingVerify)
            {
                SetShowSetupVirtualMic(false);
                SetMicPill("Checking…", "#9E9E9E", "#1A9E9E9E", "#409E9E9E", "Verifying virtual microphone…");
                return;
            }

            if (!_micDevicesLoaded)
            {
                SetShowSetupVirtualMic(false);
                SetMicPill("Checking…", "#9E9E9E", "#1A9E9E9E", "#409E9E9E", "Checking virtual microphone devices…");
                return;
            }

            if (state.VirtualMicSetupRebootRequired)
            {
                SetShowSetupVirtualMic(false);
                string rebootDetail = state.VirtualMicSetupRebootForVbCable
                    ? "VB-CABLE driver installed. Restart Windows to activate CABLE Input/Output."
                    : "Restart Windows to finish virtual microphone setup.";
                SetMicPill("Restart required", "#f59e0b", "#1Af59e0b", "#40f59e0b", rebootDetail);
                return;
            }

            if (!string.IsNullOrEmpty(resolved))
            {
                if (isKnownVirtual && !hasPairedCapture)
                {
                    SetShowSetupVirtualMic(true);
                    string detail = state.VirtualMicSetupMessage
                        ?? $"{resolved} needs setup (capture endpoint missing or disabled){diagSuffix}";
                    SetMicPill("Needs setup", "#f59e0b", "#1Af59e0b", "#40f59e0b", detail);
                    return;
                }

                if (resolved.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                    && (_cachedSteamMicConfig == null || _cachedSteamMicConfig.NeedsConfiguration))
                {
                    SetShowSetupVirtualMic(true);
                    string issues = _cachedSteamMicConfig == null
                        ? "capture endpoint missing or disabled"
                        : VirtualMicProvisioner.DescribeSteamMicIssues(_cachedSteamMicConfig);
                    string detail = state.VirtualMicSetupMessage
                        ?? $"Steam Streaming Microphone needs setup ({issues}){diagSuffix}";
                    SetMicPill("Needs setup", "#f59e0b", "#1Af59e0b", "#40f59e0b", detail);
                    return;
                }

                SetShowSetupVirtualMic(false);
                if (!string.IsNullOrEmpty(state.VirtualMicSetupMessage))
                {
                    SetMicPill("Setup notice", "#f59e0b", "#1Af59e0b", "#40f59e0b", $"{state.VirtualMicSetupMessage} (active: {resolved})");
                    return;
                }

                string target = MicShare.TargetDevice.Trim();
                string detailReady = !string.IsNullOrEmpty(target) && !resolved.Contains(target, StringComparison.OrdinalIgnoreCase)
                    ? $"Ready: {resolved} (fallback; '{target}' not found) · UDP {s.Port}{diagSuffix}"
                    : $"Ready: {resolved} · UDP {s.Port}{diagSuffix}";
                SetMicPill("Ready", "#4ade80", "#214ade80", "#594ade80", detailReady);
            }
            else
            {
                SetShowSetupVirtualMic(true);
                string noMicBase = state.VirtualMicSetupMessage ?? "No virtual microphone found. Install Steam Streaming Microphone or VB-Cable.";
                string noMicDiag = !string.IsNullOrEmpty(s.LastError) ? diagSuffix : "";
                SetMicPill("No virtual mic", "#f59e0b", "#1Af59e0b", "#40f59e0b", $"{noMicBase}{noMicDiag}");
            }
        }

        // ── Debug mode ────────────────────────────────────────────────────────

        private bool _isDebugModeActive;
        public bool IsDebugModeActive
        {
            get => _isDebugModeActive;
            set => SetProperty(ref _isDebugModeActive, value);
        }

        public async Task ToggleDebugMode(bool activate)
        {
            if (activate)
            {
                var action = AppStateService.Instance.StartDebugModeAction;
                if (action != null)
                {
                    await action();
                    IsDebugModeActive = true;
                    ShowStatus("Debug session started. Check Home and Logs tabs.", isError: false);
                }
            }
            else
            {
                AppStateService.Instance.StopDebugModeAction?.Invoke();
                IsDebugModeActive = false;
                ShowStatus("Debug session stopped.", isError: false);
            }
        }

        // ── Bridge security (7.2.0) ───────────────────────────────────────────
        // Authentication between StreamTweak and StreamLight is now mandatory; the
        // toggle that allowed turning it off (BridgeRequireAuth) was removed in 7.2.0.

        public ObservableCollection<BridgeClientItem> BridgeClients { get; } = new();

        public bool HasNoBridgeClients => BridgeClients.Count == 0;

        // Show only the bare device name. Older enrollments were stored with a
        // "StreamLight @ " prefix (DecodeClientName no longer adds it); strip it here so
        // existing entries display cleanly too.
        private static string StripStreamLightPrefix(string? name)
        {
            const string prefix = "StreamLight @ ";
            if (string.IsNullOrEmpty(name)) return "";
            return name.StartsWith(prefix, StringComparison.Ordinal) ? name.Substring(prefix.Length) : name;
        }

        public void RefreshBridgeClients()
        {
            BridgeClients.Clear();
            var auth = AppStateService.Instance.BridgeAuth;
            if (auth != null)
            {
                // Devices waiting for a decision first: they are the ones that need one.
                foreach (var c in auth.GetClients().OrderBy(c => c.Status == "pending" ? 0 : c.Status == "approved" ? 1 : 2))
                {
                    (string status, string color, string bg, string border) = c.Status switch
                    {
                        "approved" => ("Approved",         "#4ade80", "#214ade80", "#594ade80"),
                        "denied"   => ("Denied",           "#ef4444", "#1Aef4444", "#40ef4444"),
                        _          => ("Pending approval", "#f59e0b", "#1Af59e0b", "#40f59e0b"),
                    };
                    BridgeClients.Add(new BridgeClientItem
                    {
                        UniqueId         = c.UniqueId,
                        Name             = StripStreamLightPrefix(c.Name),
                        StatusLabel      = status,
                        CanApprove       = c.Status == "pending" || c.Status == "denied",
                        StatusColorHex   = color,
                        StatusBgHex      = bg,
                        StatusBorderHex  = border,
                        SubText          = DeviceSubText(c),
                        PinText          = c.Status == "pending" ? c.Pin ?? "" : "",
                        IsApproved       = c.Status == "approved",
                        DeviceKind       = c.DeviceKind,
                        HostManagement   = c.HostManagement == true,
                    });
                }
            }
            OnPropertyChanged(nameof(HasNoBridgeClients));
            RefreshHostManagementNotice();
        }

        // 10.0.0: devices that got Host management from the upgrade, named once.
        private void RefreshHostManagementNotice()
        {
            var auth = AppStateService.Instance.BridgeAuth;
            var upgraded = auth?.GetHostManagementByUpgrade() ?? Array.Empty<BridgeClient>();
            HostManagementNoticeText = upgraded.Count == 0 ? "" :
                (upgraded.Count == 1 ? "This device" : "These devices")
                + " can now manage this host from StreamLight — managed apps, spatial audio, NVIDIA Sentinel and the library's Sync and restart: "
                + string.Join(", ", upgraded.Select(c => StripStreamLightPrefix(c.Name)))
                + ". Turn Host management off below for any you do not want to.";
            OnPropertyChanged(nameof(HostManagementNoticeText));
            OnPropertyChanged(nameof(HasHostManagementNotice));
        }

        /// <summary>The one-time notice of the 10.0.0 upgrade; empty once dismissed.</summary>
        public string HostManagementNoticeText { get; private set; } = "";
        public bool   HasHostManagementNotice  => !string.IsNullOrEmpty(HostManagementNoticeText);

        public void DismissHostManagementNotice()
        {
            AppStateService.Instance.BridgeAuth?.DismissHostManagementNotice();
            RefreshBridgeClients();
        }

        /// <summary>
        /// ⚠️ Updates the one device in place, never the whole list: rebuilding it (as this did
        /// until 21/10/2026) replaced the card under the pointer, so the switch that was clicked
        /// vanished mid-animation and its new twin appeared already on or off — the clipboard
        /// switch, which is not in the list, slid; these jumped.
        /// </summary>
        public void SetHostManagement(string uniqueId, bool enabled)
        {
            AppStateService.Instance.BridgeAuth?.SetHostManagement(uniqueId, enabled);
            var item = BridgeClients.FirstOrDefault(c => c.UniqueId == uniqueId);
            if (item != null) item.HostManagement = enabled;
            RefreshHostManagementNotice();
        }

        private static string DeviceSubText(BridgeClient c)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            static DateTime? Parse(string? iso) =>
                DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                                  System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToLocalTime() : null;
            var parts = new List<string>();
            if (Parse(c.LastSeenUtc) is { } seen)
            {
                int days = (DateTime.Today - seen.Date).Days;
                parts.Add(days switch
                {
                    <= 0 => $"Seen today {seen.ToString("HH:mm", inv)}",
                    1    => $"Seen yesterday {seen.ToString("HH:mm", inv)}",
                    _    => $"Seen {seen.ToString(seen.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy", inv)}",
                });
            }
            if (c.Status == "approved" && Parse(c.ApprovedUtc) is { } approved)
                parts.Add($"approved {approved.ToString("d MMM yyyy", inv)}");
            if (c.Status == "pending")
                parts.Add("asked for access");
            return parts.Count > 0 ? string.Join(" · ", parts) : "Never connected";
        }

        public void ApproveBridgeClient(string uniqueId)
        {
            AppStateService.Instance.BridgeAuth?.Approve(uniqueId);
            RefreshBridgeClients();
        }

        public void SetDeviceKind(string uniqueId, string? kind)
        {
            AppStateService.Instance.BridgeAuth?.SetDeviceKind(uniqueId, kind);
            RefreshBridgeClients();
        }

        public void RevokeBridgeClient(string uniqueId)
        {
            AppStateService.Instance.BridgeAuth?.Revoke(uniqueId);
            RefreshBridgeClients();
        }

        // ── Status ────────────────────────────────────────────────────────────

        private string _statusText = string.Empty;
        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        private bool _hasStatus;
        public bool HasStatus
        {
            get => _hasStatus;
            set => SetProperty(ref _hasStatus, value);
        }

        private bool _statusIsError;
        public bool StatusIsError
        {
            get => _statusIsError;
            private set => SetProperty(ref _statusIsError, value);
        }

        // ── Public API ────────────────────────────────────────────────────────

        public void Load()
        {
            RefreshDataSummaries();

            // Restore debug-mode toggle state (survives tab navigation)
            IsDebugModeActive = AppStateService.Instance.IsDebugModeActive;

            // Bridge security state
            RefreshBridgeClients();
            SyncVirtualMicSetupState();

            // Streaming server info via LogParser
            try
            {
                var info = LogParser.FindStreamingAppInfo();
                ServerName    = info?.AppName ?? "Not detected";
                LogFolderPath = info?.LogFolderPath ?? "Not detected";
            }
            catch
            {
                ServerName    = "Not detected";
                LogFolderPath = "Not detected";
            }

            // Both mechanisms live outside the app (Task Scheduler, Task Manager's Startup tab,
            // regedit), so the mode is re-read here rather than remembered.
            OnPropertyChanged(nameof(StartupModeIndex));
            OnPropertyChanged(nameof(StartupModeDescription));
            OnPropertyChanged(nameof(RecordOnlyGameSessions));

            // Fetch StreamLight latest release from GitHub (fire-and-forget)
            _ = LoadStreamLightVersionAsync();
        }

        private static readonly HttpClient _httpClient = new()
        {
            DefaultRequestHeaders = { { "User-Agent", "StreamTweak" } }
        };

        private async Task LoadStreamLightVersionAsync()
        {
            try
            {
                var json = await _httpClient.GetStringAsync(
                    "https://api.github.com/repos/FoggyBytes/StreamLight/releases/latest");
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                // The tag is "v6.3.0"; shown as "6.3.0", like StreamTweak's own version above it.
                StreamLightVersion = doc.RootElement.TryGetProperty("tag_name", out var tag)
                    ? tag.GetString()?.TrimStart('v', 'V') ?? "N/A"
                    : "N/A";
            }
            catch
            {
                StreamLightVersion = "Unavailable";
            }
        }

        public void OpenDataFolder() => OpenFolder(DataFolderPath, create: true);
        public void OpenCoversFolder() => OpenFolder(CoversFolderPath, create: true);
        public void OpenSentinelFolder() => OpenFolder(SentinelFolderPath, create: false);
        public void OpenServiceLogFolder() => OpenFolder(ServiceLogFolderPath, create: false);

        /// <summary>The app data folder with debug.log selected, or the folder alone without it.</summary>
        public void ShowDebugLogInFolder()
        {
            if (!File.Exists(DebugLogPath)) { OpenDataFolder(); return; }
            try { Process.Start("explorer.exe", $"/select,\"{DebugLogPath}\""); }
            catch (Exception ex) { ShowStatus($"Could not open folder: {ex.Message}", isError: true); }
        }

        private void OpenFolder(string path, bool create)
        {
            try
            {
                if (create) Directory.CreateDirectory(path);
                if (!Directory.Exists(path))
                {
                    ShowStatus("This folder does not exist yet.", isError: false);
                    return;
                }
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowStatus($"Could not open folder: {ex.Message}", isError: true);
            }
        }

        /// <summary>Files and size of the covers, and of StreamTweak's own logs, for the Data rows.</summary>
        public void RefreshDataSummaries()
        {
            CoversSummary = Summary(Directory.Exists(CoversFolderPath)
                ? new DirectoryInfo(CoversFolderPath).GetFiles() : Array.Empty<FileInfo>(), "cover", "covers");
            var logs = new[] { DebugLogPath, DebugLogPath + ".1", Nvidia.NvidiaRestoreLogger.LogPath }
                .Where(File.Exists).Select(p => new FileInfo(p)).ToArray();
            LogsSummary = Summary(logs, "file", "files");
            ClearDescription = GameLibraryState.Current.SyncEnabled
                ? "Logs, covers and looked-up pictures. Settings, clients, library and sessions stay"
                : "Logs and looked-up pictures. Covers stay while automatic sync is off, with settings, clients, library and sessions";
        }

        private static string Summary(FileInfo[] files, string one, string many)
        {
            if (files.Length == 0) return " · empty";
            long bytes = files.Sum(f => f.Length);
            string size = bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";
            return $" · {files.Length} {(files.Length == 1 ? one : many)} · {size}";
        }

        /// <summary>
        /// Settings → Data → Delete logs and cache (04/12/2026, Marcello: logs and cache only). Goes:
        /// debug.log (emptied) and its rolled copy, nvidia-restore.log, the downloaded covers,
        /// gameart.json, and gamemetadata.json (a leftover nothing reads any more). Stays: settings,
        /// approved clients, the library, managed apps, session history, the Sentinel's saved
        /// profile, the covers the user picked (custom_*), the service log (users may not delete it)
        /// and the streaming server's logs (not ours). The covers are downloaded again at once by a
        /// library sync, because the server's apps.json points at them.
        /// ⚠️ Only while the library syncs by itself (GameLibraryState.SyncEnabled): with automatic
        /// sync off the covers stay and nothing is synced — a sync scans the stores and rewrites
        /// apps.json, which a library kept by hand must not get from clearing a cache (11/12/2026,
        /// Marcello: «le lascia stare»).
        /// </summary>
        public void ClearLogsAndCache()
        {
            int removed = 0, busy = 0;
            bool covers = GameLibraryState.Current.SyncEnabled;
            try
            {
                DebugLogger.Clear();
                Nvidia.NvidiaRestoreLogger.Clear();
                GameArt.ClearCache();
                try { File.Delete(Path.Combine(DataFolderPath, "gamemetadata.json")); } catch { }

                if (covers && Directory.Exists(CoversFolderPath))
                {
                    foreach (var file in new DirectoryInfo(CoversFolderPath).GetFiles())
                    {
                        if (file.Name.StartsWith("custom_", StringComparison.OrdinalIgnoreCase)) continue;
                        try { file.Delete(); removed++; } catch { busy++; }
                    }
                }
                DebugLogger.Log(covers
                    ? $"Settings: logs and cache deleted — {removed} covers removed, {busy} in use"
                    : "Settings: logs and cache deleted — covers kept, automatic sync is off");
            }
            catch (Exception ex)
            {
                ShowStatus($"Could not delete everything: {ex.Message}", isError: true);
                RefreshDataSummaries();
                return;
            }

            RefreshDataSummaries();
            if (!covers)
            {
                ShowStatus("Logs and cache deleted. The covers stay: automatic sync is off.", isError: false);
                return;
            }
            ShowStatus(busy == 0
                ? "Logs and cache deleted. The covers are being downloaded again."
                : $"Logs and cache deleted, {busy} covers in use kept. The others are being downloaded again.",
                isError: false);

            _ = Task.Run(async () =>
            {
                string result = await GameLibraryService.PerformSyncAsync();
                DebugLogger.Log($"Settings: covers downloaded again — {result}");
            });
        }

        public void OpenLogFolder()
        {
            string path = _logFolderPath;
            if (path == "Not detected" || !Directory.Exists(path))
            {
                ShowStatus("Streaming server log folder not found.", isError: true);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName        = path,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowStatus($"Could not open folder: {ex.Message}", isError: true);
            }
        }

        public void OpenDebugLog()
        {
            string logPath = Path.Combine(DataFolderPath, "debug.log");
            if (!File.Exists(logPath))
            {
                ShowStatus("debug.log not found — it is created when debug logging is active.", isError: false);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName        = logPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowStatus($"Could not open debug log: {ex.Message}", isError: true);
            }
        }

        public void ClearSessions()
        {
            try
            {
                SessionLogger.ClearAll();
                ShowStatus("Session history cleared.", isError: false);
            }
            catch (Exception ex)
            {
                ShowStatus($"Could not clear sessions: {ex.Message}", isError: true);
            }
        }

        // ── Private ───────────────────────────────────────────────────────────

        private void ShowStatus(string text, bool isError)
        {
            StatusText    = text;
            StatusIsError = isError;
            HasStatus     = true;
        }
    }

    /// <summary>
    /// Lightweight view item for one row in the Settings "Bridge clients" list.
    /// </summary>
    public sealed class BridgeClientItem
    {
        public string UniqueId    { get; init; } = "";
        public string Name        { get; init; } = "";
        public string StatusLabel { get; init; } = "";
        public bool   CanApprove  { get; init; }   // pending OR denied → can be (re)approved

        // Status pill colours (green Approved / amber Pending / red Denied),
        // matching the app-wide badge palette.
        public string StatusColorHex  { get; init; } = "#9E9E9E";
        public string StatusBgHex     { get; init; } = "#1A9E9E9E";
        public string StatusBorderHex { get; init; } = "#409E9E9E";

        // 9.0 device cards
        /// <summary>"Seen yesterday 22:41 · approved 3 Aug 2026".</summary>
        public string SubText { get; init; } = "";
        /// <summary>The 4-digit PIN a pending device shows, to be matched before approving.</summary>
        public string PinText { get; init; } = "";
        public bool   HasPin  => !string.IsNullOrEmpty(PinText);
        public bool   IsApproved { get; init; }
        public string IconBgHex  => IsApproved ? "#214ade80" : "#14FFFFFF";
        public string IconFgHex  => IsApproved ? "#86efac" : "#C8CFCB";

        /// <summary>The kind the user picked for this device (<see cref="DeviceKinds"/>), or null.</summary>
        public string? DeviceKind { get; init; }
        /// <summary>10.0.0: may change this host's settings from StreamLight.</summary>
        public bool    HostManagement { get; set; }   // set by SetHostManagement, in place
        public string  Glyph      => DeviceKinds.Glyph(DeviceKind);
        public string  KindTip    => DeviceKind == null ? "Choose what this device is" : $"{DeviceKinds.Label(DeviceKind)} · click to change";
    }

    /// <summary>
    /// The five kinds of device a StreamLight client can be marked as, with their icons
    /// (Segoe Fluent Icons). Picked on the Clients page, stored in bridgeclients.json.
    /// </summary>
    public static class DeviceKinds
    {
        public static readonly IReadOnlyList<(string Key, string Label, string Glyph)> All = new[]
        {
            ("desktop",  "Desktop PC",  ""),
            ("handheld", "Handheld PC", ""),
            ("phone",    "Smartphone",  ""),
            ("minipc",   "Mini PC",     ""),
            ("tablet",   "Tablet",      ""),
        };

        /// <summary>Not picked yet: a generic pair of devices.</summary>
        public const string UnsetGlyph = "";

        public static string Glyph(string? key) =>
            All.FirstOrDefault(k => k.Key == key).Glyph ?? UnsetGlyph;

        public static string Label(string? key) =>
            All.FirstOrDefault(k => k.Key == key).Label ?? "Device";
    }
}
