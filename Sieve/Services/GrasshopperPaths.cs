using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Rhino;
using Rhino.PlugIns;

namespace Sieve.Services
{
    internal static class GrasshopperPaths
    {
        private const string PlugInFileName = "GrasshopperPlugin.rhp";

        internal static readonly Guid PlugInId = new Guid("b45a29b1-4343-4035-989e-044e8580d9cf");
        internal static readonly string MacRhinoAppDirectory = OperatingSystem.IsMacOS() ? FindMacRhinoAppDirectory() : string.Empty;

        internal static string MacRhinoDataDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "McNeel", "Rhinoceros");

        internal static IEnumerable<string> GetMacGrasshopperProfiles()
        {
            var plugIns = Path.Combine(MacRhinoDataDirectory, "8.0", "Plug-ins");
            yield return Path.Combine(plugIns, "Grasshopper");
            yield return Path.Combine(plugIns, $"Grasshopper ({PlugInId:D})");
        }

        internal static string GetUserFolder(string folderName)
        {
            if (!OperatingSystem.IsMacOS())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Grasshopper", folderName);

            var profiles = GetMacGrasshopperProfiles().ToList();
            return profiles.Select(profile => Path.Combine(profile, folderName)).FirstOrDefault(Directory.Exists)
                ?? Path.Combine(profiles.FirstOrDefault(Directory.Exists) ?? profiles[0], folderName);
        }

        internal static PortablePayload GetPortablePayload(string filePath)
        {
            for (var payloadDirectory = Path.GetDirectoryName(filePath); !string.IsNullOrEmpty(payloadDirectory);
                payloadDirectory = Path.GetDirectoryName(payloadDirectory))
            {
                var archiveDirectory = Path.GetDirectoryName(payloadDirectory);
                var managedDirectory = Path.GetDirectoryName(archiveDirectory);
                if (!string.Equals(Path.GetFileName(managedDirectory), "SieveManaged", StringComparison.OrdinalIgnoreCase))
                    continue;

                var installDirectory = Path.GetDirectoryName(managedDirectory);
                var rootName = Path.GetFileName(installDirectory);
                var isUserObjectsRoot = string.Equals(rootName, "UserObjects", StringComparison.OrdinalIgnoreCase);
                if (!isUserObjectsRoot && !string.Equals(rootName, "Libraries", StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = Path.GetFileName(payloadDirectory);
                var separator = name.IndexOf('-');
                if (separator >= 5 && separator < name.Length - 1 && (name[0] == 'p' || name[0] == 'P') &&
                    name.Skip(1).Take(separator - 1).All(char.IsAsciiDigit))
                    name = name.Substring(separator + 1);

                var archiveKey = Path.Combine(Path.GetDirectoryName(installDirectory) ?? string.Empty,
                    Path.GetFileName(archiveDirectory));
                return new PortablePayload(archiveKey, payloadDirectory, name, isUserObjectsRoot);
            }

            return null;
        }

        internal sealed record PortablePayload(string ArchiveKey, string Directory, string Name, bool IsUserObjectsRoot);

        internal static IEnumerable<string> GetInstalledPlugInPaths()
        {
            var registeredPath = PlugIn.PathFromId(PlugInId);
            if (!string.IsNullOrWhiteSpace(registeredPath))
                yield return registeredPath;

            if (OperatingSystem.IsMacOS())
            {
                if (!string.IsNullOrEmpty(MacRhinoAppDirectory))
                {
                    yield return Path.Combine(MacRhinoAppDirectory, "Contents", "Frameworks", "RhCore.framework",
                        "Resources", "ManagedPlugIns", PlugInFileName);
                    yield return Path.Combine(MacRhinoAppDirectory, "Contents", "PlugIns", PlugInFileName);
                }

                yield break;
            }

            var rhinoSystem = Path.GetDirectoryName(typeof(RhinoApp).Assembly.Location);
            var rhinoRoot = string.IsNullOrEmpty(rhinoSystem) ? null : Directory.GetParent(rhinoSystem);
            if (rhinoRoot != null)
                yield return Path.Combine(rhinoRoot.FullName, "Plug-ins", "Grasshopper", PlugInFileName);

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(programFiles))
                yield return Path.Combine(programFiles, "Rhino 8", "Plug-ins", "Grasshopper", PlugInFileName);
        }

        private static string FindMacRhinoAppDirectory()
        {
            var directory = Path.GetDirectoryName(typeof(RhinoApp).Assembly.Location);
            while (!string.IsNullOrEmpty(directory))
            {
                if (directory.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                    return directory;
                directory = Path.GetDirectoryName(directory);
            }

            return string.Empty;
        }
    }
}
