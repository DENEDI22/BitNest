// Fake browser environment for running the production FrontEnd scripts inside plain Node.
// Node built-ins only (no npm packages, on purpose). This is a behavior harness, not a layout test:
// it models the DOM tree, events, fetch, XMLHttpRequest, storage and timers just far enough for the
// scripts to run, and records everything they do so tests can assert on it.
//
// Provided by FrontendScript.cs before this file: `html` (page markup) and `options`
// ({ persistedSession, search }). The page script and the test body are eval'd after this file,
// in the same scope, so tests can reach the script's top-level functions and state.

const assert = require('node:assert/strict');

// ─── DOM ──────────────────────────────────────────────────────────────────────

const VOID_TAGS = new Set(['area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'source', 'wbr']);
const decodeEntities = s => s.replace(/&(amp|lt|gt|quot|#39|nbsp);/g, (_, e) =>
    ({ amp: '&', lt: '<', gt: '>', quot: '"', '#39': "'", nbsp: ' ' })[e]);
const escapeText = s => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
const camel = s => s.replace(/-([a-z])/g, (_, c) => c.toUpperCase());

class TextNode {
    constructor(text) { this.nodeType = 3; this.text = text; this.parentNode = null; }
    get textContent() { return this.text; }
}

class FakeElement {
    constructor(tag, attributes = {}) {
        this.nodeType = 1;
        this.tagName = tag.toUpperCase();
        this.attributes = { ...attributes };
        this.childNodes = [];
        this.parentNode = null;
        this.value = attributes.value || '';
        this.checked = 'checked' in attributes;
        this.disabled = 'disabled' in attributes;
        this.href = attributes.href || '';
        this.min = attributes.min || '';
        this.style = {};
        for (const rule of (attributes.style || '').split(';')) {
            const [name, ...rest] = rule.split(':');
            if (name.trim()) this.style[camel(name.trim())] = rest.join(':').trim();
        }
        if (!('display' in this.style)) this.style.display = '';
        this.dataset = {};
        for (const [name, value] of Object.entries(attributes))
            if (name.startsWith('data-')) this.dataset[camel(name.slice(5))] = value;
        this.handlers = {};
        // listeners.click(event?) runs every handler registered for 'click'.
        this.listeners = {};
        const element = this;
        this.classList = {
            contains: c => element.classNames().includes(c),
            add: (...cs) => element.setClasses([...new Set([...element.classNames(), ...cs])]),
            remove: (...cs) => element.setClasses(element.classNames().filter(c => !cs.includes(c))),
            toggle: (c, force) => {
                const on = force === undefined ? !element.classList.contains(c) : Boolean(force);
                on ? element.classList.add(c) : element.classList.remove(c);
                return on;
            }
        };
    }

    classNames() { return (this.attributes.class || '').split(/\s+/).filter(Boolean); }
    setClasses(list) { this.attributes.class = list.join(' '); }
    get id() { return this.attributes.id || ''; }
    set id(v) { this.attributes.id = v; }
    get className() { return this.attributes.class || ''; }
    set className(v) { this.attributes.class = v; }
    getAttribute(name) { return name in this.attributes ? this.attributes[name] : null; }
    setAttribute(name, value) {
        this.attributes[name] = String(value);
        if (name.startsWith('data-')) this.dataset[camel(name.slice(5))] = String(value);
    }

    get parentElement() { return this.parentNode && this.parentNode.nodeType === 1 ? this.parentNode : null; }
    get children() { return this.childNodes.filter(n => n.nodeType === 1); }
    get textContent() { return this.childNodes.map(n => n.textContent).join(''); }
    set textContent(v) { this.replaceChildren(new TextNode(String(v ?? ''))); }
    get innerHTML() { return this.childNodes.map(serialize).join(''); }
    set innerHTML(v) { this.replaceChildren(...parseHtml(String(v ?? ''))); }

    appendChild(node) {
        if (node.parentNode) node.parentNode.removeChild(node);
        node.parentNode = this;
        this.childNodes.push(node);
        return node;
    }
    append(...nodes) { nodes.forEach(n => this.appendChild(typeof n === 'string' ? new TextNode(n) : n)); }
    replaceChildren(...nodes) {
        this.childNodes.forEach(n => { n.parentNode = null; });
        this.childNodes = [];
        this.append(...nodes);
    }
    removeChild(node) {
        this.childNodes = this.childNodes.filter(n => n !== node);
        node.parentNode = null;
        return node;
    }
    remove() { if (this.parentNode) this.parentNode.removeChild(this); }
    contains(node) {
        for (let n = node; n; n = n.parentNode) if (n === this) return true;
        return false;
    }
    descendants() { return this.children.flatMap(c => [c, ...c.descendants()]); }
    querySelectorAll(selector) { return this.descendants().filter(e => matches(e, selector)); }
    querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
    closest(selector) {
        for (let n = this; n && n.nodeType === 1; n = n.parentNode) if (matches(n, selector)) return n;
        return null;
    }

    addEventListener(type, fn) {
        (this.handlers[type] ||= []).push(fn);
        this.listeners[type] ||= event => this.dispatch(type, event);
    }
    dispatch(type, event = {}) {
        const e = { type, target: this, currentTarget: this, preventDefault() {}, stopPropagation() {}, ...event };
        (this.handlers[type] || []).forEach(fn => fn(e));
    }
    click() { this.dispatch('click'); }
    // No layout: every element is a zero-size box at the origin.
    get offsetWidth() { return 0; }
    get offsetHeight() { return 0; }
    getBoundingClientRect() { return { left: 0, top: 0, right: 0, bottom: 0, width: 0, height: 0 }; }
    focus() {}
    select() {}
}

function serialize(node) {
    if (node.nodeType === 3) return escapeText(node.text);
    const tag = node.tagName.toLowerCase();
    const attrs = Object.entries(node.attributes).map(([k, v]) => ` ${k}="${v.replace(/"/g, '&quot;')}"`).join('');
    return VOID_TAGS.has(tag) ? `<${tag}${attrs}>` : `<${tag}${attrs}>${node.innerHTML}</${tag}>`;
}

// Tolerant tag-stack parser; enough for the project's own markup and innerHTML templates.
function parseHtml(markup) {
    const root = new FakeElement('#fragment');
    const stack = [root];
    const token = /<!--[\s\S]*?-->|<![^>]*>|<\/([a-zA-Z][\w-]*)\s*>|<([a-zA-Z][\w-]*)((?:[^>"']|"[^"]*"|'[^']*')*)>|([^<]+)/g;
    for (const [, closing, opening, rawAttrs, text] of markup.matchAll(token)) {
        const parent = stack[stack.length - 1];
        if (text !== undefined) {
            parent.appendChild(new TextNode(decodeEntities(text)));
        } else if (opening) {
            const attributes = {};
            for (const [, name, dq, sq, bare] of rawAttrs.matchAll(/([^\s=\/]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g))
                attributes[name.toLowerCase()] = decodeEntities(dq ?? sq ?? bare ?? '');
            const element = parent.appendChild(new FakeElement(opening, attributes));
            if (!VOID_TAGS.has(opening.toLowerCase()) && !/\/\s*$/.test(rawAttrs)) stack.push(element);
        } else if (closing) {
            const index = stack.findLastIndex(e => e.tagName === closing.toUpperCase());
            if (index > 0) stack.length = index;
        }
    }
    return [...root.childNodes];
}

// Selectors: compound parts (tag, #id, .class, [attr], [attr="v"]) joined by descendant spaces.
function matchesCompound(element, compound) {
    const parts = compound.match(/^[a-zA-Z][\w-]*|#[\w-]+|\.[\w-]+|\[[^\]]+\]/g) || [];
    assert.equal(parts.join(''), compound, 'Unsupported selector in fake DOM: ' + compound);
    return parts.every(part => {
        if (part[0] === '#') return element.id === part.slice(1);
        if (part[0] === '.') return element.classList.contains(part.slice(1));
        if (part[0] === '[') {
            const [, name, value] = part.match(/^\[([\w-]+)(?:=["']?([^"'\]]*)["']?)?\]$/);
            return value === undefined ? name in element.attributes : element.attributes[name] === value;
        }
        return element.tagName === part.toUpperCase();
    });
}
function matches(element, selector) {
    const chain = selector.trim().split(/\s+/);
    if (!matchesCompound(element, chain.pop())) return false;
    let node = element.parentNode;
    for (let i = chain.length - 1; i >= 0; i--) {
        while (node && node.nodeType === 1 && !matchesCompound(node, chain[i])) node = node.parentNode;
        if (!node || node.nodeType !== 1) return false;
        node = node.parentNode;
    }
    return true;
}

const documentElement = new FakeElement('html');
documentElement.append(...parseHtml(html));
const document = {
    documentElement,
    body: documentElement.querySelector('body') || documentElement,
    getElementById: id => documentElement.querySelector('#' + id),
    querySelector: selector => documentElement.querySelector(selector),
    querySelectorAll: selector => documentElement.querySelectorAll(selector),
    createElement: tag => new FakeElement(tag),
    activeElement: null
};
// Document-level listeners; tests fire them with documentEvents.dispatch('keydown', { key: 'Escape' }).
const documentEvents = new FakeElement('#document');
document.addEventListener = (type, fn) => documentEvents.addEventListener(type, fn);

// ─── Browser globals ───────────────────────────────────────────────────────────

const storage = () => {
    const values = new Map();
    return { getItem: k => values.get(k) ?? null,
        setItem: (k, v) => values.set(k, String(v)), removeItem: k => values.delete(k) };
};
// Window-level listeners; tests fire them with windowEvents.dispatch('popstate').
const windowEvents = new FakeElement('#window');
const window = {
    location: { origin: 'http://localhost:3000', pathname: '/index.html', href: '', search: options.search || '' },
    localStorage: storage(), sessionStorage: storage(),
    innerWidth: 1280, innerHeight: 800,
    addEventListener: (type, fn) => windowEvents.addEventListener(type, fn)
};
// Session history: pushState/replaceState update location.search; goBack() pops an entry and fires popstate.
const historyEntries = [window.location.search];
const history = {
    pushState(state, title, url) { historyEntries.push(history.resolve(url)); window.location.search = historyEntries.at(-1); },
    replaceState(state, title, url) { historyEntries[historyEntries.length - 1] = history.resolve(url); window.location.search = historyEntries.at(-1); },
    resolve: url => new URL(url, window.location.origin + window.location.pathname).search
};
window.history = history;
const goBack = async () => {
    assert.ok(historyEntries.length > 1, 'Nothing to go back to');
    historyEntries.pop();
    window.location.search = historyEntries.at(-1);
    windowEvents.dispatch('popstate');
    await tick();
};
if (options.persistedSession) window.localStorage.setItem('bitnest.refresh.local', 'saved-refresh');

const alerts = [], confirms = [], clipboard = [];
let confirmAnswer = true;
const alert = message => { alerts.push(String(message)); };
const confirm = message => { confirms.push(String(message)); return confirmAnswer; };
const navigator = { clipboard: { writeText: async text => { clipboard.push(text); } } };

// Timers are recorded, not run, so transient messages stay visible; runTimers() fires them.
const timers = [];
const setTimeout = (fn, ms) => { timers.push({ fn, ms }); return timers.length; };
const tick = () => new Promise(resolve => setImmediate(resolve));
const runTimers = async () => {
    for (const { fn } of timers.splice(0)) fn();
    await tick();
};

// Minimal FormData: the scripts only append; tests read entries back.
class FormData {
    constructor() { this.entries = []; }
    append(name, value) { this.entries.push([name, value]); }
    get(name) { return this.entries.find(([n]) => n === name)?.[1] ?? null; }
}
const fakeFile = (name, size = 3) => ({ name, size, type: 'application/octet-stream' });

// ─── HTTP ─────────────────────────────────────────────────────────────────────

const tokens = { accessToken: 'header.' + Buffer.from(JSON.stringify({ exp: 4102444800 })).toString('base64url') + '.signature',
    refreshToken: 'rotated-refresh' };
const pending = [], requests = [];
const fetch = (url, options = {}) => new Promise((resolve, reject) => {
    const parsed = new URL(url);
    const request = { url, path: parsed.pathname, search: parsed.search, method: options.method || 'GET', options, resolve, reject };
    pending.push(request); requests.push(request);
});
// Answers the oldest unanswered fetch. A body of undefined makes response.json() reject (e.g. 204).
const respond = async (status, body) => {
    assert.ok(pending.length, 'Expected an HTTP request');
    pending.shift().resolve({ status, ok: status >= 200 && status < 300,
        json: async () => { if (body === undefined) throw new SyntaxError('No JSON body'); return body; } });
    await tick();
};
// Answers a later unanswered fetch first (index into pending), to model responses arriving out of order.
const respondAt = async (index, status, body) => {
    assert.ok(pending[index], 'Expected HTTP request #' + index);
    pending.splice(index, 1)[0].resolve({ status, ok: status >= 200 && status < 300, json: async () => body });
    await tick();
};
// The query of a request as a plain object.
const query = request => Object.fromEntries(new URLSearchParams(request.search));
// Fails the oldest unanswered fetch the way a network error does.
const failRequest = async () => {
    assert.ok(pending.length, 'Expected an HTTP request');
    pending.shift().reject(new TypeError('Failed to fetch'));
    await tick();
};
// Same as respond(), but first checks which request is being answered.
const respondTo = async (method, path, status, body) => {
    assert.ok(pending.length, `Expected ${method} ${path}`);
    assert.equal(`${pending[0].method} ${pending[0].path}`, `${method} ${path}`);
    await respond(status, body);
};

const xhrs = [];
class XMLHttpRequest {
    constructor() { this.headers = {}; this.upload = {}; this.status = 0; this.responseText = ''; xhrs.push(this); }
    open(method, url) { this.method = method; this.url = url; this.path = new URL(url).pathname; }
    setRequestHeader(name, value) { this.headers[name] = value; }
    send(body) { this.body = body; this.sent = true; }
}
const pendingXhrs = () => xhrs.filter(x => x.sent && !x.done);
// Completes the oldest sent XHR; body may be an object (sent as JSON) or raw text.
const respondXhr = async (status, body = '') => {
    const xhr = pendingXhrs()[0];
    assert.ok(xhr, 'Expected an XMLHttpRequest');
    xhr.done = true;
    xhr.status = status;
    xhr.responseText = typeof body === 'string' ? body : JSON.stringify(body);
    xhr.onload();
    await tick();
};
const failXhr = async () => {
    const xhr = pendingXhrs()[0];
    assert.ok(xhr, 'Expected an XMLHttpRequest');
    xhr.done = true;
    xhr.onerror();
    await tick();
};

// ─── Test helpers ─────────────────────────────────────────────────────────────

const element = id => {
    const found = document.getElementById(id);
    assert.ok(found, 'Missing HTML element: ' + id);
    return found;
};
// Reads a request header whether the script passed a Headers object or a plain object.
const header = (request, name) => new Headers(request.options.headers || {}).get(name);
const hidden = id => element(id).classList.contains('view-hidden');
const buttonsIn = root => root.querySelectorAll('button');
const buttonLabels = root => buttonsIn(root).map(b => b.textContent.trim());
const button = (root, label) => {
    const found = buttonsIn(root).find(b => b.textContent.trim() === label);
    assert.ok(found, `Missing button "${label}"`);
    return found;
};
// A DataTransfer for drag events. allows() applies the browser rule that a drop only fires when the
// dropEffect chosen on dragover is one of those effectAllowed permits.
const dragTransfer = () => ({
    data: {}, effectAllowed: 'uninitialized', dropEffect: 'none', files: [],
    setData(type, value) { this.data[type] = String(value); },
    allows() {
        const allowed = { uninitialized: ['copy', 'move', 'link'], all: ['copy', 'move', 'link'], copyLink: ['copy', 'link'],
            copyMove: ['copy', 'move'], linkMove: ['link', 'move'], copy: ['copy'], move: ['move'], link: ['link'], none: [] };
        return (allowed[this.effectAllowed] || []).includes(this.dropEffect);
    }
});
// Action menus (main page): a row's ⋯ button fills the shared #actionMenu.
const openMenu = root => {
    const trigger = root.querySelector('.menu-trigger');
    assert.ok(trigger, 'Missing ⋯ button');
    trigger.click();
    assert.equal(trigger.getAttribute('aria-expanded'), 'true', 'the menu should be open');
    return element('actionMenu');
};
// The labels of a row's menu; the menu is closed again afterwards.
const menuLabels = root => {
    const labels = buttonLabels(openMenu(root));
    root.querySelector('.menu-trigger').click();
    return labels;
};
// Opens a row's menu and returns its entry with this label (call .click() on it).
const action = (root, label) => button(openMenu(root), label);
