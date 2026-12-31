using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Sieve.Models;
using Sieve.Services;

namespace Sieve.UI
{
    public sealed partial class SieveDialog : Dialog
    {
        private const int MaximumHttpHeaderBytes = 32 * 1024;
        private const int MaximumHttpBodyBytes = 128 * 1024 * 1024;
        private const int HttpTimeoutMilliseconds = 15000;
        private readonly PluginScanner _scanner = new PluginScanner();
        private readonly WebView _webView = new WebView();
        private readonly List<PluginCandidate> _candidates = new List<PluginCandidate>();
        private readonly object _sync = new object();
        private readonly string _sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        private SieveSettings _settings;
        private TcpListener _server;
        private CancellationTokenSource _serverCancel;
        private string _baseUrl = string.Empty;
        private string _screen = "home";
        private string _query = string.Empty;
        private bool _showOnlyDuplicates;
        private bool _isScanning;
        private ScanProgressState _scanProgress = new ScanProgressState();
        private CancellationTokenSource _scanCancel;
        private DocumentAnalysisResult _documentResult;
        private string _documentLaunchPath = string.Empty;
        private string _launchDocument = string.Empty;
        private string _editingPresetName = string.Empty;
        private bool _presetEditorOpen;
        private string _detailKey = string.Empty;
        private string _detailReturnScreen = "manual";
        private string _launchLabel = "Manual";
        private string _layoutMode = string.Empty;
        private string _packageNotice = string.Empty;

        public SieveDialog()
        {
            Title = "Sieve";
            ClientSize = new Size(920, 320);
            MinimumSize = new Size(860, 300);
            Resizable = true;
            Padding = 0;

            _settings = SettingsStore.Load();
            NormalizeSettings();
            var unsupportedRestoreMessages = PluginGate.RestoreUnsupportedDisabled(_settings);
            if (unsupportedRestoreMessages.Count > 0)
                _settings.LastScanReport = "Restored old unsupported RHP entries where possible:" + Environment.NewLine + string.Join(Environment.NewLine, unsupportedRestoreMessages);
            _candidates.AddRange(_settings.LastScan ?? new List<PluginCandidate>());
            RemoveUnsupportedCachedCandidates();
            RemoveMissingCachedCandidates();
            _scanner.PopulateMissingAssemblyNames(_candidates);
            _scanner.ReclassifyCachedUserObjects(_candidates);
            CanonicalizeDuplicateGroups(_candidates);
            PersistCandidates();

            Closed += (_, _) =>
            {
                CloseSettingsWindow();
                StopServer();
            };
            Content = _webView;
            StartServer();
            _webView.Url = new Uri(SessionUrl("/"));
        }

        private void StartServer()
        {
            _serverCancel = new CancellationTokenSource();
            _server = new TcpListener(IPAddress.Loopback, 0);
            _server.Start();
            var port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _baseUrl = $"http://127.0.0.1:{port}/";
            _ = Task.Run(() => ServerLoop(_serverCancel.Token));
        }

        private void StopServer()
        {
            try
            {
                _serverCancel?.Cancel();
                _scanCancel?.Cancel();
                _server?.Stop();
            }
            catch
            {
                // Nothing useful to report during dialog shutdown.
            }
        }

        private async Task ServerLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = await _server.AcceptTcpClientAsync();
                    _ = Task.Run(() => HandleClient(client), token);
                }
                catch
                {
                    if (!token.IsCancellationRequested)
                        await Task.Delay(100, token);
                }
            }
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                Stream stream = null;
                try
                {
                    client.ReceiveTimeout = HttpTimeoutMilliseconds;
                    client.SendTimeout = HttpTimeoutMilliseconds;
                    stream = new BufferedStream(client.GetStream(), 8192);
                    var request = ReadHttpRequest(stream);
                    if (!IsAuthorized(request.Target, request.Headers))
                    {
                        WriteResponse(stream, Encoding.UTF8.GetBytes("Forbidden"), "text/plain; charset=utf-8", false, "403 Forbidden");
                        return;
                    }

                    if (request.Method == "GET" && string.Equals(request.Target.Split('?')[0], "/brand-logo.png", StringComparison.OrdinalIgnoreCase))
                    {
                        var logo = ReadBrandLogo();
                        if (logo.Length > 0)
                        {
                            WriteResponse(stream, logo, "image/png", cache: true);
                            return;
                        }
                    }

                    if (request.Method == "GET" && string.Equals(request.Target.Split('?')[0], "/preset-icon.png", StringComparison.OrdinalIgnoreCase))
                    {
                        var targetParts = request.Target.Split(new[] { '?' }, 2);
                        var iconQuery = ParseQuery(targetParts.Length > 1 ? targetParts[1] : string.Empty);
                        var iconName = iconQuery.TryGetValue("name", out var requestedIcon) ? WebUtility.UrlDecode(requestedIcon) : string.Empty;
                        var iconBytes = ReadPresetIcon(iconName);
                        if (iconBytes.Length > 0)
                        {
                            WriteResponse(stream, iconBytes, "image/png", cache: true);
                            return;
                        }
                    }

                    if (request.Method == "GET" && string.Equals(request.Target.Split('?')[0], "/scan-status", StringComparison.OrdinalIgnoreCase))
                    {
                        var status = Encoding.UTF8.GetBytes(GetScanStatusJson());
                        WriteResponse(stream, status, "application/json; charset=utf-8", cache: false);
                        return;
                    }

                    var response = HandleRoute(request.Method, request.Target, request.Body);
                    var bytes = Encoding.UTF8.GetBytes(response);
                    WriteResponse(stream, bytes, "text/html; charset=utf-8", cache: false);
                }
                catch (InvalidDataException ex)
                {
                    TryWriteError(stream, "400 Bad Request", ex.Message);
                }
                catch (Exception)
                {
                    TryWriteError(stream, "500 Internal Server Error", "Sieve could not process the local request.");
                }
                finally
                {
                    stream?.Dispose();
                }
            }
        }

        private void WriteResponse(Stream stream, byte[] bytes, string contentType, bool cache, string status = "200 OK")
        {
            var cacheControl = cache ? "public, max-age=3600" : "no-store";
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {bytes.Length}\r\n" +
                $"Cache-Control: {cacheControl}\r\n" +
                $"Set-Cookie: SieveSession={_sessionToken}; Path=/; HttpOnly; SameSite=Strict\r\n" +
                "X-Content-Type-Options: nosniff\r\n" +
                "Content-Security-Policy: default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'\r\n" +
                "Connection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        private void TryWriteError(Stream stream, string status, string message)
        {
            if (stream == null || !stream.CanWrite)
                return;
            try
            {
                WriteResponse(stream, Encoding.UTF8.GetBytes(message ?? string.Empty), "text/plain; charset=utf-8", false, status);
            }
            catch
            {
                // The client may already have disconnected.
            }
        }

        private static byte[] ReadBrandLogo()
        {
            return ReadEmbeddedResource("Sieve.BrandLogo.png");
        }

        private static byte[] ReadPresetIcon(string iconName)
        {
            if (string.IsNullOrWhiteSpace(iconName) || iconName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
                return Array.Empty<byte>();
            return ReadEmbeddedResource("Sieve.PresetIcons." + iconName + ".png");
        }

        private static byte[] ReadEmbeddedResource(string resourceName)
        {
            try
            {
                using var source = typeof(SieveDialog).Assembly.GetManifestResourceStream(resourceName);
                if (source == null)
                    return Array.Empty<byte>();
                using var output = new MemoryStream();
                source.CopyTo(output);
                return output.ToArray();
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }

        private static HttpRequestData ReadHttpRequest(Stream stream)
        {
            var headerBytes = new List<byte>(1024);
            while (headerBytes.Count < MaximumHttpHeaderBytes)
            {
                var value = stream.ReadByte();
                if (value < 0)
                    throw new InvalidDataException("The local HTTP request ended before its headers were complete.");
                headerBytes.Add((byte)value);
                var count = headerBytes.Count;
                if (count >= 4 &&
                    headerBytes[count - 4] == '\r' && headerBytes[count - 3] == '\n' &&
                    headerBytes[count - 2] == '\r' && headerBytes[count - 1] == '\n')
                    break;
            }

            if (headerBytes.Count >= MaximumHttpHeaderBytes)
                throw new InvalidDataException("The local HTTP request headers are too large.");

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray(), 0, headerBytes.Count - 4);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || lines[0].Length > 8192)
                throw new InvalidDataException("The local HTTP request line is invalid.");
            var requestParts = lines[0].Split(' ');
            if (requestParts.Length < 2 ||
                (!string.Equals(requestParts[0], "GET", StringComparison.Ordinal) &&
                 !string.Equals(requestParts[0], "POST", StringComparison.Ordinal)))
                throw new InvalidDataException("The local HTTP request method is unsupported.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 1; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.Length > 8192)
                    throw new InvalidDataException("A local HTTP header is too large.");
                var separator = line.IndexOf(':');
                if (separator > 0)
                    headers[line.Substring(0, separator).Trim()] = line.Substring(separator + 1).Trim();
            }

            if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
                !string.IsNullOrWhiteSpace(transferEncoding))
                throw new InvalidDataException("Chunked local HTTP requests are unsupported.");
            var length = 0;
            if (headers.TryGetValue("Content-Length", out var lengthText) &&
                (!int.TryParse(lengthText, out length) || length < 0))
                throw new InvalidDataException("The local HTTP content length is invalid.");
            if (length > MaximumHttpBodyBytes)
                throw new InvalidDataException($"The local upload exceeds Sieve's {MaximumHttpBodyBytes / (1024 * 1024)} MB limit.");

            var body = new byte[length];
            var offset = 0;
            while (offset < length)
            {
                var read = stream.Read(body, offset, length - offset);
                if (read <= 0)
                    throw new InvalidDataException("The local HTTP request body ended early.");
                offset += read;
            }

            return new HttpRequestData
            {
                Method = requestParts[0],
                Target = requestParts[1],
                Headers = headers,
                Body = body
            };
        }

        private bool IsAuthorized(string target, IReadOnlyDictionary<string, string> headers)
        {
            if (headers.TryGetValue("Cookie", out var cookies))
            {
                foreach (var cookie in cookies.Split(';'))
                {
                    var parts = cookie.Trim().Split(new[] { '=' }, 2);
                    if (parts.Length == 2 && string.Equals(parts[0], "SieveSession", StringComparison.Ordinal) &&
                        TokensMatch(parts[1], _sessionToken))
                        return true;
                }
            }

            var split = (target ?? string.Empty).Split(new[] { '?' }, 2);
            var query = ParseQuery(split.Length > 1 ? split[1] : string.Empty);
            return query.TryGetValue("session", out var session) &&
                TokensMatch(WebUtility.UrlDecode(session), _sessionToken);
        }

        private static bool TokensMatch(string left, string right)
        {
            if (left == null || right == null)
                return false;
            var leftBytes = Encoding.UTF8.GetBytes(left);
            var rightBytes = Encoding.UTF8.GetBytes(right);
            return leftBytes.Length == rightBytes.Length && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }

        private string SessionUrl(string path)
        {
            var relative = (path ?? string.Empty).TrimStart('/');
            var separator = relative.Contains("?", StringComparison.Ordinal) ? "&" : "?";
            return _baseUrl + relative + separator + "session=" + WebUtility.UrlEncode(_sessionToken);
        }

        private string HandleRoute(string method, string target, byte[] body)
        {
            var split = target.Split(new[] { '?' }, 2);
            var path = WebUtility.UrlDecode(split[0] ?? "/") ?? "/";
            var query = ParseQuery(split.Length > 1 ? split[1] : string.Empty);

            lock (_sync)
            {
                if (path == "/settings-window")
                    return RenderSettingsWindowHtml();

                if (path == "/settings-action")
                    return HandleSettingsWindowAction(query);

                if (method == "POST" && path == "/document-upload")
                {
                    var name = query.TryGetValue("name", out var uploadName) ? WebUtility.UrlDecode(uploadName) : "Dropped Grasshopper file";
                    AnalyzeDocument(name, body);
                    _screen = "document";
                    return RenderHtml();
                }

                switch (path)
                {
                    case "/":
                    case "/home":
                        _screen = "home";
                        _presetEditorOpen = false;
                        _editingPresetName = string.Empty;
                        _launchLabel = "Manual";
                        _launchDocument = string.Empty;
                        break;
                    case "/manual":
                        _screen = "manual";
                        _presetEditorOpen = false;
                        _editingPresetName = string.Empty;
                        break;
                    case "/preflight":
                        _screen = "preflight";
                        break;
                    case "/preflight-launch":
                        LaunchFromServer(_launchDocument);
                        return LaunchingPage();
                    case "/history":
                        _screen = "history";
                        break;
                    case "/settings":
                        ShowSettingsWindow();
                        _screen = "home";
                        break;
                    case "/details":
                        if (query.TryGetValue("key", out var detailKey))
                            _detailKey = Decode(detailKey);
                        _detailReturnScreen = query.TryGetValue("from", out var detailFrom) && detailFrom == "preset"
                            ? "preset"
                            : "manual";
                        _screen = "details";
                        break;
                    case "/details-back":
                        _screen = "manual";
                        _presetEditorOpen = _detailReturnScreen == "preset";
                        break;
                    case "/pin":
                        if (query.TryGetValue("key", out var pinKey))
                            TogglePin(Decode(pinKey));
                        _screen = query.TryGetValue("return", out var pinReturn) && pinReturn == "details"
                            ? "details"
                            : "manual";
                        break;
                    case "/document":
                        _screen = "document";
                        break;
                    case "/choose-document":
                        ChooseDocumentFromServer();
                        _screen = "document";
                        break;
                    case "/document-load":
                        ApplyDocumentLoadSet(query.TryGetValue("launch", out var documentLaunch) && documentLaunch == "1");
                        if (documentLaunch == "1")
                            return LaunchingPage();
                        _screen = "manual";
                        break;
                    case "/document-preflight":
                        ApplyDocumentLoadSet(false);
                        _screen = "preflight";
                        break;
                    case "/document-new-preset":
                        ApplyDocumentLoadSet(false);
                        _screen = "manual";
                        _editingPresetName = string.Empty;
                        _presetEditorOpen = true;
                        _query = string.Empty;
                        break;
                    case "/new-preset":
                        _screen = "manual";
                        _editingPresetName = string.Empty;
                        _presetEditorOpen = true;
                        _query = string.Empty;
                        SetAll(false, false);
                        break;
                    case "/basics":
                        if (LaunchBasicsFromServer())
                            return LaunchingPage();
                        _screen = "home";
                        break;
                    case "/all":
                        if (LaunchAllFromServer())
                            return LaunchingPage();
                        _screen = "home";
                        break;
                    case "/enable-all":
                        SetEveryManagedPlugin(true);
                        _screen = "manual";
                        break;
                    case "/scan":
                    case "/scan-settings":
                        _screen = "scan-settings";
                        break;
                    case "/scan-start":
                        StartBackgroundScan();
                        _screen = "scan-progress";
                        break;
                    case "/scan-progress":
                        _screen = "scan-progress";
                        break;
                    case "/scan-cancel":
                        _scanCancel?.Cancel();
                        _scanProgress.Message = "Cancelling scan...";
                        _screen = "scan-progress";
                        break;
                    case "/scan-finished":
                        _screen = "manual";
                        break;
                    case "/scan-path-toggle":
                        if (query.TryGetValue("path", out var scanPath))
                            SetScanPathEnabled(Decode(scanPath), query.TryGetValue("enabled", out var enabledPath) && enabledPath == "1");
                        _screen = "scan-settings";
                        break;
                    case "/restore":
                        Restore(false);
                        break;
                    case "/set-all":
                        SetAll(query.TryGetValue("load", out var load) && load == "1", false);
                        break;
                    case "/toggle":
                        if (query.TryGetValue("key", out var toggleKey))
                            ToggleGroup(Decode(toggleKey));
                        break;
                    case "/variant":
                        if (query.TryGetValue("path", out var variantPath))
                            SelectVariant(Decode(variantPath));
                        break;
                    case "/release":
                        if (query.TryGetValue("key", out var releasePluginKey) &&
                            query.TryGetValue("release", out var releaseKey))
                            SelectRelease(Decode(releasePluginKey), Decode(releaseKey));
                        _screen = "details";
                        break;
                    case "/filter":
                        if (query.TryGetValue("dupes", out var dupes))
                            _showOnlyDuplicates = dupes == "1";
                        if (query.TryGetValue("q", out var q))
                            _query = WebUtility.UrlDecode(q) ?? string.Empty;
                        _screen = "manual";
                        break;
                    case "/view":
                        _settings.PluginViewMode = query.TryGetValue("mode", out var viewMode) && viewMode == "list" ? "list" : "grid";
                        SettingsStore.Save(_settings);
                        _screen = "manual";
                        break;
                    case "/save-preset":
                        var presetSaved = false;
                        if (query.TryGetValue("name", out var presetName))
                        {
                            query.TryGetValue("icon", out var presetIcon);
                            query.TryGetValue("description", out var presetDescription);
                            presetSaved = SavePreset(
                                WebUtility.UrlDecode(presetName),
                                WebUtility.UrlDecode(presetIcon ?? string.Empty),
                                WebUtility.UrlDecode(presetDescription ?? string.Empty));
                        }
                        _presetEditorOpen = !presetSaved;
                        _screen = presetSaved ? "home" : "manual";
                        break;
                    case "/edit-preset":
                        if (query.TryGetValue("name", out var editName))
                            BeginPresetEdit(WebUtility.UrlDecode(editName));
                        break;
                    case "/duplicate-preset":
                        if (query.TryGetValue("name", out var duplicateName))
                        {
                            DuplicatePreset(WebUtility.UrlDecode(duplicateName));
                            BeginPresetEdit(_editingPresetName);
                        }
                        break;
                    case "/move-preset":
                        if (query.TryGetValue("name", out var moveName) && query.TryGetValue("direction", out var direction))
                            MovePreset(WebUtility.UrlDecode(moveName), direction == "up" ? -1 : 1);
                        _screen = "manual";
                        break;
                    case "/reorder-presets":
                        if (query.TryGetValue("order", out var presetOrder))
                            ReorderPresets(Decode(presetOrder));
                        _screen = "home";
                        break;
                    case "/reorder-home":
                        if (query.TryGetValue("order", out var homeOrder))
                            ReorderHomeTiles(Decode(homeOrder));
                        _screen = "home";
                        break;
                    case "/import-preset":
                        ImportPresetFromServer();
                        if (!string.IsNullOrWhiteSpace(_editingPresetName))
                            BeginPresetEdit(_editingPresetName);
                        break;
                    case "/export-package":
                        ExportPackageFromServer();
                        _screen = "home";
                        break;
                    case "/export-preset-package":
                        if (query.TryGetValue("name", out var packagePresetName))
                            ExportPresetPackageFromServer(WebUtility.UrlDecode(packagePresetName));
                        _screen = "home";
                        break;
                    case "/import-package":
                        ImportPackageFromServer();
                        _screen = "home";
                        break;
                    case "/dismiss-package-notice":
                        _packageNotice = string.Empty;
                        _screen = "home";
                        break;
                    case "/associate-preset":
                        if (query.TryGetValue("name", out var associateName))
                            AssociatePresetFolder(WebUtility.UrlDecode(associateName));
                        _screen = "manual";
                        break;
                    case "/associate-document-preset":
                        if (query.TryGetValue("name", out var documentPresetName))
                            AssociateDocumentWithPreset(WebUtility.UrlDecode(documentPresetName));
                        _screen = "document";
                        break;
                    case "/apply-preset":
                        if (query.TryGetValue("name", out var applyName))
                        {
                            var launch = query.TryGetValue("launch", out var launchValue) && launchValue == "1";
                            ApplyPreset(WebUtility.UrlDecode(applyName), launch, false);
                            if (launch)
                                return LaunchingPage();
                        }
                        break;
                    case "/delete-preset":
                        if (query.TryGetValue("name", out var deleteName))
                            DeletePreset(WebUtility.UrlDecode(deleteName));
                        break;
                    case "/export-preset":
                        if (query.TryGetValue("name", out var exportName))
                            ExportPresetSummary(WebUtility.UrlDecode(exportName));
                        break;
                    case "/add-path":
                        AddPathFromServer();
                        _screen = query.TryGetValue("return", out var addPathReturn) && addPathReturn == "scan-settings"
                            ? "scan-settings"
                            : "manual";
                        break;
                    case "/remove-path":
                        if (query.TryGetValue("path", out var removePath))
                            RemovePath(Decode(removePath));
                        if (query.TryGetValue("return", out var removePathReturn) && removePathReturn == "scan-settings")
                            _screen = "scan-settings";
                        break;
                    case "/launch":
                        LaunchFromServer(_launchDocument);
                        return LaunchingPage();
                }

                return RenderHtml();
            }
        }

        private bool ScanNow(bool includeAllConfiguredRoots = false)
        {
            if (_isScanning)
            {
                _settings.LastScanReport = "A plugin scan is already running. Wait for it to finish before starting another scan-dependent action.";
                return false;
            }

            _isScanning = true;
            try
            {
                var previous = _candidates.ToList();
                var roots = includeAllConfiguredRoots ? GetAllConfiguredScanRoots() : GetEnabledScanRoots();
                var results = _scanner.ScanRoots(roots, null, CancellationToken.None).ToList();
                CanonicalizeDuplicateGroups(results);
                _candidates.Clear();
                _candidates.AddRange(results);
                RemoveUnsupportedCachedCandidates();
                _settings.LastScan = _candidates.ToList();
                _settings.LastScanChanges = CalculateScanChanges(previous, _candidates);
                _settings.LastScanUtc = DateTime.UtcNow.ToString("O");
                _settings.LastScanReport = BuildScanReport(results);
                SettingsStore.Save(_settings);
                return true;
            }
            catch (Exception ex)
            {
                _settings.LastScanReport = "Scan failed: " + ex.Message;
                SettingsStore.Save(_settings);
                return false;
            }
            finally
            {
                _isScanning = false;
            }
        }

        private void StartBackgroundScan()
        {
            if (_isScanning)
                return;

            var roots = GetEnabledScanRoots();
            if (roots.Count == 0)
            {
                _scanProgress = new ScanProgressState
                {
                    Phase = "No folders selected",
                    Message = "Enable at least one existing scan folder.",
                    Percent = 0,
                    IsComplete = true,
                    HasError = true
                };
                return;
            }

            _scanCancel?.Dispose();
            _scanCancel = new CancellationTokenSource();
            var token = _scanCancel.Token;
            var previous = _candidates.ToList();
            _isScanning = true;
            _scanProgress = new ScanProgressState
            {
                Phase = "Starting",
                Message = $"Preparing {roots.Count} scan folders",
                Percent = 1,
                IsRunning = true,
                RecentMessages = roots.Take(4).Select(path => "Queued: " + path).ToList()
            };

            _ = Task.Run(() =>
            {
                try
                {
                    var results = _scanner.ScanRoots(roots, UpdateScanProgress, token).ToList();
                    token.ThrowIfCancellationRequested();
                    CanonicalizeDuplicateGroups(results);

                    lock (_sync)
                    {
                        _candidates.Clear();
                        _candidates.AddRange(results);
                        RemoveUnsupportedCachedCandidates();
                        _settings.LastScan = _candidates.ToList();
                        _settings.LastScanChanges = CalculateScanChanges(previous, _candidates);
                        _settings.LastScanUtc = DateTime.UtcNow.ToString("O");
                        _settings.LastScanReport = BuildScanReport(results);
                        SettingsStore.Save(_settings);
                        _scanProgress = new ScanProgressState
                        {
                            Phase = "Complete",
                            Message = $"Found {results.Count} files in {BuildGroups().Count} plugin families",
                            Percent = 100,
                            FilesDiscovered = results.Count,
                            FilesProcessed = results.Count,
                            TotalFiles = results.Count,
                            IsComplete = true,
                            RecentMessages = _scanProgress.RecentMessages
                                .Concat(new[] { "Scan complete. Results saved to scan history." })
                                .TakeLast(8)
                                .ToList()
                        };
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_sync)
                    {
                        _scanProgress.IsRunning = false;
                        _scanProgress.IsComplete = true;
                        _scanProgress.IsCancelled = true;
                        _scanProgress.Phase = "Cancelled";
                        _scanProgress.Message = "The previous scan cache was kept unchanged.";
                    }
                }
                catch (Exception ex)
                {
                    lock (_sync)
                    {
                        _settings.LastScanReport = "Scan failed: " + ex.Message;
                        SettingsStore.Save(_settings);
                        _scanProgress.IsRunning = false;
                        _scanProgress.IsComplete = true;
                        _scanProgress.HasError = true;
                        _scanProgress.Phase = "Scan failed";
                        _scanProgress.Message = ex.Message;
                    }
                }
                finally
                {
                    lock (_sync)
                        _isScanning = false;
                }
            });
        }

        private void UpdateScanProgress(ScanProgressState progress)
        {
            lock (_sync)
            {
                var recent = _scanProgress.RecentMessages ?? new List<string>();
                if (!string.IsNullOrWhiteSpace(progress.CurrentPath) &&
                    !string.Equals(progress.CurrentPath, _scanProgress.CurrentPath, StringComparison.OrdinalIgnoreCase))
                {
                    recent = recent.Concat(new[] { progress.Phase + ": " + progress.CurrentPath })
                        .TakeLast(8)
                        .ToList();
                }
                progress.RecentMessages = recent;
                _scanProgress = progress;
            }
        }

        private string GetScanStatusJson()
        {
            lock (_sync)
            {
                return JsonSerializer.Serialize(new
                {
                    phase = _scanProgress.Phase,
                    message = _scanProgress.Message,
                    currentPath = _scanProgress.CurrentPath,
                    percent = _scanProgress.Percent,
                    filesDiscovered = _scanProgress.FilesDiscovered,
                    filesProcessed = _scanProgress.FilesProcessed,
                    totalFiles = _scanProgress.TotalFiles,
                    isRunning = _scanProgress.IsRunning,
                    isComplete = _scanProgress.IsComplete,
                    isCancelled = _scanProgress.IsCancelled,
                    hasError = _scanProgress.HasError,
                    recentMessages = _scanProgress.RecentMessages ?? new List<string>()
                });
            }
        }

        private List<string> GetEnabledScanRoots()
        {
            return GetAllConfiguredScanRoots()
                .Where(path => !_settings.DisabledScanPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        private List<string> GetAllConfiguredScanRoots()
        {
            return _scanner.GetDefaultRootOptions()
                .Concat(_settings.CustomPaths)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void SetScanPathEnabled(string path, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            if (enabled)
                _settings.DisabledScanPaths.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
            else if (!_settings.DisabledScanPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                _settings.DisabledScanPaths.Add(path);

            _settings.DisabledScanPaths = _settings.DisabledScanPaths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
                .ToList();
            SettingsStore.Save(_settings);
        }

        private bool LaunchBasicsFromServer()
        {
            if (_isScanning)
            {
                _packageNotice = "Wait for the current plugin scan to finish before launching Basics.";
                return false;
            }

            if (LaunchTracker.IsGrasshopperLoaded())
            {
                Application.Instance.AsyncInvoke(() => MessageBox.Show(
                    this,
                    "Grasshopper has already been loaded in this Rhino session, so its component catalog cannot be reduced to native components. Restart Rhino, run Sieve before opening Grasshopper, then choose Basics.",
                    "Restart Rhino for Basics",
                    MessageBoxButtons.OK,
                    MessageBoxType.Warning));
                return false;
            }

            // Basics promises a native-only launch, so a stale cache is not safe here. Rescan
            // every configured location (including roots hidden from the manual scan view) to
            // catch newly installed versions and user objects before Grasshopper starts.
            if (!ScanNow(includeAllConfiguredRoots: true))
                return false;

            foreach (var candidate in _candidates)
                candidate.Load = false;

            _launchLabel = "Basics";
            _launchDocument = string.Empty;
            PersistCandidates();
            LaunchFromServer();
            return true;
        }

        private bool LaunchAllFromServer()
        {
            if (_isScanning)
            {
                _packageNotice = "Wait for the current plugin scan to finish before launching all plugins.";
                return false;
            }
            if (_candidates.Count == 0 && !ScanNow())
                return false;

            SetEveryManagedPlugin(true);
            _launchLabel = "All plugins";
            _launchDocument = string.Empty;
            LaunchFromServer();
            return true;
        }

        private void LaunchFromServer(string grasshopperDocumentPath = "")
        {
            var candidates = _candidates.ToList();
            Application.Instance.AsyncInvoke(() =>
            {
                var warnings = candidates
                    .Select(candidate => (Candidate: candidate, Warning: PluginPolicy.GetLoadWarning(candidate.OriginalPath)))
                    .Where(item => !string.IsNullOrEmpty(item.Warning) &&
                        (item.Candidate.Load || File.Exists(item.Candidate.OriginalPath)))
                    .Select(item => item.Warning)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var errors = PluginGate.ApplySelection(candidates);
                if (errors.Count > 0)
                {
                    MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Some plugins could not be toggled", MessageBoxButtons.OK, MessageBoxType.Warning);
                    _webView.Url = new Uri(SessionUrl("/preflight"));
                    return;
                }

                _settings = SettingsStore.Load();
                NormalizeSettings();

                if (warnings.Count > 0)
                {
                    var message = string.Join(Environment.NewLine, warnings);
                    RhinoApp.WriteLine("Sieve: " + message);
                    if (_launchLabel != "Basics")
                        MessageBox.Show(this, message, "Plugin skipped", MessageBoxButtons.OK, MessageBoxType.Warning);
                }

                var launchError = PluginGate.QueueGrasshopperLaunch(
                    _launchLabel,
                    candidates.Count(candidate => candidate.Load),
                    grasshopperDocumentPath);
                if (!string.IsNullOrWhiteSpace(launchError))
                {
                    MessageBox.Show(this, launchError, "Grasshopper could not start", MessageBoxButtons.OK, MessageBoxType.Warning);
                    _webView.Url = new Uri(SessionUrl("/preflight"));
                    return;
                }

                Close();
            });
        }

        private void AddPathFromServer()
        {
            var wait = new ManualResetEventSlim(false);
            string selected = null;
            Application.Instance.AsyncInvoke(() =>
            {
                using var dialog = new SelectFolderDialog { Title = "Add a plugin search folder" };
                if (dialog.ShowDialog(this) == DialogResult.Ok)
                    selected = dialog.Directory;
                wait.Set();
            });

            wait.Wait();
            if (!string.IsNullOrWhiteSpace(selected) && !_settings.CustomPaths.Contains(selected, StringComparer.OrdinalIgnoreCase))
            {
                _settings.CustomPaths.Add(selected);
                _settings.DisabledScanPaths.RemoveAll(path => string.Equals(path, selected, StringComparison.OrdinalIgnoreCase));
                SettingsStore.Save(_settings);
            }
        }

        private void ChooseDocumentFromServer()
        {
            using var wait = new ManualResetEventSlim(false);
            string selected = null;
            Exception pickerError = null;
            Application.Instance.AsyncInvoke(() =>
            {
                try
                {
                    using var dialog = new OpenFileDialog { Title = "Open Grasshopper document" };
                    dialog.Filters.Add(new FileFilter("Grasshopper documents", ".gh", ".ghx"));
                    if (dialog.ShowDialog(this) == DialogResult.Ok)
                        selected = dialog.FileName;
                }
                catch (Exception ex)
                {
                    pickerError = ex;
                }
                finally
                {
                    wait.Set();
                }
            });

            wait.Wait();
            if (pickerError != null)
            {
                SetDocumentAnalysisError("Grasshopper document", string.Empty, "Sieve could not open the file picker: " + pickerError.Message);
                return;
            }
            if (string.IsNullOrWhiteSpace(selected))
                return;

            var fileName = Path.GetFileName(selected);
            try
            {
                var file = new FileInfo(selected);
                if (file.Length > GrasshopperDocumentAnalyzer.MaximumDocumentBytes)
                    SetDocumentAnalysisError(
                        fileName,
                        selected,
                        $"The Grasshopper document exceeds Sieve's {GrasshopperDocumentAnalyzer.MaximumDocumentBytes / (1024 * 1024)} MB analysis limit.");
                else
                    AnalyzeDocument(fileName, File.ReadAllBytes(selected), selected);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                SetDocumentAnalysisError(fileName, selected, "Sieve could not read this file: " + ex.Message);
            }
        }

        private void AnalyzeDocument(string fileName, byte[] bytes, string sourcePath = "")
        {
            if (_candidates.Count == 0)
                ScanNow();

            var analyzer = new GrasshopperDocumentAnalyzer();
            try
            {
                _documentResult = analyzer.Analyze(fileName, bytes, _candidates);
            }
            catch (Exception ex)
            {
                SetDocumentAnalysisError(fileName, sourcePath, "Sieve could not safely analyze this file: " + ex.Message);
                return;
            }
            _documentResult.SourcePath = sourcePath ?? string.Empty;
            try
            {
                _documentLaunchPath = PrepareDocumentLaunchPath(fileName, bytes, sourcePath);
            }
            catch (Exception ex)
            {
                _documentLaunchPath = string.Empty;
                _documentResult.Notes.Add("Sieve could not prepare this file for launch: " + ex.Message);
            }
        }

        private void SetDocumentAnalysisError(string fileName, string sourcePath, string message)
        {
            _documentResult = new DocumentAnalysisResult
            {
                FileName = fileName ?? string.Empty,
                SourcePath = sourcePath ?? string.Empty,
                Notes = new List<string> { message ?? "The document could not be analyzed." }
            };
            _documentLaunchPath = string.Empty;
        }

        private static string PrepareDocumentLaunchPath(string fileName, byte[] bytes, string sourcePath)
        {
            if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
                return Path.GetFullPath(sourcePath);

            var safeName = SafeFileName(Path.GetFileName(fileName ?? string.Empty));
            var extension = Path.GetExtension(safeName);
            if (!string.Equals(extension, ".gh", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".ghx", StringComparison.OrdinalIgnoreCase))
            {
                extension = ".gh";
            }

            var stem = Path.GetFileNameWithoutExtension(safeName);
            if (string.IsNullOrWhiteSpace(stem))
                stem = "Grasshopper-document";
            var cacheDirectory = Path.Combine(Path.GetTempPath(), "Sieve", "DocumentLaunch");
            Directory.CreateDirectory(cacheDirectory);
            var cachedPath = Path.Combine(cacheDirectory, stem + "-" + Guid.NewGuid().ToString("N") + extension);
            File.WriteAllBytes(cachedPath, bytes ?? Array.Empty<byte>());
            return cachedPath;
        }

        private void ApplyDocumentLoadSet(bool launch)
        {
            if (_documentResult == null)
                return;

            ApplyProfileSelection(_documentResult.Matches.Where(match => match.Candidate != null)
                .Select(match => match.Candidate.OriginalPath), includeCompanions: true);

            PersistCandidates();
            _launchLabel = "Document / " + _documentResult.FileName;
            _launchDocument = _documentLaunchPath;
            if (launch)
                LaunchFromServer(_launchDocument);
        }

        private string RenderHtml()
        {
            ResizeForCurrentScreen();
            var body = _screen == "manual" && _presetEditorOpen ? RenderPresetEditor()
                : _screen == "manual" ? RenderManual()
                : _screen == "scan-settings" ? RenderScanSettings()
                : _screen == "scan-progress" ? RenderScanProgress()
                : _screen == "document" ? RenderDocument()
                : _screen == "preflight" ? RenderPreflight()
                : _screen == "history" ? RenderHistory()
                : _screen == "details" ? RenderPluginDetails()
                : RenderHome();
            var emptyLibraryPrompt = _screen == "home" && _candidates.Count == 0
                ? RenderEmptyLibraryPrompt()
                : string.Empty;
            return $@"<!doctype html>
<html>
<head>
  <meta charset='utf-8'>
  <meta name='viewport' content='width=device-width, initial-scale=1'>
  <style>{PageStyles}</style>
</head>
<body>
  {body}
  {emptyLibraryPrompt}
  <script>
    function go(path) {{ window.location.href = path; }}
    function savePreset() {{
      const name = document.getElementById('presetName');
      const icon = document.getElementById('presetIcon');
      const description = document.getElementById('presetDescription');
      const valueOf = function(element) {{
        if (!element) return '';
        return typeof element.value === 'string' ? element.value : (element.textContent || '').trim();
      }};
      go('/save-preset?name=' + encodeURIComponent(valueOf(name)) +
        '&icon=' + encodeURIComponent(icon ? icon.value : '') +
        '&description=' + encodeURIComponent(valueOf(description)));
    }}
    function choosePresetIcon(button) {{
      const input = document.getElementById('presetIcon');
      if (!input || !button) return;
      input.value = button.dataset.icon || '{DefaultPresetIcon}';
      document.querySelectorAll('.icon-choice').forEach(function(choice) {{ choice.classList.remove('selected'); }});
      button.classList.add('selected');
      const preview = document.getElementById('presetIconPreview');
      const icon = button.querySelector('.preset-icon');
      if (preview && icon) preview.innerHTML = icon.outerHTML;
      const popover = document.getElementById('editorIconPopover');
      if (popover) popover.classList.add('hidden');
      if (preview) preview.setAttribute('aria-expanded', 'false');
    }}
    function togglePresetIconPicker(event) {{
      if (event) event.stopPropagation();
      const popover = document.getElementById('editorIconPopover');
      const trigger = document.getElementById('presetIconPreview');
      if (!popover || !trigger) return;
      const hidden = popover.classList.toggle('hidden');
      trigger.setAttribute('aria-expanded', hidden ? 'false' : 'true');
      const tile = trigger.closest('.preset-live-tile');
      if (tile) tile.classList.toggle('icon-open', !hidden);
    }}
    function filterPresetPlugins(value) {{
      const query = (value || '').trim().toLowerCase();
      const cards = document.querySelectorAll('.preset-plugin-card');
      let visible = 0;
      cards.forEach(function(card) {{
        const matches = !query || (card.dataset.search || '').indexOf(query) !== -1;
        card.classList.toggle('filtered-out', !matches);
        if (matches) visible += 1;
      }});
      const result = document.getElementById('presetSearchCount');
      if (result) result.textContent = query ? visible + ' shown' : '';
    }}
    function setPresetPlugins(enabled) {{
      fetch('/set-all?load=' + (enabled ? '1' : '0'), {{ cache: 'no-store' }}).then(function(response) {{
        if (!response.ok) throw new Error('Selection failed');
        document.querySelectorAll('.preset-plugin-card').forEach(function(card) {{
          card.classList.toggle('enabled', enabled);
          card.classList.toggle('blocked', !enabled);
          card.setAttribute('aria-pressed', enabled ? 'true' : 'false');
          const status = card.querySelector('.preset-plugin-status');
          if (status) status.textContent = enabled ? '[enabled]' : '[disabled]';
        }});
        updatePresetEditorCount();
      }});
    }}
    function updatePresetEditorCount() {{
      const selected = document.querySelectorAll('.preset-plugin-card.enabled').length;
      document.querySelectorAll('[data-preset-count]').forEach(function(element) {{
        element.textContent = selected + (selected === 1 ? ' plugin' : ' plugins');
      }});
    }}
    function applySearch() {{
      const value = document.getElementById('searchBox').value || '';
      go('/filter?dupes={(_showOnlyDuplicates ? "1" : "0")}&q=' + encodeURIComponent(value));
    }}
    function wireScanProgress() {{
      const page = document.getElementById('scanProgressPage');
      if (!page) return;
      const poll = function() {{
        fetch('/scan-status', {{ cache: 'no-store' }}).then(function(response) {{
          if (!response.ok) throw new Error('Status unavailable');
          return response.json();
        }}).then(function(status) {{
          const percent = Math.max(0, Math.min(100, status.percent || 0));
          document.getElementById('scanPhase').textContent = status.phase || 'Scanning';
          document.getElementById('scanMessage').textContent = status.message || '';
          document.getElementById('scanPercent').textContent = percent + '%';
          document.getElementById('scanProgressBar').style.width = percent + '%';
          document.querySelector('.scan-progress-track').setAttribute('aria-valuenow', percent);
          document.getElementById('scanCounter').textContent = status.totalFiles > 0
            ? (status.filesProcessed || 0) + ' / ' + status.totalFiles + ' files'
            : (status.filesDiscovered || 0) + ' files discovered';
          document.getElementById('scanCurrentPath').textContent = status.currentPath || status.message || 'Preparing scan...';
          document.getElementById('scanDiscovered').textContent = (status.filesDiscovered || 0) + ' discovered';
          page.classList.toggle('scan-error', !!status.hasError);
          page.classList.toggle('scan-cancelled', !!status.isCancelled);
          const list = document.getElementById('scanActivityList');
          list.innerHTML = '';
          (status.recentMessages || []).forEach(function(message) {{
            const item = document.createElement('li');
            item.textContent = message;
            list.appendChild(item);
          }});
          if (!list.children.length) {{
            const item = document.createElement('li');
            item.textContent = 'Waiting for scanner activity...';
            list.appendChild(item);
          }}
          if (status.isComplete) {{
            document.getElementById('scanProgressAction').innerHTML = status.hasError || status.isCancelled
              ? `<a class='scan-progress-primary' href='/scan-settings'>Back to settings</a>`
              : `<a class='scan-progress-primary' href='/scan-finished'>View plugins</a>`;
          }} else {{
            setTimeout(poll, 220);
          }}
        }}).catch(function() {{
          setTimeout(poll, 600);
        }});
      }};
      poll();
    }}
    wireScanProgress();
    function uploadDocument(file) {{
      const target = '/document-upload?name=' + encodeURIComponent(file.name || 'Dropped Grasshopper file');
      fetch(target, {{ method: 'POST', body: file }}).then(function() {{ window.location.href = '/document'; }});
    }}
    function wireDropZone() {{
      const zone = document.getElementById('dropZone');
      if (!zone) return;
      zone.addEventListener('dragover', function(event) {{ event.preventDefault(); zone.classList.add('over'); }});
      zone.addEventListener('dragleave', function() {{ zone.classList.remove('over'); }});
      zone.addEventListener('drop', function(event) {{
        event.preventDefault();
        zone.classList.remove('over');
        if (event.dataTransfer.files.length > 0) uploadDocument(event.dataTransfer.files[0]);
      }});
    }}
    wireDropZone();
    function wireHomeReorder() {{
      const strip = document.querySelector('.home-scroll');
      if (!strip) return;
      const main = strip.closest('.home-main');
      const done = document.getElementById('homeReorderDone');
      const items = function() {{ return Array.from(strip.querySelectorAll('.home-reorder-item[data-home-key]')); }};
      let editing = false;
      let pressed = null;
      let pointerId = null;
      let holdTimer = 0;
      let startX = 0;
      let startY = 0;
      let suppressClickUntil = 0;

      const enterEditing = function(tile) {{
        editing = true;
        main.classList.add('home-reorder-active');
        strip.classList.add('home-reordering');
        strip.querySelectorAll('.preset-menu[open]').forEach(function(menu) {{ menu.removeAttribute('open'); }});
        if (tile) tile.classList.add('home-reorder-dragging');
      }};
      const stopDragging = function() {{
        if (pressed) pressed.classList.remove('home-reorder-dragging');
        pressed = null;
        pointerId = null;
      }};
      const leaveEditing = function() {{
        editing = false;
        window.clearTimeout(holdTimer);
        stopDragging();
        main.classList.remove('home-reorder-active');
        strip.classList.remove('home-reordering');
      }};
      const saveOrder = function() {{
        const keys = items().map(function(tile) {{ return tile.dataset.homeKey || ''; }});
        const bytes = new TextEncoder().encode(keys.join('\n'));
        let binary = '';
        bytes.forEach(function(value) {{ binary += String.fromCharCode(value); }});
        fetch('/reorder-home?order=' + encodeURIComponent(btoa(binary)), {{ cache: 'no-store' }});
      }};
      const animateSwap = function(previousPositions) {{
        items().forEach(function(tile) {{
          if (tile === pressed || !tile.animate || !previousPositions.has(tile)) return;
          const previousLeft = previousPositions.get(tile);
          const currentLeft = tile.getBoundingClientRect().left;
          const distance = previousLeft - currentLeft;
          if (Math.abs(distance) < 1) return;
          if (tile._sieveSwapAnimation) tile._sieveSwapAnimation.cancel();
          tile._sieveSwapAnimation = tile.animate(
            [{{ translate: distance + 'px 0px' }}, {{ translate: '0px 0px' }}],
            {{ duration: 210, easing: 'cubic-bezier(.2,.82,.24,1)' }});
        }});
      }};
      const movePressedTile = function(clientX) {{
        if (!pressed) return;
        const bounds = strip.getBoundingClientRect();
        if (clientX < bounds.left + 42) strip.scrollLeft -= 16;
        if (clientX > bounds.right - 42) strip.scrollLeft += 16;
        const siblings = items().filter(function(tile) {{ return tile !== pressed; }});
        let before = null;
        for (let index = 0; index < siblings.length; index += 1) {{
          const box = siblings[index].getBoundingClientRect();
          if (clientX < box.left + box.width / 2) {{
            before = siblings[index];
            break;
          }}
        }}
        if (before === pressed.nextElementSibling || (!before && pressed === strip.lastElementChild))
          return;
        const previousPositions = new Map();
        items().forEach(function(tile) {{
          if (tile !== pressed) previousPositions.set(tile, tile.getBoundingClientRect().left);
        }});
        strip.insertBefore(pressed, before);
        animateSwap(previousPositions);
      }};

      items().forEach(function(tile) {{
        tile.setAttribute('draggable', 'false');
        tile.querySelectorAll('a,img').forEach(function(element) {{
          element.setAttribute('draggable', 'false');
        }});
        tile.addEventListener('dragstart', function(event) {{
          event.preventDefault();
        }});
        tile.addEventListener('pointerdown', function(event) {{
          if (event.button !== undefined && event.button !== 0) return;
          if (event.target.closest('.preset-menu')) return;
          window.clearTimeout(holdTimer);
          pressed = tile;
          pointerId = event.pointerId;
          startX = event.clientX;
          startY = event.clientY;
          if (editing) {{
            tile.classList.add('home-reorder-dragging');
            event.preventDefault();
            return;
          }}
          holdTimer = window.setTimeout(function() {{
            suppressClickUntil = Date.now() + 500;
            enterEditing(tile);
          }}, 480);
        }});
        tile.addEventListener('contextmenu', function(event) {{
          if (editing || pressed === tile) event.preventDefault();
        }});
      }});

      document.addEventListener('pointermove', function(event) {{
        if (!pressed || (pointerId !== null && event.pointerId !== pointerId)) return;
        if (!editing) {{
          if (Math.abs(event.clientX - startX) > 8 || Math.abs(event.clientY - startY) > 8) {{
            window.clearTimeout(holdTimer);
            pressed = null;
            pointerId = null;
          }}
          return;
        }}
        event.preventDefault();
        movePressedTile(event.clientX);
      }}, {{ capture: true, passive: false }});

      const finishPointer = function(event) {{
        window.clearTimeout(holdTimer);
        if (!pressed || (pointerId !== null && event.pointerId !== pointerId)) return;
        if (editing) {{
          suppressClickUntil = Date.now() + 350;
          saveOrder();
          stopDragging();
          event.preventDefault();
        }} else {{
          pressed = null;
          pointerId = null;
        }}
      }};
      document.addEventListener('pointerup', finishPointer, {{ capture: true, passive: false }});
      document.addEventListener('pointercancel', finishPointer, {{ capture: true, passive: false }});

      strip.addEventListener('click', function(event) {{
        if (!editing && Date.now() > suppressClickUntil) return;
        event.preventDefault();
        event.stopImmediatePropagation();
      }}, true);
      if (done) {{
        done.addEventListener('click', function(event) {{
          event.preventDefault();
          event.stopPropagation();
          leaveEditing();
        }});
      }}
      document.addEventListener('keydown', function(event) {{
        if (editing && event.key === 'Escape') leaveEditing();
      }});
    }}
    wireHomeReorder();
    function togglePlugin(link) {{
      if (!link || link.dataset.busy === '1') return;
      link.dataset.busy = '1';
      link.classList.add('pending');
      fetch(link.href, {{ cache: 'no-store' }}).then(function(response) {{
        if (!response.ok) throw new Error('Toggle failed');
        const enabled = link.getAttribute('aria-pressed') !== 'true';
        const container = link.closest('.plugin-card,tr');
        if (link.matches('.card-load,.load-dot')) link.textContent = enabled ? 'ON' : 'OFF';
        link.setAttribute('aria-pressed', enabled ? 'true' : 'false');
        if (container) {{
          container.classList.toggle('enabled', enabled);
          container.classList.toggle('blocked', !enabled);
          const status = container.querySelector('.preset-plugin-status');
          if (status) status.textContent = enabled ? '[enabled]' : '[disabled]';
        }}
        updatePresetEditorCount();
        link.classList.remove('pending');
        delete link.dataset.busy;
      }}).catch(function() {{
        link.classList.remove('pending');
        link.classList.add('toggle-error');
        delete link.dataset.busy;
        setTimeout(function() {{ link.classList.remove('toggle-error'); }}, 900);
      }});
    }}
    document.addEventListener('click', function(event) {{
      const link = event.target.closest('a,button');
      if (link && link.matches('.card-load,.load-dot,.preset-plugin-card')) {{
        event.preventDefault();
        if (link._sieveToggleTimer) clearTimeout(link._sieveToggleTimer);
        link._sieveToggleTimer = setTimeout(function() {{
          link._sieveToggleTimer = 0;
          togglePlugin(link);
        }}, 230);
        return;
      }}
      if (link) link.classList.add('pressed');
    }});
    document.addEventListener('dblclick', function(event) {{
      const target = event.target.closest('[data-details]');
      if (!target || !target.dataset.details) return;
      const toggle = event.target.closest('.card-load,.load-dot,.preset-plugin-card');
      if (toggle && toggle._sieveToggleTimer) {{
        clearTimeout(toggle._sieveToggleTimer);
        toggle._sieveToggleTimer = 0;
      }}
      event.preventDefault();
      event.stopPropagation();
      go(target.dataset.details);
    }});
    document.addEventListener('click', function(event) {{
      const popover = document.getElementById('editorIconPopover');
      const trigger = document.getElementById('presetIconPreview');
      if (popover && trigger && !popover.contains(event.target) && !trigger.contains(event.target)) {{
        popover.classList.add('hidden');
        trigger.setAttribute('aria-expanded', 'false');
        const tile = trigger.closest('.preset-live-tile');
        if (tile) tile.classList.remove('icon-open');
      }}
    }});
    document.querySelectorAll('.preset-inline-edit').forEach(function(element) {{
      element.addEventListener('keydown', function(event) {{
        if (event.key === 'Enter') {{ event.preventDefault(); element.blur(); }}
      }});
      element.addEventListener('blur', function() {{
        if (!(element.textContent || '').trim()) element.textContent = element.dataset.fallback || '';
      }});
    }});
  </script>
</body>
</html>";
        }

        private void ResizeForCurrentScreen()
        {
            var mode = _screen == "home" ? "home"
                : _screen == "history" ? "history"
                : "workspace";
            if (string.Equals(_layoutMode, mode, StringComparison.Ordinal))
                return;

            _layoutMode = mode;
            var size = mode == "home" ? new Size(920, 320)
                : mode == "history" ? new Size(1120, 460)
                : new Size(1180, 610);
            var minimum = mode == "home" ? new Size(860, 300)
                : mode == "history" ? new Size(760, 350)
                : new Size(940, 500);
            Application.Instance.AsyncInvoke(() =>
            {
                MinimumSize = minimum;
                ClientSize = size;
            });
        }

        private string RenderHome()
        {
            var groups = BuildGroups();
            var enabled = groups.Count(group => group.Load);
            var tiles = new List<HomeMenuTile>
            {
                new HomeMenuTile
                {
                    Key = "builtin:basics",
                    Markup = @"<a class='home-tile home-reorder-item fill' data-home-key='builtin:basics' href='/basics'><strong>Basics</strong><em>Native Grasshopper only</em></a>"
                },
                new HomeMenuTile
                {
                    Key = "builtin:all",
                    Markup = "<a class='home-tile home-reorder-item' data-home-key='builtin:all' href='/all'><strong>All Plugins</strong><em>Enable every managed plugin</em></a>"
                }
            };
            if (_settings.Presets.Count == 0)
            {
                tiles.Add(new HomeMenuTile
                {
                    Key = "action:no-preset",
                    Markup = "<a class='home-tile home-reorder-item disabled' data-home-key='action:no-preset' href='/new-preset'><strong>No preset</strong><em>Create one with +</em></a>"
                });
            }
            else
            {
                foreach (var preset in _settings.Presets)
                {
                    var key = HomePresetKey(preset);
                    tiles.Add(new HomeMenuTile
                    {
                        Key = key,
                        Markup = $@"<div class='home-tile home-reorder-item preset-home' data-home-key='{Attr(key)}' data-preset='{Attr(preset.Name)}'>
  <a class='home-tile-main' href='/apply-preset?name={Url(preset.Name)}&launch=1'>{PresetIconMarkup(PresetIcon(preset))}<strong>{H(preset.Name)}</strong><em>{H(FirstNonEmpty(preset.Description, preset.PluginPaths.Count + " plugins"))}</em></a>
  <details class='preset-menu'><summary title='Preset actions' aria-label='Preset actions'>&#8942;</summary><div><a href='/edit-preset?name={Url(preset.Name)}'>Edit</a><a href='/export-preset-package?name={Url(preset.Name)}'>Export package</a><a href='/export-preset?name={Url(preset.Name)}'>Export as .txt</a><a href='/delete-preset?name={Url(preset.Name)}'>Delete</a></div></details>
</div>"
                    });
                }
            }
            tiles.Add(new HomeMenuTile
            {
                Key = "action:new-preset",
                Markup = "<a class='home-tile home-reorder-item plus' data-home-key='action:new-preset' href='/new-preset'><strong>+</strong><em>Make preset</em></a>"
            });
            tiles.Add(new HomeMenuTile
            {
                Key = "action:document",
                Markup = "<a class='home-tile home-reorder-item document-home' data-home-key='action:document' href='/document'><strong>Open File</strong><em>Analyze required plugins</em></a>"
            });
            var tileMarkup = string.Join("", OrderHomeTiles(tiles).Select(tile => tile.Markup));
            var packageNotice = string.IsNullOrWhiteSpace(_packageNotice)
                ? string.Empty
                : $"<div class='package-notice'><span>{H(_packageNotice)}</span><a href='/dismiss-package-notice' aria-label='Dismiss'>&times;</a></div>";

            return $@"
<div class='home'>
  <header class='home-head'>
    {Logo}
    <div class='home-meta'>{groups.Count} unique / {enabled} active / {ScanAge()}</div>
  </header>
  {packageNotice}
  <main class='home-main'>
    <div class='home-grid home-scroll'>
      {tileMarkup}
    </div>
    <button class='home-reorder-done' id='homeReorderDone' type='button'>Done</button>
    <a class='manual-selection' href='/manual'><span><strong>Manual selection</strong><em>Choose plugins individually</em></span><b aria-hidden='true'>&#8594;</b></a>
  </main>
  <footer class='home-foot'>
    <a class='settings-trigger' href='/settings'>Settings</a>
  </footer>
</div>";
        }

        private static string RenderEmptyLibraryPrompt()
        {
            return $@"
<div class='empty-library-layer' role='dialog' aria-modal='true' aria-labelledby='emptyLibraryTitle' aria-describedby='emptyLibraryDescription'>
  <section class='empty-library-card'>
    {Mark}
    <div class='empty-library-copy'>
      <h1 id='emptyLibraryTitle'>No plug-ins found yet</h1>
      <p id='emptyLibraryDescription'>Scan this computer for Grasshopper plug-ins, or import a Sieve package from another setup.</p>
    </div>
    <div class='empty-library-actions'>
      <a class='empty-library-action primary' href='/scan'>
        <span>Scan</span>
        <em>Find installed plug-ins</em>
        <b aria-hidden='true'>&#8594;</b>
      </a>
      <a class='empty-library-action' href='/import-package'>
        <span>Import</span>
        <em>Open a Sieve package</em>
        <b aria-hidden='true'>&#8593;</b>
      </a>
    </div>
  </section>
</div>";
        }

        private List<HomeMenuTile> OrderHomeTiles(IReadOnlyCollection<HomeMenuTile> tiles)
        {
            var byKey = tiles.ToDictionary(tile => tile.Key, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<HomeMenuTile>();
            foreach (var key in _settings.HomeTileOrder)
            {
                if (byKey.TryGetValue(key, out var tile))
                {
                    ordered.Add(tile);
                    byKey.Remove(key);
                }
            }
            ordered.AddRange(tiles.Where(tile => byKey.ContainsKey(tile.Key)));
            return ordered;
        }

        private static string HomePresetKey(SievePreset preset)
        {
            return "preset:" + preset.Id;
        }

        private string RenderDocument()
        {
            var result = _documentResult;
            var recommendedPreset = FindRecommendedPreset();
            var rows = result == null
                ? "<tr><td colspan='5' class='empty-row'>Drop a Grasshopper file or choose one from disk.</td></tr>"
                : string.Join("", result.Matches.Select(RenderDocumentMatch));
            var notes = result == null || result.Notes.Count == 0
                ? string.Empty
                : $"<details class='review' open><summary>Notes</summary><pre>{H(string.Join(Environment.NewLine, result.Notes))}</pre></details>";
            var title = result == null ? "Document" : $"Document / {H(result.FileName)}";
            var compatibility = result == null ? string.Empty : RenderCompatibility(result);
            var canCreateLoadSet = result != null && result.Matches.Count > 0;
            var loadSetActions = canCreateLoadSet
                ? $@"<footer class='workspace-panel-footer document-actions'>
    <span>{result.Matches.Count} {(result.Matches.Count == 1 ? "requirement" : "requirements")} detected</span>
    <div><a href='/document-new-preset'>New preset</a><a href='/document-load'>Load set</a><a href='/document-preflight'>Preflight</a><a class='primary' href='/document-load?launch=1'>Load + launch</a></div>
  </footer>"
                : string.Empty;

            var recommendation = recommendedPreset == null
                ? string.Empty
                : $"<section class='document-recommendation'><span>Project preset</span><strong>{PresetIconMarkup(PresetIcon(recommendedPreset))}{H(recommendedPreset.Name)}</strong><a href='/apply-preset?name={Url(recommendedPreset.Name)}&launch=1'>Use + launch</a></section>";
            var association = result == null || string.IsNullOrWhiteSpace(result.SourcePath) || _settings.Presets.Count == 0
                ? string.Empty
                : $"<details class='review'><summary>Associate this document folder</summary><div class='association-list'>{string.Join("", _settings.Presets.Select(preset => $"<a href='/associate-document-preset?name={Url(preset.Name)}'>{PresetIconMarkup(PresetIcon(preset))}{H(preset.Name)}</a>"))}</div></details>";

            return $@"
<div class='workspace-page document-page'>
  <header class='history-head workspace-head'>
    <a class='history-back' href='/home' title='Back' aria-label='Back'>&#8592;</a>
    <div class='history-title'><h1>{title}</h1><div class='manual-meta'>Scan a .gh or .ghx file, including component signatures inside clusters.</div></div>
  </header>
  <main class='workspace-body'>
  <section class='benchmark workspace-panel document-workspace-panel'>
    <header class='benchmark-head'><div><span>Document analysis</span><strong>Grasshopper requirements</strong><em>Inspect required plug-ins and match them against the current Sieve scan.</em></div></header>
    <div class='document-panel-scroll'>
      {compatibility}
      <section id='dropZone' class='drop-zone'>
        <strong>Drop Grasshopper file here</strong>
        <span>.gh / .ghx document analysis</span>
        <a class='document-choose' href='/choose-document'>Choose file</a>
      </section>
      <div class='benchmark-ranking document-table'>
        <table><thead><tr><th>Status</th><th>Required</th><th>Requested version</th><th>Using</th><th>Note</th></tr></thead><tbody>{rows}</tbody></table>
      </div>
      {recommendation}
      {association}
      {notes}
    </div>
    {loadSetActions}
  </section>
  </main>
</div>";
        }

        private static string RenderCompatibility(DocumentAnalysisResult result)
        {
            var summary = DocumentCompatibilitySummary.From(result);
            var tone = summary.State == DocumentCompatibilityState.Missing || summary.State == DocumentCompatibilityState.Blocked
                ? "missing"
                : summary.State == DocumentCompatibilityState.Review
                    ? "review"
                    : summary.State == DocumentCompatibilityState.NoRequirements
                        ? "unknown"
                        : "ready";

            return $@"
<section class='compatibility compatibility-{tone}' aria-label='Compatibility'>
  <div class='compatibility-status'>
    <span>Compatibility</span>
    <strong>{H(summary.Label)}</strong>
    <em>{H(summary.Description)}</em>
  </div>
  <div class='compatibility-counts'>
    <div><strong>{summary.MatchedCount}</strong><span>Matched</span></div>
    <div><strong>{summary.ClosestCount}</strong><span>Alternatives</span></div>
    <div><strong>{summary.MissingCount}</strong><span>Missing</span></div>
    {(summary.BlockedCount > 0 ? $"<div><strong>{summary.BlockedCount}</strong><span>Blocked</span></div>" : string.Empty)}
  </div>
</section>";
        }

        private string RenderDocumentMatch(DocumentPluginMatch match)
        {
            var candidate = match.Candidate;
            var usingText = candidate == null ? "" : $"{candidate.Name} / {candidate.Version} / {CompactPath(candidate.OriginalPath)}";
            var rowClass = match.Status == "Missing" || match.Status == "Blocked"
                ? "missing blocked"
                : match.Status == "Closest"
                    ? "closest enabled"
                    : "matched enabled";
            return $@"
<tr class='{rowClass}'>
  <td>{H(match.Status)}</td>
  <td><strong>{H(match.Requirement.Name)}</strong></td>
  <td>{H(match.Requirement.Version)}</td>
  <td class='path-cell'>{H(usingText)}</td>
  <td>{H(match.Note)}</td>
</tr>";
        }

        private string RenderScanSettings()
        {
            var defaults = _scanner.GetDefaultRootOptions();
            var custom = _settings.CustomPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var enabledCount = GetEnabledScanRoots().Count;
            var defaultRows = string.Join("", defaults.Select(path => RenderScanPathRow(path, true)));
            var customRows = custom.Count == 0
                ? "<div class='scan-path-empty'>No custom folders. Add only locations that contain Grasshopper plugins.</div>"
                : string.Join("", custom.Select(path => RenderScanPathRow(path, false)));
            var startClass = enabledCount == 0 && !_isScanning ? "scan-start disabled" : "scan-start";
            var startHref = _isScanning ? "/scan-progress" : enabledCount == 0 ? "/scan-settings" : "/scan-start";
            var startText = _isScanning
                ? "View live scan"
                : $"Scan {enabledCount} {(enabledCount == 1 ? "folder" : "folders")}";

            return $@"
<div class='scan-workflow'>
  <header class='scan-workflow-head'>
    <div><a class='back' href='/manual'>Back</a><h1>Scan settings</h1><span>Choose exactly where Sieve looks for Grasshopper plugins.</span></div>
    <a class='{startClass}' href='{startHref}'>{startText}</a>
  </header>
  <main class='scan-settings-main'>
    <section class='scan-root-section'>
      <header><div><span>Detected</span><h2>Default folders</h2></div><em>{defaults.Count} locations</em></header>
      <div class='scan-path-list'>{defaultRows}</div>
    </section>
    <section class='scan-root-section'>
      <header><div><span>Optional</span><h2>Custom folders</h2></div><a href='/add-path?return=scan-settings'>Add folder</a></header>
      <div class='scan-path-list'>{customRows}</div>
    </section>
    <footer class='scan-settings-foot'><span>Last completed scan</span><strong>{H(ScanAge())}</strong><em>{_candidates.Count} cached files</em></footer>
  </main>
</div>";
        }

        private string RenderScanPathRow(string path, bool isDefault)
        {
            var exists = Directory.Exists(path);
            var enabled = exists && !_settings.DisabledScanPaths.Contains(path, StringComparer.OrdinalIgnoreCase);
            var toggle = exists
                ? $"<a class='scan-path-toggle {(enabled ? "enabled" : "")}' role='switch' aria-checked='{(enabled ? "true" : "false")}' href='/scan-path-toggle?path={Url(Encode(path))}&amp;enabled={(enabled ? "0" : "1")}'><span></span><b>{(enabled ? "On" : "Off")}</b></a>"
                : "<span class='scan-path-missing'>Not found</span>";
            var remove = isDefault
                ? string.Empty
                : $"<a class='scan-path-remove' href='/remove-path?path={Url(Encode(path))}&amp;return=scan-settings'>Remove</a>";

            return $@"
<article class='scan-path-row {(!exists ? "missing" : "")}'>
  <div><span>{(isDefault ? "Default" : "Custom")}</span><strong title='{Attr(path)}'>{H(path)}</strong><em>{(exists ? "Available" : "Folder is not currently available")}</em></div>
  <nav>{remove}{toggle}</nav>
</article>";
        }

        private string RenderScanProgress()
        {
            var progress = _scanProgress;
            var recent = progress.RecentMessages == null || progress.RecentMessages.Count == 0
                ? "<li>Waiting for scanner activity...</li>"
                : string.Join("", progress.RecentMessages.Select(message => $"<li>{H(message)}</li>"));
            var action = progress.IsComplete
                ? progress.HasError || progress.IsCancelled
                    ? "<a id='scanDoneAction' class='scan-progress-primary' href='/scan-settings'>Back to settings</a>"
                    : "<a id='scanDoneAction' class='scan-progress-primary' href='/scan-finished'>View plugins</a>"
                : "<a id='scanCancelAction' class='scan-progress-secondary' href='/scan-cancel'>Cancel</a>";

            return $@"
<div class='scan-workflow scan-progress-page' id='scanProgressPage'>
  <header class='scan-workflow-head'>
    <div><a class='back' href='/scan-settings'>Settings</a><h1 id='scanPhase'>{H(progress.Phase)}</h1><span id='scanMessage'>{H(progress.Message)}</span></div>
    <div id='scanProgressAction'>{action}</div>
  </header>
  <main class='scan-progress-main'>
    <section class='scan-progress-meter'>
      <div><strong id='scanPercent'>{progress.Percent}%</strong><span id='scanCounter'>{progress.FilesProcessed} / {progress.TotalFiles} files</span></div>
      <div class='scan-progress-track' role='progressbar' aria-valuemin='0' aria-valuemax='100' aria-valuenow='{progress.Percent}'><span id='scanProgressBar' style='width:{progress.Percent}%'></span></div>
    </section>
    <section class='scan-current'>
      <span>Current location</span>
      <strong id='scanCurrentPath'>{H(FirstNonEmpty(progress.CurrentPath, "Preparing scan..."))}</strong>
    </section>
    <section class='scan-activity'>
      <header><span>Live activity</span><strong id='scanDiscovered'>{progress.FilesDiscovered} discovered</strong></header>
      <ol id='scanActivityList'>{recent}</ol>
    </section>
  </main>
</div>";
        }

        private string RenderManual()
        {
            var groups = BuildGroups();
            var visibleGroups = GetVisibleGroups().ToList();
            var enabled = groups.Count(group => group.Load);
            var duplicateGroups = groups.Count(group => BuildReleases(group).Count > 1);
            var rows = visibleGroups.Count == 0
                ? "<tr><td colspan='8' class='empty-row'>No plugins in this view. Scan, change filters, or add a path.</td></tr>"
                : string.Join("", visibleGroups.Select(RenderGroupRow));
            var pluginView = _settings.PluginViewMode == "list"
                ? $"<div class='table-wrap plugin-list-view'><table><thead><tr><th>Load</th><th>Pin</th><th>Plugin</th><th>Version</th><th>Type</th><th>Copies</th><th>Active path</th><th>Variant</th></tr></thead><tbody>{rows}</tbody></table></div>"
                : RenderPluginGrid(visibleGroups);

            return $@"
<div class='workspace-page manual-selection-page'>
  <header class='history-head workspace-head'>
    <a class='history-back' href='/home' title='Back' aria-label='Back'>&#8592;</a>
    <div class='history-title'><h1>Manual selection</h1><div class='manual-meta'>Choose managed Grasshopper plug-ins individually.</div></div>
  </header>
  <main class='workspace-body'>
  <section class='benchmark workspace-panel manual-workspace-panel'>
    <header class='benchmark-head'>
      <div><span>Plugin selection</span><strong>Managed plug-ins</strong><em>{enabled} active / {groups.Count} unique / {_candidates.Count} files / {duplicateGroups} duplicate groups / {ScanAge()}</em></div>
      <a href='{(_isScanning ? "/scan-progress" : "/scan")}'>{(_isScanning ? "View scan" : "Scan plug-ins")}</a>
    </header>
    <section class='controls'>
      <form class='search' onsubmit='applySearch(); return false'><input id='searchBox' type='search' value='{Attr(_query)}' placeholder='Search plugin, version, path'><button type='submit'>Search</button></form>
      <a class='{(_showOnlyDuplicates ? "active" : "")}' href='/filter?dupes={(_showOnlyDuplicates ? "0" : "1")}&q={Url(_query)}'>Duplicates</a>
      <a href='/add-path'>Add path</a>
      <div class='view-switch' aria-label='Plugin view'><a class='{(_settings.PluginViewMode == "grid" ? "active" : "")}' href='/view?mode=grid' title='Grid view'>Grid</a><a class='{(_settings.PluginViewMode == "list" ? "active" : "")}' href='/view?mode=list' title='List view'>List</a></div>
    </section>
    <div class='manual-plugin-region {(_settings.PluginViewMode == "list" ? "list-region" : "grid-region")}'>{pluginView}</div>
    <details class='review workspace-review'>
      <summary>Scan review</summary>
      <pre>{H(_settings.LastScanReport)}</pre>
      {RenderScanChanges()}
      <div class='paths'>{RenderPaths()}</div>
    </details>
    <footer class='workspace-panel-footer'>
      <span>{enabled} active {(enabled == 1 ? "plug-in" : "plug-ins")}</span>
      <div><a href='/preflight'>Preflight</a><a class='primary' href='/launch'>Launch selected</a></div>
    </footer>
  </section>
  </main>
</div>";
        }

        private string RenderPresetEditor()
        {
            var groups = BuildGroups();
            var editingPreset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, _editingPresetName, StringComparison.OrdinalIgnoreCase));
            var presetIcon = PresetIcon(editingPreset ?? new SievePreset());
            var presetName = editingPreset?.Name ?? NextPresetName("New preset");
            var presetDescription = editingPreset?.Description ?? string.Empty;
            var enabled = groups.Count(group => group.Load);
            var cards = groups.Count == 0
                ? "<div class='plugin-grid-empty'>No plugins are available. Return to Manual Selection and run a scan.</div>"
                : string.Join("", groups.Select(RenderPresetGroupCard));

            return $@"
<div class='preset-editor'>
  <header class='preset-editor-head history-head'>
    <a class='history-back' href='/home' title='Back' aria-label='Back'>&#8592;</a>
    <div class='history-title'><h1>{(editingPreset == null ? "Create preset" : "Edit preset")}</h1><div class='manual-meta'>Preset editor</div></div>
    <div class='preset-editor-actions'><span data-preset-count>{enabled} {(enabled == 1 ? "plugin" : "plugins")}</span><button type='button' onclick='savePreset()'>{(editingPreset == null ? "Save preset" : "Update preset")}</button></div>
  </header>
  <section class='preset-editor-identity'>
    <input id='presetIcon' type='hidden' value='{Attr(presetIcon)}'>
    <article class='preset-live-tile'>
      <div class='preset-live-icon-control'>
        <button id='presetIconPreview' class='preset-live-icon' type='button' title='Choose preset icon' aria-label='Choose preset icon' aria-expanded='false' onclick='togglePresetIconPicker(event)'>{PresetIconMarkup(presetIcon)}</button>
        <div id='editorIconPopover' class='editor-icon-popover hidden' role='dialog' aria-label='Choose preset icon'>{RenderIconOptions(presetIcon)}</div>
      </div>
      <strong id='presetName' class='preset-inline-edit' contenteditable='true' spellcheck='false' data-fallback='{Attr(presetName)}'>{H(presetName)}</strong>
      <em id='presetDescription' class='preset-inline-edit' contenteditable='true' spellcheck='false' data-placeholder='Description'>{H(presetDescription)}</em>
      <em data-preset-count>{enabled} {(enabled == 1 ? "plugin" : "plugins")}</em>
    </article>
  </section>
  <section class='preset-editor-tools'>
    <input type='search' placeholder='Search plugins' oninput='filterPresetPlugins(this.value)'>
    <button type='button' onclick='setPresetPlugins(true)'>Select all</button>
    <button type='button' onclick='setPresetPlugins(false)'>Clear</button>
    <span id='presetSearchCount' aria-live='polite'></span>
    <span data-preset-count>{enabled} {(enabled == 1 ? "plugin" : "plugins")}</span>
  </section>
  <section class='preset-plugin-grid'>{cards}</section>
</div>";
        }

        private string RenderPresetGroupCard(PluginGroup group)
        {
            var version = GroupVersionSummary(group);
            var search = string.Join(" ", new[] { group.Name, version }.Concat(group.Variants.SelectMany(candidate => new[]
            {
                candidate.Name,
                candidate.ComponentName,
                candidate.Kind,
                candidate.Version,
                candidate.Category,
                candidate.SubCategory,
                candidate.OriginalPath
            }))).ToLowerInvariant();
            var enabled = group.Load;

            return $@"
<a class='plugin-card preset-plugin-card {(enabled ? "enabled" : "blocked")}' role='button' aria-pressed='{(enabled ? "true" : "false")}' href='/toggle?key={Url(Encode(group.Key))}' data-search='{Attr(search)}' data-details='/details?key={Url(Encode(group.Key))}&amp;from=preset' title='{Attr(group.Name + " / " + version + " / double-click for files and versions")}'>
  <span class='mono-icon plugin-logo'>{PluginFamilyIconMarkup(group)}</span>
  <strong>{H(group.Name)}</strong>
  <span class='preset-plugin-status'>{(enabled ? "[enabled]" : "[disabled]")}</span>
</a>";
        }

        private string RenderPluginGrid(List<PluginGroup> groups)
        {
            if (groups.Count == 0)
                return "<div class='plugin-grid-empty'>No plugins in this view. Scan, change filters, or add a path.</div>";

            return "<section class='plugin-grid'>" + string.Join("", groups.Select(RenderGroupCard)) + "</section>";
        }

        private string RenderGroupCard(PluginGroup group)
        {
            var selected = group.Variants.FirstOrDefault(candidate => candidate.Load) ?? GetPreferredVariant(group.Variants);
            var kind = string.Join(" / ", group.Variants.Select(candidate => candidate.Kind).Distinct(StringComparer.OrdinalIgnoreCase));
            var version = GroupVersionSummary(group);
            var pinText = IsPinned(group) ? "Pinned" : "Pin";

            return $@"
<article class='plugin-card {(group.Load ? "enabled" : "blocked")}' data-details='/details?key={Url(Encode(group.Key))}&amp;from=manual' title='{Attr(group.Name + " / " + version + " / double-click for files and versions")}'>
  <header>
    <a class='plugin-card-identity' href='/details?key={Url(Encode(group.Key))}'><span class='mono-icon plugin-logo'>{PluginFamilyIconMarkup(group)}</span><span><strong>{H(group.Name)}</strong><small>{H(version)} / {H(kind)}</small></span></a>
    <a class='card-load' role='button' aria-pressed='{(group.Load ? "true" : "false")}' href='/toggle?key={Url(Encode(group.Key))}'>{(group.Load ? "ON" : "OFF")}</a>
  </header>
  <div class='plugin-card-meta'><span>{group.Variants.Count} {(group.Variants.Count == 1 ? "file" : "files")} / {BuildReleases(group).Count} {(BuildReleases(group).Count == 1 ? "release" : "releases")}</span><a class='{(IsPinned(group) ? "pinned" : "")}' href='/pin?key={Url(Encode(group.Key))}'>{pinText}</a></div>
  <footer><span title='{Attr(selected.OriginalPath)}'>{H(CompactPath(selected.OriginalPath))}</span><a href='/details?key={Url(Encode(group.Key))}'>Details</a></footer>
</article>";
        }

        private string RenderGroupRow(PluginGroup group)
        {
            var selected = group.Variants.FirstOrDefault(candidate => candidate.Load) ?? GetPreferredVariant(group.Variants);
            var kind = string.Join(" / ", group.Variants.Select(candidate => candidate.Kind).Distinct(StringComparer.OrdinalIgnoreCase));
            var version = GroupVersionSummary(group);
            var variants = group.Variants.Count == 1
                ? "<span class='muted'>single</span>"
                : $"<details class='variants'><summary>{VariantSummary(group)}</summary>{string.Join("", group.Variants.Select(RenderVariant))}</details>";

            return $@"
<tr class='{(group.Load ? "enabled" : "blocked")}' data-details='/details?key={Url(Encode(group.Key))}&amp;from=manual' title='Double-click for files and versions'>
  <td><a class='load-dot' role='button' aria-pressed='{(group.Load ? "true" : "false")}' href='/toggle?key={Url(Encode(group.Key))}'>{(group.Load ? "ON" : "OFF")}</a></td>
  <td><a class='pin-dot {(IsPinned(group) ? "pinned" : "")}' href='/pin?key={Url(Encode(group.Key))}'>{(IsPinned(group) ? "PIN" : "+")}</a></td>
  <td><a class='plugin-cell plugin-link' href='/details?key={Url(Encode(group.Key))}'><span class='mono-icon plugin-logo'>{PluginFamilyIconMarkup(group)}</span><strong>{H(group.Name)}</strong></a></td>
  <td>{H(version)}</td>
  <td>{H(kind)}</td>
  <td>{group.Variants.Count}</td>
  <td class='path-cell'>{H(CompactPath(selected.OriginalPath))}</td>
  <td>{variants}</td>
</tr>";
        }

        private string RenderVariant(PluginCandidate candidate)
        {
            var selected = candidate.Load ? "selected" : "";
            var label = candidate.Kind == "GHUSER"
                ? FirstNonEmpty(candidate.SubCategory, "Uncategorized")
                : string.IsNullOrWhiteSpace(candidate.Version) ? candidate.Kind : $"{candidate.Kind} / {candidate.Version}";
            var detail = candidate.Kind == "GHUSER"
                ? $"{FirstNonEmpty(candidate.ComponentName, Path.GetFileNameWithoutExtension(candidate.OriginalPath))}  |  {CompactPath(candidate.OriginalPath)}"
                : CompactPath(candidate.OriginalPath);
            if (candidate.Kind == "GHUSER")
                return $"<span class='variant {selected}'><span>{H(label)}</span><small>{H(detail)}</small></span>";

            return $"<a class='variant {selected}' href='/variant?path={Url(Encode(candidate.OriginalPath))}'><span>{H(label)}</span><small>{H(detail)}</small></a>";
        }

        private string RenderPresetPills()
        {
            if (_settings.Presets.Count == 0)
                return "<span class='muted'>No presets yet</span>";

            return string.Join("", _settings.Presets.Select(preset => $@"
<span class='preset-pill'><a href='/apply-preset?name={Url(preset.Name)}'>{PresetIconMarkup(PresetIcon(preset))}{H(preset.Name)}</a><a href='/apply-preset?name={Url(preset.Name)}&launch=1'>Launch</a><a href='/edit-preset?name={Url(preset.Name)}'>Edit</a><a href='/duplicate-preset?name={Url(preset.Name)}'>Copy</a><a href='/associate-preset?name={Url(preset.Name)}'>Folder</a><a href='/move-preset?name={Url(preset.Name)}&direction=up'>Up</a><a href='/move-preset?name={Url(preset.Name)}&direction=down'>Down</a><a href='/export-preset?name={Url(preset.Name)}'>Export</a><a href='/delete-preset?name={Url(preset.Name)}'>Delete</a></span>"));
        }

        private static string RenderIconOptions(string selectedIcon)
        {
            var sieveIcons = new[]
            {
                new[] { "orbit", "Orbit" }, new[] { "sprout", "Sprout" }, new[] { "spark", "Spark" }, new[] { "wave", "Wave" },
                new[] { "grid", "Grid" }, new[] { "bridge", "Bridge" }, new[] { "knot", "Knot" }, new[] { "prism", "Prism" },
                new[] { "comet", "Comet" }, new[] { "radar", "Radar" }, new[] { "sun", "Sun" }, new[] { "moon", "Moon" },
                new[] { "flag", "Flag" }, new[] { "bolt", "Bolt" }, new[] { "cube", "Cube" }, new[] { "code", "Code" },
                new[] { "mask", "Mask" }, new[] { "beacon", "Beacon" }, new[] { "loop", "Loop" }, new[] { "pebble", "Pebble" }
            };

            var streamline = string.Join("", GetStreamlineIconNames().Select(name =>
            {
                var key = "streamline:" + name;
                var label = StreamlineIconLabel(name);
                return $"<button type='button' class='icon-choice {(string.Equals(key, selectedIcon, StringComparison.OrdinalIgnoreCase) ? "selected" : string.Empty)}' data-icon='{Attr(key)}' title='{Attr(label)}' aria-label='{Attr(label)}' onclick='choosePresetIcon(this)'>{PresetIconMarkup(key)}<small>{H(label)}</small></button>";
            }));
            var sieve = string.Join("", sieveIcons.Select(icon =>
                $"<button type='button' class='icon-choice {(icon[0] == selectedIcon ? "selected" : string.Empty)}' data-icon='{icon[0]}' title='{icon[1]}' aria-label='{icon[1]}' onclick='choosePresetIcon(this)'>{PresetIconMarkup(icon[0])}<small>{icon[1]}</small></button>"));

            return $"<section class='icon-section'><strong>Streamline</strong><div class='icon-choice-grid'>{streamline}</div></section><section class='icon-section'><strong>Sieve</strong><div class='icon-choice-grid'>{sieve}</div></section>";
        }

        private static string PresetIcon(SievePreset preset)
        {
            return NormalizePresetIcon(preset?.Icon);
        }

        private const string DefaultPresetIcon = "streamline:Coffee-Mug--Streamline-Core";

        private static readonly HashSet<string> PresetIconKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "orbit", "sprout", "spark", "wave", "grid", "bridge", "knot", "prism", "comet", "radar",
            "sun", "moon", "flag", "bolt", "cube", "code", "mask", "beacon", "loop", "pebble"
        };

        private static string NormalizePresetIcon(string icon)
        {
            icon = (icon ?? string.Empty).Trim();
            if (icon.StartsWith("streamline:", StringComparison.OrdinalIgnoreCase))
            {
                var requested = icon.Substring("streamline:".Length);
                var exact = GetStreamlineIconNames().FirstOrDefault(name => string.Equals(name, requested, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(exact))
                    return "streamline:" + exact;
            }

            var sieveKey = icon.ToLowerInvariant();
            return PresetIconKeys.Contains(sieveKey) ? sieveKey : DefaultPresetIcon;
        }

        private static List<string> GetStreamlineIconNames()
        {
            const string prefix = "Sieve.PresetIcons.";
            const string suffix = ".png";
            return typeof(SieveDialog).Assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                .Select(name => name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string StreamlineIconLabel(string name)
        {
            return (name ?? string.Empty)
                .Replace("--Streamline-Core", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace('-', ' ')
                .Trim();
        }

        private static string PresetIconMarkup(string icon)
        {
            var key = NormalizePresetIcon(icon);
            if (key.StartsWith("streamline:", StringComparison.Ordinal))
            {
                var name = key.Substring("streamline:".Length);
                return $"<span class='preset-icon streamline-icon' aria-hidden='true'><img src='/preset-icon.png?name={Url(name)}' alt=''></span>";
            }

            var drawing = key switch
            {
                "orbit" => "<ellipse cx='12' cy='12' rx='9' ry='4.5'/><ellipse cx='12' cy='12' rx='4.5' ry='9'/><circle class='fill' cx='12' cy='12' r='2.5'/>",
                "sprout" => "<path class='fill' d='M12 20v-7'/><path class='fill' d='M12 13C6 13 5 8 5 5c4 0 7 2 7 8Z'/><path d='M12 16c0-5 3-8 7-8 0 4-2 7-7 8Z'/>",
                "spark" => "<path class='fill' d='m12 2 2.1 7.9L22 12l-7.9 2.1L12 22l-2.1-7.9L2 12l7.9-2.1Z'/><circle cx='19' cy='5' r='1.2'/>",
                "wave" => "<path d='M2 14c3-7 6 7 10 0s7 7 10 0'/><path class='fill' d='M3 7h5v3H3zM16 14h5v3h-5z'/>",
                "grid" => "<rect class='fill' x='3' y='3' width='7' height='7' rx='1'/><rect x='14' y='3' width='7' height='7' rx='1'/><rect x='3' y='14' width='7' height='7' rx='1'/><rect class='fill' x='14' y='14' width='7' height='7' rx='1'/>",
                "bridge" => "<path d='M3 19h18M5 19v-4a7 7 0 0 1 14 0v4M9 19v-4a3 3 0 0 1 6 0v4'/><path class='fill' d='M3 20h18v2H3z'/>",
                "knot" => "<path d='M8 8a5 5 0 1 1 0 8l8-8a5 5 0 1 1 0 8L8 8Z'/><circle class='fill' cx='12' cy='12' r='2'/>",
                "prism" => "<path class='fill' d='m12 3 8 16H4z'/><path d='m12 3 4 8-4 8-4-8z'/>",
                "comet" => "<path class='fill' d='M4 17c4-1 5-6 10-9l2 2c-3 5-8 6-12 7Z'/><circle cx='17.5' cy='6.5' r='3.5'/><path d='m5 20 3-1M3 14l3-.2'/>",
                "radar" => "<path d='M4 20A11 11 0 0 1 20 4M8 20a7 7 0 0 1 12-8M12 20a3 3 0 0 1 3-3'/><path class='fill' d='m13 11 8-8-5 10Z'/>",
                "sun" => "<circle class='fill' cx='12' cy='12' r='4'/><path d='M12 2v3M12 19v3M2 12h3M19 12h3M5 5l2 2M17 17l2 2M19 5l-2 2M7 17l-2 2'/>",
                "moon" => "<path class='fill' d='M18 16.5A8 8 0 0 1 7.5 6 8 8 0 1 0 18 16.5Z'/><path d='m18 4 .8 1.7L21 6.5l-2.2.8L18 9l-.8-1.7-2.2-.8 2.2-.8Z'/>",
                "flag" => "<path d='M5 22V3'/><path class='fill' d='M6 4h13l-3 4 3 4H6z'/><circle cx='5' cy='3' r='1.5'/>",
                "bolt" => "<path class='fill' d='m14 2-9 12h6l-1 8 9-12h-6z'/>",
                "cube" => "<path class='fill' d='m12 2 8 4.5v9L12 20l-8-4.5v-9z'/><path d='m4 6.5 8 4.5 8-4.5M12 11v9'/>",
                "code" => "<path d='m8 5-5 7 5 7M16 5l5 7-5 7M14 3l-4 18'/><circle class='fill' cx='12' cy='12' r='1.5'/>",
                "mask" => "<path class='fill' d='M4 6c5-3 11-3 16 0v7c-3 5-13 5-16 0Z'/><circle cx='9' cy='11' r='1.4'/><circle cx='15' cy='11' r='1.4'/><path d='M9 15c2 1.2 4 1.2 6 0'/>",
                "beacon" => "<path class='fill' d='M9 10h6l2 11H7z'/><path d='M10 10V6a2 2 0 0 1 4 0v4M3 8l3 2M21 8l-3 2M5 3l2 4M19 3l-2 4'/>",
                "loop" => "<path d='M7 8a5 5 0 0 0 0 8c5 0 5-8 10-8a5 5 0 0 1 0 8'/><circle class='fill' cx='7' cy='8' r='2'/><circle class='fill' cx='17' cy='16' r='2'/>",
                "pebble" => "<circle class='fill' cx='7' cy='15' r='4'/><circle cx='14' cy='8' r='4'/><circle class='fill' cx='18' cy='16' r='3'/>",
                _ => "<path class='fill' d='m12 2 2.1 7.9L22 12l-7.9 2.1L12 22l-2.1-7.9L2 12l7.9-2.1Z'/><circle cx='19' cy='5' r='1.2'/>"
            };

            return $"<span class='preset-icon icon-{Attr(key)}' aria-hidden='true'><svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round'>{drawing}</svg></span>";
        }

        private string PluginFamilyIconMarkup(PluginGroup group)
        {
            var variantPaths = new HashSet<string>(
                group.Variants.Select(candidate => PluginCandidate.NormalizeOriginalPath(candidate.OriginalPath)),
                StringComparer.OrdinalIgnoreCase);
            var cached = _settings.PluginIconCache
                .Where(entry => IsSafePluginIcon(entry.IconDataUrl))
                .OrderByDescending(entry => entry.CapturedUtc, StringComparer.Ordinal)
                .FirstOrDefault(entry =>
                    !string.IsNullOrWhiteSpace(entry.PluginPath) &&
                    variantPaths.Contains(PluginCandidate.NormalizeOriginalPath(entry.PluginPath)));

            if (cached == null)
            {
                var family = group.Key.StartsWith("family:", StringComparison.OrdinalIgnoreCase)
                    ? group.Key.Substring("family:".Length)
                    : NormalizePluginFamily(group.Name);
                cached = _settings.PluginIconCache
                    .Where(entry => IsSafePluginIcon(entry.IconDataUrl))
                    .OrderByDescending(entry => entry.CapturedUtc, StringComparer.Ordinal)
                    .FirstOrDefault(entry =>
                        !string.IsNullOrWhiteSpace(entry.LibraryName) &&
                        string.Equals(NormalizePluginFamily(entry.LibraryName), family, StringComparison.Ordinal));
            }

            var icon = cached?.IconDataUrl;
            if (!IsSafePluginIcon(icon))
            {
                icon = group.Variants
                    .Where(candidate => IsSafePluginIcon(candidate.IconDataUrl))
                    .OrderBy(candidate => KindOrder(candidate.Kind))
                    .ThenByDescending(candidate => candidate.Load)
                    .ThenByDescending(candidate => ParseVersion(candidate.Version))
                    .Select(candidate => candidate.IconDataUrl)
                    .FirstOrDefault();
            }

            if (IsSafePluginIcon(icon))
                return $"<img src='{Attr(icon)}' alt=''>";

            return H(Initials(group.Name));
        }

        private static bool IsSafePluginIcon(string value)
        {
            const string prefix = "data:image/png;base64,";
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || value.Length > 180000)
                return false;

            for (var index = prefix.Length; index < value.Length; index++)
            {
                var character = value[index];
                if (!(character >= 'A' && character <= 'Z') && !(character >= 'a' && character <= 'z') &&
                    !(character >= '0' && character <= '9') && character != '+' && character != '/' && character != '=')
                    return false;
            }

            return true;
        }

        private string RenderPaths()
        {
            if (_settings.CustomPaths.Count == 0)
                return "<div class='muted'>Default paths only.</div>";

            return string.Join("", _settings.CustomPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Select(path => $"<div class='path-line'><span>{H(path)}</span><a href='/remove-path?path={Url(Encode(path))}'>Remove</a></div>"));
        }

        private string LaunchingPage()
        {
            return $@"<!doctype html>
<html>
<head>
  <meta charset='utf-8'>
  <style>{PageStyles}</style>
</head>
<body>
  <main class='launching is-working'>{Mark}<h1>Launching Grasshopper</h1></main>
</body>
</html>";
        }

        private void SetAll(bool load, bool persist = true)
        {
            foreach (var group in GetVisibleGroups())
                SetGroupLoad(group, load);
            if (persist)
                PersistCandidates();
        }

        private void SetEveryManagedPlugin(bool load)
        {
            RemoveUnsupportedCachedCandidates();
            foreach (var group in BuildGroups())
                SetGroupLoad(group, load);
            PersistCandidates();
        }

        private void ToggleGroup(string key)
        {
            var group = BuildGroups().FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
            if (group == null)
                return;
            SetGroupLoad(group, !group.Load);
            PersistCandidates();
        }

        private void SelectVariant(string originalPath)
        {
            var group = BuildGroups().FirstOrDefault(item => item.Variants.Any(candidate => string.Equals(candidate.OriginalPath, originalPath, StringComparison.OrdinalIgnoreCase)));
            if (group == null)
                return;
            var release = BuildReleases(group).FirstOrDefault(item =>
                item.Variants.Any(candidate => string.Equals(candidate.OriginalPath, originalPath, StringComparison.OrdinalIgnoreCase)));
            if (release != null)
                SelectRelease(group.Key, release.Key);
        }

        private void SelectRelease(string pluginKey, string releaseKey)
        {
            var group = BuildGroups().FirstOrDefault(item => string.Equals(item.Key, pluginKey, StringComparison.OrdinalIgnoreCase));
            var release = group == null
                ? null
                : BuildReleases(group).FirstOrDefault(item => string.Equals(item.Key, releaseKey, StringComparison.OrdinalIgnoreCase));
            if (group == null || release == null)
                return;

            var wasPinned = group.Variants.Any(candidate =>
                _settings.PinnedPluginPaths.Contains(candidate.OriginalPath, StringComparer.OrdinalIgnoreCase));
            foreach (var candidate in group.Variants)
                candidate.Load = release.Variants.Contains(candidate);
            if (wasPinned)
            {
                var familyPaths = group.Variants.Select(candidate => candidate.OriginalPath).ToList();
                _settings.PinnedPluginPaths.RemoveAll(path => familyPaths.Contains(path, StringComparer.OrdinalIgnoreCase));
                _settings.PinnedPluginPaths.AddRange(release.Variants.Select(candidate => candidate.OriginalPath));
            }
            PersistCandidates();
        }

        private static void SetGroupLoad(PluginGroup group, bool load)
        {
            foreach (var candidate in group.Variants)
                candidate.Load = false;
            if (load)
            {
                var release = BuildReleases(group)
                    .OrderByDescending(item => ParseVersion(item.Version))
                    .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (release != null)
                {
                    foreach (var candidate in release.Variants)
                        candidate.Load = true;
                }
            }
        }

        private bool SavePreset(string name, string icon, string description)
        {
            name = (name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                _settings.LastScanReport = "Preset name is required.";
                return false;
            }

            var preset = !string.IsNullOrWhiteSpace(_editingPresetName)
                ? _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, _editingPresetName, StringComparison.OrdinalIgnoreCase))
                : _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
            {
                preset = new SievePreset { Name = name };
                _settings.Presets.Add(preset);
            }
            else if (!string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase) &&
                _settings.Presets.Any(item => !ReferenceEquals(item, preset) && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.LastScanReport = "Preset name already exists: " + name;
                return false;
            }

            preset.Name = name;
            preset.Icon = NormalizePresetIcon(icon);
            preset.Description = (description ?? string.Empty).Trim();
            preset.PluginPaths = _candidates.Where(candidate => candidate.Load)
                .Select(candidate => candidate.OriginalPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            SettingsStore.Save(_settings);
            _editingPresetName = string.Empty;
            return true;
        }

        private void ExportPresetSummary(string name)
        {
            var preset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
                return;

            var wait = new ManualResetEventSlim(false);
            Application.Instance.AsyncInvoke(() =>
            {
                try
                {
                    using var dialog = new SaveFileDialog
                    {
                        Title = "Export preset summary",
                        FileName = SafeFileName(preset.Name) + ".txt"
                    };
                    dialog.Filters.Add(new FileFilter("Text files", ".txt"));
                    if (dialog.ShowDialog(this) == DialogResult.Ok && !string.IsNullOrWhiteSpace(dialog.FileName))
                        File.WriteAllText(dialog.FileName, BuildPresetExport(preset), Encoding.UTF8);
                }
                finally
                {
                    wait.Set();
                }
            });
            wait.Wait();
        }

        private void ApplyPreset(string name, bool launch, bool render)
        {
            var preset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
                return;

            ApplyProfileSelection(preset.PluginPaths, includeCompanions: false);

            PersistCandidates();
            _launchLabel = "Preset / " + preset.Name;
            _launchDocument = string.Empty;
            if (launch)
                LaunchFromServer();
        }

        private void ApplyProfileSelection(IEnumerable<string> selectedPaths, bool includeCompanions)
        {
            var selected = new HashSet<string>(selectedPaths, StringComparer.OrdinalIgnoreCase);
            var pinned = new HashSet<string>(_settings.PinnedPluginPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in _candidates)
                candidate.Load = false;

            foreach (var group in BuildGroups())
            {
                var releases = BuildReleases(group);
                var selectedRelease = releases.FirstOrDefault(release =>
                    release.Variants.Any(candidate => selected.Contains(candidate.OriginalPath)));
                var releaseToLoad = selectedRelease ?? releases.FirstOrDefault(release =>
                    release.Variants.Any(candidate => pinned.Contains(candidate.OriginalPath)));
                if (releaseToLoad == null)
                    continue;

                var loadCompanions = includeCompanions && selectedRelease != null;
                foreach (var candidate in releaseToLoad.Variants)
                    candidate.Load = loadCompanions || selected.Contains(candidate.OriginalPath) ||
                        pinned.Contains(candidate.OriginalPath);
            }
        }

        private void DeletePreset(string name)
        {
            var preset = _settings.Presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
                return;
            _settings.Presets.Remove(preset);
            if (string.Equals(_editingPresetName, preset.Name, StringComparison.OrdinalIgnoreCase))
                _editingPresetName = string.Empty;
            SettingsStore.Save(_settings);
        }

        private void RemovePath(string path)
        {
            _settings.CustomPaths.Remove(path);
            _settings.DisabledScanPaths.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
            SettingsStore.Save(_settings);
        }

        private IReadOnlyList<string> Restore(bool render)
        {
            var errors = PluginGate.RestoreAllDisabled();
            _settings = SettingsStore.Load();
            NormalizeSettings();
            if (errors.Count > 0)
                _settings.LastScanReport = string.Join(Environment.NewLine, errors);

            foreach (var candidate in _candidates)
            {
                var disabledPath = candidate.OriginalPath + PluginCandidate.DisabledSuffix;
                candidate.IsDisabled = File.Exists(disabledPath) && !File.Exists(candidate.OriginalPath);
                candidate.Load = !candidate.IsDisabled && File.Exists(candidate.OriginalPath);
                candidate.CurrentPath = candidate.IsDisabled ? disabledPath : candidate.OriginalPath;
            }

            CanonicalizeDuplicateGroups(_candidates);
            PersistCandidates();
            return errors;
        }

        private List<PluginGroup> GetVisibleGroups()
        {
            IEnumerable<PluginGroup> groups = BuildGroups();
            if (_showOnlyDuplicates)
                groups = groups.Where(group => BuildReleases(group).Count > 1);

            if (!string.IsNullOrWhiteSpace(_query))
            {
                groups = groups.Where(group =>
                    group.Name.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    group.Variants.Any(candidate => candidate.Version.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.Name.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.ComponentName.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.Kind.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.Category.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.SubCategory.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.OriginalPath.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0));
            }

            return groups.ToList();
        }

        private List<PluginGroup> BuildGroups()
        {
            return _candidates.GroupBy(GetPluginKey, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var variants = group.OrderByDescending(candidate => candidate.Load)
                        .ThenByDescending(candidate => ParseVersion(candidate.Version))
                        .ThenBy(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    return new PluginGroup
                    {
                        Key = group.Key,
                        Name = GetPluginFamilyDisplayName(variants),
                        Variants = variants
                    };
                })
                .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void PersistCandidates()
        {
            _settings.LastScan = _candidates
                .Where(candidate => PluginPolicy.IsManageablePath(candidate.OriginalPath))
                .ToList();
            _settings.DisabledPaths = _settings.DisabledPaths
                .Where(PluginPolicy.IsManageablePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _settings.PinnedPluginPaths = _settings.PinnedPluginPaths
                .Where(PluginPolicy.IsManageablePath)
                .Where(path => File.Exists(path) || File.Exists(path + PluginCandidate.DisabledSuffix))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var preset in _settings.Presets)
            {
                preset.PluginPaths = preset.PluginPaths
                    .Where(PluginPolicy.IsManageablePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            SettingsStore.Save(_settings);
        }

        private void RemoveUnsupportedCachedCandidates()
        {
            _candidates.RemoveAll(candidate =>
                !PluginPolicy.IsManageablePath(candidate.OriginalPath));
        }

        private void RemoveMissingCachedCandidates()
        {
            _candidates.RemoveAll(candidate =>
                !File.Exists(candidate.OriginalPath) &&
                !File.Exists(candidate.CurrentPath) &&
                !File.Exists(candidate.OriginalPath + PluginCandidate.DisabledSuffix));
        }

        private string BuildScanReport(List<PluginCandidate> candidates)
        {
            var groups = candidates.GroupBy(GetPluginKey, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var variants = group.ToList();
                    return new PluginGroup
                    {
                        Key = group.Key,
                        Name = GetPluginFamilyDisplayName(variants),
                        Variants = variants
                    };
                })
                .ToList();
            var duplicateGroups = groups.Where(group => BuildReleases(group).Count > 1).ToList();
            var userObjectCategoryCount = candidates.Where(candidate => candidate.Kind == "GHUSER")
                .GroupBy(candidate => FirstNonEmpty(candidate.Category, candidate.Name), StringComparer.OrdinalIgnoreCase)
                .Count();
            var roots = GetEnabledScanRoots();

            var lines = new List<string>
            {
                $"Scanned {roots.Count} folders.",
                $"Found {candidates.Count} loadable files grouped into {groups.Count} plugin families.",
                $"Grouped .ghuser files into {userObjectCategoryCount} Grasshopper toolbar categories.",
                $"{duplicateGroups.Count} plugin families have multiple installed releases; Sieve keeps one release active for each.",
                "",
                "Folders:"
            };
            lines.AddRange(roots.Select(path => "  - " + path));
            if (duplicateGroups.Count > 0)
            {
                lines.Add("");
                lines.Add("Duplicate groups:");
                lines.AddRange(duplicateGroups.Take(20).Select(group => $"  - {group.Name}: {BuildReleases(group).Count} releases / {group.Variants.Count} files"));
            }
            return string.Join(Environment.NewLine, lines);
        }

        private string ScanAge()
        {
            return DateTime.TryParse(_settings.LastScanUtc, out var lastScan)
                ? lastScan.ToLocalTime().ToString("g")
                : "no scan";
        }

        private static void CanonicalizeDuplicateGroups(List<PluginCandidate> candidates)
        {
            foreach (var group in candidates.GroupBy(GetPluginKey, StringComparer.OrdinalIgnoreCase))
            {
                var pluginGroup = new PluginGroup
                {
                    Key = group.Key,
                    Name = GetPluginFamilyDisplayName(group.ToList()),
                    Variants = group.ToList()
                };
                var loadedReleases = BuildReleases(pluginGroup)
                    .Where(release => release.Variants.Any(candidate => candidate.Load))
                    .ToList();
                if (loadedReleases.Count <= 1)
                    continue;

                var preferred = loadedReleases
                    .OrderByDescending(release => ParseVersion(release.Version))
                    .ThenBy(release => release.Key, StringComparer.OrdinalIgnoreCase)
                    .First();
                foreach (var candidate in pluginGroup.Variants.Where(candidate => !preferred.Variants.Contains(candidate)))
                    candidate.Load = false;
            }
        }

        private static PluginCandidate GetPreferredVariant(IEnumerable<PluginCandidate> candidates)
        {
            return candidates.OrderByDescending(candidate => ParseVersion(candidate.Version))
                .ThenBy(candidate => candidate.OriginalPath.Length)
                .ThenBy(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase)
                .First();
        }

        private static string GetPluginKey(PluginCandidate candidate)
        {
            var family = GetPluginFamilySource(candidate);
            var normalized = NormalizePluginFamily(family);
            return string.IsNullOrWhiteSpace(normalized)
                ? "path:" + candidate.OriginalPath.ToLowerInvariant()
                : "family:" + normalized;
        }

        private static string GetPluginFamilySource(PluginCandidate candidate)
        {
            var portable = GrasshopperPaths.GetPortablePayload(candidate.OriginalPath);
            if (portable != null)
                return portable.IsUserObjectsRoot ? FirstNonEmpty(candidate.Category, portable.Name) : portable.Name;

            if (TryGetPackageIdentity(candidate.OriginalPath, out var packageName, out _, out _))
                return packageName;

            if (candidate.Kind == "GHUSER" || candidate.Kind == "GHPY")
            {
                var libraryFolder = GetLibrariesFamilyFolder(candidate.OriginalPath);
                if (!string.IsNullOrWhiteSpace(libraryFolder))
                    return libraryFolder;
            }

            if (candidate.Kind == "GHUSER")
                return FirstNonEmpty(candidate.Category, candidate.Name, "User Objects");

            return FirstNonEmpty(candidate.Name, Path.GetFileNameWithoutExtension(candidate.OriginalPath));
        }

        private static string GetPluginFamilyDisplayName(IReadOnlyList<PluginCandidate> candidates)
        {
            foreach (var candidate in candidates)
            {
                var portable = GrasshopperPaths.GetPortablePayload(candidate.OriginalPath);
                if (portable is { IsUserObjectsRoot: false })
                    return portable.Name;

                if (TryGetPackageIdentity(candidate.OriginalPath, out var packageName, out _, out _) &&
                    !string.IsNullOrWhiteSpace(packageName))
                    return packageName;
            }

            var assemblyName = candidates
                .Where(candidate => candidate.Kind == "GHA")
                .Select(candidate => candidate.Name)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            if (!string.IsNullOrWhiteSpace(assemblyName))
                return assemblyName;

            var category = candidates
                .Where(candidate => candidate.Kind == "GHUSER")
                .Select(candidate => candidate.Category)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (!string.IsNullOrWhiteSpace(category))
                return category;

            return CleanFamilyDisplay(GetPluginFamilySource(candidates[0]));
        }

        private static string NormalizePluginFamily(string value)
        {
            var source = (value ?? string.Empty).Trim().TrimStart('.', '_');
            var builder = new StringBuilder(source.Length);
            foreach (var character in source)
            {
                if (char.IsLetterOrDigit(character))
                    builder.Append(char.ToLowerInvariant(character));
            }

            var normalized = builder.ToString();
            while (normalized.Length > 0 && char.IsDigit(normalized[normalized.Length - 1]))
                normalized = normalized.Substring(0, normalized.Length - 1);

            foreach (var suffix in new[] { "grasshopper", "components", "component", "commonsdk", "plugin", "core", "sdk", "gha", "gh" })
            {
                if (normalized.Length > suffix.Length + 2 && normalized.EndsWith(suffix, StringComparison.Ordinal))
                    normalized = normalized.Substring(0, normalized.Length - suffix.Length);
            }

            while (normalized.Length > 0 && char.IsDigit(normalized[normalized.Length - 1]))
                normalized = normalized.Substring(0, normalized.Length - 1);
            return normalized;
        }

        private static string CleanFamilyDisplay(string value)
        {
            value = (value ?? string.Empty).Trim().TrimStart('.', '_');
            var end = value.Length;
            while (end > 0 && (char.IsDigit(value[end - 1]) || value[end - 1] == '.' || value[end - 1] == '-' || value[end - 1] == '_'))
                end--;
            return end > 0 ? value.Substring(0, end).Trim() : value;
        }

        private static string GetLibrariesFamilyFolder(string path)
        {
            var parts = SplitPath(path);
            var librariesIndex = parts.FindIndex(part => string.Equals(part, "Libraries", StringComparison.OrdinalIgnoreCase));
            if (librariesIndex < 0 || librariesIndex + 1 >= parts.Count - 1)
                return string.Empty;

            var folder = parts[librariesIndex + 1];
            return string.Equals(folder, "UserObjects", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(folder, "ghuser", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : folder;
        }

        private static bool TryGetPackageIdentity(string path, out string packageName, out string packageVersion, out string releaseRoot)
        {
            packageName = string.Empty;
            packageVersion = string.Empty;
            releaseRoot = string.Empty;
            var parts = SplitPath(path);
            var packagesIndex = parts.FindIndex(part => string.Equals(part, "packages", StringComparison.OrdinalIgnoreCase));
            if (packagesIndex < 0 || packagesIndex + 3 >= parts.Count)
                return false;

            packageName = parts[packagesIndex + 2];
            packageVersion = parts[packagesIndex + 3];
            releaseRoot = string.Join("/", parts.Take(packagesIndex + 4)).ToLowerInvariant();
            return !string.IsNullOrWhiteSpace(packageName);
        }

        private static List<string> SplitPath(string path)
        {
            return (path ?? string.Empty)
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
                .ToList();
        }

        private static List<PluginRelease> BuildReleases(PluginGroup group)
        {
            var portable = group.Variants.ToDictionary(candidate => candidate,
                candidate => GrasshopperPaths.GetPortablePayload(candidate.OriginalPath));
            // A portable archive stores each user object in its own payload. Attach them to
            // a library payload when the archive has a single library release for this family.
            var libraryByArchive = portable.Values
                .Where(payload => payload is { IsUserObjectsRoot: false })
                .GroupBy(payload => payload.ArchiveKey, StringComparer.OrdinalIgnoreCase)
                .Select(archive => new
                {
                    ArchiveKey = archive.Key,
                    Directories = archive.Select(payload => payload.Directory).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                })
                .Where(archive => archive.Directories.Count == 1)
                .ToDictionary(archive => archive.ArchiveKey, archive => archive.Directories[0], StringComparer.OrdinalIgnoreCase);

            return group.Variants
                .GroupBy(candidate =>
                {
                    var payload = portable[candidate];
                    if (payload == null)
                        return GetReleaseContainerKey(candidate);
                    if (!payload.IsUserObjectsRoot)
                        return "sieve-payload:" + payload.Directory;
                    return libraryByArchive.TryGetValue(payload.ArchiveKey, out var libraryDirectory)
                        ? "sieve-payload:" + libraryDirectory
                        : "sieve-user-objects:" + payload.ArchiveKey;
                }, StringComparer.OrdinalIgnoreCase)
                .Select(release =>
                {
                    var variants = release.OrderBy(candidate => KindOrder(candidate.Kind))
                        .ThenBy(candidate => candidate.ComponentName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(candidate => candidate.OriginalPath, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    return new PluginRelease
                    {
                        Key = release.Key,
                        Version = GetReleaseVersion(variants),
                        Variants = variants
                    };
                })
                .OrderByDescending(release => ParseVersion(release.Version))
                .ThenBy(release => release.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string GetReleaseContainerKey(PluginCandidate candidate)
        {
            if (TryGetPackageIdentity(candidate.OriginalPath, out var packageName, out var packageVersion, out var releaseRoot))
                return $"package:{NormalizePluginFamily(packageName)}:{packageVersion}:{releaseRoot}";

            var parts = SplitPath(candidate.OriginalPath);
            var librariesIndex = parts.FindIndex(part => string.Equals(part, "Libraries", StringComparison.OrdinalIgnoreCase));
            if (librariesIndex >= 0 && librariesIndex + 1 < parts.Count - 1)
                return "library:" + string.Join("/", parts.Take(librariesIndex + 2)).ToLowerInvariant();

            return "folder:" + (Path.GetDirectoryName(candidate.OriginalPath) ?? candidate.OriginalPath).ToLowerInvariant();
        }

        private static string GetReleaseVersion(IReadOnlyList<PluginCandidate> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (TryGetPackageIdentity(candidate.OriginalPath, out _, out var packageVersion, out _) &&
                    !string.IsNullOrWhiteSpace(packageVersion))
                    return packageVersion;
            }

            var assemblyVersion = candidates
                .Where(candidate => candidate.Kind == "GHA")
                .Select(candidate => candidate.Version)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (!string.IsNullOrWhiteSpace(assemblyVersion))
                return assemblyVersion;

            var anyVersion = candidates.Select(candidate => candidate.Version)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return string.IsNullOrWhiteSpace(anyVersion) ? "Unversioned" : anyVersion;
        }

        private static string GetCandidateVersion(PluginCandidate candidate, PluginRelease release)
        {
            if (!string.IsNullOrWhiteSpace(candidate.Version))
                return candidate.Version;
            if (TryGetPackageIdentity(candidate.OriginalPath, out _, out var packageVersion, out _) &&
                !string.IsNullOrWhiteSpace(packageVersion))
                return packageVersion;
            return release?.Version ?? "Unversioned";
        }

        private static int KindOrder(string kind)
        {
            return string.Equals(kind, "GHA", StringComparison.OrdinalIgnoreCase) ? 0
                : string.Equals(kind, "GHPY", StringComparison.OrdinalIgnoreCase) ? 1
                : string.Equals(kind, "GHUSER", StringComparison.OrdinalIgnoreCase) ? 2
                : 3;
        }

        private static Version ParseVersion(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new Version(0, 0);
            var clean = new string(value.TakeWhile(character => char.IsDigit(character) || character == '.').ToArray()).Trim('.');
            return Version.TryParse(clean, out var version) ? version : new Version(0, 0);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(query))
                return result;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                var pieces = part.Split(new[] { '=' }, 2);
                if (pieces.Length == 2)
                    result[pieces[0]] = pieces[1];
            }
            return result;
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));
        }

        private static string Decode(string value)
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(WebUtility.UrlDecode(value) ?? string.Empty));
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string H(string value)
        {
            return WebUtility.HtmlEncode(value ?? string.Empty);
        }

        private static string Attr(string value)
        {
            return H(value).Replace("'", "&#39;");
        }

        private static string Url(string value)
        {
            return WebUtility.UrlEncode(value ?? string.Empty);
        }

        private static string CompactPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Where(part => !string.IsNullOrWhiteSpace(part)).ToList();
            if (parts.Count <= 4)
                return path;
            return string.Join(Path.DirectorySeparatorChar.ToString(), new[] { parts[0], "..." }.Concat(parts.Skip(parts.Count - 3)));
        }

        private static string Initials(string name)
        {
            var letters = new string((name ?? "S").Where(char.IsLetterOrDigit).Take(2).ToArray());
            return string.IsNullOrWhiteSpace(letters) ? "GH" : letters.ToUpperInvariant();
        }

        private static string FirstNonEmpty(params string[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        private static string VariantSummary(PluginGroup group)
        {
            if (group.Variants.Select(candidate => candidate.Kind).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                return $"{group.Variants.Count} files / {BuildReleases(group).Count} releases";

            if (!group.IsUserObjectGroup)
                return $"{group.Variants.Count} copies";

            var subCategories = group.Variants.Select(candidate => candidate.SubCategory)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();

            return subCategories.Count == 0
                ? $"{group.Variants.Count} components"
                : $"{group.Variants.Count} components / {string.Join(", ", subCategories)}";
        }

        private static string GroupVersionSummary(PluginGroup group)
        {
            if (group.IsUserObjectGroup)
                return $"{group.Variants.Count} components";

            var releases = BuildReleases(group);
            if (releases.Count > 1)
                return $"{releases.Count} versions";
            var version = releases.FirstOrDefault()?.Version;
            return string.IsNullOrWhiteSpace(version) || version == "Unversioned" ? "No version" : version;
        }

        private string BuildPresetExport(SievePreset preset)
        {
            var lines = new List<string>
            {
                "Sieve preset",
                "============",
                "Name: " + preset.Name,
                "Icon: " + PresetIcon(preset),
                "Description: " + FirstNonEmpty(preset.Description, ""),
                "Plugin count: " + preset.PluginPaths.Count,
                "Exported: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                "",
                "Project folders:"
            };

            lines.AddRange(preset.ProjectFolders.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Select(path => "  " + path));
            lines.Add("");
            lines.Add("Plugins:");

            foreach (var path in preset.PluginPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var candidate = _candidates.FirstOrDefault(item => string.Equals(item.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
                var label = candidate == null
                    ? Path.GetFileNameWithoutExtension(path)
                    : $"{candidate.Name} / {candidate.Version} / {candidate.Kind}";
                lines.Add("- " + label);
                lines.Add("  " + path);
            }

            return string.Join(Environment.NewLine, lines);
        }

        private static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string((name ?? "Sieve preset").Select(character => invalid.Contains(character) ? '-' : character).ToArray()).Trim();
            return string.IsNullOrWhiteSpace(clean) ? "Sieve preset" : clean;
        }

        private sealed class HomeMenuTile
        {
            public string Key { get; set; } = string.Empty;
            public string Markup { get; set; } = string.Empty;
        }

        private sealed class HttpRequestData
        {
            public string Method { get; set; } = "GET";
            public string Target { get; set; } = "/";
            public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body { get; set; } = Array.Empty<byte>();
        }

        private sealed class PluginGroup
        {
            public string Key { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public List<PluginCandidate> Variants { get; set; } = new List<PluginCandidate>();
            public bool Load => Variants.Any(candidate => candidate.Load);
            public bool IsUserObjectGroup => Variants.Count > 0 && Variants.All(candidate => candidate.Kind == "GHUSER");
        }

        private sealed class PluginRelease
        {
            public string Key { get; set; } = string.Empty;
            public string Version { get; set; } = string.Empty;
            public List<PluginCandidate> Variants { get; set; } = new List<PluginCandidate>();
            public bool Load => Variants.Any(candidate => candidate.Load);
        }
    }
}

