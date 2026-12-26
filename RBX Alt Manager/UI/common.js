/* Shared by the main window (app.js) and the Game Dashboard (dashboard.js): DOM helpers, icons, the bridge to the app, toasts, time and the window buttons. */
'use strict';

var wv = window.chrome && window.chrome.webview;

// ---------- tiny helpers ----------
function $(s, r) { return (r || document).querySelector(s); }
function $$(s, r) { return Array.prototype.slice.call((r || document).querySelectorAll(s)); }

function h(tag, props) {
  var el = document.createElement(tag);
  props = props || {};
  Object.keys(props).forEach(function (k) {
    var v = props[k];
    if (v === undefined || v === null || v === false) return;
    if (k === 'class') el.className = v;
    else if (k === 'text') el.textContent = v;
    else if (k === 'on') Object.keys(v).forEach(function (ev) { el.addEventListener(ev, v[ev]); });
    else if (k === 'data') Object.keys(v).forEach(function (d) { el.dataset[d] = v[d]; });
    else if (v === true) el.setAttribute(k, '');
    else el.setAttribute(k, v);
  });
  for (var i = 2; i < arguments.length; i++) append(el, arguments[i]);
  return el;
}
function append(el, c) {
  if (c === null || c === undefined || c === false) return;
  if (Array.isArray(c)) c.forEach(function (x) { append(el, x); });
  else el.appendChild(typeof c === 'string' || typeof c === 'number' ? document.createTextNode(String(c)) : c);
}
function clear(el) { while (el.firstChild) el.removeChild(el.firstChild); }
// Lucide icons (ISC licence); size and stroke come from app.css
var ICONS = {
  x: 'M18 6 6 18M6 6l12 12',
  'chevron-right': 'm9 18 6-6-6-6',
  'arrow-up': 'm5 12 7-7 7 7M12 19V5',
  'arrow-down': 'M12 5v14m7-7-7 7-7-7',
  'triangle-alert': 'm21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3M12 9v4M12 17h.01',
  ellipsis: 'M11 12a1 1 0 1 0 2 0a1 1 0 1 0-2 0M18 12a1 1 0 1 0 2 0a1 1 0 1 0-2 0M4 12a1 1 0 1 0 2 0a1 1 0 1 0-2 0',
  play: 'M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z',
  rotate: 'M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8M3 3v5h5',
  eye: 'M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0M9 12a3 3 0 1 0 6 0a3 3 0 1 0-6 0',
  star: 'M11.525 2.295a.53.53 0 0 1 .95 0l2.31 4.679a2.12 2.12 0 0 0 1.595 1.16l5.166.756a.53.53 0 0 1 .294.904l-3.736 3.638a2.12 2.12 0 0 0-.611 1.878l.882 5.14a.53.53 0 0 1-.771.56l-4.618-2.428a2.12 2.12 0 0 0-1.973 0L6.396 21.01a.53.53 0 0 1-.77-.56l.881-5.139a2.12 2.12 0 0 0-.611-1.879L2.16 9.795a.53.53 0 0 1 .294-.906l5.165-.755a2.12 2.12 0 0 0 1.597-1.16z'
};
function svg(name) {
  var ns = 'http://www.w3.org/2000/svg';
  var s = document.createElementNS(ns, 'svg');
  s.setAttribute('aria-hidden', 'true'); s.setAttribute('viewBox', '0 0 24 24');
  var p = document.createElementNS(ns, 'path'); p.setAttribute('d', ICONS[name]); s.appendChild(p);
  return s;
}
function plural(n, one, many) { return n + ' ' + (n === 1 ? one : many); }

// ---------- bridge ----------
var seq = 0, pending = {};

function call(cmd, args) {
  return new Promise(function (resolve, reject) {
    if (!wv) { reject(new Error('Open this page inside Roblox Account Manager.')); return; }
    var id = ++seq;
    pending[id] = { resolve: resolve, reject: reject };
    wv.postMessage({ id: id, cmd: cmd, args: args || {} });
  });
}
function callWithFile(cmd, file) {
  return new Promise(function (resolve, reject) {
    if (!wv || !wv.postMessageWithAdditionalObjects) { reject(new Error('Drag and drop is not available here, click to choose the file.')); return; }
    var id = ++seq;
    pending[id] = { resolve: resolve, reject: reject };
    wv.postMessageWithAdditionalObjects({ id: id, cmd: cmd, args: {} }, [file]);
  });
}
// Replies settle their call; events go to the page's handler.
function listen(onEvent) {
  if (wv) wv.addEventListener('message', function (e) {
    var m = e.data;
    if (!m || typeof m !== 'object') return;
    if (m.event) { onEvent(m.event, m.data); return; }
    var p = pending[m.id];
    if (!p) return;
    delete pending[m.id];
    if (m.ok) p.resolve(m.data); else p.reject(new Error(m.error || 'Something went wrong.'));
  });
}

// ---------- toasts ----------
// Errors and toasts with an action stay 10 seconds; every toast waits while it is hovered or focused.
var toastTimer = null, toastLeft = 0, toastAt = 0;
function toast(text, isErr, action) {
  var t = $('#toast');
  clear(t);
  t.setAttribute('role', isErr ? 'alert' : 'status');
  t.className = isErr ? 'err' : '';
  var hide = function () { pauseToast(); t.hidden = true; };
  append(t, [h('span', { class: 'tx', text: text, title: text }), // title: the Dashboard cuts long ones off
    action ? h('button', { type: 'button', on: { click: function () { hide(); action.run(); } } }, action.label) : null,
    isErr ? h('button', { type: 'button', class: 'x', 'aria-label': 'Close', on: { click: hide } }, svg('x')) : null]);
  t.hidden = false;
  pauseToast();
  toastLeft = isErr || action ? 10000 : 3500;
  resumeToast();
}
function pauseToast() {
  if (!toastTimer) return;
  clearTimeout(toastTimer); toastTimer = null;
  toastLeft = Math.max(1000, toastLeft - (Date.now() - toastAt));
}
function resumeToast() {
  var t = $('#toast');
  if (toastTimer || t.hidden || t.matches(':hover') || t.contains(document.activeElement)) return;
  toastAt = Date.now();
  toastTimer = setTimeout(function () { toastTimer = null; t.hidden = true; }, toastLeft);
}
function fail(e) { toast(e && e.message ? e.message : 'Something went wrong.', true); }

// ---------- formatting ----------
function rel(ms) {
  if (!ms) return 'Never';
  var s = Math.max(0, (Date.now() - ms) / 1000);
  if (s < 60) return 'just now';
  if (s < 3600) return Math.floor(s / 60) + ' min ago';
  if (s < 86400) return Math.floor(s / 3600) + ' h ago';
  var d = Math.floor(s / 86400);
  if (d < 60) return plural(d, 'day', 'days') + ' ago';
  var dt = new Date(ms); // short so it fits the Last used column: "Jun 12" this year, "Jun 2025" before
  return dt.toLocaleDateString(undefined, dt.getFullYear() === new Date().getFullYear() ? { month: 'short', day: 'numeric' } : { month: 'short', year: 'numeric' });
}
function memText(mb) { return mb >= 1024 ? (mb / 1024).toFixed(1) + ' GB' : mb + ' MB'; }
function cap1(t) { return t.charAt(0).toUpperCase() + t.slice(1); }
function dur(s) {
  if (s < 60) return (Math.round(s * 10) / 10) + ' s';
  var t = Math.round(s), m = Math.floor(t / 60), r = t % 60;
  return m + ' min' + (r ? ' ' + r + ' s' : '');
}

// ---------- the running games ----------
// Accounts whose game crashed and is not back yet.
function crashedExits(cl) {
  return cl.exits.filter(function (e) {
    return e.kind === 'crashed' && !cl.clients.some(function (c) { return c.userId === e.userId; });
  });
}

// ---------- window buttons and toast hover ----------
function winIcons(max) { $('#win-max-path').setAttribute('d', max ? 'M10 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H10a2 2 0 0 1-2-2V10a2 2 0 0 1 2-2zM4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2' : 'M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z'); $('#win-max').setAttribute('aria-label', max ? 'Restore' : 'Maximize'); }
function wireFrame() {
  $('#win-min').addEventListener('click', function () { call('winMinimize').catch(fail); });
  $('#win-max').addEventListener('click', function () { call('winToggleMax').then(function (r) { winIcons(r.maximized); }).catch(fail); });
  $('#win-close').addEventListener('click', function () { call('winClose').catch(fail); });
  var t = $('#toast');
  t.addEventListener('mouseenter', pauseToast); t.addEventListener('focusin', pauseToast);
  t.addEventListener('mouseleave', resumeToast); t.addEventListener('focusout', function () { setTimeout(resumeToast); });
}
