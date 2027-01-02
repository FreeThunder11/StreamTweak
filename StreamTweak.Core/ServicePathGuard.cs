using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StreamTweak
{
    /// <summary>
    /// Validates paths written or modified by LocalSystem in StreamTweakService so callers
    /// cannot redirect privileged writes outside allowed streaming-server folders or through
    /// NTFS junctions/symlinks under user-writable directories such as ProgramData.
    /// </summary>
    internal static class ServicePathGuard
    {
        public static bool IsUnderAllowedBase(string normalizedPath, IEnumerable<string> allowedBases)
        {
            string full;
            try { full = Path.GetFullPath(normalizedPath).TrimEnd(Path.DirectorySeparatorChar); }
            catch { return false; }

            return allowedBases.Any(b =>
            {
                if (string.IsNullOrWhiteSpace(b)) return false;
                string baseDir;
                try { baseDir = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar); }
                catch { return false; }
                return full.Equals(baseDir, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            });
        }

        public static bool HasNoReparsePoints(string path)
        {
            string? current;
            try { current = Path.GetFullPath(path); }
            catch { return false; }

            while (!string.IsNullOrEmpty(current))
            {
                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch { return false; }

                string? parent = Path.GetDirectoryName(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
            return true;
        }

        public static bool IsAllowedAppsJsonWritePath(
            string? rawPath,
            IEnumerable<string> allowedBases,
            IEnumerable<string> allowedAppNames,
            out string normalizedPath)
        {
            normalizedPath = string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath))
                return false;

            string full;
            try { full = Path.GetFullPath(rawPath); }
            catch { return false; }

            if (!string.Equals(Path.GetFileName(full), "apps.json", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!HasAllowedAppSegment(full, allowedAppNames))
                return false;

            if (!IsUnderAllowedBase(full, allowedBases))
                return false;

            if (!HasNoReparsePoints(full) || !HasNoReparsePoints(full + ".bak"))
                return false;

            normalizedPath = full;
            return true;
        }

        public static bool IsAllowedAssetDirectory(
            string? rawDir,
            IEnumerable<string> allowedBases,
            IEnumerable<string> allowedAppNames,
            out string normalizedDir)
        {
            normalizedDir = string.Empty;
            if (string.IsNullOrWhiteSpace(rawDir))
                return false;

            string full;
            try { full = Path.GetFullPath(rawDir).TrimEnd(Path.DirectorySeparatorChar); }
            catch { return false; }

            if (!full.EndsWith(Path.DirectorySeparatorChar + "assets", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!HasAllowedAppSegment(full, allowedAppNames))
                return false;

            if (!IsUnderAllowedBase(full, allowedBases))
                return false;

            if (!HasNoReparsePoints(full))
                return false;

            normalizedDir = full;
            return true;
        }

        private static bool HasAllowedAppSegment(string fullPath, IEnumerable<string> allowedAppNames)
        {
            return allowedAppNames.Any(app =>
                fullPath.Contains(
                    Path.DirectorySeparatorChar + app + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase));
        }
    }
}
