# GitHub Fast Download（GitHub 通用多节点加速下载器）

一款面向 Windows 10 / 11 的开源 GitHub 下载加速软件，提供 **原生 WebView2 桌面软件单文件 `.exe`** 与 **单文件 `.cmd` 脚本** 两个版本。双击打开、直接粘贴任意 GitHub 链接即可全速下载，解决国内直连 GitHub 速度仅 100–200 KB/s 的痛点。

## 功能特性

- **原生桌面软件体验（`.exe` 单文件）**：
  - 基于 .NET 11 + Win11 WebView2 构建的自包含单文件（**免装 .NET、免装 Python**），双击即打开无控制台弹窗的圆角桌面界面；同时保留完整命令行参数支持。
  - **实时传输遥测**：并排展示「实时速率」与「平均速率（开始至今）」，配以双曲线速率趋势图、16 槽位分块并发矩阵与单节点带宽贡献条。
  - **多视图工作台**：下载中心、镜像节点测速池、本地下载历史记录、偏好设置（并发策略 / 剪贴板监听 / 自动 SHA-256 / 浅色与深色主题）。
- **v3.1 IDM 式动态二分窃取引擎**：
  - **32 路独立 HTTP/1.1 TCP 并发**：避免 HTTP/2 单连接拥塞窗口复用限制，充分跑满本地下行宽带理论速度。
  - **零合并直写 + 动态二分窃取**：初始按连续大分段切分，空闲高速连接自动将剩余最大未完成分段拦腰二分接手，**零重复流量浪费**、无需下载后再合并拷贝。
  - **1 秒级快筛竞速与速率缓存**：自动从 [MirrorHub](https://github.com/mihsian77/MirrorHub) 拉取并缓存可用镜像节点，结合 15 分钟本地测速缓存优先压测高优线路。
- **GitHub 全类型链接智能识别**：
  - 仓库主页（自动识别默认分支与最新 Release，跨平台项目自动优选 Windows x64 `.exe` / 安装包）
  - Release 页面（`/releases`、`/releases/latest`、`/releases/tag/...`）与 Release 附件直链
  - 源码 Archive 压缩包（`/archive/...zip`）
  - 单文件 `blob` 页面（自动转 `raw.githubusercontent.com`）与 `raw` 直链
  - `.git` 克隆链接、整句 `git clone https://...` 命令、`owner/repo` 简写，克隆结束后自动将 `origin` 还原为官方地址。
- **自动完整性校验**：优先读取 GitHub Release API 原生 `asset.digest` 与 `SHA256SUMS.txt`，落盘后自动校验 SHA-256。

## 实测对比

在同一台机器、同一网络环境下实测对比：

| 测试仓库 / 链接 | 文件 / 体积 | GitHub 直连 | v3.1 `.exe` 实测 | 校验结果 |
| :--- | :--- | :---: | :---: | :--- |
| `whalegirl12/whale_girl` | `whale-girl-4.3.1-setup.exe` (183.01 MB) | 0.12–0.16 MB/s | **均速 17.69 MB/s（峰值 52.89 MB/s，耗时 10.35s）** | `SHA256SUMS.txt` 校验通过 |
| `yt-dlp/yt-dlp` | `yt-dlp.exe` (22.58 MB，24 附件自动优选) | ~0.16 MB/s | **均速 8.14–10.00 MB/s（峰值 21.88 MB/s，耗时 2.26–2.77s）** | 原生 `asset.digest` 校验通过 |
| `whalegirl12/whale_girl` | 源码 `whale_girl-main.zip` (43.78 MB) | ~0.16 MB/s | **均速 8.58 MB/s（耗时 5.10s）** | ZIP 完整性校验通过 |
| `whalegirl12/whale_girl` | `git clone --depth 1` (43.00 MiB) | ~0.20 MB/s | **9.99 MiB/s（耗时 7.23s）** | 自动还原官方 `origin` |
| `shimu-huang666/github-fast-download` (`blob`) | `README.md` (4.76 KB) | ~1.5s | **0.20s 完整落盘** | 字节完整 |

> 实际速度取决于本地宽带带宽与当下公共镜像节点负载；在百兆及以上宽带环境下通常可稳定跑满下行带宽。

## 快速开始

### 1. 直接下载使用（推荐）

前往 [Releases](https://github.com/shimu-huang666/github-fast-download/releases) 下载 `GitHub-Fast-Download.exe`，双击打开桌面软件界面，粘贴任意 GitHub 链接即可。

### 2. 命令行调用（保留兼容）

```powershell
# 自动下载最新 Release 主安装包
.\GitHub-Fast-Download.exe https://github.com/owner/repo --mode release

# 下载仓库源码 ZIP
.\GitHub-Fast-Download.exe https://github.com/owner/repo --mode zip -o D:\Downloads

# 加速浅克隆仓库（需要本机已安装 git）
.\GitHub-Fast-Download.exe https://github.com/owner/repo --mode clone
```

### 3. 从源码编译

需要安装 [.NET 11 SDK](https://dotnet.microsoft.com/)：

```powershell
dotnet publish src/GitHubFastDownload.csproj -c Release -r win-x64 --self-contained true -o src/publish
```

生成的独立单文件位于 `src/publish/GitHub-Fast-Download.exe`。

## 安全提示

- 第三方公共加速镜像**仅适用于公开仓库与公开 Release / 文件下载**。
- 请勿通过公共镜像下载私有仓库，或粘贴包含 Personal Access Token、账号密码等敏感凭据的链接。
- 未签名的 `.exe` 在其他电脑首次双击时可能触发 Windows SmartScreen 提示，点击「更多信息 → 仍要运行」即可，也可以通过本仓库源码或 GitHub Actions 构建产物自行核对 `SHA256SUMS.txt`。

## 致谢与许可

- 在线可用加速节点列表参考 [MirrorHub](https://github.com/mihsian77/MirrorHub)（MIT License），在此致谢项目维护者与所有公益镜像提供者。
- 本项目采用 [MIT License](LICENSE) 开源。
