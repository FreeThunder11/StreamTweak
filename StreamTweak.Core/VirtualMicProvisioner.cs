using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace StreamTweak
{
    public enum VirtualMicProvisionStatus
    {
        AlreadyReady,
        EnabledExisting,
        ConfiguredSteamMic,
        InstalledSteamMic,
        InstalledVbCable,
        RebootRequired,
        Skipped,
        Failed,
    }

    public sealed record VirtualMicProvisionResult(
        VirtualMicProvisionStatus Status,
        string Reason,
        string? DeviceName = null)
    {
        public int ExitCode => Status switch
        {
            VirtualMicProvisionStatus.AlreadyReady => 0,
            VirtualMicProvisionStatus.EnabledExisting => 0,
            VirtualMicProvisionStatus.ConfiguredSteamMic => 0,
            VirtualMicProvisionStatus.InstalledSteamMic => 0,
            VirtualMicProvisionStatus.InstalledVbCable => 0,
            VirtualMicProvisionStatus.RebootRequired => 3010,
            VirtualMicProvisionStatus.Skipped => 2,
            _ => 1,
        };
    }

    public interface IVirtualMicPlatform
    {
        string? FindSteamMicInfPath();
        bool TryInstallSteamMicDriver(string infPath, string hardwareId, CancellationToken ct, out bool rebootRequired, out string error);
        bool TryRestartWindowsAudioServices(CancellationToken ct, out string error);
        Task DownloadVbCableZipAsync(string url, string destZipPath, long maxBytes, CancellationToken ct);
        bool VerifyAuthenticodeSignature(string filePath, IReadOnlyList<string> expectedSubjectSubstrings, out string detail);
        int RunInstallerProcess(string exePath, string arguments, string workingDirectory, int timeoutMs, CancellationToken ct);
        string CreateSecureTempDirectory();
        void SafeDeleteDirectory(string path);
        Task DelayAsync(int milliseconds, CancellationToken ct);
    }

    /// <summary>
    /// Idempotent Windows virtual microphone provisioner.
    /// Zero bundled drivers and zero external dependencies — compiles cleanly in both
    /// StreamTweak.Core and StreamTweakService (linked source).
    /// </summary>
    public sealed class VirtualMicProvisioner
    {
        public const string ExpectedSteamMicHardwareId = @"ROOT\SteamStreamingMicrophone";
        public const string VbCableDownloadUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip";
        public const long MaxVbCableZipBytes = 16L * 1024 * 1024;
        public const long MaxExtractedZipBytes = 32L * 1024 * 1024;
        public const int MaxExtractedZipEntries = 128;

        // Current official Pack45 signer is "BUREL VINCENT Entrepreneur individuel" (Vincent Burel, VB-Audio).
        public static readonly IReadOnlyList<string> VbCableAllowedSigners = new[] { "VB-Audio", "BUREL VINCENT" };

        private readonly IMicAudioBackend _backend;
        private readonly IVirtualMicPlatform _platform;
        private readonly Action<string>? _log;

        public VirtualMicProvisioner(
            IMicAudioBackend backend,
            IVirtualMicPlatform? platform = null,
            Action<string>? log = null)
        {
            _backend = backend;
            _log = log;
            _platform = platform ?? new WindowsVirtualMicPlatform(log);
        }

        private void Log(string message) => _log?.Invoke(message);

        public VirtualMicProvisionResult Provision(bool allowVbCable, CancellationToken ct = default, bool forceVbCable = false)
            => ProvisionAsync(allowVbCable, ct, forceVbCable).GetAwaiter().GetResult();

        private const int SteamMicTargetChannels = 2;
        private const int SteamMicTargetSampleRate = 48000;
        private const int SteamMicTargetBitsPerSample = 32;
        private const uint SteamMicTargetChannelMask = 0x3; // FRONT_LEFT | FRONT_RIGHT

        public static bool SteamMicNeedsConfiguration(SteamMicConfigState? state) => state?.NeedsConfiguration ?? false;

        public static string DescribeSteamMicIssues(SteamMicConfigState? state)
        {
            if (state == null) return "Steam Streaming Microphone endpoints missing";
            var issues = new List<string>();
            if (state.RenderFormatNeedsFix)
                issues.Add($"render {(state.RenderFormat?.ToString() ?? "unknown")}");
            if (state.CaptureFormatNeedsFix)
                issues.Add($"capture {(state.CaptureFormat?.ToString() ?? "unknown")}");
            if (state.ExclusiveNeedsFix)
                issues.Add("exclusive mode on");
            if (state.CaptureGainNeedsFix)
                issues.Add($"capture {state.CaptureGainDb:+#0.0;-#0.0;0.0} dB");
            return issues.Count > 0 ? string.Join(", ", issues) : "configured";
        }

        private async Task<(bool Ok, bool Changed, string Error)> ConfigureSteamStreamingMicrophoneAsync(CancellationToken ct)
        {
            var state = _backend.InspectSteamStreamingMicrophone();
            if (state == null)
                return (false, false, "Steam Streaming Microphone endpoints not found.");

            if (!SteamMicNeedsConfiguration(state))
                return (true, false, "");

            bool changed = false;
            if (state.AnyFormatNeedsFix)
            {
                // Setting an endpoint to its current format returns E_ACCESSDENIED — only change differing sides.
                if (state.RenderFormatNeedsFix)
                {
                    if (!_backend.TrySetEndpointDeviceFormat(state.RenderId, SteamMicTargetChannels, SteamMicTargetSampleRate, SteamMicTargetBitsPerSample, SteamMicTargetChannelMask, out string fmtErr))
                        return (false, changed, $"Steam Mic render format update failed: {fmtErr}");
                    changed = true;
                }

                if (state.CaptureFormatNeedsFix)
                {
                    if (!_backend.TrySetEndpointDeviceFormat(state.CaptureId, SteamMicTargetChannels, SteamMicTargetSampleRate, SteamMicTargetBitsPerSample, SteamMicTargetChannelMask, out string fmtErr))
                        return (false, changed, $"Steam Mic capture format update failed: {fmtErr}");
                    changed = true;
                }

                if (!_platform.TryRestartWindowsAudioServices(ct, out string svcErr))
                    return (false, changed, $"Restarting Windows audio services failed: {svcErr}");

                const int stepMs = 500;
                const int timeoutMs = 15_000;
                SteamMicConfigState? refreshed = null;
                for (int elapsed = 0; elapsed <= timeoutMs; elapsed += stepMs)
                {
                    if (elapsed > 0)
                        await _platform.DelayAsync(stepMs, ct).ConfigureAwait(false);
                    refreshed = _backend.InspectSteamStreamingMicrophone();
                    if (refreshed != null && !refreshed.AnyFormatNeedsFix)
                        break;
                }

                if (refreshed == null)
                    return (false, changed, "Steam Streaming Microphone endpoints did not reappear after audio restart.");
                if (refreshed.AnyFormatNeedsFix)
                    return (false, changed, $"Steam Streaming Microphone format did not apply ({DescribeSteamMicIssues(refreshed)}).");
                state = refreshed;
            }

            if (state.RenderExclusiveAllowed)
            {
                if (!_backend.TryDisableExclusiveMode(state.RenderId, out string exclErr))
                    return (false, changed, $"Disabling render exclusive mode failed: {exclErr}");
                changed = true;
            }

            if (state.CaptureExclusiveAllowed)
            {
                if (!_backend.TryDisableExclusiveMode(state.CaptureId, out string exclErr))
                    return (false, changed, $"Disabling capture exclusive mode failed: {exclErr}");
                changed = true;
            }

            if (state.CaptureGainNeedsFix)
            {
                if (!_backend.TrySetCaptureGainDb(state.CaptureId, 0.0f, out float? prevDb, out string gainErr))
                    return (false, changed, $"Resetting capture gain failed: {gainErr}");
                Log($"VirtualMic: Steam Mic capture gain reset ({prevDb?.ToString("0.0") ?? "?"} dB -> 0.0 dB)");
                changed = true;
            }

            var finalState = _backend.InspectSteamStreamingMicrophone();
            if (finalState == null || finalState.NeedsConfiguration)
                return (false, changed, $"Steam Streaming Microphone verification failed ({DescribeSteamMicIssues(finalState)}).");

            return (true, changed, "");
        }

        private static bool IsSteamMicName(string name) =>
            name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase);

        public async Task<VirtualMicProvisionResult> ProvisionAsync(bool allowVbCable, CancellationToken ct = default, bool forceVbCable = false)
        {
            if (forceVbCable)
            {
                if (!allowVbCable)
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.Skipped,
                        "VB-CABLE fallback is disabled.");

                var existingCable = FindActiveVbCable();
                if (existingCable != null)
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.AlreadyReady,
                        $"VB-CABLE already active: {existingCable.Value.Name}",
                        existingCable.Value.Name);

                int enabledCable = 0;
                try { enabledCable = _backend.TryEnableDisabledVirtualMic(); }
                catch (Exception ex) { Log($"VirtualMic: TryEnableDisabledVirtualMic (VB-CABLE) failed: {ex.Message}"); }

                if (enabledCable > 0)
                {
                    var enabledCableEp = await WaitForVirtualMicEndpointAsync(timeoutMs: 2000, ct, requireVbCable: true).ConfigureAwait(false);
                    if (enabledCableEp != null)
                        return new VirtualMicProvisionResult(
                            VirtualMicProvisionStatus.EnabledExisting,
                            $"Enabled disabled VB-CABLE: {enabledCableEp.Value.Name}",
                            enabledCableEp.Value.Name);
                }

                return await InstallVbCableAsync(ct).ConfigureAwait(false);
            }

            // Step 1: already active (still verify & fix Steam Streaming Microphone defaults).
            var existing = FindActiveVirtualMic();
            if (existing != null)
            {
                if (IsSteamMicName(existing.Value.Name))
                {
                    var cfg = await ConfigureSteamStreamingMicrophoneAsync(ct).ConfigureAwait(false);
                    if (!cfg.Ok)
                        return new VirtualMicProvisionResult(
                            VirtualMicProvisionStatus.Failed,
                            cfg.Error,
                            existing.Value.Name);
                    if (cfg.Changed)
                        return new VirtualMicProvisionResult(
                            VirtualMicProvisionStatus.ConfiguredSteamMic,
                            "Configured Steam Streaming Microphone (2ch 48kHz 32-bit PCM, exclusive off, 0 dB gain).",
                            existing.Value.Name);
                }

                return new VirtualMicProvisionResult(
                    VirtualMicProvisionStatus.AlreadyReady,
                    $"Virtual microphone already active: {existing.Value.Name}",
                    existing.Value.Name);
            }

            // Step 2: enable disabled known virtual microphone endpoints.
            int enabledCount = 0;
            try { enabledCount = _backend.TryEnableDisabledVirtualMic(); }
            catch (Exception ex) { Log($"VirtualMic: TryEnableDisabledVirtualMic failed: {ex.Message}"); }

            if (enabledCount > 0)
            {
                var enabledEp = await WaitForVirtualMicEndpointAsync(timeoutMs: 2000, ct).ConfigureAwait(false);
                if (enabledEp != null)
                {
                    if (IsSteamMicName(enabledEp.Value.Name))
                    {
                        var cfg = await ConfigureSteamStreamingMicrophoneAsync(ct).ConfigureAwait(false);
                        if (!cfg.Ok)
                            return new VirtualMicProvisionResult(
                                VirtualMicProvisionStatus.Failed,
                                cfg.Error,
                                enabledEp.Value.Name);
                    }

                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.EnabledExisting,
                        $"Enabled disabled virtual microphone: {enabledEp.Value.Name}",
                        enabledEp.Value.Name);
                }
            }

            // Step 3: install Steam Streaming Microphone from local WHQL package (0 downloads).
            string? infPath = null;
            string? steamFailureReason = null;
            try { infPath = _platform.FindSteamMicInfPath(); }
            catch (Exception ex) { steamFailureReason = $"Failed searching for SteamStreamingMicrophone.inf: {ex.Message}"; }

            if (!string.IsNullOrEmpty(infPath))
            {
                Log($"VirtualMic: found Steam Streaming Microphone INF at '{infPath}'");
                string? hwid = null;
                try { hwid = ParseHardwareIdFromInf(File.ReadAllText(infPath)); }
                catch (Exception ex) { steamFailureReason = $"Failed reading SteamStreamingMicrophone.inf: {ex.Message}"; }

                if (string.IsNullOrEmpty(hwid))
                {
                    steamFailureReason ??= "Could not parse x64 Hardware ID from SteamStreamingMicrophone.inf.";
                }
                else if (!string.Equals(hwid, ExpectedSteamMicHardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    steamFailureReason = $"Unexpected Hardware ID '{hwid}' in SteamStreamingMicrophone.inf.";
                }
                else
                {
                    bool installed = false;
                    bool rebootRequired = false;
                    string installError = "";
                    try
                    {
                        installed = _platform.TryInstallSteamMicDriver(infPath, hwid, ct, out rebootRequired, out installError);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        installError = ex.Message;
                    }

                    if (installed)
                    {
                        try { _backend.TryEnableDisabledVirtualMic(); }
                        catch (Exception ex) { Log($"VirtualMic: post-Steam TryEnableDisabledVirtualMic failed: {ex.Message}"); }
                        var steamEp = await WaitForVirtualMicEndpointAsync(timeoutMs: 5000, ct, retryEnableAtMs: 2500).ConfigureAwait(false);
                        if (steamEp != null)
                        {
                            var cfg = await ConfigureSteamStreamingMicrophoneAsync(ct).ConfigureAwait(false);
                            if (!cfg.Ok)
                                return new VirtualMicProvisionResult(
                                    VirtualMicProvisionStatus.Failed,
                                    cfg.Error,
                                    steamEp.Value.Name);

                            return new VirtualMicProvisionResult(
                                VirtualMicProvisionStatus.InstalledSteamMic,
                                $"Installed Steam Streaming Microphone: {steamEp.Value.Name}",
                                steamEp.Value.Name);
                        }

                        if (rebootRequired)
                            return new VirtualMicProvisionResult(
                                VirtualMicProvisionStatus.RebootRequired,
                                "Steam Streaming Microphone driver installed. Restart Windows to activate it.");

                        steamFailureReason = "Steam Streaming Microphone driver installed, but no audio endpoint appeared.";
                    }
                    else
                    {
                        steamFailureReason = $"Steam Streaming Microphone install failed: {installError}";
                    }
                }

                Log($"VirtualMic: {steamFailureReason}");
            }

            if (!allowVbCable)
            {
                if (string.IsNullOrEmpty(infPath) && steamFailureReason == null)
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.Skipped,
                        "Steam Streaming Microphone driver not found and VB-CABLE fallback is disabled.");

                return new VirtualMicProvisionResult(
                    VirtualMicProvisionStatus.Failed,
                    steamFailureReason ?? "Steam Streaming Microphone setup failed.");
            }

            // Step 4: silent VB-CABLE fallback with mandatory Authenticode verification.
            return await InstallVbCableAsync(ct).ConfigureAwait(false);
        }

        private async Task<VirtualMicProvisionResult> InstallVbCableAsync(CancellationToken ct)
        {
            string? tempDir = null;
            try
            {
                tempDir = _platform.CreateSecureTempDirectory();
                string zipPath = Path.Combine(tempDir, "vbcable.zip");
                string extractDir = Path.Combine(tempDir, "extract");

                Log($"VirtualMic: downloading VB-CABLE from {VbCableDownloadUrl}");
                await _platform.DownloadVbCableZipAsync(VbCableDownloadUrl, zipPath, MaxVbCableZipBytes, ct).ConfigureAwait(false);
                ExtractZipSafely(zipPath, extractDir, MaxExtractedZipBytes, MaxExtractedZipEntries);

                string setupExe = Path.Combine(extractDir, "VBCABLE_Setup_x64.exe");
                if (!File.Exists(setupExe))
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.Failed,
                        "VBCABLE_Setup_x64.exe not found in downloaded archive.");

                if (!_platform.VerifyAuthenticodeSignature(setupExe, VbCableAllowedSigners, out string sigDetail))
                {
                    Log($"VirtualMic: rejected unsigned or untrusted VB-CABLE installer: {sigDetail}");
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.Failed,
                        $"Refused to run VB-CABLE installer: {sigDetail}");
                }

                Log($"VirtualMic: verified VB-CABLE signature ({sigDetail}); running silent install");
                int exitCode = _platform.RunInstallerProcess(setupExe, "-h -i", extractDir, timeoutMs: 60_000, ct);
                if (exitCode != 0 && exitCode != 3010)
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.Failed,
                        $"VB-CABLE installer exited with code {exitCode}.");

                try { _backend.TryEnableDisabledVirtualMic(); }
                catch (Exception ex) { Log($"VirtualMic: post-VB-CABLE TryEnableDisabledVirtualMic failed: {ex.Message}"); }
                var cableEp = await WaitForVirtualMicEndpointAsync(timeoutMs: 5000, ct, retryEnableAtMs: 2500, requireVbCable: true).ConfigureAwait(false);
                if (cableEp != null)
                    return new VirtualMicProvisionResult(
                        VirtualMicProvisionStatus.InstalledVbCable,
                        $"Installed VB-CABLE: {cableEp.Value.Name}",
                        cableEp.Value.Name);

                return new VirtualMicProvisionResult(
                    VirtualMicProvisionStatus.RebootRequired,
                    "VB-CABLE driver installed. Restart Windows to activate CABLE Input/Output.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new VirtualMicProvisionResult(
                    VirtualMicProvisionStatus.Failed,
                    "VB-CABLE setup timed out.");
            }
            catch (Exception ex)
            {
                return new VirtualMicProvisionResult(
                    VirtualMicProvisionStatus.Failed,
                    $"VB-CABLE setup failed: {ex.Message}");
            }
            finally
            {
                if (tempDir != null)
                    _platform.SafeDeleteDirectory(tempDir);
            }
        }

        private MicAudioEndpoint? FindActiveVirtualMic()
        {
            var renders = _backend.ListRenderEndpoints();
            var captures = _backend.ListCaptureEndpoints();
            return WasapiMicBackend.FindKnownVirtualMicRenderEndpoint(renders, captures);
        }

        private MicAudioEndpoint? FindActiveVbCable()
        {
            var renders = _backend.ListRenderEndpoints();
            var captures = _backend.ListCaptureEndpoints();
            var cable = renders.FirstOrDefault(e =>
                WasapiMicBackend.IsVbCableRenderName(e.Name)
                && WasapiMicBackend.FindPairedCaptureEndpoint(e.Name, captures) != null);
            return string.IsNullOrEmpty(cable.Id) ? null : cable;
        }

        private async Task<MicAudioEndpoint?> WaitForVirtualMicEndpointAsync(
            int timeoutMs,
            CancellationToken ct,
            int retryEnableAtMs = -1,
            bool requireVbCable = false)
        {
            MicAudioEndpoint? Find() => requireVbCable ? FindActiveVbCable() : FindActiveVirtualMic();
            var found = Find();
            if (found != null) return found;

            const int stepMs = 250;
            bool retriedEnable = false;
            for (int elapsed = stepMs; elapsed <= timeoutMs; elapsed += stepMs)
            {
                await _platform.DelayAsync(stepMs, ct).ConfigureAwait(false);
                if (!retriedEnable && retryEnableAtMs >= 0 && elapsed >= retryEnableAtMs)
                {
                    retriedEnable = true;
                    try { _backend.TryEnableDisabledVirtualMic(); }
                    catch (Exception ex) { Log($"VirtualMic: retry TryEnableDisabledVirtualMic failed: {ex.Message}"); }
                }

                found = Find();
                if (found != null) return found;
            }
            return null;
        }

        internal static string? ParseHardwareIdFromInf(string infContent)
        {
            if (string.IsNullOrWhiteSpace(infContent)) return null;

            var sections = ParseInfSections(infContent);
            var strings = BuildInfStringsMap(sections);

            if (!sections.TryGetValue("Manufacturer", out var mfgLines))
                return null;

            var candidateSections = new List<string>();
            var undecoratedFallback = new List<string>();

            foreach (string rawLine in mfgLines)
            {
                int eq = rawLine.IndexOf('=');
                if (eq < 0) continue;

                string rhs = ExpandInfTokens(rawLine[(eq + 1)..].Trim(), strings);
                if (string.IsNullOrEmpty(rhs)) continue;

                string[] parts = SplitInfCsv(rhs);
                if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) continue;

                string modelsBase = parts[0].Trim().Trim('"');
                if (parts.Length == 1)
                {
                    undecoratedFallback.Add(modelsBase);
                    continue;
                }

                bool declaredAmd64 = false;
                for (int i = 1; i < parts.Length; i++)
                {
                    string target = parts[i].Trim().Trim('"');
                    if (target.StartsWith("NTamd64", StringComparison.OrdinalIgnoreCase))
                    {
                        declaredAmd64 = true;
                        candidateSections.Add($"{modelsBase}.{target}");
                    }
                }

                if (declaredAmd64)
                {
                    foreach (string secName in sections.Keys)
                    {
                        if (secName.StartsWith($"{modelsBase}.NTamd64", StringComparison.OrdinalIgnoreCase) &&
                            !candidateSections.Contains(secName, StringComparer.OrdinalIgnoreCase))
                        {
                            candidateSections.Add(secName);
                        }
                    }
                }
            }

            candidateSections.AddRange(undecoratedFallback);

            foreach (string secName in candidateSections)
            {
                if (!sections.TryGetValue(secName, out var modelLines)) continue;

                foreach (string rawLine in modelLines)
                {
                    int eq = rawLine.IndexOf('=');
                    if (eq < 0) continue;

                    string[] rhsParts = SplitInfCsv(rawLine[(eq + 1)..]);
                    if (rhsParts.Length < 2) continue;

                    string hwId = ExpandInfTokens(rhsParts[1].Trim().Trim('"'), strings).Trim();
                    if (IsValidHardwareId(hwId))
                        return hwId;
                }
            }

            return null;
        }

        internal static bool HasRequiredInfCompanionFiles(string infPath)
        {
            if (string.IsNullOrWhiteSpace(infPath) || !File.Exists(infPath)) return false;
            if (HasReparsePointInPath(infPath)) return false;

            string? dir = Path.GetDirectoryName(infPath);
            if (string.IsNullOrEmpty(dir)) return false;

            var dirInfo = new DirectoryInfo(dir);
            if (!dirInfo.Exists) return false;

            string content;
            try { content = File.ReadAllText(infPath); }
            catch { return false; }

            var sections = ParseInfSections(content);
            var strings = BuildInfStringsMap(sections);

            string? catalogName = null;
            if (sections.TryGetValue("Version", out var versionLines))
            {
                foreach (string line in versionLines)
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string key = line[..eq].Trim();
                    string val = ExpandInfTokens(line[(eq + 1)..].Trim().Trim('"'), strings);
                    if (key.Equals("CatalogFile.NTamd64", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                    {
                        catalogName = val;
                        break;
                    }
                    if (key.Equals("CatalogFile", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                        catalogName ??= val;
                }
            }

            bool hasCatalog;
            if (!string.IsNullOrEmpty(catalogName))
            {
                if (catalogName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return false;
                string catPath = Path.Combine(dir, catalogName);
                hasCatalog = File.Exists(catPath) && !IsEntryReparsePoint(catPath);
            }
            else
            {
                hasCatalog = dirInfo.EnumerateFiles("*.cat").Any(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint));
            }

            if (!hasCatalog) return false;
            return dirInfo.EnumerateFiles("*.sys").Any(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }

        internal static bool HasReparsePointInPath(string path)
        {
            try
            {
                string current = Path.GetFullPath(path);
                if (IsEntryReparsePoint(current)) return true;
                string? dir = Path.GetDirectoryName(current);
                while (!string.IsNullOrEmpty(dir))
                {
                    if (IsEntryReparsePoint(dir)) return true;
                    string? parent = Path.GetDirectoryName(dir);
                    if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                    dir = parent;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        internal static bool IsEntryReparsePoint(string path)
        {
            try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
            catch { return true; }
        }

        internal static bool IsSafeLocalFixedPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            try
            {
                if (!Path.IsPathFullyQualified(path)) return false;
                string? root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root)) return false;
                return new DriveInfo(root).DriveType == DriveType.Fixed;
            }
            catch
            {
                return false;
            }
        }

        internal static void ExtractZipSafely(
            string zipPath,
            string destDir,
            long maxTotalBytes = MaxExtractedZipBytes,
            int maxEntries = MaxExtractedZipEntries)
        {
            Directory.CreateDirectory(destDir);
            string fullDest = Path.GetFullPath(destDir);
            if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
                fullDest += Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.Entries.Count > maxEntries)
                throw new InvalidDataException($"ZIP contains {archive.Entries.Count} entries (limit: {maxEntries}).");

            long totalWritten = 0;
            byte[] buffer = new byte[81920];

            foreach (var entry in archive.Entries)
            {
                string rawName = entry.FullName;
                if (string.IsNullOrEmpty(rawName) ||
                    Path.IsPathRooted(rawName) ||
                    rawName.StartsWith('/') ||
                    rawName.StartsWith('\\') ||
                    rawName.Contains(':'))
                {
                    throw new InvalidDataException($"Unsafe ZIP entry path: '{rawName}'.");
                }

                string normalizedRel = rawName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                string destPath = Path.GetFullPath(Path.Combine(fullDest, normalizedRel));
                if (!destPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"ZIP entry escapes destination directory: '{rawName}'.");

                if (rawName.EndsWith('/') || rawName.EndsWith('\\') || string.IsNullOrEmpty(entry.Name))
                    continue;

                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    string parentWithSep = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
                    if (!parentWithSep.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"ZIP entry directory escapes destination: '{rawName}'.");
                    Directory.CreateDirectory(parent);
                }

                try
                {
                    using var src = entry.Open();
                    using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalWritten += read;
                        if (totalWritten > maxTotalBytes)
                            throw new InvalidDataException($"ZIP extracted size exceeds limit ({maxTotalBytes} bytes).");
                        dst.Write(buffer, 0, read);
                    }
                }
                catch
                {
                    try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                    throw;
                }
            }
        }

        private static Dictionary<string, List<string>> ParseInfSections(string infContent)
        {
            var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string>? current = null;
            var continued = new StringBuilder();

            using var reader = new StringReader(infContent);
            string? raw;
            while ((raw = reader.ReadLine()) != null)
            {
                string cleaned = StripInfComment(raw).Trim();
                if (cleaned.EndsWith('\\'))
                {
                    continued.Append(cleaned[..^1].TrimEnd()).Append(' ');
                    continue;
                }

                if (continued.Length > 0)
                {
                    continued.Append(cleaned);
                    cleaned = continued.ToString().Trim();
                    continued.Clear();
                }

                if (cleaned.Length == 0) continue;

                if (cleaned.StartsWith('[') && cleaned.EndsWith(']') && cleaned.Length > 2)
                {
                    string name = cleaned[1..^1].Trim();
                    if (!sections.TryGetValue(name, out current))
                    {
                        current = new List<string>();
                        sections[name] = current;
                    }
                    continue;
                }

                current?.Add(cleaned);
            }

            return sections;
        }

        private static Dictionary<string, string> BuildInfStringsMap(Dictionary<string, List<string>> sections)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string secName in new[] { "Strings.0409", "Strings" })
            {
                if (!sections.TryGetValue(secName, out var lines)) continue;
                foreach (string line in lines)
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line[..eq].Trim();
                    string val = line[(eq + 1)..].Trim();
                    if (val.Length >= 2 && val[0] == '"' && val[^1] == '"')
                        val = val[1..^1];
                    map[key] = val;
                }
            }
            return map;
        }

        private static string StripInfComment(string line)
        {
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') inQuotes = !inQuotes;
                else if (c == ';' && !inQuotes) return line[..i];
            }
            return line;
        }

        private static string[] SplitInfCsv(string value)
        {
            var items = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            foreach (char c in value)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    current.Append(c);
                }
                else if (c == ',' && !inQuotes)
                {
                    items.Add(current.ToString().Trim());
                    current.Clear();
                }
                else
                {
                    current.Append(c);
                }
            }
            items.Add(current.ToString().Trim());
            return items.ToArray();
        }

        private static string ExpandInfTokens(string input, Dictionary<string, string> strings)
        {
            if (!input.Contains('%') || strings.Count == 0) return input;
            var sb = new StringBuilder(input.Length);
            int i = 0;
            while (i < input.Length)
            {
                if (input[i] == '%')
                {
                    int end = input.IndexOf('%', i + 1);
                    if (end > i + 1)
                    {
                        string token = input[(i + 1)..end];
                        if (strings.TryGetValue(token, out string? replacement))
                        {
                            sb.Append(replacement);
                            i = end + 1;
                            continue;
                        }
                    }
                }
                sb.Append(input[i]);
                i++;
            }
            return sb.ToString();
        }

        private static bool IsValidHardwareId(string hwId)
        {
            if (string.IsNullOrWhiteSpace(hwId) || hwId.Length > 200) return false;
            foreach (char c in hwId)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
            }
            return true;
        }
    }

    internal sealed class WindowsVirtualMicPlatform : IVirtualMicPlatform
    {
        private const string SteamMicInfName = "SteamStreamingMicrophone.inf";
        private static readonly IntPtr InvalidHandleValue = new(-1);
        private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DICD_GENERATE_ID = 0x00000001;
        private const uint SPDRP_HARDWAREID = 0x00000001;
        private const uint DIF_REMOVE = 0x00000005;
        private const uint DIF_PROPERTYCHANGE = 0x00000012;
        private const uint DIF_REGISTERDEVICE = 0x00000019;
        private const uint DICS_ENABLE = 0x00000001;
        private const uint DICS_FLAG_GLOBAL = 0x00000001;
        private const uint DN_HAS_PROBLEM = 0x00000400;
        private const uint CM_PROB_DISABLED = 22;
        private const uint INSTALLFLAG_FORCE = 0x00000001;

        private const uint WTD_UI_NONE = 2;
        private const uint WTD_REVOKE_WHOLECHAIN = 1;
        private const uint WTD_CHOICE_FILE = 1;
        private const uint WTD_STATEACTION_VERIFY = 1;
        private const uint WTD_STATEACTION_CLOSE = 2;

        private readonly Action<string>? _log;

        public WindowsVirtualMicPlatform(Action<string>? log = null) => _log = log;

        private void Log(string message) => _log?.Invoke(message);

        public string? FindSteamMicInfPath()
        {
            // 1. Steam install paths (machine-wide only; never HKCU or UNC paths).
            var steamRoots = new List<string>();
            AddRegistryPath(steamRoots, RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            AddRegistryPath(steamRoots, RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath");

            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf86)) steamRoots.Add(Path.Combine(pf86, "Steam"));
            steamRoots.Add(@"C:\Program Files (x86)\Steam");

            foreach (string root in steamRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!VirtualMicProvisioner.IsSafeLocalFixedPath(root)) continue;

                string preferred = Path.Combine(root, "drivers", "Windows10", "x64", SteamMicInfName);
                if (IsUsableSteamMicInf(preferred)) return preferred;

                string? found = FindInfUnderDirectory(Path.Combine(root, "drivers"));
                if (found != null) return found;
            }

            // 2. Streaming servers that sometimes ship Steam audio drivers.
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var serverBases = new[] { pf, pf86 }
                .Where(VirtualMicProvisioner.IsSafeLocalFixedPath)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string baseDir in serverBases)
            {
                foreach (string server in new[] { "Apollo", "Vibepollo", "Sunshine", "Vibeshine" })
                {
                    string serverDir = Path.Combine(baseDir, server);
                    string? found = FindInfUnderDirectory(serverDir);
                    if (found != null) return found;
                }
            }

            // 3. DriverStore repository.
            string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string repo = Path.Combine(sysRoot, "System32", "DriverStore", "FileRepository");
            if (VirtualMicProvisioner.IsSafeLocalFixedPath(repo) && Directory.Exists(repo) && !VirtualMicProvisioner.IsEntryReparsePoint(repo))
            {
                try
                {
                    var dirs = Directory.EnumerateDirectories(repo, "steamstreamingmicrophone.inf_*")
                        .OrderBy(d => d.Contains("_amd64_", StringComparison.OrdinalIgnoreCase) ? 0 :
                                      d.Contains("_x86_", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                        .ThenByDescending(d => Directory.GetLastWriteTimeUtc(d));

                    foreach (string dir in dirs)
                    {
                        if (VirtualMicProvisioner.IsEntryReparsePoint(dir)) continue;
                        string candidate = Path.Combine(dir, SteamMicInfName);
                        if (IsUsableSteamMicInf(candidate)) return candidate;
                    }
                }
                catch { }
            }

            return null;
        }

        public bool TryInstallSteamMicDriver(string infPath, string hardwareId, CancellationToken ct, out bool rebootRequired, out string error)
        {
            rebootRequired = false;
            error = "";

            if (!string.Equals(hardwareId, VirtualMicProvisioner.ExpectedSteamMicHardwareId, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Unexpected Hardware ID '{hardwareId}'.";
                return false;
            }

            if (!VirtualMicProvisioner.IsSafeLocalFixedPath(infPath) || VirtualMicProvisioner.HasReparsePointInPath(infPath))
            {
                error = "Refusing to install driver from unsafe or reparse-point path.";
                return false;
            }

            // Stage package into an admin-only temp folder to prevent TOCTOU swaps between check and install.
            string? stagingDir = null;
            try
            {
                stagingDir = CreateSecureTempDirectory();
                string? sourceDir = Path.GetDirectoryName(infPath);
                if (string.IsNullOrEmpty(sourceDir))
                {
                    error = "Invalid INF directory.";
                    return false;
                }

                string stagedInf = Path.Combine(stagingDir, SteamMicInfName);
                File.Copy(infPath, stagedInf, overwrite: false);

                foreach (string pattern in new[] { "*.cat", "*.sys" })
                {
                    foreach (string srcFile in Directory.EnumerateFiles(sourceDir, pattern))
                    {
                        if (VirtualMicProvisioner.IsEntryReparsePoint(srcFile)) continue;
                        string destFile = Path.Combine(stagingDir, Path.GetFileName(srcFile));
                        if (!File.Exists(destFile))
                            File.Copy(srcFile, destFile, overwrite: false);
                    }
                }

                if (!VirtualMicProvisioner.HasRequiredInfCompanionFiles(stagedInf))
                {
                    error = "Staged Steam Streaming Microphone package is missing required .cat/.sys files.";
                    return false;
                }

                string? stagedHwId = VirtualMicProvisioner.ParseHardwareIdFromInf(File.ReadAllText(stagedInf));
                if (!string.Equals(stagedHwId, VirtualMicProvisioner.ExpectedSteamMicHardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Staged INF Hardware ID '{stagedHwId}' does not match {VirtualMicProvisioner.ExpectedSteamMicHardwareId}.";
                    return false;
                }

                return InstallStagedSteamMicDriver(stagedInf, VirtualMicProvisioner.ExpectedSteamMicHardwareId, ct, out rebootRequired, out error);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = $"Failed staging Steam Streaming Microphone package: {ex.Message}";
                return false;
            }
            finally
            {
                if (stagingDir != null)
                    SafeDeleteDirectory(stagingDir);
            }
        }

        private bool InstallStagedSteamMicDriver(string infPath, string hardwareId, CancellationToken ct, out bool rebootRequired, out string error)
        {
            rebootRequired = false;
            error = "";

            var className = new StringBuilder(64);
            if (!SetupDiGetINFClassW(infPath, out Guid classGuid, className, (uint)className.Capacity, out _))
            {
                error = $"SetupDiGetINFClassW failed (Win32 {Marshal.GetLastWin32Error()})";
                return false;
            }

            // Check for an existing devnode first to avoid creating duplicates.
            IntPtr presentSet = SetupDiGetClassDevsW(ref classGuid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (presentSet != IntPtr.Zero && presentSet != InvalidHandleValue)
            {
                try
                {
                    var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    for (uint idx = 0; SetupDiEnumDeviceInfo(presentSet, idx, ref devInfo); idx++)
                    {
                        if (!DeviceMatchesHardwareId(presentSet, ref devInfo, hardwareId))
                            continue;

                        uint cmRes = CM_Get_DevNode_Status(out uint status, out uint problem, devInfo.DevInst, 0);
                        bool wasDisabledAndEnabled = false;
                        if (cmRes == 0 && (status & DN_HAS_PROBLEM) != 0 && problem == CM_PROB_DISABLED)
                        {
                            var propParams = new SP_PROPCHANGE_PARAMS
                            {
                                ClassInstallHeader = new SP_CLASSINSTALL_HEADER
                                {
                                    cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
                                    InstallFunction = DIF_PROPERTYCHANGE,
                                },
                                StateChange = DICS_ENABLE,
                                Scope = DICS_FLAG_GLOBAL,
                                HwProfile = 0,
                            };

                            if (SetupDiSetClassInstallParamsW(presentSet, ref devInfo, ref propParams, (uint)Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()))
                            {
                                SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, presentSet, ref devInfo);
                                cmRes = CM_Get_DevNode_Status(out status, out problem, devInfo.DevInst, 0);
                                wasDisabledAndEnabled = cmRes == 0 && (status & DN_HAS_PROBLEM) == 0;
                            }
                        }

                        if (wasDisabledAndEnabled)
                            return true;

                        if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, infPath, INSTALLFLAG_FORCE, out rebootRequired))
                        {
                            int winErr = Marshal.GetLastWin32Error();
                            error = $"UpdateDriverForPlugAndPlayDevicesW on existing devnode failed (Win32 {winErr}, problem {problem})";
                            Log($"VirtualMic: {error}");
                            return false;
                        }

                        return true;
                    }
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(presentSet);
                }
            }

            // Best-effort DriverStore staging before creating the root devnode.
            try
            {
                string pnputil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
                if (File.Exists(pnputil))
                {
                    int pnpCode = RunInstallerProcess(pnputil, $"/add-driver \"{infPath}\" /install", Path.GetDirectoryName(infPath) ?? Environment.SystemDirectory, 30_000, ct);
                    Log($"VirtualMic: pnputil /add-driver exited {pnpCode}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"VirtualMic: pnputil staging warning: {ex.Message}");
            }

            IntPtr devInfoSet = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
            if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
            {
                error = $"SetupDiCreateDeviceInfoList failed (Win32 {Marshal.GetLastWin32Error()})";
                return false;
            }

            bool registered = false;
            var newDev = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            try
            {
                string classStr = className.Length > 0 ? className.ToString() : "MEDIA";
                if (!SetupDiCreateDeviceInfoW(devInfoSet, classStr, ref classGuid, null, IntPtr.Zero, DICD_GENERATE_ID, ref newDev))
                {
                    error = $"SetupDiCreateDeviceInfoW failed (Win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }

                byte[] hwBytes = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
                if (!SetupDiSetDeviceRegistryPropertyW(devInfoSet, ref newDev, SPDRP_HARDWAREID, hwBytes, (uint)hwBytes.Length))
                {
                    error = $"SetupDiSetDeviceRegistryPropertyW failed (Win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }

                if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, devInfoSet, ref newDev))
                {
                    error = $"SetupDiCallClassInstaller(DIF_REGISTERDEVICE) failed (Win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }
                registered = true;

                if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, infPath, INSTALLFLAG_FORCE, out rebootRequired))
                {
                    int winErr = Marshal.GetLastWin32Error();
                    SetupDiCallClassInstaller(DIF_REMOVE, devInfoSet, ref newDev);
                    error = $"UpdateDriverForPlugAndPlayDevicesW failed (Win32 {winErr})";
                    return false;
                }

                return true;
            }
            catch
            {
                if (registered)
                    SetupDiCallClassInstaller(DIF_REMOVE, devInfoSet, ref newDev);
                throw;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }
        }

        public async Task DownloadVbCableZipAsync(string url, string destZipPath, long maxBytes, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("StreamTweak");

            Uri currentUri = new(url);
            HttpResponseMessage? response = null;
            try
            {
                for (int hop = 0; hop <= 3; hop++)
                {
                    if (!string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Refused non-HTTPS download URL: {currentUri.Scheme}");

                    response?.Dispose();
                    response = await client.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

                    int code = (int)response.StatusCode;
                    if (code is 301 or 302 or 303 or 307 or 308)
                    {
                        if (hop == 3 || response.Headers.Location == null)
                            throw new HttpRequestException("Too many redirects while downloading VB-CABLE.");
                        currentUri = response.Headers.Location.IsAbsoluteUri
                            ? response.Headers.Location
                            : new Uri(currentUri, response.Headers.Location);
                        continue;
                    }
                    break;
                }

                response!.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long len && len > maxBytes)
                    throw new InvalidDataException($"VB-CABLE archive exceeds size limit ({len} > {maxBytes} bytes).");

                await using var netStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                await using var fileStream = new FileStream(destZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidDataException($"VB-CABLE archive exceeded size limit ({maxBytes} bytes).");
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                try { if (File.Exists(destZipPath)) File.Delete(destZipPath); } catch { }
                throw;
            }
            finally
            {
                response?.Dispose();
            }
        }

        public bool VerifyAuthenticodeSignature(string filePath, IReadOnlyList<string> expectedSubjectSubstrings, out string detail)
            => VerifyAuthenticodeSignatureStatic(filePath, expectedSubjectSubstrings, out detail);

        internal static bool VerifyAuthenticodeSignatureStatic(string filePath, IReadOnlyList<string> expectedSubjectSubstrings, out string detail)
        {
            detail = "";
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                detail = "File does not exist.";
                return false;
            }

            IntPtr filePathPtr = IntPtr.Zero;
            IntPtr fileInfoPtr = IntPtr.Zero;
            Guid action = WintrustActionGenericVerifyV2;
            var data = default(WINTRUST_DATA);

            try
            {
                filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                    pcwszFilePath = filePathPtr,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero,
                };

                fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

                // Leave dwProvFlags = 0 (do NOT set WTD_LIFETIME_SIGNING_FLAG) so valid RFC 3161
                // timestamped signatures remain trusted after the leaf certificate's NotAfter date.
                data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = fileInfoPtr,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    dwProvFlags = 0,
                };

                int hr = WinVerifyTrust(InvalidHandleValue, ref action, ref data);
                if (hr != 0)
                {
                    detail = $"WinVerifyTrust failed (0x{hr:X8})";
                    return false;
                }

                IntPtr provData = WTHelperProvDataFromStateData(data.hWVTStateData);
                if (provData == IntPtr.Zero)
                {
                    detail = "WTHelperProvDataFromStateData returned null.";
                    return false;
                }

                IntPtr provSigner = WTHelperGetProvSignerFromChain(provData, idxSigner: 0, fCounterSigner: false, idxCounterSigner: 0);
                if (provSigner == IntPtr.Zero)
                {
                    detail = "WTHelperGetProvSignerFromChain returned null.";
                    return false;
                }

                IntPtr provCert = WTHelperGetProvCertFromChain(provSigner, idxCert: 0);
                if (provCert == IntPtr.Zero)
                {
                    detail = "WTHelperGetProvCertFromChain returned null.";
                    return false;
                }

                var certEntry = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT_HEAD>(provCert);
                if (certEntry.pCert == IntPtr.Zero)
                {
                    detail = "Signer certificate context is null.";
                    return false;
                }

                using var cert = new X509Certificate2(certEntry.pCert);
                string subject = cert.Subject ?? "";
                bool matches = MatchesCertificatePublisher(cert, expectedSubjectSubstrings);
                if (!matches)
                {
                    detail = $"Unexpected certificate subject: {subject}";
                    return false;
                }

                detail = subject;
                return true;
            }
            catch (Exception ex)
            {
                detail = $"Signature verification error: {ex.Message}";
                return false;
            }
            finally
            {
                if (data.hWVTStateData != IntPtr.Zero)
                {
                    try
                    {
                        data.dwStateAction = WTD_STATEACTION_CLOSE;
                        WinVerifyTrust(InvalidHandleValue, ref action, ref data);
                    }
                    catch { }
                }
                if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
                if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
            }
        }

        public int RunInstallerProcess(string exePath, string arguments, string workingDirectory, int timeoutMs, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exePath}'.");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            try
            {
                proc.WaitForExitAsync(timeoutCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException($"Process '{Path.GetFileName(exePath)}' timed out after {timeoutMs} ms.");
            }

            return proc.ExitCode;
        }

        public string CreateSecureTempDirectory()
        {
            string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            if (!VirtualMicProvisioner.IsSafeLocalFixedPath(winTemp) ||
                !Directory.Exists(winTemp) ||
                VirtualMicProvisioner.HasReparsePointInPath(winTemp))
            {
                throw new IOException($"Refusing to use unsafe temp directory '{winTemp}'.");
            }

            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            sec.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));

            string runDir = Path.Combine(winTemp, "StreamTweak_VirtualMic_" + Guid.NewGuid().ToString("N"));
            FileSystemAclExtensions.CreateDirectory(sec, runDir);
            return runDir;
        }

        public void SafeDeleteDirectory(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch { }
        }

        public Task DelayAsync(int milliseconds, CancellationToken ct) => Task.Delay(milliseconds, ct);

        public bool TryRestartWindowsAudioServices(CancellationToken ct, out string error)
        {
            error = "";
            const uint SC_MANAGER_CONNECT = 0x0001;
            const uint SERVICE_QUERY_STATUS = 0x0004;
            const uint SERVICE_ENUMERATE_DEPENDENTS = 0x0008;
            const uint SERVICE_START = 0x0010;
            const uint SERVICE_STOP = 0x0020;
            const uint SERVICE_ACTIVE = 0x00000001;
            const uint SERVICE_CONTROL_STOP = 0x00000001;
            const uint SERVICE_STOPPED = 0x00000001;
            const uint SERVICE_START_PENDING = 0x00000002;
            const uint SERVICE_STOP_PENDING = 0x00000003;
            const uint SERVICE_RUNNING = 0x00000004;
            const int ERROR_MORE_DATA = 234;
            const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
            const int ERROR_SERVICE_NOT_ACTIVE = 1062;
            const int WaitTimeoutMs = 15_000;

            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                error = $"OpenSCManagerW failed (Win32 {Marshal.GetLastWin32Error()})";
                return false;
            }

            var stoppedDependents = new List<string>();
            IntPtr builderSvc = IntPtr.Zero;
            try
            {
                builderSvc = OpenServiceW(scm, "AudioEndpointBuilder", SERVICE_QUERY_STATUS | SERVICE_ENUMERATE_DEPENDENTS | SERVICE_STOP | SERVICE_START);
                if (builderSvc == IntPtr.Zero)
                {
                    error = $"OpenServiceW(AudioEndpointBuilder) failed (Win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }

                bool stopFailed = false;
                string stopError = "";
                bool startOk = true;
                string startError = "";
                try
                {
                    uint depBytes = 0;
                    uint depCount = 0;
                    bool ok = EnumDependentServicesW(builderSvc, SERVICE_ACTIVE, IntPtr.Zero, 0, out depBytes, out depCount);
                    if (!ok && Marshal.GetLastWin32Error() == ERROR_MORE_DATA && depBytes > 0)
                    {
                        IntPtr depBuf = Marshal.AllocHGlobal((int)depBytes);
                        try
                        {
                            if (EnumDependentServicesW(builderSvc, SERVICE_ACTIVE, depBuf, depBytes, out _, out depCount))
                            {
                                int entrySize = Marshal.SizeOf<ENUM_SERVICE_STATUSW>();
                                for (int i = 0; i < (int)depCount; i++)
                                {
                                    var entry = Marshal.PtrToStructure<ENUM_SERVICE_STATUSW>(depBuf + (i * entrySize));
                                    string? name = Marshal.PtrToStringUni(entry.lpServiceName);
                                    if (!string.IsNullOrWhiteSpace(name))
                                        stoppedDependents.Add(name);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(depBuf);
                        }
                    }

                    foreach (string depName in stoppedDependents)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!StopServiceAndWait(scm, depName, WaitTimeoutMs, SERVICE_QUERY_STATUS | SERVICE_STOP, SERVICE_CONTROL_STOP, SERVICE_STOPPED, SERVICE_STOP_PENDING, ERROR_SERVICE_NOT_ACTIVE, out string err))
                        {
                            Log($"VirtualMic: warning stopping dependent service '{depName}': {err}");
                            stopFailed = true;
                            stopError = $"{depName}: {err}";
                        }
                    }

                    if (!stopFailed)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!StopServiceAndWait(scm, "AudioEndpointBuilder", WaitTimeoutMs, SERVICE_QUERY_STATUS | SERVICE_STOP, SERVICE_CONTROL_STOP, SERVICE_STOPPED, SERVICE_STOP_PENDING, ERROR_SERVICE_NOT_ACTIVE, out string bErr))
                        {
                            stopFailed = true;
                            stopError = $"AudioEndpointBuilder: {bErr}";
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    stopFailed = true;
                    stopError = ex.Message;
                }
                finally
                {
                    // Always bring AudioEndpointBuilder, Audiosrv, and previously active dependents back online.
                    if (!StartServiceAndWait(scm, "AudioEndpointBuilder", WaitTimeoutMs, SERVICE_QUERY_STATUS | SERVICE_START, SERVICE_RUNNING, SERVICE_STOPPED, SERVICE_START_PENDING, SERVICE_STOP_PENDING, ERROR_SERVICE_ALREADY_RUNNING, out string bStartErr))
                    {
                        Log($"VirtualMic: failed starting AudioEndpointBuilder: {bStartErr}");
                        startOk = false;
                        startError = $"Start AudioEndpointBuilder failed: {bStartErr}";
                    }

                    var toStart = new List<string> { "Audiosrv" };
                    for (int i = stoppedDependents.Count - 1; i >= 0; i--)
                    {
                        string dep = stoppedDependents[i];
                        if (!toStart.Contains(dep, StringComparer.OrdinalIgnoreCase))
                            toStart.Add(dep);
                    }

                    foreach (string svcName in toStart)
                    {
                        if (!StartServiceAndWait(scm, svcName, WaitTimeoutMs, SERVICE_QUERY_STATUS | SERVICE_START, SERVICE_RUNNING, SERVICE_STOPPED, SERVICE_START_PENDING, SERVICE_STOP_PENDING, ERROR_SERVICE_ALREADY_RUNNING, out string depStartErr))
                        {
                            Log($"VirtualMic: warning starting service '{svcName}': {depStartErr}");
                            if (string.Equals(svcName, "Audiosrv", StringComparison.OrdinalIgnoreCase))
                            {
                                startOk = false;
                                if (string.IsNullOrEmpty(startError))
                                    startError = $"Start Audiosrv failed: {depStartErr}";
                            }
                        }
                    }
                }

                if (stopFailed || !startOk)
                {
                    error = !string.IsNullOrEmpty(startError) ? startError : stopError;
                    return false;
                }

                Log("VirtualMic: restarted AudioEndpointBuilder and dependent audio services");
                return true;
            }
            finally
            {
                if (builderSvc != IntPtr.Zero) CloseServiceHandle(builderSvc);
                CloseServiceHandle(scm);
            }
        }

        private static bool StopServiceAndWait(
            IntPtr scm,
            string name,
            int timeoutMs,
            uint access,
            uint controlStop,
            uint stateStopped,
            uint stateStopPending,
            int errNotActive,
            out string error)
        {
            error = "";
            IntPtr svc = OpenServiceW(scm, name, access);
            if (svc == IntPtr.Zero)
            {
                error = $"OpenServiceW failed (Win32 {Marshal.GetLastWin32Error()})";
                return false;
            }

            try
            {
                if (!QueryServiceStatus(svc, out var status))
                {
                    error = $"QueryServiceStatus failed (Win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }
                if (status.dwCurrentState == stateStopped)
                    return true;

                if (status.dwCurrentState != stateStopPending && !ControlService(svc, controlStop, out status))
                {
                    int winErr = Marshal.GetLastWin32Error();
                    if (winErr == errNotActive) return true;
                    error = $"ControlService(STOP) failed (Win32 {winErr})";
                    return false;
                }

                long deadline = Environment.TickCount64 + timeoutMs;
                while (status.dwCurrentState != stateStopped)
                {
                    if (Environment.TickCount64 >= deadline)
                    {
                        error = "Timed out waiting for service to stop.";
                        return false;
                    }
                    Thread.Sleep(150);
                    if (!QueryServiceStatus(svc, out status))
                    {
                        error = $"QueryServiceStatus failed (Win32 {Marshal.GetLastWin32Error()})";
                        return false;
                    }
                }
                return true;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }

        private static bool StartServiceAndWait(
            IntPtr scm,
            string name,
            int timeoutMs,
            uint access,
            uint stateRunning,
            uint stateStopped,
            uint stateStartPending,
            uint stateStopPending,
            int errAlreadyRunning,
            out string error)
        {
            error = "";
            IntPtr svc = OpenServiceW(scm, name, access);
            if (svc == IntPtr.Zero)
            {
                error = $"OpenServiceW failed (Win32 {Marshal.GetLastWin32Error()})";
                return false;
            }

            try
            {
                if (!QueryServiceStatus(svc, out var status))
                {
                    error = $"QueryServiceStatus failed (Win32 {Marshal.GetLastWin32Error()})";
                    return false;
                }
                if (status.dwCurrentState == stateRunning)
                    return true;

                // Wait for any in-progress stop to finish before calling StartServiceW;
                // otherwise StartServiceW fails with ERROR_SERVICE_ALREADY_RUNNING (1056).
                long deadline = Environment.TickCount64 + timeoutMs;
                while (status.dwCurrentState == stateStopPending)
                {
                    if (Environment.TickCount64 >= deadline)
                    {
                        error = "Timed out waiting for service to finish stopping before start.";
                        return false;
                    }
                    Thread.Sleep(150);
                    if (!QueryServiceStatus(svc, out status))
                    {
                        error = $"QueryServiceStatus failed (Win32 {Marshal.GetLastWin32Error()})";
                        return false;
                    }
                }
                if (status.dwCurrentState == stateRunning)
                    return true;

                if (status.dwCurrentState != stateStartPending)
                {
                    if (!StartServiceW(svc, 0, IntPtr.Zero))
                    {
                        int winErr = Marshal.GetLastWin32Error();
                        if (winErr != errAlreadyRunning)
                        {
                            error = $"StartServiceW failed (Win32 {winErr})";
                            return false;
                        }
                    }
                }

                deadline = Environment.TickCount64 + timeoutMs;
                while (status.dwCurrentState != stateRunning)
                {
                    if (Environment.TickCount64 >= deadline)
                    {
                        error = "Timed out waiting for service to start.";
                        return false;
                    }
                    Thread.Sleep(150);
                    if (!QueryServiceStatus(svc, out status))
                    {
                        error = $"QueryServiceStatus failed (Win32 {Marshal.GetLastWin32Error()})";
                        return false;
                    }
                }
                return true;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }

        private static bool MatchesCertificatePublisher(X509Certificate2 cert, IReadOnlyList<string> expectedSubstrings)
        {
            foreach (var rdn in cert.SubjectName.EnumerateRelativeDistinguishedNames())
            {
                if (rdn.HasMultipleElements) continue;
                string? oid = rdn.GetSingleElementType().Value;
                // Only match Common Name (CN) or Organization (O), not street/locality/OU.
                if (oid is not ("2.5.4.3" or "2.5.4.10")) continue;
                string? val = rdn.GetSingleElementValue();
                if (!string.IsNullOrEmpty(val) &&
                    expectedSubstrings.Any(s => val.Contains(s, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }

        private static void AddRegistryPath(List<string> roots, RegistryHive hive, RegistryView view, string subKey, string valueName)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                string? value = key?.GetValue(valueName) as string;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    string normalized = value.Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
                    if (VirtualMicProvisioner.IsSafeLocalFixedPath(normalized))
                        roots.Add(normalized);
                }
            }
            catch { }
        }

        private static string? FindInfUnderDirectory(string rootDir)
        {
            if (!VirtualMicProvisioner.IsSafeLocalFixedPath(rootDir) || !Directory.Exists(rootDir) || VirtualMicProvisioner.IsEntryReparsePoint(rootDir))
                return null;

            var matches = new List<string>();
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                if (VirtualMicProvisioner.IsEntryReparsePoint(dir)) continue;

                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir, SteamMicInfName))
                    {
                        if (IsUsableSteamMicInf(file))
                            matches.Add(file);
                    }
                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        if (!VirtualMicProvisioner.IsEntryReparsePoint(sub))
                            stack.Push(sub);
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }

            return matches
                .OrderBy(p =>
                {
                    if (p.Contains("x64", StringComparison.OrdinalIgnoreCase) || p.Contains("amd64", StringComparison.OrdinalIgnoreCase)) return 0;
                    if (p.Contains("x86", StringComparison.OrdinalIgnoreCase) || p.Contains("arm64", StringComparison.OrdinalIgnoreCase)) return 2;
                    return 1;
                })
                .FirstOrDefault();
        }

        private static bool IsUsableSteamMicInf(string path)
        {
            if (!VirtualMicProvisioner.IsSafeLocalFixedPath(path) || !VirtualMicProvisioner.HasRequiredInfCompanionFiles(path))
                return false;
            try
            {
                string? hwId = VirtualMicProvisioner.ParseHardwareIdFromInf(File.ReadAllText(path));
                return string.Equals(hwId, VirtualMicProvisioner.ExpectedSteamMicHardwareId, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool DeviceMatchesHardwareId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfo, string targetHwId)
        {
            SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, SPDRP_HARDWAREID, out _, null, 0, out uint needed);
            if (needed == 0) return false;

            byte[] buf = new byte[needed];
            if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, SPDRP_HARDWAREID, out _, buf, needed, out _))
                return false;

            string multi = Encoding.Unicode.GetString(buf);
            foreach (string id in multi.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(id, targetHwId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ── Win32 SetupAPI, newdev, cfgmgr32 & WinVerifyTrust interop (x64) ───

        [StructLayout(LayoutKind.Sequential)]
        internal struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SP_CLASSINSTALL_HEADER
        {
            public uint cbSize;
            public uint InstallFunction;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SP_PROPCHANGE_PARAMS
        {
            public SP_CLASSINSTALL_HEADER ClassInstallHeader;
            public uint StateChange;
            public uint Scope;
            public uint HwProfile;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CRYPT_PROVIDER_CERT_HEAD
        {
            public uint cbStruct;
            public IntPtr pCert;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ENUM_SERVICE_STATUSW
        {
            public IntPtr lpServiceName;
            public IntPtr lpDisplayName;
            public SERVICE_STATUS ServiceStatus;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool EnumDependentServicesW(IntPtr service, uint serviceState, IntPtr services, uint bufSize, out uint bytesNeeded, out uint servicesReturned);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS serviceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS serviceStatus);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool StartServiceW(IntPtr service, uint numServiceArgs, IntPtr serviceArgVectors);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr scObject);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetINFClassW(string infName, out Guid classGuid, StringBuilder className, uint classNameSize, out uint requiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property, out uint propertyRegDataType, byte[]? propertyBuffer, uint propertyBufferSize, out uint requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiSetClassInstallParamsW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref SP_PROPCHANGE_PARAMS classInstallParams, uint classInstallParamsSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiCreateDeviceInfoW(IntPtr deviceInfoSet, string deviceName, ref Guid classGuid, string? deviceDescription, IntPtr hwndParent, uint creationFlags, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property, byte[] propertyBuffer, uint propertyBufferSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwndParent, string hardwareId, string fullInfPath, uint installFlags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner, [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);
    }
}
