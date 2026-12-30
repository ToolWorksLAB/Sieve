using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Sieve.Services
{
    internal static class GhArchiveReader
    {
        public static string TrySerializeXml(byte[] bytes)
        {
            try
            {
                var ghIo = LoadGhIoAssembly();
                if (ghIo == null)
                    return string.Empty;

                var archiveType = ghIo.GetType("GH_IO.Serialization.GH_Archive");
                if (archiveType == null)
                    return string.Empty;

                var archive = Activator.CreateInstance(archiveType);
                var deserializeBinary = archiveType.GetMethod("Deserialize_Binary", new[] { typeof(byte[]) });
                var deserializeXml = archiveType.GetMethod("Deserialize_Xml", new[] { typeof(string) });
                var serializeXml = archiveType.GetMethod("Serialize_Xml", Type.EmptyTypes);

                var ok = false;
                if (LooksLikeXml(bytes) && deserializeXml != null)
                    ok = (bool)deserializeXml.Invoke(archive, new object[] { Encoding.UTF8.GetString(bytes) });

                if (!ok && deserializeBinary != null)
                    ok = (bool)deserializeBinary.Invoke(archive, new object[] { bytes });

                return ok && serializeXml != null
                    ? serializeXml.Invoke(archive, Array.Empty<object>()) as string ?? string.Empty
                    : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static Assembly LoadGhIoAssembly()
        {
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(assembly => string.Equals(assembly.GetName().Name, "GH_IO", StringComparison.OrdinalIgnoreCase));
            if (loaded != null)
                return loaded;

            try
            {
                return Assembly.Load("GH_IO");
            }
            catch
            {
                // Fall through to Rhino's standard Grasshopper installation paths.
            }

            try
            {
                foreach (var plugInPath in GrasshopperPaths.GetInstalledPlugInPaths())
                {
                    var folder = Directory.Exists(plugInPath) ? plugInPath : Path.GetDirectoryName(plugInPath);
                    if (string.IsNullOrEmpty(folder))
                        continue;

                    var candidate = Path.Combine(folder, "GH_IO.dll");
                    if (File.Exists(candidate))
                        return Assembly.LoadFrom(candidate);
                }
            }
            catch
            {
                return null;
            }

            return null;
        }

        private static bool LooksLikeXml(byte[] bytes)
        {
            bytes ??= Array.Empty<byte>();
            var prefix = Encoding.UTF8.GetString(bytes.Take(Math.Min(bytes.Length, 256)).ToArray()).TrimStart();
            return prefix.StartsWith("<", StringComparison.Ordinal);
        }
    }
}
