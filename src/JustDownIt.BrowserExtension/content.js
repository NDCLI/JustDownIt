// Track Alt/Ctrl modifier clicks so holding Alt or Ctrl bypasses JustDownIt and uses the browser's native downloader.
(function () {
  function reportBypass(event) {
    if (event.altKey || event.ctrlKey || event.metaKey) {
      try {
        chrome.runtime.sendMessage({ action: "MARK_BYPASS", durationMs: 2500 });
      } catch {
        // Ignore if service worker is waking up.
      }
    }
  }

  window.addEventListener("mousedown", reportBypass, true);
  window.addEventListener("click", reportBypass, true);
})();
