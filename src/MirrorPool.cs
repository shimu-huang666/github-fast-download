using System.Text.Json;
using System.Text.RegularExpressions;

namespace GitHubFastDownload;

internal static partial class MirrorPool
{
    private static readonly string[] MirrorHubUrls =
    [
        "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
        "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/mirrors.json",
        "https://mihsian77.github.io/MirrorHub/active-nodes.json"
    ];

    private static readonly string CachePath =
        Path.Combine(Path.GetTempPath(), "gh_fast_dl_mirrors_cache.json");

    private const double CacheTtlSeconds = 6 * 3600;

    // 实测高可用通用前缀代理兜底列表（均为 {mirror}/{github_url} 格式）
    private static readonly string[] FallbackMirrors =
    [
        "https://gh.idayer.com",
        "https://fastfile.asfd.cn",
        "https://github.mlmle.cn",
        "https://edgeone.gh-proxy.org",
        "https://gh.linkseek.net.cn",
        "https://ghproxy.monkeyray.net",
        "https://ghfile.geekertao.top",
        "https://ghfast.top",
        "https://v6.gh-proxy.org",
        "https://v4.gh-proxy.org",
        "https://gh-proxy.org",
        "https://github.lsdfxdk.nyc.mn",
        "https://github.ihnic.com",
        "https://gh.dpik.top",
        "https://gh.noki.eu.org",
        "https://github.cnxiaobai.com",
        "https://cors.isteed.cc",
        "https://github.ednovas.xyz",
        "https://gh.39.al",
        "https://gh-proxy.com",
        "https://ghproxy.mirror.skybyte.me",
        "https://proxy.baguoyuyan.com",
        "https://gh.noki.icu",
        "https://gitproxy.127731.xyz",
        "https://proxy.vvvv.ee"
    ];

    private static readonly string[] ApiMirrors =
    [
        "", // 官方直连优先
        "https://v6.gh-proxy.org",
        "https://gh-proxy.org",
        "https://edgeone.gh-proxy.org",
        "https://ghfast.top"
    ];

    public static string BuildProxyUrl(string mirror, string githubUrl) =>
        string.IsNullOrEmpty(mirror) ? githubUrl : $"{mirror.TrimEnd('/')}/{githubUrl}";

    public static async Task<List<string>> LoadAsync(HttpClient http, bool forceRefresh = false)
    {
        var remote = new List<string>();

        // 1) 读取本地 6 小时缓存
        if (!forceRefresh && File.Exists(CachePath))
        {
            try
            {
                string raw = await File.ReadAllTextAsync(CachePath);
                using var doc = JsonDocument.Parse(raw);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (doc.RootElement.TryGetProperty("ts", out var tsProp) &&
                    now - tsProp.GetDouble() < CacheTtlSeconds &&
                    doc.RootElement.TryGetProperty("mirrors", out var arrProp) &&
                    arrProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arrProp.EnumerateArray())
                    {
                        string? s = el.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            remote.Add(s);
                    }
                }
            }
            catch { /* 忽略损坏缓存 */ }
        }

        // 2) 缓存过期或强制刷新时从 MirrorHub 拉取在线节点（使用 JsonDocument 保证全剪裁兼容）
        if (remote.Count == 0)
        {
            var collected = new List<string>();
            foreach (string url in MirrorHubUrls)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    using var resp = await http.SendAsync(req, cts.Token);
                    if (!resp.IsSuccessStatusCode) continue;

                    string body = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(body);
                    if (!doc.RootElement.TryGetProperty("nodes", out var nodesEl) ||
                        nodesEl.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var node in nodesEl.EnumerateArray())
                    {
                        string? cat = node.TryGetProperty("category", out var cEl) ? cEl.GetString() : null;
                        if (!string.Equals(cat, "universal_proxy", StringComparison.Ordinal))
                            continue;

                        if (node.TryGetProperty("capabilities", out var capsEl) &&
                            capsEl.ValueKind == JsonValueKind.Array && capsEl.GetArrayLength() > 0)
                        {
                            bool okCap = false;
                            foreach (var cap in capsEl.EnumerateArray())
                            {
                                string? cs = cap.GetString();
                                if (cs is "release" or "clone") { okCap = true; break; }
                            }
                            if (!okCap) continue;
                        }

                        string? rawUrl = null;
                        if (node.TryGetProperty("url", out var uEl))
                            rawUrl = uEl.GetString();
                        if (string.IsNullOrWhiteSpace(rawUrl) && node.TryGetProperty("domain", out var dEl))
                            rawUrl = $"https://{dEl.GetString()}";

                        rawUrl = rawUrl?.Trim().TrimEnd('/');
                        if (!string.IsNullOrEmpty(rawUrl) &&
                            rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                            !collected.Contains(rawUrl, StringComparer.OrdinalIgnoreCase))
                        {
                            collected.Add(rawUrl);
                        }
                    }

                    if (collected.Count >= 20) break;
                }
                catch { /* 自动切下一个源 */ }
            }

            if (collected.Count > 0)
            {
                remote = collected;
                try
                {
                    using var ms = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(ms))
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        writer.WriteStartArray("mirrors");
                        foreach (string m in collected) writer.WriteStringValue(m);
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                    await File.WriteAllBytesAsync(CachePath, ms.ToArray());
                }
                catch { /* 缓存写失败不影响运行 */ }
            }
        }

        // 3) 合并内置高优兜底节点与在线节点（去重保序）
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in FallbackMirrors.Concat(remote))
        {
            string clean = item.Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(clean) && seen.Add(clean))
                merged.Add(clean);
        }
        return merged;
    }

    public static async Task<JsonDocument?> FetchGitHubApiAsync(HttpClient http, string apiPath)
    {
        string target = $"https://api.github.com{apiPath}";
        foreach (string mirror in ApiMirrors)
        {
            string reqUrl = BuildProxyUrl(mirror, target);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                using var resp = await http.SendAsync(req, cts.Token);
                if ((int)resp.StatusCode == 404 && string.IsNullOrEmpty(mirror))
                    return null;
                if (!resp.IsSuccessStatusCode)
                    continue;

                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonDocument.Parse(body);
            }
            catch { /* 切换下一个 API 镜像 */ }
        }
        return null;
    }

    public static async Task<RepoInfo?> FetchRepoInfoAsync(HttpClient http, string owner, string repo)
    {
        using var doc = await FetchGitHubApiAsync(http, $"/repos/{owner}/{repo}");
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        var root = doc.RootElement;
        string branch = root.TryGetProperty("default_branch", out var bEl) ? (bEl.GetString() ?? "main") : "main";
        long sizeKb = root.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sv) ? sv : 0;
        string desc = root.TryGetProperty("description", out var dEl) ? (dEl.GetString() ?? "").Trim() : "";
        return new RepoInfo(branch, sizeKb, desc);
    }

    public static async Task<ReleaseInfo?> FetchReleaseAsync(
        HttpClient http, string owner, string repo, string? tag = null)
    {
        string primaryPath = string.IsNullOrEmpty(tag)
            ? $"/repos/{owner}/{repo}/releases/latest"
            : $"/repos/{owner}/{repo}/releases/tags/{tag}";

        using var doc = await FetchGitHubApiAsync(http, primaryPath);
        if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var rel = ParseReleaseObject(doc.RootElement);
            if (rel.Assets.Count > 0 || !string.IsNullOrEmpty(tag))
                return rel;
        }

        // 若 latest 无正式版（如仅含预发布），兜底取 releases 列表第一条
        using var listDoc = await FetchGitHubApiAsync(http, $"/repos/{owner}/{repo}/releases");
        if (listDoc is not null && listDoc.RootElement.ValueKind == JsonValueKind.Array &&
            listDoc.RootElement.GetArrayLength() > 0)
        {
            return ParseReleaseObject(listDoc.RootElement[0]);
        }
        return null;
    }

    private static ReleaseInfo ParseReleaseObject(JsonElement el)
    {
        string tag = el.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "latest") : "latest";
        string name = el.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? tag) : tag;
        var assets = new List<ReleaseAsset>();

        if (el.TryGetProperty("assets", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in aEl.EnumerateArray())
            {
                string aname = a.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                long asize = a.TryGetProperty("size", out var asz) && asz.TryGetInt64(out long sz) ? sz : 0;
                string aurl = a.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? "") : "";
                string? digest = null;
                if (a.TryGetProperty("digest", out var dgEl) && dgEl.GetString() is { } dgStr &&
                    dgStr.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && dgStr.Length == 71)
                {
                    digest = dgStr[7..].ToLowerInvariant();
                }
                if (!string.IsNullOrEmpty(aname) && !string.IsNullOrEmpty(aurl))
                    assets.Add(new ReleaseAsset(aname, asize, aurl, digest));
            }
        }
        return new ReleaseInfo(tag, name, assets);
    }

    public static ReleaseAsset? PickPrimaryAsset(List<ReleaseAsset> assets)
    {
        if (assets.Count == 0) return null;
        string[] skipExts = [".txt", ".sha256", ".sha512", ".md5", ".sig", ".asc", ".json", ".yml", ".yaml", ".blockmap"];
        var candidates = assets
            .Where(a => a.Size > 0 && !skipExts.Any(ext => a.Name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var pool = candidates.Count > 0 ? candidates : assets;

        return pool
            .OrderByDescending(ScoreWindowsAsset)
            .ThenByDescending(a => a.Size)
            .First();
    }

    private static int ScoreWindowsAsset(ReleaseAsset asset)
    {
        string n = asset.Name.ToLowerInvariant();
        int score = 0;

        // 明确为其他平台的文件大幅降权，避免 Windows 上默认选中 macOS/Linux 包
        string[] nonWinTokens = ["macos", "darwin", "osx", "linux", ".dmg", ".pkg", ".appimage", ".deb", ".rpm", ".apk", "freebsd", "musl"];
        if (nonWinTokens.Any(n.Contains)) score -= 100;

        // Windows 优先加权
        if (n.EndsWith(".exe") || n.EndsWith(".msi")) score += 50;
        if (n.Contains("win") || n.Contains("setup") || n.Contains("installer")) score += 30;
        if (n.Contains("x64") || n.Contains("amd64") || n.Contains("win64") || n.Contains("x86_64")) score += 15;
        if (n.Contains("arm64") || n.Contains("aarch64") || n.Contains("x86") && !n.Contains("x86_64")) score -= 8;
        if (n.EndsWith(".zip") || n.EndsWith(".7z")) score += 10;

        return score;
    }

    public static async Task<Dictionary<string, string>> FetchReleaseSha256MapAsync(
        HttpClient http, List<ReleaseAsset> assets, List<string> mirrors)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1) 优先采集 GitHub Release API 原生自带的 asset.digest (sha256:...)，零额外网络请求
        foreach (var a in assets)
        {
            if (!string.IsNullOrEmpty(a.DigestSha256))
                map[a.Name] = a.DigestSha256;
        }
        if (map.Count > 0) return map;

        // 2) 回退解析 Release 附带的 SHA256SUMS.txt 等校验文件
        var checksumAsset = assets.FirstOrDefault(a =>
            a.Name.Contains("sha256", StringComparison.OrdinalIgnoreCase) && a.Size < 256 * 1024);
        if (checksumAsset is null) return map;

        string text = "";
        foreach (string mirror in mirrors.Take(4).Append(""))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var resp = await http.GetAsync(BuildProxyUrl(mirror, checksumAsset.DownloadUrl), cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    text = await resp.Content.ReadAsStringAsync(cts.Token);
                    break;
                }
            }
            catch { /* 尝试下一节点 */ }
        }

        foreach (string line in text.Split('\n'))
        {
            var m = Sha256LineRegex().Match(line);
            if (m.Success)
            {
                string digest = m.Groups[1].Value.ToLowerInvariant();
                string fname = Path.GetFileName(m.Groups[2].Value.Trim());
                if (!string.IsNullOrEmpty(fname))
                    map[fname] = digest;
            }
        }
        return map;
    }

    [GeneratedRegex(@"^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$")]
    private static partial Regex Sha256LineRegex();
}
