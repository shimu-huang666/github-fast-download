/* ============================================================================
   GitHub Fast Download — 前端交互逻辑与 WebView2 桥接层
   - 嵌入 WebView2 时自动对接真实 C# DownloadEngine
   - 浏览器直接打开时自动进入真实感交互预览模式，便于验收界面与交互流程
   ============================================================================ */

(() => {
  const IS_WEBVIEW = Boolean(window.chrome && window.chrome.webview);
  if (IS_WEBVIEW) {
    document.body.classList.add("is-webview");
  }

  const NODE_COLORS = ["#0F6CBD", "#0D9488", "#4F46E5", "#D97706", "#64748B"];
  const NODE_COLORS_DARK = ["#4DA3FF", "#2DD4BF", "#818CF8", "#F59E0B", "#94A3B8"];

  // 应用状态
  const state = {
    theme: "light",
    saveDir: "D:\\Downloads\\GitHub-Fast-Download",
    resolved: null,
    selectedMode: "release",
    selectedAssetIndex: 0,
    transfer: null,
    speedHistory: [],
    avgSpeedHistory: [],
    totalMirrors: 39,
    mirrors: IS_WEBVIEW ? [] : [
      { host: "gh.idayer.com", caps: ["Release", "ZIP", "Clone"], latency: 68, speed: 7.49, status: "online" },
      { host: "fastfile.asfd.cn", caps: ["Release", "ZIP", "Clone"], latency: 84, speed: 4.48, status: "online" },
      { host: "gh.linkseek.net.cn", caps: ["Release", "ZIP", "Clone"], latency: 92, speed: 3.09, status: "online" },
      { host: "github.mlmle.cn", caps: ["Release", "ZIP", "Clone"], latency: 105, speed: 2.51, status: "online" },
      { host: "edgeone.gh-proxy.org", caps: ["Release", "ZIP", "Clone", "API"], latency: 76, speed: 1.72, status: "online" },
      { host: "v6.gh-proxy.org", caps: ["Release", "ZIP", "Clone", "API"], latency: 62, speed: 1.24, status: "online" },
      { host: "ghfast.top", caps: ["Release", "ZIP", "Clone"], latency: 118, speed: 0.96, status: "online" },
      { host: "github.cnxiaobai.com", caps: ["Release", "ZIP", "Clone"], latency: 134, speed: 0.78, status: "online" }
    ],
    history: IS_WEBVIEW ? [] : [
      {
        name: "whale-girl-4.3.1-setup.exe",
        repo: "whalegirl12/whale_girl",
        sizeBytes: 191898894,
        avgSpeedBps: 13.06 * 1024 * 1024,
        elapsedSec: 14.01,
        sha256: "3d6b110fb648ad67f98c12a0e32d11a98c72a418f3d28091b7c4a9e120f5b4a1",
        timeLabel: "今天 15:01",
        path: "D:\\Downloads\\GitHub-Fast-Download\\whale-girl-4.3.1-setup.exe",
        url: "https://github.com/whalegirl12/whale_girl/releases/download/windows-v4.3.1/whale-girl-4.3.1-setup.exe"
      },
      {
        name: "whale_girl-main.zip",
        repo: "whalegirl12/whale_girl",
        sizeBytes: 45901552,
        avgSpeedBps: 8.58 * 1024 * 1024,
        elapsedSec: 5.10,
        sha256: null,
        timeLabel: "今天 14:58",
        path: "D:\\Downloads\\GitHub-Fast-Download\\whale_girl-main.zip",
        url: "https://github.com/whalegirl12/whale_girl/archive/refs/heads/main.zip"
      }
    ]
  };

  let simTimer = null;

  // DOM 引用
  const $ = (id) => document.getElementById(id);
  const elUrlInput = $("urlInput");
  const elSaveDirDisplay = $("saveDirDisplay");
  const elSettingDirDesc = $("settingDirDesc");
  const elResolvePanel = $("resolvePanel");
  const elTransferBay = $("transferBay");
  const elEmptyWorkbench = $("emptyWorkbench");
  const elSpeedCanvas = $("speedCanvas");
  const elToast = $("toast");

  // ==========================================================================
  // 工具函数
  // ==========================================================================

  function fmtSize(bytes) {
    if (bytes < 0) return "未知";
    const units = ["B", "KB", "MB", "GB"];
    let val = bytes;
    let i = 0;
    while (val >= 1024 && i < units.length - 1) {
      val /= 1024;
      i++;
    }
    return i === 0 ? `${Math.round(val)} B` : `${val.toFixed(2)} ${units[i]}`;
  }

  function fmtSpeedParts(bps) {
    if (bps >= 1024 * 1024) {
      return { num: (bps / (1024 * 1024)).toFixed(2), unit: "MB/s" };
    }
    return { num: (bps / 1024).toFixed(1), unit: "KB/s" };
  }

  function fmtSpeed(bps) {
    const p = fmtSpeedParts(bps);
    return `${p.num} ${p.unit}`;
  }

  function fmtEta(sec) {
    if (!isFinite(sec) || sec <= 0 || sec > 99999) return "--";
    const s = Math.round(sec);
    if (s < 60) return `${s}s`;
    const m = Math.floor(s / 60);
    const rem = s % 60;
    return `${m}m${String(rem).padStart(2, "0")}s`;
  }

  let toastTimer = null;
  function showToast(msg) {
    elToast.textContent = msg;
    elToast.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => elToast.classList.remove("show"), 2200);
  }

  function currentPalette() {
    return state.theme === "dark" ? NODE_COLORS_DARK : NODE_COLORS;
  }

  // ==========================================================================
  // 桥接抽象：WebView2 真实后端 / 浏览器预览模拟
  // ==========================================================================

  const Bridge = {
    send(action, payload = {}) {
      if (IS_WEBVIEW) {
        window.chrome.webview.postMessage({ action, ...payload });
        return true;
      }
      return false;
    },

    resolveUrl(rawUrl) {
      if (this.send("resolveUrl", { url: rawUrl })) return;
      simulateResolve(rawUrl);
    },

    startDownload(opts) {
      if (this.send("startDownload", opts)) return;
      simulateDownload(opts);
    },

    cancelDownload() {
      if (this.send("cancelDownload")) return;
      stopSimulation(true);
    },

    chooseDir() {
      if (this.send("chooseDir")) return;
      const next = prompt("前端预览：输入要切换的保存目录", state.saveDir);
      if (next && next.trim()) {
        state.saveDir = next.trim();
        renderSaveDir();
        showToast("保存目录已更新");
      }
    },

    openDir(path) {
      if (this.send("openDir", { path: path || state.saveDir })) return;
      showToast(`预览模式：将打开目录 ${path || state.saveDir}`);
    },

    benchmarkMirrors() {
      if (this.send("benchmarkMirrors")) return;
      simulateMirrorBenchmark();
    },

    refreshMirrors() {
      if (this.send("refreshMirrors")) return;
      showToast("已从 MirrorHub 同步最新 39 个在线镜像");
      renderMirrors();
    }
  };

  if (IS_WEBVIEW) {
    window.chrome.webview.addEventListener("message", (evt) => {
      handleHostMessage(evt.data);
    });
  }

  function handleHostMessage(msg) {
    if (!msg || !msg.type) return;
    const d = msg.data || {};

    if (msg.type === "init") {
      if (d.saveDir) state.saveDir = d.saveDir;
      if (d.mirrors) state.mirrors = d.mirrors;
      if (typeof d.totalMirrors === "number") state.totalMirrors = d.totalMirrors;
      if (d.history) state.history = d.history;
      if (d.settings) {
        if (d.settings.theme) {
          state.theme = d.settings.theme;
          document.documentElement.setAttribute("data-theme", state.theme);
        }
        if (d.settings.concurrency) $("selectConcurrency").value = d.settings.concurrency;
        if (typeof d.settings.autoSha256 === "boolean") $("chkAutoSha").checked = d.settings.autoSha256;
        if (typeof d.settings.clipboardWatch === "boolean") $("chkClipboard").checked = d.settings.clipboardWatch;
        if (typeof d.settings.restoreOrigin === "boolean") $("chkRestoreOrigin").checked = d.settings.restoreOrigin;
      }
      renderSaveDir();
      renderMirrors();
      renderHistory();
    } else if (msg.type === "resolved") {
      const btn = $("btnResolve");
      btn.disabled = false;
      btn.textContent = "解析链接";
      applyResolvedData(d);
    } else if (msg.type === "transferStart") {
      elResolvePanel.hidden = true;
      state.speedHistory = [0];
      state.avgSpeedHistory = [0];
    } else if (msg.type === "transferUpdate") {
      if (d.status === "probing" || d.status === "downloading" || d.status === "hedging") {
        state.speedHistory.push((d.instSpeedBps || 0) / (1024 * 1024));
        state.avgSpeedHistory.push((d.avgSpeedBps || 0) / (1024 * 1024));
      }
      applyTransferSnapshot(d);
      if (d.status === "error" && d.errorMessage) {
        showToast(d.errorMessage);
      }
    } else if (msg.type === "mirrorsUpdated") {
      if (d.mirrors) state.mirrors = d.mirrors;
      if (typeof d.totalMirrors === "number") state.totalMirrors = d.totalMirrors;
      renderMirrors();
    } else if (msg.type === "historyUpdated") {
      if (d.history) state.history = d.history;
      renderHistory();
    } else if (msg.type === "saveDirUpdated") {
      if (d.saveDir) state.saveDir = d.saveDir;
      renderSaveDir();
    } else if (msg.type === "clipboardDetected" && d.url) {
      if (elUrlInput.value.trim() !== d.url) {
        elUrlInput.value = d.url;
        showToast("已从剪贴板填入 GitHub 链接，点击「解析链接」即可开始");
      }
    } else if (msg.type === "toast") {
      const btn = $("btnResolve");
      btn.disabled = false;
      btn.textContent = "解析链接";
      showToast(d.message || "");
    }
  }

  // ==========================================================================
  // 视图切换与主题切换
  // ==========================================================================

  document.querySelectorAll(".nav-item").forEach((btn) => {
    btn.addEventListener("click", () => {
      const target = btn.dataset.view;
      document.querySelectorAll(".nav-item").forEach((b) => b.classList.remove("active"));
      btn.classList.add("active");
      document.querySelectorAll(".view").forEach((v) => v.classList.remove("active"));
      $(`view-${target}`).classList.add("active");
      if (target === "downloads" && state.transfer) {
        requestAnimationFrame(drawSpeedChart);
      }
    });
  });

  function syncSettingsToHost() {
    Bridge.send("saveSettings", {
      concurrency: $("selectConcurrency").value,
      autoSha256: $("chkAutoSha").checked,
      clipboardWatch: $("chkClipboard").checked,
      restoreOrigin: $("chkRestoreOrigin").checked,
      theme: state.theme
    });
  }

  $("btnTheme").addEventListener("click", () => {
    state.theme = state.theme === "light" ? "dark" : "light";
    document.documentElement.setAttribute("data-theme", state.theme);
    syncSettingsToHost();
    drawSpeedChart();
    if (state.transfer) renderContrib(state.transfer);
  });

  ["selectConcurrency", "chkAutoSha", "chkClipboard", "chkRestoreOrigin"].forEach((id) => {
    $(id).addEventListener("change", () => {
      syncSettingsToHost();
      showToast("设置已保存");
    });
  });

  // 原生无边框窗口拖拽、双击最大化与控制按钮
  const elTitlebar = $("titlebar");
  elTitlebar.addEventListener("mousedown", (e) => {
    if (e.button !== 0 || e.target.closest("button")) return;
    Bridge.send("windowDrag");
  });
  elTitlebar.addEventListener("dblclick", (e) => {
    if (e.target.closest("button")) return;
    Bridge.send("windowMaximize");
  });

  $("btnWinMin").addEventListener("click", () => {
    if (!Bridge.send("windowMinimize")) showToast("桌面端窗口：最小化");
  });
  $("btnWinMax").addEventListener("click", () => {
    if (!Bridge.send("windowMaximize")) showToast("桌面端窗口：切换最大化");
  });
  $("btnWinClose").addEventListener("click", () => {
    if (!Bridge.send("windowClose")) showToast("桌面端窗口：关闭");
  });

  // 外部链接在 WebView2 中交由默认浏览器打开
  document.querySelectorAll('a[target="_blank"]').forEach((a) => {
    a.addEventListener("click", (e) => {
      if (IS_WEBVIEW) {
        e.preventDefault();
        Bridge.send("openExternal", { url: a.href });
      }
    });
  });

  // ==========================================================================
  // 链接输入与解析
  // ==========================================================================

  $("btnPaste").addEventListener("click", async () => {
    try {
      const text = await navigator.clipboard.readText();
      if (text) {
        elUrlInput.value = text.trim();
        elUrlInput.focus();
      } else {
        showToast("剪贴板为空");
      }
    } catch {
      elUrlInput.focus();
      showToast("请直接按 Ctrl+V 粘贴链接");
    }
  });

  function triggerResolve() {
    const raw = elUrlInput.value.trim();
    if (!raw) {
      showToast("请先粘贴 GitHub 链接");
      elUrlInput.focus();
      return;
    }
    if (IS_WEBVIEW) {
      const btn = $("btnResolve");
      btn.disabled = true;
      btn.textContent = "解析中...";
    }
    Bridge.resolveUrl(raw);
  }

  $("btnResolve").addEventListener("click", triggerResolve);
  elUrlInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") triggerResolve();
  });

  $("btnChooseDir").addEventListener("click", () => Bridge.chooseDir());
  $("btnSettingChooseDir").addEventListener("click", () => Bridge.chooseDir());
  $("btnOpenDir").addEventListener("click", () => Bridge.openDir());
  $("btnCloseResolve").addEventListener("click", () => {
    elResolvePanel.hidden = true;
    updateEmptyVisibility();
  });

  document.querySelectorAll("[data-sample]").forEach((btn) => {
    btn.addEventListener("click", () => {
      elUrlInput.value = btn.dataset.sample;
      triggerResolve();
    });
  });

  // 模式卡片切换
  document.querySelectorAll(".mode-card").forEach((card) => {
    card.addEventListener("click", () => {
      document.querySelectorAll(".mode-card").forEach((c) => {
        c.classList.remove("selected");
        c.setAttribute("aria-checked", "false");
      });
      card.classList.add("selected");
      card.setAttribute("aria-checked", "true");
      state.selectedMode = card.dataset.mode;
    });
  });

  // 展开/收起 Release 附件抽屉
  $("btnToggleAssets").addEventListener("click", () => {
    const list = $("assetsList");
    const expanded = list.hidden;
    list.hidden = !expanded;
    $("btnToggleAssets").setAttribute("aria-expanded", String(expanded));
  });

  $("btnStartDownload").addEventListener("click", () => {
    if (!state.resolved) return;
    Bridge.startDownload({
      url: state.resolved.url,
      mode: state.selectedMode,
      assetIndex: state.selectedAssetIndex,
      saveDir: state.saveDir
    });
  });

  $("btnCancelTransfer").addEventListener("click", () => Bridge.cancelDownload());
  $("btnRefreshMirrors").addEventListener("click", () => Bridge.refreshMirrors());
  $("btnBenchMirrors").addEventListener("click", () => Bridge.benchmarkMirrors());
  $("btnClearHistory").addEventListener("click", () => {
    state.history = [];
    Bridge.send("clearHistory");
    renderHistory();
    showToast("已清空历史记录");
  });

  // ==========================================================================
  // 渲染：解析面板 / 传输仪表台 / 波形图 / 分块矩阵 / 节点 / 历史
  // ==========================================================================

  function renderSaveDir() {
    elSaveDirDisplay.textContent = state.saveDir;
    elSettingDirDesc.textContent = state.saveDir;
  }

  function updateEmptyVisibility() {
    elEmptyWorkbench.hidden = !elResolvePanel.hidden || !elTransferBay.hidden;
  }

  function applyResolvedData(data) {
    state.resolved = data;
    state.selectedMode = data.defaultMode || "release";
    state.selectedAssetIndex = data.primaryAssetIndex || 0;

    if (data.kind === "direct_file") {
      elResolvePanel.hidden = true;
      Bridge.startDownload({
        url: data.url,
        mode: "direct",
        fileName: data.fileName,
        totalBytes: data.sizeBytes,
        saveDir: state.saveDir
      });
      return;
    }

    $("resolveRepoName").textContent = `${data.owner}/${data.repo}`;
    $("resolveRepoDesc").textContent = data.description || "公开 GitHub 仓库";
    $("resolveBranchTag").textContent = `分支 ${data.branch}`;
    $("resolveReleaseTag").textContent = data.releaseTag ? `Release ${data.releaseTag}` : "无 Release";
    $("resolveSizeTag").textContent = `仓库 ${fmtSize(data.repoSizeBytes)}`;

    const primary = data.assets[state.selectedAssetIndex];
    const releaseCard = document.querySelector('.mode-card[data-mode="release"]');
    const hasRelease = Boolean(primary);
    if (releaseCard) {
      releaseCard.hidden = !hasRelease;
    }
    if (!hasRelease && state.selectedMode === "release") {
      state.selectedMode = data.explicitGit ? "clone" : "zip";
    }

    $("modeReleaseSub").textContent = primary
      ? `${primary.name} (${fmtSize(primary.size)})`
      : "暂无 Release 附件";
    $("modeZipSub").textContent = `${data.repo}-${data.branch}.zip` +
      (data.zipEstimateBytes > 0 ? ` (约 ${fmtSize(data.zipEstimateBytes)})` : " (按默认分支打包)");
    $("resolveHint").textContent = hasRelease && data.hasSha256
      ? "检测到官方 SHA256SUMS.txt，下载完成后将自动校验完整性"
      : hasRelease
        ? "支持多节点并发大分块加速，下载完成后校验字节完整性"
        : "该仓库暂无 Release 附件，已默认选中源码 ZIP / Git 克隆";

    // 渲染附件列表
    const drawer = $("assetsDrawer");
    const list = $("assetsList");
    if (data.assets.length > 0) {
      drawer.hidden = false;
      $("assetsToggleLabel").textContent = `查看该 Release 全部 ${data.assets.length} 个附件`;
      list.innerHTML = "";
      data.assets.forEach((asset, idx) => {
        const row = document.createElement("div");
        row.className = `asset-row${idx === state.selectedAssetIndex ? " selected" : ""}`;
        row.innerHTML = `<span class="asset-name">${asset.name}</span><span class="asset-size tabular">${fmtSize(asset.size)}</span>`;
        row.addEventListener("click", () => {
          state.selectedAssetIndex = idx;
          state.selectedMode = "release";
          list.querySelectorAll(".asset-row").forEach((r, i) => r.classList.toggle("selected", i === idx));
          $("modeReleaseSub").textContent = `${asset.name} (${fmtSize(asset.size)})`;
          document.querySelectorAll(".mode-card").forEach((c) => {
            const isRel = c.dataset.mode === "release";
            c.classList.toggle("selected", isRel);
            c.setAttribute("aria-checked", String(isRel));
          });
        });
        list.appendChild(row);
      });
    } else {
      drawer.hidden = true;
    }

    document.querySelectorAll(".mode-card").forEach((c) => {
      const sel = c.dataset.mode === state.selectedMode;
      c.classList.toggle("selected", sel);
      c.setAttribute("aria-checked", String(sel));
    });

    elResolvePanel.hidden = false;
    updateEmptyVisibility();
  }

  function applyTransferSnapshot(tf) {
    state.transfer = tf;
    elTransferBay.hidden = false;
    updateEmptyVisibility();

    $("tfFileName").textContent = tf.fileName;

    const pill = $("tfStagePill");
    pill.textContent = tf.stageText;
    pill.className = "stage-pill" + (tf.status === "done" ? " done" : tf.status === "hedging" ? " warn" : "");

    const pct = tf.totalBytes > 0 ? Math.min(100, (tf.downloadedBytes / tf.totalBytes) * 100) : 0;
    $("tfTransferred").textContent = `${fmtSize(tf.downloadedBytes)} / ${fmtSize(tf.totalBytes)} (${pct.toFixed(1)}%)`;
    const elapsedEl = $("tfElapsed");
    if (tf.status === "done") {
      elapsedEl.hidden = true;
    } else {
      elapsedEl.hidden = false;
      elapsedEl.textContent = `已用 ${tf.elapsedSec.toFixed(1)}s`;
    }
    const threadsEl = $("tfThreads");
    if (tf.status === "done" || tf.status === "cancelled") {
      threadsEl.hidden = true;
    } else {
      threadsEl.hidden = false;
      threadsEl.textContent = `${tf.activeThreads} 并发连接`;
    }
    $("tfEta").textContent = tf.status === "done" ? `总耗时 ${tf.elapsedSec.toFixed(2)}s` : `剩余 ${fmtEta(tf.etaSec)}`;

    // 实时速率与从开始到当下时刻的累计平均速率并排更新
    const inst = fmtSpeedParts(tf.status === "done" ? tf.avgSpeedBps : tf.instSpeedBps);
    $("tfInstSpeed").textContent = inst.num;
    $("tfInstUnit").textContent = inst.unit;

    const avg = fmtSpeedParts(tf.avgSpeedBps);
    $("tfAvgHeroSpeed").textContent = avg.num;
    $("tfAvgHeroUnit").textContent = avg.unit;
    $("tfPeakLabel").textContent = `峰值 ${fmtSpeed(tf.peakSpeedBps)}`;

    const bar = $("tfProgressBar");
    bar.style.width = `${pct.toFixed(2)}%`;
    bar.classList.toggle("done", tf.status === "done");

    // 左侧边栏同步状态
    const dot = $("engineDot");
    const badge = $("navActiveBadge");
    if (tf.status === "done") {
      dot.className = "status-dot ok";
      $("engineStateLabel").textContent = "传输完成";
      $("sidebarSpeed").textContent = fmtSpeed(tf.avgSpeedBps);
      $("sidebarAvgSpeed").textContent = `全程平均 ${fmtSpeed(tf.avgSpeedBps)}`;
      badge.hidden = true;
    } else if (tf.status === "cancelled" || tf.status === "error") {
      dot.className = "status-dot";
      $("engineStateLabel").textContent = tf.status === "error" ? "传输失败" : "已取消";
      $("sidebarSpeed").textContent = "0.00 MB/s";
      $("sidebarAvgSpeed").textContent = `平均 ${fmtSpeed(tf.avgSpeedBps)}`;
      badge.hidden = true;
    } else {
      dot.className = "status-dot running";
      $("engineStateLabel").textContent = tf.stageText;
      $("sidebarSpeed").textContent = fmtSpeed(tf.instSpeedBps);
      $("sidebarAvgSpeed").textContent = `平均 ${fmtSpeed(tf.avgSpeedBps)}`;
      badge.hidden = false;
    }

    // 右侧操作按钮
    const controls = $("tfControls");
    if (tf.status === "done") {
      controls.innerHTML = "";
      if (tf.sha256) {
        const bSha = document.createElement("button");
        bSha.className = "btn-ghost btn-sm";
        bSha.textContent = "复制 SHA256";
        bSha.onclick = () => copyText(tf.sha256, "已复制 SHA256 校验值");
        controls.appendChild(bSha);
      }
      const bOpen = document.createElement("button");
      bOpen.className = "btn-primary btn-sm";
      bOpen.textContent = "打开文件夹";
      bOpen.onclick = () => Bridge.openDir(tf.savedPath || state.saveDir);
      controls.appendChild(bOpen);
    } else if (tf.status === "cancelled" || tf.status === "error") {
      controls.innerHTML = "";
      const bRetry = document.createElement("button");
      bRetry.className = "btn-primary btn-sm";
      bRetry.textContent = "重新下载";
      bRetry.onclick = () => $("btnStartDownload").click();
      controls.appendChild(bRetry);
    } else {
      if (!$("btnCancelTransfer")) {
        controls.innerHTML = `<button class="btn-danger-ghost btn-sm" id="btnCancelTransfer">取消下载</button>`;
        $("btnCancelTransfer").addEventListener("click", () => Bridge.cancelDownload());
      }
    }

    // 分块矩阵
    const chunkBlock = $("chunkBlock");
    if (tf.chunks && tf.chunks.length > 0) {
      chunkBlock.hidden = false;
      $("chunkMatrixTitle").textContent = `分块并发矩阵 (${tf.chunks.length} × ${fmtSize(tf.chunkSize)})`;
      renderChunkMatrix(tf.chunks);
    } else {
      chunkBlock.hidden = true;
    }

    // 节点贡献与 SHA 徽标
    renderContrib(tf);
    drawSpeedChart();
  }

  function renderChunkMatrix(chunks) {
    const grid = $("chunkGrid");
    if (grid.children.length !== chunks.length) {
      grid.innerHTML = "";
      chunks.forEach((_, i) => {
        const cell = document.createElement("div");
        cell.className = "chunk-cell";
        cell.innerHTML = `<div class="chunk-cell-fill"></div><span class="chunk-cell-num">${String(i + 1).padStart(2, "0")}</span>`;
        grid.appendChild(cell);
      });
    }

    chunks.forEach((c, i) => {
      const cell = grid.children[i];
      const fill = cell.firstElementChild;
      cell.className = `chunk-cell ${c.state}`;
      fill.style.width = `${Math.round(c.progress * 100)}%`;
      const stateText =
        c.state === "done" ? "已完成" :
        c.state === "hedged" ? "对冲抢跑中" :
        c.state === "active" ? "传输中" : "等待队列";
      cell.title = `分块 #${String(i + 1).padStart(2, "0")} | ${stateText}${c.node ? " | 节点: " + c.node : ""}`;
    });
  }

  function renderContrib(tf) {
    const shaEl = $("tfShaBanner");
    if (tf.shaVerified && tf.sha256) {
      shaEl.innerHTML = `<span class="sha-ok">SHA256 校验通过 ${tf.sha256.slice(0, 16)}...</span>`;
    } else if (tf.status === "verifying") {
      shaEl.textContent = "正在计算 SHA256 校验值...";
    } else {
      shaEl.textContent = "";
    }

    const bar = $("contribBar");
    const list = $("contribList");
    const palette = currentPalette();
    const entries = (tf.contributions || []).filter((e) => e.bytes > 0);
    const sum = entries.reduce((acc, e) => acc + e.bytes, 0) || 1;

    bar.innerHTML = entries
      .map((e, i) => `<div class="contrib-seg" style="width:${(e.bytes / sum) * 100}%;background:${palette[i % palette.length]}"></div>`)
      .join("");

    list.innerHTML = entries
      .map(
        (e, i) => `
          <span class="contrib-item tabular">
            <i class="contrib-dot" style="background:${palette[i % palette.length]}"></i>
            <span>${e.label}</span>
            <strong>${fmtSize(e.bytes)}</strong>
          </span>`
      )
      .join("");
  }

  function drawSpeedChart() {
    const canvas = elSpeedCanvas;
    if (!canvas) return;
    const rect = canvas.parentElement.getBoundingClientRect();
    if (rect.width < 10 || rect.height < 10) return;

    const dpr = window.devicePixelRatio || 1;
    canvas.width = Math.round(rect.width * dpr);
    canvas.height = Math.round(rect.height * dpr);
    const ctx = canvas.getContext("2d");
    ctx.scale(dpr, dpr);

    const w = rect.width;
    const h = rect.height;
    const padL = 8;
    const padR = 54;
    const padT = 12;
    const padB = 10;
    const plotW = w - padL - padR;
    const plotH = h - padT - padB;

    const styles = getComputedStyle(document.documentElement);
    const accent = styles.getPropertyValue("--accent").trim();
    const okColor = styles.getPropertyValue("--ok").trim();
    const border = styles.getPropertyValue("--border").trim();
    const inkMuted = styles.getPropertyValue("--ink-muted").trim();

    ctx.clearRect(0, 0, w, h);

    const pts = state.speedHistory;
    const avgPts = state.avgSpeedHistory;
    const maxObserved = pts.length ? Math.max(...pts, ...(avgPts.length ? avgPts : [0])) : 12;
    const maxY = Math.max(12, Math.ceil(maxObserved / 5) * 5);

    // 参考线（10 MB/s 目标线 + 顶部刻度线）
    const refVal = 10;
    const yRef = padT + plotH * (1 - refVal / maxY);
    ctx.save();
    ctx.strokeStyle = border;
    ctx.lineWidth = 1;
    ctx.setLineDash([4, 4]);
    ctx.beginPath();
    ctx.moveTo(padL, yRef);
    ctx.lineTo(padL + plotW, yRef);
    ctx.stroke();
    ctx.restore();

    ctx.fillStyle = inkMuted;
    ctx.font = '11px "Segoe UI Variable", sans-serif';
    ctx.textAlign = "right";
    ctx.fillText(`${maxY} MB/s`, w - 6, padT + 4);
    ctx.fillText("10 MB/s", w - 6, Math.min(h - 4, Math.max(padT + 15, yRef + 4)));

    if (pts.length < 2) return;

    const maxPoints = 44;
    const stepX = plotW / (maxPoints - 1);
    const startIdx = Math.max(0, pts.length - maxPoints);
    const slice = pts.slice(startIdx);

    ctx.beginPath();
    slice.forEach((v, i) => {
      const x = padL + i * stepX;
      const y = padT + plotH * (1 - Math.min(v, maxY) / maxY);
      if (i === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    });

    ctx.strokeStyle = accent;
    ctx.lineWidth = 2;
    ctx.lineJoin = "round";
    ctx.stroke();

    // 实时速率淡色填充面
    const lastX = padL + (slice.length - 1) * stepX;
    ctx.lineTo(lastX, padT + plotH);
    ctx.lineTo(padL, padT + plotH);
    ctx.closePath();
    ctx.fillStyle = state.theme === "dark" ? "rgba(77, 163, 255, 0.14)" : "rgba(15, 108, 189, 0.10)";
    ctx.fill();

    // 叠加“开始至今累计平均速率”曲线（翠绿色实线）
    if (avgPts.length >= 2) {
      const avgSlice = avgPts.slice(startIdx);
      ctx.save();
      ctx.beginPath();
      avgSlice.forEach((v, i) => {
        const x = padL + i * stepX;
        const y = padT + plotH * (1 - Math.min(v, maxY) / maxY);
        if (i === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
      });
      ctx.strokeStyle = okColor;
      ctx.lineWidth = 1.8;
      ctx.lineJoin = "round";
      ctx.stroke();
      ctx.restore();
    }
  }

  function renderMirrors() {
    const tbody = $("mirrorTableBody");
    $("navMirrorCount").textContent = String(state.totalMirrors || state.mirrors.length);
    const maxSpeed = Math.max(...state.mirrors.map((m) => m.speed || 0), 1);

    tbody.innerHTML = state.mirrors
      .map((m) => {
        const spd = Number(m.speed || 0);
        const pct = Math.min(100, (spd / maxSpeed) * 100);
        const caps = (m.caps || []).map((c) => `<span class="tag">${c}</span>`).join("");
        const latText = m.latency > 0 ? `${m.latency} ms` : "--";
        const spdText = spd > 0 ? `${spd.toFixed(2)} MB/s` : "待测速";
        const badgeHtml = m.status === "online"
          ? '<span class="tag tag-ok">在线可用</span>'
          : '<span class="tag">就绪</span>';
        return `
          <tr>
            <td class="mirror-host">${m.host}</td>
            <td><div class="cap-pills">${caps}</div></td>
            <td class="tabular">${latText}</td>
            <td>
              <div class="speed-meter tabular">
                <div class="meter-track"><div class="meter-fill" style="width:${pct}%"></div></div>
                <span>${spdText}</span>
              </div>
            </td>
            <td>${badgeHtml}</td>
          </tr>`;
      })
      .join("");
  }

  function renderHistory() {
    const list = $("historyList");
    $("navHistoryCount").textContent = String(state.history.length);

    if (state.history.length === 0) {
      list.innerHTML = `<div class="panel" style="padding:28px;text-align:center;color:var(--ink-muted)">暂无下载记录，粘贴一个 GitHub 链接即可开始。</div>`;
      return;
    }

    list.innerHTML = "";
    state.history.forEach((item) => {
      const card = document.createElement("div");
      card.className = "history-item";
      card.innerHTML = `
        <div class="history-main">
          <div class="history-top">
            <span class="history-name">${item.name}</span>
            ${item.sha256 ? '<span class="tag tag-ok">SHA256 已校验</span>' : ""}
          </div>
          <div class="history-meta tabular">
            <span>${item.repo}</span>
            <span class="sep-bar"></span>
            <span>${fmtSize(item.sizeBytes)}</span>
            <span class="sep-bar"></span>
            <span>均速 ${fmtSpeed(item.avgSpeedBps)}</span>
            <span class="sep-bar"></span>
            <span>耗时 ${item.elapsedSec.toFixed(2)}s</span>
            <span class="sep-bar"></span>
            <span>${item.timeLabel}</span>
          </div>
        </div>
        <div class="history-actions">
          ${item.sha256 ? '<button class="btn-ghost btn-sm" data-act="sha">复制 SHA256</button>' : ""}
          <button class="btn-ghost btn-sm" data-act="open">打开位置</button>
          <button class="btn-ghost btn-sm" data-act="redl">重下</button>
        </div>`;

      const shaBtn = card.querySelector('[data-act="sha"]');
      if (shaBtn) shaBtn.onclick = () => copyText(item.sha256, "已复制 SHA256 校验值");
      card.querySelector('[data-act="open"]').onclick = () => Bridge.openDir(item.path || state.saveDir);
      card.querySelector('[data-act="redl"]').onclick = () => {
        document.querySelector('[data-view="downloads"]').click();
        elUrlInput.value = item.url;
        triggerResolve();
      };
      list.appendChild(card);
    });
  }

  async function copyText(text, okMsg) {
    try {
      await navigator.clipboard.writeText(text);
      showToast(okMsg);
    } catch {
      showToast(text.slice(0, 24) + "...");
    }
  }

  // ==========================================================================
  // 浏览器预览解析（优先请求真实 GitHub API，失败时优雅兜底）与交互传输演示
  // ==========================================================================

  async function fetchGitHubApiPreview(apiPath) {
    const endpoints = [
      `https://api.github.com${apiPath}`,
      `https://v6.gh-proxy.org/https://api.github.com${apiPath}`
    ];
    for (const url of endpoints) {
      const ctrl = new AbortController();
      const timer = setTimeout(() => ctrl.abort(), 5000);
      try {
        const resp = await fetch(url, {
          headers: { Accept: "application/vnd.github+json" },
          signal: ctrl.signal
        });
        clearTimeout(timer);
        if (resp.status === 404 && url.startsWith("https://api.github.com")) return null;
        if (resp.ok) return await resp.json();
      } catch {
        clearTimeout(timer);
      }
    }
    return null;
  }

  function scoreWindowsAsset(name) {
    const n = (name || "").toLowerCase();
    let score = 0;
    const nonWin = ["macos", "darwin", "osx", "linux", ".dmg", ".pkg", ".appimage", ".deb", ".rpm", ".apk", "freebsd", "musl"];
    if (nonWin.some((t) => n.includes(t))) score -= 100;
    if (n.endsWith(".exe") || n.endsWith(".msi")) score += 50;
    if (n.includes("win") || n.includes("setup") || n.includes("installer")) score += 30;
    if (n.includes("x64") || n.includes("amd64") || n.includes("win64") || n.includes("x86_64")) score += 15;
    if (n.includes("arm64") || n.includes("aarch64")) score -= 8;
    if (n.endsWith(".zip") || n.endsWith(".7z")) score += 10;
    return score;
  }

  function pickPrimaryAssetIndex(assets) {
    if (!assets || assets.length === 0) return 0;
    const skipExt = [".txt", ".sha256", ".sha512", ".md5", ".sig", ".asc", ".json", ".yml", ".yaml", ".blockmap"];
    let bestIdx = -1;
    let bestScore = -9999;
    let bestSize = -1;
    assets.forEach((a, i) => {
      const lower = (a.name || "").toLowerCase();
      if (a.size > 0 && !skipExt.some((ext) => lower.endsWith(ext))) {
        const sc = scoreWindowsAsset(a.name);
        if (sc > bestScore || (sc === bestScore && a.size > bestSize)) {
          bestScore = sc;
          bestSize = a.size;
          bestIdx = i;
        }
      }
    });
    return bestIdx >= 0 ? bestIdx : 0;
  }

  async function simulateResolve(rawUrl) {
    let clean = rawUrl.trim().replace(/^['"]|['"]$/g, "");
    const urlMatch = clean.match(/https?:\/\/[^\s'"<>]+/i);
    if (urlMatch) clean = urlMatch[0].replace(/[.,;)]+$/, "");
    else if (/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+(?:\.git)?$/.test(clean)) {
      clean = `https://github.com/${clean}`;
    }

    // 剥离第三方代理前缀
    const nested = clean.match(/https?:\/\/[^/]+\/(https?:\/\/(?:github\.com|raw\.githubusercontent\.com|codeload\.github\.com|objects\.githubusercontent\.com)\/.+)/i);
    if (nested) clean = nested[1];

    // 1) Blob 页面 -> 自动转 Raw 直链
    const blobMatch = clean.match(/github\.com\/([^/]+)\/([^/]+)\/blob\/(.+)/i);
    if (blobMatch) {
      const rawFileUrl = `https://raw.githubusercontent.com/${blobMatch[1]}/${blobMatch[2]}/${blobMatch[3]}`;
      const fname = decodeURIComponent(blobMatch[3].split("/").pop() || "file");
      showToast(`已将 Blob 页面转换为 Raw 直链: ${fname}`);
      applyResolvedData({
        kind: "direct_file",
        url: rawFileUrl,
        owner: blobMatch[1],
        repo: blobMatch[2],
        fileName: fname,
        sizeBytes: 384 * 1024
      });
      return;
    }

    // 2) Release 附件直链 / Archive 压缩包 / Raw 直链
    const relDlMatch = clean.match(/github\.com\/([^/]+)\/([^/]+)\/releases\/download\/([^/]+)\/([^/?#]+)/i);
    if (relDlMatch) {
      const fname = decodeURIComponent(relDlMatch[4]);
      const isExe = fname.toLowerCase().endsWith(".exe");
      applyResolvedData({
        kind: "direct_file",
        url: clean,
        owner: relDlMatch[1],
        repo: relDlMatch[2],
        fileName: fname,
        sizeBytes: fname.includes("whale-girl") ? 191898894 : isExe ? 18 * 1024 * 1024 : 32 * 1024 * 1024
      });
      return;
    }

    const archMatch = clean.match(/github\.com\/([^/]+)\/([^/]+)\/archive\/(.+)/i);
    if (archMatch) {
      const fname = `${archMatch[2]}-${decodeURIComponent(archMatch[3].split("/").pop() || "archive.zip")}`;
      applyResolvedData({
        kind: "direct_file",
        url: clean,
        owner: archMatch[1],
        repo: archMatch[2],
        fileName: fname,
        sizeBytes: 42 * 1024 * 1024
      });
      return;
    }

    if (/raw\.githubusercontent\.com|codeload\.github\.com|objects\.githubusercontent\.com/i.test(clean)) {
      const fname = decodeURIComponent(clean.split("/").pop().split("?")[0] || "github_file");
      applyResolvedData({
        kind: "direct_file",
        url: clean,
        fileName: fname,
        sizeBytes: 12 * 1024 * 1024
      });
      return;
    }

    // 3) 仓库主页 / Release 页面 / .git 链接 -> 请求真实 GitHub API
    const repoMatch = clean.match(/github\.com\/([^/]+)\/([^/?#]+)/i);
    if (!repoMatch) {
      showToast("无法识别的 GitHub 链接，请检查格式");
      return;
    }

    const owner = repoMatch[1];
    const explicitGit = repoMatch[2].toLowerCase().endsWith(".git");
    const repo = explicitGit ? repoMatch[2].slice(0, -4) : repoMatch[2];
    const tagMatch = clean.match(/\/releases\/tag\/([^/?#]+)/i);

    const btn = $("btnResolve");
    btn.disabled = true;
    btn.textContent = "解析中...";

    try {
      const [repoMeta, relLatest] = await Promise.all([
        fetchGitHubApiPreview(`/repos/${owner}/${repo}`),
        fetchGitHubApiPreview(tagMatch ? `/repos/${owner}/${repo}/releases/tags/${tagMatch[1]}` : `/repos/${owner}/${repo}/releases/latest`)
      ]);

      let rel = relLatest;
      if (!rel || !Array.isArray(rel.assets) || rel.assets.length === 0) {
        const list = await fetchGitHubApiPreview(`/repos/${owner}/${repo}/releases`);
        if (Array.isArray(list) && list.length > 0) rel = list[0];
      }

      if (repoMeta) {
        const assets = (rel && Array.isArray(rel.assets))
          ? rel.assets.map((a) => ({ name: a.name, size: a.size || 0, url: a.browser_download_url }))
          : [];
        const hasSha = assets.some((a) => /sha256/i.test(a.name));
        const primaryIdx = pickPrimaryAssetIndex(assets);
        const branch = repoMeta.default_branch || "main";
        const repoBytes = (repoMeta.size || 0) * 1024;

        applyResolvedData({
          kind: "repo",
          url: `https://github.com/${owner}/${repo}`,
          owner,
          repo,
          branch,
          explicitGit,
          description: (repoMeta.description || "").trim() || `GitHub 公开仓库 ${owner}/${repo}`,
          releaseTag: rel ? rel.tag_name : "",
          repoSizeBytes: repoBytes,
          zipEstimateBytes: Math.max(0, Math.round(repoBytes * 0.62)),
          hasSha256: hasSha,
          defaultMode: explicitGit ? "clone" : (assets.length > 0 ? "release" : "zip"),
          primaryAssetIndex: primaryIdx,
          assets
        });
        showToast(`已实时解析 ${owner}/${repo}`);
        return;
      }

      // API 不可达时的离线兜底
      const isWhale = owner.toLowerCase() === "whalegirl12" && repo.toLowerCase() === "whale_girl";
      applyResolvedData({
        kind: "repo",
        url: `https://github.com/${owner}/${repo}`,
        owner,
        repo,
        branch: "main",
        explicitGit,
        description: isWhale ? "鲸鲸 Whale Girl Windows 桌面端" : `GitHub 公开仓库 ${owner}/${repo}`,
        releaseTag: isWhale ? "windows-v4.3.1" : "",
        repoSizeBytes: isWhale ? 78247 * 1024 : 18 * 1024 * 1024,
        zipEstimateBytes: isWhale ? 45901552 : 12 * 1024 * 1024,
        hasSha256: isWhale,
        defaultMode: explicitGit ? "clone" : (isWhale ? "release" : "zip"),
        primaryAssetIndex: 0,
        assets: isWhale
          ? [
              { name: "whale-girl-4.3.1-setup.exe", size: 191898894 },
              { name: "release-manifest.json", size: 1074 },
              { name: "SHA256SUMS.txt", size: 224 }
            ]
          : []
      });
    } finally {
      btn.disabled = false;
      btn.textContent = "解析链接";
    }
  }

  function stopSimulation(markCancelled = false) {
    clearInterval(simTimer);
    simTimer = null;
    if (markCancelled && state.transfer) {
      state.transfer.status = "cancelled";
      state.transfer.stageText = "已取消下载";
      state.transfer.instSpeedBps = 0;
      state.transfer.activeThreads = 0;
      applyTransferSnapshot(state.transfer);
      showToast("已取消当前下载任务");
    }
  }

  function simulateDownload(opts) {
    stopSimulation(false);
    elResolvePanel.hidden = true;

    const isRelease = opts.mode === "release" || opts.mode === "direct";
    const totalBytes = isRelease
      ? (opts.totalBytes || (state.resolved?.assets[opts.assetIndex || 0]?.size ?? 191898894))
      : 45901552;
    const fileName = opts.fileName ||
      (opts.mode === "zip" ? `${state.resolved?.repo || "whale_girl"}-main.zip` :
       opts.mode === "clone" || opts.mode === "clone-full" ? `${state.resolved?.repo || "whale_girl"} (Git 仓库)` :
       state.resolved?.assets[opts.assetIndex || 0]?.name || "whale-girl-4.3.1-setup.exe");

    const chunkCount = isRelease && totalBytes > 10 * 1024 * 1024 ? 16 : 0;
    const chunkSize = chunkCount ? Math.ceil(totalBytes / chunkCount) : 0;
    const activeMirrors = [
      { label: "gh.idayer.com", weight: 0.41, bytes: 0 },
      { label: "fastfile.asfd.cn", weight: 0.26, bytes: 0 },
      { label: "github.mlmle.cn", weight: 0.20, bytes: 0 },
      { label: "gh.linkseek.net.cn", weight: 0.13, bytes: 0 }
    ];

    const chunks = Array.from({ length: chunkCount }, () => ({ state: "pending", progress: 0, node: "" }));
    state.speedHistory = [0];
    state.avgSpeedHistory = [0];
    const startedAtMs = performance.now();

    const tf = {
      fileName,
      status: "probing",
      stageText: "阶段 1/2 节点探活",
      totalBytes,
      downloadedBytes: 0,
      instSpeedBps: 0,
      avgSpeedBps: 0,
      peakSpeedBps: 0,
      activeThreads: 0,
      etaSec: -1,
      elapsedSec: 0,
      chunkSize,
      chunks,
      contributions: activeMirrors,
      sha256: isRelease ? "3d6b110fb648ad67f98c12a0e32d11a98c72a418f3d28091b7c4a9e120f5b4a1" : null,
      shaVerified: false
    };

    applyTransferSnapshot(tf);

    let tick = 0;
    const dt = 0.25;
    let startDownloadTick = 6;

    simTimer = setInterval(() => {
      tick++;

      const totalElapsed = Math.max((performance.now() - startedAtMs) / 1000, 0.05);
      tf.elapsedSec = totalElapsed;

      // 前 1.25s 模拟快筛竞速探测，期间也如实计入开始至今的总耗时
      if (tick < 3) {
        tf.stageText = "快筛竞速测速 (9 条高优线路)";
        tf.avgSpeedBps = tf.downloadedBytes / totalElapsed;
        state.speedHistory.push(0);
        state.avgSpeedHistory.push(0);
        applyTransferSnapshot(tf);
        return;
      }
      if (tick < startDownloadTick) {
        tf.stageText = "锁定领跑节点，启动 32 路独立 TCP";
        tf.avgSpeedBps = tf.downloadedBytes / totalElapsed;
        state.speedHistory.push(0);
        state.avgSpeedHistory.push(0);
        applyTransferSnapshot(tf);
        return;
      }

      const dlElapsed = (tick - startDownloadTick + 1) * dt;
      tf.status = "downloading";
      tf.stageText = chunkCount ? "IDM 动态二分并发中" : "最快镜像流式传输中";
      tf.activeThreads = chunkCount ? 32 : 1;

      // 模拟真实 v3.1 引擎性能（均速 ~17 MB/s，峰值 35–48 MB/s）
      const ramp = Math.min(1, dlElapsed / 1.1);
      const baseMb = chunkCount ? 18.8 : 9.2;
      const wave = Math.sin(tick * 0.75) * (chunkCount ? 8.2 : 1.8) + (Math.random() - 0.35) * (chunkCount ? 6.4 : 1.1);
      const instMb = Math.max(2.5, (baseMb + wave) * ramp);
      const stepBytes = Math.min(totalBytes - tf.downloadedBytes, instMb * 1024 * 1024 * dt);

      tf.downloadedBytes += stepBytes;
      tf.instSpeedBps = stepBytes / dt;
      tf.peakSpeedBps = Math.max(tf.peakSpeedBps, tf.instSpeedBps);
      // 平均速率严格按「任务开始到当下时刻」计算：已下载总字节 / 开始至今总耗时
      tf.avgSpeedBps = tf.downloadedBytes / totalElapsed;
      tf.etaSec = (totalBytes - tf.downloadedBytes) / Math.max(tf.avgSpeedBps, 1);
      state.speedHistory.push(tf.instSpeedBps / (1024 * 1024));
      state.avgSpeedHistory.push(tf.avgSpeedBps / (1024 * 1024));

      // 更新节点贡献与分块状态
      activeMirrors.forEach((m, idx) => {
        m.bytes += stepBytes * (chunkCount ? m.weight : idx === 0 ? 1 : 0);
      });

      if (chunkCount) {
        // 同步推进正在进行的 4~6 个分块，并在末尾展示一次尾部对冲抢跑效果
        let activeCount = 0;
        chunks.forEach((c) => {
          if (c.state === "active" || c.state === "hedged") activeCount++;
        });
        for (let i = 0; i < chunks.length && activeCount < 6; i++) {
          if (chunks[i].state === "pending") {
            chunks[i].state = "active";
            chunks[i].node = activeMirrors[i % activeMirrors.length].label;
            activeCount++;
          }
        }
        const activeIndices = [];
        chunks.forEach((c, idx) => {
          if (c.state === "active" || c.state === "hedged") activeIndices.push(idx);
        });
        const remainingPending = chunks.filter((c) => c.state === "pending").length;
        const perActiveDelta = (stepBytes / Math.max(activeIndices.length, 1)) / chunkSize;
        activeIndices.forEach((idx, pos) => {
          const mult = pos === 0 ? 1.25 : pos === activeIndices.length - 1 ? 0.72 : 1.0;
          chunks[idx].progress = Math.min(1, chunks[idx].progress + perActiveDelta * mult);
          if (remainingPending === 0 && chunks[idx].progress < 0.85 && chunks[idx].progress > 0.35) {
            chunks[idx].state = "hedged";
            tf.status = "hedging";
            tf.stageText = "尾部对冲抢跑中";
          }
          if (chunks[idx].progress >= 1) {
            chunks[idx].state = "done";
            chunks[idx].progress = 1;
          }
        });
      }

      if (tf.downloadedBytes >= totalBytes) {
        clearInterval(simTimer);
        simTimer = null;
        chunks.forEach((c) => { c.state = "done"; c.progress = 1; });
        tf.downloadedBytes = totalBytes;
        tf.status = "done";
        tf.stageText = tf.sha256 ? "已完成（SHA256 已校验）" : "下载完成";
        tf.shaVerified = Boolean(tf.sha256);
        tf.activeThreads = 0;
        tf.etaSec = 0;
        applyTransferSnapshot(tf);

        state.history.unshift({
          name: tf.fileName,
          repo: state.resolved ? `${state.resolved.owner}/${state.resolved.repo}` : "GitHub",
          sizeBytes: totalBytes,
          avgSpeedBps: tf.avgSpeedBps,
          elapsedSec: tf.elapsedSec,
          sha256: tf.sha256,
          timeLabel: "刚刚",
          path: `${state.saveDir}\\${tf.fileName}`,
          url: opts.url
        });
        renderHistory();
        showToast(`${tf.fileName} 下载完成`);
        return;
      }

      applyTransferSnapshot(tf);
    }, dt * 1000);
  }

  function simulateMirrorBenchmark() {
    showToast("正在并发测速 8 个主力镜像节点...");
    setTimeout(() => {
      state.mirrors.forEach((m) => {
        m.latency = Math.max(45, Math.round(m.latency + (Math.random() - 0.5) * 18));
        m.speed = Math.max(0.5, Number((m.speed + (Math.random() - 0.45) * 0.9).toFixed(2)));
      });
      state.mirrors.sort((a, b) => b.speed - a.speed);
      renderMirrors();
      showToast(`测速完成，领跑节点: ${state.mirrors[0].host} (${state.mirrors[0].speed} MB/s)`);
    }, 650);
  }

  // ==========================================================================
  // 初始化
  // ==========================================================================

  window.addEventListener("resize", () => {
    if (state.transfer) drawSpeedChart();
  });

  renderSaveDir();
  renderMirrors();
  renderHistory();
  updateEmptyVisibility();

  if (IS_WEBVIEW) {
    Bridge.send("ready");
  } else {
    $("previewPill").hidden = false;
    $("sampleLinks").hidden = false;
    elUrlInput.value = "https://github.com/whalegirl12/whale_girl";
    simulateResolve(elUrlInput.value);
  }
})();
