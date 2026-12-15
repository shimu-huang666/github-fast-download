using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace GitHubFastDownload;

internal static class Program
{
    private static CancellationTokenSource? _activeTaskCts;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.InputEncoding = Encoding.UTF8;
            Console.Title = ConsoleFmt.AppTitle;
        }
        catch { /* 忽略非交互终端异常 */ }

        Console.CancelKeyPress += (_, e) =>
        {
            var cts = _activeTaskCts;
            if (cts is not null && !cts.IsCancellationRequested)
            {
                e.Cancel = true;
                cts.Cancel();
            }
        };

        // 命令行参数解析（兼容双击无参启动与脚本化 CLI 调用）
        string? cliUrl = null;
        string? cliMode = null;
        string outDir = Path.Combine(AppContext.BaseDirectory, "downloads");
        bool forceRefresh = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help")
            {
                PrintHelp();
                return 0;
            }
            if (a is "-o" or "--out" && i + 1 < args.Length)
            {
                outDir = Path.GetFullPath(args[++i]);
            }
            else if (a == "--mode" && i + 1 < args.Length)
            {
                cliMode = args[++i].ToLowerInvariant();
            }
            else if (a == "--refresh")
            {
                forceRefresh = true;
            }
            else if (!a.StartsWith('-') && cliUrl is null)
            {
                cliUrl = a;
            }
        }

        using var http = DownloadEngine.CreateHttpClient();
        var mirrors = await MirrorPool.LoadAsync(http, forceRefresh);

        if (!string.IsNullOrWhiteSpace(cliUrl))
        {
            PrintBanner(outDir, mirrors.Count);
            using var cts = new CancellationTokenSource();
            _activeTaskCts = cts;
            await HandleUrlAsync(http, cliUrl, outDir, mirrors, cliMode, cts.Token);
            _activeTaskCts = null;
            return 0;
        }

        // 双击交互模式：粘贴链接即可循环下载
        PrintBanner(outDir, mirrors.Count);
        while (true)
        {
            Console.Write("\n请粘贴 GitHub 链接 (直接回车或输入 q 退出): ");
            string? raw = Console.ReadLine();
            if (raw is null) break;

            raw = raw.Trim();
            if (string.IsNullOrEmpty(raw) ||
                raw.Equals("q", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (raw.Equals("open", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(outDir);
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", outDir) { UseShellExecute = true });
                }
                catch { }
                Console.WriteLine($"[+] 已打开目录: {outDir}");
                continue;
            }

            if (raw.Equals("refresh", StringComparison.OrdinalIgnoreCase))
            {
                mirrors = await MirrorPool.LoadAsync(http, forceRefresh: true);
                Console.WriteLine($"[+] 节点池已刷新，当前共 {mirrors.Count} 个节点。");
                continue;
            }

            if (raw.StartsWith("dir ", StringComparison.OrdinalIgnoreCase))
            {
                string np = raw[4..].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(np))
                {
                    outDir = Path.GetFullPath(np);
                    Console.WriteLine($"[+] 保存目录已切换为: {outDir}");
                }
                continue;
            }

            using var cts = new CancellationTokenSource();
            _activeTaskCts = cts;
            try
            {
                await HandleUrlAsync(http, raw, outDir, mirrors, null, cts.Token);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("\n[!] 当前任务已取消。");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n[错误] {ex.Message}");
            }
            finally
            {
                _activeTaskCts = null;
            }
        }

        return 0;
    }

    private static async Task HandleUrlAsync(
        HttpClient http,
        string rawInput,
        string outDir,
        List<string> mirrors,
        string? cliMode,
        CancellationToken ct)
    {
        var info = GitHubUrlParser.Parse(rawInput);
        if (info.Kind == UrlKind.Empty) return;
        if (info.Kind == UrlKind.Invalid)
        {
            Console.WriteLine($"[错误] 无法识别的链接: {rawInput}");
            return;
        }

        // 1) 直链文件
        if (info.Kind == UrlKind.DirectFile)
        {
            string fname = info.FileName ?? "download.bin";
            Console.WriteLine($"\n[+] 识别为文件直链: {info.Url}");
            await DownloadEngine.DownloadFileSmartAsync(
                http, info.Url, Path.Combine(outDir, fname), mirrors, info.IsGitHub, null, ct);
            return;
        }

        string owner = info.Owner!;
        string repo = info.Repo!;

        // 2) Release 页面
        if (info.Kind == UrlKind.ReleasePage)
        {
            Console.WriteLine($"\n[*] 正在获取 {owner}/{repo} 的 Release 信息...");
            var rel = await MirrorPool.FetchReleaseAsync(http, owner, repo, info.Tag);
            if (rel is null)
            {
                Console.WriteLine("[!] 未找到可用 Release。");
                return;
            }
            await HandleReleaseDownloadAsync(http, rel, outDir, mirrors, cliMode == "release", ct);
            return;
        }

        // 3) 仓库主页或 .git 链接
        Console.WriteLine($"\n[*] 正在获取仓库信息: {owner}/{repo} ...");
        var repoMetaTask = MirrorPool.FetchRepoInfoAsync(http, owner, repo);
        var relTask = MirrorPool.FetchReleaseAsync(http, owner, repo);
        await Task.WhenAll(repoMetaTask, relTask);

        var repoMeta = repoMetaTask.Result;
        var latestRel = relTask.Result;
        string defaultBranch = info.Branch ?? repoMeta?.DefaultBranch ?? "main";
        long repoSizeKb = repoMeta?.SizeKb ?? 0;
        string desc = repoMeta?.Description ?? "";
        var primaryAsset = latestRel is not null ? MirrorPool.PickPrimaryAsset(latestRel.Assets) : null;

        string sizeHint = repoSizeKb > 0 ? $", 仓库约 {ConsoleFmt.FmtSize(repoSizeKb * 1024.0)}" : "";
        Console.WriteLine($"[+] 仓库: {owner}/{repo} (分支: {defaultBranch}{sizeHint})");
        if (!string.IsNullOrEmpty(desc))
            Console.WriteLine($"[+] 简介: {desc}");

        // CLI 非交互模式
        if (!string.IsNullOrEmpty(cliMode))
        {
            if (cliMode == "release" && latestRel is not null)
            {
                await HandleReleaseDownloadAsync(http, latestRel, outDir, mirrors, autoPrimary: true, ct);
            }
            else if (cliMode == "zip")
            {
                string zipUrl = $"https://github.com/{owner}/{repo}/archive/refs/heads/{defaultBranch}.zip";
                await DownloadEngine.DownloadFileSmartAsync(
                    http, zipUrl, Path.Combine(outDir, $"{repo}-{defaultBranch}.zip"), mirrors, true, null, ct);
            }
            else if (cliMode == "clone")
            {
                await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: true, defaultBranch, ct);
            }
            else if (cliMode == "clone-full")
            {
                await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: false, defaultBranch, ct);
            }
            else
            {
                Console.WriteLine($"[错误] 未知模式或该仓库无 Release: {cliMode}");
            }
            return;
        }

        // 显式 .git 链接优先克隆菜单
        if (info.ExplicitGit)
        {
            Console.WriteLine("\n请选择操作 (直接回车默认 [1]):");
            Console.WriteLine("  [1] Git 浅克隆 (--depth 1，体积最小速度最快)");
            Console.WriteLine("  [2] Git 完整克隆 (含完整提交历史)");
            Console.WriteLine($"  [3] 下载源码 ZIP ({defaultBranch}.zip)");
            Console.Write("选择 [1-3]: ");
            string choice = (Console.ReadLine() ?? "").Trim();
            if (string.IsNullOrEmpty(choice)) choice = "1";

            if (choice == "1")
                await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: true, defaultBranch, ct);
            else if (choice == "2")
                await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: false, defaultBranch, ct);
            else if (choice == "3")
            {
                string zipUrl = $"https://github.com/{owner}/{repo}/archive/refs/heads/{defaultBranch}.zip";
                await DownloadEngine.DownloadFileSmartAsync(
                    http, zipUrl, Path.Combine(outDir, $"{repo}-{defaultBranch}.zip"), mirrors, true, null, ct);
            }
            return;
        }

        // 仓库主页智能菜单
        if (primaryAsset is not null && latestRel is not null)
        {
            Console.WriteLine($"[+] 检测到最新 Release: {latestRel.TagName} (共 {latestRel.Assets.Count} 个附件)");
            Console.WriteLine("\n请选择下载方式 (直接回车默认选 [1]):");
            Console.WriteLine($"  [1] 极速下载最新安装包: {primaryAsset.Name} ({ConsoleFmt.FmtSize(primaryAsset.Size)}) [多节点并发]");
            Console.WriteLine($"  [2] 查看/自选 Release 附件 (共 {latestRel.Assets.Count} 个)");
            Console.WriteLine($"  [3] 下载仓库源码 ZIP ({repo}-{defaultBranch}.zip)");
            Console.WriteLine("  [4] Git 浅克隆 (git clone --depth 1)");
            Console.WriteLine("  [5] Git 完整克隆 (git clone)");
            Console.Write("选择 [1-5]: ");
            string choice = (Console.ReadLine() ?? "").Trim();
            if (string.IsNullOrEmpty(choice)) choice = "1";

            switch (choice)
            {
                case "1":
                    await HandleReleaseDownloadAsync(http, latestRel, outDir, mirrors, autoPrimary: true, ct);
                    break;
                case "2":
                    await HandleReleaseDownloadAsync(http, latestRel, outDir, mirrors, autoPrimary: false, ct);
                    break;
                case "3":
                    string zipUrl = $"https://github.com/{owner}/{repo}/archive/refs/heads/{defaultBranch}.zip";
                    await DownloadEngine.DownloadFileSmartAsync(
                        http, zipUrl, Path.Combine(outDir, $"{repo}-{defaultBranch}.zip"), mirrors, true, null, ct);
                    break;
                case "4":
                    await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: true, defaultBranch, ct);
                    break;
                case "5":
                    await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: false, defaultBranch, ct);
                    break;
                default:
                    Console.WriteLine("[!] 无效选项。");
                    break;
            }
        }
        else
        {
            Console.WriteLine("\n请选择下载方式 (直接回车默认选 [1]):");
            Console.WriteLine($"  [1] 下载仓库源码 ZIP ({repo}-{defaultBranch}.zip)");
            Console.WriteLine("  [2] Git 浅克隆 (git clone --depth 1)");
            Console.WriteLine("  [3] Git 完整克隆 (git clone)");
            Console.Write("选择 [1-3]: ");
            string choice = (Console.ReadLine() ?? "").Trim();
            if (string.IsNullOrEmpty(choice)) choice = "1";

            switch (choice)
            {
                case "1":
                    string zipUrl = $"https://github.com/{owner}/{repo}/archive/refs/heads/{defaultBranch}.zip";
                    await DownloadEngine.DownloadFileSmartAsync(
                        http, zipUrl, Path.Combine(outDir, $"{repo}-{defaultBranch}.zip"), mirrors, true, null, ct);
                    break;
                case "2":
                    await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: true, defaultBranch, ct);
                    break;
                case "3":
                    await DownloadEngine.RunGitCloneAsync(http, owner, repo, outDir, mirrors, shallow: false, defaultBranch, ct);
                    break;
                default:
                    Console.WriteLine("[!] 无效选项。");
                    break;
            }
        }
    }

    private static async Task HandleReleaseDownloadAsync(
        HttpClient http,
        ReleaseInfo rel,
        string outDir,
        List<string> mirrors,
        bool autoPrimary,
        CancellationToken ct)
    {
        if (rel.Assets.Count == 0)
        {
            Console.WriteLine($"[!] Release ({rel.TagName}) 没有可下载附件，可改选下载源码 ZIP。");
            return;
        }

        var shaMap = await MirrorPool.FetchReleaseSha256MapAsync(http, rel.Assets, mirrors);

        if (autoPrimary)
        {
            var primary = MirrorPool.PickPrimaryAsset(rel.Assets);
            if (primary is null) return;
            string fname = ConsoleFmt.SanitizeFileName(primary.Name);
            shaMap.TryGetValue(fname, out string? expectedSha);
            await DownloadEngine.DownloadFileSmartAsync(
                http, primary.DownloadUrl, Path.Combine(outDir, fname), mirrors, true, expectedSha, ct);
            return;
        }

        Console.WriteLine($"\nRelease [{rel.TagName}] 附件列表:");
        for (int i = 0; i < rel.Assets.Count; i++)
            Console.WriteLine($"  [{i + 1}] {rel.Assets[i].Name}  ({ConsoleFmt.FmtSize(rel.Assets[i].Size)})");
        Console.WriteLine("  [A] 下载全部附件");
        Console.Write("请输入序号（可逗号分隔，如 1,2，直接回车下载主文件）: ");

        string choice = (Console.ReadLine() ?? "").Trim();
        var selected = new List<ReleaseAsset>();
        if (string.IsNullOrEmpty(choice))
        {
            var p = MirrorPool.PickPrimaryAsset(rel.Assets);
            if (p is not null) selected.Add(p);
        }
        else if (choice.Equals("a", StringComparison.OrdinalIgnoreCase))
        {
            selected.AddRange(rel.Assets);
        }
        else
        {
            foreach (string token in Regex.Split(choice, @"[,，\s]+"))
            {
                if (int.TryParse(token, out int idx) && idx >= 1 && idx <= rel.Assets.Count)
                    selected.Add(rel.Assets[idx - 1]);
            }
        }

        foreach (var asset in selected)
        {
            string fname = ConsoleFmt.SanitizeFileName(asset.Name);
            shaMap.TryGetValue(fname, out string? expectedSha);
            Console.WriteLine($"\n--- 开始下载: {fname} ---");
            await DownloadEngine.DownloadFileSmartAsync(
                http, asset.DownloadUrl, Path.Combine(outDir, fname), mirrors, true, expectedSha, ct);
        }
    }

    private static void PrintBanner(string outDir, int mirrorCount)
    {
        Console.WriteLine(new string('=', 68));
        Console.WriteLine($"  {ConsoleFmt.AppTitle} (原生独立 .exe)");
        Console.WriteLine("  支持: 仓库主页 / Release安装包 / 源码ZIP / Raw文件 / git clone");
        Console.WriteLine($"  节点池: {mirrorCount} 个加速镜像 (来源参考 MirrorHub: github.com/mihsian77/MirrorHub)");
        Console.WriteLine($"  保存目录: {outDir}");
        Console.WriteLine("  命令: 直接粘贴 GitHub 链接 | open 打开目录 | dir <路径> 改目录 | refresh 刷新节点 | q 退出");
        Console.WriteLine("  安全提示: 公共镜像仅用于公开仓库/文件下载，请勿用于私有仓库或含 Token 链接");
        Console.WriteLine(new string('=', 68));
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"{ConsoleFmt.AppTitle}");
        Console.WriteLine("用法: GitHub-Fast-Download.exe [GitHub链接] [-o 保存目录] [--mode release|zip|clone|clone-full] [--refresh]");
        Console.WriteLine("不带参数直接双击运行即可进入交互粘贴模式。");
    }
}
