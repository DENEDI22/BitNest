const token = new URLSearchParams(window.location.search).get('token');
const API_URL = window.location.origin;

const loadingState = document.getElementById('loadingState');
const downloadView = document.getElementById('downloadView');
const expiredView = document.getElementById('expiredView');
const downloadError = document.getElementById('downloadError');

function setVisible(el, visible) {
    if (!el) return;
    el.classList.toggle('view-hidden', !visible);
    el.classList.toggle('view-visible', visible);
}

// Same format as the signed-in pages: 512 B, 1.5 KB, 118 KB, 4.7 GB.
function formatFileSize(bytes) {
    if (!(bytes >= 1024)) return `${Math.max(0, Math.round(bytes || 0))} B`;
    const units = ['KB', 'MB', 'GB', 'TB'];
    let value = bytes / 1024;
    let unit = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return `${value.toFixed(value < 10 ? 1 : 0).replace(/\.0$/, '')} ${units[unit]}`;
}

const dateTimeFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

function showExpiredView() {
    setVisible(loadingState, false);
    setVisible(downloadView, false);
    setVisible(expiredView, true);
}

async function loadFileMetadata() {
    try {
        const response = await fetch(`${API_URL}/api/share/${encodeURIComponent(token)}`);
        if (!response.ok) { showExpiredView(); return; }

        const data = await response.json();
        // An upload-slot token has no file to download; upload.html is its page.
        if (data.linkType !== "download") { showExpiredView(); return; }

        document.getElementById('fileName').textContent = data.fileName;
        document.getElementById('fileSize').textContent = formatFileSize(data.fileSize);
        document.getElementById('expiresAt').textContent = dateTimeFormat.format(new Date(data.expiresAt));

        setVisible(loadingState, false);
        setVisible(downloadView, true);
    } catch (err) {
        console.error('Error loading metadata:', err);
        showExpiredView();
    }
}

function triggerDownload() {
    // Navigate directly — browser streams and shows native download progress.
    // Public endpoint requires no auth header; token is in the path.
    window.location.href = `${API_URL}/api/share/${encodeURIComponent(token)}/download`;
}

document.getElementById('downloadBtn').addEventListener('click', triggerDownload);

if (!token) {
    showExpiredView();
} else {
    loadFileMetadata();
}
