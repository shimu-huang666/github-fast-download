using System.Text.RegularExpressions;

namespace GitHubFastDownload;

internal enum UrlKind
{
    Empty,
    Invalid,
    Repo,
    ReleasePage,
    DirectFile
}

internal sealed record ParsedUrl(
    UrlKind Kind,
    string Url,
    string? Owner = null,
    string? Repo = null,
    string? Branch = null,
    string? Tag = null,
    string? FileName = null,
    bool ExplicitGit = false,
    bool IsGitHub = true
);

internal sealed record ReleaseAsset(string Name, long Size, string DownloadUrl);

internal sealed record ReleaseInfo(string TagName, string Name, List<ReleaseAsset> Assets);

internal sealed record RepoInfo(string DefaultBranch, long SizeKb, string Description);

internal sealed class MirrorProbeResult
{
    public required string Mirror { get; init; }
    public required string Label { get; init; }
    public double TtfbSec { get; set; }
    public double SpeedBps { get; set; }
    public long TotalSize { get; set; } = -1;
    public bool RangeOk { get; set; }
}

internal static partial class ConsoleFmt
{
    public const string AppTitle = "GitHub 通用多节点加速下载器";
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
        "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public static string FmtSize(double bytes)
    {
        if (bytes < 0) return "未知";
        string[] units = ["B", "KB", "MB", "GB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{(long)val} B" : $"{val:F2} {units[idx]}";
    }

    public static string FmtSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024.0 * 1024.0)
            return $"{bytesPerSec / (1024.0 * 1024.0):F2} MB/s";
        return $"{bytesPerSec / 1024.0:F1} KB/s";
    }

    public static string FmtEta(double seconds)
    {
        if (seconds <= 0 || seconds > 99999 || double.IsNaN(seconds) || double.IsInfinity(seconds))
            return "--";
        int s = (int)seconds;
        if (s < 60) return $"{s}s";
        int m = s / 60;
        s %= 60;
        if (m < 60) return $"{m}m{s:D2}s";
        int h = m / 60;
        m %= 60;
        return $"{h}h{m:D2}m";
    }

    public static string SanitizeFileName(string name)
    {
        string decoded;
        try { decoded = Uri.UnescapeDataString(name); }
        catch { decoded = name; }
        decoded = decoded.Trim();
        decoded = InvalidFileCharsRegex().Replace(decoded, "_");
        return string.IsNullOrWhiteSpace(decoded) ? "download.bin" : decoded;
    }

    /// <summary>
    /// 按终端显示列宽（中文全角占 2 列）精准截断并补齐空格，防止 80 列窗口换行或闪烁。
    /// </summary>
    public static void PrintProgressLine(string text)
    {
        int width = 96;
        try
        {
            if (!Console.IsOutputRedirected && Console.WindowWidth > 20)
                width = Console.WindowWidth - 1;
        }
        catch { /* 忽略重定向/无控制台场景 */ }

        var sb = new System.Text.StringBuilder(text.Length + 8);
        int cols = 0;
        foreach (char ch in text)
        {
            int w = IsWideChar(ch) ? 2 : 1;
            if (cols + w > width) break;
            sb.Append(ch);
            cols += w;
        }
        if (cols < width)
            sb.Append(' ', width - cols);

        Console.Write("\r" + sb);
    }

    private static bool IsWideChar(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') ||
        (ch >= '\u3000' && ch <= '\u303F') ||
        (ch >= '\uFF00' && ch <= '\uFFEF');

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1f]")]
    private static partial Regex InvalidFileCharsRegex();
}
