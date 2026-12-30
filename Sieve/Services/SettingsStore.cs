using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Sieve.Models;

namespace Sieve.Services
{
    public static class SettingsStore
    {
        private static readonly object Sync = new object();
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public static string SettingsDirectory
        {
            get
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                var directory = Path.Combine(appData, "Sieve");
                Directory.CreateDirectory(directory);
                return directory;
            }
        }

        public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");
        public static string BackupPath => Path.Combine(SettingsDirectory, "settings.backup.json");

        public static SieveSettings Load()
        {
            lock (Sync)
                return LoadUnlocked();
        }

        public static void Save(SieveSettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            lock (Sync)
                SaveUnlocked(settings);
        }

        public static void Update(Action<SieveSettings> update)
        {
            if (update == null)
                throw new ArgumentNullException(nameof(update));

            lock (Sync)
            {
                var settings = LoadUnlocked();
                update(settings);
                SaveUnlocked(settings);
            }
        }

        private static SieveSettings LoadUnlocked()
        {
            var path = SettingsPath;
            SieveSettings backup;
            if (!File.Exists(path))
                return TryLoadValid(BackupPath, out backup) ? backup : new SieveSettings();

            if (TryLoadValid(path, out var settings))
                return settings;

            QuarantineCorruptSettings(path);
            return TryLoadValid(BackupPath, out backup) ? backup : new SieveSettings();
        }

        private static bool TryLoadValid(string path, out SieveSettings settings)
        {
            settings = null;
            try
            {
                if (!File.Exists(path))
                    return false;

                var json = File.ReadAllText(path, Encoding.UTF8);
                settings = JsonSerializer.Deserialize<SieveSettings>(json, JsonOptions);
                return settings != null;
            }
            catch
            {
                settings = null;
                return false;
            }
        }

        private static void SaveUnlocked(SieveSettings settings)
        {
            var path = SettingsPath;
            var directory = Path.GetDirectoryName(path) ?? SettingsDirectory;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, ".settings-" + Guid.NewGuid().ToString("N") + ".tmp");
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(true);
                }

                if (!File.Exists(path))
                {
                    File.Move(temporary, path);
                    return;
                }

                try
                {
                    File.Replace(temporary, path, BackupPath, true);
                }
                catch (PlatformNotSupportedException)
                {
                    ReplaceWithFallback(temporary, path);
                }
                catch (IOException)
                {
                    ReplaceWithFallback(temporary, path);
                }
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private static void ReplaceWithFallback(string temporary, string path)
        {
            File.Copy(path, BackupPath, true);
            File.Move(temporary, path, true);
        }

        private static void QuarantineCorruptSettings(string path)
        {
            try
            {
                var corruptPath = Path.Combine(
                    Path.GetDirectoryName(path) ?? SettingsDirectory,
                    "settings.corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff") + ".json");
                File.Move(path, corruptPath);
            }
            catch
            {
                // Preserve the unreadable file in place if it cannot be quarantined.
            }
        }
    }
}
