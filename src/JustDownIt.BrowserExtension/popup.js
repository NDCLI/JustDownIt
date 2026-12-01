document.addEventListener("DOMContentLoaded", () => {
  const badge = document.getElementById("connection-badge");
  const toggle = document.getElementById("intercept-toggle");
  const list = document.getElementById("streams-list");
  const empty = document.getElementById("empty-streams");
  const extIdEl = document.getElementById("extension-id");
  const copyBtn = document.getElementById("copy-ext-id");

  if (copyBtn && extIdEl) {
    copyBtn.addEventListener("click", async () => {
      const value = extIdEl.textContent || "";
      if (!value || value === "...") {
        return;
      }

      try {
        await navigator.clipboard.writeText(value);
        copyBtn.textContent = "Copied";
        setTimeout(() => {
          copyBtn.textContent = "Copy";
        }, 1200);
      } catch {
        // Ignore clipboard errors in restricted frames.
      }
    });
  }

  chrome.runtime.sendMessage({ action: "GET_STATE" }, (state) => {
    if (!state) {
      return;
    }

    if (extIdEl && state.extensionId) {
      extIdEl.textContent = state.extensionId;
    }

    if (state.desktopConnected) {
      badge.textContent = "Desktop Connected";
      badge.className = "badge online";
    } else {
      badge.textContent = "Desktop Offline";
      badge.className = "badge offline";
    }

    toggle.checked = Boolean(state.interceptEnabled);
    const streams = Array.isArray(state.streams) ? state.streams : [];
    empty.style.display = streams.length === 0 ? "block" : "none";

    list.innerHTML = "";
    for (const s of streams) {
      const li = document.createElement("li");
      li.className = "stream-item";

      const label = document.createElement("span");
      label.className = "stream-url";
      label.title = s.filename ? `${s.filename} — ${s.url}` : s.url;
      label.textContent = `[${(s.type || "stream").toUpperCase()}] ${s.filename || s.url}`;

      const btn = document.createElement("button");
      btn.className = "dl-btn";
      btn.textContent = "Download";
      btn.addEventListener("click", () => {
        btn.disabled = true;
        btn.textContent = "Sent";
        chrome.runtime.sendMessage({
          action: "DOWNLOAD_STREAM",
          url: s.url,
          filename: s.filename || "",
          mimeType: s.mime || "",
          fileSize: s.fileSize || -1
        });
      });

      li.appendChild(label);
      li.appendChild(btn);
      list.appendChild(li);
    }
  });

  toggle.addEventListener("change", () => {
    chrome.runtime.sendMessage({
      action: "TOGGLE_INTERCEPT",
      enabled: toggle.checked
    });
  });
});
