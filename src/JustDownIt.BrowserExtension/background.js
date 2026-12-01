const NATIVE_HOST_NAME = "com.justdownit.nativehost";
const LOCAL_BRIDGE_URL = "http://127.0.0.1:17891/ipc";
const DEFAULT_MIN_SIZE_BYTES = 5 * 1024 * 1024; // 5 MB
const DEFAULT_EXTENSIONS = [
  ".zip", ".rar", ".7z", ".tar", ".gz", ".iso", ".exe", ".msi",
  ".mp4", ".mkv", ".webm", ".mp3", ".flac", ".m4a", ".pdf"
];

const DEFAULT_IGNORED_DOMAINS = ["localhost", "127.0.0.1"];

let config = {
  interceptEnabled: true,
  minFileSizeBytes: DEFAULT_MIN_SIZE_BYTES,
  monitoredExtensions: DEFAULT_EXTENSIONS,
  ignoredDomains: DEFAULT_IGNORED_DOMAINS
};

let configLoaded = false;
let lastConfigSyncMs = 0;
let bypassUntilMs = 0;
let desktopConnected = false;
let lastTransport = "offline";
const tabStreams = new Map(); // tabId -> Map<streamUrl, { url, type, mime, filename, pageUrl, title }>
const headerMetadataCache = new Map(); // url -> { filename, mime, size, ts }
const handledDownloadIds = new Set();

function parseContentDispositionFilename(headerValue) {
  if (!headerValue) {
    return "";
  }

  // RFC 5987 filename*=UTF-8''...
  const starMatch = headerValue.match(/filename\*\s*=\s*(?:UTF-8''|utf-8'')?([^;\r\n]+)/i);
  if (starMatch && starMatch[1]) {
    let raw = starMatch[1].trim().replace(/^["']|["']$/g, "");
    const parts = raw.split("''");
    if (parts.length === 2) {
      raw = parts[1];
    }
    try {
      raw = decodeURIComponent(raw);
    } catch {
      // Keep raw if malformed.
    }
    const leaf = raw.split(/[\\/]/).pop()?.trim();
    if (leaf) {
      return leaf;
    }
  }

  // Standard filename="..."
  const basicMatch = headerValue.match(/filename\s*=\s*"([^"]+)"/i) ||
                     headerValue.match(/filename\s*=\s*([^;\r\n]+)/i);
  if (basicMatch && basicMatch[1]) {
    const leaf = basicMatch[1].trim().replace(/^["']|["']$/g, "").split(/[\\/]/).pop()?.trim();
    if (leaf) {
      return leaf;
    }
  }

  return "";
}

function cacheHeaderMetadata(url, filename, mime, size) {
  if (!url) {
    return;
  }

  headerMetadataCache.set(url, {
    filename: filename || "",
    mime: mime || "",
    size: typeof size === "number" && size > 0 ? size : -1,
    ts: Date.now()
  });

  if (headerMetadataCache.size > 200) {
    const oldestKey = headerMetadataCache.keys().next().value;
    if (oldestKey) {
      headerMetadataCache.delete(oldestKey);
    }
  }
}

function getCachedHeaderMetadata(url) {
  if (!url) {
    return null;
  }

  const entry = headerMetadataCache.get(url);
  if (!entry) {
    return null;
  }

  if (Date.now() - entry.ts > 120_000) {
    headerMetadataCache.delete(url);
    return null;
  }

  return entry;
}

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
      if (Array.isArray(stored.jdiConfig.ignoredDomains)) {
        config.ignoredDomains = stored.jdiConfig.ignoredDomains;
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
    config.minFileSizeBytes = typeof res.minFileSizeBytes === "number" && res.minFileSizeBytes >= 0
      ? res.minFileSizeBytes
      : DEFAULT_MIN_SIZE_BYTES;
    config.monitoredExtensions = Array.isArray(res.monitoredExtensions)
      ? res.monitoredExtensions
      : DEFAULT_EXTENSIONS;
    config.ignoredDomains = Array.isArray(res.ignoredDomains)
      ? res.ignoredDomains
      : DEFAULT_IGNORED_DOMAINS;
    lastConfigSyncMs = Date.now();
    await chrome.storage.local.set({ jdiConfig: config });
  }
}

function isDomainIgnored(urlString) {
  if (!urlString || !Array.isArray(config.ignoredDomains) || config.ignoredDomains.length === 0) {
    return false;
  }

  let host = "";
  try {
    host = new URL(urlString).hostname.toLowerCase();
  } catch {
    return false;
  }

  if (!host) {
    return false;
  }

  return config.ignoredDomains.some((rawDomain) => {
    const domain = String(rawDomain || "").trim().toLowerCase().replace(/^\*\.|^\.+|\.+$/g, "");
    return domain.length > 0 && (host === domain || host.endsWith("." + domain));
  });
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

  if (isDomainIgnored(url) || isDomainIgnored(downloadItem.referrer || "")) {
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

async function interceptBrowserDownload(downloadItem, explicitFilename) {
  if (!downloadItem || handledDownloadIds.has(downloadItem.id)) {
    return;
  }

  await ensureConfigLoaded();
  if (!shouldInterceptDownload(downloadItem)) {
    return;
  }

  handledDownloadIds.add(downloadItem.id);
  if (handledDownloadIds.size > 200) {
    const oldest = handledDownloadIds.values().next().value;
    if (oldest !== undefined) {
      handledDownloadIds.delete(oldest);
    }
  }

  const targetUrl = downloadItem.finalUrl || downloadItem.url;
  try {
    await chrome.downloads.pause(downloadItem.id);
  } catch {
    // Ignore if pause not applicable.
  }

  const cached = getCachedHeaderMetadata(targetUrl) || getCachedHeaderMetadata(downloadItem.url);
  const resolvedFilename =
    (explicitFilename && explicitFilename.trim()) ||
    (downloadItem.filename && downloadItem.filename.split(/[\\/]/).pop()?.trim()) ||
    (cached && cached.filename) ||
    "";

  const reportedSize = typeof downloadItem.fileSize === "number" && downloadItem.fileSize > 0
    ? downloadItem.fileSize
    : (typeof downloadItem.totalBytes === "number" && downloadItem.totalBytes > 0
      ? downloadItem.totalBytes
      : (cached && cached.size > 0 ? cached.size : -1));

  const resolvedMime = downloadItem.mime || (cached && cached.mime) || "";
  const cookies = await getCookieHeaderForUrl(targetUrl);

  const ack = await sendToDesktop({
    type: "add_download",
    requestId: crypto.randomUUID(),
    url: targetUrl,
    filename: resolvedFilename,
    cookies,
    userAgent: navigator.userAgent,
    referer: downloadItem.referrer || "",
    mimeType: resolvedMime,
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
}

// On Chromium (Chrome, Edge, Brave, Cốc Cốc, Vivaldi, Opera), onDeterminingFilename fires
// with the exact server-resolved filename & size BEFORE writing to disk.
if (chrome.downloads && chrome.downloads.onDeterminingFilename) {
  chrome.downloads.onDeterminingFilename.addListener((downloadItem, suggest) => {
    const leafName = downloadItem.filename
      ? downloadItem.filename.split(/[\\/]/).pop()?.trim() || ""
      : "";
    interceptBrowserDownload(downloadItem, leafName);
    suggest();
  });
} else {
  // Firefox fallback (onDeterminingFilename is Chromium-only)
  chrome.downloads.onCreated.addListener((downloadItem) => {
    interceptBrowserDownload(downloadItem, "");
  });
}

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
    const headers = details.responseHeaders || [];
    const ctHeader = headers.find((h) => h.name && h.name.toLowerCase() === "content-type");
    const cdHeader = headers.find((h) => h.name && h.name.toLowerCase() === "content-disposition");
    const clHeader = headers.find((h) => h.name && h.name.toLowerCase() === "content-length");

    const cdFilename = parseContentDispositionFilename(cdHeader?.value || "");
    const contentLength = clHeader?.value ? parseInt(clHeader.value, 10) : -1;

    if (cdFilename || (ctHeader?.value && details.url)) {
      cacheHeaderMetadata(details.url, cdFilename, ctHeader?.value || "", contentLength);
    }

    if (details.tabId < 0) {
      return;
    }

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
        filename: cdFilename || "",
        fileSize: contentLength > 0 ? contentLength : -1,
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
      if (ping?.type === "pong" && Date.now() - lastConfigSyncMs > 15_000) {
        await syncConfigWithDesktop();
      }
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
      const cached = getCachedHeaderMetadata(msg.url);
      const cookies = await getCookieHeaderForUrl(msg.url);
      const ack = await sendToDesktop({
        type: "add_download",
        requestId: crypto.randomUUID(),
        url: msg.url,
        filename: msg.filename || (cached && cached.filename) || "",
        cookies,
        userAgent: navigator.userAgent,
        referer: msg.referer || "",
        mimeType: msg.mimeType || (cached && cached.mime) || "",
        fileSize: typeof msg.fileSize === "number" && msg.fileSize > 0
          ? msg.fileSize
          : (cached && cached.size > 0 ? cached.size : -1)
      });
      sendResponse(ack);
    })();
    return true;
  }

  return false;
});
