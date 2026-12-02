document.addEventListener("DOMContentLoaded", () => {
  const badge = document.getElementById("connection-badge");
  const extVersionEl = document.getElementById("ext-version");
  const masterToggle = document.getElementById("master-toggle");
  const interceptToggle = document.getElementById("intercept-toggle");
  const disableScanToggle = document.getElementById("disable-scan-toggle");
  const disableAutoDlToggle = document.getElementById("disable-autodl-toggle");
  const controlsCard = document.getElementById("controls-card");
  const siteRulesBlock = document.getElementById("site-rules-block");
  const currentHostEl = document.getElementById("current-host");

  const diagToggleBtn = document.getElementById("diag-toggle-btn");
  const diagPanel = document.getElementById("diagnostics-panel");
  const diagSummary = document.getElementById("diag-summary");
  const diagBridge = document.getElementById("diag-bridge-status");
  const diagNative = document.getElementById("diag-native-status");
  const diagSteps = document.getElementById("diag-steps");
  const diagRetryBtn = document.getElementById("diag-retry-btn");
  const diagReloadBtn = document.getElementById("diag-reload-btn");
  const extIdEl = document.getElementById("extension-id");
  const copyBtn = document.getElementById("copy-ext-id");

  const updateBanner = document.getElementById("update-banner");
  const reloadUpdateBtn = document.getElementById("reload-update-btn");

  const list = document.getElementById("streams-list");
  const empty = document.getElementById("empty-streams");
  const streamsCount = document.getElementById("streams-count");

  let activeHost = "";
  let userOpenedDiagnostics = false;

  function formatBytes(bytes) {
    if (typeof bytes !== "number" || bytes <= 0) return "";
    const units = ["B", "KB", "MB", "GB"];
    let val = bytes;
    let idx = 0;
    while (val >= 1024 && idx < units.length - 1) {
      val /= 1024;
      idx++;
    }
    return `${val.toFixed(idx === 0 ? 0 : 1)} ${units[idx]}`;
  }

  function renderDiagnostics(diag) {
    if (!diag) return;

    if (diag.connected) {
      badge.textContent = "Đã kết nối";
      badge.className = "badge online";
    } else {
      badge.textContent = "Chưa kết nối";
      badge.className = "badge offline";
    }

    if (diag.updateAvailableToReload) {
      updateBanner.classList.remove("hidden");
    } else {
      updateBanner.classList.add("hidden");
    }

    // Auto-show self-debug panel whenever Desktop is unreachable (or user toggled it manually)
    if (!diag.connected || userOpenedDiagnostics) {
      diagPanel.classList.remove("hidden");
    } else {
      diagPanel.classList.add("hidden");
    }

    diagSummary.textContent = diag.diagnosisSummary || "";
    diagBridge.textContent = diag.bridge?.detail || "—";
    diagBridge.className = `diag-pill ${diag.bridge?.ok ? "ok" : "fail"}`;

    diagNative.textContent = diag.nativeHost?.detail || "—";
    diagNative.className = `diag-pill ${diag.nativeHost?.ok ? "ok" : "fail"}`;

    diagSteps.innerHTML = "";
    const steps = Array.isArray(diag.steps) ? diag.steps : [];
    diagSteps.style.display = steps.length > 0 ? "block" : "none";
    for (const step of steps) {
      const li = document.createElement("li");
      li.textContent = step;
      diagSteps.appendChild(li);
    }
  }

  function renderStreams(streams, isScanDisabled, isMasterEnabled) {
    const items = Array.isArray(streams) ? streams : [];
    streamsCount.textContent = String(items.length);
    list.innerHTML = "";

    if (!isMasterEnabled) {
      empty.textContent = "Tiện ích đang tắt. Bật công tắc ở góc trên phải để kích hoạt lại.";
      empty.style.display = "block";
      return;
    }

    if (isScanDisabled) {
      empty.textContent = `Đã tắt tự động quét link cho trang ${activeHost}.`;
      empty.style.display = "block";
      return;
    }

    if (items.length === 0) {
      empty.textContent = "Chưa phát hiện video hoặc luồng media (HLS/DASH/MP4) trên tab này.";
      empty.style.display = "block";
      return;
    }

    empty.style.display = "none";
    for (const s of items) {
      const li = document.createElement("li");
      li.className = "video-card";

      const thumbWrap = document.createElement("div");
      thumbWrap.className = "thumb-wrap";

      if (s.thumbnail) {
        const img = document.createElement("img");
        img.className = "thumb-img";
        img.src = s.thumbnail;
        img.alt = s.title || "Video";
        img.addEventListener("error", () => {
          img.remove();
          const fb = document.createElement("span");
          fb.className = "thumb-fallback";
          fb.textContent = "🎬";
          thumbWrap.appendChild(fb);
        });
        thumbWrap.appendChild(img);
      } else {
        const fb = document.createElement("span");
        fb.className = "thumb-fallback";
        fb.textContent = "🎬";
        thumbWrap.appendChild(fb);
      }

      const typeBadge = document.createElement("span");
      typeBadge.className = "thumb-type";
      typeBadge.textContent = (s.type || "video").toUpperCase();
      thumbWrap.appendChild(typeBadge);

      if (s.duration) {
        const durBadge = document.createElement("span");
        durBadge.className = "thumb-duration";
        durBadge.textContent = s.duration;
        thumbWrap.appendChild(durBadge);
      }

      const info = document.createElement("div");
      info.className = "video-info";

      const titleEl = document.createElement("div");
      titleEl.className = "video-title";
      titleEl.textContent = s.title || s.filename || s.url;
      titleEl.title = s.title || s.filename || s.url;

      const metaParts = [];
      if (s.quality) metaParts.push(s.quality);
      const sizeStr = formatBytes(s.fileSize);
      if (sizeStr) metaParts.push(sizeStr);
      try {
        metaParts.push(new URL(s.url).hostname);
      } catch {
        // Ignore invalid URL.
      }

      const metaEl = document.createElement("div");
      metaEl.className = "video-meta";
      metaEl.textContent = metaParts.join(" · ");

      info.appendChild(titleEl);
      info.appendChild(metaEl);

      const btn = document.createElement("button");
      btn.className = "btn-primary";
      btn.type = "button";
      btn.textContent = "Tải về";
      btn.addEventListener("click", () => {
        btn.disabled = true;
        btn.textContent = "Đang gửi...";
        chrome.runtime.sendMessage(
          {
            action: "DOWNLOAD_STREAM",
            url: s.url,
            filename: s.filename || (s.title ? `${s.title}.mp4` : ""),
            referer: s.pageUrl || "",
            mimeType: s.mime || "",
            fileSize: s.fileSize || -1
          },
          (ack) => {
            if (ack && ack.ok) {
              btn.textContent = "Đã gửi ✓";
            } else {
              btn.disabled = false;
              btn.textContent = "Thử lại";
              userOpenedDiagnostics = true;
              refreshState();
            }
          }
        );
      });

      li.appendChild(thumbWrap);
      li.appendChild(info);
      li.appendChild(btn);
      list.appendChild(li);
    }
  }

  function applyMasterDimState(enabled) {
    if (enabled) {
      controlsCard.classList.remove("disabled-dim");
    } else {
      controlsCard.classList.add("disabled-dim");
    }
  }

  function refreshState() {
    chrome.runtime.sendMessage({ action: "GET_STATE" }, (state) => {
      if (!state) return;

      if (extIdEl && state.extensionId) {
        extIdEl.textContent = state.extensionId;
      }
      if (extVersionEl && state.extensionVersion) {
        extVersionEl.textContent = `v${state.extensionVersion}`;
      }

      masterToggle.checked = Boolean(state.extensionEnabled);
      interceptToggle.checked = Boolean(state.interceptEnabled);
      applyMasterDimState(Boolean(state.extensionEnabled));

      activeHost = state.currentHost || "";
      if (activeHost) {
        siteRulesBlock.classList.remove("hidden");
        currentHostEl.textContent = activeHost;
        disableScanToggle.checked = Boolean(state.isSiteScanDisabled);
        disableAutoDlToggle.checked = Boolean(state.isSiteAutoDownloadDisabled);
      } else {
        siteRulesBlock.classList.add("hidden");
      }

      renderDiagnostics(state.diagnostics);
      renderStreams(state.streams, Boolean(state.isSiteScanDisabled), Boolean(state.extensionEnabled));
    });
  }

  diagToggleBtn.addEventListener("click", () => {
    userOpenedDiagnostics = !userOpenedDiagnostics;
    if (userOpenedDiagnostics) {
      diagPanel.classList.remove("hidden");
      chrome.runtime.sendMessage({ action: "RUN_DIAGNOSTICS" }, (res) => {
        if (res?.diagnostics) renderDiagnostics(res.diagnostics);
      });
    } else {
      diagPanel.classList.add("hidden");
    }
  });

  diagRetryBtn.addEventListener("click", () => {
    diagRetryBtn.disabled = true;
    diagRetryBtn.textContent = "Đang dò...";
    chrome.runtime.sendMessage({ action: "RUN_DIAGNOSTICS" }, (res) => {
      diagRetryBtn.disabled = false;
      diagRetryBtn.textContent = "Thử lại";
      if (res?.diagnostics) {
        if (res.diagnostics.connected) {
          userOpenedDiagnostics = false;
        }
        renderDiagnostics(res.diagnostics);
      }
    });
  });

  const handleReload = () => {
    chrome.runtime.sendMessage({ action: "RELOAD_EXTENSION" });
    window.close();
  };
  diagReloadBtn.addEventListener("click", handleReload);
  reloadUpdateBtn.addEventListener("click", handleReload);

  copyBtn.addEventListener("click", async () => {
    const value = extIdEl.textContent || "";
    if (!value || value === "...") return;
    try {
      await navigator.clipboard.writeText(value);
      copyBtn.textContent = "✓ Đã chép";
      setTimeout(() => {
        copyBtn.textContent = "📋 Sao chép ID";
      }, 1200);
    } catch {
      // Ignore clipboard errors.
    }
  });

  masterToggle.addEventListener("change", () => {
    const enabled = masterToggle.checked;
    applyMasterDimState(enabled);
    chrome.runtime.sendMessage({ action: "TOGGLE_EXTENSION", enabled }, () => refreshState());
  });

  interceptToggle.addEventListener("change", () => {
    chrome.runtime.sendMessage({ action: "TOGGLE_INTERCEPT", enabled: interceptToggle.checked });
  });

  disableScanToggle.addEventListener("change", () => {
    if (!activeHost) return;
    chrome.runtime.sendMessage(
      { action: "TOGGLE_SITE_SCAN", host: activeHost, disabled: disableScanToggle.checked },
      () => refreshState()
    );
  });

  disableAutoDlToggle.addEventListener("change", () => {
    if (!activeHost) return;
    chrome.runtime.sendMessage({
      action: "TOGGLE_SITE_AUTO_DOWNLOAD",
      host: activeHost,
      disabled: disableAutoDlToggle.checked
    });
  });

  refreshState();
});
