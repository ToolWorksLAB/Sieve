using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Sieve.Models;

namespace Sieve.Services
{
    public static class SievePackageService
    {
        public const int CurrentFormatVersion = 2;
        public const long MaximumPackageBytes = 500L * 1024 * 1024;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public static SievePackage Create(SieveSettings settings, IEnumerable<PluginCandidate> candidates)
        {
            var installed = (candidates ?? Enumerable.Empty<PluginCandidate>()).ToList();
            var package = new SievePackage
            {
                FormatVersion = CurrentFormatVersion,
                PackageId = Guid.NewGuid().ToString("N"),
                ExportedUtc = DateTime.UtcNow.ToString("O")
            };

            foreach (var preset in settings?.Presets ?? new List<SievePreset>())
            {
                package.Presets.Add(new SievePackagePreset
                {
                    Name = preset.Name,
                    Icon = preset.Icon,
                    Description = preset.Description,
                    Plugins = DistinctPluginPaths(preset.PluginPaths)
                        .Select(path => CreatePluginReference(path, installed))
                        .ToList()
                });
            }

            package.PinnedPlugins = DistinctPluginPaths(settings?.PinnedPluginPaths)
                .Select(path => CreatePluginReference(path, installed))
                .ToList();

            return package;
        }

        internal static IEnumerable<string> DistinctPluginPaths(IEnumerable<string> paths)
        {
            return (paths ?? Enumerable.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        public static string Serialize(SievePackage package)
        {
            return JsonSerializer.Serialize(package, JsonOptions);
        }

        public static SievePackage Deserialize(string json)
        {
            var package = JsonSerializer.Deserialize<SievePackage>(json ?? string.Empty, JsonOptions)
                ?? throw new InvalidDataException("The package is empty.");
            Validate(package);
            return package;
        }

        public static SievePackageImportResult Import(
            SievePackage package,
            SieveSettings settings,
            IEnumerable<PluginCandidate> candidates)
        {
            Validate(package);
            settings.Presets ??= new List<SievePreset>();
            settings.PinnedPluginPaths ??= new List<string>();
            var installed = (candidates ?? Enumerable.Empty<PluginCandidate>()).ToList();
            var installedPayloads = package.Payloads.Count == 0 ? null : installed
                .Select(candidate => new { Candidate = candidate, Payload = GrasshopperPaths.GetPortablePayload(candidate.OriginalPath) })
                .Where(item => item.Payload != null && string.Equals(Path.GetFileName(item.Payload.ArchiveKey),
                    package.PackageId, StringComparison.OrdinalIgnoreCase))
                .ToLookup(item => Path.GetFileName(item.Payload.Directory), item => item.Candidate, StringComparer.OrdinalIgnoreCase);
            var result = new SievePackageImportResult();

            foreach (var source in (package.Presets ?? new List<SievePackagePreset>()).Where(item => item != null))
            {
                var paths = new List<string>();
                foreach (var reference in (source.Plugins ?? new List<SievePackagePluginReference>()).Where(item => item != null))
                {
                    var candidate = FindCandidate(reference, installed, installedPayloads);
                    if (candidate == null)
                    {
                        result.PluginReferencesMissing++;
                        AddMissing(result, reference);
                        continue;
                    }

                    paths.Add(candidate.OriginalPath);
                    result.PluginReferencesMapped++;
                }

                settings.Presets.Add(new SievePreset
                {
                    Name = NextPresetName(settings.Presets, source.Name),
                    Icon = source.Icon ?? string.Empty,
                    Description = source.Description ?? string.Empty,
                    PluginPaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                });
                result.PresetsImported++;
            }

            foreach (var reference in (package.PinnedPlugins ?? new List<SievePackagePluginReference>()).Where(item => item != null))
            {
                var candidate = FindCandidate(reference, installed, installedPayloads);
                if (candidate == null)
                {
                    result.PluginReferencesMissing++;
                    AddMissing(result, reference);
                    continue;
                }

                if (!settings.PinnedPluginPaths.Contains(candidate.OriginalPath, StringComparer.OrdinalIgnoreCase))
                    settings.PinnedPluginPaths.Add(candidate.OriginalPath);
                result.PinnedPluginsMapped++;
            }

            settings.PinnedPluginPaths = settings.PinnedPluginPaths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return result;
        }

        private static void Validate(SievePackage package)
        {
            if (!string.Equals(package.Format, "sieve-package", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("This is not a Sieve package.");
            if (package.FormatVersion < 1)
                throw new InvalidDataException("The package format version is missing.");
            if (package.FormatVersion > CurrentFormatVersion)
                throw new InvalidDataException($"This package requires a newer Sieve version (format {package.FormatVersion}).");
            package.Presets ??= new List<SievePackagePreset>();
            package.PinnedPlugins ??= new List<SievePackagePluginReference>();
            package.Payloads ??= new List<SievePackagePayload>();
        }

        private static SievePackagePluginReference CreatePluginReference(string path, IReadOnlyCollection<PluginCandidate> installed)
        {
            var candidate = installed.FirstOrDefault(item =>
                string.Equals(item.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
            if (candidate != null)
            {
                return new SievePackagePluginReference
                {
                    Name = candidate.Name,
                    FileName = Path.GetFileName(candidate.OriginalPath),
                    AssemblyName = candidate.AssemblyName,
                    Version = candidate.Version,
                    Kind = candidate.Kind
                };
            }

            return new SievePackagePluginReference
            {
                Name = Path.GetFileNameWithoutExtension(path),
                FileName = Path.GetFileName(path),
                Kind = Path.GetExtension(path).TrimStart('.').ToUpperInvariant()
            };
        }

        private static PluginCandidate FindCandidate(
            SievePackagePluginReference reference,
            IReadOnlyCollection<PluginCandidate> installed,
            ILookup<string, PluginCandidate> installedPayloads)
        {
            if (reference == null)
                return null;

            var hasPayload = installedPayloads != null && !string.IsNullOrWhiteSpace(reference.PayloadId);
            var candidates = hasPayload ? installedPayloads[reference.PayloadId] : installed;
            return candidates
                .Where(candidate => KindMatches(reference, candidate))
                .Select(candidate => new
                {
                    Candidate = candidate,
                    Score = MatchScore(reference, candidate),
                    PayloadFile = hasPayload && string.Equals(reference.FileName, Path.GetFileName(candidate.OriginalPath),
                        StringComparison.OrdinalIgnoreCase),
                    ExactVersion = string.Equals(reference.Version, candidate.Version, StringComparison.OrdinalIgnoreCase)
                })
                .Where(match => match.Score < int.MaxValue)
                .OrderByDescending(match => match.PayloadFile)
                .ThenBy(match => match.Score)
                .ThenByDescending(match => match.ExactVersion)
                .ThenBy(match => match.Candidate.IsDisabled)
                .ThenBy(match => match.Candidate.OriginalPath.Length)
                .ThenBy(match => match.Candidate.OriginalPath, StringComparer.OrdinalIgnoreCase)
                .Select(match => match.Candidate)
                .FirstOrDefault();
        }

        private static bool KindMatches(SievePackagePluginReference reference, PluginCandidate candidate)
        {
            return string.IsNullOrWhiteSpace(reference.Kind) ||
                string.Equals(reference.Kind, candidate.Kind, StringComparison.OrdinalIgnoreCase);
        }

        private static int MatchScore(SievePackagePluginReference reference, PluginCandidate candidate)
        {
            if (!string.IsNullOrWhiteSpace(reference.AssemblyName) &&
                string.Equals(reference.AssemblyName, candidate.AssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (!string.IsNullOrWhiteSpace(reference.FileName) &&
                string.Equals(reference.FileName, Path.GetFileName(candidate.OriginalPath), StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(reference.Name) &&
                string.Equals(reference.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }

            return int.MaxValue;
        }

        private static string NextPresetName(IEnumerable<SievePreset> presets, string suggested)
        {
            var existing = new HashSet<string>(
                (presets ?? Enumerable.Empty<SievePreset>()).Select(preset => preset.Name),
                StringComparer.OrdinalIgnoreCase);
            var name = string.IsNullOrWhiteSpace(suggested) ? "Imported preset" : suggested.Trim();
            if (!existing.Contains(name))
                return name;

            for (var number = 2; ; number++)
            {
                var candidate = name + " " + number;
                if (!existing.Contains(candidate))
                    return candidate;
            }
        }

        private static void AddMissing(SievePackageImportResult result, SievePackagePluginReference reference)
        {
            var label = FirstNonEmpty(reference.Name, reference.AssemblyName, reference.FileName, "Unknown plugin");
            if (!result.MissingPlugins.Contains(label, StringComparer.OrdinalIgnoreCase))
                result.MissingPlugins.Add(label);
        }

        private static string FirstNonEmpty(params string[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }
    }
}
