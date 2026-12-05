const files = new Map();
let currentPage = 1;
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
        hint.textContent = authState.maxUploadBytes === null
            ? "Any file size"
            : `Up to ${formatFileSize(authState.maxUploadBytes)} per file`;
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

function loadCurrentPage() { loadFiles(currentPage); }

function enterAppState() {
    showAppView();
    showFilesView();
    currentPage = 1;
    loadCurrentPage();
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

async function loadFiles(page) {
    const list = document.getElementById("fileList");
    if (!list) return;
    list.innerHTML = "";
    renderPager(page, null);

    const response = await fetch(`${API_URL}/Storage/${page}`, { method: "GET", headers: authHeaders() });

    let data;
    if (response.status === 401) {
        const refreshed = await refreshSession(false);
        if (!refreshed) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
        // Retry with new token
        const retry = await fetch(`${API_URL}/Storage/${page}`, { method: "GET", headers: authHeaders() });
        if (retry.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
        if (!retry.ok) return;
        data = await readJsonSafe(retry);
        if (!Array.isArray(data)) return;
    } else {
        if (!response.ok) return;
        data = await readJsonSafe(response);
        if (!Array.isArray(data)) return;
    }

    renderPager(page, data.length);
    const empty = document.getElementById("filesEmpty");
    if (empty) {
        empty.textContent = page === 1 ? "No files here yet. Drop one above to upload it." : "No more files.";
        setViewVisible(empty, data.length === 0);
    }

    data.forEach(f => {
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

        fileNameContainer.appendChild(nameSpan);
        fileNameContainer.appendChild(extSpan);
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
        fileInfo.appendChild(sizeSpan);

        const fileControls = document.createElement("div");
        fileControls.className = "file-controls";

        const downloadButton = document.createElement("button");
        downloadButton.textContent = "Download";
        downloadButton.className = "ghost";
        files.set(f.Id, f);
        downloadButton.addEventListener("click", () => downloadFile(f.Id));

        const shareButton = document.createElement("button");
        shareButton.textContent = "Share";
        shareButton.className = "ghost share-btn";
        shareButton.addEventListener("click", () => openShareModal(f.Id, f.FileName));

        fileControls.appendChild(downloadButton);
        fileControls.appendChild(shareButton);

        // Only the owner may delete; users who were granted access get no Delete button.
        if (f.IsOwner === true) {
            const deleteButton = document.createElement("button");
            deleteButton.textContent = "Delete";
            deleteButton.className = "danger";
            deleteButton.addEventListener("click", () => deleteFile(f.Id));
            fileControls.appendChild(deleteButton);
        }

        li.appendChild(fileInfo);
        li.appendChild(fileControls);
        list.appendChild(li);
    });
}

async function deleteFile(fileId) {
    if (!(await ensureAuthenticatedForAction())) return;

    const response = await fetch(`${API_URL}/Storage/${fileId}`, { method: "DELETE", headers: authHeaders() });

    if (response.status === 401) { resetAuthState(); showAuthView("Session expired. Please sign in again.", "error"); return; }
    if (response.status === 404) { show404View(); return; }
    if (response.status === 403) {
        const body = await readJsonSafe(response);
        alert(normalizeErrorMessage(body, "Only the owner can delete this file."));
        return;
    }
    if (response.ok) { loadCurrentPage(); refreshStorageUsage(); } else { show404View(); }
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
        if (xhr.status >= 200 && xhr.status < 300) { loadCurrentPage(); refreshStorageUsage(); return; }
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

    dropZone.addEventListener("dragover", e => { e.preventDefault(); e.stopPropagation(); dropZone.classList.add("drag-over"); });
    dropZone.addEventListener("dragleave", e => { e.preventDefault(); e.stopPropagation(); if (!dropZone.contains(e.relatedTarget)) dropZone.classList.remove("drag-over"); });
    dropZone.addEventListener("drop", e => {
        e.preventDefault(); e.stopPropagation();
        dropZone.classList.remove("drag-over");
        const droppedFile = e.dataTransfer && e.dataTransfer.files[0];
        if (!droppedFile || !fileInput) return;
        const transfer = new DataTransfer();
        transfer.items.add(droppedFile);
        fileInput.files = transfer.files;
        uploadFile();
    });
}

// ─── Share modal ──────────────────────────────────────────────────────────────

let currentShareFileId = null;

// <input type="datetime-local"> holds local wall-clock time and is read back with new Date(value), which
// parses it as local time; toISOString() would write UTC and shift the expiry by the timezone offset.
function toLocalInputValue(date) {
    const pad = n => String(n).padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

function openShareModal(fileId, fileName) {
    currentShareFileId = fileId;
    document.getElementById("shareFileName").textContent = fileName;
    document.getElementById("shareLinkModal").style.display = "flex";
    document.getElementById("generatedLinkContainer").style.display = "none";
    setShareError("");

    // Set min to now (rounded up to the minute) so browser blocks past dates natively
    const now = new Date();
    now.setSeconds(0, 0);
    document.getElementById("customExpiryInput").min = toLocalInputValue(now);

    const defaultExpiry = new Date();
    defaultExpiry.setHours(defaultExpiry.getHours() + 24);
    document.getElementById("customExpiryInput").value = toLocalInputValue(defaultExpiry);
}

function setShareError(message) {
    let el = document.getElementById("shareErrorMsg");
    if (!el) return;
    el.textContent = message;
    el.classList.toggle("hidden", !message);
}

function setupShareModalEvents() {
    document.querySelectorAll(".preset-btn").forEach(btn => {
        btn.addEventListener("click", () => {
            const expiry = new Date();
            if (btn.dataset.hours) expiry.setHours(expiry.getHours() + parseInt(btn.dataset.hours));
            else if (btn.dataset.days) expiry.setDate(expiry.getDate() + parseInt(btn.dataset.days));
            document.getElementById("customExpiryInput").value = toLocalInputValue(expiry);
            document.querySelectorAll(".preset-btn").forEach(other => other.setAttribute("aria-pressed", String(other === btn)));
        });
    });

    document.getElementById("createLinkBtn").addEventListener("click", async () => {
        setShareError("");
        const expiryValue = document.getElementById("customExpiryInput").value;
        if (!expiryValue) { setShareError("Please select an expiry date."); return; }

        const expiresAt = new Date(expiryValue);
        if (expiresAt <= new Date()) { setShareError("Expiry date must be in the future."); return; }

        try {
            const response = await fetch(`${API_URL}/api/sharepoint/links`, {
                method: "POST",
                headers: { "Content-Type": "application/json", ...Object.fromEntries(authHeaders()) },
                body: JSON.stringify({ fileId: currentShareFileId, expiresAt: expiresAt.toISOString() })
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

    document.getElementById("copyGeneratedLinkBtn").addEventListener("click", () => {
        const input = document.getElementById("generatedLinkUrl");
        input.select();
        navigator.clipboard.writeText(input.value);
        const btn = document.getElementById("copyGeneratedLinkBtn");
        btn.textContent = "Copied!";
        setTimeout(() => btn.textContent = "Copy", 2000);
    });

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
    await bootstrapAuthGate();
    if (authContainer && authContainer.classList.contains("view-hidden")) loadFiles(currentPage);
}

// ─── Globals for inline HTML onclick ─────────────────────────────────────────
window.nextPage = nextPage;
window.prevPage = prevPage;
window.showFilesView = showFilesView;
window.showAccessDeniedView = showAccessDeniedView;
window.show404View = show404View;

initializeApplication();
