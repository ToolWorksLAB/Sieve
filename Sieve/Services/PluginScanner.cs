using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using Sieve.Models;

namespace Sieve.Services
{
    public sealed class PluginScanner
    {
        private const int MaximumScanFiles = 100000;
        private const long MaximumMetadataFileBytes = 128L * 1024 * 1024;

        public void PopulateMissingAssemblyNames(IEnumerable<PluginCandidate> candidates)
        {
            foreach (var candidate in candidates ?? Enumerable.Empty<PluginCandidate>())
            {
                if (!string.Equals(candidate.Kind, "GHA", StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrWhiteSpace(candidate.AssemblyName))
                {
                    continue;
                }

                candidate.AssemblyName = GetAssemblyName(FirstExistingPath(candidate.CurrentPath, candidate.OriginalPath));
            }
        }

        public void RefreshIcons(IReadOnlyCollection<PluginCandidate> candidates)
        {
            foreach (var candidate in candidates)
                candidate.IconDataUrl = ReadIcon(FirstExistingPath(candidate.CurrentPath, candidate.OriginalPath), candidate.OriginalPath);
            KeepOneUserObjectIcon(candidates);
        }

        private static string ReadIcon(string currentPath, string originalPath)
        {
            return string.Equals(Path.GetExtension(originalPath), ".ghuser", StringComparison.OrdinalIgnoreCase)
                ? EmbeddedIconReader.ReadUserObjectDataUrl(currentPath)
                : EmbeddedIconReader.ReadPngDataUrl(currentPath, Path.GetFileNameWithoutExtension(originalPath));
        }

        public void ReclassifyCachedUserObjects(IEnumerable<PluginCandidate> candidates)
        {
            foreach (var candidate in candidates ?? Enumerable.Empty<PluginCandidate>())
            {
                if (!string.Equals(candidate.Kind, "GHUSER", StringComparison.OrdinalIgnoreCase) ||
                    (!IsGenericUserObjectCategory(candidate.Category) && !IsGenericUserObjectCategory(candidate.Name)))
                {
                    continue;
                }

                var inferred = InferUserObjectGroupName(candidate.OriginalPath, candidate.SourceRoot);
                if (IsGenericUserObjectCategory(inferred))
                    continue;

                candidate.Name = inferred;
                candidate.Category = inferred;
            }
        }

        public IReadOnlyList<string> GetDefaultRoots()
        {
            return GetDefaultRootOptions()
                .Where(Directory.Exists)
                .ToList();
        }

        public IReadOnlyList<string> GetDefaultRootOptions()
        {
            var roots = new List<string>();
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                AddIfNotEmpty(roots, GrasshopperPaths.GetUserFolder("Libraries"));
                AddIfNotEmpty(roots, GrasshopperPaths.GetUserFolder("UserObjects"));
                AddRhinoVersionedRoots(roots, appData, "McNeel", "Rhinoceros");
                AddRhinoVersionedRoots(roots, programData, "McNeel", "Rhinoceros");
            }
            else
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var mcneel = GrasshopperPaths.MacRhinoDataDirectory;
                AddIfNotEmpty(roots, Path.Combine(home, "Library", "Application Support", "Grasshopper", "Libraries"));
                AddIfNotEmpty(roots, Path.Combine(home, "Library", "Application Support", "Grasshopper", "UserObjects"));
                foreach (var profile in GrasshopperPaths.GetMacGrasshopperProfiles())
                {
                    AddIfNotEmpty(roots, Path.Combine(profile, "Libraries"));
                    AddIfNotEmpty(roots, Path.Combine(profile, "UserObjects"));
                }
                AddIfNotEmpty(roots, Path.Combine(mcneel, "8.0", "Plug-ins"));
                AddIfNotEmpty(roots, Path.Combine(mcneel, "7.0", "Plug-ins"));
                AddIfNotEmpty(roots, Path.Combine(mcneel, "packages", "8.0"));
                AddIfNotEmpty(roots, Path.Combine(mcneel, "packages", "7.0"));
            }

            return roots.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path)
                .ToList();
        }

        public IReadOnlyList<PluginCandidate> Scan(IEnumerable<string> customRoots)
        {
            var roots = GetDefaultRoots()
                .Concat(customRoots ?? Enumerable.Empty<string>())
                .ToList();
            return ScanRoots(roots, null, CancellationToken.None);
        }

        public IReadOnlyList<PluginCandidate> ScanRoots(
            IEnumerable<string> selectedRoots,
            Action<ScanProgressState> report,
            CancellationToken cancellationToken)
        {
            var roots = (selectedRoots ?? Enumerable.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var candidates = new Dictionary<string, PluginCandidate>(StringComparer.OrdinalIgnoreCase);
            var files = new List<(string Path, string Root)>();
            var discoveredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var rootIndex = 0; rootIndex < roots.Count; rootIndex++)
            {
                var root = roots[rootIndex];
                foreach (var path in EnumerateLoadableFiles(root, directory =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    report?.Invoke(new ScanProgressState
                    {
                        Phase = "Discovering",
                        Message = $"Searching folder {rootIndex + 1} of {roots.Count}",
                        CurrentPath = directory,
                        Percent = roots.Count == 0 ? 0 : Math.Min(24, (int)Math.Round((rootIndex + 0.5) * 25d / roots.Count)),
                        FilesDiscovered = files.Count,
                        IsRunning = true
                    });
                }))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!discoveredPaths.Add(path))
                        continue;
                    if (files.Count >= MaximumScanFiles)
                        throw new InvalidDataException($"The scan exceeded Sieve's {MaximumScanFiles:N0}-file safety limit. Choose narrower plugin folders.");
                    files.Add((path, root));
                }
            }

            report?.Invoke(new ScanProgressState
            {
                Phase = "Reading plugins",
                Message = $"Found {files.Count} loadable files",
                Percent = files.Count == 0 ? 100 : 25,
                FilesDiscovered = files.Count,
                TotalFiles = files.Count,
                IsRunning = files.Count > 0
            });

            for (var index = 0; index < files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                var originalPath = PluginCandidate.NormalizeOriginalPath(file.Path);
                if (!candidates.ContainsKey(originalPath))
                    candidates[originalPath] = CreateCandidate(file.Path, originalPath, file.Root);

                report?.Invoke(new ScanProgressState
                {
                    Phase = "Reading plugins",
                    Message = $"Reading plugin {index + 1} of {files.Count}",
                    CurrentPath = originalPath,
                    Percent = 25 + (int)Math.Round((index + 1) * 73d / Math.Max(1, files.Count)),
                    FilesDiscovered = files.Count,
                    FilesProcessed = index + 1,
                    TotalFiles = files.Count,
                    IsRunning = true
                });
            }

            report?.Invoke(new ScanProgressState
            {
                Phase = "Finalizing",
                Message = $"Grouping {candidates.Count} plugin files",
                Percent = 99,
                FilesDiscovered = files.Count,
                FilesProcessed = files.Count,
                TotalFiles = files.Count,
                IsRunning = true
            });

            KeepOneUserObjectIcon(candidates.Values);
            return candidates.Values
                .OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>User objects show as one plugin, so one icon does; hundreds would bloat the settings file.</summary>
        private static void KeepOneUserObjectIcon(IEnumerable<PluginCandidate> candidates)
        {
            var extra = candidates
                .Where(candidate => candidate.Kind == "GHUSER" && candidate.IconDataUrl.Length > 0)
                .GroupBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
                .SelectMany(group => group.OrderBy(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase).Skip(1));
            foreach (var candidate in extra)
                candidate.IconDataUrl = string.Empty;
        }

        private static PluginCandidate CreateCandidate(string currentPath, string originalPath, string sourceRoot)
        {
            var extension = Path.GetExtension(originalPath).ToLowerInvariant();
            var disabled = currentPath.EndsWith(PluginCandidate.DisabledSuffix, StringComparison.OrdinalIgnoreCase);
            var userObject = extension == ".ghuser" ? ReadUserObjectMetadata(currentPath, originalPath, sourceRoot) : null;

            return new PluginCandidate
            {
                OriginalPath = originalPath,
                CurrentPath = currentPath,
                Name = userObject?.GroupName ?? Path.GetFileNameWithoutExtension(originalPath),
                AssemblyName = extension == ".gha" ? GetAssemblyName(currentPath) : string.Empty,
                Version = GetVersion(currentPath, extension),
                Kind = extension.TrimStart('.').ToUpperInvariant(),
                SourceRoot = sourceRoot,
                Category = userObject?.Category ?? string.Empty,
                SubCategory = userObject?.SubCategory ?? string.Empty,
                ComponentName = userObject?.ComponentName ?? Path.GetFileNameWithoutExtension(originalPath),
                IconDataUrl = ReadIcon(currentPath, originalPath),
                Load = !disabled,
                IsDisabled = disabled,
                Warning = string.Empty
            };
        }

        private static UserObjectMetadata ReadUserObjectMetadata(string currentPath, string originalPath, string sourceRoot)
        {
            var componentName = string.Empty;
            var category = string.Empty;
            var subCategory = string.Empty;

            try
            {
                var file = File.Exists(currentPath) ? new FileInfo(currentPath) : null;
                var bytes = file != null && file.Length <= MaximumMetadataFileBytes
                    ? File.ReadAllBytes(currentPath)
                    : Array.Empty<byte>();
                var archiveXml = GhArchiveReader.TrySerializeXml(bytes);
                ReadArchiveMetadata(archiveXml, ref category, ref subCategory, ref componentName);

                var text = Encoding.UTF8.GetString(bytes);
                category = FirstNonEmpty(category, ExtractArchiveString(text, "Category", exactToken: true));
                subCategory = FirstNonEmpty(subCategory, ExtractArchiveString(text, "SubCategory", exactToken: false));
                componentName = FirstNonEmpty(
                    componentName,
                    ExtractArchiveString(text, "Name", exactToken: true),
                    ExtractArchiveString(text, "NickName", exactToken: true),
                    Path.GetFileNameWithoutExtension(originalPath));
            }
            catch
            {
                // Fall back to path/package inference below.
            }

            category = CleanMetadata(category);
            subCategory = CleanMetadata(subCategory);
            componentName = CleanMetadata(componentName);

            var inferred = InferUserObjectGroupName(originalPath, sourceRoot);
            var groupName = IsGenericUserObjectCategory(category)
                ? FirstNonEmpty(inferred, "User Objects")
                : category;
            if (IsGenericUserObjectCategory(groupName) && !IsGenericUserObjectCategory(inferred))
                groupName = inferred;
            category = groupName;

            return new UserObjectMetadata
            {
                GroupName = groupName,
                Category = category,
                SubCategory = subCategory,
                ComponentName = string.IsNullOrWhiteSpace(componentName) ? Path.GetFileNameWithoutExtension(originalPath) : componentName
            };
        }

        private static void ReadArchiveMetadata(
            string archiveXml,
            ref string category,
            ref string subCategory,
            ref string componentName)
        {
            if (string.IsNullOrWhiteSpace(archiveXml))
                return;

            try
            {
                var document = XDocument.Parse(archiveXml, LoadOptions.None);
                category = FirstNonEmpty(ReadNamedArchiveItem(document, "Category"), category);
                subCategory = FirstNonEmpty(ReadNamedArchiveItem(document, "SubCategory"), subCategory);
                componentName = FirstNonEmpty(
                    ReadNamedArchiveItem(document, "Name"),
                    ReadNamedArchiveItem(document, "NickName"),
                    componentName);
            }
            catch
            {
                // Some third-party user objects contain malformed optional metadata.
            }
        }

        private static string ReadNamedArchiveItem(XDocument document, string itemName)
        {
            return document
                .Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "item", StringComparison.OrdinalIgnoreCase))
                .Where(element => string.Equals(
                    element.Attributes().FirstOrDefault(attribute =>
                        string.Equals(attribute.Name.LocalName, "name", StringComparison.OrdinalIgnoreCase))?.Value,
                    itemName,
                    StringComparison.OrdinalIgnoreCase))
                .Select(element => element.Value?.Trim())
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        private static string ExtractArchiveString(string text, string token, bool exactToken)
        {
            var index = -1;
            var searchStart = 0;
            while (searchStart < text.Length)
            {
                index = text.IndexOf(token, searchStart, StringComparison.Ordinal);
                if (index < 0)
                    return string.Empty;

                var before = index == 0 ? '\0' : text[index - 1];
                var after = index + token.Length >= text.Length ? '\0' : text[index + token.Length];
                var insideLongerToken = exactToken && (char.IsLetterOrDigit(before) || char.IsLetterOrDigit(after));
                if (!insideLongerToken)
                    break;

                searchStart = index + token.Length;
            }

            var cursor = index + token.Length;
            while (cursor < text.Length && !IsMetadataValueCharacter(text[cursor]))
                cursor++;

            var start = cursor;
            while (cursor < text.Length && IsMetadataValueCharacter(text[cursor]))
                cursor++;

            return start < cursor ? text.Substring(start, cursor - start) : string.Empty;
        }

        private static bool IsMetadataValueCharacter(char value)
        {
            return value >= 32 && value <= 126;
        }

        private static string CleanMetadata(string value)
        {
            value = (value ?? string.Empty).Trim();
            foreach (var marker in new[] { "SubCategory", "Category", "NickName", "Description", "InstanceGuid", "BaseID", "Exposure", "Icon" })
            {
                var markerIndex = value.IndexOf(marker, StringComparison.Ordinal);
                if (markerIndex > 0)
                    value = value.Substring(0, markerIndex).Trim('.', ' ', '\t', '\r', '\n');
            }
            if (value.Length > 80)
                value = value.Substring(0, 80).Trim();
            return value;
        }

        private static string InferUserObjectGroupName(string originalPath, string sourceRoot)
        {
            var portable = GrasshopperPaths.GetPortablePayload(originalPath);
            if (portable != null)
                return portable.Name;

            var parts = originalPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToList();

            var packagesIndex = parts.FindIndex(part => string.Equals(part, "packages", StringComparison.OrdinalIgnoreCase));
            if (packagesIndex >= 0 && packagesIndex + 2 < parts.Count)
                return CleanUserObjectOwnerName(parts[packagesIndex + 2]);

            var librariesIndex = parts.FindIndex(part => string.Equals(part, "Libraries", StringComparison.OrdinalIgnoreCase));
            if (librariesIndex >= 0 && librariesIndex + 1 < parts.Count)
                return CleanUserObjectOwnerName(parts[librariesIndex + 1]);

            var userObjectsIndex = parts.FindIndex(part => string.Equals(part, "UserObjects", StringComparison.OrdinalIgnoreCase));
            if (userObjectsIndex >= 0 && userObjectsIndex + 1 < parts.Count - 1)
            {
                var bundleFolder = CleanUserObjectOwnerName(parts[userObjectsIndex + 1]);
                if (!IsGenericUserObjectCategory(bundleFolder))
                    return bundleFolder;
            }

            if (userObjectsIndex > 0 && !string.Equals(parts[userObjectsIndex - 1], "Grasshopper", StringComparison.OrdinalIgnoreCase))
                return CleanUserObjectOwnerName(parts[userObjectsIndex - 1]);

            return "User Objects";
        }

        private static string CleanUserObjectOwnerName(string value)
        {
            value = (value ?? string.Empty).Trim();
            var productMarker = Regex.Match(
                value,
                @"(?i)(?:[ _.-]*(?:grasshopper|user[ _.-]*objects?|ghusers?))");
            if (productMarker.Success && productMarker.Index > 0)
                value = value.Substring(0, productMarker.Index);

            value = Regex.Replace(value, @"(?i)[ _.-]*v?\d+(?:\.\d+)*[ _.-]*$", string.Empty);
            value = Regex.Replace(value, @"[_\-.]+", " ");
            value = Regex.Replace(value, @"\s+", " ").Trim();
            if (IsGenericUserObjectCategory(value))
                return "User Objects";

            return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant());
        }

        private static bool IsGenericUserObjectCategory(string value)
        {
            var normalized = Regex.Replace(value ?? string.Empty, @"[\s_\-.]+", string.Empty);
            return string.IsNullOrWhiteSpace(normalized) ||
                   string.Equals(normalized, "userobject", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "userobjects", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "ghuser", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "ghusers", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "sievemanaged", StringComparison.OrdinalIgnoreCase);
        }

        private static string FirstNonEmpty(params string[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        private static IEnumerable<string> EnumerateLoadableFiles(string root, Action<string> directoryVisited = null)
        {
            var pending = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Push(root);

            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                string fullDirectory;
                try
                {
                    fullDirectory = Path.GetFullPath(directory)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
                catch
                {
                    continue;
                }
                if (!visited.Add(fullDirectory))
                    continue;
                directoryVisited?.Invoke(directory);

                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateDirectories(directory).ToList();
                }
                catch
                {
                    children = Enumerable.Empty<string>();
                }

                foreach (var child in children)
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                    }
                    catch
                    {
                        // Skip inaccessible or disappearing folders.
                    }
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(directory).ToList();
                }
                catch
                {
                    files = Enumerable.Empty<string>();
                }

                foreach (var file in files)
                {
                    var pathToCheck = PluginCandidate.NormalizeOriginalPath(file);
                    if (PluginPolicy.IsManageablePath(pathToCheck))
                        yield return file;
                }
            }
        }

        private static string GetVersion(string path, string extension)
        {
            if (extension == ".ghpy")
                return string.Empty;

            try
            {
                if (File.Exists(path))
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(info.ProductVersion))
                        return info.ProductVersion;
                    if (!string.IsNullOrWhiteSpace(info.FileVersion))
                        return info.FileVersion;
                }
            }
            catch
            {
                return string.Empty;
            }

            try
            {
                if (File.Exists(path))
                    return AssemblyName.GetAssemblyName(path).Version?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }

            return string.Empty;
        }

        private static string GetAssemblyName(string path)
        {
            try
            {
                return File.Exists(path)
                    ? AssemblyName.GetAssemblyName(path).Name ?? string.Empty
                    : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string FirstExistingPath(params string[] paths)
        {
            return paths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path)) ?? string.Empty;
        }

        private static void AddRhinoVersionedRoots(List<string> roots, string baseFolder, params string[] segments)
        {
            var rhinoRoot = Path.Combine(new[] { baseFolder }.Concat(segments).ToArray());
            AddIfNotEmpty(roots, Path.Combine(rhinoRoot, "8.0", "Plug-ins"));
            AddIfNotEmpty(roots, Path.Combine(rhinoRoot, "7.0", "Plug-ins"));
            AddIfNotEmpty(roots, Path.Combine(rhinoRoot, "packages", "8.0"));
            AddIfNotEmpty(roots, Path.Combine(rhinoRoot, "packages", "7.0"));
        }

        private static void AddIfNotEmpty(List<string> roots, string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
                roots.Add(path);
        }

        private sealed class UserObjectMetadata
        {
            public string GroupName { get; set; } = string.Empty;
            public string Category { get; set; } = string.Empty;
            public string SubCategory { get; set; } = string.Empty;
            public string ComponentName { get; set; } = string.Empty;
        }
    }
}
