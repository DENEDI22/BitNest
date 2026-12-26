const files = new Map();
let currentPage = 1;
// Collections the user knows of (GET /api/collections) and the one being browsed; null shows all files.
let collections = [];
let activeCollectionId = null;
const API_URL = window.location.origin;
const REFRESH_LOCAL_KEY = "bitnest.refresh.local";
const REFRESH_SESSION_KEY = "bitnest.refresh.session";

const authState = {
    accessToken: "",
    refreshToken: "",
    rememberMe: false,
    resolved: false,
    isAdmin: false,
    userId: 0,
    tokenExpiresAt: 0,
    storageQuotaBytes: null,
    usedBytes: 0,
    maxUploadBytes: null
};

function parseJwtExpiry(token) {
    try {
        const payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
        return (payload.exp || 0) * 1000;
    } catch { return 0; }
}

function isAccessTokenValid() {
    return Boolean(authState.accessToken) && Date.now() < authState.tokenExpiresAt - 60000;
}

const authContainer = document.getElementById("authContainer");
const appContainer = document.getElementById("appContainer");
const authLoadingGate = document.getElementById("authLoadingGate");
const authLoadingText = document.getElementById("authLoadingText");
const authUsernameInput = document.getElementById("authUsername");
const authPasswordInput = document.getElementById("authPassword");
const rememberMeInput = document.getElementById("rememberMe");
const authInlineMessage = document.getElementById("authInlineMessage");
const loginButton = document.getElementById("loginButton");
const signupButton = document.getElementById("signupButton");
const logoutButton = document.getElementById("logoutButton");
const fileInput = document.getElementById("fileInput");
const dropZone = document.getElementById("dropZone");
const filesView = document.getElementById("filesView");
const file404View = document.getElementById("file404View");
const accessDeniedView = document.getElementById("accessDeniedView");
const headerNav = document.getElementById("headerNav");
const adminLink = document.getElementById("adminLink");

const authActionButtons = [loginButton, signupButton].filter(Boolean);

// ─── View helpers ─────────────────────────────────────────────────────────────

function setViewVisible(element, visible) {
    if (!element) return;
    element.classList.toggle("view-hidden", !visible);
    element.classList.toggle("view-visible", visible);
}

function setAuthMessage(message, tone) {
    if (!authInlineMessage) return;
    if (!message) {
        authInlineMessage.textContent = "";
        authInlineMessage.classList.add("hidden");
        authInlineMessage.dataset.tone = "";
        return;
    }
    authInlineMessage.textContent = message;
    authInlineMessage.classList.remove("hidden");
    authInlineMessage.dataset.tone = tone || "error";
}

function showLoadingGate(message) {
    setViewVisible(authContainer, false);
    setViewVisible(appContainer, false);
    setViewVisible(authLoadingGate, true);
    if (authLoadingText) authLoadingText.textContent = message || "Checking your session...";
}

function hideLoadingGate() {
    setViewVisible(authLoadingGate, false);
}

// Sign-up is enabled per deployment (ALLOW_SIGNUP); the button stays hidden until the API confirms it.
let signupAvailability = null;
function loadSignupAvailability() {
    if (signupAvailability) return signupAvailability;
    signupAvailability = fetch(`${API_URL}/auth/config`, { method: "GET" })
        .then(response => (response.ok ? readJsonSafe(response) : null))
        .then(config => setViewVisible(signupButton, Boolean(config && config.signupEnabled === true)))
        .catch(() => { signupAvailability = null; });
    return signupAvailability;
}

function showAuthView(message, tone) {
    loadSignupAvailability();
    hideLoadingGate();
    setViewVisible(appContainer, false);
    setViewVisible(headerNav, false);
    setViewVisible(authContainer, true);
    setAuthMessage(message || "", tone);
    if (authUsernameInput) authUsernameInput.focus();
}

function showAppView() {
    hideLoadingGate();
    setViewVisible(authContainer, false);
    setViewVisible(appContainer, true);
    setViewVisible(headerNav, true);
    setAuthMessage("", "");
}

function showFilesView() {
    setViewVisible(filesView, true);
    setViewVisible(accessDeniedView, false);
    setViewVisible(file404View, false);
}

function showAccessDeniedView() {
    setViewVisible(filesView, false);
    setViewVisible(accessDeniedView, true);
    setViewVisible(file404View, false);
}

function show404View() {
    setViewVisible(filesView, false);
    setViewVisible(accessDeniedView, false);
    setViewVisible(file404View, true);
}

// ─── Auth helpers ─────────────────────────────────────────────────────────────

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

function setSession(tokens, rememberMe) {
    authState.accessToken = tokens.accessToken || "";
    authState.refreshToken = tokens.refreshToken || "";
    authState.rememberMe = Boolean(rememberMe);
    authState.tokenExpiresAt = parseJwtExpiry(tokens.accessToken || "");
    persistRefreshToken(authState.refreshToken, authState.rememberMe);
}

function resetAuthState() {
    if (previewOpen) closeFilePreview();
    authState.accessToken = "";
    authState.refreshToken = "";
    authState.rememberMe = false;
    authState.tokenExpiresAt = 0;
    clearPersistedRefreshToken();
}

function authHeaders(baseHeaders) {
    const headers = new Headers(baseHeaders || {});
    if (authState.accessToken) headers.set("Authorization", `Bearer ${authState.accessToken}`);
    return headers;
}

function normalizeErrorMessage(body, fallback) {
    if (body && typeof body.message === "string" && body.message.trim()) return body.message;
    return fallback;
}

async function readJsonSafe(response) {
    try { return await response.json(); } catch { return null; }
}

async function fetchCurrentUser() {
    return fetch(`${API_URL}/auth/me`, { method: "GET", headers: authHeaders() });
}

async function refreshSession(showFailureMessage) {
    const refreshToken = authState.refreshToken || readPersistedRefreshToken();
    if (!refreshToken) return false;

    const response = await fetch(`${API_URL}/auth/refresh`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ refreshToken })
    });

    if (!response.ok) {
        resetAuthState();
        if (showFailureMessage) showAuthView("Session expired. Please sign in again.", "error");
        return false;
    }

    const tokens = await readJsonSafe(response);
    if (!tokens || !tokens.accessToken || !tokens.refreshToken) {
        resetAuthState();
        if (showFailureMessage) showAuthView("Session expired. Please sign in again.", "error");
        return false;
    }

    setSession(tokens, authState.rememberMe);
    return true;
}

async function ensureAuthenticatedForAction() {
    // If we have a valid, non-expired access token, skip all checks
    if (isAccessTokenValid()) return true;

    // Token missing or expired — try refresh
    const persistedRefreshToken = readPersistedRefreshToken();
    if (!persistedRefreshToken) {
        resetAuthState();
        showAuthView("Your session has ended. Please sign in again.", "error");
        return false;
    }

    const refreshed = await refreshSession(false);
    if (!refreshed) {
        showAuthView("Session expired. Please sign in again.", "error");
        return false;
    }

    return true;
}

function applyMeData(meData) {
    authState.isAdmin = meData.isAdmin === true;
    authState.userId = meData.id || 0;
    if (adminLink) adminLink.style.display = authState.isAdmin ? "" : "none";
    authState.storageQuotaBytes = typeof meData.storageQuotaBytes === "number" ? meData.storageQuotaBytes : null;
    authState.usedBytes = typeof meData.usedBytes === "number" ? meData.usedBytes : 0;
    authState.maxUploadBytes = typeof meData.maxUploadBytes === "number" ? meData.maxUploadBytes : null;
    renderStorageUsage();
}

function renderStorageUsage() {
    const usage = document.getElementById("storageUsage");
    if (usage) {
        usage.textContent = authState.storageQuotaBytes === null
            ? `Used ${formatFileSize(authState.usedBytes)} (no storage limit)`
            : `Used ${formatFileSize(authState.usedBytes)} of ${formatFileSize(authState.storageQuotaBytes)}`;
    }
    const meter = document.getElementById("storageMeter");
    const fill = document.getElementById("storageMeterFill");
    if (meter && fill) {
        const quota = authState.storageQuotaBytes;
        setViewVisible(meter, quota !== null);
        if (quota !== null) {
            const ratio = quota > 0 ? Math.min(1, authState.usedBytes / quota) : 1;
            fill.style.width = `${(ratio * 100).toFixed(1)}%`;
            meter.dataset.level = ratio >= 0.9 ? "full" : "ok";
        }
    }
    const hint = document.getElementById("uploadLimitHint");
    if (hint) {
        const limit = authState.maxUploadBytes === null
            ? "Any file size"
            : `Up to ${formatFileSize(authState.maxUploadBytes)} per file`;
        const target = activeCollection();
        hint.textContent = target ? `${limit}. Goes into ${target.name}` : limit;
    }
}

async function refreshStorageUsage() {
    const response = await fetchCurrentUser();
    if (response.ok) applyMeData(await response.json());
}

async function bootstrapAuthGate() {
    showLoadingGate("Checking your session...");

    // On cold start, accessToken is always empty (memory-only).
    // Skip the guaranteed-to-fail /auth/me and go straight to refresh.
    const hasRefresh = readPersistedRefreshToken();
    if (!hasRefresh) {
        authState.resolved = true;
        showAuthView("Please sign in to continue.", "info");
        return false;
    }

    const refreshed = await refreshSession(false);
    if (!refreshed) {
        authState.resolved = true;
        showAuthView("Please sign in to continue.", "info");
        return false;
    }

    // Now we have a fresh access token — fetch user profile
    const meResponse = await fetchCurrentUser();
    if (meResponse.ok) {
        applyMeData(await meResponse.json());
        authState.resolved = true;
        showAppView();
        showFilesView();
        return true;
    }

    // Refresh succeeded but /me failed — something wrong, sign in again
    resetAuthState();
    authState.resolved = true;
    showAuthView("Please sign in to continue.", "info");
    return false;
}

// ─── Auth form ────────────────────────────────────────────────────────────────

function setAuthBusy(isBusy) {
    authActionButtons.forEach(btn => { btn.disabled = isBusy; });
}

function isValidAuthForm() {
    const username = authUsernameInput ? authUsernameInput.value.trim() : "";
    const password = authPasswordInput ? authPasswordInput.value : "";
    if (!username) { setAuthMessage("Username is required.", "error"); return false; }
    if (!password || password.length < 8) { setAuthMessage("Password must be at least 8 characters.", "error"); return false; }
    return true;
}

function loadCurrentPage() {
    if (listUsesFilesApi()) loadFileResults();
    else loadFiles(currentPage);
}

// After anything that changes files or collections: the page, the storage meter and the collection counts.
function reloadAll() {
    loadCurrentPage();
    refreshStorageUsage();
    loadCollections();
}

function enterAppState() {
    showAppView();
    showFilesView();
    currentPage = 1;
    loadCurrentPage();
    loadCollections();
}

async function performAuth(action) {
    if (!isValidAuthForm()) return;
    setAuthBusy(true);
    setAuthMessage("", "");

    const payload = {
        username: authUsernameInput.value.trim(),
        password: authPasswordInput.value,
        rememberMe: Boolean(rememberMeInput && rememberMeInput.checked)
    };

    const url = action === "signup" ? `${API_URL}/auth/signup` : `${API_URL}/auth/login`;
    const response = await fetch(url, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload)
    });

    if (!response.ok) {
        const body = await readJsonSafe(response);
        const fallback = action === "signup" ? "Could not sign up with those credentials." : "Invalid username or password.";
        setAuthMessage(normalizeErrorMessage(body, fallback), "error");
        setAuthBusy(false);
        return;
    }

    const tokens = await readJsonSafe(response);
    if (!tokens || !tokens.accessToken || !tokens.refreshToken) {
        setAuthMessage("Auth response was incomplete. Please try again.", "error");
        setAuthBusy(false);
        return;
    }

    setSession(tokens, payload.rememberMe);
    setAuthBusy(false);

    const meResponse = await fetchCurrentUser();
    if (meResponse.ok) applyMeData(await meResponse.json());

    enterAppState();
}

async function logout() {
    const refreshToken = authState.refreshToken || readPersistedRefreshToken();
    if (refreshToken) {
        await fetch(`${API_URL}/auth/logout`, {
            method: "POST",
            headers: { "Content-Type": "application/json", ...Object.fromEntries(authHeaders()) },
            body: JSON.stringify({ refreshToken })
        });
    }
    resetAuthState();
    showAuthView("Signed out.", "info");
    setTimeout(() => {
        if (authContainer && !authContainer.classList.contains("view-hidden")) setAuthMessage("", "");
    }, 1800);
}

// ─── Files ────────────────────────────────────────────────────────────────────

// One decimal below 10 units, none above: 512 B, 1.5 KB, 118 KB, 4.7 GB.
function formatFileSize(bytes) {
    if (!(bytes >= 1024)) return `${Math.max(0, Math.round(bytes || 0))} B`;
    const units = ["KB", "MB", "GB", "TB"];
    let value = bytes / 1024;
    let unit = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return `${value.toFixed(value < 10 ? 1 : 0).replace(/\.0$/, "")} ${units[unit]}`;
}

function splitFileName(fileName) {
    const lastDot = fileName.lastIndexOf(".");
    if (lastDot === -1 || lastDot === 0) return { name: fileName, extension: "" };
    return { name: fileName.substring(0, lastDot), extension: fileName.substring(lastDot) };
}

// The plain list: GET /Storage/{page} with the pager. Searching, filtering or choosing a sort uses
// loadFileResults() instead (see listUsesFilesApi()).
async function loadFiles(page) {
    const list = document.getElementById("fileList");
    if (!list) return;
    const request = startListRequest();
    list.innerHTML = "";
    renderPager(page, null);
    renderLoadMore(false);

    // Without a collection open, the main page lists Unsorted: the user's files in no collection they can open.
    const url = `${API_URL}/Storage/${page}` + (activeCollectionId === null ? "?unsorted=true" : `?collectionId=${activeCollectionId}`);
    const response = await fetch(url, { method: "GET", headers: authHeaders(), signal: request.signal });
    if (request.signal.aborted) return;

    let data;
    if (response.status === 404 && activeCollectionId !== null) {
        // The collection was deleted or access to it was revoked: fall back to Unsorted.
        leaveMissingCollection();
        return;
    }
    if (response.status === 401) {
        const refreshed = await refreshSession(false);
        if (!refreshed) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
        // Retry with new token
        const retry = await fetch(url, { method: "GET", headers: authHeaders(), signal: request.signal });
        if (request.signal.aborted) return;
        if (retry.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
        if (!retry.ok) return;
        data = await readJsonSafe(retry);
        if (!Array.isArray(data)) return;
    } else {
        if (!response.ok) return;
        data = await readJsonSafe(response);
        if (!Array.isArray(data)) return;
    }
    if (request.signal.aborted) return;

    renderPager(page, data.length);
    const empty = document.getElementById("filesEmpty");
    if (empty) {
        empty.textContent = page > 1 ? "No more files." : emptyListText();
        setViewVisible(empty, data.length === 0);
    }

    data.forEach(f => list.appendChild(renderFileRow(f, false)));
}

// What an empty list says when nothing is searched or filtered.
function emptyListText() {
    const canUpload = activeCollectionId === null || activeCollection()?.canAdd === true;
    return activeCollectionId === null ? "No unsorted files. Drop one above to upload it."
        : canUpload ? "This collection is empty. Drop a file above, or drag one here from Unsorted."
        : "This collection is empty.";
}

// One file row. Rows from GET /api/files also show the upload date (withDate).
function renderFileRow(f, withDate) {
    const li = document.createElement("li");
    const parts = splitFileName(f.FileName);

    const fileInfo = document.createElement("div");
    fileInfo.className = "file-info";

    const fileNameContainer = document.createElement("div");
    fileNameContainer.className = "file-name-container";

    const nameSpan = document.createElement("span");
    nameSpan.className = "file-name";
    nameSpan.textContent = parts.name;

    const extSpan = document.createElement("span");
    extSpan.className = "file-extension";
    extSpan.textContent = parts.extension;

    const previewType = getPreviewType(f.FileName);
    if (previewType) {
        const previewButton = document.createElement("button");
        previewButton.type = "button";
        previewButton.className = "file-preview-trigger";
        previewButton.title = "Preview file";
        previewButton.setAttribute("aria-label", `Preview ${f.FileName}`);
        previewButton.append(nameSpan, extSpan);
        previewButton.addEventListener("click", () => openFilePreview(f));
        fileNameContainer.appendChild(previewButton);
    } else {
        fileNameContainer.append(nameSpan, extSpan);
    }
    if (f.IsOwner !== true) {
        const sharedTag = document.createElement("span");
        sharedTag.className = "tag";
        sharedTag.textContent = "Shared with you";
        fileNameContainer.appendChild(sharedTag);
    }

    const sizeSpan = document.createElement("span");
    sizeSpan.className = "file-size";
    sizeSpan.textContent = formatFileSize(f.Size);

    fileInfo.appendChild(fileNameContainer);
    if (withDate) {
        const meta = document.createElement("div");
        meta.className = "file-meta";
        meta.append(sizeSpan, renderUploadDate(f.UploadedAt));
        fileInfo.appendChild(meta);
    } else {
        fileInfo.appendChild(sizeSpan);
    }

    const memberships = Array.isArray(f.Collections) ? f.Collections : [];
    if (memberships.length > 0) {
        const chips = document.createElement("div");
        chips.className = "file-collections";
        memberships.forEach(c => {
            // Collections the user cannot open are still shown to the uploader, but not as links.
            const chip = document.createElement(c.CanOpen ? "button" : "span");
            chip.className = c.CanOpen ? "collection-chip" : "collection-chip locked";
            chip.textContent = c.Name;
            if (c.CanOpen) {
                chip.type = "button";
                chip.title = `Open ${c.Name}`;
                chip.addEventListener("click", () => selectCollection(c.Id));
            } else {
                chip.title = "You can't open this collection, but your file is in it";
            }
            chips.appendChild(chip);
        });
        fileInfo.appendChild(chips);
    }

    files.set(f.Id, f);
    const fileControls = document.createElement("div");
    fileControls.className = "file-controls";
    attachActionMenu(li, fileControls, `Actions for ${f.FileName}`, () => fileActions(f));
    makeFileDraggable(li, f);

    li.appendChild(fileInfo);
    li.appendChild(fileControls);
    return li;
}

// Files uploaded before upload dates were recorded have none: they show a dash, never "Invalid Date".
function renderUploadDate(value) {
    const span = document.createElement("span");
    span.className = "file-date";
    const date = typeof value === "string" ? new Date(value) : null;
    if (!date || isNaN(date.getTime())) {
        span.textContent = "—";
        span.title = "Upload date unknown";
    } else {
        span.textContent = date.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" });
        span.title = `Uploaded ${date.toLocaleString()}`;
    }
    return span;
}

// Only render known passive image formats. SVG and HTML may contain active content.
const previewImageTypes = { png: "image/png", jpg: "image/jpeg", jpeg: "image/jpeg", gif: "image/gif", webp: "image/webp", avif: "image/avif", bmp: "image/bmp" };
const previewMaxBytes = 20 * 1024 * 1024;
let previewUrl = null;
let previewRequest = null;
let previewTrigger = null;
let previewOpen = false;
const desktopPreview = window.matchMedia?.("(min-width: 1100px)");

// Move the same content between the desktop panel and mobile dialog, including on resize.
function syncFilePreviewLayout() {
    const showPanel = previewOpen && Boolean(desktopPreview?.matches);
    document.getElementById("filePreviewPanel").hidden = !showPanel;
    document.getElementById("filesView").classList.toggle("has-preview", showPanel);
    if (!previewOpen) return;
    const dialog = document.getElementById("filePreviewDialog");
    const content = document.getElementById("filePreviewContent");
    if (desktopPreview?.matches) {
        if (dialog.open) dialog.close();
        document.getElementById("filePreviewPanel").appendChild(content);
    } else {
        dialog.appendChild(content);
        if (!dialog.open) dialog.showModal();
    }
}

desktopPreview?.addEventListener("change", syncFilePreviewLayout);

function getPreviewType(name) {
    const extension = name.split(".").pop().toLowerCase();
    if (!name.includes(".")) return null;
    if (extension === "txt" || extension === "md") return "text";
    return previewImageTypes[extension] || null;
}

function closeFilePreview() {
    previewOpen = false;
    document.getElementById("filePreviewContent").hidden = true;
    syncFilePreviewLayout();
    previewRequest?.abort();
    previewRequest = null;
    if (previewUrl) URL.revokeObjectURL(previewUrl);
    previewUrl = null;
    const dialog = document.getElementById("filePreviewDialog");
    if (dialog.open) dialog.close();
    document.getElementById("filePreviewBody").replaceChildren();
    previewTrigger?.focus();
}

async function openFilePreview(file) {
    const type = getPreviewType(file.FileName);
    if (!type) return;
    previewRequest?.abort();
    if (previewUrl) URL.revokeObjectURL(previewUrl);
    previewUrl = null;
    const request = new AbortController();
    previewRequest = request;
    previewTrigger = document.activeElement;
    const body = document.getElementById("filePreviewBody");
    document.getElementById("filePreviewTitle").textContent = file.FileName;
    body.textContent = "Loading preview…";
    previewOpen = true;
    document.getElementById("filePreviewContent").hidden = false;
    syncFilePreviewLayout();
    if (file.Size > previewMaxBytes) {
        body.textContent = "This file is too large to preview (20 MB limit). Download it to view it.";
        return;
    }
    try {
        const url = `${API_URL}/Storage/download/${file.Id}`;
        let response = await fetch(url, { headers: authHeaders(), signal: request.signal });
        if (response.status === 401 && await refreshSession(false))
            response = await fetch(url, { headers: authHeaders(), signal: request.signal });
        if (!response.ok) throw new Error("Download failed");
        const blob = await response.blob();
        if (request.signal.aborted) return;
        if (blob.size > previewMaxBytes) {
            body.textContent = "This file is too large to preview (20 MB limit). Download it to view it.";
        } else if (type === "text") {
            const text = await blob.text();
            if (request.signal.aborted) return;
            const pre = document.createElement("pre");
            pre.textContent = text;
            body.replaceChildren(pre);
        } else {
            previewUrl = URL.createObjectURL(new Blob([blob], { type }));
            const image = document.createElement("img");
            image.alt = file.FileName;
            image.onerror = () => { body.textContent = "This image could not be displayed."; };
            image.src = previewUrl;
            body.replaceChildren(image);
        }
    } catch (error) {
        if (!request.signal.aborted) body.textContent = "Preview could not be loaded. Please try again.";
    }
}

function fileActions(f) {
    const items = [
        { label: "Download", run: () => downloadFile(f.Id) },
        { label: "Share", run: () => openShareModal(f.Id, f.FileName) },
        { label: "Collections", run: () => openFileCollections(f.Id) }
    ];
    // Inside a collection, files can be taken out of it (the file itself stays).
    const memberships = Array.isArray(f.Collections) ? f.Collections : [];
    const here = memberships.find(c => c.Id === activeCollectionId);
    if (here && here.CanUnlink) {
        items.push({ label: "Remove from collection", title: "Take the file out of this collection; it is not deleted",
            run: () => unlinkFile(activeCollectionId, f.Id) });
    }
    // Deleting needs the uploader or a remove right on one of the file's collections.
    if (f.CanDelete === true) items.push({ label: "Delete", danger: true, run: () => deleteFile(f.Id) });
    return items;
}

// ─── Action menus ─────────────────────────────────────────────────────────────
// One floating menu serves every file row and collection. It opens from a ⋯ button or a right click,
// and closes on a choice, a click elsewhere, Escape, scrolling or resizing.

const DOTS_ICON = '<svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="3" cy="8" r="1.6" /><circle cx="8" cy="8" r="1.6" /><circle cx="13" cy="8" r="1.6" /></svg>';
let menuTrigger = null;

function menuIsOpen() {
    const menu = document.getElementById("actionMenu");
    return Boolean(menu) && !menu.classList.contains("view-hidden");
}

// Adds a ⋯ button to `container` and a right-click handler to `row`; both open the actions getItems() returns.
function attachActionMenu(row, container, label, getItems) {
    const trigger = document.createElement("button");
    trigger.type = "button";
    trigger.className = "icon-btn menu-trigger";
    trigger.setAttribute("aria-label", label);
    trigger.setAttribute("aria-haspopup", "menu");
    trigger.setAttribute("aria-expanded", "false");
    trigger.innerHTML = DOTS_ICON;
    trigger.addEventListener("click", () => toggleActionMenu(trigger, getItems));
    container.appendChild(trigger);
    row.addEventListener("contextmenu", e => {
        e.preventDefault();
        openActionMenu(getItems(), trigger, { x: e.clientX, y: e.clientY });
    });
    return trigger;
}

function toggleActionMenu(trigger, getItems) {
    if (menuIsOpen() && menuTrigger === trigger) closeActionMenu(true);
    else openActionMenu(getItems(), trigger);
}

// Opens the menu under `trigger`, or at `point` (a right click).
function openActionMenu(items, trigger, point) {
    const menu = document.getElementById("actionMenu");
    if (!menu || items.length === 0) return;
    closeActionMenu(false);
    menu.innerHTML = "";
    items.forEach(item => {
        const button = document.createElement("button");
        button.type = "button";
        button.className = "menu-item";
        button.setAttribute("role", "menuitem");
        if (item.danger) button.dataset.tone = "danger";
        if (item.title) button.title = item.title;
        button.textContent = item.label;
        button.addEventListener("click", () => { closeActionMenu(false); item.run(); });
        menu.appendChild(button);
    });
    menuTrigger = trigger || null;
    menuTrigger?.setAttribute("aria-expanded", "true");
    setViewVisible(menu, true);

    // Keep the whole menu on screen: flip above or to the left when there is no room.
    const width = menu.offsetWidth || 0, height = menu.offsetHeight || 0, gap = 6, margin = 8;
    let x, y;
    if (point) {
        x = point.x; y = point.y;
    } else {
        const rect = trigger.getBoundingClientRect();
        x = rect.right - width;
        y = rect.bottom + gap;
        if (y + height > window.innerHeight - margin) y = rect.top - height - gap;
    }
    if (x + width > window.innerWidth - margin) x = window.innerWidth - margin - width;
    if (y + height > window.innerHeight - margin) y = window.innerHeight - margin - height;
    menu.style.left = `${Math.max(margin, x)}px`;
    menu.style.top = `${Math.max(margin, y)}px`;
    menu.querySelector(".menu-item")?.focus();
}

function closeActionMenu(restoreFocus) {
    const menu = document.getElementById("actionMenu");
    if (!menu || !menuIsOpen()) return;
    setViewVisible(menu, false);
    menuTrigger?.setAttribute("aria-expanded", "false");
    if (restoreFocus) menuTrigger?.focus();
    menuTrigger = null;
}

function setupActionMenuEvents() {
    const menu = document.getElementById("actionMenu");
    document.addEventListener("click", e => {
        if (!menuIsOpen() || menu.contains(e.target) || (menuTrigger && menuTrigger.contains(e.target))) return;
        closeActionMenu(false);
    });
    // A right click that opened a menu was already handled; any other closes the open one.
    document.addEventListener("contextmenu", e => { if (!e.defaultPrevented) closeActionMenu(false); });
    document.addEventListener("keydown", e => {
        if (!menuIsOpen()) return;
        if (e.key === "Escape" || e.key === "Tab") {
            if (e.key === "Escape") e.preventDefault();
            closeActionMenu(e.key === "Escape");
            return;
        }
        if (e.key !== "ArrowDown" && e.key !== "ArrowUp" && e.key !== "Home" && e.key !== "End") return;
        e.preventDefault();
        const items = Array.from(menu.querySelectorAll(".menu-item"));
        const current = items.indexOf(document.activeElement);
        const next = e.key === "Home" ? 0 : e.key === "End" ? items.length - 1
            : (current + (e.key === "ArrowDown" ? 1 : -1) + items.length) % items.length;
        items[next]?.focus();
    });
    window.addEventListener("resize", () => closeActionMenu(false));
    window.addEventListener("scroll", () => closeActionMenu(false), true);
}

// The warning shown before deleting a file that other people can reach; empty when nobody else is affected.
function deletionWarning(fileName, impact) {
    const named = Array.isArray(impact?.sharedCollections) ? impact.sharedCollections : [];
    const hidden = impact?.otherSharedCollections || 0;
    const links = impact?.activeShareLinks || 0;
    if (named.length === 0 && hidden === 0 && links === 0) return "";
    const lines = [`Delete "${fileName}" for everyone? This cannot be undone.`];
    if (named.length > 0 || hidden > 0) {
        const others = hidden > 0 ? `${named.length > 0 ? " and " : ""}${hidden} other collection${hidden === 1 ? "" : "s"}` : "";
        lines.push(`Other people can reach it through ${named.map(n => `"${n}"`).join(", ")}${others}. It will disappear from all of them.`);
    }
    if (links > 0) lines.push(`${links} active share link${links === 1 ? "" : "s"} to it will stop working.`);
    return lines.join("\n\n");
}

async function deleteFile(fileId) {
    if (!(await ensureAuthenticatedForAction())) return;

    const impactResponse = await fetch(`${API_URL}/Storage/${fileId}/deletion-impact`, { method: "GET", headers: authHeaders() });
    if (impactResponse.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
    if (impactResponse.status === 404) { show404View(); return; }
    if (impactResponse.status === 403) {
        const body = await readJsonSafe(impactResponse);
        alert(normalizeErrorMessage(body, "You are not allowed to delete this file."));
        return;
    }
    if (!impactResponse.ok) { alert("Could not check who else uses this file. Please try again."); return; }
    const warning = deletionWarning(files.get(fileId)?.FileName || "this file", await readJsonSafe(impactResponse));
    if (warning && !confirm(warning)) return;

    const response = await fetch(`${API_URL}/Storage/${fileId}`, { method: "DELETE", headers: authHeaders() });

    if (response.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
    if (response.status === 404) { show404View(); return; }
    if (response.status === 403) {
        const body = await readJsonSafe(response);
        alert(normalizeErrorMessage(body, "You are not allowed to delete this file."));
        return;
    }
    if (response.ok) reloadAll(); else show404View();
}

async function downloadFile(fileId) {
    if (!(await ensureAuthenticatedForAction())) return;
    // Navigate directly — browser streams the response, shows save dialog immediately,
    // and displays native download progress. Token passed as query param since
    // browser navigation cannot set Authorization headers.
    window.location.href = `${API_URL}/Storage/download/${fileId}?token=${encodeURIComponent(authState.accessToken)}`;
}

const PAGE_SIZE = 50;

// pageCount is the number of files on the page, or null while it is loading.
function renderPager(page, pageCount) {
    const indicator = document.getElementById("pageIndicator");
    if (indicator) indicator.textContent = `Page ${page}`;
    const prev = document.getElementById("prevPageButton");
    if (prev) prev.disabled = page <= 1;
    const next = document.getElementById("nextPageButton");
    if (next) next.disabled = pageCount !== null && pageCount < PAGE_SIZE;
    const pager = indicator && indicator.parentElement;
    if (pager) setViewVisible(pager, !(page === 1 && pageCount !== null && pageCount < PAGE_SIZE));
}

async function nextPage() {
    if (!(await ensureAuthenticatedForAction())) return;
    currentPage++;
    loadFiles(currentPage);
}

async function prevPage() {
    if (!(await ensureAuthenticatedForAction())) return;
    currentPage = Math.max(1, currentPage - 1);
    loadFiles(currentPage);
}

// ─── Search, filters and sort ─────────────────────────────────────────────────
// GET /api/files (files API contract v1). On the main page a search or filter covers every file the user
// can open (scope=all) and a sort alone keeps Unsorted; inside a collection the scope is always that
// collection. Results come in pages of 50 behind a cursor ("Load more"). The state lives in the address
// (collection, q, type, from, to, sort, order), so reloading and Back restore it.

// The plain list (nothing searched, filtered or sorted) stays as it was, by the owner's decision:
// GET /Storage/{page}, upload order (Id ascending) and the pager. Clearing everything returns to it.
const SEARCH_DEBOUNCE_MS = 300;
const FILE_TYPE_LABELS = { image: "Images", video: "Videos", audio: "Audio", document: "Documents",
    spreadsheet: "Spreadsheets", presentation: "Presentations", archive: "Archives", other: "Other" };
const SORT_DEFAULT_ORDER = { uploaded: "desc", name: "asc", size: "desc", type: "asc" };

// q is normalized; types are type ids; from and to are local dates (yyyy-mm-dd), both inclusive.
// sort "" is the default order; order "" is the sort's own default direction.
const listQuery = { q: "", types: [], from: "", to: "", sort: "", order: "" };
let listRequest = null;
let nextCursor = null;
let fileTypeCatalog = null;
let fileTypesLoading = false;
let searchInputVersion = 0;
// "Custom range" stays chosen while its dates are still empty.
let customRangeOpen = false;

const DATE_PATTERN = /^\d{4}-\d{2}-\d{2}$/;

// Starts a list request and makes any earlier one stale, so a late answer is never drawn.
function startListRequest() {
    listRequest?.abort();
    listRequest = new AbortController();
    return listRequest;
}

// The server rejects control characters, so they count as spaces here.
function normalizeSearch(value) {
    return String(value || "").normalize("NFC").replace(/\p{Cc}/gu, " ").replace(/\s+/g, " ").trim();
}

function listFiltersActive() {
    return listQuery.q !== "" || listQuery.types.length > 0 || listQuery.from !== "" || listQuery.to !== "";
}

function listUsesFilesApi() {
    return listFiltersActive() || listQuery.sort !== "";
}

function effectiveOrder() {
    return listQuery.order || SORT_DEFAULT_ORDER[listQuery.sort || "uploaded"];
}

function toDateString(date) {
    const pad = n => String(n).padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

// Local midnight at the start of a yyyy-mm-dd day, `days` later.
function localMidnight(dateString, days = 0) {
    const [year, month, day] = dateString.split("-").map(Number);
    return new Date(year, month - 1, day + days);
}

function periodRange(period) {
    const back = { today: 0, "7d": 6, "30d": 29 }[period];
    if (back === undefined) return null;
    const today = toDateString(new Date());
    return { from: toDateString(localMidnight(today, -back)), to: today };
}

function periodOf(from, to) {
    if (!from && !to) return "";
    const preset = ["today", "7d", "30d"].find(p => { const r = periodRange(p); return r.from === from && r.to === to; });
    return preset || "custom";
}

// Days run from local midnight to local midnight; the server gets UTC instants, the end exclusive.
function filesApiParams(cursor) {
    const params = new URLSearchParams();
    if (activeCollectionId !== null) {
        params.set("scope", "collection");
        params.set("collectionId", String(activeCollectionId));
    } else {
        params.set("scope", listFiltersActive() ? "all" : "unsorted");
    }
    if (listQuery.q) params.set("q", listQuery.q);
    if (listQuery.types.length > 0) params.set("type", listQuery.types.join(","));
    if (listQuery.from) params.set("uploadedFrom", localMidnight(listQuery.from).toISOString());
    if (listQuery.to) params.set("uploadedTo", localMidnight(listQuery.to, 1).toISOString());
    if (listQuery.sort) {
        params.set("sort", listQuery.sort);
        params.set("order", effectiveOrder());
    }
    if (cursor) params.set("cursor", cursor);
    return params;
}

// Items from GET /api/files are camelCase; the rest of the page works with the /Storage shape.
function fromFilesApi(item) {
    const memberships = Array.isArray(item.collections) ? item.collections : [];
    return { Id: item.id, FileName: String(item.fileName ?? ""), Size: item.size, IsOwner: item.isOwner, CanDelete: item.canDelete,
        UploadedAt: item.uploadedAt ?? null,
        Collections: memberships.map(c => ({ Id: c.id, Name: c.name, CanOpen: c.canOpen, CanUnlink: c.canUnlink })) };
}

function showListMessage(message) {
    const empty = document.getElementById("filesEmpty");
    if (!empty) return;
    empty.textContent = message;
    setViewVisible(empty, Boolean(message));
}

function renderLoadMore(loading) {
    const button = document.getElementById("loadMoreButton");
    setViewVisible(document.getElementById("loadMoreRow"), listUsesFilesApi() && nextCursor !== null);
    if (!button) return;
    button.disabled = Boolean(loading);
    button.textContent = loading ? "Loading…" : "Load more";
}

// Loads the first page of results, or with `append` the next one after the last cursor.
async function loadFileResults(append = false, retried = false) {
    const list = document.getElementById("fileList");
    if (!list) return;
    const request = startListRequest();
    const cursor = append ? nextCursor : null;
    const pager = document.getElementById("pageIndicator")?.parentElement;
    if (pager) setViewVisible(pager, false);
    if (append) {
        renderLoadMore(true);
    } else {
        list.innerHTML = "";
        nextCursor = null;
        renderLoadMore(false);
        showListMessage("");
    }

    const url = `${API_URL}/api/files?${filesApiParams(cursor)}`;
    let response;
    try {
        response = await fetch(url, { method: "GET", headers: authHeaders(), signal: request.signal });
        if (response.status === 401 && !request.signal.aborted) {
            if (!(await refreshSession(false))) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
            if (request.signal.aborted) return;
            response = await fetch(url, { method: "GET", headers: authHeaders(), signal: request.signal });
            if (response.status === 401 && !request.signal.aborted) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
        }
    } catch {
        if (request.signal.aborted) return;
        renderLoadMore(false);
        showListMessage("Files could not be loaded. Please try again.");
        return;
    }
    if (request.signal.aborted) return;

    if (response.status === 404 && activeCollectionId !== null) {
        // The collection was deleted or access to it was revoked: back to the main page, keeping the search.
        leaveMissingCollection();
        return;
    }
    const body = await readJsonSafe(response);
    if (request.signal.aborted) return;
    // A cursor from before a change of data or query: start again from the first page, once.
    if (response.status === 400 && cursor && !retried && (body?.code === "invalid_cursor" || body?.code === "cursor_mismatch")) {
        loadFileResults(false, true);
        return;
    }
    if (!response.ok || !body || !Array.isArray(body.items)) {
        renderLoadMore(false);
        showListMessage(response.status === 400 ? "Invalid search." : "Files could not be loaded. Please try again.");
        return;
    }

    body.items.forEach(item => list.appendChild(renderFileRow(fromFilesApi(item), true)));
    nextCursor = body.hasMore === true && typeof body.nextCursor === "string" ? body.nextCursor : null;
    renderLoadMore(false);
    if (!append && body.items.length === 0) showListMessage(listFiltersActive() ? "No files match." : emptyListText());
    else showListMessage("");
}

function loadMoreFiles() {
    const button = document.getElementById("loadMoreButton");
    if (!nextCursor || button?.disabled) return;
    loadFileResults(true);
}

// ─── List state in the address ───

function listStateSearch() {
    const params = new URLSearchParams();
    if (activeCollectionId !== null) params.set("collection", String(activeCollectionId));
    if (listQuery.q) params.set("q", listQuery.q);
    if (listQuery.types.length > 0) params.set("type", listQuery.types.join(","));
    if (listQuery.from) params.set("from", listQuery.from);
    if (listQuery.to) params.set("to", listQuery.to);
    if (listQuery.sort) params.set("sort", listQuery.sort);
    if (listQuery.sort && listQuery.order) params.set("order", listQuery.order);
    const search = params.toString();
    return search ? `?${search}` : "";
}

function saveListState(replace) {
    const search = listStateSearch();
    if (search === (window.location.search || "")) return;
    try {
        window.history[replace ? "replaceState" : "pushState"](null, "", search || window.location.pathname);
    } catch { /* history unavailable */ }
}

// Reads the list state from an address; anything unknown or malformed is left out.
function applyListState(search) {
    const params = new URLSearchParams(search || "");
    const value = name => (params.get(name) || "").trim();
    const collection = value("collection");
    activeCollectionId = /^[1-9]\d{0,9}$/.test(collection) ? parseInt(collection, 10) : null;
    const types = value("type").split(",").map(t => t.trim());
    const sort = value("sort");
    const order = value("order");
    listQuery.q = normalizeSearch(value("q")).slice(0, 200);
    listQuery.types = Object.keys(FILE_TYPE_LABELS).filter(t => types.includes(t));
    listQuery.from = DATE_PATTERN.test(value("from")) ? value("from") : "";
    listQuery.to = DATE_PATTERN.test(value("to")) ? value("to") : "";
    listQuery.sort = sort in SORT_DEFAULT_ORDER ? sort : "";
    listQuery.order = listQuery.sort && (order === "asc" || order === "desc") && order !== SORT_DEFAULT_ORDER[listQuery.sort] ? order : "";
    customRangeOpen = periodOf(listQuery.from, listQuery.to) === "custom";
    currentPage = 1;
    nextCursor = null;
    searchInputVersion++;
    const input = document.getElementById("fileSearchInput");
    if (input) input.value = listQuery.q;
    renderListControls();
}

// Applies a change to the search, filters or sort; any real change starts the list again from the top.
function updateListQuery(changes) {
    const before = JSON.stringify(listQuery);
    Object.assign(listQuery, changes);
    if (changes.sort !== undefined && changes.order === undefined) listQuery.order = "";
    renderListControls();
    if (JSON.stringify(listQuery) === before) return;
    saveListState(false);
    currentPage = 1;
    nextCursor = null;
    loadCurrentPage();
}

function clearListFilters() {
    customRangeOpen = false;
    searchInputVersion++;
    const input = document.getElementById("fileSearchInput");
    if (input) input.value = "";
    updateListQuery({ q: "", types: [], from: "", to: "" });
}

// Opens a collection, or the main page for null. The sort carries over; the search and filters do not.
function openListScope(collectionId) {
    activeCollectionId = collectionId;
    Object.assign(listQuery, { q: "", types: [], from: "", to: "" });
    customRangeOpen = false;
    searchInputVersion++;
    const input = document.getElementById("fileSearchInput");
    if (input) input.value = "";
    currentPage = 1;
    nextCursor = null;
    renderListControls();
    saveListState(false);
}

// The open collection was deleted or access to it was revoked: back to the main page, keeping the search.
function leaveMissingCollection() {
    activeCollectionId = null;
    currentPage = 1;
    nextCursor = null;
    renderCollections();
    saveListState(true);
    loadCurrentPage();
}

// The icons above the list and the field each one opens; at most one is open, and closing keeps its value.
const TOOL_PANELS = { searchToggle: "searchPanel", typeToggle: "typePanel", dateToggle: "datePanel", sortToggle: "sortPanel" };
const PERIOD_LABELS = { today: "Today", "7d": "Last 7 days", "30d": "Last 30 days" };
const SORT_LABELS = { uploaded: "Upload date", name: "Name", size: "Size", type: "Type" };
let openToolPanel = null;

// Opens the field of one icon (toggleId), or closes them all for null.
function setToolPanel(toggleId, restoreFocus) {
    const previous = openToolPanel;
    openToolPanel = toggleId;
    Object.entries(TOOL_PANELS).forEach(([toggle, panel]) => {
        document.getElementById(toggle)?.setAttribute("aria-expanded", String(toggle === toggleId));
        setViewVisible(document.getElementById(panel), toggle === toggleId);
    });
    if (toggleId === "typeToggle") loadFileTypes();
    const panel = toggleId && document.getElementById(TOOL_PANELS[toggleId]);
    if (panel) (panel.querySelector("select") || panel.querySelector("input"))?.focus();
    else if (restoreFocus && previous) document.getElementById(previous)?.focus();
}

// Each icon is marked while its filter or sort is in use, and says so in its name.
function renderToolIcons() {
    const period = periodOf(listQuery.from, listQuery.to);
    const states = {
        searchToggle: ["Search by name", listQuery.q && `"${listQuery.q}"`],
        typeToggle: ["Filter by type", listQuery.types.map(typeLabel).join(", ")],
        dateToggle: ["Filter by upload date", period && (PERIOD_LABELS[period] || `${listQuery.from || "…"} to ${listQuery.to || "…"}`)],
        sortToggle: ["Sort", listQuery.sort && `${SORT_LABELS[listQuery.sort]}, ${effectiveOrder() === "asc" ? "ascending" : "descending"}`]
    };
    Object.entries(states).forEach(([id, [name, detail]]) => {
        const toggle = document.getElementById(id);
        if (!toggle) return;
        toggle.classList.toggle("is-active", Boolean(detail));
        const label = detail ? `${name}: ${detail}` : name;
        toggle.setAttribute("aria-label", label);
        toggle.title = label;
    });
}

function typeLabel(type) {
    return FILE_TYPE_LABELS[type] || type.charAt(0).toUpperCase() + type.slice(1);
}

function renderListControls() {
    const typeSummary = document.getElementById("typeFilterSummary");
    if (typeSummary) {
        typeSummary.textContent = listQuery.types.length === 0 ? "All types"
            : listQuery.types.length === 1 ? typeLabel(listQuery.types[0]) : `${listQuery.types.length} types`;
    }
    document.getElementById("typeFilterOptions")?.querySelectorAll("input").forEach(box => {
        box.checked = listQuery.types.includes(box.value);
    });
    const period = customRangeOpen ? "custom" : periodOf(listQuery.from, listQuery.to);
    const periodSelect = document.getElementById("periodSelect");
    if (periodSelect) periodSelect.value = period;
    setViewVisible(document.getElementById("customRange"), period === "custom");
    const fromInput = document.getElementById("fromDateInput");
    const toInput = document.getElementById("toDateInput");
    if (fromInput) { fromInput.value = listQuery.from; fromInput.max = listQuery.to; }
    if (toInput) { toInput.value = listQuery.to; toInput.min = listQuery.from; }

    const sortSelect = document.getElementById("sortSelect");
    if (sortSelect) sortSelect.value = listQuery.sort;
    const orderButton = document.getElementById("sortOrderButton");
    if (orderButton) {
        const ascending = effectiveOrder() === "asc";
        orderButton.disabled = listQuery.sort === "";
        orderButton.dataset.order = listQuery.sort ? effectiveOrder() : "";
        const label = listQuery.sort === "" ? "Sort direction" : ascending ? "Ascending, switch to descending" : "Descending, switch to ascending";
        orderButton.setAttribute("aria-label", label);
        orderButton.title = label;
    }
    renderToolIcons();
    renderSearchSummary();
}

function renderSearchSummary() {
    const active = listFiltersActive();
    setViewVisible(document.getElementById("searchSummary"), active);
    const text = document.getElementById("searchSummaryText");
    if (!text) return;
    const collection = activeCollection();
    text.textContent = !active ? ""
        : activeCollectionId === null ? "Search results in all your files"
        : `Search results in ${collection ? collection.name : "this collection"}`;
}

// The type choices come from the server, the first time the filter is opened.
async function loadFileTypes() {
    if (fileTypeCatalog || fileTypesLoading) return;
    const panel = document.getElementById("typeFilterOptions");
    fileTypesLoading = true;
    if (panel) panel.textContent = "Loading…";
    const response = await sendJson("GET", "/api/files/types");
    fileTypesLoading = false;
    const data = response && response.ok ? await readJsonSafe(response) : null;
    if (!data || !Array.isArray(data.categories)) {
        if (panel) panel.textContent = "File types could not be loaded.";
        return;
    }
    fileTypeCatalog = data.categories.filter(c => c && typeof c.type === "string");
    renderTypeOptions();
}

function renderTypeOptions() {
    const panel = document.getElementById("typeFilterOptions");
    if (!panel || !fileTypeCatalog) return;
    panel.replaceChildren();
    fileTypeCatalog.forEach(category => {
        const field = document.createElement("label");
        field.className = "checkbox-field";
        const box = document.createElement("input");
        box.type = "checkbox";
        box.value = category.type;
        box.checked = listQuery.types.includes(category.type);
        box.addEventListener("change", () => {
            const chosen = Array.from(panel.querySelectorAll("input")).filter(b => b.checked).map(b => b.value);
            updateListQuery({ types: fileTypeCatalog.map(c => c.type).filter(t => chosen.includes(t)) });
        });
        const text = document.createElement("span");
        text.textContent = typeLabel(category.type);
        const extensions = Array.isArray(category.extensions) ? category.extensions : [];
        if (extensions.length > 0) field.title = extensions.map(e => `.${e}`).join(" ");
        field.append(box, text);
        panel.appendChild(field);
    });
}

function setupListControls() {
    const input = document.getElementById("fileSearchInput");
    input?.addEventListener("input", () => {
        const version = ++searchInputVersion;
        setTimeout(() => {
            if (version === searchInputVersion) updateListQuery({ q: normalizeSearch(input.value) });
        }, SEARCH_DEBOUNCE_MS);
    });
    input?.addEventListener("keydown", e => {
        if (e.key !== "Enter") return;
        e.preventDefault();
        searchInputVersion++;
        updateListQuery({ q: normalizeSearch(input.value) });
    });

    Object.keys(TOOL_PANELS).forEach(id => document.getElementById(id)?.addEventListener("click", () =>
        setToolPanel(openToolPanel === id ? null : id, true)));
    // Escape closes the open field and returns to its icon; an open action menu takes Escape first.
    document.addEventListener("keydown", e => {
        if (e.key !== "Escape" || !openToolPanel || e.defaultPrevented || menuIsOpen()) return;
        e.preventDefault();
        setToolPanel(null, true);
    });

    document.getElementById("periodSelect")?.addEventListener("change", e => {
        const period = e.target.value;
        customRangeOpen = period === "custom";
        if (customRangeOpen) {
            renderListControls();
            document.getElementById("fromDateInput")?.focus();
            return;
        }
        updateListQuery(periodRange(period) || { from: "", to: "" });
    });
    const readDates = () => {
        const from = document.getElementById("fromDateInput").value;
        const to = document.getElementById("toDateInput").value;
        updateListQuery({ from: DATE_PATTERN.test(from) ? from : "", to: DATE_PATTERN.test(to) ? to : "" });
    };
    document.getElementById("fromDateInput")?.addEventListener("change", readDates);
    document.getElementById("toDateInput")?.addEventListener("change", readDates);

    document.getElementById("sortSelect")?.addEventListener("change", e => updateListQuery({ sort: e.target.value }));
    document.getElementById("sortOrderButton")?.addEventListener("click", () => {
        if (!listQuery.sort) return;
        const next = effectiveOrder() === "asc" ? "desc" : "asc";
        updateListQuery({ order: next === SORT_DEFAULT_ORDER[listQuery.sort] ? "" : next });
    });
    document.getElementById("clearFiltersButton")?.addEventListener("click", clearListFilters);
    document.getElementById("loadMoreButton")?.addEventListener("click", loadMoreFiles);

    window.addEventListener("popstate", () => {
        const previous = activeCollectionId;
        applyListState(window.location.search);
        if (activeCollectionId !== null && activeCollectionId !== previous) markCollectionSeen(activeCollectionId);
        renderCollections();
        if (appContainer && !appContainer.classList.contains("view-hidden")) loadCurrentPage();
    });
}

// ─── Collections ──────────────────────────────────────────────────────────────

function activeCollection() {
    return activeCollectionId === null ? null : collections.find(c => c.id === activeCollectionId) || null;
}

// Sends a JSON request with the access token; signs out on 401. Returns the response, or null when signed out.
async function sendJson(method, path, body) {
    if (!(await ensureAuthenticatedForAction())) return null;
    const headers = authHeaders(body === undefined ? {} : { "Content-Type": "application/json" });
    const response = await fetch(`${API_URL}${path}`,
        { method, headers, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
    if (response.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return null; }
    return response;
}

// ─── New files in a collection ────────────────────────────────────────────────
// This browser remembers how many files each collection had when the user last saw it (per user, in
// localStorage). A collection that has more now gets a dot, until it is opened. A collection seen for the first
// time is taken as seen; one that shrank is remembered smaller, so files added after that still count.

function seenKey() { return `bitnest.seen.${authState.userId}`; }

function readSeenCounts() {
    try {
        const value = JSON.parse(window.localStorage.getItem(seenKey()) || "{}");
        return value && typeof value === "object" ? value : {};
    } catch { return {}; }
}

function writeSeenCounts(seen) {
    try { window.localStorage.setItem(seenKey(), JSON.stringify(seen)); } catch { /* storage full or disabled */ }
}

// Brings the remembered counts up to date with the collection list just loaded.
function updateSeenCounts() {
    const previous = readSeenCounts();
    const seen = {};
    collections.forEach(c => {
        if (typeof c.fileCount !== "number") return;
        const known = previous[c.id];
        seen[c.id] = typeof known !== "number" || c.id === activeCollectionId || c.fileCount < known ? c.fileCount : known;
    });
    writeSeenCounts(seen);
}

function markCollectionSeen(collectionId) {
    const collection = collections.find(c => c.id === collectionId);
    if (!collection || typeof collection.fileCount !== "number") return;
    const seen = readSeenCounts();
    seen[collectionId] = collection.fileCount;
    writeSeenCounts(seen);
}

// The user's own additions are not news to them.
function countOwnAddition(collectionId) {
    const seen = readSeenCounts();
    if (typeof seen[collectionId] === "number") {
        seen[collectionId] += 1;
        writeSeenCounts(seen);
    }
}

function hasNewFiles(collection) {
    const known = readSeenCounts()[collection.id];
    return typeof collection.fileCount === "number" && typeof known === "number" && collection.fileCount > known;
}

async function loadCollections() {
    const response = await fetch(`${API_URL}/api/collections`, { method: "GET", headers: authHeaders() });
    if (!response.ok) return;
    const data = await readJsonSafe(response);
    if (!Array.isArray(data)) return;
    collections = data;
    updateSeenCounts();
    if (activeCollectionId !== null && !activeCollection()) {
        // Deleted, or access revoked, since it was opened.
        leaveMissingCollection();
        return;
    }
    renderCollections();
}

function describeRights(c) {
    if (c.isCreator) {
        return c.memberCount > 0 ? `Shared with ${c.memberCount} ${c.memberCount === 1 ? "person" : "people"}` : "Only you";
    }
    const rights = [c.canViewDownload && "view and download", c.canAdd && "add files", c.canRemove && "remove files"].filter(Boolean);
    return `Created by ${c.createdBy}. You can ${rights.join(", ")}.`;
}

// Only the creator manages a collection; for anyone else there is nothing to put in its menu.
function collectionActions(c) {
    if (!c || !c.isCreator) return [];
    return [
        { label: "Members", run: () => openMembers(c) },
        { label: "Rename", run: () => openCollectionNameModal(c) },
        { label: "Delete collection", danger: true, run: () => deleteCollection(c) }
    ];
}

function renderCollections() {
    const bar = document.getElementById("collectionBar");
    if (bar) {
        bar.innerHTML = "";
        const item = (label, id, count, collection) => {
            const li = document.createElement("li");
            li.className = "collection-item";
            const button = document.createElement("button");
            button.type = "button";
            button.className = "collection-tab";
            button.setAttribute("aria-pressed", String(activeCollectionId === id));
            const name = document.createElement("span");
            name.className = "collection-name";
            name.textContent = label;
            name.title = label;
            button.appendChild(name);
            if (collection && hasNewFiles(collection)) {
                const dot = document.createElement("span");
                dot.className = "new-dot";
                dot.title = "New files since you last opened it";
                const text = document.createElement("span");
                text.className = "sr-only";
                text.textContent = "New files";
                dot.appendChild(text);
                button.appendChild(dot);
            }
            if (typeof count === "number") {
                const badge = document.createElement("span");
                badge.className = "collection-count";
                badge.textContent = String(count);
                button.appendChild(badge);
            }
            button.addEventListener("click", () => selectCollection(id));
            li.appendChild(button);
            if (collectionActions(collection).length > 0)
                attachActionMenu(li, li, `Actions for ${label}`, () => collectionActions(collection));
            if (collection) makeCollectionDropTarget(li, collection);
            bar.appendChild(li);
        };
        item("Unsorted", null);
        // Collections the user may only add to or remove from cannot be opened; they appear in the file dialog.
        collections.filter(c => c.canViewDownload).forEach(c => item(c.name, c.id, c.fileCount, c));
    }

    const active = activeCollection();
    if (dragState) markDropTargets();
    setViewVisible(document.getElementById("collectionHeader"), active !== null);
    if (active) {
        document.getElementById("collectionTitle").textContent = active.name;
        document.getElementById("collectionMeta").textContent = describeRights(active);
        setViewVisible(document.getElementById("collectionMenuButton"), active.isCreator);
        // Public links: a download link shares what the user can see; an upload link needs the add right.
        const downloadLink = document.getElementById("collectionDownloadLinkButton");
        downloadLink.disabled = active.fileCount === 0;
        downloadLink.title = active.fileCount === 0 ? "The collection is empty: there is nothing to share" : "Public download link";
        setViewVisible(document.getElementById("collectionUploadLinkButton"), active.canAdd);
    }
    // Uploading into a collection needs the add right on it.
    setViewVisible(dropZone, active === null || active.canAdd);
    renderStorageUsage();
    renderSearchSummary();
}

async function selectCollection(collectionId) {
    if (!(await ensureAuthenticatedForAction())) return;
    openListScope(collectionId);
    if (collectionId !== null) markCollectionSeen(collectionId);
    renderCollections();
    loadCurrentPage();
}

// Create and rename share one small dialog.
let collectionNameTarget = null;

function openCollectionNameModal(collection) {
    collectionNameTarget = collection;
    document.getElementById("collectionNameTitle").textContent = collection ? "Rename collection" : "New collection";
    document.getElementById("collectionNameInput").value = collection ? collection.name : "";
    setModalError("collectionNameError", "");
    document.getElementById("collectionNameModal").style.display = "flex";
    document.getElementById("collectionNameInput").focus();
}

function setModalError(id, message) {
    const el = document.getElementById(id);
    if (!el) return;
    el.textContent = message;
    el.classList.toggle("hidden", !message);
}

async function saveCollectionName() {
    const name = document.getElementById("collectionNameInput").value.trim();
    if (!name) { setModalError("collectionNameError", "Give the collection a name."); return; }
    const target = collectionNameTarget;
    const response = target
        ? await sendJson("PATCH", `/api/collections/${target.id}`, { name })
        : await sendJson("POST", "/api/collections", { name });
    if (!response) return;
    if (!response.ok) {
        setModalError("collectionNameError", normalizeErrorMessage(await readJsonSafe(response), "The collection could not be saved."));
        return;
    }
    document.getElementById("collectionNameModal").style.display = "none";
    if (!target) {
        const created = await readJsonSafe(response);
        if (created && typeof created.id === "number") {
            openListScope(created.id);
            loadCurrentPage();
        }
    }
    loadCollections();
}

async function deleteCollection(active) {
    if (!active) return;
    const count = active.fileCount || 0;
    const message = count > 0
        ? `Delete "${active.name}" and the ${count} file${count === 1 ? "" : "s"} in it?\n\n` +
          "The files are deleted for everyone: including files other people uploaded, and wherever else they are " +
          "(other collections, share links). This cannot be undone."
        : `Delete the empty collection "${active.name}"? No files are affected.`;
    if (!confirm(message)) return;
    const response = await sendJson("DELETE", `/api/collections/${active.id}${count > 0 ? "?confirm=true" : ""}`);
    if (!response) return;
    if (response.status === 409) {
        // Files arrived since the list was loaded.
        const body = await readJsonSafe(response);
        alert(`Files were added to "${active.name}" in the meantime (${body?.fileCount ?? "some"} now). Nothing was deleted; check them and try again.`);
        loadCollections();
        return;
    }
    if (!response.ok) { alert(normalizeErrorMessage(await readJsonSafe(response), "The collection could not be deleted.")); return; }
    if (activeCollectionId === active.id) {
        activeCollectionId = null;
        currentPage = 1;
        saveListState(true);
    }
    reloadAll();
}

async function unlinkFile(collectionId, fileId) {
    const response = await sendJson("DELETE", `/api/collections/${collectionId}/files/${fileId}`);
    if (!response) return false;
    if (!response.ok && response.status !== 404) {
        alert(normalizeErrorMessage(await readJsonSafe(response), "The file could not be taken out of the collection."));
        return false;
    }
    loadCurrentPage();
    loadCollections();
    return true;
}

// ─── A file's collections ─────────────────────────────────────────────────────

let fileCollectionsTarget = null;

function openFileCollections(fileId) {
    const file = files.get(fileId);
    if (!file) return;
    fileCollectionsTarget = fileId;
    document.getElementById("fileCollectionsFileName").textContent = file.FileName;
    setModalError("fileCollectionsError", "");

    const memberships = Array.isArray(file.Collections) ? file.Collections : [];
    const list = document.getElementById("fileCollectionsList");
    list.innerHTML = "";
    if (memberships.length === 0) {
        const li = document.createElement("li");
        li.className = "muted";
        li.textContent = "Not in any collection.";
        list.appendChild(li);
    }
    memberships.forEach(c => {
        const li = document.createElement("li");
        const name = document.createElement("span");
        name.textContent = c.Name;
        li.appendChild(name);
        if (c.CanUnlink) {
            const remove = document.createElement("button");
            remove.type = "button";
            remove.className = "ghost";
            remove.textContent = "Remove";
            remove.addEventListener("click", async () => {
                if (await unlinkFile(c.Id, fileId)) document.getElementById("fileCollectionsModal").style.display = "none";
            });
            li.appendChild(remove);
        }
        list.appendChild(li);
    });

    const select = document.getElementById("addToCollectionSelect");
    select.innerHTML = "";
    const addable = collections.filter(c => c.canAdd && !memberships.some(m => m.Id === c.id));
    addable.forEach(c => {
        const option = document.createElement("option");
        option.value = String(c.id);
        option.textContent = c.name;
        select.appendChild(option);
    });
    select.value = addable.length > 0 ? String(addable[0].id) : "";
    setViewVisible(document.getElementById("addToCollectionRow"), addable.length > 0);
    document.getElementById("fileCollectionsModal").style.display = "flex";
}

async function addFileToSelectedCollection() {
    const collectionId = parseInt(document.getElementById("addToCollectionSelect").value, 10);
    if (!fileCollectionsTarget || isNaN(collectionId)) return;
    const added = await addFileToCollection(collectionId, fileCollectionsTarget,
        message => setModalError("fileCollectionsError", message));
    if (added) document.getElementById("fileCollectionsModal").style.display = "none";
}

// Links a file into a collection; reports a failure through onError. Returns whether it worked.
async function addFileToCollection(collectionId, fileId, onError) {
    const response = await sendJson("POST", `/api/collections/${collectionId}/files`, { fileIds: [fileId] });
    if (!response) return false;
    if (!response.ok) {
        onError(normalizeErrorMessage(await readJsonSafe(response), "The file could not be added."));
        return false;
    }
    countOwnAddition(collectionId);
    loadCurrentPage();
    loadCollections();
    return true;
}

// ─── Dragging files between collections ───────────────────────────────────────
// A file row can be dropped on a collection in the sidebar to add it there. While a collection is open,
// the upload field becomes a "Remove from collection" target. Browsers hide dragged data until the drop,
// so the file being dragged is kept here; null when no file row is being dragged.

const FILE_DRAG_TYPE = "application/x-bitnest-file";
let dragState = null;

// Whether the file can be added to this collection: an add right, and not already in it.
function canDropInto(collection, file) {
    const memberships = Array.isArray(file.Collections) ? file.Collections : [];
    return collection.canAdd === true && !memberships.some(m => m.Id === collection.id);
}

// Whether the file can be taken out of the open collection.
function canRemoveFromActive(file) {
    if (activeCollectionId === null) return false;
    const memberships = Array.isArray(file.Collections) ? file.Collections : [];
    return memberships.some(m => m.Id === activeCollectionId && m.CanUnlink);
}

function makeFileDraggable(li, file) {
    li.setAttribute("draggable", "true");
    li.addEventListener("dragstart", e => {
        closeActionMenu(false);
        dragState = { file };
        if (e.dataTransfer) {
            // Both drops must be allowed here: a drop whose dropEffect is not allowed never fires.
            e.dataTransfer.effectAllowed = "linkMove";
            e.dataTransfer.setData(FILE_DRAG_TYPE, String(file.Id));
            e.dataTransfer.setData("text/plain", file.FileName);
        }
        // Chrome cancels a drag when the page moves under it during dragstart, as revealing a hidden
        // upload field would; mark the targets just after.
        setTimeout(() => {
            if (dragState?.file !== file) return;
            li.classList.add("dragging");
            markDropTargets();
        }, 0);
    });
    li.addEventListener("dragend", () => {
        li.classList.remove("dragging");
        endFileDrag();
    });
}

// Shows where the dragged file can go: collections that would take it, and the remove field.
function markDropTargets() {
    const file = dragState?.file;
    document.querySelectorAll(".collection-item").forEach(li => {
        const collection = collections.find(c => String(c.id) === li.dataset.collectionId);
        li.classList.toggle("drop-target", Boolean(file && collection && canDropInto(collection, file)));
    });
    const removing = Boolean(file) && canRemoveFromActive(file);
    if (dropZone) {
        dropZone.classList.toggle("remove-mode", removing);
        // A collection without the add right hides the upload field; it still takes a file out.
        if (removing) setViewVisible(dropZone, true);
    }
}

function endFileDrag() {
    if (!dragState) return;
    dragState = null;
    document.querySelectorAll(".collection-item").forEach(li => li.classList.remove("drop-target", "drag-over"));
    if (dropZone) {
        dropZone.classList.remove("remove-mode", "drag-over");
        const active = activeCollection();
        setViewVisible(dropZone, active === null || active.canAdd);
    }
}

function makeCollectionDropTarget(li, collection) {
    li.dataset.collectionId = String(collection.id);
    const accepts = () => dragState !== null && canDropInto(collection, dragState.file);
    li.addEventListener("dragover", e => {
        if (!accepts()) return;
        e.preventDefault();
        if (e.dataTransfer) e.dataTransfer.dropEffect = "link";
        li.classList.add("drag-over");
    });
    li.addEventListener("dragleave", e => {
        if (!li.contains(e.relatedTarget)) li.classList.remove("drag-over");
    });
    li.addEventListener("drop", e => {
        if (!accepts()) return;
        e.preventDefault();
        const file = dragState.file;
        endFileDrag();
        addFileToCollection(collection.id, file.Id,
            message => alert(`"${file.FileName}" could not be added to "${collection.name}". ${message}`));
    });
}

// ─── Members ──────────────────────────────────────────────────────────────────

const RIGHTS = [["canViewDownload", "View & download"], ["canAdd", "Add"], ["canRemove", "Remove"]];

// The collection whose members dialog is open.
let membersTarget = null;

async function openMembers(collection) {
    if (!collection || !collection.isCreator) return;
    membersTarget = collection;
    const active = collection;
    document.getElementById("membersTitle").textContent = `Members of ${active.name}`;
    document.getElementById("memberUsernameInput").value = "";
    setModalError("membersError", "");
    document.getElementById("membersModal").style.display = "flex";
    await loadMembers();
}

async function loadMembers() {
    const active = membersTarget;
    if (!active) return;
    const list = document.getElementById("membersList");
    const response = await sendJson("GET", `/api/collections/${active.id}/members`);
    if (!response) return;
    const members = response.ok ? await readJsonSafe(response) : null;
    list.innerHTML = "";
    if (!Array.isArray(members)) { setModalError("membersError", "Members could not be loaded."); return; }
    if (members.length === 0) {
        const li = document.createElement("li");
        li.className = "muted";
        li.textContent = "Nobody else has access yet.";
        list.appendChild(li);
    }
    members.forEach(member => {
        const li = document.createElement("li");
        li.className = "member-row";
        li.dataset.username = member.username;
        const name = document.createElement("span");
        name.className = "member-name";
        name.textContent = member.username;
        li.appendChild(name);
        const rights = document.createElement("div");
        rights.className = "member-rights";
        RIGHTS.forEach(([key, label]) => {
            const field = document.createElement("label");
            field.className = "checkbox-field";
            const box = document.createElement("input");
            box.type = "checkbox";
            box.className = "member-right";
            box.dataset.right = key;
            box.checked = member[key] === true;
            box.addEventListener("change", () => saveMember(member.username, li));
            const text = document.createElement("span");
            text.textContent = label;
            field.appendChild(box);
            field.appendChild(text);
            rights.appendChild(field);
        });
        li.appendChild(rights);
        const remove = document.createElement("button");
        remove.type = "button";
        remove.className = "ghost";
        remove.textContent = "Remove";
        remove.addEventListener("click", () => putMember(member.username, false, false, false));
        li.appendChild(remove);
        list.appendChild(li);
    });
}

function saveMember(username, row) {
    const value = key => Array.from(row.querySelectorAll(".member-right")).find(box => box.dataset.right === key)?.checked === true;
    return putMember(username, value("canViewDownload"), value("canAdd"), value("canRemove"));
}

async function putMember(username, canViewDownload, canAdd, canRemove) {
    const active = membersTarget;
    if (!active) return;
    setModalError("membersError", "");
    const response = await sendJson("PUT", `/api/collections/${active.id}/members/${encodeURIComponent(username)}`,
        { canViewDownload, canAdd, canRemove });
    if (!response) return;
    if (!response.ok) {
        setModalError("membersError", normalizeErrorMessage(await readJsonSafe(response), "The rights could not be saved."));
        return;
    }
    await loadMembers();
    loadCollections();
}

async function addMember() {
    const input = document.getElementById("memberUsernameInput");
    const username = input.value.trim();
    if (!username) { setModalError("membersError", "Enter a username."); return; }
    const view = document.getElementById("newMemberView").checked;
    const add = document.getElementById("newMemberAdd").checked;
    const remove = document.getElementById("newMemberRemove").checked;
    if (!view && !add && !remove) { setModalError("membersError", "Choose at least one right."); return; }
    await putMember(username, view, add, remove);
    if (document.getElementById("membersError").classList.contains("hidden")) input.value = "";
}

function setupCollectionEvents() {
    const on = (id, handler) => document.getElementById(id)?.addEventListener("click", handler);
    on("newCollectionButton", () => openCollectionNameModal(null));
    on("collectionMenuButton", () => {
        const trigger = document.getElementById("collectionMenuButton");
        toggleActionMenu(trigger, () => collectionActions(activeCollection()));
    });
    document.getElementById("collectionHeader")?.addEventListener("contextmenu", e => {
        const items = collectionActions(activeCollection());
        if (items.length === 0) return;
        e.preventDefault();
        openActionMenu(items, document.getElementById("collectionMenuButton"), { x: e.clientX, y: e.clientY });
    });
    on("saveCollectionNameBtn", saveCollectionName);
    on("cancelCollectionNameBtn", () => { document.getElementById("collectionNameModal").style.display = "none"; });
    on("addToCollectionBtn", addFileToSelectedCollection);
    on("closeFileCollectionsBtn", () => { document.getElementById("fileCollectionsModal").style.display = "none"; });
    on("addMemberBtn", addMember);
    on("closeMembersBtn", () => { document.getElementById("membersModal").style.display = "none"; });
    document.getElementById("collectionNameInput")?.addEventListener("keydown", e => {
        if (e.key === "Enter") { e.preventDefault(); saveCollectionName(); }
    });
    ["collectionNameModal", "fileCollectionsModal", "membersModal"].forEach(id => {
        const modal = document.getElementById(id);
        modal?.addEventListener("click", e => { if (e.target === modal) modal.style.display = "none"; });
    });
}

// ─── Upload ───────────────────────────────────────────────────────────────────

async function uploadFile() {
    if (!(await ensureAuthenticatedForAction())) return;

    const loader = document.getElementById("uploadIndicator");
    const progressContainer = document.getElementById("uploadProgress");
    const progressBar = document.getElementById("uploadProgressBar");
    const progressText = document.getElementById("uploadProgressText");

    if (!fileInput || !dropZone || dropZone.classList.contains("uploading")) return;

    const file = fileInput.files && fileInput.files[0];
    if (!file) return;

    // Checked again by the server; this only saves sending a file that will be refused.
    if (authState.maxUploadBytes !== null && file.size > authState.maxUploadBytes) {
        fileInput.value = "";
        alert(`This file is too large. The limit is ${formatFileSize(authState.maxUploadBytes)} per file.`);
        return;
    }
    if (authState.storageQuotaBytes !== null && authState.usedBytes + file.size > authState.storageQuotaBytes) {
        fileInput.value = "";
        alert(`Not enough space in your storage quota: ${formatFileSize(authState.usedBytes)} of ${formatFileSize(authState.storageQuotaBytes)} used.`);
        return;
    }

    const formData = new FormData();
    formData.append("formFile", file);
    if (activeCollectionId !== null) formData.append("collectionIds", String(activeCollectionId));

    dropZone.classList.add("uploading");
    if (loader) loader.style.display = "block";
    if (progressContainer) progressContainer.classList.remove("hidden");
    if (progressBar) progressBar.style.width = "0%";
    if (progressText) progressText.textContent = "Uploading...";

    const xhr = new XMLHttpRequest();
    xhr.open("POST", `${API_URL}/Storage`, true);
    if (authState.accessToken) xhr.setRequestHeader("Authorization", `Bearer ${authState.accessToken}`);

    xhr.upload.onprogress = event => {
        if (!event.lengthComputable) return;
        const percent = Math.round((event.loaded / event.total) * 100);
        if (progressBar) progressBar.style.width = `${percent}%`;
        if (progressText) progressText.textContent = `Uploading ${percent}%`;
    };

    function resetUploadState() {
        if (loader) loader.style.display = "none";
        if (dropZone) dropZone.classList.remove("uploading");
        if (fileInput) fileInput.value = "";
        if (progressContainer) progressContainer.classList.add("hidden");
        if (progressBar) progressBar.style.width = "0%";
        if (progressText) progressText.textContent = "";
    }

    xhr.onload = () => {
        resetUploadState();
        if (xhr.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
        if (xhr.status >= 200 && xhr.status < 300) { reloadAll(); return; }
        let body = null;
        try { body = JSON.parse(xhr.responseText); } catch { /* not JSON */ }
        if (xhr.status === 413 && !body) body = { message: "The file is larger than the server accepts." };
        alert(normalizeErrorMessage(body, `Upload failed (HTTP ${xhr.status}).`));
    };

    xhr.onerror = () => {
        resetUploadState();
        // Kestrel drops the connection when a body exceeds the size limit, which surfaces here.
        alert("Upload failed. The file may exceed the server's size limit, or the connection was lost.");
    };
    xhr.send(formData);
}

function onFileSelected() { setTimeout(uploadFile, 0); }

function setupDropZone() {
    if (!dropZone) return;

    dropZone.addEventListener("dragover", e => {
        // A file row from the list is not an upload: it is only accepted to take it out of the open collection.
        if (dragState && !dropZone.classList.contains("remove-mode")) return;
        e.preventDefault(); e.stopPropagation();
        if (dragState && e.dataTransfer) e.dataTransfer.dropEffect = "move";
        dropZone.classList.add("drag-over");
    });
    dropZone.addEventListener("dragleave", e => { e.preventDefault(); e.stopPropagation(); if (!dropZone.contains(e.relatedTarget)) dropZone.classList.remove("drag-over"); });
    dropZone.addEventListener("drop", e => {
        e.preventDefault(); e.stopPropagation();
        dropZone.classList.remove("drag-over");
        if (dragState) {
            const file = dragState.file;
            const removing = dropZone.classList.contains("remove-mode");
            const collectionId = activeCollectionId;
            endFileDrag();
            if (removing) unlinkFile(collectionId, file.Id);
            return;
        }
        const droppedFile = e.dataTransfer && e.dataTransfer.files[0];
        if (!droppedFile || !fileInput) return;
        const transfer = new DataTransfer();
        transfer.items.add(droppedFile);
        fileInput.files = transfer.files;
        uploadFile();
    });
}

// ─── Share modal ──────────────────────────────────────────────────────────────

// What the share dialog publishes: { fileId } for one file, or { collectionId } for a collection's files.
let shareTarget = null;

// <input type="datetime-local"> holds local wall-clock time and is read back with new Date(value), which
// parses it as local time; toISOString() would write UTC and shift the expiry by the timezone offset.
function toLocalInputValue(date) {
    const pad = n => String(n).padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

function openShareModal(fileId, fileName) {
    openShareDialog({ fileId }, "Share a download link", fileName, "");
}

// A public download link for the files in a collection as they are now.
function openCollectionShareModal(collection) {
    const count = collection.fileCount || 0;
    openShareDialog({ collectionId: collection.id }, "Public download link", collection.name,
        `Anyone with the link can download the ${count} file${count === 1 ? "" : "s"} in this collection now. ` +
        "Files added later are not included; files deleted later disappear from the link.");
}

function openShareDialog(target, title, name, note) {
    shareTarget = target;
    document.getElementById("shareModalTitle").textContent = title;
    document.getElementById("shareFileName").textContent = name;
    const noteElement = document.getElementById("shareNote");
    noteElement.textContent = note;
    setViewVisible(noteElement, Boolean(note));
    document.getElementById("shareLinkModal").style.display = "flex";
    document.getElementById("generatedLinkContainer").style.display = "none";
    setShareError("");
    resetExpiryPicker("shareExpiryPresets", "customExpiryInput");
}

// Sets an expiry field to its default, 24 hours ahead, and stops the browser offering past dates.
function resetExpiryPicker(presetsId, inputId) {
    const now = new Date();
    now.setSeconds(0, 0);
    const input = document.getElementById(inputId);
    input.min = toLocalInputValue(now);
    const defaultExpiry = new Date();
    defaultExpiry.setHours(defaultExpiry.getHours() + 24);
    input.value = toLocalInputValue(defaultExpiry);
    document.getElementById(presetsId).querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
}

function setupExpiryPresets(presetsId, inputId) {
    const presets = document.getElementById(presetsId).querySelectorAll(".preset-btn");
    presets.forEach(btn => {
        btn.addEventListener("click", () => {
            const expiry = new Date();
            if (btn.dataset.hours) expiry.setHours(expiry.getHours() + parseInt(btn.dataset.hours));
            else if (btn.dataset.days) expiry.setDate(expiry.getDate() + parseInt(btn.dataset.days));
            document.getElementById(inputId).value = toLocalInputValue(expiry);
            presets.forEach(other => other.setAttribute("aria-pressed", String(other === btn)));
        });
    });
}

// Reads an expiry field; reports a problem through setError and returns null.
function readExpiry(inputId, setError) {
    const value = document.getElementById(inputId).value;
    if (!value) { setError("Please select an expiry date."); return null; }
    const expiresAt = new Date(value);
    if (expiresAt <= new Date()) { setError("Expiry date must be in the future."); return null; }
    return expiresAt;
}

function setupCopyButton(buttonId, inputId) {
    document.getElementById(buttonId).addEventListener("click", () => {
        const input = document.getElementById(inputId);
        input.select();
        navigator.clipboard.writeText(input.value);
        const btn = document.getElementById(buttonId);
        btn.textContent = "Copied!";
        setTimeout(() => btn.textContent = "Copy", 2000);
    });
}

function setShareError(message) {
    let el = document.getElementById("shareErrorMsg");
    if (!el) return;
    el.textContent = message;
    el.classList.toggle("hidden", !message);
}

// ─── Public upload link into a collection ─────────────────────────────────────

let uploadLinkCollectionId = null;
let uploadLinkCount = null;

function setUploadLinkError(message) { setModalError("uploadLinkError", message); }

function openUploadLinkModal(collection) {
    uploadLinkCollectionId = collection.id;
    uploadLinkCount = null;
    document.getElementById("uploadLinkCollectionName").textContent = collection.name;
    document.getElementById("uploadLinkCountInput").value = "";
    document.getElementById("uploadLinkDescription").value = "";
    document.getElementById("uploadLinkCountPresets").querySelectorAll(".preset-btn").forEach(b => b.setAttribute("aria-pressed", "false"));
    document.getElementById("uploadLinkResult").style.display = "none";
    setUploadLinkError("");
    resetExpiryPicker("uploadLinkExpiryPresets", "uploadLinkExpiryInput");
    document.getElementById("uploadLinkModal").style.display = "flex";
}

async function createUploadLink() {
    setUploadLinkError("");
    const expiresAt = readExpiry("uploadLinkExpiryInput", setUploadLinkError);
    if (!expiresAt) return;
    const maxFileCount = uploadLinkCount ?? parseInt(document.getElementById("uploadLinkCountInput").value, 10);
    if (!(maxFileCount >= 1)) { setUploadLinkError("Choose how many files guests may upload."); return; }
    const description = document.getElementById("uploadLinkDescription").value.trim() || null;
    const response = await sendJson("POST", "/api/sharepoint/slots",
        { expiresAt: expiresAt.toISOString(), description, maxFileCount, collectionIds: [uploadLinkCollectionId] });
    if (!response) { document.getElementById("uploadLinkModal").style.display = "none"; return; }
    if (!response.ok) {
        setUploadLinkError(normalizeErrorMessage(await readJsonSafe(response), "The link could not be created."));
        return;
    }
    const result = await readJsonSafe(response);
    document.getElementById("uploadLinkUrl").value = result?.url || "";
    document.getElementById("uploadLinkResult").style.display = "block";
}

function setupUploadLinkEvents() {
    setupExpiryPresets("uploadLinkExpiryPresets", "uploadLinkExpiryInput");
    const counts = document.getElementById("uploadLinkCountPresets").querySelectorAll(".preset-btn");
    counts.forEach(btn => btn.addEventListener("click", () => {
        uploadLinkCount = parseInt(btn.dataset.count, 10);
        document.getElementById("uploadLinkCountInput").value = btn.dataset.count;
        counts.forEach(other => other.setAttribute("aria-pressed", String(other === btn)));
    }));
    document.getElementById("uploadLinkCountInput").addEventListener("input", () => {
        uploadLinkCount = null;
        counts.forEach(other => other.setAttribute("aria-pressed", "false"));
    });
    document.getElementById("createUploadLinkBtn").addEventListener("click", createUploadLink);
    setupCopyButton("copyUploadLinkBtn", "uploadLinkUrl");
    const modal = document.getElementById("uploadLinkModal");
    document.getElementById("closeUploadLinkBtn").addEventListener("click", () => { modal.style.display = "none"; });
    modal.addEventListener("click", e => { if (e.target === modal) modal.style.display = "none"; });

    document.getElementById("collectionDownloadLinkButton").addEventListener("click", () => {
        const active = activeCollection();
        if (active) openCollectionShareModal(active);
    });
    document.getElementById("collectionUploadLinkButton").addEventListener("click", () => {
        const active = activeCollection();
        if (active && active.canAdd) openUploadLinkModal(active);
    });
}

function setupShareModalEvents() {
    setupExpiryPresets("shareExpiryPresets", "customExpiryInput");

    document.getElementById("createLinkBtn").addEventListener("click", async () => {
        setShareError("");
        const expiresAt = readExpiry("customExpiryInput", setShareError);
        if (!expiresAt) return;

        const forCollection = shareTarget && shareTarget.collectionId !== undefined;
        try {
            const response = await fetch(`${API_URL}/api/sharepoint/${forCollection ? "collection-links" : "links"}`, {
                method: "POST",
                headers: { "Content-Type": "application/json", ...Object.fromEntries(authHeaders()) },
                body: JSON.stringify({ ...shareTarget, expiresAt: expiresAt.toISOString() })
            });

            if (response.status === 401) {
                resetAuthState();
                showAuthView("Session expired. Please sign in again.", "error");
                document.getElementById("shareLinkModal").style.display = "none";
                return;
            }

            if (!response.ok) {
                const body = await readJsonSafe(response);
                setShareError(body?.message || "Failed to create link.");
                return;
            }

            const result = await response.json();
            document.getElementById("generatedLinkUrl").value = result.url;
            document.getElementById("generatedLinkContainer").style.display = "block";
        } catch (err) {
            setShareError("Error creating link.");
            console.error(err);
        }
    });

    setupCopyButton("copyGeneratedLinkBtn", "generatedLinkUrl");

    document.getElementById("cancelShareBtn").addEventListener("click", () => {
        document.getElementById("shareLinkModal").style.display = "none";
    });

    document.getElementById("shareLinkModal").addEventListener("click", e => {
        if (e.target.id === "shareLinkModal") document.getElementById("shareLinkModal").style.display = "none";
    });
}

// ─── Wire events ──────────────────────────────────────────────────────────────

function setupAuthEvents() {
    if (loginButton) loginButton.addEventListener("click", () => performAuth("login"));
    if (signupButton) signupButton.addEventListener("click", () => performAuth("signup"));
    if (authPasswordInput) {
        authPasswordInput.addEventListener("keydown", e => {
            if (e.key === "Enter") { e.preventDefault(); performAuth("login"); }
        });
    }
    if (logoutButton) logoutButton.addEventListener("click", logout);
}

function setupFileEvents() {
    if (fileInput) {
        fileInput.addEventListener("change", onFileSelected);
        fileInput.addEventListener("input", onFileSelected);
    }
    setupDropZone();
}

async function initializeApplication() {
    setupAuthEvents();
    setupFileEvents();
    setupShareModalEvents();
    setupUploadLinkEvents();
    setupCollectionEvents();
    setupActionMenuEvents();
    setupListControls();
    applyListState(window.location.search);
    saveListState(true);
    await bootstrapAuthGate();
    if (authContainer && authContainer.classList.contains("view-hidden")) {
        loadCurrentPage();
        loadCollections();
    }
}

// ─── Globals for inline HTML onclick ─────────────────────────────────────────
window.nextPage = nextPage;
window.prevPage = prevPage;
window.showFilesView = showFilesView;
window.showAccessDeniedView = showAccessDeniedView;
window.show404View = show404View;

initializeApplication();

const filePreviewDialog = document.getElementById("filePreviewDialog");
document.getElementById("closeFilePreviewBtn").addEventListener("click", closeFilePreview);
filePreviewDialog.addEventListener("cancel", event => { event.preventDefault(); closeFilePreview(); });
filePreviewDialog.addEventListener("click", event => { if (event.target === filePreviewDialog) closeFilePreview(); });

document.addEventListener("keydown", event => {
    if (event.key === "Escape" && previewOpen && desktopPreview?.matches && !event.defaultPrevented) {
        closeFilePreview();
    }
});
