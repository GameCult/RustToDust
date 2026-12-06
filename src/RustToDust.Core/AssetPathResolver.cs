using System;
using System.Collections.Generic;
using System.IO;

namespace RustToDust.Core
{
    public static class AssetPathResolver
    {
        private static readonly object Gate = new();
        private static string? _explicitAssetsRoot;

        /// <summary>
        /// Registers an explicit assets root directory (for example,
        /// <c>Path.Combine(OS.GetExecutablePath().GetBaseDir(), "assets")</c> in exported Godot builds).
        /// Checked after <c>RTD_ASSETS_DIR</c> and before ancestor probing.
        /// </summary>
        public static void RegisterAssetsRoot(string? assetsDirectory)
        {
            if (string.IsNullOrWhiteSpace(assetsDirectory))
            {
                return;
            }

            lock (Gate)
            {
                _explicitAssetsRoot = Path.GetFullPath(assetsDirectory);
            }
        }

        public static string LocateSubdirectory(
            string relativeSubpath,
            Func<string, bool> validator,
            string missingDescription)
        {
            string? envRoot = Environment.GetEnvironmentVariable("RTD_ASSETS_DIR");
            if (!string.IsNullOrWhiteSpace(envRoot))
            {
                string envCandidate = Path.Combine(envRoot, relativeSubpath);
                if (validator(envCandidate))
                {
                    return Path.GetFullPath(envCandidate);
                }
            }

            string? registeredRoot;
            lock (Gate)
            {
                registeredRoot = _explicitAssetsRoot;
            }
            if (!string.IsNullOrWhiteSpace(registeredRoot))
            {
                string regCandidate = Path.Combine(registeredRoot, relativeSubpath);
                if (validator(regCandidate))
                {
                    return Path.GetFullPath(regCandidate);
                }
            }

            foreach (string start in GetProbeStartDirectories())
            {
                var dir = new DirectoryInfo(Path.GetFullPath(start));
                while (dir is not null)
                {
                    string candidate = Path.Combine(dir.FullName, "assets", relativeSubpath);
                    if (validator(candidate))
                    {
                        return Path.GetFullPath(candidate);
                    }
                    dir = dir.Parent;
                }
            }

            throw new DirectoryNotFoundException(
                $"Could not locate 'assets/{relativeSubpath.Replace('\\', '/')}' {missingDescription} from BaseDirectory '{AppContext.BaseDirectory}' or CurrentDirectory '{Directory.GetCurrentDirectory()}'.");
        }

        public static string LocateAssetsRoot()
        {
            string vehiclesDir = VehicleCatalogLoader.LocateVehiclesDirectory();
            return Directory.GetParent(vehiclesDir)?.FullName
                ?? throw new DirectoryNotFoundException($"Could not locate assets parent directory of '{vehiclesDir}'.");
        }

        private static IEnumerable<string> GetProbeStartDirectories()
        {
            string? processDir = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
                ? Path.GetDirectoryName(Environment.ProcessPath)
                : null;

            foreach (string? start in new[] { AppContext.BaseDirectory, processDir, Directory.GetCurrentDirectory() })
            {
                if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start))
                {
                    yield return start;
                }
            }
        }
    }
}
