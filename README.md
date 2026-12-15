# GitHub Fast Download

<div align="center">

**面向 Windows 10 / 11 的开源 GitHub 多镜像高速下载器**

集成 **原生 WebView2 桌面端（单文件 `.exe`）**、**脚本化命令行模式** 与 **轻量 `.cmd` 版本**，通过 v3.1 动态二分并发引擎跑满本地下行带宽。

[![Release](https://img.shields.io/github/v/release/shimu-huang666/github-fast-download?style=flat-square&color=0969da)](https://github.com/shimu-huang666/github-fast-download/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20x64-0078d4?style=flat-square)](https://github.com/shimu-huang666/github-fast-download/releases)
[![Runtime](https://img.shields.io/badge/.NET-11%20Self--Contained-512bd4?style=flat-square)](src/GitHubFastDownload.csproj)
[![License](https://img.shields.io/badge/License-MIT-2ea043?style=flat-square)](LICENSE)

[核心特性](#核心特性) • [架构与加速原理](#架构与加速原理) • [性能实测](#性能实测) • [版本对比](#版本对比) • [快速开始](#快速开始) • [安全与隐私](#安全与隐私)

</div>

---

## 项目简介

在国内网络环境下直连 GitHub 下载 Release 安装包、源码压缩包或克隆仓库时，单连接速率常常受限于 100–200 KB/s，且易出现断流超时。

**GitHub Fast Download** 提供开箱即用的双形态解决方案：
- **桌面端单文件 `.exe`**：基于 .NET 11 与 Windows 11 WebView2 构建的自包含独立可执行文件，**免装 .NET、免装 Python**，双击即启动无控制台弹窗的现代化桌面界面；传入命令行参数时自动附着终端运行，兼顾自动化脚本场景。
- **单文件 `.cmd`**：仅 60 余 KB 的轻量批处理 + 内嵌 Python 引擎脚本，适合已有 Python 环境的极简用户或服务器/受限场景。

---

## 核心特性

### 1. 原生桌面工作台（`.exe`）
- **Win11 原生交互体验**：无边框圆角窗口、系统级窗口拖拽/缩放，支持 **浅色 / 深色** 双主题一键切换。
- **实时双指标遥测**：并排监控 **实时速率** 与 **平均速率（开始至今）**，内置双曲线 Canvas 实时速率走势图、16 槽位并发分片矩阵与各镜像节点带宽贡献占比条。
- **多视图管理**：集成「下载中心」「镜像测速池」「本地下载历史」「偏好设置（并发策略、剪贴板监听、自动 SHA-256 校验、默认保存目录）」四个工作台视图。

### 2. v3.1 IDM 式动态二分并发引擎
- **32 路独立 HTTP/1.1 TCP 并发**：显式禁用 HTTP/2 多路复用，避免多个 Range 请求共用单一 TCP 拥塞窗口（CWND），充分榨干多镜像并行吞吐能力。
- **零合并直写与动态二分窃取**：大文件先切分为连续大分片；任一高速连接率先完成当前分片后，自动将剩余未完成量最大的分片「拦腰二分」接手，实现 **0% 重复流量浪费** 与 **零临时文件合并拷贝**。
- **1 秒级快筛竞速与本地测速缓存**：从 [MirrorHub](https://github.com/mihsian77/MirrorHub) 拉取并维护可用节点池，1 秒并发探活优选高吞吐节点，并保留 15 分钟本地测速缓存以加速连续任务。

### 3. 全类型 GitHub 链接智能识别
| 输入类型 | 示例格式 | 默认解析策略 |
| :--- | :--- | :--- |
| 仓库主页 / 简写 | `https://github.com/owner/repo` 或 `owner/repo` | 自动探测默认分支与最新 Release，提供主程序 / 源码 ZIP / Git 克隆操作 |
| Release 页面 / 标签 | `.../releases`、`.../releases/latest`、`.../releases/tag/v1.0.0` | 拉取附件列表，**多平台仓库自动按系统架构评分优选 Windows x64 安装包** |
| Release / Raw 直链 | `.../releases/download/...`、`raw.githubusercontent.com/...` | 直接进入多节点并发加速或快速直下 |
| 单文件页面 (`blob`) | `https://github.com/owner/repo/blob/main/README.md` | 自动转换为 `raw` 地址并优选高速节点 |
| 源码归档 (`archive`) | `https://github.com/owner/repo/archive/refs/heads/main.zip` | 自动识别完整命名并通过多镜像并发下载 |
| Git 克隆链接 / 命令 | `.../repo.git` 或 `git clone https://github.com/owner/repo` | 经镜像执行浅克隆 / 全量克隆，完成后 **自动将 `origin` 还原为官方地址** |

### 4. 自动完整性校验
- **原生 Digest 优先**：自动读取 GitHub Release API 返回的 `asset.digest` 字段。
- **校验清单兜底**：同步解析同版本发布的 `SHA256SUMS.txt` 等校验文件，文件落盘后自动比对 SHA-256 摘要，确保分发安全无篡改。

---

## 架构与加速原理

```text
GitHub 链接输入
   │
   ▼
[UrlParser 智能解析] ──► 识别直链 / Release / 源码 ZIP / Blob / Git 克隆
   │
   ▼
[MirrorPool 节点池] ──► 读取本地 15min 测速缓存 + 1s 并发竞速快筛 Top 节点
   │
   ▼
[v3.1 下载引擎]
   ├─► 32 路独立 HTTP/1.1 TCP Socket（规避 HTTP/2 单连接 CWND 限制）
   ├─► IDM 动态二分窃取（空闲连接切半接管最大剩余分片，0% 流量浪费）
   └─► RandomAccess.Write 偏移直写（直接落盘目标文件，无需合并）
   │
   ▼
[完整性校验] ──► 比对 asset.digest / SHA256SUMS.txt 或 ZIP 文件头完整性
```

---

## 性能实测

> **测试声明**：以下数据均在同一台 Windows 11 主机、同一国内家庭宽带网络环境下实测获得，仅用于展示不同文件规模与任务类型的加速特征，不包含任何第三方具体项目名称。实际速率受本地签约带宽、运营商国际出口路由及公共镜像实时负载影响。

| 测试场景 | 样本特征 | GitHub 直连速率 | `.exe` v3.1 实测 | `.cmd` v3.1 实测 | 完整性校验 |
| :--- | :--- | :---: | :---: | :---: | :--- |
| **大型 Release 安装包** | 单文件约 183 MB | 0.12–0.16 MB/s | **平均 17.69 MB/s**（峰值 52.89 MB/s，耗时 10.35s） | **平均 14.16 MB/s**（峰值 42.08 MB/s，耗时 12.92s） | `SHA256SUMS.txt` 校验通过，0% 重复流量 |
| **跨平台 Release 二进制** | 单文件约 22.6 MB（24 附件自动优选 Windows x64） | ~0.16 MB/s | **平均 8.14–10.00 MB/s**（峰值 21.88 MB/s，耗时 2.26–2.77s） | — | 原生 `asset.digest` SHA-256 校验通过 |
| **仓库源码归档** | `.zip` 压缩包约 43.8 MB | ~0.16 MB/s | **平均 8.58 MB/s**（耗时 5.10s） | — | ZIP 结构完整性校验通过 |
| **Git 浅克隆** | `--depth 1` 约 43 MiB | ~0.20 MB/s | **9.99 MiB/s**（耗时 7.23s） | — | 克隆完成自动还原官方 `origin` |
| **单文件 Blob / Raw** | 纯文本约 5 KB | ~1.50s | **0.20s 完成落盘** | — | 字节完整一致 |

---

## 版本对比

| 对比维度 | `GitHub-Fast-Download.exe` | `GitHub-Fast-Download.cmd` |
| :--- | :--- | :--- |
| **运行环境要求** | **零额外依赖**（自包含 .NET 11 + 系统内置 WebView2） | 需要本机已安装 **Python 3.8+**（及终端环境） |
| **交互界面** | Win11 原生圆角桌面 GUI + 命令行双模 | 纯命令行交互 |
| **并发与调度引擎** | v3.1 C# 原生异步引擎（32 路独立 HTTP/1.1 + `RandomAccess` 直写） | v3.1 Python 多线程引擎 |
| **可视化遥测** | 实时/平均双曲线图、16 槽位分片矩阵、节点贡献条、测速池、历史管理 | 终端实时进度条与速率文本输出 |
| **适用人群** | 绝大多数 Windows 10 / 11 桌面用户与自动化脚本 | 轻量绿色脚本偏好者、无 GUI 需求环境 |

---

## 快速开始

### 方式一：使用独立 `.exe`（推荐）

1. 前往本仓库 [Releases 页面](https://github.com/shimu-huang666/github-fast-download/releases) 下载最新版本的 `GitHub-Fast-Download.exe`。
2. **桌面模式**：直接双击运行 `GitHub-Fast-Download.exe`，在界面中粘贴任意 GitHub 链接即可开始下载。
3. **命令行模式**：在 PowerShell / CMD 中传入参数直接调用：

```powershell
# 查看命令行用法
.\GitHub-Fast-Download.exe --help

# 下载仓库最新 Release（自动优选 Windows x64 主附件）
.\GitHub-Fast-Download.exe https://github.com/owner/repo --mode release

# 下载仓库源码 ZIP 到指定目录
.\GitHub-Fast-Download.exe https://github.com/owner/repo --mode zip -o D:\Downloads

# 加速浅克隆仓库（需要本机已安装 Git）
.\GitHub-Fast-Download.exe https://github.com/owner/repo --mode clone

# 强制刷新本地镜像测速缓存并下载指定文件
.\GitHub-Fast-Download.exe https://github.com/owner/repo/releases/download/v1.0.0/app-win-x64.exe --refresh
```

> 支持 `--mode` 取值：`release`、`zip`、`clone`、`clone-full`。

### 方式二：使用单文件 `.cmd`

1. 确保本机已安装 Python 3.8+ 并加入 `PATH`。
2. 下载仓库根目录的 [`GitHub-Fast-Download.cmd`](GitHub-Fast-Download.cmd)，双击运行或直接拖入/粘贴 GitHub 链接。

### 方式三：从源码构建

构建自包含单文件需要安装 [.NET 11 SDK](https://dotnet.microsoft.com/)（Windows x64）：

```powershell
git clone https://github.com/shimu-huang666/github-fast-download.git
cd github-fast-download

dotnet publish src/GitHubFastDownload.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -o src/publish
```

构建产物位于 `src/publish/GitHub-Fast-Download.exe`。

---

## 项目结构

```text
github-fast-download/
├── .github/workflows/
│   └── release.yml                 # GitHub Actions 自动构建、生成 SHA256SUMS 并发布 Release
├── src/
│   ├── ui/                         # 嵌入 .exe 的 WebView2 前端资源
│   │   ├── index.html              # 工作台页面结构
│   │   ├── styles.css              # Light / Dark 主题与组件样式
│   │   └── app.js                  # 前后端桥接、速率曲线与分片矩阵渲染
│   ├── GitHubFastDownload.csproj   # .NET 11 WinExe 单文件项目配置（含 WebView2）
│   ├── Program.cs                  # 入口分发（无参启动 GUI / 带参附着父终端 CLI）
│   ├── DesktopWindow.cs            # Win11 无边框圆角 WebView2 宿主窗口与消息桥
│   ├── DownloadEngine.cs           # v3.1 IDM 动态二分窃取引擎与 SHA-256 校验
│   ├── MirrorPool.cs               # MirrorHub 节点拉取、1s 竞速与 Windows x64 资产评分
│   ├── GitHubUrlParser.cs          # GitHub 全类型链接与 Git 命令解析器
│   └── Models.cs                   # 数据模型与实时遥测状态定义
├── GitHub-Fast-Download.cmd        # 单文件 Python v3.1 加速脚本
├── LICENSE                         # MIT 开源许可证
└── README.md                       # 项目说明文档
```

---

## 安全与隐私

- **仅用于公开资源**：所有加速镜像均属于第三方公益反代节点，**切勿**用于私有仓库下载，也**切勿**粘贴包含 Personal Access Token（PAT）、SSH 凭据或账号密码的 URL。
- **SmartScreen 提示说明**：由于未购买商业代码签名证书，新构建的 `.exe` 在部分电脑首次运行时可能触发 Windows SmartScreen 拦截，点击「更多信息 → 仍要运行」即可。
- **可验证构建**：每个 Release 均由 [`.github/workflows/release.yml`](.github/workflows/release.yml) 在 GitHub 官方 Runner 上自动编译生成并附带 `SHA256SUMS.txt`，可随时核对文件哈希或自行从源码编译。

---

## 致谢与开源协议

- **节点池来源致谢**：在线加速节点列表参考 [MirrorHub](https://github.com/mihsian77/MirrorHub)（MIT License），在此诚挚感谢 MirrorHub 维护者及所有公益加速镜像提供方。
- **开源协议**：本项目基于 [MIT License](LICENSE) 开源。
