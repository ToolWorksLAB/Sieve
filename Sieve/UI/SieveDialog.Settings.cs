using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using Eto.Drawing;
using Eto.Forms;

namespace Sieve.UI
{
    public sealed partial class SieveDialog
    {
        private Form _settingsWindow;
        private WebView _settingsWindowWebView;
        private string _settingsWindowNotice = string.Empty;

        private void ShowSettingsWindow()
        {
            Application.Instance.AsyncInvoke(() =>
            {
                if (_settingsWindow != null)
                {
                    _settingsWindowWebView.Url = new Uri(SessionUrl("/settings-window"));
                    return;
                }

                _settingsWindowWebView = new WebView();
                _settingsWindow = new Form
                {
                    Title = "Sieve Settings",
                    ClientSize = new Size(720, 440),
                    MinimumSize = new Size(600, 380),
                    Resizable = true,
                    Content = _settingsWindowWebView,
                    Owner = this
                };
                _settingsWindow.Closed += (_, _) =>
                {
                    _settingsWindow = null;
                    _settingsWindowWebView = null;
                };
                _settingsWindowWebView.Url = new Uri(SessionUrl("/settings-window"));
                _settingsWindow.Show();
            });
        }

        private void CloseSettingsWindow()
        {
            if (_settingsWindow == null)
                return;

            var window = _settingsWindow;
            _settingsWindow = null;
            _settingsWindowWebView = null;
            if (Application.Instance != null)
                Application.Instance.AsyncInvoke(window.Close);
        }

        private string HandleSettingsWindowAction(IReadOnlyDictionary<string, string> query)
        {
            var action = query.TryGetValue("action", out var requested)
                ? WebUtility.UrlDecode(requested)
                : string.Empty;
            switch (action)
            {
                case "scan":
                    NavigateMainFromSettings(_isScanning ? "/scan-progress" : "/scan");
                    return RenderSettingsWindowHtml();
                case "history":
                    NavigateMainFromSettings("/history");
                    return RenderSettingsWindowHtml();
                case "export":
                    _settingsWindowNotice = string.Empty;
                    ExportPackageFromServer();
                    return RenderSettingsWindowHtml();
                case "import":
                    _settingsWindowNotice = string.Empty;
                    ImportPackageFromServer();
                    return RenderSettingsWindowHtml();
                case "restore":
                    var restoreErrors = Restore(false);
                    _settingsWindowNotice = restoreErrors.Count == 0
                        ? "Restore finished. Sieve-managed plugin files were returned to their original enabled names."
                        : $"Restore completed with {restoreErrors.Count} failure{(restoreErrors.Count == 1 ? string.Empty : "s")}. Review the scan report for details.";
                    return RenderSettingsWindowHtml();
                case "dismiss":
                    _settingsWindowNotice = string.Empty;
                    _packageNotice = string.Empty;
                    return RenderSettingsWindowHtml();
                case "close":
                    CloseSettingsWindow();
                    return RenderSettingsWindowHtml();
                default:
                    return RenderSettingsWindowHtml();
            }
        }

        private void NavigateMainFromSettings(string path)
        {
            Application.Instance.AsyncInvoke(() =>
            {
                var window = _settingsWindow;
                _settingsWindow = null;
                _settingsWindowWebView = null;
                window?.Close();
                _webView.Url = new Uri(SessionUrl(path));
            });
        }

        private string RenderSettingsWindowHtml()
        {
            var noticeText = FirstNonEmpty(_settingsWindowNotice, _packageNotice);
            var notice = string.IsNullOrWhiteSpace(noticeText)
                ? string.Empty
                : $@"<div class='settings-notice'>
  <span>{H(noticeText)}</span>
  <a href='/settings-action?action=dismiss' aria-label='Dismiss'>&times;</a>
</div>";
            var managedPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Grasshopper",
                "Libraries",
                "SieveManaged");

            return $@"<!doctype html>
<html>
<head>
  <meta charset='utf-8'>
  <meta name='viewport' content='width=device-width, initial-scale=1'>
  <style>{PageStyles}</style>
</head>
<body>
  <div class='settings-page'>
    {notice}
    <main class='settings-grid'>
      <a class='settings-card primary' href='/settings-action?action=scan'>
        <span>Library</span>
        <strong>{(_isScanning ? "View scan" : "Refresh scan")}</strong>
        <em>{(_isScanning ? "See current discovery progress." : "Review folders and scan for plugin changes.")}</em>
        <b aria-hidden='true'>&#8594;</b>
      </a>
      <a class='settings-card' href='/settings-action?action=history'>
        <span>Performance</span>
        <strong>Preset startup times</strong>
        <em>Compare measured Grasshopper preset launch times.</em>
        <b aria-hidden='true'>&#8594;</b>
      </a>
      <a class='settings-card' href='/settings-action?action=export'>
        <span>Package</span>
        <strong>Export package</strong>
        <em>Bundle presets, pins, plugin files, and dependencies.</em>
        <b aria-hidden='true'>&#8595;</b>
      </a>
      <a class='settings-card' href='/settings-action?action=import'>
        <span>Package</span>
        <strong>Import package</strong>
        <em>Verify and install a trusted Sieve package.</em>
        <b aria-hidden='true'>&#8593;</b>
      </a>
      <a class='settings-card wide' href='/settings-action?action=restore'>
        <span>Recovery</span>
        <strong>Restore disabled files</strong>
        <em>Return every file managed by Sieve to its enabled filename.</em>
        <b aria-hidden='true'>&#8634;</b>
      </a>
    </main>
    <footer class='settings-foot'>
      <span>Managed package location</span>
      <code title='{Attr(managedPath)}'>{H(managedPath)}</code>
    </footer>
  </div>
</body>
</html>";
        }
    }
}
