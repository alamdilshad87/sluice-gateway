// Live dashboard: receives a snapshot every second from /hubs/stats and renders it.
(function () {
  "use strict";

  const $ = (id) => document.getElementById(id);
  const fmt = new Intl.NumberFormat();
  const css = (name) => getComputedStyle(document.documentElement).getPropertyValue(name).trim();

  // WebSockets only, no negotiate round trip: works behind a load balancer without sticky sessions.
  const connection = new signalR.HubConnectionBuilder()
    .withUrl("/hubs/stats", { skipNegotiation: true, transport: signalR.HttpTransportType.WebSockets })
    .withAutomaticReconnect({ nextRetryDelayInMilliseconds: () => 2000 })
    .build();

  connection.on("stats", render);
  connection.onreconnecting(() => setConnected(false, "reconnecting…"));
  connection.onreconnected(async () => { setConnected(true); render(await connection.invoke("GetSnapshot")); });
  connection.onclose(() => setConnected(false, "disconnected"));

  async function start() {
    try {
      await connection.start();
      setConnected(true);
      render(await connection.invoke("GetSnapshot"));
    } catch (err) {
      setConnected(false, "offline, retrying…");
      setTimeout(start, 3000);
    }
  }

  function setConnected(on, text) {
    const el = $("conn");
    el.className = "badge " + (on ? "conn-on" : "conn-off");
    el.textContent = on ? "live" : text;
  }

  let last = null;

  function render(s) {
    last = s;
    $("instance").textContent = s.instance;
    const badge = $("store-badge");
    badge.textContent = "store: " + s.store;
    badge.classList.toggle("warn", s.store.startsWith("Redis down"));

    $("rps").textContent = fmt.format(s.requestsPerSecond);
    $("rps10").textContent = "10 s avg " + fmt.format(s.averageRps10s);
    $("allowed").textContent = fmt.format(s.allowedPerSecond);
    $("rejected").textContent = fmt.format(s.rejectedPerSecond);
    $("total-allowed").textContent = fmt.format(s.totalAllowed) + " total";
    $("total-rejected").textContent = fmt.format(s.totalRejected) + " total";
    $("p95").textContent = s.latencyMs.p95 + " ms";
    $("p50").textContent = "p50 " + s.latencyMs.p50 + " ms · p99 " + s.latencyMs.p99 + " ms";
    $("uptime").textContent = formatDuration(s.uptimeSeconds);

    renderTenants(s.topTenants);
    drawChart(s.series);
  }

  function renderTenants(tenants) {
    const body = $("tenants");
    body.replaceChildren();
    if (!tenants.length) {
      const tr = document.createElement("tr");
      tr.innerHTML = '<td colspan="6" class="empty">No traffic in the last minute.</td>';
      body.append(tr);
      return;
    }
    for (const t of tenants) {
      const rate = t.requests ? t.rejected / t.requests : 0;
      const tr = document.createElement("tr");
      tr.append(
        cell(t.tenant), cell(t.plan),
        cell(fmt.format(t.requests), "num"), cell(fmt.format(t.rejected), "num"), cell(fmt.format(t.rps), "num"));
      const barCell = document.createElement("td");
      barCell.innerHTML = '<div class="bar" title="' + Math.round(rate * 100) + '% rejected"><span></span></div>';
      barCell.querySelector("span").style.width = (rate * 100).toFixed(1) + "%";
      tr.append(barCell);
      body.append(tr);
    }
  }

  function cell(text, cls) {
    const td = document.createElement("td");
    td.textContent = text;
    if (cls) td.className = cls;
    return td;
  }

  function drawChart(series) {
    const canvas = $("chart");
    const dpr = window.devicePixelRatio || 1;
    const width = canvas.clientWidth, height = canvas.clientHeight || 260;
    canvas.width = width * dpr;
    canvas.height = height * dpr;
    const ctx = canvas.getContext("2d");
    ctx.scale(dpr, dpr);
    ctx.clearRect(0, 0, width, height);

    const pad = { left: 44, right: 10, top: 10, bottom: 22 };
    const w = width - pad.left - pad.right, h = height - pad.top - pad.bottom;
    // Four gridlines at a "nice" step (1, 2, 5 × 10^n) so every axis label is a round number.
    const step = niceStep(Math.max(1, ...series.map((p) => Math.max(p.allowed, p.rejected))) / 4);
    const max = step * 4;
    const x = (i) => pad.left + (series.length <= 1 ? 0 : (i / (series.length - 1)) * w);
    const y = (v) => pad.top + h - (v / max) * h;

    ctx.font = "12px system-ui, sans-serif";
    ctx.fillStyle = css("--muted");
    ctx.strokeStyle = css("--grid");
    ctx.lineWidth = 1;
    for (let i = 0; i <= 4; i++) {
      const v = step * i, yy = Math.round(y(v)) + 0.5;
      ctx.beginPath(); ctx.moveTo(pad.left, yy); ctx.lineTo(pad.left + w, yy); ctx.stroke();
      ctx.textAlign = "right"; ctx.textBaseline = "middle";
      ctx.fillText(fmt.format(Math.round(v)), pad.left - 6, yy);
    }
    ctx.textAlign = "left"; ctx.textBaseline = "top";
    ctx.fillText("-60 s", pad.left, pad.top + h + 6);
    ctx.textAlign = "right";
    ctx.fillText("now", pad.left + w, pad.top + h + 6);

    line(series.map((p) => p.allowed), css("--ok"));
    line(series.map((p) => p.rejected), css("--bad"));

    function line(values, color) {
      ctx.beginPath();
      values.forEach((v, i) => (i ? ctx.lineTo(x(i), y(v)) : ctx.moveTo(x(i), y(v))));
      ctx.strokeStyle = color;
      ctx.lineWidth = 2;
      ctx.lineJoin = "round";
      ctx.stroke();
    }
  }

  function niceStep(v) {
    if (v <= 1) return 1;
    const p = Math.pow(10, Math.floor(Math.log10(v)));
    for (const m of [1, 2, 5, 10]) if (m * p >= v) return m * p;
    return 10 * p;
  }

  function formatDuration(sec) {
    const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
    return (h ? h + "h " : "") + (h || m ? m + "m " : "") + s + "s";
  }

  window.addEventListener("resize", () => last && drawChart(last.series));
  start();
})();
