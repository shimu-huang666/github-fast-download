using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace GitHubFastDownload;

internal sealed class DownloadEngine
{
    private static readonly string SpeedCachePath =
        Path.Combine(Path.GetTempPath(), "gh_fast_dl_speed_cache.json");

    private const double SpeedCacheTtlSeconds = 15 * 60;

    /// <summary>
    /// 强制使用独立 HTTP/1.1 TCP 连接池（MaxConnectionsPerServer=64）：
    /// 避免 .NET SocketsHttpHandler 在 HTTP/2 下将同一镜像的多路分块复用进 1 条 TCP 拥塞窗口，
    /// 让每个并发协程都拿到独立 TCP 窗口，逼近本地宽带与节点理论极限。
    /// </summary>
    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            UseCookies = false
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ConsoleFmt.UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Encoding", "identity");
        return client;
    }

    private static (long TotalSize, bool RangeOk) ParseTotalSize(HttpResponseMessage resp)
    {
        if (resp.StatusCode == HttpStatusCode.PartialContent &&
            resp.Content.Headers.ContentRange is { Length: > 0 } cr)
        {
            return (cr.Length.Value, true);
        }

        if (resp.Content.Headers.ContentLength is { } cl && cl > 0)
            return (cl, false);

        return (-1, false);
    }

    private static bool IsHtmlContent(HttpResponseMessage resp)
    {
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        return mediaType is not null &&
               mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 近期节点测速缓存（15 分钟内优先命中上次实测领跑节点，大幅缩短起跑延迟）
    // =========================================================================

    private static Dictionary<string, double> LoadSpeedCache()
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(SpeedCachePath)) return map;
        try
        {
            string raw = File.ReadAllText(SpeedCachePath);
            using var doc = JsonDocument.Parse(raw);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (doc.RootElement.TryGetProperty("ts", out var tsEl) &&
                now - tsEl.GetDouble() < SpeedCacheTtlSeconds &&
                doc.RootElement.TryGetProperty("speeds", out var spEl) &&
                spEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in spEl.EnumerateObject())
                {
                    if (prop.Value.TryGetDouble(out double val) && val > 0)
                        map[prop.Name] = val;
                }
            }
        }
        catch { /* 忽略损坏缓存 */ }
        return map;
    }

    private static void SaveSpeedCache(List<MirrorProbeResult> measured)
    {
        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                w.WriteStartObject("speeds");
                foreach (var m in measured.Where(x => !string.IsNullOrEmpty(x.Mirror) && x.SpeedBps > 0).Take(16))
                    w.WriteNumber(m.Mirror, m.SpeedBps);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            File.WriteAllBytes(SpeedCachePath, ms.ToArray());
        }
        catch { /* 缓存写失败不影响主流程 */ }
    }

    // =========================================================================
    // 1 秒级快筛竞速探测（单轮并发 + 达标提前起跑 + 兜底扩容）
    // =========================================================================

    public static async Task<(List<MirrorProbeResult> Nodes, long TotalSize, bool RangeOk)>
        ProbeMirrorsAsync(
            HttpClient http,
            string targetUrl,
            List<string> mirrors,
            bool useMirrors,
            CancellationToken ct)
    {
        if (!useMirrors)
        {
            Console.WriteLine("[*] 正在探测直连线路...");
            var single = await FastProbeOneAsync(http, "", targetUrl, ct);
            if (single is null) return ([], -1, false);
            return ([single], single.TotalSize, single.RangeOk);
        }

        // 结合近期速度缓存重排候选池：让实测高速节点永远排在第一批
        var speedCache = LoadSpeedCache();
        var orderedMirrors = mirrors
            .OrderByDescending(m => speedCache.TryGetValue(m, out double spd) ? spd : -1.0)
            .ToList();

        // 第一轮：只并发快测前 8 个高优镜像 + 官方直连（9 路并发，避免低速节点互相拖累）
        var primaryBatch = orderedMirrors.Take(8).Append("").ToList();
        var sw = Stopwatch.StartNew();
        Console.WriteLine($"[*] 正在快筛竞速测速（优先 {primaryBatch.Count} 条高速线路）...");

        var found = await RunFastRaceBatchAsync(http, primaryBatch, targetUrl, earlyExit: true, ct);

        // 若第一轮可用高速线路不足 2 条，自动扩测后续 14 个备用节点
        if (found.Count(x => x.SpeedBps >= 500 * 1024) < 2 && orderedMirrors.Count > 8)
        {
            var backupBatch = orderedMirrors.Skip(8).Take(14).ToList();
            Console.WriteLine($"[*] 高速线路偏少，扩测 {backupBatch.Count} 个备用节点...");
            var extra = await RunFastRaceBatchAsync(http, backupBatch, targetUrl, earlyExit: false, ct);
            found.AddRange(extra);
        }

        if (found.Count == 0)
            return ([], -1, false);

        var ranked = found
            .GroupBy(x => x.Mirror, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.SpeedBps).First())
            .OrderByDescending(x => x.SpeedBps)
            .ToList();

        SaveSpeedCache(ranked);

        long totalSize = MajoritySize(ranked);
        bool rangeOk = ranked.Any(x => x.RangeOk) && totalSize > 0;
        Console.WriteLine($"[+] 线路测速完成 ({sw.Elapsed.TotalSeconds:F2}s) | 可用节点 {ranked.Count} 个 | 领跑: {ranked[0].Label} ({ConsoleFmt.FmtSpeed(ranked[0].SpeedBps)})");
        return (ranked, totalSize, rangeOk);
    }

    private static async Task<List<MirrorProbeResult>> RunFastRaceBatchAsync(
        HttpClient http,
        List<string> candidates,
        string targetUrl,
        bool earlyExit,
        CancellationToken outerCt)
    {
        var results = new ConcurrentBag<MirrorProbeResult>();
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var sw = Stopwatch.StartNew();

        var tasks = candidates.Select(async mirror =>
        {
            var res = await FastProbeOneAsync(http, mirror, targetUrl, raceCts.Token);
            if (res is null) return;
            results.Add(res);

            // 提前起跑判定：一旦拿到 >=4 个有效高速节点，立刻收网开跑不再等超时死节点
            if (earlyExit && !raceCts.IsCancellationRequested && sw.Elapsed.TotalSeconds >= 0.75)
            {
                var snap = results.ToArray();
                double top3Sum = snap.OrderByDescending(x => x.SpeedBps).Take(3).Sum(x => x.SpeedBps);
                bool hasRocket = snap.Any(x => x.SpeedBps >= 8 * 1024 * 1024);
                bool enoughHealthy = sw.Elapsed.TotalSeconds >= 1.15 && snap.Length >= 4 && top3Sum >= 3.0 * 1024 * 1024;
                if (enoughHealthy || (snap.Length >= 3 && top3Sum >= 9 * 1024 * 1024) || (snap.Length >= 2 && hasRocket))
                {
                    try { raceCts.Cancel(); } catch { }
                }
            }
        }).ToArray();

        try { await Task.WhenAll(tasks); } catch { /* 提前结束会取消慢速探测，属预期行为 */ }
        return results.ToList();
    }

    private static async Task<MirrorProbeResult?> FastProbeOneAsync(
        HttpClient http, string mirror, string targetUrl, CancellationToken outerCt)
    {
        string url = MirrorPool.BuildProxyUrl(mirror, targetUrl);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(TimeSpan.FromSeconds(1.9));

        var totalSw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 2 * 1024 * 1024 - 1);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

            if ((resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent) ||
                IsHtmlContent(resp))
                return null;

            var (totalSize, rangeOk) = ParseTotalSize(resp);
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);

            byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
            long warm = 0;
            long steadyGot = 0;
            double steadyDt = 0;
            try
            {
                // 快速预热 64 KB
                var warmSw = Stopwatch.StartNew();
                while (warm < 65536 && warmSw.Elapsed.TotalSeconds < 0.6)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, 65536), cts.Token);
                    if (n <= 0) break;
                    warm += n;
                }

                // 测量稳态吞吐（最多 1.5 MB 或 0.8s）
                var steadySw = Stopwatch.StartNew();
                while (steadyGot < 1536 * 1024 && steadySw.Elapsed.TotalSeconds < 0.8)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, 262144), cts.Token);
                    if (n <= 0) break;
                    steadyGot += n;
                }
                steadyDt = Math.Max(steadySw.Elapsed.TotalSeconds, 0.01);
            }
            catch (OperationCanceledException) when (warm + steadyGot >= 131072)
            {
                // 提前收网时已拿到足够样本，保留已测吞吐
                steadyDt = Math.Max(totalSw.Elapsed.TotalSeconds - 0.15, 0.05);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            long totalGot = warm + steadyGot;
            if (totalGot < 1024 && (totalSize < 0 || totalSize >= 1024))
                return null;

            double speed = steadyGot >= 65536
                ? steadyGot / steadyDt
                : totalGot / Math.Max(totalSw.Elapsed.TotalSeconds, 0.01);

            return new MirrorProbeResult
            {
                Mirror = mirror,
                Label = string.IsNullOrEmpty(mirror) ? "GitHub直连" : mirror.Replace("https://", ""),
                TtfbSec = totalSw.Elapsed.TotalSeconds,
                SpeedBps = speed,
                TotalSize = totalSize,
                RangeOk = rangeOk
            };
        }
        catch
        {
            return null;
        }
    }

    private static long MajoritySize(List<MirrorProbeResult> nodes)
    {
        var sizes = nodes.Where(n => n.TotalSize > 0).Select(n => n.TotalSize).ToList();
        if (sizes.Count == 0) return -1;
        return sizes.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
    }

    public static async Task<List<MirrorProbeResult>> BenchmarkMirrorsAsync(
        HttpClient http, List<string> mirrors, CancellationToken ct)
    {
        // 用本仓库稳定公开 Release 作为通用测速样本，低并发测出各镜像真实延迟与吞吐
        const string probeUrl =
            "https://github.com/shimu-huang666/github-fast-download/releases/download/v1.0.0/GitHub-Fast-Download.exe";
        var candidates = mirrors.Take(12).ToList();
        var results = new ConcurrentBag<MirrorProbeResult>();
        using var sem = new SemaphoreSlim(4);

        var tasks = candidates.Select(async mirror =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var r = await FastProbeOneAsync(http, mirror, probeUrl, ct);
                if (r is not null) results.Add(r);
            }
            finally
            {
                sem.Release();
            }
        });
        await Task.WhenAll(tasks);

        var ranked = results.OrderByDescending(x => x.SpeedBps).ToList();
        if (ranked.Count > 0) SaveSpeedCache(ranked);
        return ranked;
    }

    // =========================================================================
    // 极限满速多节点并发引擎 v3.1（16–32 独立 HTTP/1.1 TCP + IDM 动态二分窃取 + 零合并直写）
    // =========================================================================

    public static async Task<bool> DownloadFileSmartAsync(
        HttpClient http,
        string targetUrl,
        string destPath,
        List<string> mirrors,
        bool useMirrors,
        string? expectedSha256,
        CancellationToken ct,
        Action<TransferTelemetry>? onProgress = null,
        string concurrencyProfile = "auto",
        bool autoVerifySha256 = true)
    {
        string fileName = Path.GetFileName(destPath);
        var taskSw = Stopwatch.StartNew();

        onProgress?.Invoke(new TransferTelemetry
        {
            FileName = fileName,
            Status = "probing",
            StageText = "快筛竞速测速中",
            TotalBytes = 0,
            DownloadedBytes = 0,
            ElapsedSec = 0,
            EtaSec = -1
        });

        var (healthy, totalSize, rangeOk) = await ProbeMirrorsAsync(
            http, targetUrl, mirrors, useMirrors, ct);

        if (healthy.Count == 0)
        {
            Console.WriteLine("[错误] 所有节点及直连均无法访问该文件，请检查链接是否有效或是否为私有仓库。");
            onProgress?.Invoke(new TransferTelemetry
            {
                FileName = fileName,
                Status = "error",
                StageText = "所有节点不可用",
                ErrorMessage = "所有镜像节点及直连均无法访问该文件，请检查链接是否有效或是否为私有仓库。",
                ElapsedSec = taskSw.Elapsed.TotalSeconds
            });
            return false;
        }

        // 仅当支持 Range 的领跑节点速度不弱于最快流式节点的 45% 时才启用多路分块并发
        var rangeNodes = healthy.Where(n => n.RangeOk).ToList();
        bool useMulti = rangeOk &&
                        totalSize >= 2 * 1024 * 1024 &&
                        rangeNodes.Count > 0 &&
                        rangeNodes[0].SpeedBps >= healthy[0].SpeedBps * 0.45;

        bool ok;
        TransferTelemetry? lastTelemetry = null;
        void ForwardTelemetry(TransferTelemetry snap)
        {
            lastTelemetry = snap;
            onProgress?.Invoke(snap);
        }

        if (useMulti)
        {
            ok = await DownloadMultiMirrorAsync(
                http, targetUrl, destPath, rangeNodes, totalSize, taskSw, concurrencyProfile, ForwardTelemetry, ct);
            if (!ok && !ct.IsCancellationRequested)
            {
                Console.WriteLine("[*] 正在回退至最快节点流式下载...");
                ok = await DownloadStreamAsync(http, targetUrl, destPath, healthy, totalSize, taskSw, ForwardTelemetry, ct);
            }
        }
        else
        {
            ok = await DownloadStreamAsync(http, targetUrl, destPath, healthy, totalSize, taskSw, ForwardTelemetry, ct);
        }

        if (!ok) return false;

        Console.WriteLine($"[✓] 已保存至: {destPath}");

        bool shaVerified = false;
        if (autoVerifySha256 && !string.IsNullOrEmpty(expectedSha256))
        {
            Console.WriteLine("[*] 正在进行 SHA256 完整性校验...");
            if (lastTelemetry is not null)
            {
                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = fileName,
                    Status = "verifying",
                    StageText = "正在校验 SHA256",
                    TotalBytes = lastTelemetry.TotalBytes,
                    DownloadedBytes = lastTelemetry.DownloadedBytes,
                    InstSpeedBps = 0,
                    AvgSpeedBps = lastTelemetry.AvgSpeedBps,
                    PeakSpeedBps = lastTelemetry.PeakSpeedBps,
                    ActiveThreads = 0,
                    EtaSec = 0,
                    ElapsedSec = taskSw.Elapsed.TotalSeconds,
                    ChunkSize = lastTelemetry.ChunkSize,
                    Chunks = lastTelemetry.Chunks,
                    Contributions = lastTelemetry.Contributions,
                    Sha256 = expectedSha256,
                    ShaVerified = false,
                    SavedPath = destPath
                });
            }

            string actual = await ComputeSha256Async(destPath, ct);
            if (actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                shaVerified = true;
                Console.WriteLine($"[✓] SHA256 校验通过: {actual[..16]}...");
            }
            else
            {
                Console.WriteLine($"[!] 警告: SHA256 不一致!\n    期望: {expectedSha256}\n    实际: {actual}");
                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = fileName,
                    Status = "error",
                    StageText = "SHA256 校验失败",
                    TotalBytes = totalSize > 0 ? totalSize : (lastTelemetry?.TotalBytes ?? 0),
                    DownloadedBytes = lastTelemetry?.DownloadedBytes ?? 0,
                    ElapsedSec = taskSw.Elapsed.TotalSeconds,
                    ErrorMessage = $"SHA256 校验不一致（期望 {expectedSha256[..12]}...，实际 {actual[..12]}...）"
                });
                return false;
            }
        }

        long finalSize = new FileInfo(destPath).Length;
        double finalElapsed = Math.Max(taskSw.Elapsed.TotalSeconds, 0.01);
        double finalAvg = finalSize / finalElapsed;
        onProgress?.Invoke(new TransferTelemetry
        {
            FileName = fileName,
            Status = "done",
            StageText = shaVerified ? "已完成（SHA256 已校验）" : "下载完成",
            TotalBytes = finalSize,
            DownloadedBytes = finalSize,
            InstSpeedBps = finalAvg,
            AvgSpeedBps = finalAvg,
            PeakSpeedBps = Math.Max(lastTelemetry?.PeakSpeedBps ?? 0, finalAvg),
            ActiveThreads = 0,
            EtaSec = 0,
            ElapsedSec = finalElapsed,
            ChunkSize = lastTelemetry?.ChunkSize ?? 0,
            Chunks = lastTelemetry is not null && lastTelemetry.Chunks.Count > 0
                ? lastTelemetry.Chunks.Select(c => new ChunkSlotSnapshot("done", 1.0, c.Node)).ToList()
                : [],
            Contributions = lastTelemetry?.Contributions ?? [],
            Sha256 = shaVerified ? expectedSha256 : null,
            ShaVerified = shaVerified,
            SavedPath = destPath
        });

        return true;
    }

    private sealed class SegmentState
    {
        public readonly int Id;
        public readonly long Start;
        public long Current; // 已落盘的下一个待写偏移（单调递增）
        public long End;     // 闭区间终点（可被动态二分缩小）
        public bool Active;
        public bool Done;
        public bool IsTakeover;
        public string NodeLabel = "";
        public double StartedAt;
        public readonly CancellationTokenSource CancelCts = new();

        public SegmentState(int id, long start, long end)
        {
            Id = id;
            Start = start;
            Current = start;
            End = end;
        }

        public long Remaining => Done ? 0 : Math.Max(0, End - Current + 1);
    }

    private static async Task<bool> DownloadMultiMirrorAsync(
        HttpClient http,
        string targetUrl,
        string destPath,
        List<MirrorProbeResult> rangeNodes,
        long totalSize,
        Stopwatch taskSw,
        string concurrencyProfile,
        Action<TransferTelemetry>? onProgress,
        CancellationToken outerCt)
    {
        // 只保留高速梯队（最多前 6 个节点，且不低于领跑节点的 18%）
        double topSpeed = rangeNodes[0].SpeedBps;
        var selected = rangeNodes
            .Take(6)
            .Where(n => n.SpeedBps >= Math.Max(topSpeed * 0.18, 250 * 1024))
            .ToList();
        if (selected.Count == 0)
            selected = rangeNodes.Take(2).ToList();

        // 若单节点遥遥领先（>= 2.5 倍且 >= 8 MB/s），集中 16 条独立 HTTP/1.1 TCP 打满该节点
        if (selected.Count >= 2 &&
            selected[0].SpeedBps >= 8 * 1024 * 1024 &&
            selected[0].SpeedBps >= selected[1].SpeedBps * 2.5)
        {
            selected = [selected[0]];
        }

        // 高并发独立 TCP 池：根据偏好档位与文件体量分配独立 HTTP/1.1 TCP
        int workerCount = totalSize switch
        {
            >= 80L * 1024 * 1024 => selected.Count >= 3 ? 32 : 20,
            >= 16L * 1024 * 1024 => selected.Count >= 3 ? 20 : 16,
            >= 6L * 1024 * 1024 => 10,
            _ => 4
        };
        if (concurrencyProfile.Equals("gentle", StringComparison.OrdinalIgnoreCase))
            workerCount = Math.Min(workerCount, 8);
        else if (concurrencyProfile.Equals("turbo", StringComparison.OrdinalIgnoreCase) && totalSize >= 32L * 1024 * 1024)
            workerCount = Math.Max(workerCount, selected.Count >= 3 ? 32 : 24);
        workerCount = Math.Min(workerCount, (int)Math.Max(1, totalSize / (512 * 1024)));

        // 按速度加权分配各节点初始连接数（每节点上限 10 条，兼顾跑满吞吐与防流控）
        var workerMirrors = new List<MirrorProbeResult>(workerCount);
        if (selected.Count == 1)
        {
            for (int i = 0; i < workerCount; i++) workerMirrors.Add(selected[0]);
        }
        else
        {
            double sumSpd = selected.Sum(n => Math.Max(n.SpeedBps, 1.0));
            int minCap = (workerCount + selected.Count - 1) / selected.Count;
            int capPerNode = Math.Max(minCap, Math.Max(8, (int)Math.Ceiling(workerCount * 0.45)));
            var counts = new int[selected.Count];
            int assigned = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                int c = Math.Clamp((int)Math.Round(workerCount * (selected[i].SpeedBps / sumSpd)), 2, capPerNode);
                counts[i] = c;
                assigned += c;
            }
            // 微调到精确等于 workerCount
            int cursor = 0;
            while (assigned < workerCount)
            {
                if (counts[cursor] < capPerNode) { counts[cursor]++; assigned++; }
                cursor = (cursor + 1) % selected.Count;
            }
            while (assigned > workerCount)
            {
                int idx = Array.IndexOf(counts, counts.Max());
                if (counts[idx] > 1) { counts[idx]--; assigned--; } else break;
            }
            // 交错排布各节点连接，避免启动瞬间同一节点并发握手尖峰
            while (workerMirrors.Count < workerCount)
            {
                for (int i = 0; i < selected.Count && workerMirrors.Count < workerCount; i++)
                {
                    if (counts[i] > 0)
                    {
                        workerMirrors.Add(selected[i]);
                        counts[i]--;
                    }
                }
            }
        }

        // 初始切分为与 workerCount 等数的连续大分段（零中途 TTFB 停顿）
        var segments = new List<SegmentState>(workerCount * 2);
        long baseSegSize = totalSize / workerCount;
        for (int i = 0; i < workerCount; i++)
        {
            long s = i * baseSegSize;
            long e = (i == workerCount - 1) ? totalSize - 1 : (s + baseSegSize - 1);
            segments.Add(new SegmentState(i, s, e));
        }

        string topSummary = string.Join(", ",
            selected.Select(n => $"{n.Label}({ConsoleFmt.FmtSpeed(n.SpeedBps)})"));
        Console.WriteLine($"[+] 文件大小: {ConsoleFmt.FmtSize(totalSize)} | 初始连续分段: {workerCount} x {ConsoleFmt.FmtSize(baseSegSize)} (IDM动态二分窃取)");
        Console.WriteLine($"[+] 启用 {selected.Count} 个镜像共 {workerCount} 条独立 HTTP/1.1 TCP | 领跑: {topSummary}");

        string? parentDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        string partPath = destPath + ".part";
        using SafeFileHandle fileHandle = File.OpenHandle(
            partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.RandomAccess, totalSize);
        RandomAccess.SetLength(fileHandle, totalSize);

        var segLock = new object();
        long writtenBytes = 0;
        int activeWorkers = 0;
        int nextSegId = workerCount;
        const long MinSplitRemaining = 512L * 1024; // 剩余 >= 512 KB 即可动态二分窃取
        var contrib = new ConcurrentDictionary<string, long>();
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var sw = Stopwatch.StartNew();

        bool IsAllDoneLocked() => segments.All(s => s.Done || s.Current > s.End);

        // 为空闲连接获取任务：优先取未激活分段 -> 动态二分剩余最大分段 -> 极端滞后尾块接管
        SegmentState? AcquireSegment(int workerIdx, ref MirrorProbeResult curNode)
        {
            double now = sw.Elapsed.TotalSeconds;
            lock (segLock)
            {
                if (IsAllDoneLocked()) return null;

                // 1) 首轮或失败重入：优先领取空闲未激活分段
                if (workerIdx >= 0 && workerIdx < segments.Count && !segments[workerIdx].Active && !segments[workerIdx].Done)
                {
                    var own = segments[workerIdx];
                    own.Active = true;
                    own.StartedAt = now;
                    return own;
                }
                foreach (var s in segments)
                {
                    if (!s.Active && !s.Done && s.Current <= s.End)
                    {
                        s.Active = true;
                        s.StartedAt = now;
                        return s;
                    }
                }

                // 2) IDM 核心：找到当前剩余字节最多的在途分段，零重复流量拦腰二分
                SegmentState? largest = null;
                long maxRem = MinSplitRemaining - 1;
                foreach (var s in segments)
                {
                    if (!s.Done)
                    {
                        long rem = s.Remaining;
                        if (rem > maxRem)
                        {
                            maxRem = rem;
                            largest = s;
                        }
                    }
                }
                if (largest is not null)
                {
                    long rem = largest.End - largest.Current + 1;
                    long splitOffset = largest.Current + (rem / 2);
                    long oldEnd = largest.End;
                    largest.End = splitOffset - 1;

                    var stolen = new SegmentState(nextSegId++, splitOffset, oldEnd)
                    {
                        Active = true,
                        StartedAt = now
                    };
                    segments.Add(stolen);
                    return stolen;
                }

                // 3) 极端收尾：仅当残余尾块持续 >3.5s 无字节写入（避免误杀仍在正常 TTFB 握手的连接）才接管
                SegmentState? stalled = null;
                double maxAge = 3.5;
                if (segments.Count < workerCount * 4)
                {
                    foreach (var s in segments)
                    {
                        if (!s.Done && s.Active && s.Current <= s.End)
                        {
                            double age = now - s.StartedAt;
                            if (age > maxAge)
                            {
                                maxAge = age;
                                stalled = s;
                            }
                        }
                    }
                }
                if (stalled is not null)
                {
                    // 将滞后尾块当前未完成区间交由当前高速连接接管，并取消旧慢连接
                    long resumeFrom = stalled.Current;
                    long oldEnd = stalled.End;
                    stalled.End = resumeFrom - 1;
                    stalled.Done = true;
                    try { stalled.CancelCts.Cancel(); } catch { }

                    var takeover = new SegmentState(nextSegId++, resumeFrom, oldEnd)
                    {
                        Active = true,
                        IsTakeover = true,
                        StartedAt = now
                    };
                    segments.Add(takeover);
                    // 接管尾块优先切到首推领跑节点
                    curNode = selected[0];
                    return takeover;
                }
            }
            return null;
        }

        async Task RunWorkerAsync(int workerIdx, MirrorProbeResult initialNode)
        {
            var curNode = initialNode;
            int failCount = 0;
            bool firstRound = true;
            Interlocked.Increment(ref activeWorkers);

            try
            {
                while (!localCts.IsCancellationRequested)
                {
                    var seg = AcquireSegment(firstRound ? workerIdx : -1, ref curNode);
                    firstRound = false;
                    if (seg is null)
                    {
                        bool allFinished;
                        lock (segLock) { allFinished = IsAllDoneLocked(); }
                        if (allFinished)
                        {
                            try { localCts.Cancel(); } catch { }
                            return;
                        }
                        await Task.Delay(50, localCts.Token);
                        continue;
                    }

                    string url = MirrorPool.BuildProxyUrl(curNode.Mirror, targetUrl);
                    long reqStart, reqEnd;
                    lock (segLock)
                    {
                        reqStart = seg.Current;
                        reqEnd = seg.End;
                        seg.NodeLabel = curNode.Label;
                    }
                    if (reqStart > reqEnd)
                    {
                        lock (segLock) { seg.Done = true; seg.Active = false; }
                        continue;
                    }

                    byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
                    try
                    {
                        using var segCts = CancellationTokenSource.CreateLinkedTokenSource(
                            localCts.Token, seg.CancelCts.Token);
                        using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                        hdrCts.CancelAfter(TimeSpan.FromSeconds(8));

                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Range = new RangeHeaderValue(reqStart, reqEnd);
                        using var resp = await http.SendAsync(
                            req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);

                        if (resp.StatusCode != HttpStatusCode.PartialContent || IsHtmlContent(resp))
                            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

                        await using var stream = await resp.Content.ReadAsStreamAsync(segCts.Token);
                        long cursorPos = reqStart;
                        long segGot = 0;
                        var segSw = Stopwatch.StartNew();

                        while (!segCts.IsCancellationRequested)
                        {
                            long targetEnd;
                            lock (segLock) { targetEnd = seg.End; }
                            if (cursorPos > targetEnd) break;

                            int maxRead = (int)Math.Min(262144, targetEnd - cursorPos + 1);
                            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                            readCts.CancelAfter(TimeSpan.FromSeconds(6));

                            int n = await stream.ReadAsync(buf.AsMemory(0, maxRead), readCts.Token);
                            if (n <= 0) break;

                            // 再次检查是否刚被二分缩小终点，只写入合法区间，保证零重叠、零错写
                            int writeLen;
                            lock (segLock)
                            {
                                long allowed = seg.End - cursorPos + 1;
                                writeLen = (int)Math.Min(n, Math.Max(0, allowed));
                                if (writeLen > 0)
                                {
                                    seg.Current = cursorPos + writeLen;
                                    seg.StartedAt = sw.Elapsed.TotalSeconds;
                                }
                            }

                            if (writeLen <= 0) break;

                            RandomAccess.Write(fileHandle, buf.AsSpan(0, writeLen), cursorPos);
                            cursorPos += writeLen;
                            segGot += writeLen;
                            Interlocked.Add(ref writtenBytes, writeLen);
                            contrib.AddOrUpdate(curNode.Label, writeLen, (_, prev) => prev + writeLen);

                            // 若已被窃取完，立即优雅结束本流，省去读完余量
                            lock (segLock)
                            {
                                if (seg.Current > seg.End)
                                {
                                    seg.Done = true;
                                    seg.Active = false;
                                    break;
                                }
                            }

                            // 慢流保护：若单流持续 >3s 且速度低于 120 KB/s，主动释放让更快节点接手
                            if (topSpeed >= 2 * 1024 * 1024 &&
                                segSw.Elapsed.TotalSeconds > 3.0 &&
                                (segGot / segSw.Elapsed.TotalSeconds) < 120 * 1024)
                            {
                                throw new TimeoutException("单连接过慢");
                            }
                        }

                        bool completed;
                        lock (segLock)
                        {
                            completed = seg.Current > seg.End;
                            if (completed) seg.Done = true;
                            seg.Active = false;
                            if (IsAllDoneLocked())
                            {
                                try { localCts.Cancel(); } catch { }
                            }
                        }

                        if (!completed && !segCts.IsCancellationRequested)
                            throw new IOException("流提前结束");

                        failCount = 0;
                    }
                    catch (OperationCanceledException) when (localCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException) when (seg.CancelCts.IsCancellationRequested)
                    {
                        // 尾块已被接管，退出等待下一任务
                        continue;
                    }
                    catch
                    {
                        lock (segLock)
                        {
                            if (!seg.Done) seg.Active = false;
                        }
                        failCount++;
                        // 切换到另一个健康节点重试（保持多节点分散，不退化到死节点）
                        if (selected.Count > 1)
                            curNode = selected[(selected.IndexOf(curNode) + 1) % selected.Count];
                        if (failCount >= 5)
                            return;
                        try { await Task.Delay(120, localCts.Token); } catch { return; }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeWorkers);
            }
        }

        var workerTasks = Enumerable.Range(0, workerCount)
            .Select(i => RunWorkerAsync(i, workerMirrors[i]))
            .ToArray();
        var allWorkersTask = Task.WhenAll(workerTasks);

        List<ChunkSlotSnapshot> BuildVisualSlots()
        {
            const int slotCount = 16;
            long slotSize = (totalSize + slotCount - 1) / slotCount;
            var slots = new List<ChunkSlotSnapshot>(slotCount);
            lock (segLock)
            {
                for (int i = 0; i < slotCount; i++)
                {
                    long s0 = i * slotSize;
                    long s1 = Math.Min(totalSize - 1, s0 + slotSize - 1);
                    long len = Math.Max(1, s1 - s0 + 1);
                    long covered = 0;
                    bool anyActive = false;
                    bool anyTakeover = false;
                    string nodeLbl = "";

                    foreach (var seg in segments)
                    {
                        if (seg.End < s0 || seg.Start > s1) continue;
                        long doneEnd = Math.Min(seg.Current - 1, seg.End);
                        long ovStart = Math.Max(seg.Start, s0);
                        long ovEnd = Math.Min(doneEnd, s1);
                        if (ovEnd >= ovStart) covered += (ovEnd - ovStart + 1);

                        if (seg.Active && !seg.Done && seg.Current <= s1 && seg.End >= s0)
                        {
                            anyActive = true;
                            if (seg.IsTakeover) anyTakeover = true;
                            if (!string.IsNullOrEmpty(seg.NodeLabel)) nodeLbl = seg.NodeLabel;
                        }
                        else if (string.IsNullOrEmpty(nodeLbl) && !string.IsNullOrEmpty(seg.NodeLabel))
                        {
                            nodeLbl = seg.NodeLabel;
                        }
                    }

                    double prog = Math.Clamp((double)covered / len, 0.0, 1.0);
                    string st = prog >= 0.999 ? "done"
                        : anyTakeover ? "hedged"
                        : anyActive ? "active"
                        : prog > 0 ? "active" : "pending";
                    slots.Add(new ChunkSlotSnapshot(st, st == "done" ? 1.0 : prog, nodeLbl));
                }
            }
            return slots;
        }

        string fileName = Path.GetFileName(destPath);
        double lastT = 0;
        long lastWritten = 0;
        double peakSpeed = 0;
        while (!allWorkersTask.IsCompleted)
        {
            await Task.WhenAny(allWorkersTask, Task.Delay(250));
            double now = sw.Elapsed.TotalSeconds;
            double totalElapsedFromStart = Math.Max(taskSw.Elapsed.TotalSeconds, 0.01);
            long curW = Interlocked.Read(ref writtenBytes);
            int alive = Volatile.Read(ref activeWorkers);
            bool finished = curW >= totalSize;

            double dtStep = Math.Max(now - lastT, 0.01);
            double instSpeed = Math.Max(curW - lastWritten, 0) / dtStep;
            if (instSpeed > peakSpeed) peakSpeed = instSpeed;
            long shownB = Math.Min(curW, totalSize);
            double avgTransferSpeed = shownB / Math.Max(now, 0.01);
            double avgFromStartSpeed = shownB / totalElapsedFromStart;
            double pct = (double)shownB / totalSize * 100.0;
            double eta = avgTransferSpeed > 1 ? (totalSize - shownB) / avgTransferSpeed : -1;

            const int barLen = 18;
            int filled = (int)(barLen * shownB / totalSize);
            string bar = new string('█', filled) + new string('░', barLen - filled);
            ConsoleFmt.PrintProgressLine(
                $"[{bar}] {pct,5:F1}% | {ConsoleFmt.FmtSize(shownB)}/{ConsoleFmt.FmtSize(totalSize)} | " +
                $"{ConsoleFmt.FmtSpeed(instSpeed)} (均{ConsoleFmt.FmtSpeed(avgTransferSpeed)}) | {alive,2}T | {ConsoleFmt.FmtEta(eta)}");

            if (onProgress is not null)
            {
                var slots = BuildVisualSlots();
                bool hedging = slots.Any(s => s.State == "hedged");
                var contribList = contrib
                    .Where(kv => kv.Value > 0)
                    .OrderByDescending(kv => kv.Value)
                    .Take(5)
                    .Select(kv => new MirrorContribSnapshot(kv.Key, kv.Value))
                    .ToList();

                onProgress(new TransferTelemetry
                {
                    FileName = fileName,
                    Status = hedging ? "hedging" : "downloading",
                    StageText = hedging ? "尾部抢跑接管中" : "IDM 动态二分并发中",
                    TotalBytes = totalSize,
                    DownloadedBytes = shownB,
                    InstSpeedBps = instSpeed,
                    AvgSpeedBps = avgFromStartSpeed,
                    PeakSpeedBps = peakSpeed,
                    ActiveThreads = alive,
                    EtaSec = eta,
                    ElapsedSec = totalElapsedFromStart,
                    ChunkSize = (totalSize + 15) / 16,
                    Chunks = slots,
                    Contributions = contribList
                });
            }

            lastT = now;
            lastWritten = curW;
            if (finished) break;
        }

        try { await allWorkersTask; } catch { /* 忽略取消异常 */ }
        lock (segLock)
        {
            foreach (var s in segments) s.CancelCts.Dispose();
        }
        fileHandle.Dispose();

        double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.01);
        long finalWritten = Interlocked.Read(ref writtenBytes);
        bool allDone;
        lock (segLock) { allDone = IsAllDoneLocked(); }
        allDone = allDone && finalWritten == totalSize &&
                  File.Exists(partPath) && new FileInfo(partPath).Length == totalSize;

        if (!allDone)
        {
            Console.WriteLine(outerCt.IsCancellationRequested
                ? "\n[!] 用户中断下载。"
                : $"\n[!] 多节点分段未完全完成 ({ConsoleFmt.FmtSize(finalWritten)}/{ConsoleFmt.FmtSize(totalSize)})。");
            if (outerCt.IsCancellationRequested)
            {
                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = fileName,
                    Status = "cancelled",
                    StageText = "已取消下载",
                    TotalBytes = totalSize,
                    DownloadedBytes = finalWritten,
                    AvgSpeedBps = finalWritten / Math.Max(taskSw.Elapsed.TotalSeconds, 0.01),
                    PeakSpeedBps = peakSpeed,
                    ElapsedSec = taskSw.Elapsed.TotalSeconds
                });
            }
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            return false;
        }

        File.Move(partPath, destPath, overwrite: true);

        double finalAvg = totalSize / elapsed;
        ConsoleFmt.PrintProgressLine(
            $"[{new string('█', 18)}] 100.0% | {ConsoleFmt.FmtSize(totalSize)}/{ConsoleFmt.FmtSize(totalSize)} | " +
            $"耗时 {elapsed:F2}s | 均速 {ConsoleFmt.FmtSpeed(finalAvg)} | 峰值 {ConsoleFmt.FmtSpeed(peakSpeed)}");
        Console.WriteLine();

        var topContrib = contrib
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .ToList();
        if (topContrib.Count > 0)
            Console.WriteLine($"[+] 主要加速节点贡献: {string.Join(", ", topContrib.Select(kv => $"{kv.Key}({ConsoleFmt.FmtSize(kv.Value)})"))}");

        onProgress?.Invoke(new TransferTelemetry
        {
            FileName = fileName,
            Status = "downloading",
            StageText = "已落盘，准备校验",
            TotalBytes = totalSize,
            DownloadedBytes = totalSize,
            InstSpeedBps = finalAvg,
            AvgSpeedBps = totalSize / Math.Max(taskSw.Elapsed.TotalSeconds, 0.01),
            PeakSpeedBps = peakSpeed,
            ActiveThreads = 0,
            EtaSec = 0,
            ElapsedSec = taskSw.Elapsed.TotalSeconds,
            ChunkSize = (totalSize + 15) / 16,
            Chunks = Enumerable.Range(0, 16).Select(_ => new ChunkSlotSnapshot("done", 1.0, "")).ToList(),
            Contributions = topContrib.Select(kv => new MirrorContribSnapshot(kv.Key, kv.Value)).ToList(),
            SavedPath = destPath
        });

        return true;
    }

    // =========================================================================
    // 极速流式下载（适用于源码 archive.zip 等不支持 Range 的动态压缩流）
    // =========================================================================

    private static async Task<bool> DownloadStreamAsync(
        HttpClient http,
        string targetUrl,
        string destPath,
        List<MirrorProbeResult> healthyNodes,
        long totalSize,
        Stopwatch taskSw,
        Action<TransferTelemetry>? onProgress,
        CancellationToken outerCt)
    {
        string? parentDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        string fileName = Path.GetFileName(destPath);
        string partPath = destPath + ".part";
        double peakSpeed = 0;

        foreach (var node in healthyNodes.Take(5))
        {
            if (outerCt.IsCancellationRequested) return false;

            string url = MirrorPool.BuildProxyUrl(node.Mirror, targetUrl);
            Console.WriteLine($"[+] 启动极速流式下载 | 节点: {node.Label} (测速 {ConsoleFmt.FmtSpeed(node.SpeedBps)})");
            var sw = Stopwatch.StartNew();
            long got = 0;
            double lastT = 0;
            long lastGot = 0;

            try
            {
                using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                hdrCts.CancelAfter(TimeSpan.FromSeconds(12));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);

                if (resp.StatusCode != HttpStatusCode.OK || IsHtmlContent(resp))
                {
                    Console.WriteLine($"[!] 节点 {node.Label} 返回异常 HTTP {(int)resp.StatusCode}，切换下一节点...");
                    continue;
                }

                long respLength = resp.Content.Headers.ContentLength ?? -1;
                bool hasContentEncoding = resp.Content.Headers.ContentEncoding.Count > 0;
                long knownTotal = respLength > 0 ? respLength : totalSize;
                await using var netStream = await resp.Content.ReadAsStreamAsync(outerCt);
                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true))
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
                    try
                    {
                        while (true)
                        {
                            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                            readCts.CancelAfter(TimeSpan.FromSeconds(15));
                            int n = await netStream.ReadAsync(buf.AsMemory(0, 262144), readCts.Token);
                            if (n <= 0) break;

                            await fs.WriteAsync(buf.AsMemory(0, n), outerCt);
                            got += n;

                            double now = sw.Elapsed.TotalSeconds;
                            if (now - lastT >= 0.25)
                            {
                                double inst = (got - lastGot) / Math.Max(now - lastT, 0.01);
                                if (inst > peakSpeed) peakSpeed = inst;
                                double avgStream = got / Math.Max(now, 0.01);
                                double totalElapsed = Math.Max(taskSw.Elapsed.TotalSeconds, 0.01);
                                double avgFromStart = got / totalElapsed;
                                if (knownTotal > 0)
                                {
                                    double pct = (double)got / knownTotal * 100.0;
                                    ConsoleFmt.PrintProgressLine(
                                        $"已下载 {pct,5:F1}% | {ConsoleFmt.FmtSize(got)}/{ConsoleFmt.FmtSize(knownTotal)} | " +
                                        $"{ConsoleFmt.FmtSpeed(inst)} (均{ConsoleFmt.FmtSpeed(avgStream)})");
                                }
                                else
                                {
                                    ConsoleFmt.PrintProgressLine(
                                        $"已下载 {ConsoleFmt.FmtSize(got)} | {ConsoleFmt.FmtSpeed(inst)} (均{ConsoleFmt.FmtSpeed(avgStream)})");
                                }

                                onProgress?.Invoke(new TransferTelemetry
                                {
                                    FileName = fileName,
                                    Status = "downloading",
                                    StageText = $"最快节点流式传输 ({node.Label})",
                                    TotalBytes = knownTotal > 0 ? knownTotal : got,
                                    DownloadedBytes = got,
                                    InstSpeedBps = inst,
                                    AvgSpeedBps = avgFromStart,
                                    PeakSpeedBps = peakSpeed,
                                    ActiveThreads = 1,
                                    EtaSec = (knownTotal > got && avgStream > 1) ? (knownTotal - got) / avgStream : -1,
                                    ElapsedSec = totalElapsed,
                                    Contributions = [new MirrorContribSnapshot(node.Label, got)]
                                });
                                lastT = now;
                                lastGot = got;
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }

                if (!hasContentEncoding && respLength > 0 && got < respLength)
                {
                    Console.WriteLine($"\n[!] 流提前中断 ({got}/{respLength})，自动切换下一节点...");
                    continue;
                }

                File.Move(partPath, destPath, overwrite: true);
                double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.01);
                double avgEnd = got / Math.Max(taskSw.Elapsed.TotalSeconds, 0.01);
                ConsoleFmt.PrintProgressLine(
                    $"下载完成! 总大小 {ConsoleFmt.FmtSize(got)} | 耗时 {elapsed:F2}s | 平均速度 {ConsoleFmt.FmtSpeed(got / elapsed)}");
                Console.WriteLine();

                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = fileName,
                    Status = "downloading",
                    StageText = "已落盘",
                    TotalBytes = got,
                    DownloadedBytes = got,
                    InstSpeedBps = got / elapsed,
                    AvgSpeedBps = avgEnd,
                    PeakSpeedBps = Math.Max(peakSpeed, got / elapsed),
                    ActiveThreads = 0,
                    EtaSec = 0,
                    ElapsedSec = taskSw.Elapsed.TotalSeconds,
                    Contributions = [new MirrorContribSnapshot(node.Label, got)],
                    SavedPath = destPath
                });
                return true;
            }
            catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
            {
                Console.WriteLine("\n[!] 用户中断下载。");
                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = fileName,
                    Status = "cancelled",
                    StageText = "已取消下载",
                    TotalBytes = totalSize > 0 ? totalSize : got,
                    DownloadedBytes = got,
                    AvgSpeedBps = got / Math.Max(taskSw.Elapsed.TotalSeconds, 0.01),
                    ElapsedSec = taskSw.Elapsed.TotalSeconds
                });
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n[!] 节点 {node.Label} 出错 ({ex.Message})，尝试下一节点...");
            }
        }

        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
        return false;
    }

    // =========================================================================
    // Git Clone 带宽测速与自动还原官方 origin
    // =========================================================================

    public static async Task<(bool Ok, string SavedDir)> RunGitCloneAsync(
        HttpClient http,
        string owner,
        string repo,
        string outDir,
        List<string> mirrors,
        bool shallow,
        string branch,
        CancellationToken ct,
        bool restoreOrigin = true,
        Action<TransferTelemetry>? onProgress = null)
    {
        string displayName = $"{repo} (Git {(shallow ? "浅克隆" : "完整克隆")})";
        var taskSw = Stopwatch.StartNew();

        if (!IsGitAvailable())
        {
            Console.WriteLine("[错误] 本机未检测到 git 命令，无法执行克隆；请选择下载源码 ZIP（零依赖）。");
            onProgress?.Invoke(new TransferTelemetry
            {
                FileName = displayName,
                Status = "error",
                StageText = "未检测到 git",
                ErrorMessage = "本机未安装 git，请改选「仓库源码 ZIP」（零依赖）。",
                ElapsedSec = taskSw.Elapsed.TotalSeconds
            });
            return (false, "");
        }

        onProgress?.Invoke(new TransferTelemetry
        {
            FileName = displayName,
            Status = "probing",
            StageText = "正在测速筛选最快克隆节点",
            ElapsedSec = taskSw.Elapsed.TotalSeconds
        });

        var ranked = await ProbeGitMirrorsAsync(http, owner, repo, mirrors, branch, ct);
        if (ranked.Count == 0)
        {
            Console.WriteLine("[错误] 未找到可用的 Git 克隆镜像，请检查仓库地址或网络。");
            onProgress?.Invoke(new TransferTelemetry
            {
                FileName = displayName,
                Status = "error",
                StageText = "无可用克隆镜像",
                ErrorMessage = "未找到可用的 Git 克隆镜像，请检查仓库地址或网络。",
                ElapsedSec = taskSw.Elapsed.TotalSeconds
            });
            return (false, "");
        }

        Directory.CreateDirectory(outDir);
        string targetDir = Path.Combine(outDir, repo);
        if (Directory.Exists(targetDir))
            targetDir = Path.Combine(outDir, $"{repo}_{DateTime.Now:yyyyMMdd_HHmmss}");

        string officialGit = $"https://github.com/{owner}/{repo}.git";

        foreach (var (mirror, estSpeed) in ranked.Take(3))
        {
            string label = string.IsNullOrEmpty(mirror) ? "GitHub直连" : mirror.Replace("https://", "");
            string cloneUrl = MirrorPool.BuildProxyUrl(mirror, officialGit);
            string speedHint = estSpeed > 1000 ? ConsoleFmt.FmtSpeed(estSpeed) : "可用";

            Console.WriteLine($"[+] 使用节点 {label} (实测 {speedHint}) 开始{(shallow ? "浅" : "完整")}克隆...");
            onProgress?.Invoke(new TransferTelemetry
            {
                FileName = displayName,
                Status = "downloading",
                StageText = $"正在通过 {label} 克隆仓库",
                ActiveThreads = 1,
                ElapsedSec = taskSw.Elapsed.TotalSeconds,
                Contributions = [new MirrorContribSnapshot(label, 0)]
            });

            var psi = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                CreateNoWindow = onProgress is not null
            };
            psi.ArgumentList.Add("clone");
            psi.ArgumentList.Add("--progress");
            if (shallow)
            {
                psi.ArgumentList.Add("--depth");
                psi.ArgumentList.Add("1");
            }
            psi.ArgumentList.Add(cloneUrl);
            psi.ArgumentList.Add(targetDir);

            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "");
            try
            {
                await proc.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = displayName,
                    Status = "cancelled",
                    StageText = "已取消克隆",
                    ElapsedSec = taskSw.Elapsed.TotalSeconds
                });
                try { if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true); } catch { }
                return (false, "");
            }

            if (proc.ExitCode == 0)
            {
                if (restoreOrigin)
                {
                    var setOrigin = new ProcessStartInfo("git")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    setOrigin.ArgumentList.Add("-C");
                    setOrigin.ArgumentList.Add(targetDir);
                    setOrigin.ArgumentList.Add("remote");
                    setOrigin.ArgumentList.Add("set-url");
                    setOrigin.ArgumentList.Add("origin");
                    setOrigin.ArgumentList.Add(officialGit);
                    using var p2 = Process.Start(setOrigin);
                    if (p2 is not null) await p2.WaitForExitAsync(ct);
                }

                long dirBytes = 0;
                try
                {
                    dirBytes = Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories)
                        .Sum(f => new FileInfo(f).Length);
                }
                catch { }

                double totalSec = Math.Max(taskSw.Elapsed.TotalSeconds, 0.01);
                double avg = dirBytes / totalSec;
                Console.WriteLine($"[✓] 克隆完成! 耗时 {sw.Elapsed.TotalSeconds:F2}s | 保存目录: {targetDir}");
                if (restoreOrigin)
                    Console.WriteLine($"[+] 已自动将 origin 还原为官方地址: {officialGit}");

                onProgress?.Invoke(new TransferTelemetry
                {
                    FileName = displayName,
                    Status = "done",
                    StageText = restoreOrigin ? "克隆完成（已还原官方 origin）" : "克隆完成",
                    TotalBytes = dirBytes,
                    DownloadedBytes = dirBytes,
                    InstSpeedBps = avg,
                    AvgSpeedBps = avg,
                    PeakSpeedBps = avg,
                    ActiveThreads = 0,
                    EtaSec = 0,
                    ElapsedSec = totalSec,
                    Contributions = [new MirrorContribSnapshot(label, dirBytes)],
                    SavedPath = targetDir
                });
                return (true, targetDir);
            }

            Console.WriteLine($"[!] 节点 {label} 克隆失败，自动切换下一个节点...");
            try { if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true); } catch { }
        }

        onProgress?.Invoke(new TransferTelemetry
        {
            FileName = displayName,
            Status = "error",
            StageText = "克隆失败",
            ErrorMessage = "尝试 3 个镜像节点均克隆失败，请改选「仓库源码 ZIP」。",
            ElapsedSec = taskSw.Elapsed.TotalSeconds
        });
        return (false, "");
    }

    private static async Task<List<(string Mirror, double SpeedBps)>> ProbeGitMirrorsAsync(
        HttpClient http, string owner, string repo, List<string> mirrors, string branch, CancellationToken ct)
    {
        string gitTarget = $"https://github.com/{owner}/{repo}.git/info/refs?service=git-upload-pack";
        string zipTarget = $"https://github.com/{owner}/{repo}/archive/refs/heads/{branch}.zip";
        var speedCache = LoadSpeedCache();
        var candidates = mirrors
            .OrderByDescending(m => speedCache.TryGetValue(m, out double spd) ? spd : -1.0)
            .Take(8)
            .Append("")
            .ToList();

        Console.WriteLine($"[*] 正在快筛最快的 Git 克隆节点 ({candidates.Count} 个候选)...");
        var results = new ConcurrentBag<(string Mirror, double SpeedBps)>();

        using var sem = new SemaphoreSlim(4);
        var tasks = candidates.Select(async mirror =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts1.CancelAfter(TimeSpan.FromSeconds(3.0));

                var sw = Stopwatch.StartNew();
                using var req = new HttpRequestMessage(HttpMethod.Get, MirrorPool.BuildProxyUrl(mirror, gitTarget));
                req.Headers.Remove("User-Agent");
                req.Headers.TryAddWithoutValidation("User-Agent", "git/2.45.0");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts1.Token);
                if (!resp.IsSuccessStatusCode) return;

                byte[] head = new byte[128];
                await using var gs = await resp.Content.ReadAsStreamAsync(cts1.Token);
                int hn = await gs.ReadAsync(head.AsMemory(), cts1.Token);
                if (!System.Text.Encoding.ASCII.GetString(head, 0, hn).Contains("git-upload-pack"))
                    return;

                double speed = 1.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.05);

                try
                {
                    using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts2.CancelAfter(TimeSpan.FromSeconds(3.0));
                    using var zresp = await http.GetAsync(
                        MirrorPool.BuildProxyUrl(mirror, zipTarget),
                        HttpCompletionOption.ResponseHeadersRead,
                        cts2.Token);
                    if (zresp.IsSuccessStatusCode)
                    {
                        await using var zs = await zresp.Content.ReadAsStreamAsync(cts2.Token);
                        byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
                        try
                        {
                            long warm = 0;
                            var wsw = Stopwatch.StartNew();
                            while (warm < 131072 && wsw.Elapsed.TotalSeconds < 0.8)
                            {
                                int n = await zs.ReadAsync(buf.AsMemory(0, 131072), cts2.Token);
                                if (n <= 0) break;
                                warm += n;
                            }
                            long got = 0;
                            var ssw = Stopwatch.StartNew();
                            while (got < 3 * 1024 * 1024 && ssw.Elapsed.TotalSeconds < 1.2)
                            {
                                int n = await zs.ReadAsync(buf.AsMemory(0, 262144), cts2.Token);
                                if (n <= 0) break;
                                got += n;
                            }
                            if (got >= 65536)
                                speed = got / Math.Max(ssw.Elapsed.TotalSeconds, 0.05);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                }
                catch { /* 保留基础速度评分 */ }

                results.Add((mirror, speed));
            }
            catch { /* 跳过不可用节点 */ }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results.OrderByDescending(x => x.SpeedBps).ToList();
    }

    private static bool IsGitAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo("git", "--version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(3000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
