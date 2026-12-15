using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GitHubFastDownload;

internal sealed class DesktopWindow : Form
{
    private const string AppOrigin = "https://app.local/";
    private const int ResizeBorder = 6;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private static readonly JsonSerializerOptions WebJsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions PrettyJsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GitHubFastDownload");

    private static readonly string SettingsPath = Path.Combine(AppDataDir, "settings.json");
    private static readonly string HistoryPath = Path.Combine(AppDataDir, "history.json");
    private static readonly string WebViewUserDataDir = Path.Combine(AppDataDir, "WebView2");

    private readonly WebView2 _webView;
    private readonly HttpClient _http;
    private AppSettings _settings;
    private List<HistoryEntry> _history;
    private List<string> _mirrors = [];
    private List<MirrorProbeResult> _mirrorStats = [];

    private CancellationTokenSource? _activeTransferCts;
    private ParsedUrl? _lastResolvedParsed;
    private ReleaseInfo? _lastResolvedRelease;
    private RepoInfo? _lastResolvedRepo;
    private string _lastClipboardUrl = "";

    public DesktopWindow()
    {
        Text = ConsoleFmt.AppTitle;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1120, 730);
        MinimumSize = new Size(940, 600);
        BackColor = Color.FromArgb(243, 245, 248);

        _http = DownloadEngine.CreateHttpClient();
        _settings = LoadSettings();
        _history = LoadHistory();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = _settings.Theme == "dark"
                ? Color.FromArgb(21, 25, 33)
                : Color.FromArgb(243, 245, 248)
        };
        Controls.Add(_webView);

        Load += OnFormLoadAsync;
        Activated += OnFormActivated;
        FormClosing += OnFormClosing;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int pref = DwmwcpRound;
            _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref pref, sizeof(int));
        }
        catch { /* 非 Win11 系统忽略圆角属性 */ }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && WindowState == FormWindowState.Normal)
        {
            Point pt = PointToClient(Cursor.Position);
            bool left = pt.X <= ResizeBorder;
            bool right = pt.X >= ClientSize.Width - ResizeBorder;
            bool top = pt.Y <= ResizeBorder;
            bool bottom = pt.Y >= ClientSize.Height - ResizeBorder;

            if (top && left) { m.Result = (IntPtr)HtTopLeft; return; }
            if (top && right) { m.Result = (IntPtr)HtTopRight; return; }
            if (bottom && left) { m.Result = (IntPtr)HtBottomLeft; return; }
            if (bottom && right) { m.Result = (IntPtr)HtBottomRight; return; }
            if (left) { m.Result = (IntPtr)HtLeft; return; }
            if (right) { m.Result = (IntPtr)HtRight; return; }
            if (top) { m.Result = (IntPtr)HtTop; return; }
            if (bottom) { m.Result = (IntPtr)HtBottom; return; }
        }
        base.WndProc(ref m);
    }

    private async void OnFormLoadAsync(object? sender, EventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            Directory.CreateDirectory(WebViewUserDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, WebViewUserDataDir);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;

            core.AddWebResourceRequestedFilter($"{AppOrigin}*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!string.IsNullOrWhiteSpace(args.Uri))
                    OpenExternalUrl(args.Uri);
            };

            _webView.Source = new Uri($"{AppOrigin}index.html");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(
                "未检测到 Microsoft Edge WebView2 运行时，无法启动桌面界面。\n" +
                "请先安装 WebView2 Runtime，或使用命令行参数调用本程序。",
                ConsoleFmt.AppTitle,
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"初始化桌面界面失败：{ex.Message}",
                ConsoleFmt.AppTitle,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Close();
        }
    }

    private void OnFormActivated(object? sender, EventArgs e)
    {
        if (!_settings.ClipboardWatch || _webView.CoreWebView2 is null) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            string clip = Clipboard.GetText().Trim();
            if (string.IsNullOrEmpty(clip) || clip == _lastClipboardUrl) return;
            if (!clip.Contains("github.com/", StringComparison.OrdinalIgnoreCase) &&
                !clip.Contains("githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
                return;

            var parsed = GitHubUrlParser.Parse(clip);
            if (parsed.Kind is UrlKind.Repo or UrlKind.ReleasePage or UrlKind.DirectFile)
            {
                _lastClipboardUrl = clip;
                PostToUi("clipboardDetected", new { url = clip });
            }
        }
        catch { /* 忽略剪贴板占用 */ }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        try { _activeTransferCts?.Cancel(); } catch { }
        _http.Dispose();
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)) return;
        string rel = uri.AbsolutePath.TrimStart('/');
        if (string.IsNullOrEmpty(rel)) rel = "index.html";

        string resourceName = $"ui/{rel}";
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
                null, 404, "Not Found", "Content-Type: text/plain; charset=utf-8");
            return;
        }

        string mime = rel.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ? "text/css; charset=utf-8"
            : rel.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? "application/javascript; charset=utf-8"
            : "text/html; charset=utf-8";

        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
            stream, 200, "OK", $"Content-Type: {mime}\r\nCache-Control: no-store");
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string action = root.TryGetProperty("action", out var actEl) ? (actEl.GetString() ?? "") : "";

            switch (action)
            {
                case "ready":
                    await HandleReadyAsync();
                    break;
                case "resolveUrl":
                    string url = root.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? "") : "";
                    await HandleResolveUrlAsync(url);
                    break;
                case "startDownload":
                    await HandleStartDownloadAsync(root);
                    break;
                case "cancelDownload":
                    _activeTransferCts?.Cancel();
                    break;
                case "chooseDir":
                    HandleChooseDir();
                    break;
                case "openDir":
                    string openTarget = root.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? _settings.SaveDir) : _settings.SaveDir;
                    HandleOpenDir(openTarget);
                    break;
                case "benchmarkMirrors":
                    await HandleBenchmarkMirrorsAsync();
                    break;
                case "refreshMirrors":
                    await HandleRefreshMirrorsAsync();
                    break;
                case "saveSettings":
                    HandleSaveSettings(root);
                    break;
                case "clearHistory":
                    _history.Clear();
                    SaveHistory();
                    PostToUi("historyUpdated", new { history = _history });
                    break;
                case "windowDrag":
                    StartWindowDrag();
                    break;
                case "windowMinimize":
                    WindowState = FormWindowState.Minimized;
                    break;
                case "windowMaximize":
                    WindowState = WindowState == FormWindowState.Maximized
                        ? FormWindowState.Normal
                        : FormWindowState.Maximized;
                    break;
                case "windowClose":
                    Close();
                    break;
                case "openExternal":
                    string extUrl = root.TryGetProperty("url", out var exEl) ? (exEl.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(extUrl)) OpenExternalUrl(extUrl);
                    break;
            }
        }
        catch (Exception ex)
        {
            PostToUi("toast", new { message = $"操作失败：{ex.Message}" });
        }
    }

    private async Task HandleReadyAsync()
    {
        if (_mirrors.Count == 0)
            _mirrors = await MirrorPool.LoadAsync(_http);

        if (_mirrorStats.Count == 0)
        {
            _mirrorStats = _mirrors.Take(12).Select(m => new MirrorProbeResult
            {
                Mirror = m,
                Label = m.Replace("https://", ""),
                TtfbSec = 0,
                SpeedBps = 0,
                RangeOk = true
            }).ToList();
        }

        PostToUi("init", new
        {
            saveDir = _settings.SaveDir,
            settings = _settings,
            mirrors = BuildMirrorViewModels(),
            totalMirrors = _mirrors.Count,
            history = _history
        });
    }

    private async Task HandleResolveUrlAsync(string rawUrl)
    {
        var parsed = GitHubUrlParser.Parse(rawUrl);
        if (parsed.Kind == UrlKind.Empty) return;
        if (parsed.Kind == UrlKind.Invalid)
        {
            PostToUi("toast", new { message = "无法识别的 GitHub 链接，请检查格式" });
            return;
        }

        _lastResolvedParsed = parsed;
        _lastResolvedRepo = null;
        _lastResolvedRelease = null;

        if (parsed.Kind == UrlKind.DirectFile)
        {
            PostToUi("resolved", new
            {
                kind = "direct_file",
                url = parsed.Url,
                owner = parsed.Owner,
                repo = parsed.Repo,
                fileName = parsed.FileName ?? "download.bin",
                isGitHub = parsed.IsGitHub
            });
            return;
        }

        string owner = parsed.Owner!;
        string repo = parsed.Repo!;

        if (parsed.Kind == UrlKind.ReleasePage)
        {
            var rel = await MirrorPool.FetchReleaseAsync(_http, owner, repo, parsed.Tag);
            if (rel is null)
            {
                PostToUi("toast", new { message = $"未找到 {owner}/{repo} 的可用 Release" });
                return;
            }
            _lastResolvedRelease = rel;
            SendRepoResolvedPayload(parsed, new RepoInfo(parsed.Branch ?? "main", 0, ""), rel);
            return;
        }

        var repoTask = MirrorPool.FetchRepoInfoAsync(_http, owner, repo);
        var relTask = MirrorPool.FetchReleaseAsync(_http, owner, repo);
        await Task.WhenAll(repoTask, relTask);

        var repoInfo = repoTask.Result ?? new RepoInfo(parsed.Branch ?? "main", 0, "");
        var latestRel = relTask.Result;
        _lastResolvedRepo = repoInfo;
        _lastResolvedRelease = latestRel;

        SendRepoResolvedPayload(parsed, repoInfo, latestRel);
    }

    private void SendRepoResolvedPayload(ParsedUrl parsed, RepoInfo repoInfo, ReleaseInfo? rel)
    {
        string owner = parsed.Owner!;
        string repo = parsed.Repo!;
        string branch = parsed.Branch ?? repoInfo.DefaultBranch;
        var assets = rel?.Assets ?? [];
        var primary = MirrorPool.PickPrimaryAsset(assets);
        int primaryIdx = primary is not null ? Math.Max(0, assets.IndexOf(primary)) : 0;

        bool hasSha = assets.Any(a =>
            !string.IsNullOrEmpty(a.DigestSha256) ||
            a.Name.Contains("sha256", StringComparison.OrdinalIgnoreCase));

        long repoBytes = repoInfo.SizeKb * 1024L;
        string defaultMode = parsed.ExplicitGit ? "clone" : (assets.Count > 0 ? "release" : "zip");

        PostToUi("resolved", new
        {
            kind = "repo",
            url = $"https://github.com/{owner}/{repo}",
            owner,
            repo,
            branch,
            explicitGit = parsed.ExplicitGit,
            description = string.IsNullOrEmpty(repoInfo.Description) ? $"GitHub 公开仓库 {owner}/{repo}" : repoInfo.Description,
            releaseTag = rel?.TagName ?? "",
            repoSizeBytes = repoBytes,
            zipEstimateBytes = repoBytes > 0 ? (long)(repoBytes * 0.62) : 0,
            hasSha256 = hasSha,
            defaultMode,
            primaryAssetIndex = primaryIdx,
            assets = assets.Select(a => new { name = a.Name, size = a.Size, url = a.DownloadUrl }).ToList()
        });
    }

    private async Task HandleStartDownloadAsync(JsonElement root)
    {
        if (_activeTransferCts is not null && !_activeTransferCts.IsCancellationRequested)
        {
            PostToUi("toast", new { message = "已有下载任务正在进行，请先等待完成或取消" });
            return;
        }

        if (_mirrors.Count == 0)
            _mirrors = await MirrorPool.LoadAsync(_http);

        string mode = root.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "release") : "release";
        string reqUrl = root.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? "") : "";
        int assetIdx = root.TryGetProperty("assetIndex", out var aEl) && aEl.TryGetInt32(out int ai) ? ai : 0;
        string saveDir = root.TryGetProperty("saveDir", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString())
            ? sEl.GetString()!
            : _settings.SaveDir;

        var cts = new CancellationTokenSource();
        _activeTransferCts = cts;
        PostToUi("transferStart", new { });

        try
        {
            await Task.Run(async () =>
            {
                string repoLabel = _lastResolvedParsed is { Owner: not null, Repo: not null }
                    ? $"{_lastResolvedParsed.Owner}/{_lastResolvedParsed.Repo}"
                    : "GitHub";

                TransferTelemetry? finalSnap = null;
                void EmitProgress(TransferTelemetry snap)
                {
                    finalSnap = snap;
                    PostToUi("transferUpdate", snap);
                }

                if (mode is "clone" or "clone-full")
                {
                    if (_lastResolvedParsed is not { Owner: not null, Repo: not null })
                    {
                        PostToUi("toast", new { message = "请先解析 GitHub 仓库链接" });
                        return;
                    }
                    string branch = _lastResolvedParsed.Branch ?? _lastResolvedRepo?.DefaultBranch ?? "main";
                    var (ok, savedDir) = await DownloadEngine.RunGitCloneAsync(
                        _http,
                        _lastResolvedParsed.Owner,
                        _lastResolvedParsed.Repo,
                        saveDir,
                        _mirrors,
                        shallow: mode == "clone",
                        branch,
                        cts.Token,
                        restoreOrigin: _settings.RestoreOrigin,
                        onProgress: EmitProgress);

                    if (ok && finalSnap is not null)
                        RecordHistory(finalSnap, repoLabel, reqUrl, savedDir);
                    return;
                }

                string targetUrl = reqUrl;
                string fileName;
                string? expectedSha = null;
                bool useMirrors = _lastResolvedParsed?.IsGitHub ?? true;

                if (mode == "zip" && _lastResolvedParsed is { Owner: not null, Repo: not null })
                {
                    string branch = _lastResolvedParsed.Branch ?? _lastResolvedRepo?.DefaultBranch ?? "main";
                    targetUrl = $"https://github.com/{_lastResolvedParsed.Owner}/{_lastResolvedParsed.Repo}/archive/refs/heads/{branch}.zip";
                    fileName = ConsoleFmt.SanitizeFileName($"{_lastResolvedParsed.Repo}-{branch}.zip");
                    useMirrors = true;
                }
                else if (mode == "release" && _lastResolvedRelease is not null && _lastResolvedRelease.Assets.Count > 0)
                {
                    int safeIdx = Math.Clamp(assetIdx, 0, _lastResolvedRelease.Assets.Count - 1);
                    var asset = _lastResolvedRelease.Assets[safeIdx];
                    targetUrl = asset.DownloadUrl;
                    fileName = ConsoleFmt.SanitizeFileName(asset.Name);
                    useMirrors = true;
                    if (_settings.AutoSha256)
                    {
                        var shaMap = await MirrorPool.FetchReleaseSha256MapAsync(_http, _lastResolvedRelease.Assets, _mirrors);
                        shaMap.TryGetValue(fileName, out expectedSha);
                    }
                }
                else
                {
                    string explicitName = root.TryGetProperty("fileName", out var fnEl) ? (fnEl.GetString() ?? "") : "";
                    fileName = ConsoleFmt.SanitizeFileName(
                        !string.IsNullOrEmpty(explicitName) ? explicitName : (_lastResolvedParsed?.FileName ?? "download.bin"));
                }

                string destPath = Path.Combine(saveDir, fileName);
                bool dlOk = await DownloadEngine.DownloadFileSmartAsync(
                    _http,
                    targetUrl,
                    destPath,
                    _mirrors,
                    useMirrors,
                    expectedSha,
                    cts.Token,
                    onProgress: EmitProgress,
                    concurrencyProfile: _settings.Concurrency,
                    autoVerifySha256: _settings.AutoSha256);

                if (dlOk && finalSnap is not null)
                    RecordHistory(finalSnap, repoLabel, targetUrl, destPath);
            });
        }
        finally
        {
            if (ReferenceEquals(_activeTransferCts, cts))
                _activeTransferCts = null;
            cts.Dispose();
        }
    }

    private void RecordHistory(TransferTelemetry snap, string repoLabel, string url, string savedPath)
    {
        var entry = new HistoryEntry
        {
            Name = snap.FileName,
            Repo = repoLabel,
            SizeBytes = snap.TotalBytes,
            AvgSpeedBps = snap.AvgSpeedBps,
            ElapsedSec = snap.ElapsedSec,
            Sha256 = snap.ShaVerified ? snap.Sha256 : null,
            TimeLabel = DateTime.Now.ToString("HH:mm:ss"),
            Path = savedPath,
            Url = url
        };

        void Apply()
        {
            _history.Insert(0, entry);
            if (_history.Count > 50) _history.RemoveRange(50, _history.Count - 50);
            SaveHistory();
            PostToUi("historyUpdated", new { history = _history });
            PostToUi("toast", new { message = $"{snap.FileName} 下载完成" });
        }

        if (InvokeRequired) BeginInvoke(Apply); else Apply();
    }

    private void HandleChooseDir()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择 GitHub 文件默认保存目录",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_settings.SaveDir) ? _settings.SaveDir : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _settings.SaveDir = dlg.SelectedPath;
            SaveSettings();
            PostToUi("saveDirUpdated", new { saveDir = _settings.SaveDir });
            PostToUi("toast", new { message = "保存目录已更新" });
        }
    }

    private void HandleOpenDir(string target)
    {
        try
        {
            if (File.Exists(target))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
                return;
            }
            string dir = Directory.Exists(target) ? target : _settings.SaveDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            PostToUi("toast", new { message = $"无法打开目录：{ex.Message}" });
        }
    }

    private async Task HandleBenchmarkMirrorsAsync()
    {
        if (_mirrors.Count == 0)
            _mirrors = await MirrorPool.LoadAsync(_http);

        PostToUi("toast", new { message = "正在并发测速主力镜像节点，请稍候..." });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ranked = await Task.Run(() => DownloadEngine.BenchmarkMirrorsAsync(_http, _mirrors, cts.Token));
        if (ranked.Count > 0)
        {
            _mirrorStats = ranked;
            PostToUi("mirrorsUpdated", new { mirrors = BuildMirrorViewModels(), totalMirrors = _mirrors.Count });
            PostToUi("toast", new { message = $"测速完成，领跑节点: {ranked[0].Label} ({ConsoleFmt.FmtSpeed(ranked[0].SpeedBps)})" });
        }
        else
        {
            PostToUi("toast", new { message = "本次测速未获取到可用节点响应，请稍后重试" });
        }
    }

    private async Task HandleRefreshMirrorsAsync()
    {
        _mirrors = await MirrorPool.LoadAsync(_http, forceRefresh: true);
        if (_mirrorStats.Count == 0)
        {
            _mirrorStats = _mirrors.Take(12).Select(m => new MirrorProbeResult
            {
                Mirror = m,
                Label = m.Replace("https://", "")
            }).ToList();
        }
        PostToUi("mirrorsUpdated", new { mirrors = BuildMirrorViewModels(), totalMirrors = _mirrors.Count });
        PostToUi("toast", new { message = $"已从 MirrorHub 同步 {_mirrors.Count} 个可用镜像" });
    }

    private void HandleSaveSettings(JsonElement root)
    {
        if (root.TryGetProperty("concurrency", out var cEl) && cEl.GetString() is { } cStr)
            _settings.Concurrency = cStr;
        if (root.TryGetProperty("autoSha256", out var sEl) && sEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _settings.AutoSha256 = sEl.GetBoolean();
        if (root.TryGetProperty("clipboardWatch", out var cbEl) && cbEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _settings.ClipboardWatch = cbEl.GetBoolean();
        if (root.TryGetProperty("restoreOrigin", out var rEl) && rEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _settings.RestoreOrigin = rEl.GetBoolean();
        if (root.TryGetProperty("theme", out var tEl) && tEl.GetString() is { } tStr)
            _settings.Theme = tStr;

        SaveSettings();
    }

    private List<object> BuildMirrorViewModels()
    {
        return _mirrorStats.Select(m => (object)new
        {
            host = m.Label,
            caps = new[] { "Release", "ZIP", "Clone" },
            latency = m.TtfbSec > 0 ? Math.Max(15, (int)Math.Round(m.TtfbSec * 120)) : 0,
            speed = Math.Round(m.SpeedBps / (1024.0 * 1024.0), 2),
            status = m.SpeedBps > 0 ? "online" : "standby"
        }).ToList();
    }

    private void PostToUi(string type, object data)
    {
        string json = JsonSerializer.Serialize(new { type, data }, WebJsonOpts);
        void Send()
        {
            try
            {
                if (!IsDisposed && _webView.CoreWebView2 is not null)
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { /* 忽略窗口关闭瞬间的消息 */ }
        }

        if (InvokeRequired) BeginInvoke(Send); else Send();
    }

    private void StartWindowDrag()
    {
        try
        {
            ReleaseCapture();
            _ = SendMessage(Handle, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
        }
        catch { }
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private static AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), WebJsonOpts);
                if (loaded is not null) return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(_settings, PrettyJsonOpts));
        }
        catch { }
    }

    private static List<HistoryEntry> LoadHistory()
    {
        try
        {
            if (File.Exists(HistoryPath))
            {
                var loaded = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(HistoryPath), WebJsonOpts);
                if (loaded is not null) return loaded;
            }
        }
        catch { }
        return [];
    }

    private void SaveHistory()
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(HistoryPath, JsonSerializer.Serialize(_history, PrettyJsonOpts));
        }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
