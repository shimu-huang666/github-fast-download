using System.Text.RegularExpressions;

namespace GitHubFastDownload;

internal static partial class GitHubUrlParser
{
    private static readonly HashSet<string> DirectGitHubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "raw.githubusercontent.com",
        "codeload.github.com",
        "objects.githubusercontent.com",
        "gist.githubusercontent.com"
    };

    public static string CleanInputUrl(string raw)
    {
        string text = raw.Trim().Trim('"', '\'').Trim();
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        string url;
        var match = ExtractUrlRegex().Match(text);
        if (match.Success)
        {
            url = match.Value.TrimEnd('.', ',', ';', ')');
        }
        else if (OwnerRepoShorthandRegex().IsMatch(text))
        {
            url = $"https://github.com/{text}";
        }
        else
        {
            url = text;
        }

        // 剥离可能已套上的第三方代理前缀，如 https://ghproxy.net/https://github.com/...
        var nested = NestedProxyRegex().Match(url);
        if (nested.Success)
            url = nested.Groups[1].Value;

        return url;
    }

    public static ParsedUrl Parse(string raw)
    {
        string url = CleanInputUrl(raw);
        if (string.IsNullOrEmpty(url))
            return new ParsedUrl(UrlKind.Empty, "");

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return new ParsedUrl(UrlKind.Invalid, url);

        string host = uri.Host.ToLowerInvariant();
        string[] parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (DirectGitHubHosts.Contains(host))
        {
            string fname = ConsoleFmt.SanitizeFileName(parts.Length > 0 ? parts[^1] : "github_file");
            return new ParsedUrl(UrlKind.DirectFile, url, FileName: fname, IsGitHub: true);
        }

        if ((host == "github.com" || host == "www.github.com") && parts.Length >= 2)
        {
            string owner = parts[0];
            string repoRaw = parts[1];
            bool explicitGit = repoRaw.EndsWith(".git", StringComparison.OrdinalIgnoreCase);
            string repo = explicitGit ? repoRaw[..^4] : repoRaw;

            // 1) Release 附件直链: /owner/repo/releases/download/tag/filename
            if (parts.Length >= 6 &&
                parts[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                parts[3].Equals("download", StringComparison.OrdinalIgnoreCase))
            {
                string fname = ConsoleFmt.SanitizeFileName(parts[^1]);
                return new ParsedUrl(
                    UrlKind.DirectFile, url,
                    Owner: owner, Repo: repo, Tag: parts[4], FileName: fname, IsGitHub: true);
            }

            // 2) Archive 压缩包直链: /owner/repo/archive/...
            if (parts.Length >= 4 && parts[2].Equals("archive", StringComparison.OrdinalIgnoreCase))
            {
                string fname = ConsoleFmt.SanitizeFileName($"{repo}-{parts[^1]}");
                return new ParsedUrl(
                    UrlKind.DirectFile, url,
                    Owner: owner, Repo: repo, FileName: fname, IsGitHub: true);
            }

            // 3) Blob 页面 -> 自动转换为 raw 直链
            if (parts.Length >= 5 && parts[2].Equals("blob", StringComparison.OrdinalIgnoreCase))
            {
                string refAndPath = string.Join('/', parts[3..]);
                string rawUrl = $"https://raw.githubusercontent.com/{owner}/{repo}/{refAndPath}";
                string fname = ConsoleFmt.SanitizeFileName(parts[^1]);
                return new ParsedUrl(
                    UrlKind.DirectFile, rawUrl,
                    Owner: owner, Repo: repo, FileName: fname, IsGitHub: true);
            }

            // 4) Release 页面: /owner/repo/releases [/latest | /tag/xxx]
            if (parts.Length >= 3 && parts[2].Equals("releases", StringComparison.OrdinalIgnoreCase))
            {
                string? tag = (parts.Length >= 5 && parts[3].Equals("tag", StringComparison.OrdinalIgnoreCase))
                    ? parts[4]
                    : null;
                return new ParsedUrl(UrlKind.ReleasePage, url, Owner: owner, Repo: repo, Tag: tag);
            }

            // 5) 仓库主页或分支页: /owner/repo [.git | /tree/branch]
            string? branch = (parts.Length >= 4 && parts[2].Equals("tree", StringComparison.OrdinalIgnoreCase))
                ? parts[3]
                : null;
            return new ParsedUrl(
                UrlKind.Repo,
                $"https://github.com/{owner}/{repo}",
                Owner: owner,
                Repo: repo,
                Branch: branch,
                ExplicitGit: explicitGit);
        }

        if (uri.Scheme is "http" or "https")
        {
            string fname = ConsoleFmt.SanitizeFileName(parts.Length > 0 ? parts[^1] : "download.bin");
            return new ParsedUrl(UrlKind.DirectFile, url, FileName: fname, IsGitHub: false);
        }

        return new ParsedUrl(UrlKind.Invalid, url);
    }

    [GeneratedRegex(@"https?://[^\s'""<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex ExtractUrlRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(?:\.git)?$")]
    private static partial Regex OwnerRepoShorthandRegex();

    [GeneratedRegex(
        @"https?://[^/]+/(https?://(?:github\.com|raw\.githubusercontent\.com|codeload\.github\.com|objects\.githubusercontent\.com|gist\.githubusercontent\.com)/.+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex NestedProxyRegex();
}
