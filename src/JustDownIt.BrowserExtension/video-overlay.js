// JustDownIt Floating Corner Video Download Overlay (inspired by MDM's video.js)
// Injects a sleek, isolated Shadow DOM dark frosted-glass split pill on the corner of every
// real <video> (>=200x112, non-looping GIF clip) and <audio controls> across all websites.
(() => {
  const prev = globalThis.__jdiVideoOverlay;
  if (prev && typeof prev.teardown === "function") {
    prev.teardown();
  }
  for (const old of document.querySelectorAll("jdi-video-overlay")) {
    old.remove();
  }

  const MIN_W = 200;
  const MIN_H = 112;
  const MIN_AUDIO_H = 24;
  const SHORT_LOOP_S = 15;
  const IDLE_MS = 2000;
  const LEAVE_MS = 450;
  const INSET = 10;

  let settings = {
    extensionEnabled: true,
    videoOverlayEnabled: true,
    disabledScanDomains: [],
    disabledOverlayDomains: []
  };

  let activeTarget = null;
  let menuOpen = false;
  let pillHovered = false;
  let idleTimer = null;
  let leaveTimer = null;
  let feedbackTimer = null;
  let cornerPref = "tr"; // "tr" | "tl" | "br" | "bl"
  let destroyed = false;
  const hiddenElements = new WeakSet();

  function normalizeHost(input) {
    if (!input) return "";
    try {
      const h = /^https?:\/\//i.test(input) ? new URL(input).hostname : String(input);
      return h.toLowerCase().replace(/^www\./, "");
    } catch {
      return String(input).toLowerCase().replace(/^www\./, "");
    }
  }

  function isHostInList(host, list) {
    if (!host || !Array.isArray(list)) return false;
    return list.some((entry) => {
      const d = normalizeHost(entry);
      return d && (host === d || host.endsWith("." + d));
    });
  }

  function currentHost() {
    return normalizeHost(window.location.hostname || window.location.href);
  }

  function isOverlayAllowedHere() {
    const host = currentHost();
    if (!settings.extensionEnabled || !settings.videoOverlayEnabled) return false;
    if (isHostInList(host, settings.disabledScanDomains)) return false;
    if (isHostInList(host, settings.disabledOverlayDomains)) return false;
    return true;
  }

  function isEligibleMedia(el) {
    if (!el || hiddenElements.has(el) || !el.isConnected) return false;
    const tag = el.tagName;
    if (tag !== "VIDEO" && tag !== "AUDIO") return false;

    const rect = el.getBoundingClientRect();
    if (tag === "AUDIO") {
      return el.controls && rect.width >= 120 && rect.height >= MIN_AUDIO_H;
    }

    if (rect.width < MIN_W || rect.height < MIN_H) return false;

    // Ignore decorative muted looping background clips/GIFs
    if (el.muted && el.loop && Number.isFinite(el.duration) && el.duration > 0 && el.duration <= SHORT_LOOP_S) {
      return false;
    }

    const style = window.getComputedStyle(el);
    if (style.display === "none" || style.visibility === "hidden" || parseFloat(style.opacity || "1") < 0.05) {
      return false;
    }
    return true;
  }

  function extractMediaPayload(el) {
    const pageUrl = window.location.href;
    const isYouTube = /(?:^|\.)youtube\.com$|^youtu\.be$/i.test(window.location.hostname);
    const ytTitle = document.querySelector("h1.ytd-watch-metadata yt-formatted-string, ytd-watch-metadata h1")?.textContent?.trim();
    const ogTitle = document.querySelector('meta[property="og:title"]')?.getAttribute("content")?.trim();
    const title = (ytTitle || ogTitle || document.title || "").replace(/\s*-\s*YouTube$/i, "").trim();

    let directUrl = "";
    if (el) {
      const cand = el.currentSrc || el.src || el.querySelector("source")?.src || "";
      if (/^https?:\/\//i.test(cand) && !cand.startsWith("blob:")) {
        directUrl = cand;
      }
    }

    const isKnownVideoSite =
      isYouTube ||
      /(tiktok\.com|vimeo\.com|facebook\.com|fb\.watch|bilibili\.com|dailymotion\.com|twitch\.tv|x\.com|twitter\.com|instagram\.com)/i.test(
        window.location.hostname
      );

    // Prefer page URL for yt-dlp supported platforms; direct file URL for plain HTML5 video/audio
    const targetUrl = isKnownVideoSite || !directUrl ? pageUrl : directUrl;
    const streamType = isYouTube ? "youtube" : (isKnownVideoSite ? "media" : (directUrl ? "video" : "media"));
    const isDirectFile = !isKnownVideoSite && Boolean(directUrl) && !/\.(m3u8|mpd)(\?|$)/i.test(directUrl);

    return {
      url: targetUrl,
      directUrl,
      pageUrl,
      title: title || "Video",
      streamType,
      isDirectFile
    };
  }

  // Create isolated Shadow DOM floating host
  const hostEl = document.createElement("jdi-video-overlay");
  hostEl.style.cssText =
    "position:fixed;z-index:2147483647;top:0;left:0;pointer-events:none;display:none;transition:opacity 180ms ease;";
  const shadow = hostEl.attachShadow({ mode: "closed" });

  shadow.innerHTML = `
    <style>
      :host { all: initial; font-family: "Segoe UI", system-ui, -apple-system, sans-serif; }
      .wrap { position: relative; pointer-events: auto; user-select: none; }
      .pill {
        display: inline-flex; align-items: stretch;
        background: rgba(15, 20, 30, 0.88);
        backdrop-filter: blur(12px); -webkit-backdrop-filter: blur(12px);
        border: 1px solid rgba(255, 255, 255, 0.16);
        border-radius: 999px;
        box-shadow: 0 6px 20px rgba(0, 0, 0, 0.45);
        color: #f3f6fc; font-size: 12px; font-weight: 600;
        overflow: hidden; transition: border-color 140ms ease, background 140ms ease, transform 140ms ease;
      }
      .pill:hover { border-color: rgba(56, 189, 248, 0.65); background: rgba(18, 25, 38, 0.96); }
      .pill.ok { border-color: rgba(74, 222, 128, 0.7); background: rgba(16, 60, 36, 0.94); }
      .pill.err { border-color: rgba(248, 113, 113, 0.7); background: rgba(75, 22, 26, 0.94); }
      .btn-main, .btn-caret {
        appearance: none; border: none; background: transparent; color: inherit;
        font: inherit; cursor: pointer; display: inline-flex; align-items: center; gap: 6px;
        transition: background 120ms ease;
      }
      .btn-main { padding: 6px 10px 6px 11px; }
      .btn-main:hover, .btn-caret:hover { background: rgba(255, 255, 255, 0.1); }
      .btn-caret {
        padding: 6px 9px 6px 7px;
        border-left: 1px solid rgba(255, 255, 255, 0.14);
        font-size: 10px;
      }
      .dot {
        width: 8px; height: 8px; border-radius: 50%;
        background: linear-gradient(135deg, #38bdf8, #2563eb);
        box-shadow: 0 0 8px rgba(56, 189, 248, 0.8);
        flex-shrink: 0;
      }
      .pill.ok .dot { background: #4ade80; box-shadow: 0 0 8px rgba(74, 222, 128, 0.85); }
      .pill.err .dot { background: #f87171; box-shadow: 0 0 8px rgba(248, 113, 113, 0.85); }
      .menu {
        position: absolute; top: calc(100% + 6px); right: 0;
        min-width: 238px; max-width: 310px;
        background: rgba(15, 20, 30, 0.96);
        backdrop-filter: blur(16px); -webkit-backdrop-filter: blur(16px);
        border: 1px solid rgba(148, 163, 184, 0.25);
        border-radius: 11px; padding: 5px;
        box-shadow: 0 12px 32px rgba(0, 0, 0, 0.58);
        display: none; flex-direction: column; gap: 2px;
      }
      .menu.open { display: flex; }
      .menu.align-left { right: auto; left: 0; }
      .menu.open-up { top: auto; bottom: calc(100% + 6px); }
      .menu-head {
        padding: 5px 8px 6px 8px; font-size: 11px; color: #94a3b8;
        border-bottom: 1px solid rgba(148, 163, 184, 0.16);
        margin-bottom: 3px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
      }
      .menu-item {
        appearance: none; border: none; background: transparent; color: #e2e8f0;
        font-family: inherit; font-size: 12px; font-weight: 500;
        text-align: left; padding: 7px 9px; border-radius: 7px;
        cursor: pointer; display: flex; align-items: center; justify-content: space-between; gap: 10px;
        transition: background 110ms ease, color 110ms ease;
      }
      .menu-item:hover { background: rgba(56, 189, 248, 0.18); color: #ffffff; }
      .menu-item.muted { color: #94a3b8; font-size: 11.5px; }
      .menu-item.muted:hover { background: rgba(248, 113, 113, 0.16); color: #fecaca; }
      .badge {
        font-size: 9.5px; font-weight: 700; padding: 1px 6px; border-radius: 999px;
        background: rgba(56, 189, 248, 0.2); color: #7dd3fc; flex-shrink: 0;
      }
      .badge.audio { background: rgba(168, 85, 247, 0.22); color: #d8b4fe; }
      .badge.best { background: rgba(34, 197, 94, 0.22); color: #86efac; }
      .sep { height: 1px; background: rgba(148, 163, 184, 0.16); margin: 3px 4px; }
      .corner-row {
        display: flex; align-items: center; justify-content: space-between;
        padding: 4px 8px; font-size: 10.5px; color: #94a3b8;
      }
      .corner-btns { display: inline-flex; gap: 3px; }
      .corner-btn {
        appearance: none; border: 1px solid rgba(148, 163, 184, 0.25);
        background: rgba(30, 41, 59, 0.7); color: #cbd5e1;
        border-radius: 5px; font-size: 10px; padding: 2px 5px; cursor: pointer;
      }
      .corner-btn.active, .corner-btn:hover { border-color: #38bdf8; color: #fff; background: rgba(37, 99, 235, 0.45); }
    </style>
    <div class="wrap">
      <div class="pill" id="jdi-pill">
        <button class="btn-main" id="jdi-main-btn" type="button" title="Tải video này bằng JustDownIt">
          <span class="dot"></span>
          <span id="jdi-label">⬇ Tải video</span>
        </button>
        <button class="btn-caret" id="jdi-caret-btn" type="button" title="Chọn định dạng tải">▾</button>
      </div>
      <div class="menu" id="jdi-menu"></div>
    </div>
  `;

  const pillEl = shadow.getElementById("jdi-pill");
  const mainBtn = shadow.getElementById("jdi-main-btn");
  const caretBtn = shadow.getElementById("jdi-caret-btn");
  const labelEl = shadow.getElementById("jdi-label");
  const menuEl = shadow.getElementById("jdi-menu");

  function setFeedback(text, kind) {
    clearTimeout(feedbackTimer);
    labelEl.textContent = text;
    pillEl.classList.remove("ok", "err");
    if (kind) pillEl.classList.add(kind);
    feedbackTimer = setTimeout(() => {
      pillEl.classList.remove("ok", "err");
      labelEl.textContent = "⬇ Tải video";
    }, 2600);
  }

  function triggerDownload(formatPreset, overrideUrl = "", overrideType = "") {
    if (!activeTarget) return;
    const payload = extractMediaPayload(activeTarget);
    const finalUrl = overrideUrl || payload.url;
    const finalType = overrideType || (payload.isDirectFile && !formatPreset ? "video" : payload.streamType);

    closeMenu();
    setFeedback("Đang gửi...", null);

    try {
      chrome.runtime.sendMessage(
        {
          action: "DOWNLOAD_VIDEO_OVERLAY",
          url: finalUrl,
          title: payload.title,
          referer: payload.pageUrl,
          streamType: finalType,
          formatPreset: formatPreset || (payload.isDirectFile ? "direct" : "picker")
        },
        (ack) => {
          if (chrome.runtime.lastError || !ack || !ack.ok) {
            setFeedback("! Chưa kết nối app", "err");
          } else {
            setFeedback("✓ Đã gửi JustDownIt", "ok");
          }
        }
      );
    } catch {
      setFeedback("! Tải lại trang", "err");
    }
  }

  function buildMenu(sniffedStreams) {
    if (!activeTarget) return;
    const payload = extractMediaPayload(activeTarget);
    menuEl.innerHTML = "";

    const head = document.createElement("div");
    head.className = "menu-head";
    head.textContent = payload.title || "JustDownIt Video";
    head.title = payload.title || "";
    menuEl.appendChild(head);

    const addOption = (label, badgeText, badgeClass, onClick, isMuted = false) => {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = isMuted ? "menu-item muted" : "menu-item";
      const span = document.createElement("span");
      span.textContent = label;
      btn.appendChild(span);
      if (badgeText) {
        const b = document.createElement("span");
        b.className = `badge ${badgeClass || ""}`;
        b.textContent = badgeText;
        btn.appendChild(b);
      }
      btn.addEventListener("click", (e) => {
        e.stopPropagation();
        onClick();
      });
      menuEl.appendChild(btn);
    };

    const addSep = () => {
      const sep = document.createElement("div");
      sep.className = "sep";
      menuEl.appendChild(sep);
    };

    if (payload.isDirectFile) {
      addOption("Tải tệp video trực tiếp", "MP4", "best", () => triggerDownload("direct", payload.directUrl, "video"));
    }

    addOption("Chất lượng cao nhất (Auto Best)", "BEST", "best", () => triggerDownload("best"));
    addOption("Tải Video Full HD", "1080p", "", () => triggerDownload("1080p"));
    addOption("Tải Video HD nhẹ", "720p", "", () => triggerDownload("720p"));
    addOption("Chỉ tải âm thanh MP3", "MP3", "audio", () => triggerDownload("mp3"));
    addOption("Chỉ tải âm thanh M4A", "M4A", "audio", () => triggerDownload("m4a"));
    addOption("Mở bảng chọn chất lượng & phụ đề...", "yt-dlp", "", () => triggerDownload("picker"));

    if (Array.isArray(sniffedStreams) && sniffedStreams.length > 0) {
      const extras = sniffedStreams.filter((s) => s.url && s.url !== payload.url).slice(0, 3);
      if (extras.length > 0) {
        addSep();
        for (const s of extras) {
          const shortName = (s.title || s.filename || s.url.split("/").pop() || "Stream").slice(0, 26);
          addOption(`Luồng: ${shortName}`, (s.type || "STREAM").toUpperCase(), "", () =>
            triggerDownload(s.type === "hls" || s.type === "dash" ? "best" : "direct", s.url, s.type || "video")
          );
        }
      }
    }

    addSep();

    // Corner position switcher
    const cornerRow = document.createElement("div");
    cornerRow.className = "corner-row";
    const cLabel = document.createElement("span");
    cLabel.textContent = "Vị trí góc:";
    cornerRow.appendChild(cLabel);
    const cBtns = document.createElement("div");
    cBtns.className = "corner-btns";
    for (const [code, text] of [["tl", "↖"], ["tr", "↗"], ["bl", "↙"], ["br", "↘"]]) {
      const cb = document.createElement("button");
      cb.type = "button";
      cb.className = `corner-btn${cornerPref === code ? " active" : ""}`;
      cb.textContent = text;
      cb.addEventListener("click", (e) => {
        e.stopPropagation();
        cornerPref = code;
        saveCornerPref(code);
        positionOverlay();
        buildMenu(sniffedStreams);
      });
      cBtns.appendChild(cb);
    }
    cornerRow.appendChild(cBtns);
    menuEl.appendChild(cornerRow);

    addSep();
    addOption("Ẩn nút trên video này", "", "", () => {
      if (activeTarget) hiddenElements.add(activeTarget);
      hideOverlay();
    }, true);
    addOption(`Tắt nút nổi trên ${currentHost()}`, "", "", () => {
      const host = currentHost();
      if (host) {
        chrome.runtime.sendMessage({ action: "DISABLE_OVERLAY_SITE", host });
        settings.disabledOverlayDomains = [...(settings.disabledOverlayDomains || []), host];
      }
      hideOverlay();
    }, true);
  }

  function openMenu() {
    menuOpen = true;
    clearTimeout(idleTimer);
    clearTimeout(leaveTimer);
    hostEl.style.opacity = "1";
    buildMenu([]);
    menuEl.classList.toggle("align-left", cornerPref === "tl" || cornerPref === "bl");
    menuEl.classList.toggle("open-up", cornerPref === "bl" || cornerPref === "br");
    menuEl.classList.add("open");

    try {
      chrome.runtime.sendMessage({ action: "GET_TAB_STREAMS" }, (res) => {
        if (!chrome.runtime.lastError && menuOpen && res && Array.isArray(res.streams)) {
          buildMenu(res.streams);
        }
      });
    } catch {
      // Ignore if worker is sleeping.
    }
  }

  function closeMenu() {
    menuOpen = false;
    menuEl.classList.remove("open");
  }

  function positionOverlay() {
    if (!activeTarget || !isEligibleMedia(activeTarget)) {
      hideOverlay();
      return;
    }

    const rect = activeTarget.getBoundingClientRect();
    if (rect.bottom < 0 || rect.top > window.innerHeight || rect.right < 0 || rect.left > window.innerWidth) {
      hideOverlay();
      return;
    }

    // Mount inside fullscreen element if active, else document.documentElement
    const mountParent = document.fullscreenElement || document.documentElement;
    if (mountParent && hostEl.parentNode !== mountParent) {
      mountParent.appendChild(hostEl);
    }

    hostEl.style.display = "block";
    const pillRect = pillEl.getBoundingClientRect();
    const pw = pillRect.width || 118;
    const ph = pillRect.height || 30;

    let x = rect.right - pw - INSET;
    let y = rect.top + INSET;
    if (cornerPref === "tl") {
      x = rect.left + INSET;
      y = rect.top + INSET;
    } else if (cornerPref === "bl") {
      x = rect.left + INSET;
      y = rect.bottom - ph - 48; // keep clear of native player control bar
    } else if (cornerPref === "br") {
      x = rect.right - pw - INSET;
      y = rect.bottom - ph - 48;
    }

    x = Math.max(6, Math.min(window.innerWidth - pw - 6, x));
    y = Math.max(6, Math.min(window.innerHeight - ph - 6, y));

    hostEl.style.left = `${Math.round(x)}px`;
    hostEl.style.top = `${Math.round(y)}px`;
  }

  function showForTarget(target) {
    if (!isOverlayAllowedHere() || !isEligibleMedia(target)) return;
    if (activeTarget !== target) {
      closeMenu();
      activeTarget = target;
    }
    clearTimeout(leaveTimer);
    clearTimeout(idleTimer);
    positionOverlay();
    hostEl.style.opacity = "1";

    idleTimer = setTimeout(() => {
      if (!pillHovered && !menuOpen) {
        hostEl.style.opacity = "0.28";
      }
    }, IDLE_MS);
  }

  function hideOverlay() {
    closeMenu();
    clearTimeout(idleTimer);
    clearTimeout(leaveTimer);
    hostEl.style.display = "none";
    activeTarget = null;
  }

  function findMediaAtPoint(x, y) {
    const candidates = document.querySelectorAll("video, audio[controls]");
    let best = null;
    let bestArea = Infinity;
    for (const el of candidates) {
      if (!isEligibleMedia(el)) continue;
      const r = el.getBoundingClientRect();
      if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) {
        const area = r.width * r.height;
        if (area < bestArea) {
          bestArea = area;
          best = el;
        }
      }
    }
    return best;
  }

  mainBtn.addEventListener("click", (e) => {
    e.stopPropagation();
    const payload = extractMediaPayload(activeTarget);
    triggerDownload(payload.isDirectFile ? "direct" : "picker");
  });

  caretBtn.addEventListener("click", (e) => {
    e.stopPropagation();
    if (menuOpen) {
      closeMenu();
    } else {
      openMenu();
    }
  });

  hostEl.addEventListener("mouseenter", () => {
    pillHovered = true;
    clearTimeout(idleTimer);
    clearTimeout(leaveTimer);
    hostEl.style.opacity = "1";
  });

  hostEl.addEventListener("mouseleave", () => {
    pillHovered = false;
    if (!menuOpen) {
      leaveTimer = setTimeout(() => {
        if (!pillHovered && !menuOpen) {
          hostEl.style.opacity = "0";
          setTimeout(() => {
            if (!pillHovered && !menuOpen && hostEl.style.opacity === "0") {
              hostEl.style.display = "none";
            }
          }, 200);
        }
      }, LEAVE_MS);
    }
  });

  let lastMoveTick = 0;
  function onPointerMove(e) {
    if (destroyed || !isOverlayAllowedHere()) return;
    const now = performance.now();
    if (now - lastMoveTick < 60) return;
    lastMoveTick = now;

    if (pillHovered || menuOpen) return;
    const hit = findMediaAtPoint(e.clientX, e.clientY);
    if (hit) {
      showForTarget(hit);
    } else if (activeTarget && !pillHovered && !menuOpen) {
      clearTimeout(leaveTimer);
      leaveTimer = setTimeout(() => {
        if (!pillHovered && !menuOpen) {
          hostEl.style.opacity = "0";
        }
      }, LEAVE_MS);
    }
  }

  function onDocumentClick(e) {
    if (menuOpen && e.target !== hostEl) {
      closeMenu();
    }
  }

  function onScrollOrResize() {
    if (activeTarget && hostEl.style.display !== "none") {
      positionOverlay();
    }
  }

  function onPlayCapture(e) {
    if (destroyed || !isOverlayAllowedHere()) return;
    if (e.target && isEligibleMedia(e.target)) {
      showForTarget(e.target);
    }
  }

  function saveCornerPref(corner) {
    try {
      const host = currentHost();
      if (!host) return;
      chrome.storage.local.get("jdiOverlayCorners", (res) => {
        const map = (res && res.jdiOverlayCorners) || {};
        map[host] = corner;
        chrome.storage.local.set({ jdiOverlayCorners: map });
      });
    } catch {
      // Ignore storage errors.
    }
  }

  function loadSettings() {
    try {
      chrome.storage.local.get(["jdiConfig", "jdiOverlayCorners"], (res) => {
        if (res && res.jdiConfig) {
          settings = {
            extensionEnabled: res.jdiConfig.extensionEnabled ?? true,
            videoOverlayEnabled: res.jdiConfig.videoOverlayEnabled ?? true,
            disabledScanDomains: res.jdiConfig.disabledScanDomains || [],
            disabledOverlayDomains: res.jdiConfig.disabledOverlayDomains || []
          };
          if (!isOverlayAllowedHere()) {
            hideOverlay();
          }
        }
        const host = currentHost();
        if (res && res.jdiOverlayCorners && res.jdiOverlayCorners[host]) {
          cornerPref = res.jdiOverlayCorners[host];
        }
      });
    } catch {
      // Ignore if context invalidated.
    }
  }

  function onStorageChanged(changes, area) {
    if (area === "local" && changes.jdiConfig && changes.jdiConfig.newValue) {
      const s = changes.jdiConfig.newValue;
      settings = {
        extensionEnabled: s.extensionEnabled ?? true,
        videoOverlayEnabled: s.videoOverlayEnabled ?? true,
        disabledScanDomains: s.disabledScanDomains || [],
        disabledOverlayDomains: s.disabledOverlayDomains || []
      };
      if (!isOverlayAllowedHere()) {
        hideOverlay();
      }
    }
  }

  window.addEventListener("pointermove", onPointerMove, true);
  window.addEventListener("click", onDocumentClick, true);
  window.addEventListener("scroll", onScrollOrResize, true);
  window.addEventListener("resize", onScrollOrResize, true);
  document.addEventListener("fullscreenchange", onScrollOrResize, true);
  document.addEventListener("play", onPlayCapture, true);
  try {
    chrome.storage.onChanged.addListener(onStorageChanged);
  } catch {
    // Ignore.
  }

  loadSettings();

  globalThis.__jdiVideoOverlay = {
    teardown() {
      destroyed = true;
      hideOverlay();
      hostEl.remove();
      window.removeEventListener("pointermove", onPointerMove, true);
      window.removeEventListener("click", onDocumentClick, true);
      window.removeEventListener("scroll", onScrollOrResize, true);
      window.removeEventListener("resize", onScrollOrResize, true);
      document.removeEventListener("fullscreenchange", onScrollOrResize, true);
      document.removeEventListener("play", onPlayCapture, true);
      try {
        chrome.storage.onChanged.removeListener(onStorageChanged);
      } catch {
        // Ignore.
      }
    }
  };
})();
