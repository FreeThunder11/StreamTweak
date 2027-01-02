using System.Diagnostics;
using Xunit;

namespace StreamTweak.Tests;

public sealed class ServicePathGuardTests
{
    private static readonly string[] AppNames = { "Apollo", "Sunshine", "Vibepollo", "Vibeshine" };

    [Fact]
    public void AppsJsonGuard_EnforcesExactFilename_AndBaseBoundary()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), $"st-guard-{Guid.NewGuid():N}");
        string[] bases = { tempBase };
        try
        {
            string valid = Path.Combine(tempBase, "Apollo", "config", "apps.json");
            Assert.True(ServicePathGuard.IsAllowedAppsJsonWritePath(valid, bases, AppNames, out string normalized));
            Assert.Equal(Path.GetFullPath(valid), normalized);

            string wrongName = Path.Combine(tempBase, "Apollo", "config", "evil_apps.json");
            Assert.False(ServicePathGuard.IsAllowedAppsJsonWritePath(wrongName, bases, AppNames, out _));

            string siblingBase = tempBase + "Evil";
            string siblingPath = Path.Combine(siblingBase, "Apollo", "config", "apps.json");
            Assert.False(ServicePathGuard.IsAllowedAppsJsonWritePath(siblingPath, bases, AppNames, out _));

            string traversal = Path.Combine(tempBase, "Apollo", "..", "..", "evil", "apps.json");
            Assert.False(ServicePathGuard.IsAllowedAppsJsonWritePath(traversal, bases, AppNames, out _));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void Guard_RejectsDirectoryJunctionReparsePoint()
    {
        string root = Path.Combine(Path.GetTempPath(), $"st-junc-{Guid.NewGuid():N}");
        string target = Path.Combine(root, "outside");
        string allowedBase = Path.Combine(root, "base");
        string appDir = Path.Combine(allowedBase, "Apollo");
        string junction = Path.Combine(appDir, "config");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(appDir);

        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);

            string appsPath = Path.Combine(junction, "apps.json");
            Assert.False(ServicePathGuard.HasNoReparsePoints(appsPath));
            Assert.False(ServicePathGuard.IsAllowedAppsJsonWritePath(appsPath, new[] { allowedBase }, AppNames, out _));

            string assetsJunction = Path.Combine(appDir, "assets");
            var psi2 = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{assetsJunction}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc2 = Process.Start(psi2)!;
            proc2.WaitForExit();
            Assert.Equal(0, proc2.ExitCode);
            Assert.False(ServicePathGuard.IsAllowedAssetDirectory(assetsJunction, new[] { allowedBase }, AppNames, out _));
        }
        finally
        {
            try { if (Directory.Exists(junction)) Directory.Delete(junction, false); } catch { }
            try { string aj = Path.Combine(appDir, "assets"); if (Directory.Exists(aj)) Directory.Delete(aj, false); } catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
