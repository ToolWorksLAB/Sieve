using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Eto.Forms;
using Sieve.Models;
using Sieve.Services;

namespace Sieve.UI
{
    public sealed partial class SieveDialog
    {
        private const string CurrentIconExtractionVersion = "plugin-code-v3";

        private void NormalizeSettings()
        {
            _settings.CustomPaths ??= new List<string>();
            _settings.DisabledScanPaths ??= new List<string>();
            _settings.Presets ??= new List<SievePreset>();
            _settings.LastScan ??= new List<PluginCandidate>();
            _settings.DisabledPaths ??= new List<string>();
            _settings.PinnedPluginPaths ??= new List<string>();
            _settings.HomeTileOrder ??= new List<string>();
            _settings.LastScanChanges ??= new List<ScanChange>();
            _settings.LaunchHistory ??= new List<LaunchRecord>();
            _settings.PluginIconCache ??= new List<PluginIconCacheEntry>();
            _settings.PluginViewMode = string.Equals(_settings.PluginViewMode, "list", StringComparison.OrdinalIgnoreCase) ? "list" : "grid";
            _settings.DisabledScanPaths = _settings.DisabledScanPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _settings.PluginIconCache = _settings.PluginIconCache
                .Where(entry => entry != null && IsSafePluginIcon(entry.IconDataUrl))
                .GroupBy(entry => FirstNonEmpty(entry.PluginPath, entry.LibraryName), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(entry => entry.CapturedUtc, StringComparer.Ordinal).First())
                .Take(256)
                .ToList();
            if (!string.Equals(_settings.IconExtractionVersion, CurrentIconExtractionVersion, StringComparison.Ordinal))
            {
                _scanner.RefreshIcons(_settings.LastScan);
                _settings.IconExtractionVersion = CurrentIconExtractionVersion;
            }
            var presetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var preset in _settings.Presets)
            {
                if (string.IsNullOrWhiteSpace(preset.Id) || !presetIds.Add(preset.Id))
                {
                    preset.Id = Guid.NewGuid().ToString("N");
                    presetIds.Add(preset.Id);
                }
                preset.PluginPaths ??= new List<string>();
                preset.ProjectFolders ??= new List<string>();
            }
            _settings.HomeTileOrder = _settings.HomeTileOrder
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private List<ScanChange> CalculateScanChanges(IEnumerable<PluginCandidate> previous, IEnumerable<PluginCandidate> current)
        {
            var before = (previous ?? Enumerable.Empty<PluginCandidate>()).ToList();
            var after = (current ?? Enumerable.Empty<PluginCandidate>()).ToList();
            var beforePaths = new HashSet<string>(before.Select(item => item.OriginalPath), StringComparer.OrdinalIgnoreCase);
            var afterPaths = new HashSet<string>(after.Select(item => item.OriginalPath), StringComparer.OrdinalIgnoreCase);
            var changes = new List<ScanChange>();

            foreach (var candidate in after.Where(item => !beforePaths.Contains(item.OriginalPath)))
            {
                var matchingPrevious = before.Where(item => string.Equals(GetPluginKey(item), GetPluginKey(candidate), StringComparison.OrdinalIgnoreCase)).ToList();
                changes.Add(new ScanChange
                {
                    Kind = matchingPrevious.Count == 0 ? "Added" : "Updated",
                    PluginName = candidate.Name,
                    Detail = matchingPrevious.Count == 0
                        ? CompactPath(candidate.OriginalPath)
                        : $"{FirstNonEmpty(matchingPrevious[0].Version, "unknown")} to {FirstNonEmpty(candidate.Version, "unknown")}"
                });
            }

            foreach (var candidate in before.Where(item => !afterPaths.Contains(item.OriginalPath)))
            {
                if (after.Any(item => string.Equals(GetPluginKey(item), GetPluginKey(candidate), StringComparison.OrdinalIgnoreCase)))
                    continue;

                changes.Add(new ScanChange
                {
                    Kind = "Removed",
                    PluginName = candidate.Name,
                    Detail = CompactPath(candidate.OriginalPath)
                });
            }

            return changes.OrderBy(item => item.Kind).ThenBy(item => item.PluginName, StringComparer.OrdinalIgnoreCase).Take(40).ToList();
        }

        private bool IsPinned(PluginGroup group)
        {
            return group.Variants.Any(candidate => _settings.PinnedPluginPaths.Contains(candidate.OriginalPath, StringComparer.OrdinalIgnoreCase));
        }

        private void TogglePin(string key)
        {
            var group = BuildGroups().FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
            if (group == null)
                return;

            var allPaths = group.Variants.Select(item => item.OriginalPath).ToList();
            if (IsPinned(group))
                _settings.PinnedPluginPaths.RemoveAll(path => allPaths.Contains(path, StringComparer.OrdinalIgnoreCase));
            else
            {
                var release = BuildReleases(group).FirstOrDefault(item => item.Load) ?? BuildReleases(group).FirstOrDefault();
                if (release != null)
                    _settings.PinnedPluginPaths.AddRange(release.Variants.Select(item => item.OriginalPath));
            }

            _settings.PinnedPluginPaths = _settings.PinnedPluginPaths
                .Where(PluginPolicy.IsManageablePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            SettingsStore.Save(_settings);
        }

        private void BeginPresetEdit(string name)
        {
            var preset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
                return;

            _editingPresetName = preset.Name;
            _presetEditorOpen = true;
            _query = string.Empty;
            var selectedPaths = new HashSet<string>(preset.PluginPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in _candidates)
                candidate.Load = selectedPaths.Contains(candidate.OriginalPath);
            PersistCandidates();
            _screen = "manual";
        }

        private void DuplicatePreset(string name)
        {
            var source = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (source == null)
                return;

            var copy = new SievePreset
            {
                Name = NextPresetName(source.Name + " copy"),
                Icon = source.Icon,
                Description = source.Description,
                PluginPaths = source.PluginPaths.ToList(),
                ProjectFolders = source.ProjectFolders.ToList()
            };
            _settings.Presets.Add(copy);
            _editingPresetName = copy.Name;
            SettingsStore.Save(_settings);
        }

        private void MovePreset(string name, int direction)
        {
            var index = _settings.Presets.FindIndex(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            var target = index + direction;
            if (index < 0 || target < 0 || target >= _settings.Presets.Count)
                return;

            var preset = _settings.Presets[index];
            _settings.Presets.RemoveAt(index);
            _settings.Presets.Insert(target, preset);
            SettingsStore.Save(_settings);
        }

        private void ReorderPresets(string serializedOrder)
        {
            var names = (serializedOrder ?? string.Empty)
                .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(name => name.Trim())
                .ToList();
            if (names.Count != _settings.Presets.Count || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                return;

            var byName = _settings.Presets.ToDictionary(preset => preset.Name, StringComparer.OrdinalIgnoreCase);
            if (names.Any(name => !byName.ContainsKey(name)))
                return;

            _settings.Presets = names.Select(name => byName[name]).ToList();
            SettingsStore.Save(_settings);
        }

        private void ReorderHomeTiles(string serializedOrder)
        {
            var keys = (serializedOrder ?? string.Empty)
                .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(key => key.Trim())
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .ToList();
            if (keys.Count == 0 ||
                keys.Count > _settings.Presets.Count + 5 ||
                keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Count)
                return;

            var allowed = new HashSet<string>(
                new[] { "builtin:basics", "builtin:all", "action:no-preset", "action:new-preset", "action:document" },
                StringComparer.OrdinalIgnoreCase);
            foreach (var preset in _settings.Presets)
                allowed.Add(HomePresetKey(preset));
            if (keys.Any(key => !allowed.Contains(key)))
                return;

            _settings.HomeTileOrder = keys;
            SettingsStore.Save(_settings);
        }

        private void ImportPresetFromServer()
        {
            var wait = new System.Threading.ManualResetEventSlim(false);
            string selected = null;
            Application.Instance.AsyncInvoke(() =>
            {
                using var dialog = new OpenFileDialog { Title = "Import Sieve preset" };
                dialog.Filters.Add(new FileFilter("Sieve preset", ".txt"));
                if (dialog.ShowDialog(this) == DialogResult.Ok)
                    selected = dialog.FileName;
                wait.Set();
            });
            wait.Wait();

            if (string.IsNullOrWhiteSpace(selected) || !File.Exists(selected))
                return;

            try
            {
                var imported = ParsePresetExport(File.ReadAllText(selected));
                if (string.IsNullOrWhiteSpace(imported.Name))
                {
                    _settings.LastScanReport = "Preset import failed: no preset name was found.";
                    return;
                }

                var mapped = new List<string>();
                var missing = 0;
                foreach (var sourcePath in imported.PluginPaths)
                {
                    var candidate = _candidates.FirstOrDefault(item => string.Equals(item.OriginalPath, sourcePath, StringComparison.OrdinalIgnoreCase)) ??
                        _candidates.FirstOrDefault(item => string.Equals(Path.GetFileName(item.OriginalPath), Path.GetFileName(sourcePath), StringComparison.OrdinalIgnoreCase));
                    if (candidate == null)
                        missing++;
                    else
                        mapped.Add(candidate.OriginalPath);
                }

                var preset = new SievePreset
                {
                    Name = NextPresetName(imported.Name),
                    Icon = NormalizePresetIcon(imported.Icon),
                    Description = imported.Description,
                    PluginPaths = mapped.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    ProjectFolders = imported.ProjectFolders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                };
                _settings.Presets.Add(preset);
                _settings.LastScanReport = $"Imported preset {preset.Name}: {preset.PluginPaths.Count} plugins mapped, {missing} unavailable.";
                SettingsStore.Save(_settings);
                _editingPresetName = preset.Name;
            }
            catch (Exception ex)
            {
                _settings.LastScanReport = "Preset import failed: " + ex.Message;
            }
        }

        private void AssociatePresetFolder(string name)
        {
            var preset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
                return;

            var wait = new System.Threading.ManualResetEventSlim(false);
            string selected = null;
            Application.Instance.AsyncInvoke(() =>
            {
                using var dialog = new SelectFolderDialog { Title = "Associate a project folder" };
                if (dialog.ShowDialog(this) == DialogResult.Ok)
                    selected = dialog.Directory;
                wait.Set();
            });
            wait.Wait();

            if (!string.IsNullOrWhiteSpace(selected) && Directory.Exists(selected) && !preset.ProjectFolders.Contains(selected, StringComparer.OrdinalIgnoreCase))
            {
                preset.ProjectFolders.Add(selected);
                preset.ProjectFolders = preset.ProjectFolders.OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToList();
                SettingsStore.Save(_settings);
            }
        }

        private SievePreset FindRecommendedPreset()
        {
            if (string.IsNullOrWhiteSpace(_documentResult?.SourcePath))
                return null;

            var documentPath = Path.GetFullPath(_documentResult.SourcePath);
            return _settings.Presets
                .SelectMany(preset => preset.ProjectFolders.Select(folder => new { preset, folder }))
                .Where(item => !string.IsNullOrWhiteSpace(item.folder))
                .OrderByDescending(item => item.folder.Length)
                .FirstOrDefault(item => documentPath.StartsWith(item.folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                ?.preset;
        }

        private void AssociateDocumentWithPreset(string name)
        {
            var preset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null || string.IsNullOrWhiteSpace(_documentResult?.SourcePath))
                return;

            var folder = Path.GetDirectoryName(_documentResult.SourcePath);
            if (!string.IsNullOrWhiteSpace(folder) && !preset.ProjectFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                preset.ProjectFolders.Add(folder);
                SettingsStore.Save(_settings);
            }
        }

        private List<PreflightItem> BuildPreflightItems()
        {
            var items = new List<PreflightItem>();
            var selected = _candidates.Where(item => item.Load).ToList();
            if (selected.Count == 0)
                items.Add(new PreflightItem("Check", "No managed plugins are selected", "Grasshopper will open with native components only."));
            else
                items.Add(new PreflightItem("Selection", $"{selected.Count} managed files selected", "Review the files and requirements below."));

            var blocked = _candidates
                .Select(candidate => (Candidate: candidate, Warning: PluginPolicy.GetLoadWarning(candidate.OriginalPath)))
                .Where(item => !string.IsNullOrEmpty(item.Warning))
                .ToList();
            foreach (var item in blocked)
                items.Add(new PreflightItem("Blocked", item.Candidate.Name, item.Warning));

            var pinned = _candidates.Where(item => _settings.PinnedPluginPaths.Contains(item.OriginalPath, StringComparer.OrdinalIgnoreCase)).ToList();
            if (pinned.Count > 0)
                items.Add(new PreflightItem("Pinned", $"{pinned.Count} always-on files", string.Join(", ", pinned.Take(4).Select(item => item.Name))));

            foreach (var group in BuildGroups().Where(item => item.Load && BuildReleases(item).Count > 1))
                items.Add(new PreflightItem("Resolved", group.Name, $"{BuildReleases(group).Count} releases found; one release will load with its companion files."));

            if (_documentResult != null && !string.IsNullOrEmpty(_launchDocument))
            {
                foreach (var match in _documentResult.Matches.Where(item => item.Status == "Missing"))
                    items.Add(new PreflightItem("Missing", match.Requirement.Name, match.Note));
                foreach (var match in _documentResult.Matches.Where(item => item.Status == "Closest"))
                    items.Add(new PreflightItem("Closest", match.Requirement.Name, match.Note));
            }

            return items;
        }

        private string NextPresetName(string suggested)
        {
            var name = string.IsNullOrWhiteSpace(suggested) ? "Preset" : suggested.Trim();
            if (!_settings.Presets.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                return name;

            for (var number = 2; ; number++)
            {
                var candidate = name + " " + number;
                if (!_settings.Presets.Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                    return candidate;
            }
        }

        private static ImportedPreset ParsePresetExport(string text)
        {
            var preset = new ImportedPreset();
            var inPlugins = false;
            var inFolders = false;
            foreach (var line in (text ?? string.Empty).Replace("\r", string.Empty).Split('\n'))
            {
                if (line.StartsWith("Name: ", StringComparison.OrdinalIgnoreCase))
                    preset.Name = line.Substring(6).Trim();
                else if (line.StartsWith("Icon: ", StringComparison.OrdinalIgnoreCase))
                    preset.Icon = line.Substring(6).Trim();
                else if (line.StartsWith("Description: ", StringComparison.OrdinalIgnoreCase))
                    preset.Description = line.Substring(13).Trim();
                else if (line.Trim().Equals("Plugins:", StringComparison.OrdinalIgnoreCase))
                {
                    inPlugins = true;
                    inFolders = false;
                }
                else if (line.Trim().Equals("Project folders:", StringComparison.OrdinalIgnoreCase))
                {
                    inFolders = true;
                    inPlugins = false;
                }
                else if (inFolders && line.StartsWith("  ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(line.Trim()))
                    preset.ProjectFolders.Add(line.Trim());
                else if (inPlugins && line.StartsWith("  ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(line.Trim()))
                    preset.PluginPaths.Add(line.Trim());
            }
            return preset;
        }

        private string RenderPreflight()
        {
            var items = BuildPreflightItems();
            var rows = string.Join("", items.Select(item => $@"
<tr class='{Attr(item.Status.ToLowerInvariant())}'><td><strong>{H(item.Status)}</strong></td><td>{H(item.Title)}</td><td>{H(item.Detail)}</td></tr>"));
            var active = _candidates.Count(item => item.Load);
            var groups = BuildGroups().Count(item => item.Load);

            return $@"
<div class='manual'>
  <header class='manual-head'>
    <div>
      <a class='back' href='/manual'>Back</a>
      <h1>Preflight</h1>
      <div class='manual-meta'>{groups} plugin groups / {active} files / {H(_launchLabel)}</div>
    </div>
    <div class='manual-actions'><a href='/manual'>Adjust</a><a class='fill' href='/preflight-launch'>Launch</a></div>
  </header>
  <section class='preflight-summary'>
    <div><span>Selection</span><strong>{active}</strong><em>managed files</em></div>
    <div><span>Pinned</span><strong>{_settings.PinnedPluginPaths.Count}</strong><em>always on</em></div>
    <div><span>Scan changes</span><strong>{_settings.LastScanChanges.Count}</strong><em>since last scan</em></div>
  </section>
  <div class='table-wrap preflight-table'><table><thead><tr><th>Status</th><th>Item</th><th>Detail</th></tr></thead><tbody>{rows}</tbody></table></div>
  <details class='review'><summary>Preset startup times</summary>{RenderPresetTimingTable()}</details>
</div>";
        }

        private string RenderHistory()
        {
            return $@"
<div class='manual history-page'>
  <header class='history-head'>
    <a class='history-back' href='/home' title='Back' aria-label='Back'>&#8592;</a>
    <div class='history-title'><h1>Preset startup times</h1><div class='manual-meta'>Cold Grasshopper startup time and included managed plugins.</div></div>
  </header>
  <section class='benchmark preset-timing-panel'>
    <header class='benchmark-head'><div><span>Startup measurements</span><strong>Grasshopper presets</strong><em>Only completed cold starts display a time. Start Rhino without opening Grasshopper before measuring.</em></div></header>
    <div class='benchmark-ranking'>{RenderPresetTimingTable()}</div>
  </section>
</div>";
        }

        private string RenderPresetTimingTable()
        {
            var valid = (_settings.LaunchHistory ?? new List<LaunchRecord>())
                .Where(record => record != null &&
                    record.MeasurementVersion >= 2 &&
                    record.IsColdStart &&
                    record.CanvasReadyMilliseconds > 0 &&
                    string.Equals(record.Status, "Canvas ready", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var groups = BuildGroups();
            var grasshopperRunning = LaunchTracker.IsGrasshopperRunning();
            var timingRows = new List<PresetTimingRow>
            {
                new PresetTimingRow
                {
                    Name = "Basics",
                    LaunchLabel = "Basics",
                    PluginCount = 0,
                    MeasureUrl = "/basics"
                },
                new PresetTimingRow
                {
                    Name = "All plugins",
                    LaunchLabel = "All plugins",
                    PluginCount = groups.Count,
                    MeasureUrl = "/all"
                }
            };

            timingRows.AddRange(_settings.Presets.Select(preset => new PresetTimingRow
            {
                Name = preset.Name,
                IconMarkup = PresetIconMarkup(PresetIcon(preset)),
                LaunchLabel = "Preset / " + preset.Name,
                PluginCount = groups.Count(group => group.Variants.Any(candidate =>
                    preset.PluginPaths.Contains(candidate.OriginalPath, StringComparer.OrdinalIgnoreCase))),
                MeasureUrl = "/apply-preset?name=" + Url(preset.Name) + "&launch=1"
            }));

            var rows = string.Join("", timingRows.Select(row =>
            {
                var samples = valid.Where(record => string.Equals(record.Label, row.LaunchLabel, StringComparison.OrdinalIgnoreCase)).ToList();
                var milliseconds = MedianMilliseconds(samples);
                var time = milliseconds > 0
                    ? $"<strong>{FormatBenchmarkSeconds(milliseconds)}</strong>"
                    : grasshopperRunning
                        ? "<span class='timing-unavailable'>Restart Rhino to measure</span>"
                        : $"<a class='timing-measure' href='{Attr(row.MeasureUrl)}'>Measure now</a>";
                var icon = string.IsNullOrWhiteSpace(row.IconMarkup)
                    ? string.Empty
                    : row.IconMarkup;
                return $@"<tr><td><span class='timing-preset-name'>{icon}<strong>{H(row.Name)}</strong></span></td><td>{time}</td><td>{row.PluginCount}</td></tr>";
            }));

            return $"<table class='timing-table'><colgroup><col class='timing-name-column'><col class='timing-time-column'><col class='timing-count-column'></colgroup><thead><tr><th>Preset</th><th>Startup time</th><th>Plugins</th></tr></thead><tbody>{rows}</tbody></table>";
        }

        private static double MedianMilliseconds(IReadOnlyCollection<LaunchRecord> records)
        {
            if (records == null || records.Count == 0)
                return 0;

            var values = records.Select(record => (double)record.CanvasReadyMilliseconds).OrderBy(value => value).ToList();
            var middle = values.Count / 2;
            return values.Count % 2 == 0
                ? (values[middle - 1] + values[middle]) / 2d
                : values[middle];
        }

        private static string FormatBenchmarkSeconds(double milliseconds)
        {
            return (milliseconds / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " s";
        }

        private string RenderPluginDetails()
        {
            var group = BuildGroups().FirstOrDefault(item => string.Equals(item.Key, _detailKey, StringComparison.OrdinalIgnoreCase));
            if (group == null)
                return "<div class='manual'><header class='manual-head'><div><a class='back' href='/details-back'>Back</a><h1>Plugin not found</h1></div></header></div>";

            var releases = BuildReleases(group);
            var activeRelease = releases.FirstOrDefault(release => release.Load);
            var presets = _settings.Presets.Where(preset => preset.PluginPaths.Intersect(group.Variants.Select(item => item.OriginalPath), StringComparer.OrdinalIgnoreCase).Any()).ToList();
            var projectFolders = string.Join("", presets.SelectMany(item => item.ProjectFolders).Distinct(StringComparer.OrdinalIgnoreCase).Select(folder => $"<li>{H(folder)}</li>"));
            var releaseButtons = string.Join("", releases.Select(release =>
            {
                var kinds = string.Join(" + ", release.Variants.Select(item => DetailKindLabel(item.Kind)).Distinct(StringComparer.OrdinalIgnoreCase));
                return $@"<a class='release-choice {(release.Load ? "active" : "")}' href='/release?key={Url(Encode(group.Key))}&amp;release={Url(Encode(release.Key))}'>
  <span>{(release.Load ? "Selected" : "Available")}</span>
  <strong>{H(release.Version)}</strong>
  <em>{release.Variants.Count} {(release.Variants.Count == 1 ? "file" : "files")} / {H(kinds)}</em>
</a>";
            }));
            var fileSections = string.Join("", group.Variants
                .GroupBy(item => item.Kind, StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => KindOrder(item.Key))
                .Select(kindGroup => RenderPluginFileCategory(group, releases, kindGroup.Key, kindGroup.ToList())));
            var pinText = IsPinned(group) ? "Unpin" : "Pin always on";
            var categories = group.Variants.Select(item => item.Category)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var familyKinds = string.Join(" + ", group.Variants.Select(item => DetailKindLabel(item.Kind)).Distinct(StringComparer.OrdinalIgnoreCase));

            return $@"
<div class='manual plugin-details-page'>
  <header class='manual-head'>
    <div><a class='back' href='/details-back'>Back</a><h1>{H(group.Name)}</h1><div class='manual-meta'>{group.Variants.Count} files / {releases.Count} {(releases.Count == 1 ? "release" : "releases")} / {H(familyKinds)}</div></div>
    <div class='manual-actions'><a href='/pin?key={Url(Encode(group.Key))}&amp;return=details'>{pinText}</a><a class='fill' href='/toggle?key={Url(Encode(group.Key))}'>{(group.Load ? "Disable family" : "Enable family")}</a></div>
  </header>
  <section class='plugin-detail-head'><span class='mono-icon plugin-logo'>{PluginFamilyIconMarkup(group)}</span><div><strong>{H(activeRelease == null ? "No release selected" : "Version " + activeRelease.Version)}</strong><span>{H(categories.Count == 0 ? "No toolbar category reported" : string.Join(", ", categories))}</span></div></section>
  <section class='release-panel'><header><span>Installed versions</span><strong>Choose one release to load</strong></header><div class='release-choices'>{releaseButtons}</div></section>
  <section class='plugin-file-categories'>{fileSections}</section>
  <section class='detail-grid'><div><span>Used by presets</span><strong>{(presets.Count == 0 ? "None" : H(string.Join(", ", presets.Select(item => item.Name))))}</strong></div><div><span>Project folders</span><strong>{(string.IsNullOrWhiteSpace(projectFolders) ? "None linked" : "Linked through its presets")}</strong></div></section>
  {(string.IsNullOrWhiteSpace(projectFolders) ? string.Empty : $"<details class='review'><summary>Linked folders</summary><ul class='folder-list'>{projectFolders}</ul></details>")}
</div>";
        }

        private string RenderPluginFileCategory(PluginGroup group, IReadOnlyList<PluginRelease> releases, string kind, List<PluginCandidate> candidates)
        {
            var rows = string.Join("", candidates
                .OrderBy(item => item.ComponentName, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(item => ParseVersion(item.Version))
                .ThenBy(item => item.OriginalPath, StringComparer.OrdinalIgnoreCase)
                .Select(candidate =>
                {
                    var release = releases.First(item => item.Variants.Contains(candidate));
                    var displayName = candidate.Kind == "GHUSER"
                        ? FirstNonEmpty(candidate.ComponentName, Path.GetFileNameWithoutExtension(candidate.OriginalPath))
                        : Path.GetFileName(candidate.OriginalPath);
                    var category = candidate.Kind == "GHUSER"
                        ? FirstNonEmpty(candidate.SubCategory, candidate.Category, "Uncategorized")
                        : FirstNonEmpty(candidate.Category, "Plugin file");
                    var warning = PluginPolicy.GetLoadWarning(candidate.OriginalPath);
                    var blocked = !string.IsNullOrEmpty(warning);
                    var action = blocked
                        ? string.Empty
                        : release.Load
                        ? "<span class='file-selected'>Selected</span>"
                        : $"<a href='/release?key={Url(Encode(group.Key))}&amp;release={Url(Encode(release.Key))}'>Use version</a>";
                    return $@"<tr class='{(candidate.Load ? "active-file" : "")}'>
  <td><span class='file-status'>{(blocked ? "Blocked" : candidate.Load ? "Active" : "Disabled")}</span></td>
  <td><strong>{H(displayName)}</strong><small>{H(blocked ? warning : category)}</small></td>
  <td>{H(GetCandidateVersion(candidate, release))}</td>
  <td class='path-cell' title='{Attr(candidate.OriginalPath)}'>{H(candidate.OriginalPath)}</td>
  <td>{action}</td>
</tr>";
                }));

            return $@"
<section class='file-category'>
  <header><div><span>{H(kind)}</span><h2>{H(DetailKindLabel(kind))}</h2></div><strong>{candidates.Count}</strong></header>
  <div class='detail-file-table'><table><thead><tr><th>Status</th><th>File</th><th>Version</th><th>Path</th><th></th></tr></thead><tbody>{rows}</tbody></table></div>
</section>";
        }

        private static string DetailKindLabel(string kind)
        {
            return string.Equals(kind, "GHA", StringComparison.OrdinalIgnoreCase) ? "Grasshopper assemblies"
                : string.Equals(kind, "GHPY", StringComparison.OrdinalIgnoreCase) ? "Python components"
                : string.Equals(kind, "GHUSER", StringComparison.OrdinalIgnoreCase) ? "User objects"
                : FirstNonEmpty(kind, "Other files");
        }

        private string RenderScanChanges()
        {
            if (_settings.LastScanChanges.Count == 0)
                return "<div class='muted'>No recorded changes. Refresh scan to compare the current folders with the previous scan.</div>";

            return "<div class='scan-changes'>" + string.Join("", _settings.LastScanChanges.Select(change =>
                $"<div><strong>{H(change.Kind)}</strong><span>{H(change.PluginName)}</span><small>{H(change.Detail)}</small></div>")) + "</div>";
        }

        private sealed class ImportedPreset
        {
            public string Name { get; set; } = string.Empty;
            public string Icon { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
            public List<string> PluginPaths { get; } = new List<string>();
            public List<string> ProjectFolders { get; } = new List<string>();
        }

        private sealed class PresetTimingRow
        {
            public string Name { get; set; } = string.Empty;
            public string IconMarkup { get; set; } = string.Empty;
            public string LaunchLabel { get; set; } = string.Empty;
            public int PluginCount { get; set; }
            public string MeasureUrl { get; set; } = string.Empty;
        }

        private sealed class PreflightItem
        {
            public PreflightItem(string status, string title, string detail)
            {
                Status = status;
                Title = title;
                Detail = detail;
            }

            public string Status { get; }
            public string Title { get; }
            public string Detail { get; }
        }
    }
}
