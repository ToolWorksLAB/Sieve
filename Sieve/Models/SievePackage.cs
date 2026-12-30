using System.Collections.Generic;

namespace Sieve.Models
{
    public sealed class SievePackage
    {
        public string Format { get; set; } = "sieve-package";
        public int FormatVersion { get; set; } = 2;
        public string PackageId { get; set; } = string.Empty;
        public string ExportedUtc { get; set; } = string.Empty;
        public List<SievePackagePreset> Presets { get; set; } = new List<SievePackagePreset>();
        public List<SievePackagePluginReference> PinnedPlugins { get; set; } = new List<SievePackagePluginReference>();
        public List<SievePackagePayload> Payloads { get; set; } = new List<SievePackagePayload>();
    }

    public sealed class SievePackagePreset
    {
        public string Name { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public List<SievePackagePluginReference> Plugins { get; set; } = new List<SievePackagePluginReference>();
    }

    public sealed class SievePackagePluginReference
    {
        public string Name { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string PayloadId { get; set; } = string.Empty;
    }

    public sealed class SievePackagePayload
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string InstallRoot { get; set; } = "Libraries";
        public string EntryFile { get; set; } = string.Empty;
        public List<SievePackagePayloadFile> Files { get; set; } = new List<SievePackagePayloadFile>();
    }

    public sealed class SievePackagePayloadFile
    {
        public string ArchivePath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public long Length { get; set; }
        public string Sha256 { get; set; } = string.Empty;
    }

    public sealed class SievePackageImportResult
    {
        public int PresetsImported { get; set; }
        public int PluginReferencesMapped { get; set; }
        public int PluginReferencesMissing { get; set; }
        public int PinnedPluginsMapped { get; set; }
        public int PayloadsInstalled { get; set; }
        public int FilesInstalled { get; set; }
        public List<string> MissingPlugins { get; set; } = new List<string>();
    }
}
