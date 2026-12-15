@echo off & chcp 65001 >nul & python -X utf8 -x "%~f0" %* & (if errorlevel 1 pause) & exit /b
# -*- coding: utf-8 -*-
"""
GitHub 通用多节点并发加速下载工具 (单文件 .cmd)

功能特性:
  1. 双击打开直接粘贴任意 GitHub 链接即可使用，支持仓库主页、Release 页面/直链、源码 ZIP、Raw/Blob 文件及 .git 克隆链接
  2. 自动从 MirrorHub 拉取并缓存最新可用镜像节点（内置兜底节点池）
  3. 针对目标文件实时并发测速，自动淘汰失效/限速节点
  4. 支持 HTTP Range 的文件采用「多节点 + HTTP Keep-Alive 持久连接 + 动态窃取分块 + 尾部对冲」并发引擎
  5. 不支持 Range 的源码 ZIP / git clone 自动选取实时最快节点，克隆后自动还原官方 origin 地址
  6. 若 Release 包含 SHA256 校验文件，下载完成后自动校验文件完整性

镜像节点参考: MirrorHub (https://github.com/mihsian77/MirrorHub, MIT License)
"""

import argparse
import concurrent.futures
import ctypes
import hashlib
import http.client
import json
import os
import re
import shutil
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

# =============================================================================
# 基础配置与内置兜底镜像池
# =============================================================================

APP_TITLE = "GitHub 通用多节点加速下载器"
USER_AGENT = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)

MIRRORHUB_URLS = [
    "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
    "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/mirrors.json",
    "https://mihsian77.github.io/MirrorHub/active-nodes.json",
]

CACHE_FILE = Path(tempfile.gettempdir()) / "gh_fast_dl_mirrors_cache.json"
CACHE_TTL_SECONDS = 6 * 3600

# 实测优先排序的通用前缀代理兜底列表（均为 {mirror}/{github_url} 格式）
FALLBACK_MIRRORS = [
    "https://gh.idayer.com",
    "https://github.mlmle.cn",
    "https://edgeone.gh-proxy.org",
    "https://ghproxy.monkeyray.net",
    "https://fastfile.asfd.cn",
    "https://ghfile.geekertao.top",
    "https://gh.linkseek.net.cn",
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
    "https://proxy.vvvv.ee",
]

API_MIRRORS = [
    "",  # 官方直连优先
    "https://v6.gh-proxy.org",
    "https://gh-proxy.org",
    "https://edgeone.gh-proxy.org",
    "https://ghfast.top",
]

# 全局默认下载目录（脚本同目录下的 downloads 文件夹）
SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_OUT_DIR = SCRIPT_DIR / "downloads"

SSL_CONTEXT = ssl.create_default_context()


# =============================================================================
# 控制台与格式化工具
# =============================================================================

def set_console_title(title: str) -> None:
    if os.name == "nt":
        try:
            ctypes.windll.kernel32.SetConsoleTitleW(title)
        except Exception:
            pass


def fmt_size(num_bytes: float) -> str:
    if num_bytes < 0:
        return "未知"
    for unit in ("B", "KB", "MB", "GB"):
        if num_bytes < 1024.0 or unit == "GB":
            return f"{num_bytes:.2f} {unit}" if unit != "B" else f"{int(num_bytes)} B"
        num_bytes /= 1024.0
    return f"{num_bytes:.2f} GB"


def fmt_speed(bytes_per_sec: float) -> str:
    if bytes_per_sec >= 1024 * 1024:
        return f"{bytes_per_sec / (1024 * 1024):.2f} MB/s"
    return f"{bytes_per_sec / 1024:.1f} KB/s"


def fmt_eta(seconds: float) -> str:
    if seconds <= 0 or seconds > 99999:
        return "--"
    secs = int(seconds)
    if secs < 60:
        return f"{secs}s"
    mins, secs = divmod(secs, 60)
    if mins < 60:
        return f"{mins}m{secs:02d}s"
    hours, mins = divmod(mins, 60)
    return f"{hours}h{mins:02d}m"


def sanitize_filename(name: str) -> str:
    name = urllib.parse.unquote(name).strip()
    name = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", name)
    return name or "download.bin"


def safe_print_line(text: str) -> None:
    width = shutil.get_terminal_size((100, 24)).columns
    clipped = text[: max(20, width - 1)]
    sys.stdout.write("\r" + clipped.ljust(max(20, width - 1)))
    sys.stdout.flush()


# =============================================================================
# 镜像节点管理（自动拉取 MirrorHub + 本地 6 小时缓存）
# =============================================================================

def load_mirror_pool(force_refresh: bool = False) -> list[str]:
    """返回去重后的可用通用代理前缀列表，优先包含内置高质量节点与 MirrorHub 实时节点。"""
    remote_mirrors: list[str] = []

    # 1. 读取本地缓存
    if not force_refresh and CACHE_FILE.exists():
        try:
            cache = json.loads(CACHE_FILE.read_text(encoding="utf-8"))
            if time.time() - cache.get("ts", 0) < CACHE_TTL_SECONDS:
                remote_mirrors = cache.get("mirrors", [])
        except Exception:
            pass

    # 2. 缓存过期或强制刷新时从 MirrorHub 拉取
    if not remote_mirrors:
        collected: list[str] = []
        for url in MIRRORHUB_URLS:
            try:
                req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
                with urllib.request.urlopen(req, timeout=5, context=SSL_CONTEXT) as resp:
                    data = json.loads(resp.read().decode("utf-8"))
                for node in data.get("nodes", []):
                    if node.get("category") != "universal_proxy":
                        continue
                    caps = node.get("capabilities", [])
                    if caps and "release" not in caps and "clone" not in caps:
                        continue
                    raw_url = node.get("url") or (
                        f"https://{node['domain']}" if node.get("domain") else ""
                    )
                    raw_url = raw_url.strip().rstrip("/")
                    if raw_url.startswith("https://") and raw_url not in collected:
                        collected.append(raw_url)
                if len(collected) >= 20:
                    break
            except Exception:
                continue

        if collected:
            remote_mirrors = collected
            try:
                CACHE_FILE.write_text(
                    json.dumps({"ts": time.time(), "mirrors": collected}, ensure_ascii=False),
                    encoding="utf-8",
                )
            except Exception:
                pass

    # 3. 合并内置兜底节点与在线节点（去重并保持高优节点靠前）
    merged: list[str] = []
    for item in FALLBACK_MIRRORS + remote_mirrors:
        clean = item.strip().rstrip("/")
        if clean and clean not in merged:
            merged.append(clean)
    return merged


def build_proxy_url(mirror: str, github_url: str) -> str:
    if not mirror:
        return github_url
    return f"{mirror.rstrip('/')}/{github_url}"


# =============================================================================
# GitHub 链接智能解析
# =============================================================================

def clean_input_url(raw: str) -> str:
    """清理用户粘贴内容中的引号、git clone/curl/wget 前缀及旧代理前缀。"""
    text = raw.strip().strip('"').strip("'").strip()
    if not text:
        return ""

    # 提取命令行中的 URL（例如用户直接粘贴了 `git clone https://github.com/...`）
    url_match = re.search(r"https?://[^\s'\"<>]+", text)
    if url_match:
        url = url_match.group(0).rstrip(".,;)")
    elif re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(?:\.git)?", text):
        url = f"https://github.com/{text}"
    else:
        url = text

    # 剥离可能已套上的第三方代理前缀，例如 https://ghproxy.net/https://github.com/...
    nested = re.search(
        r"https?://[^/]+/(https?://(?:github\.com|raw\.githubusercontent\.com|"
        r"codeload\.github\.com|objects\.githubusercontent\.com|gist\.githubusercontent\.com)/.+)",
        url,
        re.IGNORECASE,
    )
    if nested:
        url = nested.group(1)

    return url


def parse_github_url(raw: str) -> dict:
    """将任意 GitHub 链接分类为 repo / release_page / direct_file / other_url。"""
    url = clean_input_url(raw)
    if not url:
        return {"kind": "empty", "url": ""}

    parsed = urllib.parse.urlparse(url)
    host = parsed.netloc.lower()
    parts = [p for p in parsed.path.split("/") if p]

    # raw / codeload / objects / gist 直接文件链接
    if host in (
        "raw.githubusercontent.com",
        "codeload.github.com",
        "objects.githubusercontent.com",
        "gist.githubusercontent.com",
    ):
        fname = sanitize_filename(parts[-1] if parts else "github_file")
        return {"kind": "direct_file", "url": url, "filename": fname, "is_github": True}

    if host in ("github.com", "www.github.com") and len(parts) >= 2:
        owner = parts[0]
        repo_raw = parts[1]
        explicit_git = repo_raw.endswith(".git")
        repo = repo_raw[:-4] if explicit_git else repo_raw

        # 1) Release 附件直链: /owner/repo/releases/download/tag/filename
        if len(parts) >= 6 and parts[2] == "releases" and parts[3] == "download":
            fname = sanitize_filename(parts[-1])
            return {
                "kind": "direct_file",
                "url": url,
                "filename": fname,
                "owner": owner,
                "repo": repo,
                "tag": parts[4],
                "is_github": True,
            }

        # 2) Archive 压缩包直链: /owner/repo/archive/...
        if len(parts) >= 4 and parts[2] == "archive":
            fname = sanitize_filename(f"{repo}-{parts[-1]}")
            return {
                "kind": "direct_file",
                "url": url,
                "filename": fname,
                "owner": owner,
                "repo": repo,
                "is_github": True,
            }

        # 3) Blob 文件页面 -> 自动转 Raw 直链: /owner/repo/blob/ref/path...
        if len(parts) >= 5 and parts[2] == "blob":
            ref_and_path = "/".join(parts[3:])
            raw_url = f"https://raw.githubusercontent.com/{owner}/{repo}/{ref_and_path}"
            fname = sanitize_filename(parts[-1])
            return {
                "kind": "direct_file",
                "url": raw_url,
                "filename": fname,
                "owner": owner,
                "repo": repo,
                "is_github": True,
            }

        # 4) Release 页面: /owner/repo/releases [/latest | /tag/xxx]
        if len(parts) >= 3 and parts[2] == "releases":
            tag = parts[4] if (len(parts) >= 5 and parts[3] == "tag") else None
            return {
                "kind": "release_page",
                "url": url,
                "owner": owner,
                "repo": repo,
                "tag": tag,
            }

        # 5) 仓库主页或分支页: /owner/repo [.git | /tree/branch]
        branch = parts[3] if (len(parts) >= 4 and parts[2] == "tree") else None
        return {
            "kind": "repo",
            "url": f"https://github.com/{owner}/{repo}",
            "owner": owner,
            "repo": repo,
            "branch": branch,
            "explicit_git": explicit_git,
        }

    # 其他普通 HTTP(S) 链接也兼容尝试直连加速
    if parsed.scheme in ("http", "https"):
        fname = sanitize_filename(parts[-1] if parts else "download.bin")
        return {"kind": "direct_file", "url": url, "filename": fname, "is_github": False}

    return {"kind": "invalid", "url": url}


# =============================================================================
# GitHub API 查询（带自动镜像兜底）
# =============================================================================

def fetch_github_api(api_path: str) -> dict | list | None:
    target = f"https://api.github.com{api_path}"
    for mirror in API_MIRRORS:
        req_url = build_proxy_url(mirror, target)
        req = urllib.request.Request(
            req_url,
            headers={
                "User-Agent": USER_AGENT,
                "Accept": "application/vnd.github+json",
            },
        )
        try:
            with urllib.request.urlopen(req, timeout=6, context=SSL_CONTEXT) as resp:
                if resp.status == 200:
                    return json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            if exc.code == 404 and not mirror:
                return None
            continue
        except Exception:
            continue
    return None


def pick_primary_asset(assets: list[dict]) -> dict | None:
    """从 Release 附件中按 Windows x64 优先规则智能挑选主安装包。"""
    if not assets:
        return None
    skip_ext = (".txt", ".sha256", ".sha512", ".md5", ".sig", ".asc", ".json", ".yml", ".yaml", ".blockmap")
    candidates = [
        a for a in assets
        if not a.get("name", "").lower().endswith(skip_ext) and a.get("size", 0) > 0
    ]
    pool = candidates or assets
    non_win = ("macos", "darwin", "osx", "linux", ".dmg", ".pkg", ".appimage", ".deb", ".rpm", ".apk", "freebsd", "musl")

    def score(a: dict) -> tuple[int, int]:
        n = a.get("name", "").lower()
        s = 0
        if any(t in n for t in non_win):
            s -= 100
        if n.endswith((".exe", ".msi")):
            s += 50
        if any(t in n for t in ("win", "setup", "installer")):
            s += 30
        if any(t in n for t in ("x64", "amd64", "win64", "x86_64")):
            s += 15
        if any(t in n for t in ("arm64", "aarch64")):
            s -= 8
        if n.endswith((".zip", ".7z")):
            s += 10
        return (s, a.get("size", 0))

    return max(pool, key=score)


def fetch_release_sha256_map(assets: list[dict], mirrors: list[str]) -> dict[str, str]:
    """优先读取 GitHub Release API 原生 asset.digest，其次解析 SHA256SUMS.txt。"""
    mapping: dict[str, str] = {}
    for a in assets:
        dg = a.get("digest") or ""
        if isinstance(dg, str) and dg.lower().startswith("sha256:") and len(dg) == 71:
            mapping[a.get("name", "").lower()] = dg[7:].lower()
    if mapping:
        return mapping

    checksum_assets = [
        a for a in assets
        if re.search(r"sha256", a.get("name", ""), re.IGNORECASE)
        and a.get("size", 0) < 256 * 1024
    ]
    if not checksum_assets:
        return {}

    raw_url = checksum_assets[0].get("browser_download_url", "")
    if not raw_url:
        return {}

    text = ""
    for mirror in mirrors[:4] + [""]:
        try:
            req = urllib.request.Request(
                build_proxy_url(mirror, raw_url),
                headers={"User-Agent": USER_AGENT},
            )
            with urllib.request.urlopen(req, timeout=5, context=SSL_CONTEXT) as resp:
                if resp.status == 200:
                    text = resp.read(256 * 1024).decode("utf-8", errors="ignore")
                    break
        except Exception:
            continue

    mapping: dict[str, str] = {}
    for line in text.splitlines():
        m = re.match(r"^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$", line)
        if m:
            digest = m.group(1).lower()
            fname = Path(m.group(2).strip()).name.lower()
            mapping[fname] = digest
    return mapping


def compute_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        while True:
            buf = fh.read(1024 * 1024)
            if not buf:
                break
            h.update(buf)
    return h.hexdigest().lower()


# =============================================================================
# HTTP/1.1 Keep-Alive 会话封装（避免每个分块重复 TCP/TLS 握手）
# =============================================================================

class KeepAliveSession:
    """线程独占的持久连接客户端，支持自动跟随重定向与断线重连。"""

    def __init__(self, timeout: float = 10.0) -> None:
        self.timeout = timeout
        self._conn: http.client.HTTPConnection | None = None
        self._scheme: str = ""
        self._host: str = ""
        self._port: int | None = None

    def close(self) -> None:
        if self._conn is not None:
            try:
                self._conn.close()
            except Exception:
                pass
            self._conn = None

    def _ensure_conn(self, scheme: str, host: str, port: int | None) -> http.client.HTTPConnection:
        if (
            self._conn is None
            or self._scheme != scheme
            or self._host != host
            or self._port != port
        ):
            self.close()
            if scheme == "https":
                self._conn = http.client.HTTPSConnection(
                    host, port, timeout=self.timeout, context=SSL_CONTEXT
                )
            else:
                self._conn = http.client.HTTPConnection(host, port, timeout=self.timeout)
            self._scheme, self._host, self._port = scheme, host, port
        return self._conn

    def request_get(
        self, url: str, extra_headers: dict[str, str] | None = None, max_redirects: int = 5
    ) -> http.client.HTTPResponse:
        current_url = url
        for _ in range(max_redirects + 1):
            parsed = urllib.parse.urlparse(current_url)
            scheme = parsed.scheme.lower()
            host = parsed.hostname or ""
            port = parsed.port
            path = parsed.path or "/"
            if parsed.query:
                path += "?" + parsed.query

            headers = {
                "User-Agent": USER_AGENT,
                "Connection": "keep-alive",
                "Accept": "*/*",
                "Accept-Encoding": "identity",
            }
            if extra_headers:
                headers.update(extra_headers)

            # 在复用连接遇到服务端关闭时自动重连重试一次
            resp = None
            for attempt in range(2):
                try:
                    conn = self._ensure_conn(scheme, host, port)
                    conn.request("GET", path, headers=headers)
                    resp = conn.getresponse()
                    break
                except (
                    http.client.RemoteDisconnected,
                    http.client.BadStatusLine,
                    http.client.CannotSendRequest,
                    ConnectionResetError,
                    BrokenPipeError,
                ):
                    self.close()
                    if attempt == 1:
                        raise

            assert resp is not None
            if resp.status in (301, 302, 303, 307, 308):
                loc = resp.getheader("Location")
                resp.read()  # 排空重定向响应体，保持连接干净
                if not loc:
                    return resp
                current_url = urllib.parse.urljoin(current_url, loc)
                continue
            return resp

        raise RuntimeError("重定向次数过多")


# =============================================================================
# 并发节点测速（同时探测文件总大小、Range 支持与真实吞吐）
# =============================================================================

def parse_total_size(status: int, headers) -> tuple[int, bool]:
    """返回 (total_size, range_supported)。仅在真实返回 206 + Content-Range 时认定支持分块。"""
    cr = headers.get("Content-Range", "")
    if status == 206 and cr:
        m = re.search(r"/(\d+)\s*$", cr)
        if m:
            return int(m.group(1)), True
    cl = headers.get("Content-Length", "")
    if cl.isdigit():
        return int(cl), False
    return -1, False


SPEED_CACHE_FILE = Path(tempfile.gettempdir()) / "gh_fast_dl_speed_cache.json"


def _load_speed_cache() -> dict[str, float]:
    if not SPEED_CACHE_FILE.exists():
        return {}
    try:
        data = json.loads(SPEED_CACHE_FILE.read_text(encoding="utf-8"))
        if time.time() - data.get("ts", 0) < 15 * 60:
            return {k: float(v) for k, v in data.get("speeds", {}).items() if v > 0}
    except Exception:
        pass
    return {}


def _save_speed_cache(measured: list[dict]) -> None:
    try:
        speeds = {m["mirror"]: m["speed"] for m in measured[:16] if m.get("mirror") and m.get("speed", 0) > 0}
        SPEED_CACHE_FILE.write_text(json.dumps({"ts": time.time(), "speeds": speeds}), encoding="utf-8")
    except Exception:
        pass


def probe_mirrors_for_file(
    target_url: str, mirrors: list[str], use_mirrors: bool = True
) -> tuple[list[dict], int, bool]:
    """1 秒级快筛竞速探测：结合近期测速缓存，并发快测前 8 高优镜像 + 直连，达标提前起跑。"""
    if not use_mirrors:
        candidates = [""]
    else:
        sc = _load_speed_cache()
        ordered = sorted(mirrors, key=lambda m: sc.get(m, -1.0), reverse=True)
        candidates = ordered[:8] + [""]

    def fast_probe(mirror: str) -> dict | None:
        url = build_proxy_url(mirror, target_url)
        session = KeepAliveSession(timeout=2.0)
        t0 = time.perf_counter()
        try:
            resp = session.request_get(url, {"Range": "bytes=0-2097151"})
            ct = (resp.getheader("Content-Type") or "").lower()
            if resp.status not in (200, 206) or "text/html" in ct:
                return None
            sz, r_ok = parse_total_size(resp.status, resp.headers)
            warm = 0
            tw = time.perf_counter()
            while warm < 65536 and (time.perf_counter() - tw) < 0.6:
                b = resp.read(65536)
                if not b:
                    break
                warm += len(b)
            ts = time.perf_counter()
            got = 0
            while got < 1536 * 1024 and (time.perf_counter() - ts) < 0.85:
                b = resp.read(262144)
                if not b:
                    break
                got += len(b)
            dt = max(time.perf_counter() - ts, 0.01)
            total_got = warm + got
            if total_got < 1024 and (sz < 0 or sz >= 1024):
                return None
            spd = (got / dt) if got >= 65536 else (total_got / max(time.perf_counter() - t0, 0.01))
            return {
                "mirror": mirror,
                "label": mirror.replace("https://", "") if mirror else "GitHub直连",
                "speed": spd,
                "total_size": sz,
                "range_ok": r_ok,
            }
        except Exception:
            return None
        finally:
            session.close()

    t_probe = time.perf_counter()
    print(f"[*] 正在快筛竞速测速（优先 {len(candidates)} 条高速线路）...")
    found: list[dict] = []
    pool = concurrent.futures.ThreadPoolExecutor(max_workers=len(candidates))
    futs = [pool.submit(fast_probe, c) for c in candidates]
    try:
        for fut in concurrent.futures.as_completed(futs, timeout=2.5):
            res = fut.result()
            if res is not None:
                found.append(res)
                if len(found) >= 4 and (time.perf_counter() - t_probe) >= 1.2:
                    break
    except concurrent.futures.TimeoutError:
        pass
    finally:
        pool.shutdown(wait=False, cancel_futures=True)

    if use_mirrors and len(found) < 2:
        sc = _load_speed_cache()
        ordered = sorted(mirrors, key=lambda m: sc.get(m, -1.0), reverse=True)
        extra_cands = ordered[8:16]
        if extra_cands:
            print(f"[*] 高速线路偏少，扩测 {len(extra_cands)} 个备用节点...")
            pool2 = concurrent.futures.ThreadPoolExecutor(max_workers=len(extra_cands))
            futs2 = [pool2.submit(fast_probe, c) for c in extra_cands]
            try:
                for fut in concurrent.futures.as_completed(futs2, timeout=2.5):
                    res = fut.result()
                    if res is not None:
                        found.append(res)
                        if len(found) >= 3:
                            break
            except concurrent.futures.TimeoutError:
                pass
            finally:
                pool2.shutdown(wait=False, cancel_futures=True)

    if not found:
        return [], -1, False

    found.sort(key=lambda item: item["speed"], reverse=True)
    _save_speed_cache(found)
    known_sizes = [h["total_size"] for h in found if h["total_size"] > 0]
    total_size = max(set(known_sizes), key=known_sizes.count) if known_sizes else -1
    range_ok = any(h["range_ok"] for h in found) and total_size > 0
    print(
        f"[+] 线路测速完成 ({time.perf_counter() - t_probe:.2f}s) | "
        f"可用节点 {len(found)} 个 | 领跑: {found[0]['label']} ({fmt_speed(found[0]['speed'])})"
    )
    return found, total_size, range_ok


# =============================================================================
# 多节点并发分块引擎（Keep-Alive + 动态窃取 + 尾部对冲）
# =============================================================================

def download_multi_mirror(
    target_url: str,
    dest_path: Path,
    healthy_nodes: list[dict],
    total_size: int,
) -> tuple[bool, float]:
    """
    核心多节点并发分块下载器。
    返回: (是否成功, 平均速度 B/s)
    """
    # 只选用支持 Range 的健康节点，最多取前 12 个最快节点避免无效低速连接
    range_nodes = [n for n in healthy_nodes if n["range_ok"]]
    if not range_nodes:
        range_nodes = healthy_nodes[:1]

    # 严格筛选前 4 个高速镜像，避免慢节点拖垮末尾收尾速度
    top_speed = range_nodes[0]["speed"]
    selected = [
        n for n in range_nodes[:4]
        if n["speed"] >= max(top_speed * 0.25, 300 * 1024)
    ]
    if not selected:
        selected = range_nodes[:2]

    if len(selected) >= 2 and selected[0]["speed"] >= 8 * 1024 * 1024 and selected[0]["speed"] >= selected[1]["speed"] * 2.5:
        selected = [selected[0]]

    if total_size >= 80 * 1024 * 1024:
        worker_count = 24 if len(selected) >= 3 else 16
    elif total_size >= 16 * 1024 * 1024:
        worker_count = 16
    elif total_size >= 6 * 1024 * 1024:
        worker_count = 10
    else:
        worker_count = 4
    worker_count = min(worker_count, max(1, total_size // (512 * 1024)))

    # 按速度加权交错分配各节点独立 TCP 连接
    worker_mirrors: list[dict] = []
    if len(selected) == 1:
        worker_mirrors = [selected[0]] * worker_count
    else:
        sum_spd = sum(max(n["speed"], 1.0) for n in selected)
        min_cap = (worker_count + len(selected) - 1) // len(selected)
        cap = max(min_cap, 6, int((worker_count * 0.45) + 0.99))
        counts = [max(2, min(cap, round(worker_count * (n["speed"] / sum_spd)))) for n in selected]
        cur_i = 0
        while sum(counts) < worker_count:
            if counts[cur_i] < cap:
                counts[cur_i] += 1
            cur_i = (cur_i + 1) % len(selected)
        while sum(counts) > worker_count:
            mx = counts.index(max(counts))
            if counts[mx] > 1:
                counts[mx] -= 1
            else:
                break
        while len(worker_mirrors) < worker_count:
            for idx, node in enumerate(selected):
                if counts[idx] > 0 and len(worker_mirrors) < worker_count:
                    worker_mirrors.append(node)
                    counts[idx] -= 1

    base_seg = total_size // worker_count
    segments: list[dict] = []
    for i in range(worker_count):
        s = i * base_seg
        e = total_size - 1 if i == worker_count - 1 else (s + base_seg - 1)
        segments.append({"start": s, "cur": s, "end": e, "active": False, "done": False, "ts": 0.0, "abort": threading.Event()})

    top_summary = ", ".join(f"{n['label']}({fmt_speed(n['speed'])})" for n in selected[:4])
    print(f"[+] 文件大小: {fmt_size(total_size)} | 初始连续分段: {worker_count} x {fmt_size(base_seg)} (IDM动态二分窃取)")
    print(f"[+] 启用 {len(selected)} 个镜像共 {worker_count} 条独立 HTTP/1.1 TCP | 领跑: {top_summary}")

    dest_path.parent.mkdir(parents=True, exist_ok=True)
    part_path = dest_path.with_name(dest_path.name + ".part")
    with part_path.open("wb") as fh_init:
        fh_init.truncate(total_size)

    seg_lock = threading.Lock()
    file_lock = threading.Lock()
    written_bytes = [0]
    active_workers = [0]
    stop_event = threading.Event()
    node_contrib: dict[str, int] = {n["label"]: 0 for n in selected}
    fh = part_path.open("r+b")
    t0 = time.perf_counter()

    def all_done_locked() -> bool:
        return all(s["done"] or s["cur"] > s["end"] for s in segments)

    def acquire_seg(w_idx: int, node_box: list[dict]) -> dict | None:
        now = time.perf_counter()
        with seg_lock:
            if all_done_locked():
                return None
            if 0 <= w_idx < len(segments) and not segments[w_idx]["active"] and not segments[w_idx]["done"]:
                seg = segments[w_idx]
                seg["active"] = True
                seg["ts"] = now
                return seg
            for seg in segments:
                if not seg["active"] and not seg["done"] and seg["cur"] <= seg["end"]:
                    seg["active"] = True
                    seg["ts"] = now
                    return seg
            # IDM 动态二分窃取剩余最大分段（零重复流量）
            largest = None
            max_rem = 512 * 1024 - 1
            for seg in segments:
                if not seg["done"]:
                    rem = seg["end"] - seg["cur"] + 1
                    if rem > max_rem:
                        max_rem = rem
                        largest = seg
            if largest is not None:
                rem = largest["end"] - largest["cur"] + 1
                mid = largest["cur"] + (rem // 2)
                old_end = largest["end"]
                largest["end"] = mid - 1
                stolen = {"start": mid, "cur": mid, "end": old_end, "active": True, "done": False, "ts": now, "abort": threading.Event()}
                segments.append(stolen)
                return stolen
            # 极端滞后尾块接管（仅当超过 3.5s 无进度时接管，避免误杀仍在 TTFB 握手的新连接）
            stalled = None
            max_age = 3.5
            if len(segments) < worker_count * 4:
                for seg in segments:
                    if not seg["done"] and seg["active"] and seg["cur"] <= seg["end"]:
                        age = now - seg["ts"]
                        if age > max_age:
                            max_age = age
                            stalled = seg
            if stalled is not None:
                resume_from = stalled["cur"]
                old_end = stalled["end"]
                stalled["end"] = resume_from - 1
                stalled["done"] = True
                stalled["abort"].set()
                takeover = {"start": resume_from, "cur": resume_from, "end": old_end, "active": True, "done": False, "ts": now, "abort": threading.Event()}
                segments.append(takeover)
                node_box[0] = selected[0]
                return takeover
        return None

    def worker(w_idx: int, initial_node: dict) -> None:
        node_box = [initial_node]
        session = KeepAliveSession(timeout=5.0)
        fails = 0
        first = True
        with seg_lock:
            active_workers[0] += 1
        try:
            while not stop_event.is_set():
                seg = acquire_seg(w_idx if first else -1, node_box)
                first = False
                if seg is None:
                    with seg_lock:
                        if all_done_locked():
                            stop_event.set()
                            return
                    time.sleep(0.05)
                    continue
                cur_node = node_box[0]
                url = build_proxy_url(cur_node["mirror"], target_url)
                with seg_lock:
                    req_s, req_e = seg["cur"], seg["end"]
                if req_s > req_e:
                    with seg_lock:
                        seg["done"] = True
                        seg["active"] = False
                    continue
                try:
                    resp = session.request_get(url, {"Range": f"bytes={req_s}-{req_e}"})
                    ct = (resp.getheader("Content-Type") or "").lower()
                    if resp.status != 206 or "text/html" in ct:
                        session.close()
                        raise ValueError(f"HTTP {resp.status}")
                    pos = req_s
                    seg_got = 0
                    seg_t0 = time.perf_counter()
                    while not stop_event.is_set() and not seg["abort"].is_set():
                        with seg_lock:
                            t_end = seg["end"]
                        if pos > t_end:
                            break
                        piece = resp.read(min(262144, t_end - pos + 1))
                        if not piece:
                            break
                        with seg_lock:
                            allowed = seg["end"] - pos + 1
                            wlen = min(len(piece), max(0, allowed))
                            if wlen > 0:
                                seg["cur"] = pos + wlen
                                seg["ts"] = time.perf_counter()
                        if wlen <= 0:
                            break
                        with file_lock:
                            if not fh.closed:
                                fh.seek(pos)
                                fh.write(piece[:wlen])
                        pos += wlen
                        seg_got += wlen
                        with seg_lock:
                            written_bytes[0] += wlen
                            node_contrib[cur_node["label"]] = node_contrib.get(cur_node["label"], 0) + wlen
                            if seg["cur"] > seg["end"]:
                                seg["done"] = True
                                seg["active"] = False
                                session.close()
                                break
                        if top_speed >= 2 * 1024 * 1024 and (time.perf_counter() - seg_t0) > 3.0 and (seg_got / (time.perf_counter() - seg_t0)) < 120 * 1024:
                            session.close()
                            raise TimeoutError("slow stream")
                    with seg_lock:
                        completed = seg["cur"] > seg["end"]
                        if completed:
                            seg["done"] = True
                        seg["active"] = False
                        if all_done_locked():
                            stop_event.set()
                    if not completed and not seg["abort"].is_set() and not stop_event.is_set():
                        raise IOError("short stream")
                    fails = 0
                except Exception:
                    session.close()
                    with seg_lock:
                        if not seg["done"]:
                            seg["active"] = False
                    if seg["abort"].is_set():
                        continue
                    fails += 1
                    if len(selected) > 1:
                        cur_idx = selected.index(cur_node) if cur_node in selected else 0
                        node_box[0] = selected[(cur_idx + 1) % len(selected)]
                    if fails >= 5:
                        return
                    time.sleep(0.12)
        finally:
            session.close()
            with seg_lock:
                active_workers[0] -= 1

    threads = [
        threading.Thread(target=worker, args=(i, worker_mirrors[i]), daemon=True)
        for i in range(worker_count)
    ]
    for t in threads:
        t.start()

    last_t = t0
    last_w = 0
    peak_speed = 0.0
    try:
        while any(t.is_alive() for t in threads):
            time.sleep(0.3)
            now = time.perf_counter()
            with seg_lock:
                cur_w = written_bytes[0]
                alive = active_workers[0]
                finished = cur_w >= total_size
            dt_step = max(now - last_t, 0.01)
            inst_speed = max(cur_w - last_w, 0) / dt_step
            if inst_speed > peak_speed:
                peak_speed = inst_speed
            shown_b = min(cur_w, total_size)
            avg_speed = shown_b / max(now - t0, 0.01)
            pct = (shown_b / total_size) * 100.0
            eta = (total_size - shown_b) / avg_speed if avg_speed > 1 else -1
            bar_len = 18
            filled = int(bar_len * shown_b / total_size)
            bar = "█" * filled + "░" * (bar_len - filled)
            safe_print_line(
                f"[{bar}] {pct:5.1f}% | {fmt_size(shown_b)}/{fmt_size(total_size)} | "
                f"{fmt_speed(inst_speed)} (均{fmt_speed(avg_speed)}) | {alive:2d}T | {fmt_eta(eta)}"
            )
            last_t = now
            last_w = cur_w
            if finished:
                break
    except KeyboardInterrupt:
        stop_event.set()
        print("\n[!] 用户中断下载。")
    finally:
        stop_event.set()
        for t in threads:
            t.join(timeout=2.0)
        with file_lock:
            if not fh.closed:
                fh.flush()
                fh.close()

    elapsed = max(time.perf_counter() - t0, 0.01)
    with seg_lock:
        all_done = all_done_locked() and written_bytes[0] == total_size
    all_done = all_done and part_path.exists() and part_path.stat().st_size == total_size

    if not all_done:
        print(f"\n[!] 多节点分段未完全完成 ({fmt_size(written_bytes[0])}/{fmt_size(total_size)})。")
        return False, written_bytes[0] / elapsed

    if dest_path.exists():
        dest_path.unlink()
    part_path.replace(dest_path)

    avg_speed = total_size / elapsed
    safe_print_line(
        f"[{'█' * 18}] 100.0% | {fmt_size(total_size)}/{fmt_size(total_size)} | "
        f"耗时 {elapsed:.2f}s | 均速 {fmt_speed(avg_speed)} | 峰值 {fmt_speed(peak_speed)}"
    )
    print()

    top_contrib = sorted(
        [(k, v) for k, v in node_contrib.items() if v > 0],
        key=lambda x: x[1],
        reverse=True,
    )[:5]
    if top_contrib:
        summary = ", ".join(f"{k}({fmt_size(v)})" for k, v in top_contrib)
        print(f"[+] 主要加速节点贡献: {summary}")
    return True, avg_speed


# =============================================================================
# 单流回退下载（适用于源码 archive.zip 等不支持 Range 的动态流）
# =============================================================================

def download_stream(
    target_url: str,
    dest_path: Path,
    healthy_nodes: list[dict],
    total_size: int = -1,
) -> tuple[bool, float]:
    """按测速排名依次尝试最快节点流式下载（支持断流自动切换下一个镜像）。"""
    dest_path.parent.mkdir(parents=True, exist_ok=True)
    part_path = dest_path.with_name(dest_path.name + ".part")

    for node in healthy_nodes[:5]:
        url = build_proxy_url(node["mirror"], target_url)
        print(f"[+] 启动极速流式下载 | 节点: {node['label']} (测速 {fmt_speed(node['speed'])})")
        session = KeepAliveSession(timeout=12.0)
        t0 = time.perf_counter()
        got = 0
        last_t = t0
        last_got = 0

        try:
            resp = session.request_get(url)
            ct = (resp.getheader("Content-Type") or "").lower()
            if resp.status != 200 or "text/html" in ct:
                print(f"[!] 节点 {node['label']} 返回异常状态 HTTP {resp.status}，切换下一节点...")
                continue

            cl = resp.getheader("Content-Length")
            has_ce = bool(resp.getheader("Content-Encoding"))
            resp_len = int(cl) if (cl and cl.isdigit()) else -1
            known_total = resp_len if resp_len > 0 else total_size

            with part_path.open("wb") as fh:
                while True:
                    buf = resp.read(262144)
                    if not buf:
                        break
                    fh.write(buf)
                    got += len(buf)

                    now = time.perf_counter()
                    if now - last_t >= 0.4:
                        inst = (got - last_got) / (now - last_t)
                        avg = got / max(now - t0, 0.01)
                        if known_total > 0:
                            pct = got / known_total * 100.0
                            safe_print_line(
                                f"已下载 {pct:5.1f}% | {fmt_size(got)}/{fmt_size(known_total)} | "
                                f"实时 {fmt_speed(inst)} | 均速 {fmt_speed(avg)}"
                            )
                        else:
                            safe_print_line(
                                f"已下载 {fmt_size(got)} | 实时 {fmt_speed(inst)} | 均速 {fmt_speed(avg)}"
                            )
                        last_t = now
                        last_got = got

            if not has_ce and resp_len > 0 and got < resp_len:
                print(f"\n[!] 流提前中断 ({got}/{resp_len})，自动切换下一节点...")
                continue

            if dest_path.exists():
                dest_path.unlink()
            part_path.replace(dest_path)

            elapsed = max(time.perf_counter() - t0, 0.01)
            avg = got / elapsed
            safe_print_line(
                f"下载完成! 总大小 {fmt_size(got)} | 耗时 {elapsed:.2f}s | 平均速度 {fmt_speed(avg)}"
            )
            print()
            return True, avg
        except KeyboardInterrupt:
            print("\n[!] 用户中断下载。")
            return False, 0.0
        except Exception as exc:
            print(f"\n[!] 节点 {node['label']} 出错 ({exc})，尝试下一节点...")
        finally:
            session.close()

    return False, 0.0


def download_file_smart(
    target_url: str,
    dest_path: Path,
    mirrors: list[str],
    use_mirrors: bool = True,
    expected_sha256: str | None = None,
) -> bool:
    """统一文件下载入口：测速 -> 自动选用多节点分块或极速流式 -> 可选 SHA256 校验。"""
    healthy, total_size, range_ok = probe_mirrors_for_file(target_url, mirrors, use_mirrors)
    if not healthy:
        print("[错误] 所有节点及直连均无法访问该文件，请检查链接是否有效或是否为私有仓库。")
        return False

    # 只有当支持 Range 的高速节点具备竞争力时才启用分块并发；
    # 避免源码 ZIP 只有慢速缓存节点返回 206，反而错过 6~13 MB/s 的流式高速节点
    range_nodes = [n for n in healthy if n["range_ok"]]
    use_multi = (
        range_ok
        and total_size >= 2 * 1024 * 1024
        and bool(range_nodes)
        and range_nodes[0]["speed"] >= healthy[0]["speed"] * 0.45
    )

    if use_multi:
        ok, _ = download_multi_mirror(target_url, dest_path, healthy, total_size)
        if not ok:
            print("[*] 正在回退至最快节点流式下载...")
            ok, _ = download_stream(target_url, dest_path, healthy, total_size)
    else:
        ok, _ = download_stream(target_url, dest_path, healthy, total_size)

    if not ok:
        return False

    print(f"[✓] 已保存至: {dest_path}")

    if expected_sha256:
        print("[*] 正在进行 SHA256 完整性校验...")
        actual = compute_sha256(dest_path)
        if actual == expected_sha256.lower():
            print(f"[✓] SHA256 校验通过: {actual[:16]}...")
        else:
            print(f"[!] 警告: SHA256 不一致!\n    期望: {expected_sha256}\n    实际: {actual}")
            return False

    return True


# =============================================================================
# Git Clone 加速（实时竞速最优克隆镜像 + 完成后还原官方 origin）
# =============================================================================

def probe_git_mirrors(
    owner: str, repo: str, mirrors: list[str], branch: str = "main"
) -> list[tuple[str, float]]:
    """并发探测支持 git-upload-pack 且实际下行带宽最高的镜像（返回 [(mirror, speed_Bps)]）。"""
    git_target = f"https://github.com/{owner}/{repo}.git/info/refs?service=git-upload-pack"
    zip_target = f"https://github.com/{owner}/{repo}/archive/refs/heads/{branch}.zip"
    candidates = mirrors[:14] + [""]

    def check_one(mirror: str) -> tuple[str, float] | None:
        git_url = build_proxy_url(mirror, git_target)
        req = urllib.request.Request(git_url, headers={"User-Agent": "git/2.45.0"})
        try:
            t0 = time.perf_counter()
            with urllib.request.urlopen(req, timeout=3.5, context=SSL_CONTEXT) as resp:
                head = resp.read(128)
                if resp.status != 200 or b"git-upload-pack" not in head:
                    return None
            rtt = max(time.perf_counter() - t0, 0.05)
        except Exception:
            return None

        # 再测 1.5s 稳态下载吞吐（跳过前 256 KB 预热），精准选出 10 MB/s 级克隆节点
        speed = 1.0 / rtt
        try:
            zreq = urllib.request.Request(
                build_proxy_url(mirror, zip_target), headers={"User-Agent": USER_AGENT}
            )
            with urllib.request.urlopen(zreq, timeout=3.5, context=SSL_CONTEXT) as zresp:
                if zresp.status == 200:
                    warm = 0
                    tw = time.perf_counter()
                    while warm < 262144 and (time.perf_counter() - tw) < 1.0:
                        buf = zresp.read(131072)
                        if not buf:
                            break
                        warm += len(buf)
                    ts = time.perf_counter()
                    got = 0
                    while got < 4 * 1024 * 1024 and (time.perf_counter() - ts) < 1.5:
                        buf = zresp.read(262144)
                        if not buf:
                            break
                        got += len(buf)
                    dt = max(time.perf_counter() - ts, 0.05)
                    if got >= 65536:
                        speed = got / dt
        except Exception:
            pass
        return (mirror, speed)

    print(f"[*] 正在测速筛选最快的 Git 克隆节点 ({len(candidates)} 个候选)...")
    ok_list: list[tuple[str, float]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        for res in pool.map(check_one, candidates):
            if res is not None:
                ok_list.append(res)

    ok_list.sort(key=lambda x: x[1], reverse=True)
    return ok_list


def run_git_clone(
    owner: str,
    repo: str,
    out_dir: Path,
    mirrors: list[str],
    shallow: bool = True,
    branch: str = "main",
) -> bool:
    if not shutil.which("git"):
        print("[错误] 未检测到 git 命令，无法执行克隆；请选择下载源码 ZIP。")
        return False

    ranked = probe_git_mirrors(owner, repo, mirrors, branch=branch)
    if not ranked:
        print("[错误] 未找到可用的 Git 克隆镜像，请检查仓库地址或网络。")
        return False

    out_dir.mkdir(parents=True, exist_ok=True)
    target_dir = out_dir / repo
    if target_dir.exists():
        stamp = time.strftime("%Y%m%d_%H%M%S")
        target_dir = out_dir / f"{repo}_{stamp}"

    official_git = f"https://github.com/{owner}/{repo}.git"

    for mirror, est_speed in ranked[:3]:
        label = mirror.replace("https://", "") if mirror else "GitHub直连"
        clone_url = build_proxy_url(mirror, official_git)
        cmd = ["git", "clone", "--progress"]
        if shallow:
            cmd.extend(["--depth", "1"])
        cmd.extend([clone_url, str(target_dir)])

        speed_note = fmt_speed(est_speed) if est_speed > 1000 else "可用"
        print(f"[+] 使用节点 {label} (实测 {speed_note}) 开始{'浅' if shallow else '完整'}克隆...")
        t0 = time.perf_counter()
        proc = subprocess.run(cmd)
        if proc.returncode == 0:
            # 还原官方 origin，避免后续 git pull/push 误走公共镜像
            subprocess.run(
                ["git", "-C", str(target_dir), "remote", "set-url", "origin", official_git],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            dt = time.perf_counter() - t0
            print(f"[✓] 克隆完成! 耗时 {dt:.2f}s | 保存目录: {target_dir}")
            print(f"[+] 已自动将 origin 还原为官方地址: {official_git}")
            return True

        print(f"[!] 节点 {label} 克隆失败，自动切换下一个节点...")
        if target_dir.exists():
            shutil.rmtree(target_dir, ignore_errors=True)

    return False


# =============================================================================
# 交互与任务调度逻辑
# =============================================================================

def handle_release_download(
    owner: str,
    repo: str,
    release_data: dict,
    out_dir: Path,
    mirrors: list[str],
    auto_primary: bool = False,
) -> None:
    tag = release_data.get("tag_name", "latest")
    assets = release_data.get("assets", [])
    if not assets:
        print(f"[!] Release ({tag}) 没有可下载的附件，可改选下载源码 ZIP。")
        return

    sha_map = fetch_release_sha256_map(assets, mirrors)

    if auto_primary:
        primary = pick_primary_asset(assets)
        if not primary:
            return
        fname = sanitize_filename(primary["name"])
        download_file_smart(
            primary["browser_download_url"],
            out_dir / fname,
            mirrors,
            expected_sha256=sha_map.get(fname.lower()),
        )
        return

    print(f"\nRelease [{tag}] 附件列表:")
    for idx, asset in enumerate(assets, 1):
        print(f"  [{idx}] {asset['name']}  ({fmt_size(asset.get('size', 0))})")
    print("  [A] 下载全部附件")

    choice = input("请输入序号（可逗号分隔，如 1,2，直接回车下载主文件）: ").strip()
    if not choice:
        selected_assets = [pick_primary_asset(assets)]
    elif choice.lower() == "a":
        selected_assets = assets
    else:
        selected_assets = []
        for token in re.split(r"[,，\s]+", choice):
            if token.isdigit():
                idx = int(token)
                if 1 <= idx <= len(assets):
                    selected_assets.append(assets[idx - 1])

    for asset in selected_assets:
        if not asset:
            continue
        fname = sanitize_filename(asset["name"])
        print(f"\n--- 开始下载: {fname} ---")
        download_file_smart(
            asset["browser_download_url"],
            out_dir / fname,
            mirrors,
            expected_sha256=sha_map.get(fname.lower()),
        )


def handle_url(
    raw_input: str,
    out_dir: Path,
    mirrors: list[str],
    cli_mode: str | None = None,
) -> None:
    info = parse_github_url(raw_input)
    kind = info["kind"]

    if kind == "empty":
        return
    if kind == "invalid":
        print(f"[错误] 无法识别的链接: {raw_input}")
        return

    # 1. 直链文件（Release 附件 / Raw / Blob / Archive / 普通 URL）
    if kind == "direct_file":
        fname = info["filename"]
        print(f"\n[+] 识别为文件直链: {info['url']}")
        download_file_smart(
            info["url"],
            out_dir / fname,
            mirrors,
            use_mirrors=info.get("is_github", True),
        )
        return

    owner = info["owner"]
    repo = info["repo"]

    # 2. Release 页面
    if kind == "release_page":
        tag = info.get("tag")
        api_path = (
            f"/repos/{owner}/{repo}/releases/tags/{tag}"
            if tag
            else f"/repos/{owner}/{repo}/releases/latest"
        )
        print(f"\n[*] 正在获取 {owner}/{repo} 的 Release 信息...")
        rel = fetch_github_api(api_path)
        if not rel or not isinstance(rel, dict) or not rel.get("assets"):
            rels = fetch_github_api(f"/repos/{owner}/{repo}/releases")
            rel = rels[0] if (isinstance(rels, list) and rels) else None
        if not rel:
            print("[!] 未找到可用 Release。")
            return
        handle_release_download(
            owner, repo, rel, out_dir, mirrors, auto_primary=(cli_mode == "release")
        )
        return

    # 3. 仓库主页或 .git 链接
    print(f"\n[*] 正在获取仓库信息: {owner}/{repo} ...")
    repo_meta = fetch_github_api(f"/repos/{owner}/{repo}")
    default_branch = info.get("branch") or (
        repo_meta.get("default_branch") if isinstance(repo_meta, dict) else "main"
    )
    repo_size_kb = repo_meta.get("size", 0) if isinstance(repo_meta, dict) else 0
    desc = (repo_meta.get("description") or "").strip() if isinstance(repo_meta, dict) else ""

    latest_rel = fetch_github_api(f"/repos/{owner}/{repo}/releases/latest")
    if not isinstance(latest_rel, dict) or not latest_rel.get("assets"):
        rels = fetch_github_api(f"/repos/{owner}/{repo}/releases")
        latest_rel = rels[0] if (isinstance(rels, list) and rels) else None
    primary_asset = pick_primary_asset(latest_rel.get("assets", [])) if latest_rel else None

    size_hint = f", 仓库约 {fmt_size(repo_size_kb * 1024)}" if repo_size_kb else ""
    print(f"[+] 仓库: {owner}/{repo} (分支: {default_branch}{size_hint})")
    if desc:
        print(f"[+] 简介: {desc}")

    # 非交互命令行指定模式
    if cli_mode:
        if cli_mode == "release" and latest_rel:
            handle_release_download(owner, repo, latest_rel, out_dir, mirrors, auto_primary=True)
        elif cli_mode == "zip":
            zip_url = f"https://github.com/{owner}/{repo}/archive/refs/heads/{default_branch}.zip"
            download_file_smart(zip_url, out_dir / f"{repo}-{default_branch}.zip", mirrors)
        elif cli_mode == "clone":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=True, branch=default_branch)
        elif cli_mode == "clone-full":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=False, branch=default_branch)
        else:
            print(f"[错误] 未知模式或该仓库无 Release: {cli_mode}")
        return

    # 显式粘贴 .git 链接时优先默认浅克隆
    if info.get("explicit_git"):
        print("\n请选择操作 (直接回车默认 [1]):")
        print("  [1] Git 浅克隆 (--depth 1，体积最小速度最快)")
        print("  [2] Git 完整克隆 (含完整提交历史)")
        print(f"  [3] 下载源码 ZIP ({default_branch}.zip)")
        choice = input("选择 [1-3]: ").strip() or "1"
        if choice == "1":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=True, branch=default_branch)
        elif choice == "2":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=False, branch=default_branch)
        elif choice == "3":
            zip_url = f"https://github.com/{owner}/{repo}/archive/refs/heads/{default_branch}.zip"
            download_file_smart(zip_url, out_dir / f"{repo}-{default_branch}.zip", mirrors)
        return

    # 仓库主页智能菜单
    if primary_asset and latest_rel:
        tag = latest_rel.get("tag_name", "latest")
        n_assets = len(latest_rel.get("assets", []))
        print(f"[+] 检测到最新 Release: {tag} (共 {n_assets} 个附件)")
        print("\n请选择下载方式 (直接回车默认选 [1]):")
        print(
            f"  [1] 极速下载最新安装包: {primary_asset['name']} "
            f"({fmt_size(primary_asset.get('size', 0))}) [多节点并发]"
        )
        print(f"  [2] 查看/自选 Release 附件 (共 {n_assets} 个)")
        print(f"  [3] 下载仓库源码 ZIP ({repo}-{default_branch}.zip)")
        print("  [4] Git 浅克隆 (git clone --depth 1)")
        print("  [5] Git 完整克隆 (git clone)")
        choice = input("选择 [1-5]: ").strip() or "1"

        if choice == "1":
            handle_release_download(owner, repo, latest_rel, out_dir, mirrors, auto_primary=True)
        elif choice == "2":
            handle_release_download(owner, repo, latest_rel, out_dir, mirrors, auto_primary=False)
        elif choice == "3":
            zip_url = f"https://github.com/{owner}/{repo}/archive/refs/heads/{default_branch}.zip"
            download_file_smart(zip_url, out_dir / f"{repo}-{default_branch}.zip", mirrors)
        elif choice == "4":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=True, branch=default_branch)
        elif choice == "5":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=False, branch=default_branch)
        else:
            print("[!] 无效选项。")
    else:
        print("\n请选择下载方式 (直接回车默认选 [1]):")
        print(f"  [1] 下载仓库源码 ZIP ({repo}-{default_branch}.zip)")
        print("  [2] Git 浅克隆 (git clone --depth 1)")
        print("  [3] Git 完整克隆 (git clone)")
        choice = input("选择 [1-3]: ").strip() or "1"

        if choice == "1":
            zip_url = f"https://github.com/{owner}/{repo}/archive/refs/heads/{default_branch}.zip"
            download_file_smart(zip_url, out_dir / f"{repo}-{default_branch}.zip", mirrors)
        elif choice == "2":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=True, branch=default_branch)
        elif choice == "3":
            run_git_clone(owner, repo, out_dir, mirrors, shallow=False, branch=default_branch)
        else:
            print("[!] 无效选项。")


def print_banner(out_dir: Path, mirror_count: int) -> None:
    print("=" * 68)
    print(f"  {APP_TITLE}")
    print("  支持: 仓库主页 / Release安装包 / 源码ZIP / Raw文件 / git clone")
    print(f"  节点池: {mirror_count} 个加速镜像 (来源参考 MirrorHub: github.com/mihsian77/MirrorHub)")
    print(f"  保存目录: {out_dir}")
    print("  命令: 直接粘贴 GitHub 链接 | 输入 open 打开目录 | 输入 dir <路径> 改目录 | q 退出")
    print("  安全提示: 公共镜像仅用于公开仓库/文件下载，请勿用于私有仓库或含 Token 的链接")
    print("=" * 68)


def main() -> int:
    set_console_title(APP_TITLE)

    parser = argparse.ArgumentParser(description=APP_TITLE)
    parser.add_argument("url", nargs="?", help="直接指定要下载的 GitHub 链接")
    parser.add_argument("-o", "--out", default=str(DEFAULT_OUT_DIR), help="下载保存目录")
    parser.add_argument(
        "--mode",
        choices=["release", "zip", "clone", "clone-full"],
        default=None,
        help="非交互模式指定仓库下载方式",
    )
    parser.add_argument("--refresh", action="store_true", help="强制刷新在线镜像节点缓存")
    args = parser.parse_args()

    out_dir = Path(args.out).expanduser().resolve()
    mirrors = load_mirror_pool(force_refresh=args.refresh)

    # 命令行直接传 URL 模式
    if args.url:
        print_banner(out_dir, len(mirrors))
        handle_url(args.url, out_dir, mirrors, cli_mode=args.mode)
        return 0

    # 双击交互模式：循环粘贴链接
    print_banner(out_dir, len(mirrors))
    while True:
        try:
            raw = input("\n请粘贴 GitHub 链接 (直接回车或输入 q 退出): ").strip()
        except (EOFError, KeyboardInterrupt):
            print("\n再见!")
            break

        if not raw or raw.lower() in ("q", "quit", "exit"):
            break

        if raw.lower() == "open":
            out_dir.mkdir(parents=True, exist_ok=True)
            if os.name == "nt":
                os.startfile(str(out_dir))
            print(f"[+] 已打开目录: {out_dir}")
            continue

        if raw.lower() == "refresh":
            mirrors = load_mirror_pool(force_refresh=True)
            print(f"[+] 节点池已刷新，当前共 {len(mirrors)} 个节点。")
            continue

        if raw.lower().startswith("dir "):
            new_path = raw[4:].strip().strip('"').strip("'")
            if new_path:
                out_dir = Path(new_path).expanduser().resolve()
                print(f"[+] 保存目录已切换为: {out_dir}")
            continue

        handle_url(raw, out_dir, mirrors)

    return 0


if __name__ == "__main__":
    sys.exit(main())
