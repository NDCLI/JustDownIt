const NATIVE_HOST_NAME = "com.justdownit.nativehost";
const LOCAL_BRIDGE_URL = "http://127.0.0.1:17891/ipc";
const DEFAULT_MIN_SIZE_BYTES = 5 * 1024 * 1024; // 5 MB
const DEFAULT_EXTENSIONS = [
  ".zip", ".rar", ".7z", ".tar", ".gz", ".iso", ".exe", ".msi",
  ".mp4", ".mkv", ".webm", ".mp3", ".flac", ".m4a", ".pdf"
];

let config = {
  interceptEnabled: true,
  minFileSizeBytes: DEFAULT_MIN_SIZE_BYTES,
  monitoredExtensions: DEFAULT_EXTENSIONS
};

let configLoaded = false;
let bypassUntilMs = 0;
let desktopConnected = false;
let lastTransport = "offline";
const tabStreams = new Map(); // tabId -> Map<streamUrl, { url, type, mime, pageUrl, title }>

async function ensureConfigLoaded() {
  if (configLoaded) {
    return;
  }

  try {
    const stored = await chrome.storage.local.get("jdiConfig");
    if (stored && stored.jdiConfig) {
      config.interceptEnabled = stored.jdiConfig.interceptEnabled ?? true;
      config.minFileSizeBytes = stored.jdiConfig.minFileSizeBytes ?? DEFAULT_MIN_SIZE_BYTES;
      if (Array.isArray(stored.jdiConfig.monitoredExtensions)) {
        config.monitoredExtensions = stored.jdiConfig.monitoredExtensions;
      }
    }
  } catch {
    // Ignore storage read errors.
  }

  configLoaded = true;
}

async function sendViaLocalBridge(payload) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 1500);
  try {
    const res = await fetch(LOCAL_BRIDGE_URL, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
      signal: controller.signal
    });
    if (!res.ok) {
      return null;
    }

    const data = await res.json();
    desktopConnected = true;
    lastTransport = "local-bridge";
    return data;
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

function sendNative(payload) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST_NAME, payload, (response) => {
        if (chrome.runtime.lastError || !response || response.type === "error") {
          resolve(response || { type: "error", message: chrome.runtime.lastError?.message || "Unavailable" });
          return;
        }

        desktopConnected = true;
        lastTransport = "native-host";
        resolve(response);
      });
    } catch (err) {
      resolve({ type: "error", message: String(err) });
    }
  });
}

async function sendToDesktop(payload) {
  const bridgeRes = await sendViaLocalBridge(payload);
  if (bridgeRes && bridgeRes.type !== "error") {
    return bridgeRes;
  }

  const nativeRes = await sendNative(payload);
  if (nativeRes && nativeRes.type !== "error") {
    return nativeRes;
  }

  desktopConnected = false;
  lastTransport = "offline";
  return nativeRes || { type: "error", message: "Desktop Offline" };
}

async function syncConfigWithDesktop() {
  await ensureConfigLoaded();
  const res = await sendToDesktop({ type: "get_config", requestId: crypto.randomUUID() });
  if (res && res.type === "config_sync") {
    config.minFileSizeBytes = res.minFileSizeBytes ?? DEFAULT_MIN_SIZE_BYTES;
    config.monitoredExtensions = Array.isArray(res.monitoredExtensions)
      ? res.monitoredExtensions
      : DEFAULT_EXTENSIONS;
    await chrome.storage.local.set({ jdiConfig: config });
  }
}

async function getCookieHeaderForUrl(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (!cookies || cookies.length === 0) {
      return "";
    }

    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

function shouldInterceptDownload(downloadItem) {
  if (!config.interceptEnabled) {
    return false;
  }

  if (Date.now() <= bypassUntilMs) {
    return false;
  }

  const url = downloadItem.finalUrl || downloadItem.url || "";
  if (!/^https?:\/\//i.test(url)) {
    return false;
  }

  const mime = (downloadItem.mime || "").toLowerCase();
  if (mime === "text/html" || mime === "application/xhtml+xml") {
    return false;
  }

  const reportedSize = typeof downloadItem.fileSize === "number" && downloadItem.fileSize > 0
    ? downloadItem.fileSize
    : (typeof downloadItem.totalBytes === "number" && downloadItem.totalBytes > 0
      ? downloadItem.totalBytes
      : -1);

  if (reportedSize >= config.minFileSizeBytes) {
    return true;
  }

  const candidateName = (downloadItem.filename || url.split("?")[0] || "").toLowerCase();
  if (config.monitoredExtensions.some((ext) => candidateName.endsWith(ext.toLowerCase()))) {
    return true;
  }

  // Intercept dynamic download links where file size is unknown (-1) at creation time.
  return reportedSize < 0;
}

chrome.runtime.onInstalled.addListener(() => {
  syncConfigWithDesktop();
});

chrome.runtime.onStartup.addListener(() => {
  syncConfigWithDesktop();
});

chrome.downloads.onCreated.addListener(async (downloadItem) => {
  await ensureConfigLoaded();
  if (!shouldInterceptDownload(downloadItem)) {
    return;
  }

  const targetUrl = downloadItem.finalUrl || downloadItem.url;
  try {
    await chrome.downloads.pause(downloadItem.id);
  } catch {
    // Ignore if pause not applicable.
  }

  const reportedSize = typeof downloadItem.fileSize === "number" && downloadItem.fileSize > 0
    ? downloadItem.fileSize
    : (typeof downloadItem.totalBytes === "number" && downloadItem.totalBytes > 0
      ? downloadItem.totalBytes
      : -1);

  const cookies = await getCookieHeaderForUrl(targetUrl);
  const ack = await sendToDesktop({
    type: "add_download",
    requestId: crypto.randomUUID(),
    url: targetUrl,
    filename: downloadItem.filename || "",
    cookies,
    userAgent: navigator.userAgent,
    referer: downloadItem.referrer || "",
    mimeType: downloadItem.mime || "",
    fileSize: reportedSize
  });

  if (ack && ack.ok) {
    try {
      await chrome.downloads.cancel(downloadItem.id);
      await chrome.downloads.erase({ id: downloadItem.id });
    } catch {
      // Ignore cleanup failure.
    }
  } else {
    // Desktop is unreachable or declined — resume browser's native download so user never loses the file.
    try {
      await chrome.downloads.resume(downloadItem.id);
    } catch {
      // Ignore if resume not supported.
    }
  }
});

function detectStreamType(url, contentType) {
  const lowerUrl = (url || "").toLowerCase();
  const lowerMime = (contentType || "").toLowerCase();

  if (lowerUrl.includes(".m3u8") || lowerMime.includes("mpegurl")) {
    return "hls";
  }

  if (lowerUrl.includes(".mpd") || lowerMime.includes("dash+xml")) {
    return "dash";
  }

  if (lowerMime.startsWith("video/") || /\.(mp4|mkv|webm|ts)(\?|$)/i.test(lowerUrl)) {
    return "video";
  }

  return null;
}

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0) {
      return;
    }

    const ctHeader = (details.responseHeaders || []).find(
      (h) => h.name && h.name.toLowerCase() === "content-type"
    );
    const streamType = detectStreamType(details.url, ctHeader?.value);
    if (!streamType) {
      return;
    }

    if (!tabStreams.has(details.tabId)) {
      tabStreams.set(details.tabId, new Map());
    }

    const map = tabStreams.get(details.tabId);
    if (!map.has(details.url)) {
      map.set(details.url, {
        url: details.url,
        type: streamType,
        mime: ctHeader?.value || "",
        detectedAt: Date.now()
      });

      chrome.action.setBadgeText({
        tabId: details.tabId,
        text: String(map.size)
      });
      chrome.action.setBadgeBackgroundColor({
        tabId: details.tabId,
        color: "#2563EB"
      });
    }
  },
  { urls: ["<all_urls>"] },
  ["responseHeaders"]
);

chrome.tabs.onRemoved.addListener((tabId) => {
  tabStreams.delete(tabId);
});

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || !msg.action) {
    return false;
  }

  if (msg.action === "MARK_BYPASS") {
    bypassUntilMs = Date.now() + (msg.durationMs || 2500);
    sendResponse({ ok: true });
    return false;
  }

  if (msg.action === "GET_STATE") {
    (async () => {
      await ensureConfigLoaded();
      const ping = await sendToDesktop({ type: "ping", requestId: crypto.randomUUID() });
      const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
      const streams = activeTab && tabStreams.has(activeTab.id)
        ? Array.from(tabStreams.get(activeTab.id).values())
        : [];
      sendResponse({
        desktopConnected: ping?.type === "pong",
        transport: ping?.type === "pong" ? lastTransport : "offline",
        extensionId: chrome.runtime?.id || "",
        interceptEnabled: config.interceptEnabled,
        streams
      });
    })();
    return true;
  }

  if (msg.action === "TOGGLE_INTERCEPT") {
    config.interceptEnabled = Boolean(msg.enabled);
    chrome.storage.local.set({ jdiConfig: config });
    sendResponse({ interceptEnabled: config.interceptEnabled });
    return false;
  }

  if (msg.action === "DOWNLOAD_STREAM") {
    (async () => {
      const cookies = await getCookieHeaderForUrl(msg.url);
      const ack = await sendToDesktop({
        type: "add_download",
        requestId: crypto.randomUUID(),
        url: msg.url,
        cookies,
        userAgent: navigator.userAgent,
        referer: msg.referer || "",
        mimeType: msg.mimeType || ""
      });
      sendResponse(ack);
    })();
    return true;
  }

  return false;
});
