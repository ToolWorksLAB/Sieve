using System;
using System.Linq;
using System.Reflection;
using Rhino;
using Sieve.Models;

namespace Sieve.Services
{
    internal static class LaunchTracker
    {
        private const int CurrentMeasurementVersion = 2;

        public static void WatchForCanvas(string label, int pluginCount)
        {
            var started = DateTime.UtcNow;
            var isColdStart = !IsCanvasAvailable();
            var record = new LaunchRecord
            {
                StartedUtc = started.ToString("O"),
                Label = label ?? "Manual",
                PluginCount = pluginCount,
                IsColdStart = isColdStart,
                MeasurementVersion = CurrentMeasurementVersion,
                Status = isColdStart ? "Starting Grasshopper" : "Warm launch"
            };
            Save(record);

            if (!isColdStart)
            {
                record.CompletedUtc = DateTime.UtcNow.ToString("O");
                record.CanvasReadyMilliseconds = 0;
                record.Status = "Not measured — Grasshopper already running";
                Save(record);
                return;
            }

            EventHandler idleHandler = null;
            idleHandler = (_, _) =>
            {
                var elapsed = DateTime.UtcNow - started;
                if (!IsCanvasAvailable() && elapsed < TimeSpan.FromSeconds(45))
                    return;

                RhinoApp.Idle -= idleHandler;
                record.CompletedUtc = DateTime.UtcNow.ToString("O");
                record.CanvasReadyMilliseconds = (long)elapsed.TotalMilliseconds;
                record.Status = IsCanvasAvailable() ? "Canvas ready" : "Measurement failed — no canvas signal";
                Save(record);
                if (IsCanvasAvailable())
                    GrasshopperIconCache.CaptureLoadedLibraryIcons();
            };
            RhinoApp.Idle += idleHandler;
        }

        private static bool IsCanvasAvailable()
        {
            try
            {
                var assembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(item => string.Equals(item.GetName().Name, "Grasshopper", StringComparison.OrdinalIgnoreCase));
                var instances = assembly?.GetType("Grasshopper.Instances");
                var activeCanvas = instances?.GetProperty("ActiveCanvas", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                return activeCanvas != null;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsGrasshopperRunning()
        {
            return IsCanvasAvailable();
        }

        public static bool IsGrasshopperLoaded()
        {
            try
            {
                return AppDomain.CurrentDomain.GetAssemblies()
                    .Any(item => string.Equals(item.GetName().Name, "Grasshopper", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        private static void Save(LaunchRecord record)
        {
            try
            {
                SettingsStore.Update(settings =>
                {
                    settings.LaunchHistory ??= new System.Collections.Generic.List<LaunchRecord>();
                    settings.LaunchHistory.RemoveAll(item => string.Equals(item.StartedUtc, record.StartedUtc, StringComparison.Ordinal));
                    settings.LaunchHistory.Insert(0, record);
                    settings.LaunchHistory = settings.LaunchHistory.Take(40).ToList();
                });
            }
            catch
            {
                // Telemetry cannot interrupt a Grasshopper launch.
            }
        }
    }
}
