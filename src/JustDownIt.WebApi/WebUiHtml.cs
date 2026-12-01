namespace JustDownIt.WebApi;

internal static class WebUiHtml
{
    public const string IndexHtml = """
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>JustDownIt Remote</title>
  <style>
    :root { --bg: #0f1218; --card: #171c26; --border: #272f3d; --accent: #3b82f6; --text: #f3f4f6; --muted: #9ca3af; }
    * { box-sizing: border-box; }
    body { margin: 0; padding: 16px; font-family: "Segoe UI", system-ui, sans-serif; background: var(--bg); color: var(--text); }
    .wrap { max-width: 760px; margin: 0 auto; }
    header { display: flex; justify-content: space-between; align-items: center; margin-bottom: 14px; }
    h1 { margin: 0; font-size: 20px; }
    .stats { font-size: 13px; color: var(--muted); }
    .card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 12px; margin-bottom: 12px; }
    .row { display: flex; gap: 8px; flex-wrap: wrap; }
    input { flex: 1; min-width: 180px; background: #0b0e14; color: var(--text); border: 1px solid var(--border); border-radius: 6px; padding: 8px 10px; }
    button { background: var(--accent); color: white; border: none; border-radius: 6px; padding: 8px 12px; cursor: pointer; font-weight: 600; }
    button.sec { background: #334155; }
    button.danger { background: #dc2626; }
    .item { padding: 10px 0; border-bottom: 1px solid var(--border); }
    .item:last-child { border-bottom: none; }
    .meta { display: flex; justify-content: space-between; font-size: 12px; color: var(--muted); margin: 4px 0; }
    .bar { height: 6px; background: #0b0e14; border-radius: 999px; overflow: hidden; margin: 6px 0; }
    .fill { height: 100%; background: var(--accent); }
  </style>
</head>
<body>
  <div class="wrap">
    <header>
      <h1>JustDownIt Remote</h1>
      <div id="stats" class="stats">Connecting...</div>
    </header>

    <div class="card row">
      <input id="apiKey" type="password" placeholder="API Key (X-Api-Key)" />
      <button class="sec" onclick="saveKey()">Connect</button>
    </div>

    <div class="card row">
      <input id="newUrl" type="url" placeholder="https://example.com/file.zip" />
      <button onclick="addDownload()">Add URL</button>
    </div>

    <div class="card" id="list">No downloads loaded.</div>
  </div>

  <script>
    const keyInput = document.getElementById("apiKey");
    keyInput.value = localStorage.getItem("jdi_api_key") || "";

    function saveKey() {
      localStorage.setItem("jdi_api_key", keyInput.value.trim());
      refresh();
    }

    function headers() {
      return { "Content-Type": "application/json", "X-Api-Key": keyInput.value.trim() };
    }

    async function api(path, method = "GET", body = null) {
      const res = await fetch(path, { method, headers: headers(), body: body ? JSON.stringify(body) : null });
      if (res.status === 401) throw new Error("Unauthorized — enter valid API Key");
      if (res.status === 204) return null;
      return res.json();
    }

    async function addDownload() {
      const url = document.getElementById("newUrl").value.trim();
      if (!url) return;
      await api("/api/downloads", "POST", { url });
      document.getElementById("newUrl").value = "";
      refresh();
    }

    async function action(id, act) {
      if (act === "delete") await api(`/api/downloads/${id}`, "DELETE");
      else await api(`/api/downloads/${id}/${act}`, "POST");
      refresh();
    }

    async function refresh() {
      if (!keyInput.value.trim()) return;
      try {
        const [stats, items] = await Promise.all([api("/api/stats"), api("/api/downloads")]);
        document.getElementById("stats").textContent = `Active: ${stats.activeCount} · ${Math.round(stats.aggregateSpeedBps / 1024)} KB/s · ${stats.powerProfile}`;
        const list = document.getElementById("list");
        if (!items.length) { list.textContent = "Queue is empty."; return; }
        list.innerHTML = items.map(d => {
          const pct = d.totalBytes > 0 ? Math.min(100, Math.round((d.downloadedBytes / d.totalBytes) * 100)) : 0;
          return `<div class="item">
            <div><strong>${d.filename}</strong></div>
            <div class="meta"><span>${d.status}</span><span>${pct}% (${d.downloadedBytes} / ${d.totalBytes})</span></div>
            <div class="bar"><div class="fill" style="width:${pct}%"></div></div>
            <div class="row">
              <button class="sec" onclick="action('${d.id}','pause')">Pause</button>
              <button onclick="action('${d.id}','resume')">Resume</button>
              <button class="danger" onclick="action('${d.id}','delete')">Delete</button>
            </div>
          </div>`;
        }).join("");
      } catch (e) {
        document.getElementById("stats").textContent = e.message;
      }
    }

    setInterval(refresh, 2000);
    refresh();
  </script>
</body>
</html>
""";
}
