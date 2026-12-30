using System;
using System.IO;
using System.Linq;
using System.Threading;
using Eto.Forms;
using Sieve.Services;

namespace Sieve.UI
{
    public sealed partial class SieveDialog
    {
        private void ExportPackageFromServer()
        {
            var wait = new ManualResetEventSlim(false);
            string selected = null;
            Application.Instance.AsyncInvoke(() =>
            {
                using var dialog = new SaveFileDialog
                {
                    Title = "Export Sieve package",
                    FileName = "Sieve-presets.sievepack"
                };
                dialog.Filters.Add(new FileFilter("Sieve package", ".sievepack"));
                if (dialog.ShowDialog(PackageDialogOwner) == DialogResult.Ok)
                    selected = dialog.FileName;
                wait.Set();
            });
            wait.Wait();

            if (string.IsNullOrWhiteSpace(selected))
                return;

            try
            {
                if (!ConfirmPackageAction(
                    "Export plugin files?",
                    "This package will copy the plugin files used by your presets and pins. " +
                    "Only export third-party plugins when their licenses allow you to share them.\n\nContinue?"))
                    return;

                var package = SievePackageArchiveService.CreateArchive(selected, _settings, _candidates);
                var fileCount = package.Payloads.Sum(payload => payload.Files?.Count ?? 0);
                _packageNotice =
                    $"Exported {package.Presets.Count} presets, {package.Payloads.Count} plugin payloads, " +
                    $"{fileCount} files, and {package.PinnedPlugins.Count} pins to {Path.GetFileName(selected)}.";
            }
            catch (Exception ex)
            {
                _packageNotice = "Package export failed: " + ex.Message;
            }
        }

        private void ImportPackageFromServer()
        {
            if (_isScanning)
            {
                _packageNotice = "Wait for the current plugin scan to finish before importing a package.";
                return;
            }

            var wait = new ManualResetEventSlim(false);
            string selected = null;
            Application.Instance.AsyncInvoke(() =>
            {
                using var dialog = new OpenFileDialog { Title = "Import Sieve package" };
                dialog.Filters.Add(new FileFilter("Sieve package", ".sievepack"));
                if (dialog.ShowDialog(PackageDialogOwner) == DialogResult.Ok)
                    selected = dialog.FileName;
                wait.Set();
            });
            wait.Wait();

            if (string.IsNullOrWhiteSpace(selected) || !File.Exists(selected))
                return;

            try
            {
                var file = new FileInfo(selected);
                if (file.Length > SievePackageService.MaximumPackageBytes)
                    throw new InvalidDataException("The package is larger than the 500 MB safety limit.");

                var package = SievePackageArchiveService.ReadPackage(selected);
                var payloadCount = package.Payloads?.Count ?? 0;
                var fileCount = package.Payloads?.Sum(payload => payload.Files?.Count ?? 0) ?? 0;
                var install = new PayloadInstallResult();
                if (payloadCount > 0)
                {
                    if (!ConfirmPackageAction(
                        "Install packaged plugins?",
                        $"This package contains {payloadCount} plugin payloads ({fileCount} files).\n\n" +
                        "Sieve will verify every file and install it into SieveManaged folders under " +
                        "Grasshopper Libraries or UserObjects. Plugin files are executable code, so only " +
                        "continue if you trust the package source.\n\nInstall and import?"))
                        return;

                    install = SievePackageArchiveService.InstallPayloads(selected, package);
                    EnableManagedInstallRoots(package);
                    if (!ScanNow())
                        throw new InvalidOperationException("The package files were installed, but Sieve could not complete the required plugin scan. No presets were imported.");
                }

                var result = SievePackageService.Import(package, _settings, _candidates);
                result.PayloadsInstalled = install.PayloadsInstalled;
                result.FilesInstalled = install.FilesInstalled;
                SettingsStore.Save(_settings);

                var missing = result.MissingPlugins.Count == 0
                    ? "No plugin references were missing."
                    : "Missing: " + string.Join(", ", result.MissingPlugins.Take(6)) +
                      (result.MissingPlugins.Count > 6 ? $" and {result.MissingPlugins.Count - 6} more" : string.Empty) + ".";
                var installed = payloadCount == 0
                    ? "This was a preset-only package."
                    : $"Installed {install.PayloadsInstalled} plugin payloads ({install.FilesInstalled} files); " +
                      $"{install.PayloadsAlreadyInstalled} were already installed.";
                _packageNotice =
                    $"{installed} Imported {result.PresetsImported} presets; mapped " +
                    $"{result.PluginReferencesMapped} plugin references and {result.PinnedPluginsMapped} pins. {missing}";
                if (install.LoadWarnings.Count > 0)
                    _packageNotice += " Sieve kept a plugin disabled. " + string.Join(" ", install.LoadWarnings);
            }
            catch (Exception ex)
            {
                _packageNotice = "Package import failed: " + ex.Message;
            }
        }

        private bool ConfirmPackageAction(string title, string message)
        {
            var wait = new ManualResetEventSlim(false);
            var confirmed = false;
            Application.Instance.AsyncInvoke(() =>
            {
                confirmed = MessageBox.Show(
                    PackageDialogOwner,
                    message,
                    title,
                    MessageBoxButtons.YesNo,
                    MessageBoxType.Warning) == DialogResult.Yes;
                wait.Set();
            });
            wait.Wait();
            return confirmed;
        }

        private Window PackageDialogOwner => _settingsWindow ?? (Window)this;

        private void EnableManagedInstallRoots(Models.SievePackage package)
        {
            var requiredRootNames = (package.Payloads ?? new System.Collections.Generic.List<Models.SievePackagePayload>())
                .Select(payload => payload.InstallRoot)
                .Where(name => string.Equals(name, "Libraries", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "UserObjects", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (requiredRootNames.Count == 0)
                return;

            var roots = _scanner.GetDefaultRootOptions()
                .Where(path => requiredRootNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                .ToList();
            foreach (var root in roots)
                _settings.DisabledScanPaths.RemoveAll(path =>
                    string.Equals(path, root, StringComparison.OrdinalIgnoreCase));
        }
    }
}
