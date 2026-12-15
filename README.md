# GitHub Fast Download（GitHub 通用多节点加速下载器）

一款面向 Windows 的开源 GitHub 下载加速工具，提供 **原生独立单文件 `.exe`** 与 **单文件 `.cmd`** 两个版本。双击打开、直接粘贴任意 GitHub 链接即可全速下载，解决国内直连 GitHub 速度仅 100–200 KB/s 的痛点。

## 功能特性

- **开箱即用**：
  - `GitHub-Fast-Download.exe`（约 12 MB）：基于 .NET 11 编译的自包含单文件，**免装 .NET、免装 Python**，兼容 Win11 / Win10 64 位，双击秒开。
  - `GitHub-Fast-Download.cmd`：纯标准库单文件批处理脚本，需本机已安装 Python 3。
- **GitHub 全类型链接智能识别**：
  - 仓库主页（自动识别默认分支与最新 Release 安装包，提供交互菜单一键选下安装包 / 源码 ZIP / `git clone`）
  - Release 页面（`/releases`、`/releases/latest`、`/releases/tag/...`）与 Release 附件直链
  - 源码 Archive 压缩包（`/archive/...zip`）
  - 单文件 `blob` 页面（自动转 `raw.githubusercontent.com`）与 `raw` 直链
  - `.git` 克隆链接、整句 `git clone https://...` 命令、`owner/repo` 简写，以及自动剥离旧代理前缀
- **多节点并发大分块引擎（实测 13+ MB/s）**：
  - 自动从 [MirrorHub](https://github.com/mihsian77/MirrorHub) 拉取并缓存最新可用镜像节点，同时内置高可用兜底节点池。
  - **两阶段稳态测速**：先并发 64 KB 探活淘汰失效/错误页节点，再对低延迟前 10 个节点跳过 256 KB TCP 慢启动预热做 4 路稳态测速，精准锁定高速领跑节点。
  - **12 MB 大分块 + HTTP/2 / Keep-Alive + 尾部对冲（Tail Hedging）**：充分拉满 TCP 拥塞窗口，避免小分块反复 TTFB 往返；尾部慢分块自动由空闲高速节点抢跑，不卡 99%。
  - **完整性校验**：支持 Release 附带的 `SHA256SUMS.txt` 自动校验；`git clone` 完成后自动将 `origin` 还原为官方 GitHub 地址。

## 实测对比

以公开仓库 `https://github.com/whalegirl12/whale_girl` 为例（同一网络环境实测）：

| 下载场景 | 文件体积 | GitHub 直连 | 本工具实测（`.exe` 版） | 校验结果 |
| :--- | :---: | :---: | :---: | :--- |
| Release 安装包 (`whale-girl-4.3.1-setup.exe`) | 183.01 MB | 0.12–0.16 MB/s | **平均 13.06 MB/s（峰值 37.99 MB/s，耗时 14.01s）** | 官方 SHA256 自动校验通过 |
| 源码压缩包 (`whale_girl-main.zip`) | 43.78 MB | ~0.16 MB/s | **平均 5.12–8.58 MB/s（耗时 5–8s）** | ZIP 完整性校验通过 |
| Git 浅克隆 (`git clone --depth 1`) | 43.00 MiB | ~0.20 MB/s | **9.99 MiB/s（耗时 7.23s）** | 自动还原官方 `origin` |

> 实际速度取决于本地宽带带宽与当下公共镜像节点负载；在百兆及以上宽带环境下通常可稳定跑满下行带宽。

## 快速开始

### 1. 直接下载使用（推荐）

前往 [Releases](https://github.com/shimu-huang666/github-fast-download/releases) 下载 `GitHub-Fast-Download.exe`，双击打开后粘贴任意 GitHub 链接回车即可。

窗口内常用快捷命令：
- 直接粘贴链接：开始识别并加速下载（默认保存至程序同目录的 `downloads` 文件夹）
- `open`：在资源管理器中打开保存目录
- `dir D:\Downloads`：切换保存目录
- `refresh`：强制刷新在线镜像节点缓存
- `q` 或直接回车：退出程序（下载中途按 `Ctrl+C` 仅取消当前任务，不关闭窗口）

### 2. 命令行调用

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
