using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Sieve.Models;

namespace Sieve.Services
{
    public sealed class GrasshopperDocumentAnalyzer
    {
        public const int MaximumDocumentBytes = 128 * 1024 * 1024;
        private static readonly Regex AssemblyNamePattern = new Regex(@"([A-Za-z][A-Za-z0-9_. +\-]{1,80}),\s*Version=([0-9]+(?:\.[0-9]+){1,3})", RegexOptions.Compiled);
        private const int MaxEmbeddedClusterCount = 512;
        private const int MaxArchiveDepth = 16;
        private const int MaxEmbeddedClusterBytes = 32 * 1024 * 1024;
        private const long MaxTotalEmbeddedClusterBytes = 128L * 1024 * 1024;
        private const int MaxZipEntries = 1024;
        private const int MaxZipEntryBytes = 32 * 1024 * 1024;
        private const long MaxTotalZipBytes = 128L * 1024 * 1024;
        private static readonly HashSet<string> IgnoredAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Grasshopper",
            "GH_IO",
            "GH_Util",
            "BitmapComponent",
            "CurveComponents",
            "FieldComponents",
            "GalapagosComponents",
            "GhPython",
            "IOComponents",
            "Kangaroo2Component",
            "MathComponents",
            "RhinoCodePluginGH",
            "ScriptComponents",
            "SurfaceComponents",
            "TriangulationComponents",
            "VectorComponents",
            "XformComponents",
            "RhinoCommon",
            "System",
            "System.Core",
            "mscorlib",
            "netstandard"
        };

        public DocumentAnalysisResult Analyze(string fileName, byte[] bytes, IEnumerable<PluginCandidate> installedCandidates)
        {
            bytes ??= Array.Empty<byte>();
            if (bytes.Length > MaximumDocumentBytes)
                throw new InvalidDataException($"The Grasshopper document exceeds Sieve's {MaximumDocumentBytes / (1024 * 1024)} MB analysis limit.");

            var result = new DocumentAnalysisResult { FileName = fileName };
            var requirementMap = new Dictionary<string, DocumentPluginRequirement>(StringComparer.OrdinalIgnoreCase);
            var seenClusters = new HashSet<string>(StringComparer.Ordinal);
            var embeddedClusterCount = 0;
            long embeddedClusterBytes = 0;
            var usedStructuredArchive = ExtractArchiveRequirements(
                bytes,
                requirementMap,
                seenClusters,
                ref embeddedClusterCount,
                ref embeddedClusterBytes,
                0);

            if (!usedStructuredArchive)
                ExtractFallbackRequirements(ExtractReadableText(bytes), requirementMap);

            var requirements = requirementMap.Values
                .Where(requirement => !IgnoredAssemblies.Contains(requirement.Name))
                .OrderBy(requirement => requirement.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            result.Requirements.AddRange(requirements);
            result.Matches.AddRange(MatchRequirements(requirements, installedCandidates));

            if (!requirements.Any())
                result.Notes.Add("No external plugin signatures were found. This can happen with native-only files or heavily compressed/obfuscated archives.");

            if (!usedStructuredArchive)
                result.Notes.Add("GH_IO could not normalize the document, so Sieve used a conservative assembly-signature fallback.");

            if (embeddedClusterCount > 0)
                result.Notes.Add($"Scanned {embeddedClusterCount} embedded cluster archive{(embeddedClusterCount == 1 ? string.Empty : "s")} for additional library records.");

            return result;
        }

        private static bool ExtractArchiveRequirements(
            byte[] bytes,
            Dictionary<string, DocumentPluginRequirement> requirements,
            HashSet<string> seenClusters,
            ref int embeddedClusterCount,
            ref long embeddedClusterBytes,
            int depth)
        {
            if (depth > MaxArchiveDepth)
                return false;

            var archiveXml = GhArchiveReader.TrySerializeXml(bytes);
            if (string.IsNullOrWhiteSpace(archiveXml))
                return false;

            XDocument document;
            try
            {
                document = XDocument.Parse(archiveXml, LoadOptions.None);
            }
            catch
            {
                return false;
            }

            foreach (var library in document.Descendants().Where(element =>
                string.Equals(element.Name.LocalName, "chunk", StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string)element.Attribute("name"), "Library", StringComparison.OrdinalIgnoreCase)))
            {
                var assemblyFullName = ReadDirectItem(library, "AssemblyFullName");
                var displayName = ReadDirectItem(library, "Name");
                var assemblyVersion = ReadDirectItem(library, "AssemblyVersion");
                var displayVersion = ReadDirectItem(library, "Version");

                var assemblyMatch = AssemblyNamePattern.Match(assemblyFullName);
                var name = assemblyMatch.Success
                    ? Clean(assemblyMatch.Groups[1].Value)
                    : Clean(displayName);
                var version = assemblyMatch.Success
                    ? assemblyMatch.Groups[2].Value
                    : FirstNonEmpty(assemblyVersion, displayVersion);

                AddRequirement(requirements, name, version, Clean(displayName));
            }

            foreach (var clusterItem in document.Descendants().Where(element =>
                string.Equals(element.Name.LocalName, "item", StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string)element.Attribute("name"), "ClusterDocument", StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string)element.Attribute("type_name"), "gh_bytearray", StringComparison.OrdinalIgnoreCase)))
            {
                if (embeddedClusterCount >= MaxEmbeddedClusterCount)
                    break;

                var encoded = clusterItem.Value.Trim();
                if (string.IsNullOrWhiteSpace(encoded))
                    continue;
                var estimatedBytes = encoded.Length * 3L / 4L;
                if (estimatedBytes > MaxEmbeddedClusterBytes ||
                    embeddedClusterBytes > MaxTotalEmbeddedClusterBytes - estimatedBytes)
                    continue;

                embeddedClusterCount++;
                if (!seenClusters.Add(encoded))
                    continue;
                embeddedClusterBytes += estimatedBytes;

                try
                {
                    ExtractArchiveRequirements(
                        Convert.FromBase64String(encoded),
                        requirements,
                        seenClusters,
                        ref embeddedClusterCount,
                        ref embeddedClusterBytes,
                        depth + 1);
                }
                catch (FormatException)
                {
                    // A malformed embedded cluster must not invalidate the document's main library table.
                }
            }

            return true;
        }

        private static string ReadDirectItem(XElement chunk, string itemName)
        {
            var items = chunk.Elements().FirstOrDefault(element =>
                string.Equals(element.Name.LocalName, "items", StringComparison.OrdinalIgnoreCase));
            if (items == null)
                return string.Empty;

            var item = items.Elements().FirstOrDefault(element =>
                string.Equals(element.Name.LocalName, "item", StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string)element.Attribute("name"), itemName, StringComparison.OrdinalIgnoreCase));
            return item?.Value?.Trim() ?? string.Empty;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        private static string ExtractReadableText(byte[] bytes)
        {
            var parts = new List<string>
            {
                Encoding.UTF8.GetString(bytes),
                Encoding.Unicode.GetString(bytes)
            };

            var archiveXml = GhArchiveReader.TrySerializeXml(bytes);
            if (!string.IsNullOrWhiteSpace(archiveXml))
                parts.Add(archiveXml);

            if (LooksLikeZip(bytes))
            {
                try
                {
                    using var memory = new MemoryStream(bytes);
                    using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
                    long totalExpandedBytes = 0;
                    foreach (var entry in archive.Entries.Take(MaxZipEntries))
                    {
                        if (entry.Length < 0 || entry.Length > MaxZipEntryBytes ||
                            totalExpandedBytes > MaxTotalZipBytes - entry.Length)
                            continue;
                        using var stream = entry.Open();
                        var entryBytes = ReadLimitedBytes(stream, (int)entry.Length, MaxZipEntryBytes);
                        totalExpandedBytes += entryBytes.Length;
                        parts.Add(Encoding.UTF8.GetString(entryBytes));
                        parts.Add(Encoding.Unicode.GetString(entryBytes));
                    }
                }
                catch
                {
                    // Non-critical. The raw byte text is still scanned.
                }
            }

            return string.Join("\n", parts);
        }

        private static byte[] ReadLimitedBytes(Stream input, int expectedLength, int maximumLength)
        {
            if (expectedLength < 0 || expectedLength > maximumLength)
                return Array.Empty<byte>();

            using var output = new MemoryStream(Math.Min(expectedLength, maximumLength));
            var buffer = new byte[81920];
            var total = 0;
            while (total < expectedLength)
            {
                var read = input.Read(buffer, 0, Math.Min(buffer.Length, expectedLength - total));
                if (read <= 0)
                    break;
                output.Write(buffer, 0, read);
                total += read;
            }
            return output.ToArray();
        }

        private static bool LooksLikeZip(byte[] bytes)
        {
            return bytes.Length > 4 && bytes[0] == 0x50 && bytes[1] == 0x4B;
        }

        private static void ExtractFallbackRequirements(string text, Dictionary<string, DocumentPluginRequirement> requirements)
        {
            foreach (Match match in AssemblyNamePattern.Matches(text))
                AddRequirement(requirements, Clean(match.Groups[1].Value), match.Groups[2].Value, string.Empty);
        }

        private static void AddRequirement(Dictionary<string, DocumentPluginRequirement> requirements, string name, string version, string category)
        {
            if (string.IsNullOrWhiteSpace(name) || IgnoredAssemblies.Contains(name))
                return;

            var key = name.Trim();
            if (!requirements.TryGetValue(key, out var requirement))
            {
                requirement = new DocumentPluginRequirement { Name = key };
                requirements[key] = requirement;
            }

            if (string.IsNullOrWhiteSpace(requirement.Version) && !string.IsNullOrWhiteSpace(version))
                requirement.Version = version;
            if (string.IsNullOrWhiteSpace(requirement.Category) && !string.IsNullOrWhiteSpace(category))
                requirement.Category = category;
            requirement.Hits++;
        }

        private static IEnumerable<DocumentPluginMatch> MatchRequirements(IEnumerable<DocumentPluginRequirement> requirements, IEnumerable<PluginCandidate> installedCandidates)
        {
            var installed = installedCandidates.ToList();
            foreach (var requirement in requirements)
            {
                var candidates = installed
                    .Where(candidate => IsCandidateMatch(requirement, candidate))
                    .Where(candidate => PluginPolicy.IsManageablePath(candidate.OriginalPath))
                    .ToList();

                if (!candidates.Any())
                {
                    yield return new DocumentPluginMatch
                    {
                        Requirement = requirement,
                        Status = "Missing",
                        Note = "No installed plugin or user-object category matched this requirement."
                    };
                    continue;
                }

                var best = candidates
                    .OrderBy(candidate => candidate.Kind == "GHA" ? 0 : 1)
                    .ThenBy(candidate => PluginFamilyDistance(requirement.Name, candidate))
                    .ThenBy(candidate => VersionDistance(requirement.Version, candidate.Version))
                    .ThenBy(candidate => candidate.OriginalPath.Length)
                    .First();

                var exact = !string.IsNullOrWhiteSpace(requirement.Version) &&
                    Version.TryParse(requirement.Version, out var requiredVersion) &&
                    Version.TryParse(CleanVersion(best.Version), out var candidateVersion) &&
                    VersionsEquivalent(requiredVersion, candidateVersion);

                yield return new DocumentPluginMatch
                {
                    Requirement = requirement,
                    Candidate = best,
                    Status = exact || string.IsNullOrWhiteSpace(requirement.Version) ? "Matched" : "Closest",
                    Note = exact || string.IsNullOrWhiteSpace(requirement.Version)
                        ? "Matched installed plugin."
                        : $"Requested {requirement.Version}, using {best.Version}."
                };
            }
        }

        private static bool IsCandidateMatch(DocumentPluginRequirement requirement, PluginCandidate candidate)
        {
            var requirementFamily = GetPluginFamilyName(requirement.Name);
            var assemblyName = ResolveAssemblyName(candidate);
            return ContainsLoose(assemblyName, requirement.Name) ||
                ContainsLoose(candidate.Name, requirement.Name) ||
                ContainsLoose(Path.GetFileNameWithoutExtension(candidate.OriginalPath), requirement.Name) ||
                ContainsLoose(candidate.Category, requirement.Name) ||
                ContainsLoose(requirement.Name, candidate.Name) ||
                ContainsLoose(candidate.Name, requirementFamily) ||
                ContainsLoose(Path.GetFileNameWithoutExtension(candidate.OriginalPath), requirementFamily);
        }

        private static int PluginFamilyDistance(string requirementName, PluginCandidate candidate)
        {
            var family = NormalizeName(GetPluginFamilyName(requirementName));
            var candidateAssembly = NormalizeName(ResolveAssemblyName(candidate));
            var candidateName = NormalizeName(candidate.Name);
            var candidateFile = NormalizeName(Path.GetFileNameWithoutExtension(candidate.OriginalPath));

            if (string.Equals(candidateAssembly, NormalizeName(requirementName), StringComparison.OrdinalIgnoreCase))
                return 0;
            if (string.Equals(candidateFile, NormalizeName(requirementName), StringComparison.OrdinalIgnoreCase))
                return 1;
            if (string.Equals(candidateName, family, StringComparison.OrdinalIgnoreCase) || string.Equals(candidateFile, family, StringComparison.OrdinalIgnoreCase))
                return 2;
            if (candidateFile.Contains(family, StringComparison.OrdinalIgnoreCase))
                return 3;
            return 10;
        }

        private static string ResolveAssemblyName(PluginCandidate candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate.AssemblyName))
                return candidate.AssemblyName;
            if (!string.Equals(candidate.Kind, "GHA", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            foreach (var path in new[] { candidate.CurrentPath, candidate.OriginalPath })
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        candidate.AssemblyName = AssemblyName.GetAssemblyName(path).Name ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(candidate.AssemblyName))
                            return candidate.AssemblyName;
                    }
                }
                catch
                {
                    // Keep checking available paths, then fall back to filename matching.
                }
            }

            return string.Empty;
        }

        private static string GetPluginFamilyName(string requirementName)
        {
            var value = requirementName ?? string.Empty;
            foreach (var marker in new[] { ".Gh.", ".GH.", ".Grasshopper.", ".CommonSdk", ".CommonSDK", ".Sdk", ".SDK" })
            {
                var index = value.IndexOf(marker, StringComparison.Ordinal);
                if (index > 0)
                    value = value.Substring(0, index);
            }

            return value.Replace(".Gh", "", StringComparison.OrdinalIgnoreCase)
                .Replace(".GH", "", StringComparison.OrdinalIgnoreCase)
                .Replace(".", "")
                .Trim();
        }

        private static bool ContainsLoose(string left, string right)
        {
            left = NormalizeName(left);
            right = NormalizeName(right);
            return !string.IsNullOrWhiteSpace(left) &&
                !string.IsNullOrWhiteSpace(right) &&
                (left.Contains(right, StringComparison.OrdinalIgnoreCase) || right.Contains(left, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeName(string value)
        {
            return new string((value ?? string.Empty).Where(character => char.IsLetterOrDigit(character)).ToArray());
        }

        private static long VersionDistance(string required, string candidate)
        {
            if (!Version.TryParse(CleanVersion(required), out var requiredVersion))
                return 0;
            if (!Version.TryParse(CleanVersion(candidate), out var candidateVersion))
                return long.MaxValue / 2;

            return Math.Abs(VersionPart(requiredVersion.Major) - VersionPart(candidateVersion.Major)) * 1_000_000_000L +
                Math.Abs(VersionPart(requiredVersion.Minor) - VersionPart(candidateVersion.Minor)) * 1_000_000L +
                Math.Abs(VersionPart(requiredVersion.Build) - VersionPart(candidateVersion.Build)) * 1_000L +
                Math.Abs(VersionPart(requiredVersion.Revision) - VersionPart(candidateVersion.Revision));
        }

        private static bool VersionsEquivalent(Version left, Version right)
        {
            return VersionPart(left.Major) == VersionPart(right.Major) &&
                VersionPart(left.Minor) == VersionPart(right.Minor) &&
                VersionPart(left.Build) == VersionPart(right.Build) &&
                VersionPart(left.Revision) == VersionPart(right.Revision);
        }

        private static int VersionPart(int value)
        {
            return Math.Max(0, value);
        }

        private static string CleanVersion(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;
            var clean = new string(value.TakeWhile(character => char.IsDigit(character) || character == '.').ToArray()).Trim('.');
            return clean;
        }

        private static string Clean(string value)
        {
            value = Regex.Replace(value ?? string.Empty, @"[^\w. +\-]", " ").Trim();
            return value.Length > 80 ? value.Substring(0, 80).Trim() : value;
        }
    }
}
