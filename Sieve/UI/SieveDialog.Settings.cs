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
  <style>{Css()}{HomeCss()}{SettingsWindowCss()}</style>
</head>
<body>
  <div class='settings-page'>
    <div class='tone'></div>
    {notice}
    <main class='settings-grid'>
      <a class='settings-card primary' href='/settings-action?action=scan'>
        <span>01 / Library</span>
        <strong>{(_isScanning ? "View scan" : "Refresh scan")}</strong>
        <em>{(_isScanning ? "See current discovery progress." : "Review folders and scan for plugin changes.")}</em>
        <b aria-hidden='true'>&#8594;</b>
      </a>
      <a class='settings-card' href='/settings-action?action=history'>
        <span>02 / Performance</span>
        <strong>Preset startup times</strong>
        <em>Compare measured Grasshopper preset launch times.</em>
        <b aria-hidden='true'>&#8594;</b>
      </a>
      <a class='settings-card stripe' href='/settings-action?action=export'>
        <span>03 / Package</span>
        <strong>Export package</strong>
        <em>Bundle presets, pins, plugin files, and dependencies.</em>
        <b aria-hidden='true'>&#8595;</b>
      </a>
      <a class='settings-card stripe' href='/settings-action?action=import'>
        <span>04 / Package</span>
        <strong>Import package</strong>
        <em>Verify and install a trusted Sieve package.</em>
        <b aria-hidden='true'>&#8593;</b>
      </a>
      <a class='settings-card wide' href='/settings-action?action=restore'>
        <span>05 / Recovery</span>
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

        private static string SettingsWindowCss()
        {
            return @"
.settings-trigger{display:inline-flex;align-items:center;gap:6px;padding:7px 14px!important;background:#111!important;color:#fff!important}.settings-trigger span{font-size:15px;line-height:1}
.settings-page{position:relative;min-height:100vh;padding:18px 24px 16px;overflow:auto;background:#f7f7f4}.settings-page>.tone{position:fixed}
.settings-notice{position:relative;display:flex;max-width:820px;align-items:center;justify-content:space-between;gap:12px;margin:0 auto 14px;padding:9px 11px;border:1.5px solid #111;border-radius:9px;background:#fff;box-shadow:3px 3px 0 #111;font-size:11px}.settings-notice span{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.settings-notice a{display:grid;width:21px;height:21px;flex:0 0 21px;place-items:center;border:1px solid #111;border-radius:50%;font-size:15px;font-weight:900}
.settings-grid{position:relative;display:grid;max-width:820px;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px;margin:0 auto}.settings-card{position:relative;display:flex;min-height:118px;flex-direction:column;justify-content:space-between;overflow:hidden;border:2px solid #111;border-radius:10px;padding:12px 42px 12px 13px;background:#f7f7f4;box-shadow:4px 4px 0 #111;transition:transform .13s ease,box-shadow .13s ease}.settings-card:hover{transform:translate(2px,2px);box-shadow:2px 2px 0 #111}.settings-card.primary{background:#111;color:#fff}.settings-card.stripe{background:repeating-linear-gradient(-45deg,#f7f7f4 0,#f7f7f4 9px,#e7e7e3 9px,#e7e7e3 10px)}.settings-card.wide{grid-column:1/-1;min-height:88px}.settings-card span{font-size:9px;font-weight:800;letter-spacing:.13em;text-transform:uppercase}.settings-card strong{font-size:19px;line-height:1;font-weight:950}.settings-card em{font-size:11px;line-height:1.3;font-style:normal;opacity:.67}.settings-card b{position:absolute;right:14px;top:50%;font-size:22px;font-weight:400;transform:translateY(-50%);transition:transform .13s ease}.settings-card:hover b{transform:translate(3px,-50%)}
.settings-foot{position:relative;display:flex;max-width:820px;align-items:center;gap:10px;margin:16px auto 0;border-top:1px solid #bbb;padding-top:10px;color:#666;font-size:9px;text-transform:uppercase;letter-spacing:.08em}.settings-foot code{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-family:Consolas,monospace;font-size:9px;text-transform:none;letter-spacing:0}
@media(max-width:660px){.settings-page{padding:16px 18px}.settings-grid{grid-template-columns:1fr}.settings-card.wide{grid-column:auto}.settings-foot{align-items:flex-start;flex-direction:column}}";
        }
    }
}
