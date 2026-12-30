using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Sieve.Models;

namespace Sieve.Services
{
    public static class SievePackageArchiveService
    {
        private const int MaximumPayloadFiles = 2000;
        private const long MaximumPayloadBytes = 450L * 1024 * 1024;
        private const int MaximumManifestBytes = 5 * 1024 * 1024;
        private const int MaximumArchiveEntries = MaximumPayloadFiles + 32;

        public static SievePackage CreateArchive(
            string destination,
            SieveSettings settings,
            IEnumerable<PluginCandidate> candidates)
        {
            return CreateArchive(destination, settings, candidates, requirePluginFiles: false);
        }

        public static SievePackage CreatePresetArchive(
            string destination,
            SievePreset preset,
            IEnumerable<PluginCandidate> candidates)
        {
            ArgumentNullException.ThrowIfNull(preset);
            var selection = new SieveSettings { Presets = new List<SievePreset> { preset } };
            return CreateArchive(destination, selection, candidates, requirePluginFiles: true);
        }

        private static SievePackage CreateArchive(
            string destination,
            SieveSettings settings,
            IEnumerable<PluginCandidate> candidates,
            bool requirePluginFiles)
        {
            var installed = (candidates ?? Enumerable.Empty<PluginCandidate>()).ToList();
            var package = SievePackageService.Create(settings, installed);
            var sourcePlans = new List<PayloadSourcePlan>();
            var referencesByPath = (settings?.Presets ?? new List<SievePreset>())
                .SelectMany((preset, index) => SievePackageService.DistinctPluginPaths(preset.PluginPaths)
                    .Zip(package.Presets[index].Plugins))
                .Concat(SievePackageService.DistinctPluginPaths(settings?.PinnedPluginPaths).Zip(package.PinnedPlugins))
                .ToLookup(pair => pair.First, pair => pair.Second, StringComparer.OrdinalIgnoreCase);
            var candidatesByPath = installed.ToLookup(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase);
            var unavailable = new List<string>();

            foreach (var references in referencesByPath)
            {
                var candidate = candidatesByPath[references.Key].FirstOrDefault();
                var mainFile = candidate == null ? string.Empty : FirstExistingPath(
                    candidate.OriginalPath, candidate.OriginalPath + PluginCandidate.DisabledSuffix);
                if (string.IsNullOrWhiteSpace(mainFile))
                {
                    if (requirePluginFiles)
                        unavailable.Add(Path.GetFileName(references.Key));
                    continue;
                }

                var payloadId = $"p{sourcePlans.Count + 1:0000}-{SafeSegment(candidate.Name, "plugin")}";
                var files = CollectPayloadFiles(candidate, mainFile, includeSiblingPlugins: !requirePluginFiles);
                if (files.Count == 0)
                    continue;

                var payload = new SievePackagePayload
                {
                    Id = payloadId,
                    Name = candidate.Name,
                    Kind = candidate.Kind,
                    InstallRoot = string.Equals(candidate.Kind, "GHUSER", StringComparison.OrdinalIgnoreCase)
                        ? "UserObjects"
                        : "Libraries",
                    EntryFile = Path.GetFileName(candidate.OriginalPath)
                };

                foreach (var source in files)
                {
                    var file = new FileInfo(source.SourcePath);
                    var archivePath = $"payloads/{payloadId}/{ToArchivePath(source.RelativePath)}";
                    payload.Files.Add(new SievePackagePayloadFile
                    {
                        ArchivePath = archivePath,
                        RelativePath = ToArchivePath(source.RelativePath),
                        Length = file.Length,
                        Sha256 = ComputeSha256(source.SourcePath)
                    });
                }

                package.Payloads.Add(payload);
                sourcePlans.Add(new PayloadSourcePlan { Payload = payload, Files = files });
                foreach (var reference in references)
                    reference.PayloadId = payloadId;
            }

            if (unavailable.Count > 0)
            {
                var names = string.Join(", ", unavailable.Take(5));
                if (unavailable.Count > 5)
                    names += $" and {unavailable.Count - 5} more";
                throw new InvalidDataException($"Scan or reinstall the missing preset files before exporting: {names}.");
            }

            ValidatePayloadLimits(package);
            WriteArchive(destination, package, sourcePlans);
            return package;
        }

        public static SievePackage ReadPackage(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                throw new FileNotFoundException("The Sieve package was not found.", path);
            if (file.Length > SievePackageService.MaximumPackageBytes)
                throw new InvalidDataException("The package is larger than the 500 MB safety limit.");

            if (!LooksLikeZip(path))
            {
                if (file.Length > MaximumManifestBytes)
                    throw new InvalidDataException("The preset-only package manifest is too large.");
                return SievePackageService.Deserialize(File.ReadAllText(path, Encoding.UTF8));
            }

            using var stream = File.OpenRead(path);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            if (archive.Entries.Count > MaximumArchiveEntries)
                throw new InvalidDataException("The package contains too many archive entries.");
            var manifestEntry = archive.GetEntry("manifest.json")
                ?? throw new InvalidDataException("The package manifest is missing.");
            if (manifestEntry.Length > MaximumManifestBytes)
                throw new InvalidDataException("The package manifest is too large.");
            using var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8, true);
            var package = SievePackageService.Deserialize(reader.ReadToEnd());
            ValidatePayloadLimits(package);
            return package;
        }

        public static PayloadInstallResult InstallPayloads(string archivePath, SievePackage package)
        {
            return InstallPayloads(
                archivePath,
                package,
                GrasshopperPaths.GetUserFolder("Libraries"),
                GrasshopperPaths.GetUserFolder("UserObjects"));
        }

        internal static PayloadInstallResult InstallPayloads(
            string archivePath,
            SievePackage package,
            string librariesRoot,
            string userObjectsRoot)
        {
            var result = new PayloadInstallResult();
            if (package?.Payloads == null || package.Payloads.Count == 0)
                return result;
            if (!LooksLikeZip(archivePath))
                throw new InvalidDataException("This package declares plugin files but is not a valid ZIP bundle.");

            ValidatePayloadLimits(package);
            var packageId = SafeSegment(package.PackageId, string.Empty);
            if (string.IsNullOrWhiteSpace(packageId) ||
                !string.Equals(packageId, package.PackageId, StringComparison.Ordinal))
                throw new InvalidDataException("The package identifier is missing or unsafe.");

            using var stream = File.OpenRead(archivePath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            if (archive.Entries.Count > MaximumArchiveEntries)
                throw new InvalidDataException("The package contains too many archive entries.");
            var entries = archive.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
            var staged = new List<StagedPayload>();
            var committed = new List<StagedPayload>();
            try
            {
                foreach (var payload in package.Payloads)
                {
                    var payloadId = SafeSegment(payload.Id, string.Empty);
                    if (string.IsNullOrWhiteSpace(payloadId) ||
                        !string.Equals(payloadId, payload.Id, StringComparison.Ordinal))
                        throw new InvalidDataException("A plugin payload identifier is missing or unsafe.");
                    var root = GetInstallRoot(payload.InstallRoot, librariesRoot, userObjectsRoot);
                    var managedRoot = Path.Combine(root, "SieveManaged", packageId);
                    var destination = Path.Combine(managedRoot, payloadId);
                    EnsureWithin(destination, managedRoot);

                    if (Directory.Exists(destination))
                    {
                        if (!PayloadMatchesInstalledFiles(destination, payload))
                            throw new IOException($"The managed plugin folder already exists with different files: {destination}");
                        result.PayloadsAlreadyInstalled++;
                        continue;
                    }

                    Directory.CreateDirectory(managedRoot);
                    var temporary = Path.Combine(managedRoot, "." + payloadId + ".import-" + Guid.NewGuid().ToString("N"));
                    EnsureWithin(temporary, managedRoot);
                    Directory.CreateDirectory(temporary);
                    var stagedPayload = new StagedPayload
                    {
                        Temporary = temporary,
                        Destination = destination,
                        Files = payload.Files
                    };
                    staged.Add(stagedPayload);
                    foreach (var file in payload.Files)
                    {
                        ValidatePayloadFile(file);
                        if (!entries.TryGetValue(file.ArchivePath, out var entry))
                            throw new InvalidDataException($"Package file is missing: {file.ArchivePath}");
                        if (entry.Length != file.Length)
                            throw new InvalidDataException($"Package file size does not match its manifest: {file.RelativePath}");

                        var target = Path.GetFullPath(Path.Combine(temporary, FromArchivePath(file.RelativePath)));
                        EnsureWithin(target, temporary);
                        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? temporary);
                        CopyArchiveEntry(entry, target, file.Length);
                        if (!string.Equals(ComputeSha256(target), file.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Package file hash verification failed: {file.RelativePath}");
                        result.FilesInstalled++;
                    }
                }

                foreach (var item in staged)
                {
                    foreach (var file in item.Files.Where(file => string.Equals(
                        Path.GetFileName(file.RelativePath), PluginPolicy.LeafVeinFileName, StringComparison.OrdinalIgnoreCase)))
                    {
                        var path = Path.Combine(item.Temporary, FromArchivePath(file.RelativePath));
                        var warning = PluginPolicy.GetLoadWarning(path, librariesRoot);
                        if (string.IsNullOrEmpty(warning))
                            continue;

                        File.Move(path, path + PluginCandidate.DisabledSuffix);
                        if (!result.LoadWarnings.Contains(warning))
                            result.LoadWarnings.Add(warning);
                    }
                }

                foreach (var item in staged)
                {
                    if (Directory.Exists(item.Destination))
                        throw new IOException("A managed plugin destination appeared during import: " + item.Destination);
                    Directory.Move(item.Temporary, item.Destination);
                    committed.Add(item);
                    result.PayloadsInstalled++;
                }
            }
            catch (Exception ex)
            {
                var rollbackErrors = new List<string>();
                foreach (var item in staged.Where(item => !committed.Contains(item)))
                {
                    TryDeleteDirectory(item.Temporary, rollbackErrors);
                }
                for (var index = committed.Count - 1; index >= 0; index--)
                    TryDeleteDirectory(committed[index].Destination, rollbackErrors);

                if (rollbackErrors.Count > 0)
                    throw new IOException(ex.Message + " Package rollback also needs attention: " + string.Join("; ", rollbackErrors), ex);
                throw;
            }

            return result;
        }

        private static void WriteArchive(string destination, SievePackage package, IReadOnlyCollection<PayloadSourcePlan> plans)
        {
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    var manifest = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                    using (var writer = new StreamWriter(manifest.Open(), new UTF8Encoding(false)))
                        writer.Write(SievePackageService.Serialize(package));

                    foreach (var plan in plans)
                    {
                        foreach (var source in plan.Files)
                        {
                            var manifestFile = plan.Payload.Files.First(file =>
                                string.Equals(file.RelativePath, ToArchivePath(source.RelativePath), StringComparison.Ordinal));
                            archive.CreateEntryFromFile(source.SourcePath, manifestFile.ArchivePath, CompressionLevel.Optimal);
                        }
                    }
                }

                File.Move(temporary, destination, true);
            }
            catch
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
                throw;
            }
        }

        private static List<PayloadSourceFile> CollectPayloadFiles(
            PluginCandidate candidate,
            string mainFile,
            bool includeSiblingPlugins)
        {
            var folder = Path.GetDirectoryName(mainFile) ?? string.Empty;
            var root = candidate.SourceRoot ?? string.Empty;
            var includeFolder = !string.Equals(candidate.Kind, "GHUSER", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(folder) &&
                !string.IsNullOrWhiteSpace(root) &&
                !PathsEqual(folder, root);
            var files = includeFolder
                ? EnumerateFilesWithoutReparsePoints(folder).ToList()
                : new List<string> { mainFile };
            var result = new Dictionary<string, PayloadSourceFile>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in files.Where(File.Exists))
            {
                var isMain = string.Equals(file, mainFile, StringComparison.OrdinalIgnoreCase);
                if (!isMain && !includeSiblingPlugins && PluginPolicy.IsLoadableExtension(file))
                    continue;

                var relative = isMain ? Path.GetFileName(candidate.OriginalPath)
                    : includeFolder ? Path.GetRelativePath(folder, file) : Path.GetFileName(file);
                result[file] = new PayloadSourceFile { SourcePath = file, RelativePath = relative };
            }

            if (!result.ContainsKey(mainFile))
            {
                result[mainFile] = new PayloadSourceFile
                {
                    SourcePath = mainFile,
                    RelativePath = Path.GetFileName(candidate.OriginalPath)
                };
            }

            if (!includeFolder && !string.Equals(candidate.Kind, "GHUSER", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var dependency in FindSiblingAssemblyDependencies(mainFile, folder))
                {
                    result[dependency] = new PayloadSourceFile
                    {
                        SourcePath = dependency,
                        RelativePath = Path.GetFileName(dependency)
                    };
                }
            }

            if (!includeFolder && PluginPolicy.IsKnownLeafVeinBuild(candidate.OriginalPath))
            {
                var dependencies = new[]
                {
                    Path.Combine(folder, PluginPolicy.LeafVeinDependencyName),
                    Path.Combine(folder, "leafvein", PluginPolicy.LeafVeinDependencyName)
                };
                foreach (var dependency in dependencies.Where(File.Exists))
                {
                    result[dependency] = new PayloadSourceFile
                    {
                        SourcePath = dependency,
                        RelativePath = Path.GetRelativePath(folder, dependency)
                    };
                }
            }

            return result.Values.ToList();
        }

        private static IEnumerable<string> FindSiblingAssemblyDependencies(string entryFile, string folder)
        {
            if (string.IsNullOrEmpty(folder))
                yield break;

            var libraries = Directory.EnumerateFiles(folder)
                .Where(file => string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase) &&
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                .ToLookup(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Enqueue(entryFile);
            while (pending.TryDequeue(out var path))
            {
                foreach (var name in ReadAssemblyReferences(path))
                {
                    foreach (var library in libraries[name])
                    {
                        if (!seen.Add(library))
                            continue;

                        yield return library;
                        pending.Enqueue(library);
                    }
                }
            }
        }

        private static IReadOnlyCollection<string> ReadAssemblyReferences(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var reader = new PEReader(stream);
                if (!reader.HasMetadata)
                    return Array.Empty<string>();

                var metadata = reader.GetMetadataReader();
                return metadata.AssemblyReferences
                    .Select(reference => metadata.GetString(metadata.GetAssemblyReference(reference).Name))
                    .ToList();
            }
            catch (BadImageFormatException)
            {
                return Array.Empty<string>();
            }
        }

        private static IEnumerable<string> EnumerateFilesWithoutReparsePoints(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                        yield return file;
                }
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(child);
                }
            }
        }

        private static void ValidatePayloadLimits(SievePackage package)
        {
            package.Payloads ??= new List<SievePackagePayload>();
            var files = package.Payloads.SelectMany(payload => payload?.Files ?? new List<SievePackagePayloadFile>()).ToList();
            if (files.Count > MaximumPayloadFiles)
                throw new InvalidDataException($"The package contains more than {MaximumPayloadFiles} plugin files.");
            if (files.Any(file => file == null || file.Length < 0))
                throw new InvalidDataException("The package contains invalid plugin file metadata.");
            long totalBytes = 0;
            foreach (var file in files)
            {
                if (file.Length > MaximumPayloadBytes ||
                    totalBytes > MaximumPayloadBytes - file.Length)
                    throw new InvalidDataException("The plugin payload is larger than the 450 MB safety limit.");
                totalBytes += file.Length;
            }
            foreach (var payload in package.Payloads)
            {
                if (payload == null)
                    throw new InvalidDataException("The package contains an invalid plugin payload.");
                payload.Files ??= new List<SievePackagePayloadFile>();
                foreach (var file in payload.Files)
                    ValidatePayloadFile(file);
            }
        }

        private static void ValidatePayloadFile(SievePackagePayloadFile file)
        {
            if (file == null ||
                !IsSafeRelativePath(file.RelativePath) ||
                !IsSafeArchivePath(file.ArchivePath) ||
                string.IsNullOrWhiteSpace(file.Sha256) ||
                file.Sha256.Length != 64)
                throw new InvalidDataException("The package contains an unsafe plugin file path or hash.");
        }

        private static bool PayloadMatchesInstalledFiles(string destination, SievePackagePayload payload)
        {
            var existingCount = EnumerateFilesWithoutReparsePoints(destination).Count();
            var matchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return existingCount == payload.Files.Count && payload.Files.All(file =>
            {
                var path = Path.GetFullPath(Path.Combine(destination, FromArchivePath(file.RelativePath)));
                EnsureWithin(path, destination);
                if (!File.Exists(path) &&
                    !path.EndsWith(PluginCandidate.DisabledSuffix, StringComparison.OrdinalIgnoreCase) &&
                    PluginPolicy.IsLoadableExtension(path))
                    path += PluginCandidate.DisabledSuffix;

                return matchedPaths.Add(path) && File.Exists(path) &&
                    new FileInfo(path).Length == file.Length &&
                    string.Equals(ComputeSha256(path), file.Sha256, StringComparison.OrdinalIgnoreCase);
            });
        }

        private static void CopyArchiveEntry(ZipArchiveEntry entry, string target, long expectedLength)
        {
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long remaining = expectedLength;
            while (remaining > 0)
            {
                var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0)
                    throw new InvalidDataException($"Package file ended early: {entry.FullName}");
                output.Write(buffer, 0, read);
                remaining -= read;
            }

            if (input.ReadByte() != -1)
                throw new InvalidDataException($"Package file is larger than its manifest: {entry.FullName}");
        }

        private static string GetInstallRoot(string installRoot, string librariesRoot, string userObjectsRoot)
        {
            if (string.Equals(installRoot, "Libraries", StringComparison.OrdinalIgnoreCase))
                return librariesRoot;
            if (string.Equals(installRoot, "UserObjects", StringComparison.OrdinalIgnoreCase))
                return userObjectsRoot;
            throw new InvalidDataException("The package requests an unsupported plugin installation root.");
        }

        private static void EnsureWithin(string path, string root)
        {
            var fullPath = Path.GetFullPath(path);
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The package attempted to write outside its managed plugin folder.");
        }

        private static bool IsSafeRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
                return false;
            var normalized = FromArchivePath(path);
            return normalized.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar })
                .All(part => !string.IsNullOrWhiteSpace(part) && part != "." && part != "..");
        }

        private static bool IsSafeArchivePath(string path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                !path.StartsWith("/", StringComparison.Ordinal) &&
                !path.Contains("\\", StringComparison.Ordinal) &&
                path.Split('/').All(part => !string.IsNullOrWhiteSpace(part) && part != "." && part != "..");
        }

        private static bool LooksLikeZip(string path)
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 4)
                return false;
            return stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
        }

        private static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream));
        }

        private static string SafeSegment(string value, string fallback)
        {
            var safe = new string((value ?? string.Empty)
                .Where(character => char.IsLetterOrDigit(character) || character == '-' || character == '_' || character == '.')
                .Take(64)
                .ToArray())
                .Trim('.');
            return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
        }

        private static string FirstExistingPath(params string[] paths)
        {
            return paths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path)) ?? string.Empty;
        }

        private static string ToArchivePath(string path)
        {
            return (path ?? string.Empty).Replace('\\', '/');
        }

        private static string FromArchivePath(string path)
        {
            return (path ?? string.Empty).Replace('/', Path.DirectorySeparatorChar);
        }

        private static bool PathsEqual(string left, string right)
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDeleteDirectory(string path, ICollection<string> errors)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch (Exception ex)
            {
                errors.Add(Path.GetFileName(path) + ": " + ex.Message);
            }
        }

        private sealed class PayloadSourcePlan
        {
            public SievePackagePayload Payload { get; set; }
            public List<PayloadSourceFile> Files { get; set; }
        }

        private sealed class PayloadSourceFile
        {
            public string SourcePath { get; set; }
            public string RelativePath { get; set; }
        }

        private sealed class StagedPayload
        {
            public string Temporary { get; set; }
            public string Destination { get; set; }
            public IReadOnlyCollection<SievePackagePayloadFile> Files { get; set; }
        }
    }

    public sealed class PayloadInstallResult
    {
        public int PayloadsInstalled { get; set; }
        public int PayloadsAlreadyInstalled { get; set; }
        public int FilesInstalled { get; set; }
        public List<string> LoadWarnings { get; } = new List<string>();
    }
}
