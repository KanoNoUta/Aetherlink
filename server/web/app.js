"use strict";
// Aetherlink 控制台 (原生 JS, 无构建)
const $ = (s, el = document) => el.querySelector(s);
const $$ = (s, el = document) => [...el.querySelectorAll(s)];
const esc = (v) => String(v ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const fmtTime = (ts) => (ts ? new Date(ts * 1000).toLocaleString("zh-CN", { hour12: false }) : "-");
// 日志时间: 今天只显示时分秒, 更早的显示 月/日 时:分 (鼠标停上去看完整时间)
const fmtShort = (ts) => {
  if (!ts) return "-";
  const d = new Date(ts * 1000), p = (n) => String(n).padStart(2, "0");
  const hm = `${p(d.getHours())}:${p(d.getMinutes())}`;
  return d.toDateString() === new Date().toDateString() ? `${hm}:${p(d.getSeconds())}` : `${d.getMonth() + 1}/${d.getDate()} ${hm}`;
};
const agoText = (ts) => {
  const s = Math.max(0, Date.now() / 1000 - ts);
  if (s < 10) return "刚刚";
  if (s < 60) return `${s | 0} 秒前`;
  if (s < 3600) return `${(s / 60) | 0} 分钟前`;
  if (s < 86400) return `${(s / 3600) | 0} 小时前`;
  return `${(s / 86400) | 0} 天前`;
};
// 相对时间: 鼠标停上去看具体时间, 每 20 秒自动刷新文字 (不用等整页刷新)
const ago = (ts) => (ts ? `<span class="ago" data-ts="${+ts}" title="${esc(fmtTime(ts))}">${agoText(ts)}</span>` : "-");
setInterval(() => $$(".ago[data-ts]").forEach((el) => { el.textContent = agoText(+el.dataset.ts); }), 20000);
const TAB_NAMES = { overview: "总览", accounts: "账号", orders: "老板订单", devices: "机器码", proxies: "代理", agents: "训练机", events: "日志" };

const S = { tab: "overview", me: null, ws: null, prompts: new Map(), jobs: new Map(), cache: {}, refreshTimer: null };
const LOGIN_TYPES = { Static: "账号密码", Slide: "一键登录", QRCode: "扫码登录", QuickLogin: "快速登录", WeGame: "WeGame" };

async function api(method, path, body) {
  const res = await fetch(path, {
    method,
    headers: body !== undefined ? { "Content-Type": "application/json" } : {},
    body: body !== undefined ? JSON.stringify(body) : undefined,
    credentials: "same-origin",
  });
  let data = null;
  try { data = await res.json(); } catch { /* empty */ }
  if (res.status === 401) { showLogin(); throw new Error("未登录"); }
  if (!res.ok) throw new Error((data && data.error) || `HTTP ${res.status}`);
  return data;
}
const GET = (p) => api("GET", p);
const POST = (p, b = {}) => api("POST", p, b);
const PATCH = (p, b = {}) => api("PATCH", p, b);
const DEL = (p) => api("DELETE", p);

function toast(msg, isErr = false) {
  const box = $("#toasts");
  msg = String(msg ?? "");
  [...box.children].filter((x) => x.dataset.msg === msg).forEach((x) => x.remove());
  const t = document.createElement("div");
  t.className = "toast" + (isErr ? " err" : "");
  t.dataset.msg = msg;
  t.title = "点击关闭";
  t.innerHTML = `<i></i><span></span>`;
  t.lastChild.textContent = msg;
  const bye = () => { t.classList.add("out"); setTimeout(() => t.remove(), 250); };
  t.onclick = bye;
  box.appendChild(t);
  while (box.children.length > 5) box.firstChild.remove();
  setTimeout(bye, isErr ? 8000 : 3500);
}

// 确认框 (替代浏览器自带的 confirm): 回车 = 确定, Esc / 点外面 = 取消
function ask(msg, { title = "确认", ok = "确定", danger = false } = {}) {
  return new Promise((done) => {
    const box = $("#ask"), body = $("#askBody");
    body.innerHTML = `<h2>${esc(title)}</h2><p class="ask-msg">${esc(msg)}</p>
      <div class="form-actions"><button class="ghost" id="askNo">取消</button><button class="${danger ? "danger solid" : ""}" id="askYes">${esc(ok)}</button></div>`;
    box.classList.remove("hidden");
    const finish = (v) => { S.askKey = null; box.classList.add("hidden"); body.innerHTML = ""; done(v); };
    S.askKey = (e) => {
      if (e.key === "Escape") { e.preventDefault(); finish(false); }
      else if (e.key === "Enter" && !e.isComposing) { e.preventDefault(); finish(true); }
    };
    $("#askYes", body).onclick = () => finish(true);
    $("#askNo", body).onclick = () => finish(false);
    box.onmousedown = (e) => { if (e.target === box) finish(false); };
    setTimeout(() => $("#askYes", body)?.focus(), 30);
  });
}
async function act(fn, okMsg) {
  try { const r = await fn(); if (okMsg) toast(okMsg); return r; } catch (e) { toast(e.message, true); throw e; }
}

// ---------- modal ----------
function modal(html, onMount) {
  const body = $("#modalBody");
  delete body.dataset.form; delete body.dataset.prompt; delete body.dataset.live;
  body.innerHTML = `<button class="modal-x" title="关闭 (Esc)" onclick="closeModal()">×</button>` + html;
  wrapTables(body);
  const opening = $("#modal").classList.contains("hidden");
  $("#modal").classList.remove("hidden");
  document.body.classList.add("modal-open");
  if (opening) body.scrollTop = 0;
  onMount && onMount(body);
}
function closeModal() {
  $("#modal").classList.add("hidden"); $("#modalBody").innerHTML = "";
  document.body.classList.remove("modal-open");
  delete $("#modalBody").dataset.form; delete $("#modalBody").dataset.prompt; delete $("#modalBody").dataset.live;
}
// 表格外面套一层可横向滚动的框 (手机上不把字挤成一列)
function wrapTables(root) {
  $$("table", root).forEach((t) => {
    if (t.parentElement.classList.contains("tbl") || t.closest(".loot-table")) return;
    const w = document.createElement("div");
    w.className = "tbl" + (t.classList.contains("log") ? " tbl-log" : "");
    t.replaceWith(w); w.appendChild(t);
  });
}
$("#modal").addEventListener("mousedown", (e) => { if (e.target.id === "modal") closeModal(); });

// 账号下的角色: 按大区分组, 「角色@服务器」; 当前不在原服的标出所在服务器
function charList(a) {
  if (!a.characters.length) return a.roles_scanned_at ? `<div class="muted">没有角色</div>` : "";
  const by = {};
  for (const c of a.characters) (by[c.home_dc || "?"] ||= []).push(c);
  return Object.entries(by).map(([dc, cs]) => `<div class="muted">${dc === "?" ? "" : `<span class="tag">${esc(dc)}</span>`}${cs.map((c) =>
    esc(c.name + "@" + (c.home_world || "?")) + (c.last_world && c.home_world && c.last_world !== c.home_world ? ` <span class="warn">(在 ${esc((c.last_dc && c.last_dc !== c.home_dc ? c.last_dc + "·" : "") + c.last_world)})</span>` : "")).join(", ")}</div>`).join("")
    + (a.roles_scanned_at ? `<div class="muted" style="font-size:11px">角色读取于 ${new Date(a.roles_scanned_at * 1000).toLocaleString()}</div>` : "");
}

// 账号没设大区时, 上号前先选一个 (存到账号上, 下次不再问)
function pickArea(a, then) {
  const areas = S.cache.areas || [];
  if (!areas.length) return toast("训练机还没上报大区列表", true);
  formModal(`${a.label}: 选择大区`, [{ name: "area_name", label: "大区", type: "select", value: areas[0].AreaName, options: areas.map((x) => [x.AreaName, x.AreaName]) }],
    async (v) => { await PATCH(`/api/accounts/${a.id}`, { area_name: v.area_name }); a.area_name = v.area_name; setTimeout(then, 0); }, "保存并上号");
}

function formModal(title, fields, onSubmit, submitText = "保存") {
  const rows = fields.map((f) => {
    const id = "f_" + f.name;
    let input;
    if (f.type === "select") input = `<select id="${id}">${f.options.map(([v, t]) => `<option value="${esc(v)}" ${String(v) === String(f.value ?? "") ? "selected" : ""}>${esc(t)}</option>`).join("")}</select>`;
    else if (f.type === "textarea") input = `<textarea id="${id}" placeholder="${esc(f.placeholder || "")}">${esc(f.value || "")}</textarea>`;
    else if (f.type === "checkbox") input = `<label class="check"><input type="checkbox" id="${id}" ${f.value ? "checked" : ""}> ${esc(f.hint || "")}</label>`;
    else input = `<input id="${id}" type="${f.type || "text"}" value="${esc(f.value ?? "")}" placeholder="${esc(f.placeholder || "")}">`;
    return f.type === "textarea" ? `<label class="full" style="text-align:left">${esc(f.label)}</label><div class="full">${input}</div>` : `<label>${esc(f.label)}</label><div>${input}</div>`;
  }).join("");
  modal(`<h2>${esc(title)}</h2><div class="form fm">${rows}</div><p class="error" id="formErr"></p>
    <div class="form-actions"><span class="muted kbd-hint">回车提交 · Esc 关闭</span><button class="ghost" id="fCancel">取消</button><button id="fOk">${esc(submitText)}</button></div>`, (el) => {
    el.dataset.form = "1";
    $("#fCancel", el).onclick = closeModal;
    const ok = $("#fOk", el);
    ok.onclick = async () => {
      if (ok.disabled) return;
      const v = {};
      for (const f of fields) {
        const inp = $("#f_" + f.name, el);
        v[f.name] = f.type === "checkbox" ? inp.checked : inp.value;
      }
      ok.disabled = true; ok.textContent = "处理中…"; $("#formErr", el).textContent = "";
      try { await onSubmit(v); if ($("#fOk") === ok) closeModal(); }
      catch (e) { $("#formErr", el).textContent = e.message; ok.disabled = false; ok.textContent = submitText; }
    };
    setTimeout(() => { const f = $(".form input:not([type=checkbox]), .form textarea", el); if (f && !el.contains(document.activeElement)) { f.focus(); f.select?.(); } }, 30);
  });
}

// ---------- auth ----------
function showLogin() {
  $("#main").classList.add("hidden"); $("#login").classList.remove("hidden"); $("#wsBanner").classList.add("hidden");
  if (S.ws) { S.ws.onclose = null; S.ws.close(); S.ws = null; }
  document.title = "登录 · Aetherlink";
  setTimeout(() => $("#loginPassword").focus(), 30);
}
$("#loginForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  const b = $("#loginForm button[type=submit]");
  b.disabled = true; b.textContent = "登录中…"; $("#loginError").textContent = "";
  try { await POST("/api/login", { password: $("#loginPassword").value }); $("#loginPassword").value = ""; await boot(); }
  catch (err) { $("#loginError").textContent = err.message; $("#loginPassword").select(); }
  finally { b.disabled = false; b.textContent = "登录"; }
});
$("#logoutBtn").onclick = async () => { await POST("/api/logout"); showLogin(); };

// ---------- realtime ----------
function connectWs() {
  const ws = new WebSocket((location.protocol === "https:" ? "wss://" : "ws://") + location.host + "/ws/ui");
  S.ws = ws;
  ws.onopen = () => {
    $("#wsState").className = "dot on"; $("#wsState").title = "实时连接正常";
    clearTimeout(S.wsDownTimer); $("#wsBanner").classList.add("hidden");
    if (S.wsWasDown) { S.wsWasDown = false; scheduleRefresh(); }
  };
  ws.onclose = () => {
    $("#wsState").className = "dot off"; $("#wsState").title = "实时连接断开, 正在重连";
    S.wsWasDown = true;
    clearTimeout(S.wsDownTimer);
    S.wsDownTimer = setTimeout(() => { if (S.ws === ws) $("#wsBanner").classList.remove("hidden"); }, 4000);
    if (S.ws === ws) setTimeout(connectWs, 3000);
  };
  ws.onmessage = (m) => {
    let msg; try { msg = JSON.parse(m.data); } catch { return; }
    const d = msg.data;
    switch (msg.type) {
      case "prompt": S.prompts.set(d.promptId, d); renderPrompts(); openPrompt(d); break;
      case "prompt.closed": S.prompts.delete(d.promptId); renderPrompts(); if ($("#modalBody").dataset.prompt === d.promptId) closeModal(); break;
      case "job": if (d) { S.jobs.set(d.jobId, d); if (d.state === "done") toast(`${d.label}: ${d.message}`); if (d.state === "failed") toast(`${d.label}: ${d.message}`, true); } scheduleRefresh(); break;
      case "event": if (S.tab === "events" || S.tab === "overview") scheduleRefresh(); break;
      case "agent.stats": document.querySelectorAll(`[data-agent-stats="${d.agentId}"]`).forEach((el) => { el.innerHTML = agentStats(d.stats, el.dataset.compact === "1"); }); break;
      default: scheduleRefresh();
    }
  };
}
function scheduleRefresh() {
  if ($("#modal").classList.contains("hidden") === false && !$("#modalBody").dataset.live) return; // 弹窗编辑时不刷新
  clearTimeout(S.refreshTimer);
  S.refreshTimer = setTimeout(() => render(false), 400);
}

// ---------- prompts (二维码/验证码/短信) ----------
function renderPrompts() {
  const bar = $("#promptBar");
  const list = [...S.prompts.values()];
  bar.classList.toggle("hidden", list.length === 0);
  const accName = (id) => ((S.cache.accounts || []).find((a) => a.id === id) || {}).label || `账号#${id}`;
  bar.innerHTML = `<b>待处理 ${list.length}:</b>` + list.map((p) => `<span class="item" data-pid="${esc(p.promptId)}" title="点开处理">${esc(p.title || p.kind)} · ${esc(accName(p.accountId))}</span>`).join("");
  setTitle();
  $$(".item", bar).forEach((el) => el.onclick = () => openPrompt(S.prompts.get(el.dataset.pid)));
}
function openPrompt(p) {
  if (!p) return;
  const acc = (S.cache.accounts || []).find((a) => a.id === p.accountId);
  const who = acc ? `${acc.label} (${acc.username || "-"})` : `账号#${p.accountId}`;
  let body = "";
  const needsInput = ["captcha", "text", "sms"].includes(p.kind);
  if (p.kind === "qrcode") body = `<p>用叨鱼 / 盛趣 App 扫码:</p><div class="qr"><img src="data:image/png;base64,${p.imageB64}"></div>`;
  else if (p.kind === "verify_code") body = `<p>在手机 App 上确认, 核对数字:</p><div class="code">${esc(p.text)}</div>`;
  else if (p.kind === "captcha") body = `<p>${esc(p.text)}</p><div class="captcha qr"><img src="data:image/png;base64,${p.imageB64}"></div>`;
  else body = `<p style="white-space:pre-wrap">${esc(p.text)}</p>`;
  modal(`<h2>${esc(p.title || "登录")}</h2><p class="muted">${esc(who)}</p>${body}
    ${needsInput ? `<input id="pv" style="width:100%;margin-top:10px" placeholder="输入后回车" value="${esc(p.default || "")}" autocomplete="one-time-code">` : ""}
    <div class="form-actions">
      ${p.kind === "captcha" ? `<button class="ghost" id="pRefresh">换一张</button>` : ""}
      <button class="danger" id="pCancel">取消登录</button>
      <button class="ghost" id="pHide">稍后</button>
      ${needsInput ? `<button id="pOk">提交</button>` : ""}
    </div>`, (el) => {
    el.dataset.prompt = p.promptId;
    el.dataset.live = "1";
    const send = (b) => act(() => POST(`/api/prompts/${p.promptId}`, b)).then(() => { if (b.action !== "refresh") { S.prompts.delete(p.promptId); renderPrompts(); closeModal(); } });
    $("#pHide", el).onclick = closeModal;
    $("#pCancel", el).onclick = () => send({ cancel: true });
    if ($("#pOk", el)) {
      $("#pOk", el).onclick = () => send({ value: $("#pv", el).value });
      $("#pv", el).onkeydown = (e) => { if (e.key === "Enter") send({ value: $("#pv", el).value }); };
      setTimeout(() => $("#pv", el)?.focus(), 50);
    }
    if ($("#pRefresh", el)) $("#pRefresh", el).onclick = () => send({ action: "refresh" });
  });
}

// ---------- views ----------
const views = {};

views.overview = async () => {
  const o = await GET("/api/overview");
  S.cache.agents = o.agents;
  o.prompts.forEach((p) => S.prompts.set(p.promptId, p)); renderPrompts();
  const c = o.counts;
  const jobs = o.jobs.slice(0, 15);
  return `<h2>总览</h2>
  <div class="grid">
    <a class="card stat-card" href="#agents"><div class="muted">训练机在线</div><div class="stat">${c.agentsOnline} <small>/ ${o.agents.length}</small></div></a>
    <a class="card stat-card" href="#accounts"><div class="muted">游戏客户端在线</div><div class="stat">${c.clientsOnline}</div></a>
    <a class="card stat-card" href="#accounts"><div class="muted">账号</div><div class="stat">${c.accounts}</div></a>
    <a class="card stat-card" href="#devices"><div class="muted">机器码 / 代理</div><div class="stat">${c.devices} <small>/ ${c.proxies}</small></div></a>
  </div>
  <div class="cols">
    <div><h3>训练机</h3>${agentTable(o.agents, true)}</div>
    <div><h3>最近登录任务</h3>${jobs.length ? `<table><tr><th>账号</th><th>状态</th><th>信息</th><th>时间</th></tr>${jobs.map((j) => `<tr><td>${esc(j.label)}</td><td>${jobState(j.state)}</td><td>${esc(j.message)}</td><td>${ago(j.updatedAt)}</td></tr>`).join("")}</table>` : `<p class="muted">暂无</p>`}</div>
  </div>
  <h3>在线客户端</h3>${clientTable(o.clients)}
  <h3>最近日志</h3>${eventTable(o.events.slice(0, 20))}`;
};

function jobState(s) {
  const m = { queued: ["排队", ""], running: ["登录中", "warn"], prompt: ["等待输入", "warn"], launching: ["启动中", "warn"], done: ["完成", "ok"], failed: ["失败", "err"] };
  const [t, c] = m[s] || [s, ""];
  return `<span class="tag ${c}">${t}</span>`;
}

function bar(pct, label) {
  const v = Math.max(0, Math.min(100, +pct || 0));
  const cls = v >= 90 ? "err" : v >= 70 ? "warn" : "ok";
  return `<div class="bar" title="${esc(label)}"><i class="${cls}" style="width:${v}%"></i><span>${esc(label)}</span></div>`;
}

function agentStats(st, compact) {
  if (!st) return `<span class="muted">等训练机上报…</span>`;
  const memPct = st.memTotalMb ? (st.memUsedMb / st.memTotalMb) * 100 : 0;
  const gb = (mb) => (mb / 1024).toFixed(1);
  const cpu = bar(st.cpu, `CPU ${st.cpu ?? "-"}%`);
  const mem = bar(memPct, `内存 ${gb(st.memUsedMb)}/${gb(st.memTotalMb)} GB`);
  if (compact) return `<div class="stats-mini">${cpu}${mem}</div>`;
  const disks = (st.disks || []).map((d) => bar(d.totalGb ? 100 - (d.freeGb / d.totalGb) * 100 : 0, `${d.name} 剩 ${d.freeGb}/${d.totalGb} GB`)).join("");
  const games = (st.games || []).map((g) => `<div class="muted mono">PID ${esc(g.pid)} ${esc(g.label || "")} · CPU ${g.cpu ?? "-"}% · ${esc(g.memMb)} MB</div>`).join("");
  return `<div class="stats">
    <div class="stats-col">${cpu}${mem}${disks}</div>
    <div class="stats-col">
      <div><span class="muted">公网 IP</span> <span class="mono">${esc(st.publicIp || "查询中")}</span></div>
      <div><span class="muted">内网 IP</span> <span class="mono">${esc((st.ips || []).join(", ") || "-")}</span></div>
      <div><span class="muted">CPU</span> ${esc(st.cpuName || "")} · ${esc(st.cores)} 线程</div>
      <div><span class="muted">开机</span> ${esc(st.uptimeHours)} 小时 · <span class="muted">上报</span> ${new Date(st.at * 1000).toLocaleTimeString()}</div>
      ${games}
    </div>
  </div>`;
}

function agentTable(agents, compact) {
  if (!agents.length) return `<p class="muted">还没有训练机, 到「训练机」页新建</p>`;
  return `<table><tr><th>名称</th><th>状态</th><th>机器</th><th>游戏</th><th>参数</th>${compact ? "" : "<th>游戏目录</th><th>操作</th>"}</tr>${agents.map((a) => `<tr>
    <td>${esc(a.name)}</td>
    <td>${a.online ? `<span class="tag ok">在线</span> <span class="muted">${esc(a.ip || "")}</span>` : `<span class="tag">离线</span> <span class="muted">${ago(a.lastSeenAt)}</span>`}</td>
    <td>${esc(a.machine || a.info?.machine || "")} <span class="muted">${esc(a.version || a.info?.version || "")}</span></td>
    <td>${(a.games || []).length}</td>
    <td data-agent-stats="${a.id}" data-compact="${compact ? 1 : 0}">${a.online ? agentStats(a.stats, compact) : `<span class="muted">离线</span>`}</td>
    ${compact ? "" : `<td class="mono">${esc(a.settings.gamePath || "(自动)")}</td><td><div class="actions">
      <button class="small ghost" data-agent-edit="${a.id}">设置</button>
      <button class="small ghost" data-agent-token="${a.id}">重置 token</button>
      <button class="small danger" data-agent-del="${a.id}">删除</button></div></td>`}
  </tr>`).join("")}</table>`;
}

function condTag(v) {
  if (v == null) return "";
  const cls = v < 20 ? "err" : v < 50 ? "warn" : "ok";
  return `<span class="tag ${cls}">${esc(v)}%</span>`;
}

function clientTable(clients) {
  if (!clients.length) return `<p class="muted">没有在线的游戏客户端</p>`;
  return `<table><tr><th>角色</th><th>服务器 / 大区</th><th>区域</th><th>职业</th><th>装等</th><th>耐久</th><th>队伍</th><th>账号 / 训练机</th><th>操作</th></tr>${clients.map((c) => {
    const s = c.status || {};
    const party = (s.party || []).length;
    const g = s.gear || {};
    const isLeader = s.partyLeader && s.partyLeader === s.name;
    return `<tr>
      <td>${s.loggedIn === false ? `<span class="muted">未登录角色</span>` : `<b>${esc(s.name || "?")}</b>`}<div class="muted mono">${esc(s.contentId || "")}</div></td>
      <td>${esc(s.currentWorld || "")}${s.homeWorld && s.homeWorld !== s.currentWorld ? ` <span class="muted">(原 ${esc(s.homeWorld)})</span>` : ""}<div class="muted">${esc(s.dataCenter || "")}${s.homeDataCenter && s.homeDataCenter !== s.dataCenter ? ` (原 ${esc(s.homeDataCenter)})` : ""}</div></td>
      <td>${esc(s.duty || s.territory || "")}${s.inDuty ? ` <span class="tag warn">副本</span>` : ""}${s.inCombat ? ` <span class="tag err">战斗</span>` : ""}</td>
      <td>${esc(s.jobName || s.job || "")} ${s.level ? "Lv" + esc(s.level) : ""}${s.synced ? ` <span class="muted">(同步 ${esc(s.synced)})</span>` : ""}<div class="muted">${s.maxHp ? `HP ${esc(s.hp)}/${esc(s.maxHp)}` : ""}</div></td>
      <td>${s.itemLevel != null ? esc(s.itemLevel) : ""}</td>
      <td>${condTag(s.minCondition)}${g.lowCount ? `<div class="muted">${esc(g.lowCount)} 件偏低${g.canSelfRepair ? "" : " · 自修不够"}</div>` : ""}</td>
      <td>${party ? `${party} 人${isLeader ? " (队长)" : ""}` : "-"}${s.autoAccept ? `<div class="muted">自动接受</div>` : ""}</td>
      <td>${esc(c.accountLabel || "-")}<div class="muted">${esc(c.agentName)} · PID ${esc(c.pid)}</div></td>
      <td><div class="actions">
        <button class="small" data-client-gear="${esc(c.key)}">装备</button>
        <button class="small ghost" data-client-job="${esc(c.key)}">切职业</button>
        <button class="small ghost" data-client-act="${esc(c.key)}" data-act="gear.equipBest">一键最强</button>
        <button class="small ghost" data-client-repair="${esc(c.key)}">修理</button>
        <button class="small ghost" data-client-cmd="${esc(c.key)}">命令</button>
        <button class="small ghost" data-client-act="${esc(c.key)}" data-act="party.leave">退队</button>
        <button class="small ghost" data-client-plugins="${esc(c.key)}">卫月插件</button>
        <button class="small ghost" data-client-act="${esc(c.key)}" data-act="game.logout">登出</button>
        <button class="small danger" data-client-kill="${esc(c.key)}">关游戏</button>
      </div></td></tr>`;
  }).join("")}</table>`;
}

// 客户端操作结果翻成人话
const ACT_NAMES = { "gear.equipBest": "一键最强", "party.leave": "退队", "game.logout": "登出" };
function actMsg(a, r) {
  const n = ACT_NAMES[a] || a;
  if (r && r.ok === false) return `${n}: ${r.message || r.error || r.reason || "没成功"}`;
  if (a === "gear.equipBest" && r && r.after != null) return r.before === r.after ? `一键最强: 已经是最强 (装等 ${r.after})` : `一键最强: 装等 ${r.before} → ${r.after}${r.gearsetUpdated ? ", 已存到套装" : ""}`;
  return `${n}: ${r && r.message ? r.message : "已完成"}`;
}

async function showGear(key) {
  modal(`<h2>装备</h2><p class="muted">读取中…</p>`);
  let g;
  try { g = await POST(`/api/clients/${key}/action`, { action: "gear.read" }); } catch (e) { modal(`<h2>装备</h2><p class="err">${esc(e.message)}</p>`); return; }
  const c = (S.cache.clients || []).find((x) => x.key === key) || {};
  const st = c.status || {};
  const stats = Object.entries(g.stats || {}).filter(([, v]) => v).map(([k, v]) => `<div><span class="muted">${esc(k)}</span> <b>${esc(v)}</b></div>`).join("");
  const crafters = Object.entries(g.crafterLevels || {}).map(([k, v]) => `<span class="tag">${esc(k)} ${esc(v)}</span>`).join("");
  const dm = Object.entries(g.darkMatter || {}).map(([k, v]) => `<span class="tag">G${esc(k)} ×${esc(v)}</span>`).join("") || `<span class="muted">没有</span>`;
  modal(`<h2>${esc(st.name || "")} · ${esc(st.jobName || "")} Lv${esc(st.level || "")} · 平均装等 ${esc(g.itemLevel)}</h2>
    <table><tr><th>部位</th><th>装备</th><th>装等</th><th>耐久</th><th>精炼</th><th>修理需要</th><th>自修</th></tr>
    ${(g.items || []).map((i) => `<tr><td>${esc(i.slotName)}</td><td>${esc(i.name)}${i.hq ? " <span class=\"tag\">HQ</span>" : ""}</td><td>${esc(i.itemLevel)}</td>
      <td>${condTag(i.condition)}</td><td>${esc(i.spiritbond)}%</td>
      <td>${i.repairJob ? `${esc(i.repairJob)} ${esc(i.repairLevel)}级 · 暗物质G${esc(i.darkMatterGrade)}` : "-"}</td><td>${i.canSelfRepair ? "✓" : ""}</td></tr>`).join("")}</table>
    <h3>属性</h3><div class="grid" style="grid-template-columns:repeat(auto-fill,minmax(140px,1fr));gap:4px 12px">${stats}</div>
    <h3>生产职业</h3><div>${crafters}</div>
    <h3>暗物质</h3><div>${dm}</div>
    <div class="form-actions"><button class="ghost" id="gClose">关闭</button></div>`, (el) => { $("#gClose", el).onclick = closeModal; });
}

async function showJobSwitch(key) {
  let sets;
  try { sets = await POST(`/api/clients/${key}/action`, { action: "job.list" }); } catch (e) { toast(e.message, true); return; }
  if (!sets.length) return toast("这个角色没有保存的套装", true);
  formModal("切换职业 (套装)", [
    { name: "gearsetId", label: "套装", type: "select", value: String((sets.find((x) => x.current) || sets[0]).id),
      options: sets.map((x) => [String(x.id), `${x.number}. ${x.name} (${x.job || x.classJob} · 装等 ${x.itemLevel})${x.current ? " ← 当前" : ""}`]) },
    { name: "equipBest", label: "切完", type: "checkbox", value: false, hint: "顺便一键最强 (推荐装备) 并保存到套装" },
  ], async (v) => {
    const r = await POST(`/api/clients/${key}/action`, { action: "job.switch", params: { gearsetId: +v.gearsetId } });
    if (v.equipBest) {
      await new Promise((ok) => setTimeout(ok, 2500));
      const e = await POST(`/api/clients/${key}/action`, { action: "gear.equipBest", timeout: 40 });
      toast(`已切到 ${r.name}, 装等 ${e.before} → ${e.after}`);
    } else toast(`已切到 ${r.name}`);
    render(false);
  }, "切换");
}

function showRepair(key) {
  formModal("修理", [
    { name: "mode", label: "方式", type: "select", value: "auto", options: [["auto", "自动 (能自修就自修 → 身边修理工 → 委托队友)"], ["self", "只自修 (生产职业)"], ["npc", "只找身边修理工"]] },
    { name: "now", label: "现在立刻修", type: "checkbox", value: false, hint: "不管耐久多少, 没满的都修" },
    { name: "threshold", label: "低于多少%才修", type: "number", value: 30 },
    { name: "helper", label: "指定委托谁", placeholder: "留空 = 自动在队伍里找插件在线、生产职业够的队友" },
  ], async (v) => {
    const r = await POST(`/api/clients/${key}/repair`, { mode: v.mode, threshold: v.now ? 100 : (+v.threshold || 30), force: !!v.now, helper: v.helper || null });
    const res = r.result || {};
    let msg = res.skipped ? res.message : r.helper ? `已委托 ${r.helper} 修理${r.ok ? "" : ` (${(r.request && (r.request.error || (r.request.result || {}).reason)) || "未成功"})`}` :
      r.ok ? `修好了 ${res.before}% → ${res.after}%` : (r.message || res.reason || "失败");
    toast(msg, !r.ok && !res.skipped); render(false);
  }, "修理");
}

function eventTable(events) {
  if (!events.length) return `<p class="muted">暂无</p>`;
  return `<table class="log"><tr><th style="width:110px">时间</th><th style="width:140px">来源</th><th>内容</th></tr>${events.map((e) => `<tr class="lv-${esc(e.level)}"><td class="nowrap" title="${fmtTime(e.ts)}">${fmtShort(e.ts)}</td><td class="nowrap">${esc(e.source)}</td><td>${esc(e.message)}</td></tr>`).join("")}</table>`;
}

const ICON = {
  key: `<svg viewBox="0 0 24 24"><circle cx="8" cy="15" r="4"/><path d="M11 12l9-9M16 7l3 3M14 9l2 2"/></svg>`,
  play: `<svg viewBox="0 0 24 24"><path d="M7 5l12 7-12 7z"/></svg>`,
  users: `<svg viewBox="0 0 24 24"><circle cx="9" cy="8" r="3.5"/><path d="M2.5 20c.8-3.6 3.4-5.5 6.5-5.5s5.7 1.9 6.5 5.5"/><path d="M16 4.5a3.5 3.5 0 010 7M18 14.8c2 .7 3.2 2.4 3.6 5.2"/></svg>`,
  edit: `<svg viewBox="0 0 24 24"><path d="M4 20h4L19 9l-4-4L4 16z"/><path d="M13.5 6.5l4 4"/></svg>`,
  trash: `<svg viewBox="0 0 24 24"><path d="M4 7h16M10 11v6M14 11v6M6 7l1 13h10l1-13M9 7V4h6v3"/></svg>`,
  stop: `<svg viewBox="0 0 24 24"><rect x="6" y="6" width="12" height="12" rx="2"/></svg>`,
  chip: `<svg viewBox="0 0 24 24"><rect x="7" y="7" width="10" height="10" rx="1.5"/><path d="M9 3v4M15 3v4M9 17v4M15 17v4M3 9h4M3 15h4M17 9h4M17 15h4"/></svg>`,
  globe: `<svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c3 3.5 3 14.5 0 18M12 3c-3 3.5-3 14.5 0 18"/></svg>`,
  pc: `<svg viewBox="0 0 24 24"><rect x="3" y="4" width="18" height="12" rx="1.5"/><path d="M8 20h8M12 16v4"/></svg>`,
  box: `<svg viewBox="0 0 24 24"><path d="M3 8l9-5 9 5v8l-9 5-9-5z"/><path d="M3 8l9 5 9-5M12 13v8"/></svg>`,
  receipt: `<svg viewBox="0 0 24 24"><path d="M6 3h12v18l-3-2-3 2-3-2-3 2z"/><path d="M9 8h6M9 12h6"/></svg>`,
  clock: `<svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></svg>`,
};

function worldOptions(dc, cur) {
  const ws = ((S.cache.dcWorlds || []).find((x) => x.areaName === dc) || {}).worlds || [];
  const opts = [["", "原服 (不跨服)"], ["*", "随机小区"], ...ws.map((w) => [w, w])];
  if (cur && cur !== "*" && !ws.includes(cur)) opts.push([cur, cur + " (不在这个大区)"]);
  return opts.map(([v, t]) => `<option value="${esc(v)}" ${v === (cur || "") ? "selected" : ""}>${esc(t)}</option>`).join("");
}

function accStatusBox(a) {
  const tr = a.travel;
  if (tr && (!["done", "failed"].includes(tr.state) || Date.now() / 1000 - tr.at < 600)) {
    const cls = tr.state === "failed" ? "bad" : tr.state === "done" ? "ok" : "live";
    return `<div class="acc-box ${cls}">${ICON.globe}<b>跨区</b><span class="grow" title="${esc(tr.message)}">${esc(tr.message)}</span></div>`;
  }
  if (a.clients.length) return accGameBox(a);
  if (!a.last_login_at) return `<div class="acc-box">${ICON.clock}<span class="muted">还没登录过</span></div>`;
  const bad = (a.last_login_status || "").startsWith("失败");
  return `<div class="acc-box ${bad ? "bad" : "ok"}">${ICON.clock}<b>${bad ? "上次失败" : "上次登录"}</b><span class="mono">${ago(a.last_login_at)}</span>
    <span class="grow"></span>${bad ? `<span class="err" title="${esc(a.last_login_status)}">${esc(a.last_login_status.replace(/^失败:\s*/, "").slice(0, 40))}</span>` : `<span class="ok">成功</span>`}</div>`;
}

// 低保: 账号卡片上显示最近一次读到的低保 (只列有的) + 截图缩略图
function accLootBox(a) {
  const l = a.loot;
  if (!l) return `<div class="acc-loot muted">${ICON.box}<span class="grow">低保: 还没读, 进游戏后点「读低保」</span><button class="small ghost" data-acc-loot="${a.id}" ${a.clients.length ? "" : "disabled"}>读低保</button></div>`;
  const have = (l.items || []).filter((x) => x.count > 0);
  const list = have.length ? have.map((x) => `<span class="loot-item" title="${esc(x.group)} · ID ${x.id}">${esc(x.name)}<b>×${x.count}</b></span>`).join("") : `<span class="muted">没有低保</span>`;
  // 默认折叠 (kano 11-22): 只显示前几样的摘要, 点「展开」看全部和截图
  const open = (S.lootOpen ||= new Set()).has(a.id);
  const totems = have.filter((x) => x.group !== "神典石" && x.group !== "商客奇谭");
  const brief = (totems.length ? totems : have).slice(0, 3).map((x) => `${esc(x.name)}×${x.count}`).join(" · ") + (have.length > 3 ? ` 等 ${have.length} 种` : "");
  return `<div class="acc-loot ${open ? "" : "folded"}">
    <div class="loot-head">${ICON.box}<b>低保</b><span class="muted">${esc(l.name || "")}${l.world ? "@" + esc(l.world) : ""} · ${ago(l.at)}</span><span class="grow"></span>
      <a data-acc-lootopen="${a.id}">${open ? "收起" : "展开"}</a><a data-acc-loothist="${a.id}">记录</a><button class="small ghost" data-acc-loot="${a.id}" ${a.clients.length ? "" : "disabled"} title="读背包低保 + 截图 (要已进游戏)">读低保</button></div>
    ${open ? "" : `<div class="loot-brief" data-acc-lootopen="${a.id}">${have.length ? brief : `<span class="muted">没有低保</span>`}${l.error ? ` <span class="err">!</span>` : ""}</div>`}
    <div class="loot-body" ${open ? "" : "hidden"}><div class="loot-list">${list}${l.error ? `<div class="err" title="${esc(l.error)}">${esc(l.error)}</div>` : ""}</div>
      ${l.shot ? `<a href="/api/shots/${esc(l.shot)}" target="_blank"><img class="loot-shot" src="/api/shots/${esc(l.shot)}" loading="lazy"></a>` : ""}</div>
  </div>`;
}

async function lootHistory(a) {
  const r = await GET(`/api/accounts/${a.id}/loot`);
  const items = r.items || [];
  const rows = r.records || [];
  const head = items.map((x) => `<th title="${esc(x.group)} · ID ${x.id}">${esc(x.name.replace(/图腾$/, ""))}</th>`).join("");
  const body = rows.map((rec) => {
    const m = Object.fromEntries((rec.items || []).map((x) => [x.id, x.count]));
    return `<tr><td>${fmtTime(rec.at)}</td><td>${esc(rec.name || "")}</td>${items.map((x) => `<td class="${m[x.id] ? "ok" : "muted"}">${m[x.id] ?? "-"}</td>`).join("")}
      <td>${rec.shot ? `<a href="/api/shots/${esc(rec.shot)}" target="_blank">截图</a>` : ""}${rec.error ? ` <span class="err" title="${esc(rec.error)}">!</span>` : ""}</td></tr>`;
  }).join("");
  modal(`<h2>${esc(a.label)} 低保记录</h2><div class="loot-table"><table><tr><th>时间</th><th>角色</th>${head}<th></th></tr>${body || `<tr><td class="muted">还没有记录</td></tr>`}</table></div>
    <div class="form-actions"><button class="ghost" id="lhClose">关闭</button></div>`, (el) => { el.querySelector("#lhClose").onclick = closeModal; });
}

function charaOptions(a) {
  const cs = a.characters || [];
  const cur = a.login_character || "";
  const opts = [["", "自动"], ...cs.map((c) => [c.content_id, `${c.name}@${c.home_world || "?"}`])];
  if (cur && !cs.some((c) => c.content_id === cur)) opts.push([cur, "(已删除的角色)"]);
  return opts.map(([v, t]) => `<option value="${esc(v)}" ${v === cur ? "selected" : ""}>${esc(t)}</option>`).join("");
}

// 账号卡片里的游戏客户端: 角色 / 服务器 / 职业 / 装等 / 耐久 / 队伍 + 常用操作 (原「游戏客户端」页)
function accGameBox(a) {
  const all = S.cache.clients || [];
  return a.clients.map((key) => {
    const c = all.find((x) => x.key === key);
    if (!c) return `<div class="acc-box live">${ICON.play}<b>游戏中</b><span class="grow"></span><span class="muted">连接中…</span></div>`;
    const s = c.status || {};
    const k = esc(c.key);
    if (s.loggedIn === false || !s.name)
      return `<div class="acc-game"><div class="g-head">${ICON.play}<b>游戏中</b><span class="muted">${esc(s.autoLogin || "还没进游戏")}</span><span class="grow"></span><span class="muted mono">PID ${esc(c.pid)}</span></div>
        <div class="g-acts"><button class="small ghost" data-client-cmd="${k}">命令</button><button class="small ghost" data-client-plugins="${k}">卫月插件</button></div></div>`;
    const party = (s.party || []).length;
    const leader = s.partyLeader && s.partyLeader === s.name;
    const g = s.gear || {};
    const world = esc(s.currentWorld || "") + (s.homeWorld && s.homeWorld !== s.currentWorld ? ` <span class="muted">(原 ${esc(s.homeWorld)})</span>` : "");
    const dc = esc(s.dataCenter || "") + (s.homeDataCenter && s.homeDataCenter !== s.dataCenter ? ` <span class="muted">(已超域, 原 ${esc(s.homeDataCenter)})</span>` : "");
    return `<div class="acc-game">
      <div class="g-head">${ICON.play}<b>${esc(s.name)}</b><span>${world}</span><span class="muted">${dc}</span></div>
      <div class="g-meta">
        ${s.inDuty ? `<span class="tag warn">副本</span>` : ""}${s.inCombat ? `<span class="tag err">战斗</span>` : ""}
        <span>${esc(s.jobName || s.job || "")}${s.level ? " Lv" + esc(s.level) : ""}${s.synced ? ` <span class="muted">(同步${esc(s.synced)})</span>` : ""}</span>
        ${s.itemLevel != null ? `<span>装等 <b>${esc(s.itemLevel)}</b></span>` : ""}
        ${s.minCondition != null ? `<span>耐久 ${condTag(s.minCondition)}${g.lowCount ? ` <span class="muted">${esc(g.lowCount)}件低</span>` : ""}</span>` : ""}
        <span>${party ? `队伍 ${party}人${leader ? " · 队长" : ""}` : `<span class="muted">没组队</span>`}${s.autoAccept ? ` <span class="muted">· 自动接受</span>` : ""}</span>
        ${s.duty || s.territory ? `<span class="muted">${esc(s.duty || s.territory)}</span>` : ""}
      </div>
      <div class="g-acts">
        <button class="small ghost" data-client-gear="${k}">装备</button>
        <button class="small ghost" data-client-job="${k}">切职业</button>
        <button class="small ghost" data-client-act="${k}" data-act="gear.equipBest">一键最强</button>
        <button class="small ghost" data-client-repair="${k}">修理</button>
        <button class="small ghost" data-client-cmd="${k}">命令</button>
        ${party ? `<button class="small ghost" data-client-act="${k}" data-act="party.leave">退队</button>` : ""}
        <button class="small ghost" data-client-plugins="${k}">插件</button>
        <button class="small ghost" data-client-act="${k}" data-act="game.logout">登出</button>
      </div></div>`;
  }).join("");
}

// 队伍名预设: 绝本 / 极神 / 常用; 其他本直接输入
const PARTY_PRESETS = [
  ["绝本 (8人)", ["巴哈姆特绝境战", "究极神兵绝境战", "亚历山大绝境战", "幻想龙诗绝境战", "欧米茄绝境验证战", "光暗未来绝境战", "妖星乱舞绝境战"]],
  ["7.x 极神 (8人)", ["艳翼蛇鸟歼殛战", "佐拉加歼殛战", "永恒女王歼殛战", "泽莲尼娅歼殛战", "永远之暗歼殛战", "格莱杨拉波尔歼殛战", "恩欧歼殛战"]],
  ["4人本", ["随机四人", "迷宫挑战", "地图"]],
];

// 勾选的账号拉一个队 (8人本 / 4人本): 选队长 → 队员自动接受 → 队长逐个邀请; 可存成固定队伍下次一键组
// 组队结果: 招募板 = 几个人进队了; 邀请 = 已发出邀请
function partyMsg(r) {
  if (r.method === "pf") return r.invite.ok ? `组队完成: 队长 ${r.leader}, ${r.invite.joined}/${r.invite.total} 人已进队 (跨服招募)` : `组队没完成: ${r.invite.error}`;
  return r.invite.ok ? `${r.leader} 已发出邀请` : `邀请失败: ${r.invite.error}`;
}

function partyModal(accs, presetName) {
  if (accs.length < 2) return toast("至少勾选 2 个账号", true);
  const all = S.cache.clients || [];
  const charOf = (a) => { const c = a.clients.map((k) => all.find((x) => x.key === k)).find((x) => x?.status?.loggedIn); return c ? c.status.name + "@" + (c.status.currentWorld || "") : null; };
  const sorted = [...accs].sort((x, y) => (y.role === "老板号") - (x.role === "老板号"));
  const offline = sorted.filter((a) => !charOf(a));
  const size = accs.length <= 4 ? 4 : 8;
  modal(`<h2>组队 (${accs.length} 个号)</h2>
    <div class="form">
      <label>队伍名</label><div><input id="ptName" list="ptPresets" placeholder="选预设或直接输入, 例如 绝欧米茄" value="${esc(presetName || (size === 8 ? "光暗未来绝境战" : "随机四人"))}">
        <datalist id="ptPresets">${PARTY_PRESETS.flatMap(([, xs]) => xs).map((x) => `<option value="${esc(x)}">`).join("")}</datalist>
        <div class="presets">${PARTY_PRESETS.map(([g, xs]) => `<div><span class="muted">${esc(g)}</span> ${xs.map((x) => `<button type="button" class="small ghost" data-pt-preset="${esc(x)}" data-size="${g.includes("4") ? 4 : 8}">${esc(x)}</button>`).join("")}</div>`).join("")}</div></div>
      <label>人数</label><div><select id="ptSize"><option value="8" ${size === 8 ? "selected" : ""}>8 人 (绝本 / 零式 / 极神)</option><option value="4" ${size === 4 ? "selected" : ""}>4 人 (四人本)</option></select></div>
      <label>队长</label><div><select id="ptLeader">${sorted.map((a) => `<option value="${a.id}">${esc(a.label)}${a.role ? " · " + esc(a.role) : ""}${charOf(a) ? " · " + esc(charOf(a)) : " (不在游戏里)"}</option>`).join("")}</select></div>
      <label>队员</label><div>${sorted.map((a) => `<label class="check ${charOf(a) ? "" : "muted"}"><input type="checkbox" data-pt-mem="${a.id}" ${charOf(a) ? "checked" : "disabled"}> ${esc(a.label)}${a.role ? ` <span class="role-tag ${a.role === "老板号" ? "boss" : "alt"}">${esc(a.role)}</span>` : ""}: ${charOf(a) ? esc(charOf(a)) : "不在游戏里"}</label>`).join("")}</div>
      <label>保存</label><div><label class="check"><input type="checkbox" id="ptSave" checked> 存成固定队伍 (下次在下面「固定队伍」一键组)</label></div>
    </div>
    ${offline.length ? `<p class="muted">${offline.length} 个号还没进游戏, 先上号再组队。</p>` : ""}
    <p class="error" id="formErr"></p>
    <div class="form-actions"><button class="ghost" id="fCancel">取消</button><button id="fOk">开始组队</button></div>`, (el) => {
    $$("[data-pt-preset]", el).forEach((b) => b.onclick = () => { $("#ptName", el).value = b.dataset.ptPreset; $("#ptSize", el).value = b.dataset.size; });
    $("#fCancel", el).onclick = closeModal;
    $("#fOk", el).onclick = async () => {
      const leader = +$("#ptLeader", el).value;
      const picked = $$("[data-pt-mem]", el).filter((x) => x.checked).map((x) => +x.dataset.ptMem);
      const ids = [leader, ...picked.filter((x) => x !== leader)];
      if (ids.length < 2) { $("#formErr", el).textContent = "至少 2 个在游戏里的号"; return; }
      if (ids.length > +$("#ptSize", el).value) { $("#formErr", el).textContent = `选了 ${ids.length} 个, 超过 ${$("#ptSize", el).value} 人队`; return; }
      $("#fOk", el).disabled = true; $("#fOk", el).textContent = "组队中… (开招募 + 逐个加入)";
      try {
        const r = await POST("/api/account-groups/form", { accounts: ids, leader, name: $("#ptName", el).value.trim() || "队伍", size: +$("#ptSize", el).value, save: $("#ptSave", el).checked });
        closeModal();
        toast(partyMsg(r) + (r.offline?.length ? `, 跳过不在游戏里的: ${r.offline.join(", ")}` : ""), !r.invite.ok);
        render(false);
      } catch (e) { $("#formErr", el).textContent = e.message; $("#fOk", el).disabled = false; }
    };
  });
}

// 进本: 选副本 (绝本 / 7.x 极神 / 商客奇谭, 也可手动输入) + 可选解除限制; 队长申请, 全员自动点出发
async function dutyModal({ accs, team }) {
  if (!S.cache.duties) S.cache.duties = await act(() => GET("/api/duties"));
  const duties = S.cache.duties || [];
  const kinds = [...new Set(duties.map((d) => d.kind))];
  const all = S.cache.clients || [];
  const charOf = (a) => { const c = a.clients.map((k) => all.find((x) => x.key === k)).find((x) => x?.status?.loggedIn); return c ? c.status.name : null; };
  const inGame = (accs || []).filter(charOf);
  if (accs && !inGame.length) return toast("选中的号都没进游戏", true);
  if (!accs && !team) return toast("没有这个队伍", true);
  const sorted = [...inGame].sort((x, y) => (y.role === "老板号") - (x.role === "老板号"));
  const who = team ? `队伍「${team.name}」` : `${inGame.length} 个号`;
  modal(`<h2>进本 (${esc(who)})</h2>
    <div class="form">
      <label>副本</label><div><select id="dtName">${kinds.map((k) => `<optgroup label="${esc(k)}">${duties.filter((d) => d.kind === k).map((d) => `<option value="${esc(d.name)}">${esc(d.name)} · ${d.size}人</option>`).join("")}</optgroup>`).join("")}<option value="">其他 (手动输入)…</option></select>
        <input id="dtOther" placeholder="游戏里的副本名, 例如 天然要害沙斯塔夏溶洞" hidden></div>
      <label>解除限制</label><div><label class="check"><input type="checkbox" id="dtUnres"> 解限进 (人数不够时勾上)</label></div>
      ${accs && sorted.length > 1 ? `<label>队长</label><div><select id="dtLeader">${sorted.map((a) => `<option value="${a.id}">${esc(a.label)} · ${esc(charOf(a))}</option>`).join("")}</select></div>` : ""}
    </div>
    <p class="muted">${inGame.length > 1 || team ? "要先组好队。" : ""}队长在任务搜索器申请, 弹出确认后所有人自动点出发。</p>
    <p class="error" id="formErr"></p>
    <div class="form-actions"><button class="ghost" id="fCancel">取消</button><button id="fOk">申请进本</button></div>`, (el) => {
    $("#dtName", el).onchange = () => { $("#dtOther", el).hidden = $("#dtName", el).value !== ""; };
    $("#fCancel", el).onclick = closeModal;
    $("#fOk", el).onclick = async () => {
      const name = $("#dtName", el).value || $("#dtOther", el).value.trim();
      if (!name) { $("#formErr", el).textContent = "填副本名"; return; }
      const leader = $("#dtLeader", el) ? +$("#dtLeader", el).value : (sorted[0]?.id || 0);
      const body = { name, unrestricted: $("#dtUnres", el).checked, ...(team ? { team: team.id } : { accounts: [leader, ...sorted.map((a) => a.id).filter((x) => x !== leader)], leader }) };
      $("#fOk", el).disabled = true; $("#fOk", el).textContent = "排本中… (等确认框, 最多 5 分钟)";
      try {
        const r = await POST("/api/duty/enter", body);
        closeModal();
        toast(r.ok ? `已进本: ${r.name}` : (r.error || "进本没完成"), !r.ok);
        render(false);
      } catch (e) { $("#formErr", el).textContent = e.message; $("#fOk", el).disabled = false; $("#fOk", el).textContent = "申请进本"; }
    };
  });
}

async function dutyLeave(body, who) {
  if (!(await ask(`${who}: 退出副本?`, { title: "退本", ok: "退本", danger: true }))) return;
  const r = await act(() => POST("/api/duty/leave", body));
  const ms = Object.values(r.members || {});
  toast(ms.map((m) => `${m.name}: ${m.ok ? m.action : m.error}`).join("; ") || "没有在线的号", !r.ok);
}

// 账号页顶部: 固定队伍 (原「组队」页)
function teamStrip(teams, chars) {
  const ch = (cid) => chars.find((x) => x.content_id === cid);
  const who = (cid, lead) => { const c = ch(cid); return `<span class="tm-mem ${c?.online ? "on" : ""}" title="${c ? esc(c.name + "@" + (c.last_world || c.home_world)) + (c.online ? " 在线" : " 离线") : esc(cid)}">${lead ? "★ " : ""}${esc(c ? c.name : cid)}</span>`; };
  return `<section class="acc-teams">
    <div class="acc-group-head"><b>${ICON.users} 固定队伍</b><span class="muted">队长开跨服招募, 队员自动加入 (需同大区)</span><span class="grow"></span>
      <button class="small ghost" id="tmChars">已知角色</button><button class="small" id="tmAdd">新建队伍</button></div>
    ${teams.length ? teams.map((t) => {
      const on = t.member_cids.filter((c) => ch(c)?.online).length;
      return `<div class="tm-row"><b>${esc(t.name)}</b><span class="muted">${on}/${t.member_cids.length} 在线</span>
        <span class="tm-mems">${who(t.leader_cid, true)}${t.member_cids.filter((c) => c !== t.leader_cid).map((c) => who(c)).join("")}</span><span class="grow"></span>
        <button class="small" data-tm-form="${t.id}">组队</button><button class="small ghost" data-tm-duty="${t.id}">进本</button><button class="small ghost" data-tm-leave="${t.id}">退本</button><button class="small ghost" data-tm-disband="${t.id}">解散</button>
        <button class="small ghost" data-tm-repair="${t.id}" title="全队耐久低于 30% 的修理">修理</button>
        <button class="icon-btn" data-tm-edit="${t.id}" title="编辑">${ICON.edit}</button><button class="icon-btn danger" data-tm-del="${t.id}" title="删除">${ICON.trash}</button></div>`;
    }).join("") : `<div class="muted tm-empty">还没有固定队伍。同分组的号也可以直接在分组标题上「整组组队」。</div>`}
  </section>`;
}

function charsModal() {
  const chars = S.cache.chars || [];
  modal(`<h2>已知角色</h2><p class="muted">角色上过线才会出现在这里, 组队和跨区用它找人。</p>
    <table><tr><th>角色</th><th>原服</th><th>当前服</th><th>账号</th><th>最后在线</th><th></th></tr>
    ${chars.map((c) => `<tr><td>${esc(c.name)} ${c.online ? `<span class="tag ok">在线</span>` : ""}<div class="muted mono">${esc(c.content_id)}</div></td><td>${esc(c.home_world)}</td><td>${esc(c.last_world)} <span class="muted">${esc(c.last_dc)}</span></td>
      <td>${esc(c.account_label || "-")}</td><td>${ago(c.last_seen_at)}</td><td><button class="small danger" data-char-del="${esc(c.content_id)}">删除</button></td></tr>`).join("")}
    </table><div class="form-actions"><button class="ghost" onclick="closeModal()">关闭</button></div>`);
}

function accGroupHead(name, accs) {
  const live = accs.filter((a) => a.clients.length).length;
  const g = esc(name);
  return `<div class="acc-group-head">
    <b>${name ? g : "未分组"}</b><span class="muted">${accs.length} 个号 · 游戏中 ${live}</span><span class="grow"></span>
    <button class="small ghost" data-group-sel="${g}">选中本组</button>
    <button class="small" data-group-login="${g}" data-launch="1">整组上号</button>
    <button class="small ghost" data-group-login="${g}" data-launch="0">整组仅登录</button>
    <button class="small ghost" data-group-travel="${g}">整组跨区进入</button>
    ${name ? `<button class="small ghost" data-group-form="${g}" title="组里在游戏中的角色组成小队 (第一个在线的当队长)">整组组队</button>` : ""}
  </div>`;
}

function accCard(a) {
  const sel = S.accSel?.has(a.id);
  const areas = S.cache.areas || [];
  const loginTag = `<span class="pill ${a.has_quick_secret ? "ok" : ""}" title="${a.has_quick_secret ? "已保存快速登录密钥" : ""}">${esc(LOGIN_TYPES[a.login_type] || a.login_type)}${a.has_quick_secret ? " · 快" : ""}</span>`;
  return `<div class="acc-card ${sel ? "sel" : ""}">
    <div class="acc-head">
      <input type="checkbox" data-acc-sel="${a.id}" ${sel ? "checked" : ""}>
      ${a.role ? `<span class="role-tag ${a.role === "老板号" ? "boss" : "alt"}" data-acc-role="${a.id}" title="点击切换 老板号 / 小号">${esc(a.role)}</span>` : `<span class="role-tag none" data-acc-role="${a.id}" title="标成 老板号 / 小号">+标签</span>`}
      <span class="acc-name" title="${esc(a.label)}">${esc(a.label)}</span>${loginTag}
    </div>
    <div class="muted acc-sub">${esc(a.username || "")}${a.tags ? " · " + esc(a.tags) : ""}${a.has_password || a.login_type !== "Static" ? "" : ` <span class="tag err">缺密码</span>`}</div>
    <div class="chips">
      <span class="chip" data-acc-devinfo="${a.id}" title="机器码 (一号一码, 点开看详情 / 换码)">${ICON.chip}${a.device ? esc(a.device.mac) : `<span class="err">首次登录自动生成</span>`}</span>
      <span class="chip" data-acc-proxy="${a.id}" title="代理 (一号一 IP, 点击更换)">${ICON.globe}${a.proxy ? esc(a.proxy.name) + (a.proxy.last_ip ? " · " + esc(a.proxy.last_ip) : "") : "直连"}</span>
      <span class="chip" data-acc-group="${a.id}" title="分组 (同组一键上号 / 组队, 点击修改)">${ICON.users}${a.group_name ? esc(a.group_name) : "未分组"}</span>
      <span class="chip static" title="训练机">${ICON.pc}${a.agent ? esc(a.agent.name) + (a.agent.online ? "" : " (离线)") : "自动"}</span>
    </div>
    <div class="acc-pick">
      <label>大区<select data-acc-area="${a.id}"><option value="" ${a.area_name ? "" : "selected"}>选择大区</option>${areas.map((x) => `<option ${x.AreaName === a.area_name ? "selected" : ""}>${esc(x.AreaName)}</option>`).join("")}</select></label>
      <label>小区<select data-acc-world="${a.id}" ${a.area_name ? "" : "disabled"}>${worldOptions(a.area_name, a.target_world)}</select></label>
      <label class="${!a.login_character && (a.characters || []).length > 1 ? "need" : ""}">进游戏角色<select data-acc-chara="${a.id}">${charaOptions(a)}</select>${!a.login_character && (a.characters || []).length > 1 ? `<span class="need-hint">有 ${a.characters.length} 个角色, 选一个</span>` : ""}</label>
    </div>
    <div class="acc-chars">${charList(a) || `<span class="muted">角色: 登录后自动读取</span>`}</div>
    ${accStatusBox(a)}
    ${accLootBox(a)}
    <div class="acc-foot">
      <button class="small" data-acc-login="${a.id}" data-launch="1">${a.clients.length ? "再开一个" : "上号"}</button>
      <span class="grow"></span>
      <button class="icon-btn" data-acc-login="${a.id}" data-launch="0" title="仅登录 (拿会话, 跨区用)">${ICON.key}</button>
      <button class="icon-btn" data-acc-launch="${a.id}" title="直接启动 (已登录过, 不重新登录)">${ICON.play}</button>
      <button class="icon-btn" data-acc-travel="${a.id}" title="跨区进入 (超域旅行到指定大区 / 服务器后上号)">${ICON.globe}</button>
      <button class="icon-btn" data-acc-dc="${a.id}" title="超域旅行订单 (历史 / 返回原服 / 手动下单)">${ICON.receipt}</button>
      <button class="icon-btn" data-acc-roles="${a.id}" title="读取角色">${ICON.users}</button>
      ${a.clients.length ? `<button class="icon-btn danger" data-acc-kill="${a.id}" title="关游戏">${ICON.stop}</button>` : ""}
      <button class="icon-btn" data-acc-edit="${a.id}" title="编辑">${ICON.edit}</button>
      <button class="icon-btn danger" data-acc-del="${a.id}" title="删除">${ICON.trash}</button>
    </div>
  </div>`;
}

views.accounts = async () => {
  const [accs, agents, areas, dcWorlds, clients, teams, chars] = await Promise.all([GET("/api/accounts"), GET("/api/agents"), GET("/api/areas"), GET("/api/dc-areas"), GET("/api/clients"), GET("/api/teams"), GET("/api/characters")]);
  S.cache.accounts = accs; S.cache.agents = agents; S.cache.areas = areas; S.cache.dcWorlds = dcWorlds; S.cache.clients = clients; S.cache.teams = teams; S.cache.chars = chars;
  S.accSel ||= new Set();
  for (const id of [...S.accSel]) if (!accs.some((a) => a.id === id)) S.accSel.delete(id);
  const filter = (S.accFilter || "").toLowerCase();
  const rf = S.roleFilter || "";
  const list = accs.filter((a) => (!rf || (rf === "-" ? !a.role : a.role === rf)) && (!filter || [a.label, a.username, a.tags, a.role, a.area_name, a.group_name, ...a.characters.map((c) => c.name)].join(" ").toLowerCase().includes(filter)));
  S.accShown = list.map((a) => a.id);
  const cnt = (r) => accs.filter((a) => (r === "-" ? !a.role : a.role === r)).length;
  const n = S.accSel.size;
  const live = accs.filter((a) => a.clients.length).length;
  return `<h2>账号 <span class="muted h-sub">${accs.length} 个 · 游戏中 ${live}</span></h2>
  <div class="toolbar">
    <button id="accAdd">新增账号</button>
    <button class="ghost" id="accImport">批量导入</button>
    <button class="ghost" id="accBindAll">给所有账号补机器码 + 代理</button>
    <button class="small ghost" id="accSelAll" ${list.length ? "" : "disabled"}>${filter || rf ? `全选筛选结果 (${list.length})` : "全选"}</button>
    <span class="grow"></span>
    ${clients.length ? `<button class="small ghost" id="clBroadcast" title="命令走游戏聊天框, 例如 /echo 、/gs change 1">给全部游戏发命令</button>` : ""}
    <span class="seg">${[["", "全部", accs.length], ["老板号", "老板号", cnt("老板号")], ["小号", "小号", cnt("小号")], ["-", "未标", cnt("-")]].filter(([v, , c]) => v === "" || c).map(([v, t, c]) => `<button class="${rf === v ? "on" : ""}" data-role-filter="${v}">${t} ${c}</button>`).join("")}</span>
    <span class="search"><input id="accFilter" placeholder="搜索 账号/备注/分组/角色  ( / )" value="${esc(S.accFilter || "")}">${filter ? `<button class="search-x" data-clear-filter title="清空 (Esc)">×</button>` : ""}</span>
  </div>
  ${accGroups(list)}${list.length ? "" : accs.length ? `<div class="empty">没有匹配的账号 <button class="small ghost" data-clear-filter>清空筛选</button></div>` : `<div class="empty">还没有账号, 点左上「新增账号」或「批量导入」</div>`}
  ${teamStrip(teams, chars)}
  ${n ? `<div class="selbar"><span class="pill on">已选 ${n} 个</span>
    <button class="small" id="accBatchLaunch">上号</button><button class="small" id="accBatchParty">组队</button><button class="small" id="accBatchDuty">进本</button>
    <button class="small ghost" id="accBatchLeave">退本</button><button class="small ghost" id="accBatchLogin">仅登录</button><button class="small ghost" id="accBatchTravel">跨区进入</button>
    <span class="grow"></span><button class="small ghost" id="accSelNone">取消选择 <span class="muted">Esc</span></button></div>` : ""}`;
};

function accGroups(list) {
  const by = new Map();
  for (const a of list) { const g = a.group_name || ""; if (!by.has(g)) by.set(g, []); by.get(g).push(a); }
  if (by.size === 1 && by.has("")) return `<div class="acc-grid">${list.map(accCard).join("")}</div>`;
  const names = [...by.keys()].sort((x, y) => (x === "") - (y === "") || x.localeCompare(y, "zh"));
  return names.map((g) => `<section class="acc-group">${accGroupHead(g, by.get(g))}<div class="acc-grid">${by.get(g).map(accCard).join("")}</div></section>`).join("");
};

function accountFields(a = {}) {
  const agents = S.cache.agents || [];
  const areas = S.cache.areas || [];
  return [
    { name: "label", label: "备注名", value: a.label || "" },
    { name: "login_type", label: "登录方式", type: "select", value: a.login_type || "Static", options: Object.entries(LOGIN_TYPES) },
    { name: "username", label: "账号", value: a.username || "", placeholder: "盛趣通行证 / 手机号 (扫码和一键登录可留空, 登录后自动回填)" },
    { name: "password", label: "密码", type: "password", value: "", placeholder: a.id ? (a.has_password ? "已保存, 留空不改" : "未保存") : "账号密码登录必填" },
    { name: "area_name", label: "大区", type: "select", value: a.area_name || "", options: [["", "(上号时再选)"], ...areas.map((x) => [x.AreaName, x.AreaName])] },
    { name: "target_world", label: "小区", type: "select", value: a.target_world || "", options: [["", "原服 (不跨服)"], ["*", "随机小区"], ...(S.cache.dcWorlds || []).flatMap((x) => x.worlds.map((w) => [w, `${x.areaName} · ${w}`]))] },
    { name: "role", label: "标签", type: "select", value: a.role || "", options: [["", "(不标)"], ["老板号", "老板号"], ["小号", "小号"]] },
    { name: "group_name", label: "分组", value: a.group_name || "", placeholder: "同组的号可以一键上号 / 组队, 例如 车队A" },
    { name: "agent_id", label: "训练机", type: "select", value: a.agent?.id || "", options: [["", "自动 (只有一台在线时)"], ...agents.map((g) => [g.id, g.name])] },
    { name: "enable_dalamud", label: "Dalamud", type: "checkbox", value: a.enable_dalamud ?? true, hint: "注入 Dalamud (插件控制需要)" },
    { name: "tags", label: "标签", value: a.tags || "" },
    { name: "note", label: "备注", value: a.note || "" },
  ];
}

function bindAccounts(view) {
  $("#accSelAll", view) && ($("#accSelAll", view).onclick = () => { (S.accShown || []).forEach((id) => S.accSel.add(id)); render(false); });
  $$("[data-clear-filter]", view).forEach((b) => b.onclick = () => { S.accFilter = ""; S.roleFilter = ""; render(false); });
  $("#accSelNone", view) && ($("#accSelNone", view).onclick = () => { S.accSel.clear(); render(false); });
  $("#accBatchLaunch", view) && ($("#accBatchLaunch", view).onclick = () => batchLogin(true));
  $("#accBatchLogin", view) && ($("#accBatchLogin", view).onclick = () => batchLogin(false));
  $("#accBatchParty", view) && ($("#accBatchParty", view).onclick = () => partyModal((S.cache.accounts || []).filter((a) => S.accSel.has(a.id))));
  $$("[data-role-filter]", view).forEach((b) => b.onclick = () => { S.roleFilter = b.dataset.roleFilter; render(false); });
  $("#accBatchDuty", view) && ($("#accBatchDuty", view).onclick = () => dutyModal({ accs: (S.cache.accounts || []).filter((a) => S.accSel.has(a.id)) }));
  $("#accBatchLeave", view) && ($("#accBatchLeave", view).onclick = () => dutyLeave({ accounts: [...S.accSel] }, `选中的 ${S.accSel.size} 个号`).catch(() => {}));
  $$("[data-tm-duty]", view).forEach((b) => b.onclick = () => dutyModal({ team: (S.cache.teams || []).find((t) => t.id === +b.dataset.tmDuty) }));
  $$("[data-tm-leave]", view).forEach((b) => b.onclick = () => dutyLeave({ team: +b.dataset.tmLeave }, `队伍「${((S.cache.teams || []).find((t) => t.id === +b.dataset.tmLeave) || {}).name || ""}」`).catch(() => {}));
  $("#accBatchTravel", view) && ($("#accBatchTravel", view).onclick = () => travelModal((S.cache.accounts || []).filter((a) => S.accSel.has(a.id))));
  $("#accFilter", view)?.addEventListener("input", (e) => { S.accFilter = e.target.value; clearTimeout(S._f); S._f = setTimeout(() => render(false), 250); });
  $("#accAdd", view) && ($("#accAdd", view).onclick = () => formModal("新增账号", [...accountFields(), { name: "auto_proxy", label: "代理", type: "checkbox", value: true, hint: "自动分配一个空闲代理" }], async (v) => {
    await POST("/api/accounts", { ...v, auto_device: true });
    toast("已添加, 已生成独立机器码 (一号一码)"); render();
  }, "添加"));
  $("#accImport", view) && ($("#accImport", view).onclick = () => formModal("批量导入账号", [
    { name: "text", label: "每行一个: 账号,密码,大区(可选),备注名(可选),标签(可选 老板号/小号)", type: "textarea", placeholder: "abc@163.com,password,陆行鸟,小号1,小号" },
    { name: "login_type", label: "登录方式", type: "select", value: "Static", options: Object.entries(LOGIN_TYPES) },
    { name: "role", label: "标签", type: "select", value: "", options: [["", "(不标)"], ["老板号", "老板号"], ["小号", "小号"]], hint: "整批打这个标签 (每行第 5 列也可以单独写 老板号/小号)" },
    { name: "group_name", label: "分组", value: "", placeholder: "整批放进这个分组 (可留空)" },
    { name: "auto_proxy", label: "代理", type: "checkbox", value: true, hint: "每个号自动分配空闲代理" },
  ], async (v) => {
    const r = await POST("/api/accounts/import", { ...v, auto_device: true });
    toast(`导入 ${r.added} 个` + (r.errors.length ? `, ${r.errors.length} 个失败: ${r.errors.slice(0, 3).join("; ")}` : ""), r.errors.length > 0); render();
  }, "导入"));
  $("#accBindAll", view) && ($("#accBindAll", view).onclick = async (e) => {
    const b = e.currentTarget; b.disabled = true;
    try { const r = await act(() => POST("/api/accounts/bind-all", {})); toast(r.devices || r.proxies ? `补了新机器码 ${r.devices} 套, 代理 ${r.proxies} 个` : "都已经有机器码和代理了"); render(false); }
    catch { b.disabled = false; }
  });
}

views.devices = async () => {
  const rows = await GET("/api/devices");
  return `<h2>机器码</h2>
  <p class="muted">格式与橙月/粉月一致: DeviceId = MD5(MAC):CPU哈希:DISK哈希, CASCID = CID+MD5(MAC)。登录时发送 deviceId / macId / epName 和 CASCID cookie。新账号自动生成, 一号一码。</p>
  <div class="toolbar"><button id="devGen">批量生成</button><button class="ghost" id="devAdd">手动添加 (比如真机)</button></div>
  <table><tr><th>#</th><th>MAC</th><th>主机名</th><th>DeviceId</th><th>CASCID</th><th>绑定账号</th><th>来源</th><th>创建</th><th></th></tr>
  ${rows.map((d) => `<tr><td>${d.id}</td><td class="mono">${esc(d.mac)}</td><td class="mono">${esc(d.host_name)}</td><td class="mono" style="max-width:300px">${esc(d.device_id)}</td>
    <td class="mono">${esc(d.cas_cid)}</td><td>${d.account_label ? esc(d.account_label) : `<span class="muted">空闲</span>`}</td><td>${esc(d.source)}</td><td>${ago(d.created_at)}</td>
    <td>${d.account_id ? "" : `<button class="small danger" data-dev-del="${d.id}">删除</button>`}</td></tr>`).join("") || `<tr><td colspan="9" class="empty-row">还没有机器码。新增账号时会自动生成, 也可以「批量生成」</td></tr>`}
  </table>`;
};

views.proxies = async () => {
  const [rows, agents] = await Promise.all([GET("/api/proxies"), GET("/api/agents")]);
  S.cache.agents = agents;
  return `<h2>代理</h2>
  <p class="muted">只用于登录请求和跨区请求 (盛趣只记录登录 IP 和机器码), 游戏连接不走代理。支持 http:// 和 socks5://, 可带 用户:密码@。测试通过训练机发起。</p>
  <div class="toolbar"><button id="pxAdd">添加</button><button class="ghost" id="pxImport">批量导入</button><button class="ghost" id="pxTestAll">全部测试</button></div>
  <table><tr><th>#</th><th>名称</th><th>地址</th><th>状态</th><th>出口 IP</th><th>延迟</th><th>绑定账号</th><th>操作</th></tr>
  ${rows.map((p) => `<tr><td>${p.id}</td><td>${esc(p.name)}<div class="muted">${esc(p.note)}</div></td><td class="mono">${esc(p.display)}</td>
    <td>${p.enabled ? "" : `<span class="tag">停用</span>`}${p.last_test_at == null ? `<span class="muted">未测试</span>` : p.last_test_ok ? `<span class="tag ok">可用</span>` : `<span class="tag err" title="${esc(p.last_error || "")}">不可用</span>`}</td>
    <td class="mono">${esc(p.last_ip || "")}</td><td>${p.last_latency_ms != null ? p.last_latency_ms + " ms" : ""}</td>
    <td>${p.account_label ? esc(p.account_label) : `<span class="muted">空闲</span>`}</td>
    <td><div class="actions"><button class="small ghost" data-px-test="${p.id}">测试</button>
      <button class="small ghost" data-px-edit="${p.id}">编辑</button>
      <button class="small danger" data-px-del="${p.id}">删除</button></div></td></tr>`).join("") || `<tr><td colspan="8" class="empty-row">还没有代理。点「添加」或「批量导入」</td></tr>`}
  </table>`;
};

function gameRows(a, clients) {
  return a.games.map((g) => {
    const c = clients.find((x) => x.agentId === a.id && x.pid === g.pid);
    const s = c?.status || {};
    const pl = s.plugins || [];
    const on = pl.filter((p) => p.loaded).length;
    return `<tr><td>${esc(g.pid)}</td><td>#${esc(g.accountId)} ${esc(g.label || "")}</td>
      <td>${s.name ? esc(s.name + "@" + (s.currentWorld || "")) : `<span class="muted">${esc(s.autoLogin || "未进游戏")}</span>`}</td>
      <td>${g.dalamud ? `<span class="tag ok">已注入</span>` : `<span class="tag err">没注入</span>`}</td>
      <td>${c ? `<span class="tag ok">已连接</span> <span class="muted">${esc(c.pluginVersion || "")}</span>` : `<span class="tag err">未连接</span>`}</td>
      <td>${c ? `<a data-client-plugins="${esc(c.key)}">${on}/${pl.length} 个已启用</a>` : "-"}</td>
      <td>${fmtTime(g.startedAt)}</td></tr>`;
  }).join("");
}

function showPlugins(key) {
  const draw = (el, list) => {
    el.querySelector("#plList").innerHTML = list.length ? list.map((p) => `<tr><td>${esc(p.name)}${p.dev ? ` <span class="tag">开发</span>` : ""}<div class="muted mono">${esc(p.id)} ${esc(p.version || "")}</div></td>
      <td>${p.loaded ? `<span class="tag ok">已启用</span>` : `<span class="tag">已关闭</span>`}</td>
      <td>${p.id === "Aetherlink" ? "" : `<button class="small ${p.loaded ? "danger" : ""}" data-pl-id="${esc(p.id)}" data-pl-on="${p.loaded ? 0 : 1}">${p.loaded ? "关闭" : "启用"}</button>`}</td></tr>`).join("") : `<tr><td class="muted">没有插件</td></tr>`;
  };
  modal(`<h2>卫月插件</h2><p class="muted">开关走卫月自带的 /xlenableplugin /xldisableplugin, 只影响这个游戏进程 (卫月会记住设置)。</p><table id="plList"><tr><td class="muted">读取中…</td></tr></table>
    <div class="form-actions"><button class="ghost" id="plClose">关闭</button></div>`, async (el) => {
    el.querySelector("#plClose").onclick = closeModal;
    const load = async () => draw(el, await POST(`/api/clients/${key}/action`, { action: "plugins.list" }));
    el.onclick = async (e) => {
      const b = e.target.closest("[data-pl-id]");
      if (!b) return;
      b.disabled = true; b.textContent = "处理中…";
      try {
        const r = await POST(`/api/clients/${key}/action`, { action: "plugin.toggle", params: { id: b.dataset.plId, enabled: b.dataset.plOn === "1" }, timeout: 20 });
        toast(`${r.name}: ${r.ok ? (r.loaded ? "已启用" : "已关闭") : r.message}`, !r.ok);
      } catch (err) { toast(err.message, true); }
      await load().catch((err) => toast(err.message, true));
    };
    await load().catch((err) => toast(err.message, true));
  });
}

views.agents = async () => {
  const [agents, clients] = await Promise.all([GET("/api/agents"), GET("/api/clients")]);
  S.cache.agents = agents; S.cache.clients = clients;
  return `<h2>训练机</h2>
  <p class="muted">在训练机上运行 Aetherlink.Agent, 把新建时给出的 agent.json 放到 Agent 目录。插件会自动拿到连接信息 (游戏由 Agent 启动时注入环境变量)。</p>
  <div class="toolbar"><button id="agAdd">新建训练机</button></div>
  ${agentTable(agents, false)}
  ${agents.some((a) => a.online) && !agents.some((a) => a.online && (a.games || []).length) ? `<h3>游戏进程</h3><div class="empty">训练机上没有开着的游戏</div>` : ""}
  ${agents.filter((a) => a.online && (a.games || []).length).map((a) => `<h3>${esc(a.name)} 的游戏进程</h3><table><tr><th>PID</th><th>账号</th><th>角色</th><th>卫月</th><th>Aetherlink</th><th>卫月插件</th><th>启动时间</th></tr>${gameRows(a, clients)}</table>`).join("")}`;
};



function teamForm(t = {}) {
  const chars = S.cache.chars || [];
  const opts = chars.map((c) => [c.content_id, `${c.name}@${c.home_world}`]);
  const members = t.member_cids || [];
  formModal(t.id ? "编辑队伍" : "新建队伍", [
    { name: "name", label: "队伍名", value: t.name || "" },
    { name: "leader_cid", label: "队长", type: "select", value: t.leader_cid || "", options: [["", "(选择)"], ...opts] },
    ...[0, 1, 2, 3, 4, 5, 6].map((i) => ({ name: "m" + i, label: `队员 ${i + 1}`, type: "select", value: members.filter((c) => c !== t.leader_cid)[i] || "", options: [["", "-"], ...opts] })),
    { name: "auto_accept", label: "自动接受", type: "checkbox", value: t.auto_accept ?? true, hint: "队员自动接受队长邀请" },
    { name: "note", label: "备注", value: t.note || "" },
  ], async (v) => {
    const member_cids = [0, 1, 2, 3, 4, 5, 6].map((i) => v["m" + i]).filter(Boolean);
    const body = { name: v.name, leader_cid: v.leader_cid, member_cids: [v.leader_cid, ...member_cids], auto_accept: v.auto_accept, note: v.note };
    if (!v.leader_cid) throw new Error("要选队长");
    t.id ? await PATCH(`/api/teams/${t.id}`, body) : await POST("/api/teams", body);
    render();
  });
}


// 超域旅行订单 / 手动下单 (原「跨区」页), 从账号卡片打开
function dcModal(a) {
  modal(`<h2>${esc(a.label)} · 超域旅行</h2>
    <p class="muted">一般直接用卡片上的「跨区进入」(自动下单 → 等传送 → 上号)。这里看历史订单、手动返回原服或手动下单。账号要先「仅登录」或「上号」拿到会话。</p>
    <div class="toolbar"><button class="small" id="dcOrdersB">历史订单</button><button class="small ghost" id="dcLoadB">手动下单</button><span class="grow"></span><button class="small ghost" onclick="closeModal()">关闭</button></div>
    <div id="dcBody"><p class="muted">读取中…</p></div>`, (el) => {
    const body = $("#dcBody", el);
    $("#dcOrdersB", el).onclick = () => dcOrders(a.id, body);
    $("#dcLoadB", el).onclick = () => dcLoad(a.id, body);
    dcOrders(a.id, body);
  });
}

async function dcLoad(aid, body) {
  body.innerHTML = `<p class="muted">读取中…</p>`;
  try {
    const sources = await GET(`/api/accounts/${aid}/dctravel/sources`);
    const groups = sources.flatMap((a) => a.groups.map((g) => ({ ...g, areaId: a.areaId, areaName: a.areaName })));
    body.innerHTML = `<div class="form">
      <label>源服务器</label><div><select id="dcSrc">${groups.map((g, i) => `<option value="${i}">${esc(g.areaName)} · ${esc(g.groupName)}</option>`).join("")}</select> <button class="ghost small" id="dcRoles">读取角色</button></div>
      <label>角色</label><div><select id="dcRole"><option value="">(先读取角色)</option></select></div>
      <label>目标</label><div><select id="dcTgt"><option value="">(先读取角色)</option></select> <span id="dcQueue" class="muted"></span></div>
    </div><div class="form-actions"><button id="dcGo">下单跨区</button></div><div id="dcResult"></div>`;
    let roles = [], targets = [];
    $("#dcRoles").onclick = async () => {
      const g = groups[$("#dcSrc").value];
      [roles, targets] = await act(() => Promise.all([
        GET(`/api/accounts/${aid}/dctravel/roles?areaId=${g.areaId}&groupId=${g.groupId}`),
        GET(`/api/accounts/${aid}/dctravel/targets?areaId=${g.areaId}&groupId=${g.groupId}`),
      ]));
      $("#dcRole").innerHTML = roles.map((r, i) => `<option value="${i}">${esc(r.roleName)}</option>`).join("") || `<option value="">没有角色</option>`;
      const tg = targets.flatMap((a) => a.groups.map((x) => ({ ...x, areaId: a.areaId, areaName: a.areaName })));
      targets = tg;
      $("#dcTgt").innerHTML = tg.map((x, i) => `<option value="${i}">${esc(x.areaName)} · ${esc(x.groupName)}${x.queueTime != null ? ` (排队 ${x.queueTime} 分)` : ""}</option>`).join("");
    };
    $("#dcGo").onclick = async () => {
      const g = groups[$("#dcSrc").value];
      const r = roles[$("#dcRole").value], t = targets[$("#dcTgt").value];
      if (!r || !t) return toast("先选角色和目标", true);
      if (!(await ask(`把 ${r.roleName} 从 ${g.groupName} 旅行到 ${t.areaName} · ${t.groupName}?`, { title: "超域旅行下单", ok: "下单" }))) return;
      const res = await act(() => POST(`/api/accounts/${aid}/dctravel/order`, {
        source: { areaId: g.areaId, areaName: g.areaName, groupId: g.groupId, groupCode: g.groupCode, groupName: g.groupName },
        target: { areaId: t.areaId, areaName: t.areaName, groupId: t.groupId, groupCode: t.groupCode, groupName: t.groupName },
        character: { roleId: r.roleId, roleName: r.roleName, areaId: g.areaId, groupId: g.groupId },
      }));
      $("#dcResult").innerHTML = `<p>订单号 <span class="mono">${esc(res.orderId)}</span> <button class="small ghost" id="dcPoll">查询状态</button></p><div id="dcStatus"></div>`;
      $("#dcPoll").onclick = async () => { const s = await act(() => GET(`/api/accounts/${aid}/dctravel/status?orderId=${encodeURIComponent(res.orderId)}`)); $("#dcStatus").innerHTML = `<pre class="mono">${esc(JSON.stringify(s, null, 2))}</pre>`; };
    };
  } catch (e) { body.innerHTML = `<p class="err">${esc(e.message)}</p>`; }
}

async function dcOrders(aid, body) {
  body.innerHTML = `<p class="muted">读取中…</p>`;
  try {
    const r = await GET(`/api/accounts/${aid}/dctravel/orders`);
    const orders = r.orders || [];
    body.innerHTML = orders.length ? `<table><tr><th>订单</th><th>角色</th><th>源</th><th>目标</th><th>状态</th><th></th></tr>${orders.map((o) => `<tr><td class="mono">${esc(o.orderId)}</td><td>${esc(o.roleName)}</td><td>${esc(o.groupName)}</td><td>${esc(o.targetGroupName)}</td><td>${esc(o.statusText ?? o.status)}</td>
      <td>${o.canTravelBack ? `<button class="small" data-dc-back='${esc(JSON.stringify(o))}'>返回原服</button>` : ""}</td></tr>`).join("")}</table>` : `<p class="muted">没有订单</p>`;
    $$("[data-dc-back]", body).forEach((b) => b.onclick = async () => {
      const o = JSON.parse(b.dataset.dcBack);
      if (!(await ask(`申请 ${o.roleName} 返回原服?`, { title: "返回原服", ok: "申请返回" }))) return;
      await act(() => POST(`/api/accounts/${aid}/dctravel/back`, { orderId: o.orderId, currentGroupId: o.targetGroupId, currentGroupCode: o.targetGroupCode, currentGroupName: o.targetGroupName }), "已提交返回");
    });
  } catch (e) { body.innerHTML = `<p class="err">${esc(e.message)}</p>`; }
}

// ---------- 老板订单: 老板号要几个低保, 起点 = 下单时背包里的个数, 自动算还差几个 ----------
views.orders = async () => {
  const [od, accs, clients] = await Promise.all([GET("/api/orders"), GET("/api/accounts"), GET("/api/clients")]);
  S.cache.accounts = accs; S.cache.clients = clients; S.cache.orderItems = od.items; S.cache.orderDuty = od.duty;
  const bosses = accs.filter((a) => a.role === "老板号");
  const orders = od.orders;
  const showDone = !!S.ordersShowDone;
  const active = orders.filter((o) => o.state === "active");
  const closed = orders.filter((o) => o.state !== "active");
  const card = (a) => {
    const mine = active.filter((o) => o.account_id === a.id);
    const l = a.loot;
    const live = a.clients.length;
    return `<div class="boss-card">
      <div class="acc-head"><span class="role-tag boss">老板号</span><span class="acc-name">${esc(a.label)}</span>
        <span class="pill ${live ? "ok" : ""}">${live ? "游戏中" : "离线"}</span><span class="grow"></span>
        <button class="small ghost" data-acc-loot="${a.id}" ${live ? "" : "disabled"} title="${live ? "现在读一次背包" : "要先上号"}">读低保</button>
        <button class="small" data-order-new="${a.id}">下单</button></div>
      <div class="muted acc-sub">${(a.characters || [])[0] ? esc(a.characters[0].name + "@" + a.characters[0].home_world) : ""}${l ? ` · 低保读取于 ${ago(l.at)}` : " · 还没读过低保"}</div>
      ${mine.length ? mine.map(orderRow).join("") : `<div class="muted tm-empty">没有进行中的订单</div>`}
    </div>`;
  };
  const orphan = active.filter((o) => !bosses.some((a) => a.id === o.account_id));
  return `<h2>老板订单 <span class="muted h-sub">${bosses.length} 个老板号 · 进行中 ${active.length} 单 · 还差 ${active.reduce((n, o) => n + o.remaining, 0)} 个</span></h2>
  <p class="muted">下单时先读一次老板号背包, 当时的个数是起点; 之后每次点「读低保」自动算「已打 / 还差」, 打够自动完成。点「安排组队」用老板号 + 在游戏里的小号拉队。</p>
  <div class="toolbar"><button id="ordNew">新订单</button><span class="grow"></span>
    <label class="check"><input type="checkbox" id="ordShowDone" ${showDone ? "checked" : ""}> 显示已完成 / 取消 (${closed.length})</label></div>
  ${bosses.length ? `<div class="acc-grid">${bosses.map(card).join("")}</div>` : `<p class="muted">还没有老板号。在账号卡片名字左边点「+标签」标成老板号, 或新增账号时选标签。</p>`}
  ${orphan.length ? `<h3>其他账号的订单</h3>${orphan.map(orderRow).join("")}` : ""}
  ${showDone && closed.length ? `<h3>已完成 / 取消</h3>${closed.map(orderRow).join("")}` : ""}`;
};

function orderRow(o) {
  const pct = Math.min(100, Math.round((o.got / Math.max(1, o.qty)) * 100));
  const st = o.state === "done" ? `<span class="tag ok">已完成</span>` : o.state === "cancel" ? `<span class="tag">已取消</span>` : o.remaining ? `<span class="tag warn">还差 ${o.remaining} 个</span>` : `<span class="tag ok">够了</span>`;
  return `<div class="order ${o.state}">
    <div class="o-head"><b>${esc(o.item_name)}</b> ×${o.qty}${o.duty ? ` <span class="muted">${esc(o.duty)}</span>` : ""}<span class="grow"></span>${st}</div>
    <div class="o-bar"><span style="width:${pct}%"></span></div>
    <div class="o-meta">现在 <b>${o.current ?? "?"}</b> 个 · 起点 ${o.base_count} · 已打 <b>${o.got}</b> / ${o.qty}${o.state !== "active" ? "" : o.loot_at ? ` · <span class="muted">读取于 ${ago(o.loot_at)}</span>` : ` · <span class="muted">还没读过</span>`}
      ${o.role !== "老板号" ? ` · ${esc(o.account_label)}` : ""}${o.note ? ` · <span class="muted">${esc(o.note)}</span>` : ""}</div>
    <div class="g-acts">
      ${o.state === "active" ? `<button class="small" data-order-party="${o.id}">安排组队</button>
        <button class="small ghost" data-order-edit="${o.id}">改</button>
        <button class="small ghost" data-order-state="${o.id}" data-st="done">标完成</button>
        <button class="small ghost" data-order-state="${o.id}" data-st="cancel">取消</button>`
      : `<button class="small ghost" data-order-state="${o.id}" data-st="active">重新开始</button>`}
      <button class="icon-btn danger" data-order-del="${o.id}" title="删除">${ICON.trash}</button>
    </div></div>`;
}

function orderForm(accId) {
  const accs = (S.cache.accounts || []);
  const bosses = accs.filter((a) => a.role === "老板号");
  const pool = bosses.length ? bosses : accs;
  const items = S.cache.orderItems || [];
  const duty = S.cache.orderDuty || {};
  formModal("新订单", [
    { name: "account_id", label: "老板号", type: "select", value: accId || pool[0]?.id || "", options: pool.map((a) => [a.id, a.label + (a.clients.length ? " (游戏中)" : "")]) },
    { name: "item_id", label: "低保", type: "select", value: 52321, options: items.filter((x) => x.group !== "神典石").map((x) => [x.id, `${x.group} · ${x.name}${duty[x.id] ? " (" + duty[x.id] + ")" : ""}`]) },
    { name: "qty", label: "要几个", type: "number", value: 5 },
    { name: "base_count", label: "起点", placeholder: "留空 = 自动读老板号背包现在的个数" },
    { name: "note", label: "备注", placeholder: "例如 价格 / 截止时间" },
  ], async (v) => {
    const r = await POST("/api/orders", { account_id: +v.account_id, item_id: +v.item_id, qty: +v.qty, base_count: v.base_count === "" ? null : +v.base_count, note: v.note });
    toast(`已下单: ${r.item_name} ×${r.qty}, 起点 ${r.base_count}${r.warning ? " (" + r.warning + ")" : ""}`, !!r.warning);
    render(false);
  }, "下单");
}

views.events = async () => {
  const ev = await GET("/api/events?limit=300");
  const lv = S.logLv || "";
  const cnt = (l) => ev.filter((e) => e.level === l).length;
  return `<h2>日志 <span class="muted h-sub">最近 ${ev.length} 条</span></h2>
  <div class="toolbar"><span class="seg">${[["", "全部", ev.length], ["warn", "警告", cnt("warn")], ["error", "错误", cnt("error")]].map(([v, t, c]) => `<button class="${lv === v ? "on" : ""}" data-log-lv="${v}">${t} ${c}</button>`).join("")}</span>
    <span class="grow"></span><span class="search"><input id="logFilter" placeholder="搜索 来源 / 内容  ( / )" value="${esc(S.logFilter || "")}"></span></div>
  ${eventTable(ev)}<div class="empty" id="logEmpty" hidden>没有匹配的日志</div>`;
};
function filterLogs(view) {
  const lv = S.logLv || "", q = (S.logFilter || "").toLowerCase();
  let shown = 0;
  $$("table.log tr[class^=lv-]", view).forEach((tr) => {
    const ok = (!lv || tr.className === "lv-" + lv) && (!q || tr.textContent.toLowerCase().includes(q));
    tr.hidden = !ok; if (ok) shown++;
  });
  const e = $("#logEmpty", view); if (e) e.hidden = shown > 0;
}
function bindEvents(view) {
  $$("[data-log-lv]", view).forEach((b) => b.onclick = () => { S.logLv = b.dataset.logLv; $$("[data-log-lv]", view).forEach((x) => x.classList.toggle("on", x === b)); filterLogs(view); });
  $("#logFilter", view)?.addEventListener("input", (e) => { S.logFilter = e.target.value; filterLogs(view); });
  filterLogs(view);
}

// ---------- 账号卡片: 勾选 / 大区 / 小区 ----------
document.addEventListener("change", async (e) => {
  const t = e.target;
  const d = t.dataset || {};
  try {
    if (d.accSel) {
      S.accSel ||= new Set();
      t.checked ? S.accSel.add(+d.accSel) : S.accSel.delete(+d.accSel);
      render(false);
    } else if (d.accArea !== undefined && d.accArea !== "") {
      const a = (S.cache.accounts || []).find((x) => x.id == d.accArea);
      const ws = ((S.cache.dcWorlds || []).find((x) => x.areaName === t.value) || {}).worlds || [];
      const body = { area_name: t.value };
      if (a && a.target_world && a.target_world !== "*" && !ws.includes(a.target_world)) body.target_world = "";
      await PATCH(`/api/accounts/${d.accArea}`, body);
      toast(`${a ? a.label : ""}: 大区 ${t.value || "未选"}`); render(false);
    } else if (d.accChara !== undefined && d.accChara !== "") {
      await PATCH(`/api/accounts/${d.accChara}`, { login_character: t.value });
      toast(t.value ? "进游戏时选这个角色, 大区跟着设好了" : "进游戏角色: 自动 (这个大区最近玩的)"); render(false);
    } else if (d.accWorld !== undefined && d.accWorld !== "") {
      await PATCH(`/api/accounts/${d.accWorld}`, { target_world: t.value });
      toast(t.value === "*" ? "进游戏后随机去一个小区" : t.value ? `进游戏后跨界传送到 ${t.value}` : "留在原服"); render(false);
    }
  } catch (err) { toast(err.message, true); }
});

// 跨区进入: 选目标大区 / 服务器, 每个账号用卡片上的「进游戏角色」(自动 = 第一个角色)
function travelModal(accs) {
  if (!accs.length) return toast("先勾选账号", true);
  const dcs = S.cache.dcWorlds || [];
  if (!dcs.length) return toast("还没有大区列表, 先读一次角色", true);
  const first = accs[0];
  const dc0 = first.area_name && dcs.some((x) => x.areaName === first.area_name) ? first.area_name : dcs[0].areaName;
  const worldOpts = (dc) => [["*", "随机服务器 (原大区 = 原服)"], ...((dcs.find((x) => x.areaName === dc) || {}).worlds || []).map((w) => [w, w])]
    .map(([v, t]) => `<option value="${esc(v)}">${esc(t)}</option>`).join("");
  const who = accs.map((a) => {
    const c = (a.characters || []).find((x) => x.content_id === a.login_character) || (a.characters || [])[0];
    return `<div class="muted">${esc(a.label)}: ${c ? esc(c.name + "@" + c.home_world) + (c.last_dc && c.last_dc !== c.home_dc ? ` (在 ${esc(c.last_dc)})` : "") : "角色: 跨区前自动读取"}</div>`;
  }).join("");
  modal(`<h2>跨区进入 (${accs.length} 个号)</h2>
    <p class="muted">流程: 训练机登录 → 关掉开着的游戏 → 超域旅行 (角色在外面会先返回) → 等传送完成 → 切大区 → 上号自动进游戏。进度显示在账号卡片上。</p>
    <div class="form">
      <label>目标大区</label><div><select id="trDc">${dcs.map((x) => `<option ${x.areaName === dc0 ? "selected" : ""}>${esc(x.areaName)}</option>`).join("")}</select></div>
      <label>服务器</label><div><select id="trWorld">${worldOpts(dc0)}</select></div>
      <label>上号</label><div><label class="check"><input type="checkbox" id="trLaunch" checked> 到了直接上号进游戏</label></div>
      <label>角色</label><div>${who}</div>
    </div><p class="error" id="formErr"></p>
    <div class="form-actions"><button class="ghost" id="fCancel">取消</button><button id="fOk">开始跨区</button></div>`, (el) => {
    $("#trDc", el).onchange = () => { $("#trWorld", el).innerHTML = worldOpts($("#trDc", el).value); };
    $("#fCancel", el).onclick = closeModal;
    $("#fOk", el).onclick = async () => {
      const body = { area_name: $("#trDc", el).value, world: $("#trWorld", el).value, launch: $("#trLaunch", el).checked };
      $("#fOk", el).disabled = true;
      let ok = 0;
      for (const a of accs) {
        try { await POST(`/api/accounts/${a.id}/travel`, body); ok++; } catch (e) { toast(`${a.label}: ${e.message}`, true); }
      }
      closeModal();
      toast(`已开始 ${ok} 个号跨区进入 ${body.area_name}${body.world !== "*" ? "·" + body.world : ""}`);
      render(false);
    };
  });
}

async function batchLogin(launch, only) {
  const accs = only || (S.cache.accounts || []).filter((a) => S.accSel.has(a.id));
  const skipped = launch ? accs.filter((a) => !a.area_name) : [];
  let ok = 0;
  for (const a of accs) {
    if (skipped.includes(a)) continue;
    try { await POST(`/api/accounts/${a.id}/login`, { launch }); ok++; } catch (e) { toast(`${a.label}: ${e.message}`, true); }
    await new Promise((r) => setTimeout(r, 800));
  }
  toast(`已提交 ${ok} 个` + (skipped.length ? `, ${skipped.length} 个没选大区跳过: ${skipped.map((a) => a.label).join(", ")}` : ""), skipped.length > 0);
  render(false);
}

// ---------- 事件绑定 (委托) ----------
document.addEventListener("click", async (e) => {
  const t = e.target.closest("[data-acc-login],[data-acc-kill],[data-acc-edit],[data-acc-del],[data-acc-dev],[data-acc-devinfo],[data-acc-proxy],[data-dev-del],[data-px-test],[data-px-edit],[data-px-del],[data-agent-edit],[data-agent-token],[data-agent-del],[data-client-cmd],[data-client-act],[data-client-kill],[data-client-gear],[data-client-job],[data-client-repair],[data-tm-repair],[data-acc-launch],[data-acc-roles],[data-acc-group],[data-acc-travel],[data-acc-loot],[data-acc-loothist],[data-acc-lootopen],[data-group-travel],[data-group-sel],[data-client-plugins],[data-group-login],[data-group-form],[data-tm-form],[data-tm-disband],[data-tm-edit],[data-tm-del],[data-char-del],#devGen,#devAdd,#pxAdd,#pxImport,#pxTestAll,#agAdd,#clBroadcast,#tmAdd,#tmChars,[data-acc-dc],[data-acc-role],#ordNew,#ordShowDone,[data-order-new],[data-order-party],[data-order-edit],[data-order-state],[data-order-del]");
  if (!t) return;
  if (t.dataset.busy) return; // 上一下还没跑完, 不重复发
  const d = t.dataset;
  const acc = (id) => (S.cache.accounts || []).find((a) => a.id == id);
  const isBtn = t.tagName === "BUTTON";
  let spin;
  if (isBtn) { t.dataset.busy = "1"; spin = setInterval(() => { if (!S.askKey) { t.classList.add("busy"); clearInterval(spin); } }, 250); }
  try {
    if (d.accLogin) {
      const a = acc(d.accLogin);
      const launch = d.launch === "1";
      const go = async () => {
        t.disabled = true;
        await act(() => POST(`/api/accounts/${a.id}/login`, { launch }), `${a.label}: 已提交${launch ? "上号" : "登录"}`);
        render(false);
      };
      launch && !a.area_name ? pickArea(a, go) : await go();
    } else if (d.accKill) {
      if (await ask(`关闭 ${acc(d.accKill)?.label || "这个账号"} 的所有游戏进程?`, { title: "关游戏", ok: "关闭", danger: true })) {
        const r = await act(() => POST(`/api/accounts/${d.accKill}/kill`));
        toast(r?.killed?.length ? `已关闭 ${r.killed.length} 个游戏进程` : (r?.message || "没找到这个号的游戏进程"), !r?.killed?.length);
      }
    } else if (d.accEdit) {
      const a = acc(d.accEdit);
      formModal(`编辑 ${a.label}`, [...accountFields(a), { name: "clear_quick_secret", label: "快速登录", type: "checkbox", value: false, hint: "清除已保存的快速登录密钥" }], async (v) => {
        if (!v.password) delete v.password;
        v.agent_id = v.agent_id || null;
        await PATCH(`/api/accounts/${a.id}`, v); render();
      });
    } else if (d.accDel) {
      const a = acc(d.accDel);
      if (await ask(`删除账号 ${a.label}? 它的机器码也一起删除, 删了不能恢复。`, { title: "删除账号", ok: "删除", danger: true })) { await act(() => DEL(`/api/accounts/${a.id}?with_device=1`), "已删除"); render(); }
    } else if (d.accDev) {
      const a = acc(d.accDev);
      if (await ask(`给 ${a.label} 换一套新的随机机器码? 旧的会被删除 (相当于换了一台电脑)`, { title: "换机器码", ok: "换码", danger: true })) { await act(() => POST(`/api/accounts/${a.id}/device`, { action: "random" }), "已换码"); render(); }
    } else if (d.accDevinfo) {
      const a = acc(d.accDevinfo);
      const v = a.device;
      modal(`<h2>${esc(a.label)} 的机器码</h2>${v ? `<div class="form"><label>MAC</label><div class="mono">${esc(v.mac)}</div><label>主机名</label><div class="mono">${esc(v.host_name)}</div>
        <label>DeviceId</label><div class="mono">${esc(v.device_id)}</div><label>CASCID</label><div class="mono">${esc(v.cas_cid)}</div></div>` : `<p>未绑定</p>`}
        <div class="form-actions"><button class="ghost" onclick="closeModal()">关闭</button></div>`);
    } else if (d.accProxy) {
      const a = acc(d.accProxy);
      const pxs = await GET("/api/proxies");
      const opts = [["", "直连 (不用代理)"], ["auto", "自动分配空闲代理"], ...pxs.filter((p) => !p.account_id || p.account_id === a.id).map((p) => [p.id, `${p.name} ${p.display}${p.last_ip ? " → " + p.last_ip : ""}`])];
      formModal(`${a.label} 的代理`, [{ name: "proxy_id", label: "代理", type: "select", value: a.proxy?.id || "", options: opts }], async (v) => { await POST(`/api/accounts/${a.id}/proxy`, { proxy_id: v.proxy_id || null }); render(); });
    } else if (t.id === "devGen") {
      formModal("批量生成机器码", [{ name: "count", label: "数量", type: "number", value: 10 }], async (v) => { await POST("/api/devices/generate", { count: +v.count }); render(); }, "生成");
    } else if (t.id === "devAdd") {
      formModal("手动添加机器码", [{ name: "mac", label: "MAC", placeholder: "AA-BB-CC-DD-EE-FF" }, { name: "host_name", label: "主机名", placeholder: "DESKTOP-XXXXXXX" }, { name: "note", label: "备注" }],
        async (v) => { await POST("/api/devices", v); render(); }, "添加");
    } else if (d.devDel) {
      if (await ask("删除这套机器码?", { title: "删除机器码", ok: "删除", danger: true })) { await act(() => DEL(`/api/devices/${d.devDel}`)); render(); }
    } else if (t.id === "pxAdd") {
      formModal("添加代理", [{ name: "name", label: "名称" }, { name: "url", label: "地址", placeholder: "socks5://user:pass@1.2.3.4:1080" }, { name: "note", label: "备注" }], async (v) => { await POST("/api/proxies", v); render(); }, "添加");
    } else if (t.id === "pxImport") {
      formModal("批量导入代理", [{ name: "text", label: "每行一个 (支持 socks5://u:p@host:port、http://...、host:port:user:pass、名称,地址)", type: "textarea" }],
        async (v) => { const r = await POST("/api/proxies/import", v); toast(`导入 ${r.added} 个` + (r.errors.length ? `, 失败: ${r.errors.slice(0, 3).join("; ")}` : ""), r.errors.length > 0); render(); }, "导入");
    } else if (d.pxTest) {
      t.disabled = true; t.textContent = "测试中";
      const r = await act(() => POST(`/api/proxies/${d.pxTest}/test`, {}));
      toast(r.ok ? `可用, 出口 ${r.ip}, ${r.latencyMs} ms` : `不可用: ${r.error}`, !r.ok); render(false);
    } else if (t.id === "pxTestAll") {
      const pxs = await GET("/api/proxies");
      t.disabled = true;
      let ok = 0;
      for (const p of pxs) { t.textContent = `测试中 ${pxs.indexOf(p) + 1}/${pxs.length}`; try { const r = await POST(`/api/proxies/${p.id}/test`, {}); if (r.ok) ok++; } catch (err) { toast(err.message, true); break; } }
      toast(`可用 ${ok} / ${pxs.length}`); render();
    } else if (d.pxEdit) {
      const p = (await GET("/api/proxies")).find((x) => x.id == d.pxEdit);
      formModal("编辑代理", [{ name: "name", label: "名称", value: p.name }, { name: "url", label: "新地址", placeholder: "留空不改" }, { name: "enabled", label: "启用", type: "checkbox", value: !!p.enabled }, { name: "note", label: "备注", value: p.note }],
        async (v) => { await PATCH(`/api/proxies/${p.id}`, v); render(); });
    } else if (d.pxDel) {
      if (await ask("删除这个代理? 绑定的账号会变成直连。", { title: "删除代理", ok: "删除", danger: true })) { await act(() => DEL(`/api/proxies/${d.pxDel}`)); render(); }
    } else if (t.id === "agAdd") {
      formModal("新建训练机", [{ name: "name", label: "名称", placeholder: "train-01" }], async (v) => {
        const r = await POST("/api/agents", v);
        setTimeout(() => showAgentConfig(r), 50); render();
      }, "新建");
    } else if (d.agentToken) {
      if (await ask("重置 token? 旧 token 立即失效, 训练机需要换新的 agent.json。", { title: "重置 token", ok: "重置", danger: true })) { const r = await act(() => POST(`/api/agents/${d.agentToken}/token`)); showAgentConfig(r); }
    } else if (d.agentEdit) {
      const a = (S.cache.agents || []).find((x) => x.id == d.agentEdit);
      const s = a.settings;
      formModal(`训练机 ${a.name}`, [
        { name: "name", label: "名称", value: a.name },
        { name: "gamePath", label: "游戏目录", value: s.gamePath, placeholder: "留空 = 用 XIVLauncherCN 设置里的目录" },
        { name: "enableDalamud", label: "Dalamud", type: "checkbox", value: s.enableDalamud, hint: "启用" },
        { name: "dalamudLoadMethod", label: "注入方式", type: "select", value: s.dalamudLoadMethod, options: [["EntryPoint", "EntryPoint (推荐)"], ["DllInject", "DllInject"]] },
        { name: "dalamudInjectionDelayMs", label: "注入延迟 ms", type: "number", value: s.dalamudInjectionDelayMs },
        { name: "maxClients", label: "最多开几个", type: "number", value: s.maxClients },
        { name: "encryptArguments", label: "参数加密", type: "checkbox", value: s.encryptArguments, hint: "加密启动参数 (和登录器默认一致)" },
        { name: "additionalLaunchArgs", label: "附加参数", value: s.additionalLaunchArgs },
        { name: "autoScanRoles", label: "读取角色", type: "checkbox", value: s.autoScanRoles ?? true, hint: "登录成功后自动读取所有大区的角色" },
        { name: "unlockMultiInstance", label: "多开", type: "checkbox", value: s.unlockMultiInstance ?? true, hint: "自动解除游戏多开限制 (同 DR, 关掉游戏的多开互斥体)" },
        { name: "autoEnterGame", label: "进入游戏", type: "checkbox", value: s.autoEnterGame ?? true, hint: "标题画面自动开始 → 选角色 → 进游戏" },
        { name: "pluginPath", label: "插件路径", value: s.pluginPath || "", placeholder: "留空 = 训练机目录旁的 plugin\\Aetherlink\\Aetherlink.dll" },
      ], async (v) => {
        const { name, ...settings } = v;
        settings.dalamudInjectionDelayMs = +settings.dalamudInjectionDelayMs || 0; settings.maxClients = +settings.maxClients || 8;
        await PATCH(`/api/agents/${a.id}`, { name, settings }); render();
      });
    } else if (d.agentDel) {
      if (await ask("删除这台训练机?", { title: "删除训练机", ok: "删除", danger: true })) { await act(() => DEL(`/api/agents/${d.agentDel}`)); render(); }
    } else if (d.clientGear) {
      showGear(d.clientGear);
    } else if (d.clientJob) {
      showJobSwitch(d.clientJob);
    } else if (d.clientRepair) {
      showRepair(d.clientRepair);
    } else if (d.tmRepair) {
      t.disabled = true;
      try {
        const r = await act(() => POST(`/api/teams/${d.tmRepair}/repair`, { threshold: 30 }));
        const vals = Object.values(r);
        toast(`修理完成 ${vals.filter((x) => x.ok).length} / ${vals.length}` + (vals.some((x) => !x.ok) ? " (详情看日志)" : ""), vals.some((x) => !x.ok));
      } finally { t.disabled = false; }
    } else if (d.clientPlugins) {
      showPlugins(d.clientPlugins);
    } else if (d.groupTravel !== undefined) {
      travelModal((S.cache.accounts || []).filter((x) => (x.group_name || "") === d.groupTravel));
    } else if (d.accLoot) {
      t.disabled = true; t.textContent = "读取中…";
      try {
        const r = await POST(`/api/accounts/${d.accLoot}/loot`, {});
        const have = (r.items || []).filter((x) => x.count > 0);
        toast(`低保: ${have.map((x) => x.name + "×" + x.count).join(", ") || "没有"}${r.error ? " (" + r.error + ")" : ""}`, !!r.error);
      } catch (err) { toast(err.message, true); }
      render(false);
    } else if (d.accLoothist) {
      lootHistory(acc(d.accLoothist)).catch((err) => toast(err.message, true));
    } else if (d.accTravel) {
      travelModal([acc(d.accTravel)]);
    } else if (d.accGroup) {
      const a = acc(d.accGroup);
      const groups = [...new Set((S.cache.accounts || []).map((x) => x.group_name).filter(Boolean))];
      formModal(`${a.label}: 分组`, [{ name: "group_name", label: "分组", value: a.group_name || "", placeholder: groups.length ? "已有: " + groups.join(" / ") : "例如 车队A, 留空 = 不分组" }],
        async (v) => { await PATCH(`/api/accounts/${a.id}`, { group_name: v.group_name.trim() }); render(false); });
    } else if (d.groupSel !== undefined) {
      S.accSel ||= new Set();
      (S.cache.accounts || []).filter((x) => (x.group_name || "") === d.groupSel).forEach((x) => S.accSel.add(x.id));
      render(false);
    } else if (d.groupLogin !== undefined) {
      const accs = (S.cache.accounts || []).filter((x) => (x.group_name || "") === d.groupLogin);
      const launch = d.launch === "1";
      if (await ask(`${d.groupLogin || "未分组"}: ${launch ? "上号" : "仅登录"} ${accs.length} 个号?`, { title: launch ? "整组上号" : "整组仅登录", ok: launch ? "上号" : "登录" })) { t.disabled = true; await batchLogin(launch, accs); }
    } else if (d.groupForm !== undefined) {
      t.disabled = true;
      const r = await act(() => POST("/api/account-groups/form", { group: d.groupForm }));
      t.disabled = false;
      if (r) toast(`${d.groupForm}: ` + partyMsg(r), !r.invite.ok);
    } else if (d.accRoles) {
      const a = acc(d.accRoles);
      t.disabled = true; t.textContent = "读取中…";
      try {
        const r = await POST(`/api/accounts/${a.id}/roles`);
        toast(`${a.label}: 读到 ${r.count} 个角色` + (r.failed.length ? ` (${r.failed.length} 个服务器失败)` : ""), r.failed.length > 0);
      } catch (e) { toast(e.message, true); }
      render(false);
    } else if (d.accLaunch) {
      const a = acc(d.accLaunch);
      const go = async () => {
        t.disabled = true;
        await act(() => POST(`/api/accounts/${a.id}/launch`), "已启动");
        render(false);
      };
      a.area_name ? await go() : pickArea(a, go);
    } else if (d.clientCmd) {
      formModal("发送命令", [{ name: "command", label: "命令", placeholder: "/echo hello" }], async (v) => { await POST(`/api/clients/${d.clientCmd}/command`, v); toast(`已发送 ${v.command}`); }, "发送");
    } else if (d.clientAct) {
      if (d.act === "game.logout" && !(await ask("登出到标题画面?", { title: "登出", ok: "登出" }))) return;
      const r = await act(() => POST(`/api/clients/${d.clientAct}/action`, { action: d.act, timeout: d.act === "gear.equipBest" ? 40 : 30 }));
      toast(actMsg(d.act, r), r && r.ok === false); render(false);
    } else if (d.clientKill) {
      const c = (S.cache.clients || []).find((x) => x.key === d.clientKill) || (await GET("/api/clients")).find((x) => x.key === d.clientKill);
      if (c && await ask(`强制关闭 ${c.status?.name || c.accountLabel || "游戏"} (PID ${c.pid})?`, { title: "关游戏", ok: "强制关闭", danger: true })) await act(() => POST(`/api/agents/${c.agentId}/rpc`, { method: "game.kill", params: { pid: c.pid } }), "已关闭");
    } else if (t.id === "clBroadcast") {
      formModal("给全部客户端发命令", [{ name: "command", label: "命令", placeholder: "/echo hello" }], async (v) => { const r = await POST("/api/clients/broadcast", v); const n = Object.values(r).filter((x) => x.ok).length; toast(`成功 ${n} / ${Object.keys(r).length}`); }, "发送");
    } else if (t.id === "tmAdd") {
      if (!S.cache.chars) S.cache.chars = await GET("/api/characters");
      teamForm();
    } else if (d.tmEdit) {
      const tm = (await GET("/api/teams")).find((x) => x.id == d.tmEdit);
      teamForm(tm);
    } else if (d.tmDel) {
      if (await ask("删除这个固定队伍? (不影响游戏里的队伍)", { title: "删除队伍", ok: "删除", danger: true })) { await act(() => DEL(`/api/teams/${d.tmDel}`)); render(); }
    } else if (d.tmForm) {
      t.disabled = true;
      const r = await act(() => POST(`/api/teams/${d.tmForm}/form`));
      if (r) toast(partyMsg(r), !r.invite.ok);
      t.disabled = false;
    } else if (d.tmDisband) {
      const tm = (S.cache.teams || []).find((x) => x.id == d.tmDisband);
      if (await ask(`让队伍「${tm?.name || ""}」的队员全部退队?`, { title: "解散", ok: "解散", danger: true })) await act(() => POST(`/api/teams/${d.tmDisband}/disband`), "已让队员退队");
    } else if (d.charDel) {
      if (await ask("从已知角色列表删除这个角色? 下次上线会重新出现。", { title: "删除角色", ok: "删除", danger: true })) { await act(() => DEL(`/api/characters/${d.charDel}`)); render(); }
    } else if (t.id === "ordNew") {
      orderForm();
    } else if (t.id === "ordShowDone") {
      S.ordersShowDone = t.checked; render(false);
    } else if (d.orderNew) {
      orderForm(+d.orderNew);
    } else if (d.orderParty || d.orderEdit || d.orderState || d.orderDel) {
      const od = await GET("/api/orders");
      const o = od.orders.find((x) => x.id == (d.orderParty || d.orderEdit || d.orderState || d.orderDel));
      if (!o) return;
      if (d.orderParty) {
        const accs = S.cache.accounts || [];
        const boss = accs.find((a) => a.id === o.account_id);
        const alts = accs.filter((a) => a.id !== o.account_id && a.role !== "老板号" && a.clients.length);
        partyModal([boss, ...alts].filter(Boolean), o.duty || o.item_name);
      } else if (d.orderEdit) {
        formModal(`改订单: ${o.item_name}`, [
          { name: "qty", label: "要几个", type: "number", value: o.qty },
          { name: "base_count", label: "起点", type: "number", value: o.base_count, hint: "下单时背包里有几个" },
          { name: "note", label: "备注", value: o.note },
        ], async (v) => { await PATCH(`/api/orders/${o.id}`, { qty: +v.qty, base_count: +v.base_count, note: v.note }); render(false); });
      } else if (d.orderState) {
        await PATCH(`/api/orders/${o.id}`, { state: d.st }); render(false);
      } else if (d.orderDel) {
        if (await ask(`删除订单 ${o.account_label} ${o.item_name} ×${o.qty}? 删了不能恢复。`, { title: "删除订单", ok: "删除", danger: true })) { await DEL(`/api/orders/${o.id}`); render(false); }
      }
    } else if (d.accLootopen) {
      const id = +d.accLootopen; S.lootOpen ||= new Set();
      S.lootOpen.has(id) ? S.lootOpen.delete(id) : S.lootOpen.add(id);
      render(false);
    } else if (d.accRole) {
      const a = acc(d.accRole);
      const next = { "": "老板号", "老板号": "小号", "小号": "" }[a.role || ""];
      await PATCH(`/api/accounts/${a.id}`, { role: next }); toast(`${a.label}: ${next || "去掉标签"}`); render(false);
    } else if (t.id === "tmChars") {
      charsModal();
    } else if (d.accDc) {
      dcModal(acc(d.accDc));
    }
  } catch { /* toast 已显示 */ }
  finally { if (isBtn) { clearInterval(spin); delete t.dataset.busy; t.classList.remove("busy"); } }
});

// 总览统计卡片 / 导航都是普通链接; 这里放全局快捷键
document.addEventListener("keydown", (e) => {
  if (S.askKey) return S.askKey(e);
  const modalOpen = !$("#modal").classList.contains("hidden");
  const tag = e.target.tagName;
  const typing = tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT" || e.target.isContentEditable;
  if (e.key === "Escape") {
    if (modalOpen) { e.preventDefault(); closeModal(); return; }
    if (typing && e.target.value && (e.target.id === "accFilter" || e.target.id === "logFilter")) {
      e.target.value = ""; e.target.dispatchEvent(new Event("input", { bubbles: true })); return;
    }
    if (typing) { e.target.blur(); return; }
    if (S.tab === "accounts" && S.accSel?.size) { S.accSel.clear(); render(false); }
    return;
  }
  if (modalOpen && e.key === "Enter" && !e.isComposing && tag === "INPUT" && $("#modalBody").dataset.form) {
    const ok = $("#fOk", $("#modalBody"));
    if (ok && !ok.disabled) { e.preventDefault(); ok.click(); }
    return;
  }
  if (!modalOpen && !typing && e.key === "/" && !e.ctrlKey && !e.metaKey) {
    const f = $("#accFilter") || $("#logFilter");
    if (f) { e.preventDefault(); f.focus(); f.select(); }
  }
});

function showAgentConfig(r) {
  const cfg = JSON.stringify({ ...r.config }, null, 2);
  modal(`<h2>训练机连接信息</h2><p>把下面内容保存为训练机上 Aetherlink.Agent 目录里的 <span class="mono">agent.json</span>。token 只显示这一次。</p>
    <textarea readonly id="cfgText">${esc(cfg)}</textarea>
    <div class="form-actions"><button class="ghost" id="cfgCopy">复制</button><button onclick="closeModal()">完成</button></div>`, (el) => {
    $("#cfgCopy", el).onclick = () => { navigator.clipboard.writeText(cfg).then(() => toast("已复制")); };
  });
}

// ---------- router ----------
async function render(scrollTop = true) {
  const tab = S.tab;
  const view = $("#view");
  const seq = (S.renderSeq = (S.renderSeq || 0) + 1);
  const lb = setTimeout(() => document.body.classList.add("loading"), 150);
  try {
    const html = await views[tab]();
    if (tab !== S.tab || seq !== S.renderSeq) return;
    const y = window.scrollY;
    // 刷新时保住正在输入的框 (光标位置也不丢)
    const ae = document.activeElement;
    const keep = ae && ae.id && view.contains(ae) ? { id: ae.id, s: ae.selectionStart, e: ae.selectionEnd } : null;
    view.innerHTML = html;
    wrapTables(view);
    if (!scrollTop) window.scrollTo(0, y);
    if (tab === "accounts") bindAccounts(view);
    if (tab === "events") bindEvents(view);
    if (keep) { const el = document.getElementById(keep.id); if (el) { el.focus(); try { el.setSelectionRange(keep.s, keep.e); } catch { /* select */ } } }
  } catch (e) {
    if (e.message !== "未登录" && seq === S.renderSeq) view.innerHTML = `<div class="empty err">读取失败: ${esc(e.message)} <button class="small ghost" onclick="render()">重试</button></div>`;
  } finally {
    clearTimeout(lb);
    if (seq === S.renderSeq) document.body.classList.remove("loading");
  }
}
function setTitle() {
  const n = S.prompts.size;
  document.title = `${n ? `(${n}) ` : ""}${TAB_NAMES[S.tab] || "控制台"} · Aetherlink`;
}
function setTab(tab) {
  if (["clients", "teams", "dctravel"].includes(tab)) tab = "accounts"; // 已并进账号页
  if (!views[tab]) tab = "overview";
  const changed = S.tab !== tab;
  S.tab = tab;
  $$("#tabs a").forEach((a) => a.classList.toggle("active", a.dataset.tab === tab));
  setTitle();
  if (changed) $("#view").classList.add("fade");
  render().then(() => $("#view").classList.remove("fade"));
}
$$("#tabs a").forEach((a) => a.onclick = () => { if (a.dataset.tab === S.tab) render(false); }); // 再点当前页 = 刷新
window.addEventListener("hashchange", () => setTab(location.hash.slice(1)));

async function boot() {
  try { S.me = await GET("/api/me"); } catch { showLogin(); return; }
  $("#login").classList.add("hidden");
  $("#main").classList.remove("hidden");
  try { S.cache.accounts = await GET("/api/accounts"); } catch { /* ignore */ }
  try { (await GET("/api/prompts")).forEach((p) => S.prompts.set(p.promptId, p)); renderPrompts(); } catch { /* ignore */ }
  if (!S.ws) connectWs();
  setTab(location.hash.slice(1) || "overview");
}
window.closeModal = closeModal;
boot();
