import { createClient } from "https://cdn.jsdelivr.net/npm/@supabase/supabase-js@2.49.4/+esm";

const SUPABASE_URL = "https://rscpmfypbwcjvzxylivi.supabase.co";
const SUPABASE_KEY = "sb_publishable_fYPJy3uB_VbO3sUncBnuLA_q2nm7J7W";
const DOWNLOAD_URL = "https://ravex-xi.vercel.app/";

const supabase = createClient(SUPABASE_URL, SUPABASE_KEY);

const THEMES = {
  emerald: { accent: "#32cd32", soft: "rgba(50,205,50,0.14)" },
  blue: { accent: "#3b82f6", soft: "rgba(59,130,246,0.16)" },
  crimson: { accent: "#ef4444", soft: "rgba(239,68,68,0.16)" },
  violet: { accent: "#a855f7", soft: "rgba(168,85,247,0.16)" },
  amber: { accent: "#f59e0b", soft: "rgba(245,158,11,0.16)" }
};

let currentUser = null;
let allCodes = [];
let allLogs = [];
let bannedIps = [];
let whitelistedIps = [];
let appConfig = {};
let lastBatchCodes = [];
let selectedIds = new Set();
let autoRefreshTimer = null;

// Helpers
const $ = (id) => document.getElementById(id);

function escapeHtml(v) {
  return String(v ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function toast(msg, isError = false) {
  const el = document.createElement("div");
  el.className = `toast${isError ? " error" : ""}`;
  el.textContent = msg;
  $("toast-container").appendChild(el);
  setTimeout(() => el.remove(), 3400);
}

function confirmModal(title, message, okLabel = "Confirm") {
  return new Promise((resolve) => {
    $("confirm-title").textContent = title;
    $("confirm-message").textContent = message;
    $("confirm-ok").textContent = okLabel;
    $("confirm-modal").classList.remove("hidden");

    const finish = (val) => {
      $("confirm-modal").classList.add("hidden");
      $("confirm-ok").onclick = null;
      $("confirm-cancel").onclick = null;
      resolve(val);
    };
    $("confirm-ok").onclick = () => finish(true);
    $("confirm-cancel").onclick = () => finish(false);
  });
}

function generateAccessCode() {
  const chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
  const block = () => {
    const bytes = new Uint8Array(4);
    crypto.getRandomValues(bytes);
    return Array.from(bytes, (b) => chars[b % chars.length]).join("");
  };
  return `RVX-${block()}-${block()}-${block()}`;
}

function expiryToIso(val) {
  const map = { "1h": 3600, "6h": 21600, "12h": 43200, "1d": 86400, "7d": 604800, "30d": 2592000, "90d": 7776000 };
  if (!val || val === "never" || !map[val]) return null;
  return new Date(Date.now() + map[val] * 1000).toISOString();
}

function formatDate(iso) {
  if (!iso) return "—";
  return new Date(iso).toLocaleString(undefined, { dateStyle: "short", timeStyle: "short" });
}

function formatCountdown(iso) {
  if (!iso) return "Never expires";
  const diff = new Date(iso).getTime() - Date.now();
  if (diff <= 0) return "Expired";
  const mins = Math.floor(diff / 60000);
  if (mins < 60) return `${mins}m left`;
  const hrs = Math.floor(mins / 60);
  if (hrs < 48) return `${hrs}h left`;
  return `${Math.floor(hrs / 24)}d left`;
}

function isOnline(row) {
  if (!row.last_seen_at || !row.is_active) return false;
  return Date.now() - new Date(row.last_seen_at).getTime() <= 2 * 60 * 1000;
}

function getCodeStatus(row) {
  if (!row.is_active) return { key: "revoked", label: "Revoked", cls: "badge-red" };
  if (row.expires_at && new Date(row.expires_at) < new Date()) return { key: "expired", label: "Expired", cls: "badge-amber" };
  if (isOnline(row)) return { key: "online", label: "Online", cls: "badge-green", dot: true };
  if (row.bound_device_id) return { key: "bound", label: "Bound", cls: "badge-blue" };
  return { key: "unbound", label: "Unbound", cls: "badge-gray" };
}

function isIpBanned(ip) {
  if (!ip) return false;
  return bannedIps.some((b) => b.ip_address === ip && (!b.expires_at || new Date(b.expires_at) > new Date()));
}

function applyTheme(name) {
  const t = THEMES[name] || THEMES.emerald;
  document.documentElement.style.setProperty("--accent", t.accent);
  document.documentElement.style.setProperty("--accent-soft", t.soft);
  localStorage.setItem("ravex_admin_theme", name);
}

// Views & Navigation
function showView(viewId) {
  ["auth-view", "unauthorized-view", "dashboard-view"].forEach((id) => $(id).classList.add("hidden"));
  $(viewId).classList.remove("hidden");
}

function switchSection(name) {
  const titles = {
    overview: "Overview",
    codes: "Access Codes",
    online: "Online Now",
    ips: "IP Security (Ban / Unban)",
    logs: "Security Logs",
    settings: "Settings"
  };
  document.querySelectorAll(".nav-item").forEach((b) => b.classList.toggle("active", b.dataset.section === name));
  document.querySelectorAll(".page-section").forEach((s) => s.classList.add("hidden"));
  $(`section-${name}`).classList.remove("hidden");
  $("page-title").textContent = titles[name] || "Overview";
}

document.querySelectorAll(".nav-item").forEach((btn) => btn.addEventListener("click", () => switchSection(btn.dataset.section)));
document.querySelectorAll("[data-goto]").forEach((btn) => btn.addEventListener("click", () => switchSection(btn.dataset.goto)));
document.querySelectorAll("#theme-picker button").forEach((btn) => btn.addEventListener("click", () => {
  applyTheme(btn.dataset.theme);
  toast(`Theme switched to ${btn.dataset.theme}`);
}));

// Keyboard shortcuts
document.addEventListener("keydown", (e) => {
  if (e.target.tagName === "INPUT" || e.target.tagName === "SELECT" || e.target.tagName === "TEXTAREA") return;
  if (e.key === "/") { e.preventDefault(); switchSection("codes"); $("search-input").focus(); }
  if (e.key === "r" || e.key === "R") { loadAllData(); toast("Refreshed"); }
});

// Auth
$("auth-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  $("auth-error").textContent = "";
  $("auth-submit").disabled = true;
  try {
    const { error } = await supabase.auth.signInWithPassword({
      email: $("auth-email").value.trim(),
      password: $("auth-password").value
    });
    if (error) throw error;
    await checkSession();
  } catch (err) {
    $("auth-error").textContent = err.message || "Sign in failed.";
  } finally {
    $("auth-submit").disabled = false;
  }
});

async function signOut() {
  clearInterval(autoRefreshTimer);
  await supabase.auth.signOut();
  currentUser = null;
  showView("auth-view");
}
$("logout-btn").addEventListener("click", signOut);
$("unauth-logout").addEventListener("click", signOut);
$("retry-admin-check").addEventListener("click", checkSession);
$("refresh-btn").addEventListener("click", () => { loadAllData(); toast("Data refreshed"); });

$("auto-refresh-toggle").addEventListener("change", setupAutoRefresh);
function setupAutoRefresh() {
  clearInterval(autoRefreshTimer);
  if ($("auto-refresh-toggle").checked && currentUser) {
    autoRefreshTimer = setInterval(loadAllData, 20000);
  }
}

async function checkSession() {
  const { data: { session } } = await supabase.auth.getSession();
  if (!session?.user) return showView("auth-view");
  currentUser = session.user;
  const { data: isAdmin, error } = await supabase.rpc("is_admin");
  if (error || !isAdmin) {
    $("unauth-email").textContent = currentUser.email;
    return showView("unauthorized-view");
  }
  $("admin-email-badge").textContent = currentUser.email;
  showView("dashboard-view");
  await loadAllData();
  setupAutoRefresh();
}

// Data Loading
async function loadAllData() {
  const [cRes, lRes, bRes, wRes, cfgRes] = await Promise.all([
    supabase.from("access_codes").select("*").order("created_at", { ascending: false }),
    supabase.from("activation_logs").select("*").order("created_at", { ascending: false }).limit(150),
    supabase.from("banned_ips").select("*").order("created_at", { ascending: false }),
    supabase.from("whitelisted_ips").select("*").order("created_at", { ascending: false }),
    supabase.from("app_config").select("*").eq("id", 1).maybeSingle()
  ]);

  if (cRes.error) return toast(cRes.error.message, true);
  allCodes = cRes.data || [];
  allLogs = lRes.data || [];
  bannedIps = bRes.data || [];
  whitelistedIps = wRes.data || [];
  appConfig = cfgRes.data || {};

  renderStatsAndBadges();
  renderOverviewChart();
  renderOverviewLogs();
  renderCodes();
  renderOnline();
  renderIpSecurity();
  renderLogs();
  renderConfig();
}

function renderStatsAndBadges() {
  const onlineCount = allCodes.filter(isOnline).length;
  const activeBanCount = bannedIps.filter((b) => !b.expires_at || new Date(b.expires_at) > new Date()).length;
  const blockedCount = allLogs.filter((l) => l.event_type.startsWith("rejected_")).length;

  $("stat-total").textContent = allCodes.length;
  $("stat-active").textContent = allCodes.filter((c) => c.is_active).length;
  $("stat-online").textContent = onlineCount;
  $("stat-bound").textContent = allCodes.filter((c) => Boolean(c.bound_device_id)).length;
  $("stat-bans").textContent = activeBanCount;
  $("stat-blocked").textContent = blockedCount;

  $("nav-count-codes").textContent = allCodes.length;
  $("nav-count-online").textContent = onlineCount;
  $("nav-count-bans").textContent = activeBanCount;

  $("maintenance-indicator").classList.toggle("hidden", !appConfig.maintenance_mode);
}

function renderOverviewChart() {
  const days = [];
  for (let i = 6; i >= 0; i--) {
    const d = new Date();
    d.setHours(0, 0, 0, 0);
    d.setDate(d.getDate() - i);
    days.push({ key: d.toISOString().slice(0, 10), label: d.toLocaleDateString(undefined, { weekday: "short" }), ok: 0, bad: 0 });
  }
  const map = Object.fromEntries(days.map((d) => [d.key, d]));
  allLogs.forEach((l) => {
    const k = (l.created_at || "").slice(0, 10);
    if (!map[k]) return;
    if (l.event_type === "activated" || l.event_type === "verified") map[k].ok++;
    if (l.event_type.startsWith("rejected_")) map[k].bad++;
  });
  const maxVal = Math.max(1, ...days.flatMap((d) => [d.ok, d.bad]));
  $("activity-chart").innerHTML = days.map((d) => `
    <div class="chart-col" title="${d.ok} ok, ${d.bad} blocked">
      <div class="bar-pair">
        <div class="bar ok" style="height:${Math.round((d.ok / maxVal) * 76)}px"></div>
        <div class="bar bad" style="height:${Math.round((d.bad / maxVal) * 76)}px"></div>
      </div>
      <span class="chart-day">${d.label}</span>
    </div>
  `).join("");
}

function renderOverviewLogs() {
  const rows = allLogs.slice(0, 8);
  $("overview-logs-tbody").innerHTML = rows.length === 0
    ? `<tr><td colspan="5" class="empty-cell">No activity yet.</td></tr>`
    : rows.map((l) => `
      <tr>
        <td class="mono-sub">${formatDate(l.created_at)}</td>
        <td><span class="badge ${l.event_type.startsWith("rejected_") ? "badge-red" : "badge-green"}">${escapeHtml(l.event_type)}</span></td>
        <td><code>${escapeHtml(l.code)}</code></td>
        <td class="mono-sub">${escapeHtml(l.ip_address || "—")}</td>
        <td>${l.ip_address ? ipActionButton(l.ip_address) : "—"}</td>
      </tr>
    `).join("");
}

function ipActionButton(ip) {
  if (isIpBanned(ip)) {
    return `<button class="btn btn-primary btn-sm" data-ip-action="unban" data-ip="${escapeHtml(ip)}">Unban</button>`;
  }
  return `<button class="btn btn-danger btn-sm" data-ip-action="ban" data-ip="${escapeHtml(ip)}">Ban IP</button>`;
}

// Render Access Codes
function renderCodes() {
  const q = $("search-input").value.trim().toLowerCase();
  const st = $("status-filter").value;
  const tg = $("tag-filter").value;

  const filtered = allCodes.filter((r) => {
    const s = getCodeStatus(r);
    if (st !== "all" && s.key !== st) return false;
    if (tg !== "all" && r.tag !== tg) return false;
    if (!q) return true;
    return [r.code, r.label, r.tag, r.bound_device_name, r.bound_device_id, r.bound_ip, r.last_ip].join(" ").toLowerCase().includes(q);
  });

  if (filtered.length === 0) {
    $("codes-tbody").innerHTML = `<tr><td colspan="8" class="empty-cell">No matching access codes.</td></tr>`;
    updateBulkBar();
    return;
  }

  $("codes-tbody").innerHTML = filtered.map((r) => {
    const s = getCodeStatus(r);
    const ip = r.last_ip || r.bound_ip || "";
    return `
      <tr>
        <td><input type="checkbox" class="code-check" data-id="${r.id}" ${selectedIds.has(r.id) ? "checked" : ""} /></td>
        <td>
          <code>${escapeHtml(r.code)}</code>
          ${r.tag ? `<div><span class="badge badge-gray" style="margin-top:3px;">${escapeHtml(r.tag)}</span></div>` : ""}
        </td>
        <td>
          <div>${escapeHtml(r.label || "—")}</div>
          <div class="mono-sub">${formatCountdown(r.expires_at)}</div>
        </td>
        <td><span class="badge ${s.cls}">${s.dot ? `<span class="pulse-dot"></span>` : ""}${s.label}</span></td>
        <td>${r.bound_device_id ? `<div>${escapeHtml(r.bound_device_name || "Device")}</div><div class="mono-sub">${escapeHtml(r.bound_device_id.slice(0, 12))}…</div>` : `<span class="muted">Unbound</span>`}</td>
        <td>
          <div class="mono-sub">${escapeHtml(ip || "—")}</div>
          ${ip ? `<div style="margin-top:3px;">${ipActionButton(ip)}</div>` : ""}
        </td>
        <td>
          <button class="btn btn-sm ${r.lock_ip ? "btn-amber" : "btn-secondary"}" data-action="toggle-ip" data-id="${r.id}" data-val="${r.lock_ip}">
            ${r.lock_ip ? "Locked" : "Off"}
          </button>
        </td>
        <td>
          <div class="row-actions">
            <button class="btn btn-secondary btn-sm" data-action="copy" data-code="${escapeHtml(r.code)}">Copy</button>
            <button class="btn btn-secondary btn-sm" data-action="share" data-code="${escapeHtml(r.code)}" data-exp="${escapeHtml(formatCountdown(r.expires_at))}">Share</button>
            <button class="btn btn-secondary btn-sm" data-action="extend" data-id="${r.id}" data-exp="${escapeHtml(r.expires_at || "")}">+7d</button>
            ${r.bound_device_id ? `<button class="btn btn-secondary btn-sm" data-action="reset" data-id="${r.id}">Reset</button>` : ""}
            <button class="btn btn-sm ${r.is_active ? "btn-danger" : "btn-primary"}" data-action="toggle-active" data-id="${r.id}" data-code="${escapeHtml(r.code)}" data-val="${r.is_active}">${r.is_active ? "Revoke" : "Restore"}</button>
            <button class="btn btn-danger btn-sm" data-action="delete" data-id="${r.id}" data-code="${escapeHtml(r.code)}">Del</button>
          </div>
        </td>
      </tr>`;
  }).join("");
  updateBulkBar();
}

function updateBulkBar() {
  $("bulk-count").textContent = selectedIds.size;
  $("bulk-bar").classList.toggle("hidden", selectedIds.size === 0);
}

$("search-input").addEventListener("input", renderCodes);
$("status-filter").addEventListener("change", renderCodes);
$("tag-filter").addEventListener("change", renderCodes);

$("select-all-codes").addEventListener("change", (e) => {
  document.querySelectorAll(".code-check").forEach((cb) => {
    cb.checked = e.target.checked;
    if (e.target.checked) selectedIds.add(cb.dataset.id);
    else selectedIds.delete(cb.dataset.id);
  });
  updateBulkBar();
});

$("codes-tbody").addEventListener("change", (e) => {
  if (!e.target.classList.contains("code-check")) return;
  if (e.target.checked) selectedIds.add(e.target.dataset.id);
  else selectedIds.delete(e.target.dataset.id);
  updateBulkBar();
});

// Bulk Actions
async function runBulk(label, fn) {
  const ids = Array.from(selectedIds);
  if (!ids.length) return;
  if (!(await confirmModal(`Bulk ${label}`, `Apply "${label}" to ${ids.length} selected access code(s)?`, label))) return;
  await fn(ids);
  selectedIds.clear();
  $("select-all-codes").checked = false;
  await loadAllData();
}

$("bulk-revoke").addEventListener("click", () => runBulk("Revoke", async (ids) => {
  const { error } = await supabase.from("access_codes").update({ is_active: false }).in("id", ids);
  if (error) toast(error.message, true); else toast(`Revoked ${ids.length} code(s)`);
}));
$("bulk-restore").addEventListener("click", () => runBulk("Restore", async (ids) => {
  const { error } = await supabase.from("access_codes").update({ is_active: true }).in("id", ids);
  if (error) toast(error.message, true); else toast(`Restored ${ids.length} code(s)`);
}));
$("bulk-reset").addEventListener("click", () => runBulk("Reset Binding", async (ids) => {
  for (const id of ids) await supabase.rpc("reset_access_code_binding", { p_code_id: id });
  toast(`Reset ${ids.length} binding(s)`);
}));
$("bulk-delete").addEventListener("click", () => runBulk("Delete", async (ids) => {
  const { error } = await supabase.from("access_codes").delete().in("id", ids);
  if (error) toast(error.message, true); else toast(`Deleted ${ids.length} code(s)`);
}));

// Generate Single or Batch Codes
$("create-code-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const label = $("code-label").value.trim();
  const custom = $("code-custom").value.trim().toUpperCase();
  const tag = $("code-tag").value;
  const expiresAt = expiryToIso($("code-expiry").value);
  const qty = parseInt($("code-batch").value, 10) || 1;
  const lockIp = $("code-lock-ip").checked;

  const rows = [];
  for (let i = 0; i < qty; i++) {
    rows.push({
      code: qty === 1 && custom ? custom : generateAccessCode(),
      label: qty > 1 ? `${label} #${i + 1}` : label,
      tag,
      lock_ip: lockIp,
      expires_at: expiresAt,
      created_by: currentUser.id
    });
  }

  const { error } = await supabase.from("access_codes").insert(rows);
  if (error) return toast(`Error: ${error.message}`, true);

  lastBatchCodes = rows.map((r) => r.code);
  $("code-label").value = "";
  $("code-custom").value = "";
  $("generated-summary").textContent = qty === 1 ? "Created:" : `Created ${qty} codes:`;
  $("last-generated-code").textContent = qty === 1 ? lastBatchCodes[0] : `${lastBatchCodes[0]} … (${qty} total)`;
  $("last-generated-banner").classList.remove("hidden");
  $("download-batch-btn").classList.toggle("hidden", qty === 1);
  toast(`Generated ${qty} access code(s)`);
  await loadAllData();
});

$("copy-generated-btn").addEventListener("click", async () => {
  await navigator.clipboard.writeText(lastBatchCodes.join("\n"));
  toast(`Copied ${lastBatchCodes.length} code(s)`);
});
$("download-batch-btn").addEventListener("click", () => {
  const blob = new Blob([lastBatchCodes.join("\n")], { type: "text/plain" });
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = `ravex-codes-${Date.now()}.txt`;
  a.click();
});

// Online Now
function renderOnline() {
  const online = allCodes.filter(isOnline);
  $("online-tbody").innerHTML = online.length === 0
    ? `<tr><td colspan="7" class="empty-cell">No devices currently online.</td></tr>`
    : online.map((r) => `
      <tr>
        <td><span class="badge badge-green"><span class="pulse-dot"></span>Online</span></td>
        <td>${escapeHtml(r.label || "—")}</td>
        <td><code>${escapeHtml(r.code)}</code></td>
        <td>${escapeHtml(r.bound_device_name || "Device")}</td>
        <td class="mono-sub">${escapeHtml(r.last_ip || r.bound_ip || "—")}</td>
        <td class="mono-sub">${formatDate(r.last_seen_at)}</td>
        <td><div class="row-actions">
          ${r.last_ip || r.bound_ip ? ipActionButton(r.last_ip || r.bound_ip) : ""}
          <button class="btn btn-danger btn-sm" data-action="toggle-active" data-id="${r.id}" data-code="${escapeHtml(r.code)}" data-val="true">Revoke</button>
        </div></td>
      </tr>`).join("");
}

// IP Security (Ban / Unban / Whitelist)
function renderIpSecurity() {
  $("banned-tbody").innerHTML = bannedIps.length === 0
    ? `<tr><td colspan="6" class="empty-cell">No banned IPs right now.</td></tr>`
    : bannedIps.map((b) => `
      <tr>
        <td><code>${escapeHtml(b.ip_address)}</code></td>
        <td><span class="badge ${b.is_auto ? "badge-amber" : "badge-red"}">${b.is_auto ? "Auto-Ban" : "Manual"}</span></td>
        <td>${escapeHtml(b.reason || "—")}</td>
        <td class="mono-sub">${b.expires_at ? formatCountdown(b.expires_at) : "Permanent"}</td>
        <td class="mono-sub">${escapeHtml(b.banned_by_email || "Admin")}</td>
        <td><button class="btn btn-primary btn-sm" data-ip-action="unban" data-ip="${escapeHtml(b.ip_address)}">Unban</button></td>
      </tr>`).join("");

  $("whitelist-tbody").innerHTML = whitelistedIps.length === 0
    ? `<tr><td colspan="3" class="empty-cell">No protected IPs yet.</td></tr>`
    : whitelistedIps.map((w) => `
      <tr>
        <td><code>${escapeHtml(w.ip_address)}</code></td>
        <td>${escapeHtml(w.label)}</td>
        <td><button class="btn btn-danger btn-sm" data-wl-remove="${w.id}">Remove</button></td>
      </tr>`).join("");
}

async function banIp(ip, reason = "Banned by admin", duration = "perm") {
  if (!ip) return;
  if (whitelistedIps.some((w) => w.ip_address === ip)) {
    return toast(`${ip} is Protected/Whitelisted and cannot be banned.`, true);
  }
  const expiresAt = duration === "perm" ? null : expiryToIso(duration);
  const { error } = await supabase.from("banned_ips").upsert({
    ip_address: ip,
    reason,
    is_auto: false,
    banned_by: currentUser.id,
    banned_by_email: currentUser.email,
    expires_at: expiresAt
  }, { onConflict: "ip_address" });
  if (error) return toast(error.message, true);
  toast(`Banned IP ${ip}`);
  await loadAllData();
}

async function unbanIp(ip) {
  const { error } = await supabase.from("banned_ips").delete().eq("ip_address", ip);
  if (error) return toast(error.message, true);
  toast(`Unbanned IP ${ip}`);
  await loadAllData();
}

$("ban-ip-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  await banIp($("ban-ip-input").value.trim(), $("ban-reason-input").value.trim(), $("ban-duration-select").value);
  $("ban-ip-input").value = "";
  $("ban-reason-input").value = "";
});

$("whitelist-ip-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const ip = $("wl-ip-input").value.trim();
  const label = $("wl-label-input").value.trim() || "Protected";
  const { error } = await supabase.from("whitelisted_ips").upsert({ ip_address: ip, label, added_by: currentUser.id }, { onConflict: "ip_address" });
  if (error) return toast(error.message, true);
  $("wl-ip-input").value = "";
  $("wl-label-input").value = "";
  toast(`Protected IP ${ip}`);
  await loadAllData();
});

$("whitelist-tbody").addEventListener("click", async (e) => {
  const btn = e.target.closest("button[data-wl-remove]");
  if (!btn) return;
  await supabase.from("whitelisted_ips").delete().eq("id", btn.dataset.wlRemove);
  toast("Removed protected IP");
  await loadAllData();
});

// Logs
function renderLogs() {
  const filter = $("log-event-filter").value;
  const rows = filter === "all" ? allLogs : allLogs.filter((l) => l.event_type === filter);
  $("logs-tbody").innerHTML = rows.length === 0
    ? `<tr><td colspan="7" class="empty-cell">No matching logs.</td></tr>`
    : rows.map((l) => `
      <tr>
        <td class="mono-sub">${formatDate(l.created_at)}</td>
        <td><span class="badge ${l.event_type.startsWith("rejected_") ? "badge-red" : l.event_type.startsWith("admin_") ? "badge-amber" : "badge-green"}">${escapeHtml(l.event_type)}</span></td>
        <td><code>${escapeHtml(l.code)}</code></td>
        <td>${l.device_name ? escapeHtml(l.device_name) : "—"}</td>
        <td class="mono-sub">${escapeHtml(l.ip_address || "—")}</td>
        <td class="muted">${escapeHtml(l.details || "")}</td>
        <td>${l.ip_address ? ipActionButton(l.ip_address) : "—"}</td>
      </tr>`).join("");
}

$("log-event-filter").addEventListener("change", renderLogs);

$("export-logs-btn").addEventListener("click", () => {
  const csv = ["Time,Event,Code,Device,IP,Details"]
    .concat(allLogs.map((l) => [l.created_at, l.event_type, l.code, l.device_name || "", l.ip_address || "", (l.details || "").replaceAll('"', '""')].map((x) => `"${x}"`).join(",")))
    .join("\n");
  const a = document.createElement("a");
  a.href = URL.createObjectURL(new Blob([csv], { type: "text/csv" }));
  a.download = `ravex-logs-${Date.now()}.csv`;
  a.click();
});

// Global Config
function renderConfig() {
  $("cfg-maintenance").checked = Boolean(appConfig.maintenance_mode);
  $("cfg-maintenance-msg").value = appConfig.maintenance_message || "";
  $("cfg-announcement").value = appConfig.announcement || "";
  $("cfg-autoban").checked = appConfig.auto_ban_enabled !== false;
  $("cfg-threshold").value = appConfig.auto_ban_threshold || 5;
}

$("config-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const { error } = await supabase.from("app_config").upsert({
    id: 1,
    maintenance_mode: $("cfg-maintenance").checked,
    maintenance_message: $("cfg-maintenance-msg").value.trim(),
    announcement: $("cfg-announcement").value.trim(),
    auto_ban_enabled: $("cfg-autoban").checked,
    auto_ban_threshold: Math.max(3, parseInt($("cfg-threshold").value, 10) || 5),
    updated_at: new Date().toISOString()
  });
  if (error) return toast(error.message, true);
  toast("Global settings saved!");
  await loadAllData();
});

// Delegated Action Click Handler
document.addEventListener("click", async (e) => {
  const ipBtn = e.target.closest("button[data-ip-action]");
  if (ipBtn) {
    const ip = ipBtn.dataset.ip;
    if (ipBtn.dataset.ipAction === "ban") {
      if (await confirmModal("Ban IP Address", `Ban ${ip} across all access codes?`, "Ban IP")) {
        await banIp(ip, "Banned from Admin Panel", "perm");
      }
    } else {
      await unbanIp(ip);
    }
    return;
  }

  const btn = e.target.closest("button[data-action]");
  if (!btn) return;
  const act = btn.dataset.action;

  if (act === "copy") {
    await navigator.clipboard.writeText(btn.dataset.code);
    toast(`Copied ${btn.dataset.code}`);
  } else if (act === "share") {
    const msg = `🚀 Your RAVEX Access Code\nCode: ${btn.dataset.code}\nExpiry: ${btn.dataset.exp}\nDownload: ${DOWNLOAD_URL}`;
    await navigator.clipboard.writeText(msg);
    toast("Share invite copied!");
  } else if (act === "extend") {
    const base = btn.dataset.exp && new Date(btn.dataset.exp) > new Date() ? new Date(btn.dataset.exp).getTime() : Date.now();
    const newExp = new Date(base + 7 * 86400 * 1000).toISOString();
    const { error } = await supabase.from("access_codes").update({ expires_at: newExp }).eq("id", btn.dataset.id);
    if (error) return toast(error.message, true);
    toast("Extended expiry by +7 days");
    await loadAllData();
  } else if (act === "toggle-ip") {
    const next = btn.dataset.val !== "true";
    await supabase.from("access_codes").update({ lock_ip: next }).eq("id", btn.dataset.id);
    toast(`IP Lock ${next ? "ON" : "OFF"}`);
    await loadAllData();
  } else if (act === "reset") {
    if (!(await confirmModal("Reset Binding", "Clear device & IP binding so a new device can activate?", "Reset"))) return;
    await supabase.rpc("reset_access_code_binding", { p_code_id: btn.dataset.id });
    toast("Device & IP binding reset");
    await loadAllData();
  } else if (act === "toggle-active") {
    const next = btn.dataset.val !== "true";
    await supabase.from("access_codes").update({ is_active: next }).eq("id", btn.dataset.id);
    await supabase.from("activation_logs").insert({
      access_code_id: btn.dataset.id, code: btn.dataset.code,
      event_type: next ? "admin_restored" : "admin_revoked",
      details: `${currentUser.email} ${next ? "restored" : "revoked"} access code`
    });
    toast(next ? "Restored code" : "Revoked code");
    await loadAllData();
  } else if (act === "delete") {
    if (!(await confirmModal("Delete Code", `Permanently delete ${btn.dataset.code}?`, "Delete"))) return;
    await supabase.from("access_codes").delete().eq("id", btn.dataset.id);
    toast(`Deleted ${btn.dataset.code}`);
    await loadAllData();
  }
});

// Boot
applyTheme(localStorage.getItem("ravex_admin_theme") || "emerald");
checkSession();
