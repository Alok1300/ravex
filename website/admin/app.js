import { createClient } from "https://cdn.jsdelivr.net/npm/@supabase/supabase-js@2.49.4/+esm";

const SUPABASE_URL = "https://rscpmfypbwcjvzxylivi.supabase.co";
const SUPABASE_KEY = "sb_publishable_fYPJy3uB_VbO3sUncBnuLA_q2nm7J7W";

const supabase = createClient(SUPABASE_URL, SUPABASE_KEY);

// State
let currentUser = null;
let allCodes = [];
let allLogs = [];

// Elements
const authView = document.getElementById("auth-view");
const unauthView = document.getElementById("unauthorized-view");
const dashboardView = document.getElementById("dashboard-view");
const authForm = document.getElementById("auth-form");
const authEmail = document.getElementById("auth-email");
const authPassword = document.getElementById("auth-password");
const authError = document.getElementById("auth-error");
const authSubmit = document.getElementById("auth-submit");

const codesTbody = document.getElementById("codes-tbody");
const logsTbody = document.getElementById("logs-tbody");
const searchInput = document.getElementById("search-input");
const statusFilter = document.getElementById("status-filter");

function toast(message, isError = false) {
  const el = document.createElement("div");
  el.className = `toast${isError ? " error" : ""}`;
  el.textContent = message;
  document.getElementById("toast-container").appendChild(el);
  setTimeout(() => el.remove(), 3500);
}

function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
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

function formatDate(iso) {
  if (!iso) return "—";
  const d = new Date(iso);
  return d.toLocaleString(undefined, { dateStyle: "short", timeStyle: "short" });
}

function showView(view) {
  authView.classList.add("hidden");
  unauthView.classList.add("hidden");
  dashboardView.classList.add("hidden");
  view.classList.remove("hidden");
}

function getCodeStatus(row) {
  if (!row.is_active) return { key: "revoked", label: "Revoked", cls: "badge-red" };
  if (row.expires_at && new Date(row.expires_at) < new Date()) return { key: "expired", label: "Expired", cls: "badge-amber" };
  if (row.bound_device_id) return { key: "bound", label: "Bound", cls: "badge-blue" };
  return { key: "unbound", label: "Unbound", cls: "badge-green" };
}

function eventBadge(eventType) {
  if (eventType === "activated" || eventType === "verified") return `<span class="badge badge-green">${escapeHtml(eventType)}</span>`;
  if (eventType.startsWith("rejected_")) return `<span class="badge badge-red">${escapeHtml(eventType)}</span>`;
  if (eventType.startsWith("admin_")) return `<span class="badge badge-amber">${escapeHtml(eventType)}</span>`;
  return `<span class="badge badge-gray">${escapeHtml(eventType)}</span>`;
}

// Sign in only (public admin signup removed)
authForm.addEventListener("submit", async (e) => {
  e.preventDefault();
  authError.textContent = "";
  authSubmit.disabled = true;

  const email = authEmail.value.trim();
  const password = authPassword.value;

  try {
    const { error } = await supabase.auth.signInWithPassword({ email, password });
    if (error) throw error;
    await checkSessionAndRoute();
  } catch (err) {
    authError.textContent = err.message || "Authentication failed.";
  } finally {
    authSubmit.disabled = false;
  }
});

document.getElementById("logout-btn").addEventListener("click", signOut);
document.getElementById("unauth-logout").addEventListener("click", signOut);
document.getElementById("retry-admin-check").addEventListener("click", checkSessionAndRoute);
document.getElementById("refresh-btn").addEventListener("click", loadDashboardData);

async function signOut() {
  await supabase.auth.signOut();
  currentUser = null;
  showView(authView);
}

async function checkSessionAndRoute() {
  const { data: { session } } = await supabase.auth.getSession();
  if (!session?.user) {
    showView(authView);
    return;
  }

  currentUser = session.user;
  const { data: isAdmin, error } = await supabase.rpc("is_admin");
  if (error || !isAdmin) {
    document.getElementById("unauth-email").textContent = currentUser.email;
    document.getElementById("unauth-sql").textContent =
      `insert into public.admin_users (user_id, email) values ('${currentUser.id}', '${currentUser.email}');`;
    showView(unauthView);
    return;
  }

  document.getElementById("admin-email-badge").textContent = currentUser.email;
  showView(dashboardView);
  await loadDashboardData();
}

async function loadDashboardData() {
  const [codesRes, logsRes] = await Promise.all([
    supabase.from("access_codes").select("*").order("created_at", { ascending: false }),
    supabase.from("activation_logs").select("*").order("created_at", { ascending: false }).limit(50)
  ]);

  if (codesRes.error) {
    toast(`Failed to load codes: ${codesRes.error.message}`, true);
    return;
  }
  if (logsRes.error) {
    toast(`Failed to load logs: ${logsRes.error.message}`, true);
    return;
  }

  allCodes = codesRes.data || [];
  allLogs = logsRes.data || [];

  renderStats();
  renderCodes();
  renderLogs();
}

function renderStats() {
  document.getElementById("stat-total").textContent = allCodes.length;
  document.getElementById("stat-active").textContent = allCodes.filter((c) => c.is_active).length;
  document.getElementById("stat-bound").textContent = allCodes.filter((c) => Boolean(c.bound_device_id)).length;
  document.getElementById("stat-revoked").textContent = allCodes.filter((c) => !c.is_active).length;
  document.getElementById("stat-blocked").textContent = allLogs.filter((l) => l.event_type.startsWith("rejected_")).length;
}

function renderCodes() {
  const query = searchInput.value.trim().toLowerCase();
  const filter = statusFilter.value;

  const filtered = allCodes.filter((row) => {
    const status = getCodeStatus(row);
    if (filter !== "all" && status.key !== filter) return false;
    if (!query) return true;
    const hay = [
      row.code,
      row.label,
      row.bound_device_name,
      row.bound_device_id,
      row.bound_ip,
      row.last_ip
    ].join(" ").toLowerCase();
    return hay.includes(query);
  });

  if (filtered.length === 0) {
    codesTbody.innerHTML = `<tr><td colspan="8" class="empty-cell">No matching access codes found.</td></tr>`;
    return;
  }

  codesTbody.innerHTML = filtered.map((row) => {
    const status = getCodeStatus(row);
    const deviceHtml = row.bound_device_id
      ? `<div>${escapeHtml(row.bound_device_name || "Authorized Device")}</div><div class="mono-sub">${escapeHtml(row.bound_device_id.slice(0, 14))}…</div>`
      : `<span class="muted">Not bound yet</span>`;
    const ipHtml = row.bound_ip || row.last_ip
      ? `<div>${escapeHtml(row.bound_ip || "—")}</div>${row.last_ip && row.last_ip !== row.bound_ip ? `<div class="mono-sub">Last: ${escapeHtml(row.last_ip)}</div>` : ""}`
      : `<span class="muted">—</span>`;

    return `
      <tr>
        <td><code>${escapeHtml(row.code)}</code></td>
        <td>
          <div>${escapeHtml(row.label || "—")}</div>
          ${row.expires_at ? `<div class="mono-sub">Exp: ${formatDate(row.expires_at)}</div>` : ""}
        </td>
        <td><span class="badge ${status.cls}">${status.label}</span></td>
        <td>${deviceHtml}</td>
        <td>${ipHtml}</td>
        <td>
          <button class="btn btn-sm ${row.lock_ip ? "btn-amber" : "btn-secondary"}" data-action="toggle-ip" data-id="${row.id}" data-val="${row.lock_ip}">
            ${row.lock_ip ? "Locked" : "Off"}
          </button>
        </td>
        <td>
          <div>${formatDate(row.last_seen_at)}</div>
          <div class="mono-sub">Checks: ${row.activation_count || 0}</div>
        </td>
        <td>
          <div class="row-actions">
            <button class="btn btn-secondary btn-sm" data-action="copy" data-code="${escapeHtml(row.code)}">Copy</button>
            ${row.bound_device_id ? `<button class="btn btn-secondary btn-sm" data-action="reset" data-id="${row.id}">Reset</button>` : ""}
            <button class="btn btn-sm ${row.is_active ? "btn-danger" : "btn-primary"}" data-action="toggle-active" data-id="${row.id}" data-code="${escapeHtml(row.code)}" data-val="${row.is_active}">
              ${row.is_active ? "Revoke" : "Restore"}
            </button>
            <button class="btn btn-danger btn-sm" data-action="delete" data-id="${row.id}" data-code="${escapeHtml(row.code)}">Del</button>
          </div>
        </td>
      </tr>
    `;
  }).join("");
}

function renderLogs() {
  if (allLogs.length === 0) {
    logsTbody.innerHTML = `<tr><td colspan="6" class="empty-cell">No activation logs yet.</td></tr>`;
    return;
  }

  logsTbody.innerHTML = allLogs.map((log) => `
    <tr>
      <td class="mono-sub">${formatDate(log.created_at)}</td>
      <td>${eventBadge(log.event_type)}</td>
      <td><code>${escapeHtml(log.code)}</code></td>
      <td>${log.device_name || log.device_id ? `${escapeHtml(log.device_name || "Device")}<div class="mono-sub">${escapeHtml((log.device_id || "").slice(0, 12))}</div>` : "—"}</td>
      <td class="mono-sub">${escapeHtml(log.ip_address || "—")}</td>
      <td class="muted">${escapeHtml(log.details || "")}</td>
    </tr>
  `).join("");
}

searchInput.addEventListener("input", renderCodes);
statusFilter.addEventListener("change", renderCodes);

// Create code
document.getElementById("create-code-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const label = document.getElementById("code-label").value.trim();
  const custom = document.getElementById("code-custom").value.trim().toUpperCase();
  const expiry = document.getElementById("code-expiry").value;
  const lockIp = document.getElementById("code-lock-ip").checked;

  const code = custom || generateAccessCode();
  let expiresAt = null;
  if (expiry !== "never") {
    const days = parseInt(expiry.replace("d", ""), 10);
    expiresAt = new Date(Date.now() + days * 86400 * 1000).toISOString();
  }

  const { error } = await supabase.from("access_codes").insert({
    code,
    label,
    lock_ip: lockIp,
    expires_at: expiresAt,
    created_by: currentUser.id
  });

  if (error) {
    toast(`Could not create code: ${error.message}`, true);
    return;
  }

  document.getElementById("code-label").value = "";
  document.getElementById("code-custom").value = "";
  document.getElementById("last-generated-code").textContent = code;
  document.getElementById("last-generated-banner").classList.remove("hidden");
  document.getElementById("test-code").value = code;
  toast(`Created ${code}`);
  await loadDashboardData();
});

document.getElementById("copy-generated-btn").addEventListener("click", async () => {
  const code = document.getElementById("last-generated-code").textContent;
  await navigator.clipboard.writeText(code);
  toast(`Copied ${code}`);
});

// Table row actions
codesTbody.addEventListener("click", async (e) => {
  const btn = e.target.closest("button[data-action]");
  if (!btn) return;
  const action = btn.dataset.action;

  if (action === "copy") {
    await navigator.clipboard.writeText(btn.dataset.code);
    toast(`Copied ${btn.dataset.code}`);
    return;
  }

  if (action === "toggle-ip") {
    const nextVal = btn.dataset.val !== "true";
    const { error } = await supabase.from("access_codes").update({ lock_ip: nextVal }).eq("id", btn.dataset.id);
    if (error) return toast(error.message, true);
    toast(`IP Lock turned ${nextVal ? "ON" : "OFF"}`);
    await loadDashboardData();
    return;
  }

  if (action === "reset") {
    if (!confirm("Clear the bound device and IP so a new device can activate this code?")) return;
    const { error } = await supabase.rpc("reset_access_code_binding", { p_code_id: btn.dataset.id });
    if (error) return toast(error.message, true);
    toast("Device & IP binding reset");
    await loadDashboardData();
    return;
  }

  if (action === "toggle-active") {
    const nextVal = btn.dataset.val !== "true";
    const { error } = await supabase.from("access_codes").update({ is_active: nextVal }).eq("id", btn.dataset.id);
    if (error) return toast(error.message, true);
    await supabase.from("activation_logs").insert({
      access_code_id: btn.dataset.id,
      code: btn.dataset.code,
      event_type: nextVal ? "admin_restored" : "admin_revoked",
      details: nextVal ? "Admin restored access code" : "Admin revoked access code"
    });
    toast(nextVal ? "Access code restored" : "Access code revoked");
    await loadDashboardData();
    return;
  }

  if (action === "delete") {
    if (!confirm(`Permanently delete access code ${btn.dataset.code}?`)) return;
    const { error } = await supabase.from("access_codes").delete().eq("id", btn.dataset.id);
    if (error) return toast(error.message, true);
    toast(`Deleted ${btn.dataset.code}`);
    await loadDashboardData();
  }
});

// Live RPC Tester
document.getElementById("test-rpc-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const out = document.getElementById("test-rpc-output");
  out.classList.remove("hidden");
  out.textContent = "Calling verify_access_code...";

  const { data, error } = await supabase.rpc("verify_access_code", {
    p_code: document.getElementById("test-code").value.trim(),
    p_device_id: document.getElementById("test-device-id").value.trim(),
    p_device_name: document.getElementById("test-device-name").value.trim() || null,
    p_ip_address: document.getElementById("test-ip").value.trim() || null
  });

  if (error) {
    out.textContent = JSON.stringify({ error: error.message }, null, 2);
  } else {
    out.textContent = JSON.stringify(data, null, 2);
  }
  await loadDashboardData();
});

// Boot
checkSessionAndRoute();
