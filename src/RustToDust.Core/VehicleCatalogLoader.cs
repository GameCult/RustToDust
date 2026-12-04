using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RustToDust.Core
{
    public static class VehicleCatalogLoader
    {
        public static string LocateVehiclesDirectory()
        {
            string? envRoot = Environment.GetEnvironmentVariable("RTD_ASSETS_DIR");
            if (!string.IsNullOrWhiteSpace(envRoot))
            {
                string envVehicles = Path.Combine(envRoot, "vehicles");
                if (HasVehiclePackages(envVehicles))
                {
                    return Path.GetFullPath(envVehicles);
                }
            }

            foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                if (string.IsNullOrWhiteSpace(start) || !Directory.Exists(start))
                {
                    continue;
                }

                var dir = new DirectoryInfo(Path.GetFullPath(start));
                while (dir is not null)
                {
                    string candidate = Path.Combine(dir.FullName, "assets", "vehicles");
                    if (HasVehiclePackages(candidate))
                    {
                        return candidate;
                    }
                    dir = dir.Parent;
                }
            }

            throw new DirectoryNotFoundException(
                $"Could not locate 'assets/vehicles' containing vehicle.cc packages from BaseDirectory '{AppContext.BaseDirectory}' or CurrentDirectory '{Directory.GetCurrentDirectory()}'.");
        }

        private static bool HasVehiclePackages(string vehiclesDir)
        {
            if (!Directory.Exists(vehiclesDir))
            {
                return false;
            }
            return Directory.EnumerateFiles(vehiclesDir, "vehicle.cc", SearchOption.AllDirectories).Any();
        }

        public static IReadOnlyList<(VehiclePackage Package, ChassisSpec Spec)> LoadAll(string? vehiclesDirectory = null)
        {
            string root = vehiclesDirectory ?? LocateVehiclesDirectory();
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException($"Vehicles directory not found: {root}");
            }

            var results = new List<(VehiclePackage Package, ChassisSpec Spec)>();
            foreach (string dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                string ccPath = Path.Combine(dir, "vehicle.cc");
                if (!File.Exists(ccPath))
                {
                    continue;
                }

                var pkg = VehiclePackageStore.Read(ccPath);
                var spec = pkg.ToChassisSpec();
                results.Add((pkg, spec));
            }

            if (results.Count == 0)
            {
                throw new InvalidOperationException($"No vehicle.cc archives found under {root}.");
            }

            return results;
        }
    }
}
