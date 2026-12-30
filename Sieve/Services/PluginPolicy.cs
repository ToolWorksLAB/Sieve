using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Sieve.Models;

namespace Sieve.Services
{
    public static class PluginPolicy
    {
        internal const string LeafVeinFileName = "leafvein.ghpy";
        internal const string LeafVeinDependencyName = "leafvein.dll";

        // This build's satuma_import initializer passes a missing DLL path to IronPython's loader.
        private static readonly Guid LeafVeinModuleVersionId = new Guid("34841a20-cb10-4fc8-baeb-fbf78c4d4f4c");

        private static readonly HashSet<string> LoadableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".gha",
            ".ghpy",
            ".ghuser"
        };

        private static readonly HashSet<string> CoreGrasshopperAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BitmapComponent",
            "CurveComponents",
            "FieldComponents",
            "GalapagosComponents",
            "GhPython",
            "Grasshopper",
            "GrasshopperPlugin",
            "GH_IO",
            "GH_Util",
            "IOComponents",
            "Kangaroo2Component",
            "MathComponents",
            "RhinoCodePluginGH",
            "ScriptComponents",
            "SurfaceComponents",
            "TriangulationComponents",
            "VectorComponents",
            "XformComponents"
        };

        public static bool IsLoadableExtension(string path)
        {
            var originalPath = Models.PluginCandidate.NormalizeOriginalPath(path);
            return LoadableExtensions.Contains(Path.GetExtension(originalPath));
        }

        public static bool IsManageablePath(string path)
        {
            var originalPath = Models.PluginCandidate.NormalizeOriginalPath(path);
            return IsLoadableExtension(originalPath) &&
                !IsRhinoInstallPath(originalPath);
        }

        public static bool IsUnsupportedManagedPath(string path)
        {
            var originalPath = Models.PluginCandidate.NormalizeOriginalPath(path);
            return !IsLoadableExtension(originalPath) ||
                IsRhinoInstallPath(originalPath);
        }

        public static bool IsCoreGrasshopperAssembly(string name)
        {
            name = Path.GetFileNameWithoutExtension(name ?? string.Empty);
            return CoreGrasshopperAssemblyNames.Contains(name);
        }

        public static string GetLoadWarning(string originalPath)
        {
            return GetLoadWarning(originalPath, null);
        }

        internal static string GetLoadWarning(string originalPath, string librariesRoot)
        {
            if (!IsKnownLeafVeinBuild(originalPath))
                return string.Empty;

            var libraries = librariesRoot ?? GrasshopperPaths.GetUserFolder("Libraries");
            if (HasLeafVeinDependency(libraries))
                return string.Empty;

            return "LeafVein requires leafvein.dll in Grasshopper's Libraries folder. Install the complete LeafVein package to enable it.";
        }

        internal static bool IsKnownLeafVeinBuild(string originalPath)
        {
            if (string.IsNullOrEmpty(originalPath))
                return false;

            originalPath = PluginCandidate.NormalizeOriginalPath(originalPath);
            if (!string.Equals(Path.GetFileName(originalPath), LeafVeinFileName, StringComparison.OrdinalIgnoreCase))
                return false;

            var path = File.Exists(originalPath) ? originalPath : originalPath + PluginCandidate.DisabledSuffix;
            try
            {
                using var stream = File.OpenRead(path);
                using var assembly = new PEReader(stream);
                if (!assembly.HasMetadata)
                    return false;

                var metadata = assembly.GetMetadataReader();
                return metadata.GetGuid(metadata.GetModuleDefinition().Mvid) == LeafVeinModuleVersionId;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is BadImageFormatException)
            {
                return false;
            }
        }

        private static bool HasLeafVeinDependency(string libraries)
        {
            if (!Directory.Exists(libraries))
                return false;

            if (File.Exists(Path.Combine(libraries, LeafVeinDependencyName)) ||
                (OperatingSystem.IsWindows() && File.Exists(Path.Combine(libraries, "leafvein", LeafVeinDependencyName))))
                return true;

            try
            {
                // LeafVein falls back to searching this folder recursively for the exact DLL name.
                return Directory.EnumerateFiles(libraries, LeafVeinDependencyName, new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    MatchCasing = MatchCasing.CaseSensitive
                }).Any();
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static bool IsRhinoInstallPath(string path)
        {
            var normalized = Normalize(path);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                foreach (var root in GetWindowsProgramRoots())
                {
                    if (normalized.StartsWith(root + "\\rhino ", StringComparison.OrdinalIgnoreCase) ||
                        normalized.StartsWith(root + "\\mcneel\\rhino ", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            if (OperatingSystem.IsMacOS() &&
                !string.IsNullOrEmpty(GrasshopperPaths.MacRhinoAppDirectory) &&
                normalized.StartsWith(GrasshopperPaths.MacRhinoAppDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;

            return normalized.Contains("\\program files\\rhino ", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/applications/rhino ", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/applications/rhino.app/", StringComparison.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> GetWindowsProgramRoots()
        {
            return new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetEnvironmentVariable("ProgramW6432")
                }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static string Normalize(string path)
        {
            try
            {
                path = Path.GetFullPath(path);
            }
            catch
            {
                path ??= string.Empty;
            }

            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
