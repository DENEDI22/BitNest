const API_URL = window.location.origin;
const REFRESH_LOCAL_KEY = "bitnest.refresh.local";
const REFRESH_SESSION_KEY = "bitnest.refresh.session";

const authState = {
    accessToken: "",
    refreshToken: "",
    rememberMe: false,
    tokenExpiresAt: 0,
};

function parseJwtExpiry(token) {
    try {
        const payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
        return (payload.exp || 0) * 1000;
    } catch { return 0; }
}

// ─── Auth helpers ────────────────────────────────────────────────────────────

function persistRefreshToken(token, rememberMe) {
    try {
        window.localStorage.removeItem(REFRESH_LOCAL_KEY);
        window.sessionStorage.removeItem(REFRESH_SESSION_KEY);
        if (!token) return;
        if (rememberMe) {
            window.localStorage.setItem(REFRESH_LOCAL_KEY, token);
        } else {
            window.sessionStorage.setItem(REFRESH_SESSION_KEY, token);
        }
    } catch { /* ignore */ }
}

function readPersistedRefreshToken() {
    try {
        const local = window.localStorage.getItem(REFRESH_LOCAL_KEY);
        if (local) { authState.refreshToken = local; authState.rememberMe = true; return local; }
        const session = window.sessionStorage.getItem(REFRESH_SESSION_KEY);
        if (session) { authState.refreshToken = session; authState.rememberMe = false; return session; }
    } catch { return authState.refreshToken; }
    return "";
}

function clearPersistedRefreshToken() {
    try {
        window.localStorage.removeItem(REFRESH_LOCAL_KEY);
        window.sessionStorage.removeItem(REFRESH_SESSION_KEY);
    } catch { /* ignore */ }
}

function resetAuthState() {
    authState.accessToken = "";
    authState.refreshToken = "";
    authState.rememberMe = false;
    authState.tokenExpiresAt = 0;
    clearPersistedRefreshToken();
}

function authHeaders() {
    const headers = new Headers();
    if (authState.accessToken) headers.set("Authorization", `Bearer ${authState.accessToken}`);
    return headers;
}

async function readJsonSafe(response) {
    try { return await response.json(); } catch { return null; }
}

async function fetchWithAuth(url, options = {}) {
    const callerHeaders = options.headers || {};
    function buildHeaders() {
        const h = new Headers(callerHeaders);
        if (authState.accessToken) h.set("Authorization", `Bearer ${authState.accessToken}`);
        return h;
    }
    options.headers = buildHeaders();
    let response = await fetch(url, options);
    if (response.status === 401) {
        const refreshed = await refreshSession();
        if (!refreshed) { window.location.href = "index.html"; return null; }
        options.headers = buildHeaders();
        response = await fetch(url, options);
        if (response.status === 401) { window.location.href = "index.html"; return null; }
    }
    return response;
}

async function refreshSession() {
    const token = authState.refreshToken || readPersistedRefreshToken();
    if (!token) return false;
    const response = await fetch(`${API_URL}/auth/refresh`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ refreshToken: token })
    });
    if (!response.ok) { resetAuthState(); return false; }
    const tokens = await readJsonSafe(response);
    if (!tokens?.accessToken) { resetAuthState(); return false; }
    authState.accessToken = tokens.accessToken;
    authState.refreshToken = tokens.refreshToken;
    authState.tokenExpiresAt = parseJwtExpiry(tokens.accessToken);
    persistRefreshToken(tokens.refreshToken, authState.rememberMe);
    return true;
}

async function logout() {
    const token = authState.refreshToken || readPersistedRefreshToken();
    if (token) {
        await fetch(`${API_URL}/auth/logout`, {
            method: "POST",
            headers: { "Content-Type": "application/json", ...Object.fromEntries(authHeaders()) },
            body: JSON.stringify({ refreshToken: token })
        }).catch(() => {});
    }
    resetAuthState();
    window.location.href = "index.html";
}

// ─── View state helper ────────────────────────────────────────────────────────

function setVisible(el, visible) {
    if (!el) return;
    el.classList.toggle('view-hidden', !visible);
    el.classList.toggle('view-visible', visible);
}

// ─── Links logic ─────────────────────────────────────────────────────────────

const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: "medium" });
const dateTimeFormat = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" });
function formatDate(value) { return dateFormat.format(new Date(value)); }
function formatDateTime(value) { return dateTimeFormat.format(new Date(value)); }

function escapeHtml(str) {
    const div = document.createElement("div");
    div.textContent = str;
    return div.innerHTML;
}

async function loadLinks() {
    const container = document.getElementById("linksListContainer");
    container.innerHTML = '<p class="empty-state">Loading links...</p>';

    const response = await fetchWithAuth(`${API_URL}/api/sharepoint/links`);
    if (!response) return;
    if (!response.ok) { container.innerHTML = '<p class="empty-state error">Links could not be loaded. Reload the page to try again.</p>'; return; }

    const links = await readJsonSafe(response);

    if (!links || links.length === 0) {
        container.innerHTML = '<p class="empty-state">No active links. Share a file from the Files page, or create an upload slot.</p>';
        return;
    }

    const table = document.createElement("table");
    table.className = "file-list";
    table.innerHTML = `
        <thead>
            <tr>
                <th>File or label</th>
                <th>Type</th>
                <th>Created</th>
                <th>Expires</th>
                <th aria-label="Actions"></th>
            </tr>
        </thead>
        <tbody>
            ${links.map(link => `
                <tr data-link-id="${link.id}">
                    <td>${link.linkType === "upload"
                        ? (link.description ? escapeHtml(link.description) : '<span class="muted">\u2014</span>')
                        : escapeHtml(link.fileName || "\u2014")}${link.linkType === "collection"
                        ? ` <span class="muted">\u00b7 ${link.fileCount} file${link.fileCount === 1 ? "" : "s"}</span>` : ""}</td>
                    <td>${link.linkType === "upload"
                        ? '<span class="tag tag-upload">Upload</span>'
                        : link.linkType === "collection"
                        ? '<span class="tag tag-download">Collection</span>'
                        : '<span class="tag tag-download">Download</span>'}</td>
                    <td class="link-date">${formatDate(link.createdAt)}</td>
                    <td class="link-date">${formatDateTime(link.expiresAt)}</td>
                    <td>
                        <button class="ghost copy-url-btn" data-url="${escapeHtml(link.shareUrl)}">Copy URL</button>
                        <button class="revoke-btn" data-link-id="${link.id}">Revoke</button>
                    </td>
                </tr>
            `).join("")}
        </tbody>
    `;

    container.innerHTML = "";
    container.appendChild(table);

    // Wire copy buttons
    container.querySelectorAll(".copy-url-btn").forEach(btn => {
        btn.addEventListener("click", () => {
            navigator.clipboard.writeText(btn.dataset.url).catch(() => {});
            btn.textContent = "Copied!";
            setTimeout(() => btn.textContent = "Copy URL", 2000);
        });
    });

    // Wire revoke buttons
    container.querySelectorAll(".revoke-btn").forEach(btn => {
        btn.addEventListener("click", async () => {
            if (!confirm("Revoke this link? It will stop working immediately.")) return;

            const linkId = btn.dataset.linkId;
            const resp = await fetchWithAuth(`${API_URL}/api/sharepoint/links/${linkId}`, { method: "DELETE" });
            if (!resp) return;
            if (resp.ok) {
                const row = document.querySelector(`tr[data-link-id="${linkId}"]`);
                if (row) row.remove();
                if (table.querySelector("tbody tr") === null) {
                    loadLinks(); // Reload to show empty state
                }
            } else {
                alert("Failed to revoke link.");
            }
        });
    });
}

// ─── Upload slot creation ─────────────────────────────────────────────────────

const newUploadSlotBtn = document.getElementById("newUploadSlotBtn");
const uploadSlotForm = document.getElementById("uploadSlotForm");
const cancelSlotBtn = document.getElementById("cancelSlotBtn");
const uploadSlotResult = document.getElementById("uploadSlotResult");

let selectedSlotExpiry = null;
let selectedSlotCount = null;

newUploadSlotBtn.addEventListener("click", () => {
    setVisible(uploadSlotForm, true);
    setVisible(uploadSlotResult, false);
    loadSlotCollections();
});

// Collections the user may add to; files received through the slot can be put straight into them.
// Uploaders never see these names.
async function loadSlotCollections() {
    const field = document.getElementById("uploadSlotCollectionsField");
    const container = document.getElementById("uploadSlotCollections");
    container.innerHTML = "";
    setVisible(field, false);
    const response = await fetchWithAuth(`${API_URL}/api/collections`);
    if (!response || !response.ok) return;
    const collections = await readJsonSafe(response);
    const addable = Array.isArray(collections) ? collections.filter(c => c.canAdd) : [];
    addable.forEach(c => {
        const label = document.createElement("label");
        label.className = "checkbox-field";
        const box = document.createElement("input");
        box.type = "checkbox";
        box.className = "slot-collection";
        box.value = String(c.id);
        const text = document.createElement("span");
        text.textContent = c.name;
        label.appendChild(box);
        label.appendChild(text);
        container.appendChild(label);
    });
    setVisible(field, addable.length > 0);
}

function selectedSlotCollections() {
    return Array.from(document.getElementById("uploadSlotCollections").querySelectorAll(".slot-collection"))
        .filter(box => box.checked)
        .map(box => parseInt(box.value, 10));
}

cancelSlotBtn.addEventListener("click", () => {
    setVisible(uploadSlotForm, false);
});

// Expiry preset buttons
document.getElementById("uploadSlotExpiryPresets").querySelectorAll(".preset-btn").forEach(btn => {
    btn.addEventListener("click", () => {
        const hours = parseInt(btn.dataset.hours);
        selectedSlotExpiry = new Date(Date.now() + hours * 3600000);
        document.getElementById("uploadSlotExpiryPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
        btn.setAttribute("aria-pressed", "true");
        const d = selectedSlotExpiry;
        const pad = n => String(n).padStart(2, '0');
        document.getElementById("uploadSlotCustomExpiry").value =
            `${d.getFullYear()}-${pad(d.getMonth()+1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
    });
});

document.getElementById("uploadSlotCustomExpiry").addEventListener("change", e => {
    if (e.target.value) {
        selectedSlotExpiry = new Date(e.target.value);
        document.getElementById("uploadSlotExpiryPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
    }
});

// Count preset buttons
document.getElementById("uploadSlotCountPresets").querySelectorAll(".preset-btn").forEach(btn => {
    btn.addEventListener("click", () => {
        selectedSlotCount = parseInt(btn.dataset.count);
        document.getElementById("uploadSlotCountPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
        btn.setAttribute("aria-pressed", "true");
        document.getElementById("uploadSlotCustomCount").value = btn.dataset.count;
    });
});

document.getElementById("uploadSlotCustomCount").addEventListener("input", e => {
    selectedSlotCount = parseInt(e.target.value);
    document.getElementById("uploadSlotCountPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
});

// Create slot submission
document.getElementById("createSlotBtn").addEventListener("click", async () => {
    const expiresAt = selectedSlotExpiry || (document.getElementById("uploadSlotCustomExpiry").value
        ? new Date(document.getElementById("uploadSlotCustomExpiry").value) : null);
    const maxFileCount = selectedSlotCount || parseInt(document.getElementById("uploadSlotCustomCount").value);
    const description = document.getElementById("uploadSlotDescription").value.trim() || null;

    if (!expiresAt || isNaN(maxFileCount) || maxFileCount < 1) {
        alert("Please select expiry and max file count.");
        return;
    }

    const createBtn = document.getElementById("createSlotBtn");
    createBtn.disabled = true;
    createBtn.style.opacity = "0.55";

    const resp = await fetchWithAuth(`${API_URL}/api/sharepoint/slots`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ expiresAt: expiresAt.toISOString(), description, maxFileCount,
            collectionIds: selectedSlotCollections() })
    });

    createBtn.disabled = false;
    createBtn.style.opacity = "";

    if (!resp) return;
    if (!resp.ok) {
        const body = await readJsonSafe(resp);
        alert(body?.message || "Failed to create upload slot.");
        return;
    }

    const data = await readJsonSafe(resp);
    setVisible(uploadSlotForm, false);
    setVisible(uploadSlotResult, true);
    document.getElementById("generatedSlotUrl").value = data.url;

    // Reset form state
    selectedSlotExpiry = null;
    selectedSlotCount = null;
    document.getElementById("uploadSlotExpiryPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
    document.getElementById("uploadSlotCountPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
    document.getElementById("uploadSlotDescription").value = "";
    document.getElementById("uploadSlotCustomExpiry").value = "";
    document.getElementById("uploadSlotCustomCount").value = "";

    // Reload links list to include new slot
    loadLinks();
});

// Copy slot URL button
document.getElementById("copySlotUrlBtn").addEventListener("click", () => {
    const url = document.getElementById("generatedSlotUrl").value;
    navigator.clipboard.writeText(url).catch(() => {});
    const btn = document.getElementById("copySlotUrlBtn");
    btn.textContent = "Copied!";
    setTimeout(() => btn.textContent = "Copy URL", 2000);
});

// ─── Bootstrap ───────────────────────────────────────────────────────────────

async function bootstrap() {
    const gate = document.getElementById("authLoadingGate");
    const app = document.getElementById("appContainer");

    // On page load, access token is empty (memory-only). Go straight to refresh.
    const hasRefresh = readPersistedRefreshToken();
    if (!hasRefresh) { window.location.href = "index.html"; return; }

    const ok = await refreshSession();
    if (!ok) { window.location.href = "index.html"; return; }

    // Fresh token — fetch user profile
    const meResponse = await fetch(`${API_URL}/auth/me`, { headers: authHeaders() });
    if (!meResponse.ok) { window.location.href = "index.html"; return; }

    const me = await readJsonSafe(meResponse);
    if (me?.isAdmin) {
        const adminLink = document.getElementById("adminLink");
        if (adminLink) adminLink.style.display = "";
    }

    gate.classList.add("view-hidden");
    app.classList.remove("view-hidden");
    app.classList.add("view-visible");

    loadLinks();
}

// ─── Wire events ─────────────────────────────────────────────────────────────

document.getElementById("logoutButton").addEventListener("click", logout);

bootstrap();
