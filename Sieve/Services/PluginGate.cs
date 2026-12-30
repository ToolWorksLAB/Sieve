using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Rhino;
using Rhino.PlugIns;
using Sieve.Models;

namespace Sieve.Services
{
    public static class PluginGate
    {
        private static readonly object SelectionSync = new object();

        public static IReadOnlyList<string> ApplySelection(IEnumerable<PluginCandidate> candidates)
        {
            lock (SelectionSync)
                return ApplySelectionLocked(candidates);
        }

        private static IReadOnlyList<string> ApplySelectionLocked(IEnumerable<PluginCandidate> candidates)
        {
            var messages = new List<string>();
            var managed = (candidates ?? Enumerable.Empty<PluginCandidate>())
                .Where(candidate => candidate != null && PluginPolicy.IsManageablePath(candidate.OriginalPath))
                .GroupBy(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            var plannedMoves = new List<PlannedMove>();

            foreach (var candidate in managed)
            {
                var warning = PluginPolicy.GetLoadWarning(candidate.OriginalPath);
                if (!string.IsNullOrEmpty(warning))
                {
                    candidate.Warning = warning;
                    candidate.Load = false;
                }

                var disabledPath = GetDisabledPath(candidate.OriginalPath);
                var originalExists = File.Exists(candidate.OriginalPath);
                var disabledExists = File.Exists(disabledPath);

                if (candidate.Load)
                {
                    if (originalExists && disabledExists)
                        messages.Add($"{candidate.Name}: both the enabled and disabled files exist; resolve the duplicate before launching.");
                    else if (!originalExists && disabledExists)
                        plannedMoves.Add(new PlannedMove(disabledPath, candidate.OriginalPath));
                    else if (!originalExists)
                        messages.Add($"{candidate.Name}: the plugin file is missing.");
                }
                else
                {
                    if (originalExists && disabledExists)
                    {
                        var supersededPath = candidate.OriginalPath + ".sieve-superseded-" +
                            DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" +
                            Guid.NewGuid().ToString("N") + PluginCandidate.DisabledSuffix;
                        plannedMoves.Add(new PlannedMove(disabledPath, supersededPath));
                        plannedMoves.Add(new PlannedMove(candidate.OriginalPath, disabledPath));
                    }
                    else if (originalExists)
                        plannedMoves.Add(new PlannedMove(candidate.OriginalPath, disabledPath));
                    else if (!disabledExists)
                        messages.Add($"{candidate.Name}: the plugin file is missing.");
                }
            }

            if (messages.Count > 0)
                return messages;

            var completedMoves = new List<PlannedMove>();
            try
            {
                // Record disable operations before moving files so Restore can recover after a crash.
                var pathsToDisable = managed.Where(candidate => !candidate.Load)
                    .Select(candidate => candidate.OriginalPath)
                    .ToList();
                if (plannedMoves.Count > 0 && pathsToDisable.Count > 0)
                {
                    SettingsStore.Update(settings => settings.DisabledPaths = (settings.DisabledPaths ?? new List<string>())
                        .Concat(pathsToDisable)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToList());
                }

                foreach (var move in plannedMoves)
                {
                    if (!File.Exists(move.Source))
                        throw new FileNotFoundException("A plugin file changed while Sieve was preparing the selection.", move.Source);
                    if (File.Exists(move.Destination))
                        throw new IOException("A destination plugin file already exists: " + move.Destination);
                    File.Move(move.Source, move.Destination);
                    completedMoves.Add(move);
                }

                SettingsStore.Update(settings =>
                {
                    var disabledPaths = new HashSet<string>(settings.DisabledPaths ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                    foreach (var candidate in managed)
                    {
                        if (candidate.Load)
                            disabledPaths.Remove(candidate.OriginalPath);
                        else
                            disabledPaths.Add(candidate.OriginalPath);
                    }

                    settings.DisabledPaths = disabledPaths
                        .Where(PluginPolicy.IsManageablePath)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                });

                foreach (var candidate in managed)
                {
                    candidate.IsDisabled = !candidate.Load;
                    candidate.CurrentPath = candidate.Load ? candidate.OriginalPath : GetDisabledPath(candidate.OriginalPath);
                }
            }
            catch (Exception ex)
            {
                messages.Add("Sieve could not apply the complete plugin selection: " + ex.Message);
                RollBackMoves(completedMoves, messages);
            }

            return messages;
        }

        public static IReadOnlyList<string> RestoreAllDisabled()
        {
            lock (SelectionSync)
                return RestoreAllDisabledLocked();
        }

        private static IReadOnlyList<string> RestoreAllDisabledLocked()
        {
            var messages = new List<string>();
            try
            {
                SettingsStore.Update(settings =>
                {
                    var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    // Older Sieve versions could move a scanned file before recording it in DisabledPaths.
                    var scannedPaths = (settings.LastScan ?? new List<PluginCandidate>())
                        .Where(candidate => !string.IsNullOrWhiteSpace(candidate?.OriginalPath))
                        .Select(candidate => candidate.OriginalPath)
                        .Where(PluginPolicy.IsManageablePath)
                        .Where(path => File.Exists(GetDisabledPath(path)));
                    var pathsToRestore = (settings.DisabledPaths ?? new List<string>())
                        .Concat(scannedPaths)
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Distinct(StringComparer.OrdinalIgnoreCase);
                    foreach (var originalPath in pathsToRestore)
                    {
                        try
                        {
                            var disabledPath = GetDisabledPath(originalPath);
                            if (!File.Exists(disabledPath))
                                continue;

                            var warning = PluginPolicy.GetLoadWarning(originalPath);
                            if (!string.IsNullOrEmpty(warning))
                            {
                                failed.Add(originalPath);
                                messages.Add($"{Path.GetFileNameWithoutExtension(originalPath)} remains disabled. {warning}");
                                continue;
                            }

                            if (File.Exists(originalPath))
                                throw new IOException("Both the enabled and disabled files exist.");
                            File.Move(disabledPath, originalPath);
                        }
                        catch (Exception ex)
                        {
                            failed.Add(originalPath);
                            messages.Add($"{Path.GetFileNameWithoutExtension(originalPath)}: {ex.Message}");
                        }
                    }

                    settings.DisabledPaths = failed.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
                });
            }
            catch (Exception ex)
            {
                messages.Add("Sieve could not save the restore result: " + ex.Message);
            }

            return messages;
        }

        public static IReadOnlyList<string> RestoreUnsupportedDisabled(SieveSettings settings)
        {
            var messages = new List<string>();
            var unsupported = settings.DisabledPaths
                .Where(PluginPolicy.IsUnsupportedManagedPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var originalPath in unsupported)
            {
                try
                {
                    var disabledPath = GetDisabledPath(originalPath);
                    if (File.Exists(disabledPath) && !File.Exists(originalPath) &&
                        string.IsNullOrEmpty(PluginPolicy.GetLoadWarning(originalPath)))
                        File.Move(disabledPath, originalPath);
                }
                catch (Exception ex)
                {
                    messages.Add($"{Path.GetFileNameWithoutExtension(originalPath)}: {ex.Message}");
                }
            }

            settings.DisabledPaths = settings.DisabledPaths
                .Where(PluginPolicy.IsManageablePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return messages;
        }

        public static string QueueGrasshopperLaunch(string label, int pluginCount, string documentPath = "")
        {
            if (!string.IsNullOrWhiteSpace(documentPath))
            {
                try
                {
                    documentPath = Path.GetFullPath(documentPath);
                }
                catch (Exception ex)
                {
                    return "Sieve could not resolve the Grasshopper document path: " + ex.Message;
                }

                if (!File.Exists(documentPath))
                    return "Sieve could not find the Grasshopper document to open: " + documentPath;
            }

            var loadError = EnsureGrasshopperPluginLoaded();
            if (!string.IsNullOrWhiteSpace(loadError))
                return loadError;
            LaunchTracker.WatchForCanvas(label, pluginCount);

            EventHandler idleHandler = null;
            idleHandler = (_, _) =>
            {
                RhinoApp.Idle -= idleHandler;
                if (!RhinoApp.RunScript("_Grasshopper", false))
                    RhinoApp.WriteLine("Sieve: Rhino could not queue the Grasshopper command.");
                else if (!string.IsNullOrWhiteSpace(documentPath))
                    QueueDocumentOpen(documentPath);
            };
            RhinoApp.Idle += idleHandler;
            return string.Empty;
        }

        private static void QueueDocumentOpen(string documentPath)
        {
            var deadline = DateTime.UtcNow.AddSeconds(45);
            Exception lastError = null;
            EventHandler documentHandler = null;
            documentHandler = (_, _) =>
            {
                try
                {
                    var grasshopper = AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(assembly => string.Equals(assembly.GetName().Name, "Grasshopper", StringComparison.OrdinalIgnoreCase));
                    var instances = grasshopper?.GetType("Grasshopper.Instances");
                    var activeCanvas = instances?.GetProperty("ActiveCanvas", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                    if (activeCanvas == null)
                        throw new InvalidOperationException("Grasshopper's canvas is not ready yet.");

                    var documentServer = instances.GetProperty("DocumentServer", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                    var addDocument = documentServer?.GetType().GetMethod(
                        "AddDocument",
                        BindingFlags.Public | BindingFlags.Instance,
                        null,
                        new[] { typeof(string), typeof(bool) },
                        null);
                    if (documentServer == null || addDocument == null)
                        throw new MissingMethodException("Grasshopper's document server is unavailable.");

                    var document = addDocument.Invoke(documentServer, new object[] { documentPath, true });
                    if (document == null)
                        throw new InvalidOperationException("Grasshopper did not accept the document.");

                    RhinoApp.Idle -= documentHandler;
                    RhinoApp.WriteLine("Sieve: opened Grasshopper document " + Path.GetFileName(documentPath));
                    return;
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    lastError = ex.InnerException;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }

                if (DateTime.UtcNow < deadline)
                    return;

                RhinoApp.Idle -= documentHandler;
                RhinoApp.WriteLine("Sieve: Grasshopper opened, but the document could not be loaded: " +
                    (lastError?.Message ?? "Unknown error."));
            };
            RhinoApp.Idle += documentHandler;
        }

        private static string EnsureGrasshopperPluginLoaded()
        {
            try
            {
                var pluginId = GrasshopperPaths.PlugInId;
                if (PlugIn.PlugInExists(pluginId, out var loaded, out _))
                    return loaded || PlugIn.LoadPlugIn(pluginId, true, true)
                        ? string.Empty
                        : "Rhino could not load its built-in Grasshopper plugin. Repair the Rhino installation, then try again.";

                var pluginPath = GrasshopperPaths.GetInstalledPlugInPaths()
                    .FirstOrDefault(path => File.Exists(path) || Directory.Exists(path));
                if (pluginPath == null)
                    return "Sieve could not find Rhino's built-in Grasshopper plugin. Repair the Rhino installation, then try again.";

                PlugIn.LoadPlugIn(pluginPath, out var loadedId);
                return loadedId == pluginId
                    ? string.Empty
                    : "Rhino could not load its built-in Grasshopper plugin. Repair the Rhino installation, then try again.";
            }
            catch (Exception ex)
            {
                return "Rhino could not load Grasshopper: " + ex.Message;
            }
        }

        private static string GetDisabledPath(string originalPath)
        {
            return originalPath + PluginCandidate.DisabledSuffix;
        }

        private static void RollBackMoves(IReadOnlyList<PlannedMove> completedMoves, ICollection<string> messages)
        {
            for (var index = completedMoves.Count - 1; index >= 0; index--)
            {
                var move = completedMoves[index];
                try
                {
                    if (File.Exists(move.Destination) && !File.Exists(move.Source))
                        File.Move(move.Destination, move.Source);
                    else if (File.Exists(move.Destination))
                        messages.Add("Rollback needs manual attention because both paths exist: " + move.Source);
                }
                catch (Exception ex)
                {
                    messages.Add("Rollback failed for " + Path.GetFileName(move.Source) + ": " + ex.Message);
                }
            }
        }

        private sealed class PlannedMove
        {
            public PlannedMove(string source, string destination)
            {
                Source = source;
                Destination = destination;
            }

            public string Source { get; }
            public string Destination { get; }
        }
    }
}
