using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace GitHubFastDownload;

internal sealed class DownloadEngine
{
    private const int ChunkPending = 0;
    private const int ChunkInFlight = 1;
    private const int ChunkDone = 2;

    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxConnectionsPerServer = 16,
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            UseCookies = false
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            // 按单次请求使用独立 CancellationToken 控制超时，避免大文件传输被全局 Timeout 截断
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ConsoleFmt.UserAgent);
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
    // 两阶段精准测速（阶段 1 并发探活 + 阶段 2 低并发稳态吞吐测速）
    // =========================================================================

    public static async Task<(List<MirrorProbeResult> Nodes, long TotalSize, bool RangeOk)>
        ProbeMirrorsAsync(
            HttpClient http,
            string targetUrl,
            List<string> mirrors,
            bool useMirrors,
            CancellationToken ct)
    {
        List<string> candidates = useMirrors
            ? mirrors.Take(22).Append("").ToList()
            : [""];

        Console.WriteLine($"[*] 阶段 1/2: 正在对 {candidates.Count} 个节点快速探活...");

        var alive = new ConcurrentBag<MirrorProbeResult>();
        using (var sem = new SemaphoreSlim(Math.Min(16, candidates.Count)))
        {
            var tasks = candidates.Select(async mirror =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var res = await QuickAliveOneAsync(http, mirror, targetUrl, ct);
                    if (res is not null) alive.Add(res);
                }
                finally
                {
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        var aliveList = alive.OrderBy(x => x.TtfbSec).ToList();
        if (aliveList.Count == 0)
            return ([], -1, false);

        long totalSize = MajoritySize(aliveList);
        if (totalSize > 0 && totalSize < 2 * 1024 * 1024)
        {
            bool smallRange = aliveList.Any(x => x.RangeOk);
            return (aliveList, totalSize, smallRange);
        }

        // 阶段 2: 取延迟最低的前 10 个节点做 4 路稳态测速（跳过 256 KB TCP 慢启动预热）
        var topAlive = aliveList.Take(10).ToList();
        if (useMirrors && !topAlive.Any(x => string.IsNullOrEmpty(x.Mirror)))
        {
            var direct = aliveList.FirstOrDefault(x => string.IsNullOrEmpty(x.Mirror));
            if (direct is not null) topAlive.Add(direct);
        }

        Console.WriteLine($"[*] 阶段 2/2: 正在对 {topAlive.Count} 个低延迟节点做稳态测速（约 3 秒）...");
        using (var sem = new SemaphoreSlim(Math.Min(4, topAlive.Count)))
        {
            var tasks = topAlive.Select(async item =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    await SteadyProbeOneAsync(http, item, targetUrl, ct);
                }
                finally
                {
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        var measured = topAlive.OrderByDescending(x => x.SpeedBps).ToList();
        totalSize = MajoritySize(measured);
        bool rangeOk = measured.Any(x => x.RangeOk) && totalSize > 0;
        return (measured, totalSize, rangeOk);
    }

    private static async Task<MirrorProbeResult?> QuickAliveOneAsync(
        HttpClient http, string mirror, string targetUrl, CancellationToken outerCt)
    {
        string url = MirrorPool.BuildProxyUrl(mirror, targetUrl);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(TimeSpan.FromSeconds(3.5));

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 65535);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

            if ((resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent) ||
                IsHtmlContent(resp))
                return null;

            var (totalSize, rangeOk) = ParseTotalSize(resp);
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
            long got = 0;
            try
            {
                while (got < 65536 && sw.Elapsed.TotalSeconds < 2.5)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, 65536), cts.Token);
                    if (n <= 0) break;
                    got += n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            if (got < 1024 && (totalSize < 0 || totalSize >= 1024))
                return null;

            double ttfb = Math.Max(sw.Elapsed.TotalSeconds, 0.01);
            return new MirrorProbeResult
            {
                Mirror = mirror,
                Label = string.IsNullOrEmpty(mirror) ? "GitHub直连" : mirror.Replace("https://", ""),
                TtfbSec = ttfb,
                SpeedBps = got / ttfb,
                TotalSize = totalSize,
                RangeOk = rangeOk
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task SteadyProbeOneAsync(
        HttpClient http, MirrorProbeResult item, string targetUrl, CancellationToken outerCt)
    {
        string url = MirrorPool.BuildProxyUrl(item.Mirror, targetUrl);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(TimeSpan.FromSeconds(4.5));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (item.RangeOk)
                req.Headers.Range = new RangeHeaderValue(0, 8 * 1024 * 1024 - 1);

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent) ||
                IsHtmlContent(resp))
                return;

            var (sz, rOk) = ParseTotalSize(resp);
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);

            byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
            try
            {
                // 预热前 256 KB，等待 TCP 拥塞窗口打开
                long warm = 0;
                var warmSw = Stopwatch.StartNew();
                while (warm < 262144 && warmSw.Elapsed.TotalSeconds < 1.2)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, 131072), cts.Token);
                    if (n <= 0) break;
                    warm += n;
                }

                // 测量后续稳态速度（最多 6 MB 或 1.6 秒）
                long got = 0;
                var steadySw = Stopwatch.StartNew();
                while (got < 6 * 1024 * 1024 && steadySw.Elapsed.TotalSeconds < 1.6)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, 262144), cts.Token);
                    if (n <= 0) break;
                    got += n;
                }

                double dt = Math.Max(steadySw.Elapsed.TotalSeconds, 0.01);
                if (got >= 65536)
                    item.SpeedBps = got / dt;
                if (sz > 0)
                    item.TotalSize = sz;
                item.RangeOk = rOk;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        catch { /* 保留阶段 1 的测速值 */ }
    }

    private static long MajoritySize(List<MirrorProbeResult> nodes)
    {
        var sizes = nodes.Where(n => n.TotalSize > 0).Select(n => n.TotalSize).ToList();
        if (sizes.Count == 0) return -1;
        return sizes.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
    }

    // =========================================================================
    // 核心多节点大分块并发下载器（HTTP/2 + Keep-Alive + 动态窃取 + 尾部对冲）
    // =========================================================================

    public static async Task<bool> DownloadFileSmartAsync(
        HttpClient http,
        string targetUrl,
        string destPath,
        List<string> mirrors,
        bool useMirrors,
        string? expectedSha256,
        CancellationToken ct)
    {
        var (healthy, totalSize, rangeOk) = await ProbeMirrorsAsync(
            http, targetUrl, mirrors, useMirrors, ct);

        if (healthy.Count == 0)
        {
            Console.WriteLine("[错误] 所有节点及直连均无法访问该文件，请检查链接是否有效或是否为私有仓库。");
            return false;
        }

        // 仅当支持 Range 的领跑节点速度不弱于最快流式节点的 45% 时才启用分块并发
        var rangeNodes = healthy.Where(n => n.RangeOk).ToList();
        bool useMulti = rangeOk &&
                        totalSize >= 2 * 1024 * 1024 &&
                        rangeNodes.Count > 0 &&
                        rangeNodes[0].SpeedBps >= healthy[0].SpeedBps * 0.45;

        bool ok;
        if (useMulti)
        {
            ok = await DownloadMultiMirrorAsync(http, targetUrl, destPath, rangeNodes, totalSize, ct);
            if (!ok && !ct.IsCancellationRequested)
            {
                Console.WriteLine("[*] 正在回退至最快节点流式下载...");
                ok = await DownloadStreamAsync(http, targetUrl, destPath, healthy, totalSize, ct);
            }
        }
        else
        {
            ok = await DownloadStreamAsync(http, targetUrl, destPath, healthy, totalSize, ct);
        }

        if (!ok) return false;

        Console.WriteLine($"[✓] 已保存至: {destPath}");

        if (!string.IsNullOrEmpty(expectedSha256))
        {
            Console.WriteLine("[*] 正在进行 SHA256 完整性校验...");
            string actual = await ComputeSha256Async(destPath, ct);
            if (actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"[✓] SHA256 校验通过: {actual[..16]}...");
            }
            else
            {
                Console.WriteLine($"[!] 警告: SHA256 不一致!\n    期望: {expectedSha256}\n    实际: {actual}");
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> DownloadMultiMirrorAsync(
        HttpClient http,
        string targetUrl,
        string destPath,
        List<MirrorProbeResult> rangeNodes,
        long totalSize,
        CancellationToken outerCt)
    {
        // 严格筛选高速梯队，防止慢速节点拖慢高速领跑节点
        double topSpeed = rangeNodes[0].SpeedBps;
        double minRatio = topSpeed >= 3 * 1024 * 1024 ? 0.25 : 0.18;
        int maxMirrors = topSpeed >= 3 * 1024 * 1024 ? 6 : 10;

        var selected = rangeNodes
            .Take(maxMirrors)
            .Where(n => n.SpeedBps >= Math.Max(topSpeed * minRatio, 300 * 1024))
            .ToList();
        if (selected.Count == 0)
            selected = rangeNodes.Take(3).ToList();

        // 大分块策略：减少代理 TTFB 往返次数，跑满 TCP 拥塞窗口
        long chunkSize = totalSize switch
        {
            >= 100L * 1024 * 1024 => 12L * 1024 * 1024,
            >= 32L * 1024 * 1024 => 6L * 1024 * 1024,
            >= 8L * 1024 * 1024 => 3L * 1024 * 1024,
            _ => 1L * 1024 * 1024
        };

        var chunks = new List<(long Start, long End)>();
        for (long off = 0; off < totalSize;)
        {
            long end = Math.Min(off + chunkSize - 1, totalSize - 1);
            chunks.Add((off, end));
            off = end + 1;
        }
        int nChunks = chunks.Count;

        // 精简并发工作协程，兼顾多节点聚合与零握手拥塞
        var workerSpecs = new List<(MirrorProbeResult Node, bool IsFast)>();
        if (selected.Count == 1)
        {
            int conns = topSpeed >= 4 * 1024 * 1024 ? 4 : 6;
            for (int c = 0; c < Math.Min(conns, nChunks); c++)
                workerSpecs.Add((selected[0], true));
        }
        else
        {
            int maxWorkers = topSpeed >= 3 * 1024 * 1024 ? 10 : 14;
            for (int i = 0; i < selected.Count; i++)
            {
                int conns = i < 4 ? 2 : 1;
                for (int c = 0; c < conns; c++)
                    workerSpecs.Add((selected[i], i < 3));
            }
            if (workerSpecs.Count > Math.Min(maxWorkers, nChunks))
                workerSpecs = workerSpecs.Take(Math.Min(maxWorkers, nChunks)).ToList();
        }

        string topSummary = string.Join(", ",
            selected.Take(4).Select(n => $"{n.Label}({ConsoleFmt.FmtSpeed(n.SpeedBps)})"));
        Console.WriteLine($"[+] 文件大小: {ConsoleFmt.FmtSize(totalSize)} | 分块: {nChunks} x {ConsoleFmt.FmtSize(chunkSize)}");
        Console.WriteLine($"[+] 启用 {selected.Count} 个镜像共 {workerSpecs.Count} 并发连接 | 领跑节点: {topSummary}");

        string? parentDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        string partPath = destPath + ".part";
        using SafeFileHandle fileHandle = File.OpenHandle(
            partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.RandomAccess, totalSize);
        RandomAccess.SetLength(fileHandle, totalSize);

        int[] state = new int[nChunks];
        double[] inFlightSince = new double[nChunks];
        var stateLock = new object();
        int doneChunks = 0;
        long writtenBytes = 0;
        long netBytes = 0;
        int activeWorkers = 0;
        var contrib = new ConcurrentDictionary<string, long>();
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);

        var sw = Stopwatch.StartNew();

        int PickChunk(bool allowHedge)
        {
            double now = sw.Elapsed.TotalSeconds;
            lock (stateLock)
            {
                for (int i = 0; i < nChunks; i++)
                {
                    if (state[i] == ChunkPending)
                    {
                        state[i] = ChunkInFlight;
                        inFlightSince[i] = now;
                        return i;
                    }
                }
                // 尾部对冲：没有未开始分块时，让高速节点抢跑超过 2.5 秒未完成的分块
                if (allowHedge)
                {
                    int oldestIdx = -1;
                    double oldestAge = 2.5;
                    for (int i = 0; i < nChunks; i++)
                    {
                        if (state[i] == ChunkInFlight)
                        {
                            double age = now - inFlightSince[i];
                            if (age > oldestAge)
                            {
                                oldestAge = age;
                                oldestIdx = i;
                            }
                        }
                    }
                    if (oldestIdx >= 0)
                    {
                        inFlightSince[oldestIdx] = now;
                        return oldestIdx;
                    }
                }
            }
            return -1;
        }

        async Task RunWorkerAsync(MirrorProbeResult node, bool isFast)
        {
            string url = MirrorPool.BuildProxyUrl(node.Mirror, targetUrl);
            int consecutiveFails = 0;
            Interlocked.Increment(ref activeWorkers);
            try
            {
                while (!localCts.IsCancellationRequested)
                {
                    if (Volatile.Read(ref doneChunks) >= nChunks)
                        return;

                    int idx = PickChunk(isFast);
                    if (idx < 0)
                    {
                        await Task.Delay(80, localCts.Token);
                        continue;
                    }

                    var (start, end) = chunks[idx];
                    int expectedLen = (int)(end - start + 1);
                    byte[]? chunkBuf = ArrayPool<byte>.Shared.Rent(expectedLen);
                    try
                    {
                        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(localCts.Token);
                        reqCts.CancelAfter(TimeSpan.FromSeconds(25));

                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Range = new RangeHeaderValue(start, end);
                        using var resp = await http.SendAsync(
                            req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

                        if (resp.StatusCode != HttpStatusCode.PartialContent || IsHtmlContent(resp))
                            throw new HttpRequestException($"异常响应 HTTP {(int)resp.StatusCode}");

                        await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                        int got = 0;
                        bool abortedByHedge = false;
                        while (got < expectedLen)
                        {
                            if (localCts.IsCancellationRequested || Volatile.Read(ref state[idx]) == ChunkDone)
                            {
                                abortedByHedge = true;
                                break;
                            }
                            int toRead = Math.Min(262144, expectedLen - got);
                            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token);
                            readCts.CancelAfter(TimeSpan.FromSeconds(8));
                            int n = await stream.ReadAsync(chunkBuf.AsMemory(got, toRead), readCts.Token);
                            if (n <= 0) break;
                            got += n;
                            Interlocked.Add(ref netBytes, n);
                        }

                        if (abortedByHedge)
                            continue;

                        if (got != expectedLen)
                            throw new IOException($"分块不完整 {got}/{expectedLen}");

                        // 原子抢占写入权：仅首次完成的分块落盘，彻底杜绝尾部对冲竞争写脏数据
                        bool won = false;
                        lock (stateLock)
                        {
                            if (state[idx] != ChunkDone)
                            {
                                state[idx] = ChunkDone;
                                won = true;
                            }
                        }

                        if (won && !localCts.IsCancellationRequested)
                        {
                            RandomAccess.Write(fileHandle, chunkBuf.AsSpan(0, expectedLen), start);
                            Interlocked.Add(ref writtenBytes, expectedLen);
                            contrib.AddOrUpdate(node.Label, expectedLen, (_, prev) => prev + expectedLen);
                            if (Interlocked.Increment(ref doneChunks) >= nChunks)
                                localCts.Cancel();
                        }

                        consecutiveFails = 0;
                    }
                    catch (OperationCanceledException) when (localCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch
                    {
                        lock (stateLock)
                        {
                            if (state[idx] == ChunkInFlight)
                                state[idx] = ChunkPending;
                        }
                        consecutiveFails++;
                        if (consecutiveFails >= 3)
                            return;
                        try { await Task.Delay(200, localCts.Token); } catch { return; }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(chunkBuf);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeWorkers);
            }
        }

        // 启动所有并发协程 + 进度刷新协程
        var workerTasks = workerSpecs.Select(spec => RunWorkerAsync(spec.Node, spec.IsFast)).ToArray();
        var allWorkersTask = Task.WhenAll(workerTasks);

        double lastT = 0;
        long lastNet = 0;
        while (!allWorkersTask.IsCompleted)
        {
            await Task.WhenAny(allWorkersTask, Task.Delay(350));
            double now = sw.Elapsed.TotalSeconds;
            long doneB = Interlocked.Read(ref writtenBytes);
            long curNet = Interlocked.Read(ref netBytes);
            int alive = Volatile.Read(ref activeWorkers);
            bool finished = Volatile.Read(ref doneChunks) >= nChunks;

            double dtStep = Math.Max(now - lastT, 0.01);
            double instSpeed = Math.Max(curNet - lastNet, 0) / dtStep;
            long shownB = finished ? totalSize : Math.Max(doneB, Math.Min(curNet, totalSize - 1));
            double avgSpeed = shownB / Math.Max(now, 0.01);
            double pct = (double)shownB / totalSize * 100.0;
            double eta = avgSpeed > 1 ? (totalSize - shownB) / avgSpeed : -1;

            const int barLen = 18;
            int filled = (int)(barLen * shownB / totalSize);
            string bar = new string('█', filled) + new string('░', barLen - filled);
            ConsoleFmt.PrintProgressLine(
                $"[{bar}] {pct,5:F1}% | {ConsoleFmt.FmtSize(shownB)}/{ConsoleFmt.FmtSize(totalSize)} | " +
                $"{ConsoleFmt.FmtSpeed(instSpeed)} (均{ConsoleFmt.FmtSpeed(avgSpeed)}) | {alive,2}T | {ConsoleFmt.FmtEta(eta)}");

            lastT = now;
            lastNet = curNet;
            if (finished) break;
        }

        try { await allWorkersTask; } catch { /* 忽略取消异常 */ }
        fileHandle.Dispose();

        double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.01);
        bool allDone = Volatile.Read(ref doneChunks) == nChunks &&
                       File.Exists(partPath) &&
                       new FileInfo(partPath).Length == totalSize;

        if (!allDone)
        {
            Console.WriteLine(outerCt.IsCancellationRequested
                ? "\n[!] 用户中断下载。"
                : $"\n[!] 多节点分块未完全完成 ({Volatile.Read(ref doneChunks)}/{nChunks})。");
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            return false;
        }

        File.Move(partPath, destPath, overwrite: true);

        double finalAvg = totalSize / elapsed;
        ConsoleFmt.PrintProgressLine(
            $"[{new string('█', 18)}] 100.0% | {ConsoleFmt.FmtSize(totalSize)}/{ConsoleFmt.FmtSize(totalSize)} | " +
            $"耗时 {elapsed:F2}s | 平均速度 {ConsoleFmt.FmtSpeed(finalAvg)}");
        Console.WriteLine();

        var topContrib = contrib
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .Select(kv => $"{kv.Key}({ConsoleFmt.FmtSize(kv.Value)})")
            .ToList();
        if (topContrib.Count > 0)
            Console.WriteLine($"[+] 主要加速节点贡献: {string.Join(", ", topContrib)}");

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
        CancellationToken outerCt)
    {
        string? parentDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        string partPath = destPath + ".part";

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

                long knownTotal = resp.Content.Headers.ContentLength ?? totalSize;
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
                            if (now - lastT >= 0.35)
                            {
                                double inst = (got - lastGot) / Math.Max(now - lastT, 0.01);
                                double avg = got / Math.Max(now, 0.01);
                                if (knownTotal > 0)
                                {
                                    double pct = (double)got / knownTotal * 100.0;
                                    ConsoleFmt.PrintProgressLine(
                                        $"已下载 {pct,5:F1}% | {ConsoleFmt.FmtSize(got)}/{ConsoleFmt.FmtSize(knownTotal)} | " +
                                        $"{ConsoleFmt.FmtSpeed(inst)} (均{ConsoleFmt.FmtSpeed(avg)})");
                                }
                                else
                                {
                                    ConsoleFmt.PrintProgressLine(
                                        $"已下载 {ConsoleFmt.FmtSize(got)} | {ConsoleFmt.FmtSpeed(inst)} (均{ConsoleFmt.FmtSpeed(avg)})");
                                }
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

                if (knownTotal > 0 && got != knownTotal)
                {
                    Console.WriteLine($"\n[!] 流提前中断 ({got}/{knownTotal})，自动切换下一节点...");
                    continue;
                }

                File.Move(partPath, destPath, overwrite: true);
                double elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.01);
                ConsoleFmt.PrintProgressLine(
                    $"下载完成! 总大小 {ConsoleFmt.FmtSize(got)} | 耗时 {elapsed:F2}s | 平均速度 {ConsoleFmt.FmtSpeed(got / elapsed)}");
                Console.WriteLine();
                return true;
            }
            catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
            {
                Console.WriteLine("\n[!] 用户中断下载。");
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

    public static async Task<bool> RunGitCloneAsync(
        HttpClient http,
        string owner,
        string repo,
        string outDir,
        List<string> mirrors,
        bool shallow,
        string branch,
        CancellationToken ct)
    {
        if (!IsGitAvailable())
        {
            Console.WriteLine("[错误] 本机未检测到 git 命令，无法执行克隆；请选择下载源码 ZIP（零依赖）。");
            return false;
        }

        var ranked = await ProbeGitMirrorsAsync(http, owner, repo, mirrors, branch, ct);
        if (ranked.Count == 0)
        {
            Console.WriteLine("[错误] 未找到可用的 Git 克隆镜像，请检查仓库地址或网络。");
            return false;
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

            var psi = new ProcessStartInfo("git") { UseShellExecute = false };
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
            if (proc is null) return false;
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode == 0)
            {
                // 还原官方 origin，避免后续 pull/push 误走公共镜像
                var setOrigin = new ProcessStartInfo("git")
                {
                    UseShellExecute = false,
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

                Console.WriteLine($"[✓] 克隆完成! 耗时 {sw.Elapsed.TotalSeconds:F2}s | 保存目录: {targetDir}");
                Console.WriteLine($"[+] 已自动将 origin 还原为官方地址: {officialGit}");
                return true;
            }

            Console.WriteLine($"[!] 节点 {label} 克隆失败，自动切换下一个节点...");
            try { if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true); } catch { }
        }

        return false;
    }

    private static async Task<List<(string Mirror, double SpeedBps)>> ProbeGitMirrorsAsync(
        HttpClient http, string owner, string repo, List<string> mirrors, string branch, CancellationToken ct)
    {
        string gitTarget = $"https://github.com/{owner}/{repo}.git/info/refs?service=git-upload-pack";
        string zipTarget = $"https://github.com/{owner}/{repo}/archive/refs/heads/{branch}.zip";
        var candidates = mirrors.Take(14).Append("").ToList();

        Console.WriteLine($"[*] 正在测速筛选最快的 Git 克隆节点 ({candidates.Count} 个候选)...");
        var results = new ConcurrentBag<(string Mirror, double SpeedBps)>();

        using var sem = new SemaphoreSlim(4);
        var tasks = candidates.Select(async mirror =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts1.CancelAfter(TimeSpan.FromSeconds(3.5));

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

                // 再做 1.5s 稳态下行测速，选出高带宽克隆节点
                try
                {
                    using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts2.CancelAfter(TimeSpan.FromSeconds(3.5));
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
                            while (warm < 262144 && wsw.Elapsed.TotalSeconds < 1.0)
                            {
                                int n = await zs.ReadAsync(buf.AsMemory(0, 131072), cts2.Token);
                                if (n <= 0) break;
                                warm += n;
                            }
                            long got = 0;
                            var ssw = Stopwatch.StartNew();
                            while (got < 4 * 1024 * 1024 && ssw.Elapsed.TotalSeconds < 1.5)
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
