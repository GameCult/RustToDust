using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RustToDust.Core
{
    public static class VehicleCatalogLoader
    {
        public static string LocateVehiclesDirectory() =>
            AssetPathResolver.LocateSubdirectory(
                "vehicles",
                HasVehiclePackages,
                "containing vehicle.cc packages");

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
