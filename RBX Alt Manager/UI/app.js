/* Roblox Account Manager - modern window. Talks to the app only through chrome.webview.postMessage({id, cmd, args}).
   The app never sends cookies, passwords or custom field values; this page never stores them either. */
(function () {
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
  function svg(path, attrs) {
    var ns = 'http://www.w3.org/2000/svg';
    var s = document.createElementNS(ns, 'svg');
    s.setAttribute('aria-hidden', 'true'); s.setAttribute('width', '16'); s.setAttribute('height', '16'); s.setAttribute('viewBox', '0 0 24 24');
    s.setAttribute('fill', 'none'); s.setAttribute('stroke', 'currentColor'); s.setAttribute('stroke-width', '2.5');
    Object.keys(attrs || {}).forEach(function (k) { s.setAttribute(k, attrs[k]); });
    var p = document.createElementNS(ns, 'path'); p.setAttribute('d', path); s.appendChild(p);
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
  if (wv) wv.addEventListener('message', function (e) {
    var m = e.data;
    if (!m || typeof m !== 'object') return;
    if (m.event) { onEvent(m.event, m.data); return; }
    var p = pending[m.id];
    if (!p) return;
    delete pending[m.id];
    if (m.ok) p.resolve(m.data); else p.reject(new Error(m.error || 'Something went wrong.'));
  });

  // ---------- state ----------
  var S = {
    view: 'accounts', accounts: [], hide: false, settings: {}, recent: [], statusText: '',
    selected: {}, anchor: null, filter: 'all', query: '', place: '', follow: '', profiles: [], run: null, cancelling: false,
    actFilter: 'all', activity: [], actEnabled: true, restoreFile: null, scope: 'all'
  };
  var toastTimer = null;

  function selIds() { return S.accounts.filter(function (a) { return S.selected[a.userId]; }).map(function (a) { return a.userId; }); }
  function selAccounts() { return S.accounts.filter(function (a) { return S.selected[a.userId]; }); }
  function byId(id) { for (var i = 0; i < S.accounts.length; i++) if (S.accounts[i].userId === id) return S.accounts[i]; return null; }
  function label(a) { return a.alias || a.username || 'Hidden account'; }
  function initial(a) { var t = (a.alias || a.username || '?').trim(); return (t.charAt(0) || '?').toUpperCase(); }
  function palette(a) { return 'av' + (a.userId % 4); }

  function toast(text, isErr) {
    var t = $('#toast');
    t.textContent = text; t.title = text; t.className = isErr ? 'err' : ''; t.hidden = false; // title: the live view cuts long ones off
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { t.hidden = true; }, isErr ? 6000 : 3500);
  }
  function fail(e) { toast(e && e.message ? e.message : 'Something went wrong.', true); }

  // ---------- time ----------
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
  function clock(ms) { return new Date(ms).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hour12: false }); }
  function dayLabel(ms) {
    var d = new Date(ms), n = new Date();
    var ds = new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
    var ns = new Date(n.getFullYear(), n.getMonth(), n.getDate()).getTime();
    if (ds === ns) return 'Today ' + clock(ms);
    if (ns - ds === 86400000) return 'Yesterday ' + clock(ms);
    return d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' }) + ' ' + clock(ms);
  }

  // ---------- filtering and grouping ----------
  function matches(a) {
    var f = S.filter;
    if (f === 'fav' && !a.favorite) return false;
    if (f === 'expired' && a.sessionStatus !== 'Expired') return false;
    if (f === 'ingame' && !inGame(a)) return false;
    if (f.indexOf('tag:') === 0 && (a.tags || []).indexOf(f.slice(4)) < 0) return false;
    var q = S.query.trim().toLowerCase();
    if (!q) return true;
    var hay = [a.username, a.alias, a.description, a.group].concat(a.tags || []).concat((a.customFields || []).map(function (f) { return f.value; }));
    return hay.some(function (x) { return x && String(x).toLowerCase().indexOf(q) >= 0; });
  }
  function groupTitle(g) { return String(g || 'Default').replace(/^\d{1,3}\s?/, '') || String(g); }
  function groups(list) {
    var map = {}, keys = [];
    list.forEach(function (a) { var k = a.group || 'Default'; if (!map[k]) { map[k] = []; keys.push(k); } map[k].push(a); });
    keys.sort(function (x, y) { return x < y ? -1 : x > y ? 1 : 0; });
    if (S.settings && S.settings.sortPriority) keys.forEach(function (k) { // highest launch priority first, ties keep the list order
      map[k] = map[k].map(function (a, i) { return [a, i]; }).sort(function (x, y) { return ((y[0].priority || 0) - (x[0].priority || 0)) || (x[1] - y[1]); }).map(function (x) { return x[0]; });
    });
    return keys.map(function (k) { return { key: k, title: groupTitle(k), items: map[k] }; });
  }
  function visible() { return S.accounts.filter(matches); }
  function visibleOrder() { var out = []; groups(visible()).forEach(function (g) { g.items.forEach(function (a) { out.push(a.userId); }); }); return out; }

  // ---------- rendering: accounts ----------
  function renderAll() { renderNav(); renderAccounts(); renderLaunch(); renderSettings(); renderBackupScope(); renderLive(); }

  function multiLabel(st) { return !st.multiRoblox || st.multiState === 'off' || !st.multiState ? 'Off' : st.multiState === 'waiting' ? 'Waiting for Roblox to close' : 'Active'; }

  function renderNav() {
    $('#nav-count').textContent = S.accounts.length ? String(S.accounts.length) : '';
    var st = S.settings || {};
    $('#foot-web').textContent = st.webApi ? 'On' : 'Off';
    var ms = multiLabel(st);
    $('#foot-multi').textContent = ms; $('#multi-status').textContent = st.multiRoblox ? 'Status: ' + ms + (st.multiState === 'waiting' ? '. It switches on by itself as soon as the running Roblox is closed.' : '') : '';
    $('#foot-ctl').textContent = st.accountControl ? 'On' : 'Off';
    $('#btn-tray').hidden = !(st.multiRoblox && st.multiState === 'waiting');
  }

  function chip(text, key, extra) {
    return h('button', { class: 'chip ' + (extra || ''), 'aria-pressed': S.filter === key ? 'true' : 'false', data: { fk: 'chip:' + key }, on: { click: function () { S.filter = key; renderAccounts(); } } }, text);
  }

  function renderAccounts() {
    var fk = document.activeElement && document.activeElement.dataset && document.activeElement.dataset.fk; // the control to focus again after the redraw
    var all = S.accounts, total = all.length;
    var expired = all.filter(function (a) { return a.sessionStatus === 'Expired'; }).length;
    var favs = all.filter(function (a) { return a.favorite; }).length;
    var ingame = all.filter(inGame).length;

    var sub = $('#acc-sub'); clear(sub);
    sub.appendChild(document.createTextNode(total + ' saved'));
    if (expired) { sub.appendChild(document.createTextNode(' · ')); sub.appendChild(h('button', { class: 'link-btn warn', data: { fk: 'sub-expired' }, title: 'Show these accounts', on: { click: function () { S.filter = 'expired'; renderAccounts(); } } }, expired + (expired === 1 ? ' needs a new login' : ' need a new login'))); }

    var tags = {};
    all.forEach(function (a) { (a.tags || []).forEach(function (t) { tags[t] = (tags[t] || 0) + 1; }); });
    var tagNames = Object.keys(tags).sort().slice(0, 10);
    if (S.filter.indexOf('tag:') === 0 && !tags[S.filter.slice(4)]) S.filter = 'all';

    var chips = $('#chips'); clear(chips);
    chips.appendChild(chip('All ' + total, 'all'));
    chips.appendChild(chip('★ Favorites ' + favs, 'fav'));
    chips.appendChild(chip('Expired ' + expired, 'expired', 'warn'));
    chips.appendChild(chip('In game ' + ingame, 'ingame'));
    if (tagNames.length) chips.appendChild(h('span', { class: 'sep' }));
    tagNames.forEach(function (t) { chips.appendChild(chip('# ' + t, 'tag:' + t, 'tag')); });
    var byPrio = !!(S.settings && S.settings.sortPriority), names = fieldNames(), col = custColumn();
    chips.appendChild(h('span', { class: 'sep' }));
    chips.appendChild(h('button', { class: 'chip', data: { fk: 'prio' }, 'aria-pressed': byPrio ? 'true' : 'false', title: 'List the highest launch priority first in each group', on: { click: function () { setSetting('sortPriority', !byPrio); } } }, '\u2193 Priority first'));
    if (col && names.indexOf(col) < 0) names.push(col);
    if (names.length) {
      var colSel = h('select', { class: 'field', 'aria-label': 'Show a custom field as a column' }, h('option', { value: '', text: 'Field column: none' }), names.map(function (n) { return h('option', { value: n, text: 'Field column: ' + n }); }));
      colSel.value = col;
      colSel.addEventListener('change', function () { setSetting('customColumn', colSel.value); });
      chips.appendChild(colSel);
    }

    var root = $('#groups'); clear(root);
    var vis = visible();
    var n = selIds().length, unseen = n - vis.filter(function (a) { return S.selected[a.userId]; }).length;
    $('#bulk').hidden = n === 0;
    $('#bulk-n').textContent = n + ' selected' + (unseen ? ',' : '');
    $('#bulk-hidden').textContent = unseen ? unseen + ' hidden by filter' : '';

    if (total === 0) {
      root.appendChild(h('div', { class: 'empty' },
        h('h2', { text: 'No accounts yet' }),
        h('p', { text: 'Log in with the browser, or import saved sessions. You can also drop a cookie file onto this window.' }),
        h('div', { class: 'row' },
          h('button', { class: 'btn btn-primary', on: { click: function () { openAdd(); } } }, 'Add account'),
          h('button', { class: 'btn', on: { click: function () { openAdd('import'); } } }, 'Import cookies'))));
    } else if (vis.length === 0) {
      root.appendChild(h('div', { class: 'empty' },
        h('h2', { text: 'No accounts match' }),
        h('p', { text: 'Nothing fits the current search or filter.' }),
        h('div', { class: 'row' }, h('button', { class: 'btn', on: { click: function () { S.query = ''; $('#search').value = ''; S.filter = 'all'; renderAccounts(); } } }, 'Clear search and filters'))));
    } else {
      var wrap = h('div', { class: 'stack' });
      groups(vis).forEach(function (g) { wrap.appendChild(groupSection(g)); });
      root.appendChild(wrap);
    }
    renderStatus();
    if (fk) $$('[data-fk]').some(function (el) { if (el.dataset.fk !== fk) return false; el.focus({ preventScroll: true }); return true; });
  }

  // ---------- running clients (the tracker's live state) ----------
  var CL = { clients: [], exits: [], pending: [] };
  function hideCols() { return !!(S.settings && S.settings.hideClientCols); }
  function clientsOf(id) { return CL.clients.filter(function (c) { return c.userId === id; }); }
  function memText(mb) { return mb >= 1024 ? (mb / 1024).toFixed(1) + ' GB' : mb + ' MB'; }
  function cap1(t) { return t.charAt(0).toUpperCase() + t.slice(1); }

  // What the table and the details panel say about one account's client.
  function runState(a) {
    var cs = clientsOf(a.userId);
    if (cs.length) {
      var c = cs[0], dis = cs.some(function (x) { return x.state === 'disconnected'; });
      return { cls: dis ? 'warn' : 'ingame', text: dis ? 'Disconnected' : 'Running', running: true, clients: cs,
        cpu: cs.reduce(function (t, x) { return t + x.cpu; }, 0), mem: cs.reduce(function (t, x) { return t + x.mem; }, 0),
        tip: 'Process ' + c.pid + (cs.length > 1 ? ' (+' + (cs.length - 1) + ' more)' : '') + ' · started ' + rel(c.started) + (c.server ? ' · server ' + c.server : '') + (c.reason ? ' · ' + c.reason : '') };
    }
    var p = CL.pending.filter(function (x) { return x.userId === a.userId; })[0];
    if (p) return { cls: 'online', text: p.kind === 'rejoin' ? 'Rejoining' : 'Relaunching', tip: 'Starts in about ' + dur(Math.max(0, (p.due - Date.now()) / 1000)) };
    var e = CL.exits.filter(function (x) { return x.userId === a.userId; })[0];
    if (e) return { cls: e.kind === 'crashed' ? 'crashed' : '', text: cap1(e.kind), tip: cap1(e.kind) + ' ' + rel(e.at) + ' after ' + dur(e.seconds) + (e.reason ? ' · ' + e.reason : '') };
    return { cls: '', text: 'Not running', tip: '' };
  }

  // Roblox only reports presence for accounts whose online status is public; a client this app sees running counts too
  function inGame(a) { return a.presence === 'InGame' || clientsOf(a.userId).length > 0; }
  function presOf(a) { return inGame(a) ? ['ingame', 'In game'] : a.presence === 'Online' ? ['online', 'Online'] : a.presence === 'InStudio' ? ['instudio', 'In Studio'] : ['', 'Offline']; }
  function presCell(pres) { return h('td', { class: 'c-pres' }, h('span', { class: 'pres ' + pres[0] }, h('i'), pres[1])); }

  function clientCells(a) {
    var r = runState(a);
    // One compact cell: status, then CPU · RAM underneath while a client runs
    return h('td', { class: 'c-run', title: r.tip }, h('span', { class: 'pres ' + r.cls }, h('i'), r.text),
      r.running ? h('div', { class: 'run-sub mono', text: Math.round(r.cpu) + '% · ' + memText(r.mem) }) : null);
  }

  // Redraw only the three client cells of each row, so the 2 second updates never rebuild (or steal focus from) the table.
  function paintClients() {
    if (!hideCols()) $$('tr[data-uid]').forEach(function (tr) {
      var a = byId(Number(tr.dataset.uid)); if (!a) return;
      var old = tr.querySelector('td.c-run');
      if (old) old.replaceWith(clientCells(a));
      var pc = tr.querySelector('td.c-pres');
      if (pc && inGame(a) !== pc.querySelector('.pres').classList.contains('ingame')) pc.replaceWith(presCell(presOf(a)));
    });
    renderClientBar(); renderClientBox(); renderLive();
  }

  function renderClientBar() {
    var bar = $('#clientbar'), un = CL.clients.filter(function (c) { return c.userId === 0; });
    bar.hidden = !un.length; clear(bar);
    if (!un.length) return;
    bar.appendChild(h('span', { text: plural(un.length, 'Roblox client is', 'Roblox clients are') + " running that isn't linked to an account. Nothing will be relaunched for it." }));
    bar.appendChild(h('button', { class: 'btn btn-sm', on: { click: openLinkClients } }, 'Link…'));
  }

  function openLinkClients() {
    var un = CL.clients.filter(function (c) { return c.userId === 0; });
    var rows = un.map(function (c) {
      var sel = h('select', { class: 'field', 'aria-label': 'Account for client ' + c.pid }, h('option', { value: '', text: 'Choose an account' }));
      S.accounts.slice().sort(function (x, y) { return label(x).toLowerCase() < label(y).toLowerCase() ? -1 : 1; }).forEach(function (a) { sel.appendChild(h('option', { value: String(a.userId), text: label(a) })); });
      var go = h('button', { class: 'btn btn-sm', on: { click: function () {
        if (!sel.value) { toast('Choose an account first.', true); return; }
        call('clientBind', { pid: c.pid, userId: Number(sel.value) }).then(function (r) { CL = r; paintClients(); closeDialog(); toast('Client linked.'); }).catch(fail);
      } } }, 'Link');
      return h('div', { class: 'cl-link' }, h('div', null, h('b', { text: 'Process ' + c.pid }), h('span', { class: 'dim', text: ' · started ' + rel(c.started) + ' · ' + memText(c.mem) })), sel, go);
    });
    openDialog(h('div', { class: 'dialog', role: 'dialog', 'aria-label': 'Link Roblox clients' },
      h('div', { class: 'dhead' }, h('div', null, h('h1', { text: 'Unlinked clients' }), h('p', { class: 'dsub', text: 'These were not started by this app, or their account could not be told apart. Link one to see its usage and control its window.' })),
        h('button', { class: 'icon-btn', 'aria-label': 'Close', on: { click: closeDialog } }, svg('M6 6l12 12M18 6 6 18'))),
      h('div', { class: 'stack' }, rows.length ? rows : h('p', { class: 'dsub', text: 'Nothing to link right now.' })),
      h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-quiet', on: { click: closeDialog } }, 'Close'))));
  }

  // The details panel: status, usage and the window buttons of the one selected account.
  function renderClientBox() {
    var box = $('#clientbox'), sel = selAccounts();
    if (sel.length !== 1) { box.hidden = true; return; }
    var r = runState(sel[0]), info = $('#cl-info'); clear(info);
    box.hidden = false;
    info.appendChild(h('div', { class: 'pres ' + r.cls }, h('i'), r.text));
    if (r.running) {
      var c = r.clients[0];
      info.appendChild(h('div', { class: 't2', text: Math.round(r.cpu) + '% CPU · ' + memText(r.mem) + ' · process ' + c.pid + ' · window ' + c.window }));
      info.appendChild(h('div', { class: 't2', text: c.server ? 'In server ' + c.server + (c.place ? ' of place ' + c.place : '') : 'Server not known yet' }));
      if (c.reason) info.appendChild(h('div', { class: 't2 warn', text: c.reason }));
    } else if (r.tip) info.appendChild(h('div', { class: 't2', text: r.tip }));
    $$('#clientbox [data-win]').forEach(function (b) { b.disabled = !r.running; });
  }

  function doWindow(ids, action) {
    call('windowAction', { userIds: ids, action: action }).then(function (r) {
      CL = r.clients; paintClients();
      var bad = r.results.filter(function (x) { return !x.ok; });
      if (!bad.length) { toast(plural(r.results.length, 'window', 'windows') + ' ' + ({ hide: 'hidden', show: 'shown', minimize: 'minimized', restore: 'restored' })[action] + '.'); return; }
      toast(bad.map(function (x) { return nameOf(x.userId) + ': ' + (x.error || 'failed'); }).slice(0, 3).join('. ') + (bad.length > 3 ? ' …and ' + (bad.length - 3) + ' more' : ''), true);
    }).catch(fail);
  }

  function openWindows() {
    var ids = selIds(); if (!ids.length) return;
    var run = ids.filter(function (id) { return clientsOf(id).length; });
    var mk = function (action, text) { return h('button', { class: 'btn', disabled: !run.length, on: { click: function () { closeDialog(); doWindow(run, action); } } }, text); };
    openDialog(h('div', { class: 'dialog narrow', role: 'dialog', 'aria-label': 'Windows' },
      h('div', null, h('h2', { text: 'Windows of ' + plural(ids.length, 'account', 'accounts') }), h('p', { class: 'dsub', text: run.length ? plural(run.length, 'account has', 'accounts have') + ' a running client. Windows never take focus.' : 'None of the selected accounts has a running client.' })),
      h('div', { class: 'grid2' }, mk('hide', 'Hide'), mk('show', 'Show'), mk('minimize', 'Minimize'), mk('restore', 'Restore')),
      h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-quiet', on: { click: closeDialog } }, 'Close'))));
  }

  function loadClients() { return call('clientsState').then(function (r) { CL = r; paintClients(); }).catch(function () {}); }

  function groupSection(g) {
    var sp = showPrio(), bp = !!(S.settings && S.settings.sortPriority), cc = custColumn(), rc = !hideCols();
    var picked = g.items.filter(function (a) { return S.selected[a.userId]; }).length, sr = showPres();
    var all = h('input', { type: 'checkbox', 'aria-label': 'Select all in ' + g.title, checked: picked === g.items.length, data: { fk: 'grp:' + g.key }, on: { change: function (e) {
      g.items.forEach(function (a) { if (e.target.checked) S.selected[a.userId] = true; else delete S.selected[a.userId]; });
      renderAccounts(); renderLaunch(); renderBackupScope();
    } } });
    all.indeterminate = picked > 0 && picked < g.items.length;
    var head = h('tr', null,
      h('th', { scope: 'col', class: 'c-sel' }, all),
      h('th', { scope: 'col', class: 'c-acct', text: 'Account' }),
      rc ? h('th', { scope: 'col', class: 'c-run', text: 'Client' }) : null,
      h('th', { scope: 'col', class: 'c-tags', text: 'Tags' }), h('th', { scope: 'col', class: 'c-sess', text: 'Session' }),
      sr ? h('th', { scope: 'col', class: 'c-pres', text: 'Presence' }) : null, h('th', { scope: 'col', class: 'c-last', text: 'Last used' }),
      sp ? h('th', { scope: 'col', class: 'c-prio', 'aria-sort': bp ? 'descending' : null }, h('button', { class: 'sortbtn', 'aria-pressed': bp ? 'true' : 'false', title: 'Launch priority. Click to list the highest first', on: { click: function () { setSetting('sortPriority', !bp); } } }, 'Prio' + (bp ? ' \u25BC' : ''))) : null,
      cc ? h('th', { scope: 'col', class: 'c-cust', title: cc, text: cc }) : null);
    var body = h('tbody');
    g.items.forEach(function (a) { body.appendChild(accountRow(a, sp, cc, rc, sr)); });
    return h('section', { class: 'group' },
      h('h2', null, g.title + ' ', h('span', { text: '· ' + g.items.length })),
      h('div', { class: 'wrap-x' }, h('table', { class: 't' + (sp && cc ? ' x-pc' : sp ? ' x-p' : cc ? ' x-c' : '') + (rc ? ' x-r' : '') }, h('thead', null, head), body)));
  }

  function showPres() { return !(S.settings && S.settings.showPresence === false); }

  function accountRow(a, sp, cc, rc, sr) {
    var on = !!S.selected[a.userId];
    var star = h('button', { class: 'starbtn' + (a.favorite ? ' on' : ''), 'aria-label': a.favorite ? 'Remove ' + label(a) + ' from favorites' : 'Add ' + label(a) + ' to favorites', 'aria-pressed': a.favorite ? 'true' : 'false',
      on: { click: function (e) { e.stopPropagation(); call('setFavorite', { userIds: [a.userId], value: !a.favorite }).catch(fail); } } }, a.favorite ? '★' : '☆');
    var nameLine = h('span', { class: 'nm', title: label(a), text: label(a) });
    var sub = a.alias ? a.username : (a.username ? 'No alias' : '');
    var btn = h('button', { class: 'rowbtn', 'aria-pressed': on ? 'true' : 'false', data: { id: String(a.userId) }, on: { click: function (e) { rowClick(a.userId, e); } } },
      h('span', { class: 'av ' + palette(a), text: initial(a) }),
      h('span', { class: 'who' }, nameLine, h('span', { class: 'al', title: sub, text: sub })));
    var sess = a.sessionStatus === 'Valid' ? ['pill valid', 'Valid'] : a.sessionStatus === 'Expired' ? ['pill expired', 'Expired'] : ['pill', 'Unknown'];
    var pres = presOf(a);
    var tags = (a.tags || []).length ? h('div', { class: 'tags' }, (a.tags || []).map(function (t) { return h('span', { class: 'tagpill', text: t }); })) : null;
    return h('tr', { class: on ? 'sel' : '', data: { uid: String(a.userId) }, on: { click: function (e) { if (!e.target.closest('button, input')) rowClick(a.userId, e); } } },
      h('td', { class: 'c-sel' }, h('input', { type: 'checkbox', checked: on, data: { cb: String(a.userId) }, 'aria-label': 'Select ' + label(a), on: { change: function (e) { toggle(a.userId, e.target.checked); } } })),
      h('th', { scope: 'row', class: 'rowh' }, h('div', { class: 'namecell' }, btn, star)),
      rc ? clientCells(a) : null,
      h('td', { class: 'c-tags' }, tags),
      h('td', null, h('span', { class: sess[0], text: sess[1], title: a.sessionCheckedAt ? 'Checked ' + rel(a.sessionCheckedAt) : 'Not checked yet' })),
      sr ? presCell(pres) : null,
      h('td', { class: 'lastused c-last', text: rel(a.lastUse) }),
      sp ? h('td', { class: 'prio' + (a.priority > 0 ? ' hi' : ''), text: a.priority > 0 ? String(a.priority) : '' }) : null,
      cc ? h('td', { class: 'custom', title: fieldValue(a, cc), text: fieldValue(a, cc) }) : null);
  }

  function toggle(id, on) {
    if (on) S.selected[id] = true; else delete S.selected[id];
    S.anchor = id;
    renderAccounts(); renderLaunch(); renderBackupScope();
    var again = $('input[data-cb="' + id + '"]'); if (again) again.focus({ preventScroll: true });
  }
  function rowClick(id, e) {
    if (e.shiftKey && S.anchor !== null) {
      var order = visibleOrder(), i = order.indexOf(S.anchor), j = order.indexOf(id);
      if (i >= 0 && j >= 0) {
        if (!e.ctrlKey && !e.metaKey) S.selected = {};
        for (var k = Math.min(i, j); k <= Math.max(i, j); k++) S.selected[order[k]] = true;
      }
    } else if (e.ctrlKey || e.metaKey) {
      if (S.selected[id]) delete S.selected[id]; else S.selected[id] = true;
      S.anchor = id;
    } else {
      S.selected = {}; S.selected[id] = true; S.anchor = id;
    }
    renderAccounts(); renderLaunch(); renderBackupScope();
    var again = $('.rowbtn[data-id="' + id + '"]'); if (again) again.focus({ preventScroll: true });
  }

  function renderStatus() {
    var el = $('#status-left'); clear(el);
    if (S.statusText) { el.textContent = S.statusText; return; }
    var v = S.accounts.filter(function (a) { return a.sessionStatus === 'Valid'; }).length;
    var x = S.accounts.filter(function (a) { return a.sessionStatus === 'Expired'; }).length;
    if (v + x === 0) { el.textContent = 'No sessions checked yet. Press F5 to check the selected accounts.'; return; }
    el.appendChild(h('span', { class: 'ok', text: '●' })); el.appendChild(document.createTextNode(' Checked ' + (v + x) + ' sessions: ' + v + ' valid, ' + x + ' expired'));
  }

  // ---------- rendering: launch panel ----------
  var detailsFor = null;

  function renderLaunch() {
    var sel = selAccounts();
    var avs = $('#sel-avs'); clear(avs);
    sel.slice(0, 2).forEach(function (a) { avs.appendChild(h('span', { class: 'av sm ' + palette(a), text: initial(a) })); });
    $('#sel-title').textContent = sel.length === 0 ? 'No account selected' : sel.length === 1 ? label(sel[0]) : sel.length + ' accounts selected';
    $('#btn-join').disabled = sel.length === 0;
    $('#btn-waves').disabled = sel.length === 0;
    $('#btn-follow').disabled = sel.length === 0;

    var rb = $('#recent-box'), rc = $('#recent'); clear(rc);
    rb.hidden = !S.recent.length;
    S.recent.forEach(function (p) {
      rc.appendChild(h('button', { on: { click: function () { setPlace(p.placeId); } } }, h('span', { class: 'pn', text: p.name || 'Place' }), h('span', { class: 'pid', text: String(p.placeId) })));
    });

    var d = $('#details');
    if (sel.length === 1) {
      var a = sel[0];
      d.hidden = false;
      $('#details-title').textContent = 'Details · ' + label(a);
      $('#relogin').hidden = a.sessionStatus !== 'Expired';
      if (detailsFor !== a.userId || document.activeElement !== $('#alias')) $('#alias').value = a.alias || '';
      if (detailsFor !== a.userId || document.activeElement !== $('#desc')) $('#desc').value = a.description || '';
      if (document.activeElement !== $('#prio')) $('#prio').value = String(a.priority || 0);
      renderFields(a);
      detailsFor = a.userId;
    } else { d.hidden = true; detailsFor = null; }
    renderClientBox();
    renderActor();
  }

  // ---------- rendering: settings ----------
  function setSwitch(btn, on) { btn.setAttribute('aria-checked', on ? 'true' : 'false'); }

  function renderSettings() {
    var st = S.settings || {};
    $$('.sw[data-setting]').forEach(function (b) {
      var k = b.dataset.setting;
      setSwitch(b, k === 'classicWindow' ? st.modernUI === false : !!st[k]);
    });
    $$('[data-theme-btn]').forEach(function (b) { b.setAttribute('aria-pressed', b.dataset.themeBtn === st.theme ? 'true' : 'false'); });
    $$('[data-accent-btn]').forEach(function (b) { b.setAttribute('aria-pressed', b.dataset.accentBtn === st.accent ? 'true' : 'false'); });
    if (st.theme) document.documentElement.dataset.theme = st.theme;
    if (st.accent) document.documentElement.dataset.accent = st.accent;
    $('#web-port').textContent = st.webPort || '7963';
    $('#web-sub').firstChild.nodeValue = st.webPasswordSet ? 'Password required · port ' : 'No password set (add one under Local web API) · port ';
    var enc = st.encryption;
    $('#enc-title').textContent = enc === 'password' ? 'Locked with your password' : enc === 'none' ? 'Not encrypted' : 'Locked to your Windows account';
    $('#enc-sub').textContent = enc === 'password' ? 'You enter it every time the app starts.' : enc === 'none' ? 'Anyone who can read this folder can read your accounts.' : "Other Windows users on this PC can't read your accounts.";
    var open = enc === 'none', eb = $('#btn-encryption');
    $('#card-security .infobox').classList.toggle('open', open);
    $('#enc-shackle').setAttribute('d', open ? 'M8 11V7a4 4 0 0 1 7.7-1.5' : 'M8 11V8a4 4 0 0 1 8 0v3');
    eb.classList.toggle('btn-primary', open); eb.textContent = open ? 'Protect my accounts…' : 'Change encryption method…';
    renderExtraSettings(st);
  }

  // Every setting change (and every failed one, e.g. a declined confirmation) re-reads the real values so the pages and the sidebar footer never go stale.
  function setSetting(key, value) {
    return call('setSetting', { key: key, value: value }).then(applySettings).catch(function (e) { fail(e); refreshSettings(); });
  }
  function refreshSettings(quiet) { return call('getSettings').then(function (s) { S.settings = s; S.hide = !!s.hideUsernames; renderAll(); }).catch(quiet ? function () {} : fail); }
  window.addEventListener('focus', function () { if (wv && !dialogOpen()) refreshSettings(true); }); // also catches changes made in the classic dialogs

  // [key, label, hint, type, extra]: the options that used to live only in the classic settings window.
  var EXTRA = [
    ['Launching', [
      ['asyncJoin', 'Async launching', 'Waits for each account to finish launching, then starts the next one.', 'bool'],
      ['launchDelay', 'Launch delay', 'Not used while async launching is on.', 'num', { min: 0, max: 60, unit: 'sec' }],
      ['shuffleLowest', 'Shuffle chooses the lowest server', '', 'bool'],
      ['maxRecentGames', 'Recent games to remember', '', 'num', { min: 1, max: 30, unit: 'games' }],
      ['regionFormat', 'Server region format', 'Uses ip-api.com fields, for example <city>, <countryCode>.', 'text', { max: 100 }]
    ], 'card-security'],
    ['Accounts', [
      ['showPresence', 'Show account presence', 'Online / in-game status on each account.', 'bool'],
      ['presenceRate', 'Presence refresh', '', 'num', { min: 1, max: 9999, unit: 'min' }],
      ['disableAgingAlert', 'Disable aging alert', 'Hides the dots on accounts unused for 20+ days.', 'bool'],
      ['hideMultiAlert', 'Hide Multi Roblox alert', 'No warning at startup when Roblox is already running.', 'bool']
    ], 'card-security'],
    ['Clients', [
      ['hideClientCols', 'Hide client columns', 'Hides the Client column in the accounts table.', 'bool'],
      ['autoRelaunch', 'Relaunch after a crash', 'Relaunches a crashed client in the same place. Not after kicks, bans or manual closes. Needs Multi Roblox.', 'bool'],
      ['relaunchDelay', 'Wait before relaunching', '', 'num', { min: 5, max: 600, unit: 'sec' }],
      ['relaunchMax', 'Relaunches per account per hour', 'The most this app will relaunch one account in an hour.', 'num', { min: 1, max: 10, unit: '' }],
      ['autoRejoin', 'Auto-rejoin on disconnect', 'Rejoins after a lost connection, up to 5 tries (20 a day). Not after kicks or bans. Needs Multi Roblox.', 'bool', { warn: true }],
      ['autoPause', 'Pause automatic recovery', 'Stops relaunch and rejoin at once, keeping your settings.', 'bool'],
      ['showAllWindows', 'Show all Roblox windows', 'Unhides every hidden or minimized Roblox window.', 'btn', { label: 'Show all', plain: true, done: function (r) { toast(r.shown ? 'Restored ' + plural(r.shown, 'window', 'windows') + '.' : r.failed ? 'No window could be restored.' : 'No Roblox windows found.', !!r.failed && !r.shown); } }]
    ], 'card-security'],
    ['Discord alerts', [
      ['webhookUrl', 'Webhook URL', 'Kept in RAMSettings.ini; only its last 4 characters are shown. Never sends cookies.', 'hook'],
      ['webhookTest', 'Send a test message', 'Checks that the webhook works.', 'btn', { label: 'Send test', plain: true, needsHook: true, done: function (r) { if (r.ok) toast('Test message sent.'); else toast(r.error || 'The test message could not be sent.', true); } }],
      ['webhookExpired', 'Session expired', '', 'bool'],
      ['webhookCrash', 'Client crashed', 'Several crashes close together are sent as one message.', 'bool'],
      ['webhookGaveup', 'Automatic recovery gave up', 'The relaunch or rejoin limit was reached.', 'bool'],
      ['webhookRun', 'Launch run finished', 'A short summary: how many launched, failed or were skipped.', 'bool'],
      ['webhookBackup', 'Backup finished or failed', '', 'bool'],
      ['webhookDaily', 'Daily summary', 'Accounts, sessions, launches, crashes and rejoins today.', 'bool'],
      ['webhookHour', 'Daily summary time', 'Hour of the day, 24-hour clock, your local time.', 'num', { min: 0, max: 23, unit: 'h' }]
    ], 'card-security'],
    ['Roblox client', [
      ['unlockFps', 'Limit frame rate', "Uses Roblox's own maximum frame rate for every account you launch. A lower limit uses less CPU.", 'bool'],
      ['maxFps', 'Maximum FPS', '', 'num', { min: 15, max: 240, unit: 'fps' }],
      ['customClientSettings', 'Use custom ClientAppSettings', 'Choose a JSON file of Roblox settings to use at every launch. Turning it off removes it.', 'bool']
    ], 'card-security'],
    ['Application', [
      ['checkForUpdates', 'Check for updates', '', 'bool'],
      ['runOnStartup', 'Run on Windows startup', '', 'bool'],
      ['disableImages', 'Disable image loading', 'Uses less memory. Thumbnails stop loading.', 'bool'],
      ['forceUpdate', 'Force update', 'Runs the updater now and restarts the app.', 'btn', { label: 'Force update…' }]
    ], 'card-security'],
    ['Web API options', [
      ['devMode', 'Developer mode', '', 'bool'],
      ['webPort', 'Port', 'Applies after you restart the app.', 'num', { min: 1, max: 65535, unit: '' }],
      ['webPassword', 'Password', 'Never shown. 6+ letters, numbers or spaces. Applies after restart.', 'pw'],
      ['webEveryRequest', 'Every request requires the password', '', 'bool'],
      ['allowGetCookie', 'Allow GetCookie', 'Lets other programs read account cookies.', 'bool', { warn: true }],
      ['allowGetAccounts', 'Allow GetAccounts', '', 'bool'],
      ['allowLaunch', 'Allow LaunchAccount', '', 'bool'],
      ['allowEdit', 'Allow account changes', 'Lets other programs edit aliases, descriptions and fields.', 'bool'],
      ['allowExternal', 'Allow external connections', 'Other computers can connect. Needs admin rights and a restart.', 'bool', { warn: true }]
    ], 'card-advanced']
  ];
  var XC = {}; // key -> { type, el, ... }

  function buildExtraSettings() {
    var wrap = $('#view-settings .cards');
    EXTRA.forEach(function (c) {
      var card = h('section', { class: 'card' }, h('h2', { text: c[0] }));
      c[1].forEach(function (r) {
        var key = r[0], type = r[3], x = r[4] || {}, ctl, o = { type: type };
        if (type === 'bool') {
          ctl = o.el = h('button', { class: 'sw', role: 'switch', 'aria-checked': 'false', 'aria-label': r[1], on: { click: function () { setSetting(key, o.el.getAttribute('aria-checked') !== 'true'); } } }, h('span'));
        } else if (type === 'num') {
          o.el = h('input', { class: 'field num', type: 'number', min: x.min, max: x.max, step: 1, 'aria-label': r[1] + (x.unit ? ' (' + x.unit + ')' : '') });
          o.el.addEventListener('change', function () { var n = Number(o.el.value); if (o.el.value === '' || !isFinite(n) || n !== Math.round(n) || n < x.min || n > x.max) { toast('Enter a whole number from ' + x.min + ' to ' + x.max + '.', true); renderSettings(); return; } setSetting(key, n); });
          ctl = h('div', { class: 'inl' }, o.el, x.unit ? h('span', { class: 't3', text: x.unit }) : null);
        } else if (type === 'text') {
          o.el = h('input', { class: 'field wide', maxlength: x.max, autocomplete: 'off', spellcheck: 'false', 'aria-label': r[1] });
          o.el.addEventListener('change', function () { setSetting(key, o.el.value); });
          ctl = o.el;
        } else if (type === 'pw') {
          o.el = h('input', { class: 'field wide', type: 'password', maxlength: 100, autocomplete: 'new-password', spellcheck: 'false', placeholder: 'New password', 'aria-label': r[1] });
          o.state = h('span', { class: 't3' });
          var save = h('button', { class: 'btn btn-sm', on: { click: function () { if (!o.el.value) { toast('Type a password first.', true); return; } setSetting(key, o.el.value).then(function () { o.el.value = ''; }); } } }, 'Set');
          o.clear = h('button', { class: 'btn btn-sm btn-quiet', on: { click: function () { setSetting(key, ''); } } }, 'Remove');
          ctl = h('div', { class: 'inl' }, o.state, o.el, save, o.clear);
        } else if (type === 'hook') {
          o.el = h('input', { class: 'field wide', type: 'password', maxlength: 400, autocomplete: 'off', spellcheck: 'false', placeholder: 'https://discord.com/api/webhooks/…', 'aria-label': r[1] });
          o.state = h('span', { class: 't3' });
          var hsave = h('button', { class: 'btn btn-sm', on: { click: function () { if (!o.el.value.trim()) { toast('Paste the webhook URL first.', true); return; } call('webhookSet', { url: o.el.value.trim() }).then(function (w) { o.el.value = ''; S.settings.webhookSet = w.set; S.settings.webhookHint = w.hint; renderSettings(); toast('Webhook saved.'); }).catch(fail); } } }, 'Set');
          o.clear = h('button', { class: 'btn btn-sm btn-quiet', on: { click: function () { call('webhookClear').then(function (w) { S.settings.webhookSet = w.set; S.settings.webhookHint = w.hint; renderSettings(); }).catch(fail); } } }, 'Remove');
          ctl = h('div', { class: 'inl' }, o.state, o.el, hsave, o.clear);
        } else {
          ctl = o.el = h('button', { class: 'btn btn-sm' + (x.plain ? '' : ' btn-warn'), on: { click: function () { o.el.disabled = true; call(key).then(function (r) { if (x.done) x.done(r); }).catch(fail).then(function () { renderSettings(); }); } } }, x.label);
          o.needsHook = !!x.needsHook;
        }
        XC[key] = o;
        card.appendChild(h('div', { class: 'srow' + (r[2] ? ' top' : '') }, h('div', null, h('div', { class: 't1', text: r[1] }), r[2] ? h('div', { class: 't2' + (x.warn ? ' warn' : ''), text: r[2] }) : null), ctl));
      });
      wrap.insertBefore(card, c[2] ? document.getElementById(c[2]) : null);
    });
  }

  function renderExtraSettings(st) {
    Object.keys(XC).forEach(function (k) {
      var o = XC[k];
      if (o.type === 'bool') setSwitch(o.el, !!st[k]);
      else if (o.type === 'num' || o.type === 'text') { if (document.activeElement !== o.el && st[k] !== undefined) o.el.value = st[k]; }
      else if (o.type === 'pw') { o.state.textContent = st.webPasswordSet ? 'Set' : 'Not set'; o.clear.disabled = !st.webPasswordSet; }
      else if (o.type === 'hook') { o.state.textContent = st.webhookSet ? 'Set (' + st.webhookHint + ')' : 'Not set'; o.clear.disabled = !st.webhookSet; }
      else if (o.type === 'btn' && o.el) o.el.disabled = !!(o.needsHook && !st.webhookSet);
    });
    if (XC.webhookHour) XC.webhookHour.el.disabled = !st.webhookDaily;
    // options that stop mattering when another one is on
    if (XC.launchDelay) XC.launchDelay.el.disabled = !!st.asyncJoin;
    if (XC.presenceRate) XC.presenceRate.el.disabled = !st.showPresence;
    if (XC.relaunchDelay) { XC.relaunchDelay.el.disabled = !st.autoRelaunch; XC.relaunchMax.el.disabled = !st.autoRelaunch; }
  }

  function applySettings(r) {
    if (r && r.settings) { S.settings = r.settings; S.hide = !!r.settings.hideUsernames; }
    if (r && r.note) toast(r.note);
    renderAll();
  }

  // ---------- rendering: backups ----------
  function renderBackupScope() {
    var n = selIds().length;
    var sc = $('#scope-sel'), all = $('#scope-all');
    all.textContent = 'All ' + plural(S.accounts.length, 'account', 'accounts');
    sc.textContent = n + ' selected';
    sc.disabled = n === 0;
    if (n === 0 && S.scope === 'selected') S.scope = 'all';
    all.setAttribute('aria-pressed', S.scope === 'all' ? 'true' : 'false');
    sc.setAttribute('aria-pressed', S.scope === 'selected' ? 'true' : 'false');
  }

  function loadBackupInfo() {
    call('getBackupInfo').then(function (r) {
      $('#backup-sub').textContent = r.when ? 'Last backup: ' + (r.count !== null ? plural(r.count, 'account', 'accounts') + ', ' : '') + rel(r.when) : 'No backup made on this PC yet';
    }).catch(function () {});
  }

  function renderRestore() {
    var has = !!S.restoreFile;
    $('#drop-title').textContent = has ? S.restoreFile : 'Drop a .rambak file here';
    $('#drop-sub').textContent = has ? 'Click to choose a different file' : 'or click to choose one';
    $('#drop').classList.toggle('has', has);
    $('#rs-pw-wrap').hidden = !has;
    $('#btn-restore').disabled = !has || !$('#rs-pw').value;
    $('#btn-restore').classList.toggle('quiet', !has || !$('#rs-pw').value);
  }

  // ---------- rendering: activity ----------
  var EVENTS = {
    'launch': ['Launch', 'launches', 'var(--accent)'], 'follow': ['Follow', 'launches', 'var(--accent)'],
    'session-check': ['Session check', 'sessions', '#4CC9F0'], 'periodic-check': ['Scheduled check', 'sessions', '#4CC9F0'], 'session-expired': ['Session expired', 'sessions', '#FF9F5E'],
    'added': ['Account added', 'accounts', '#8A91A3'], 'imported': ['Account imported', 'accounts', '#8A91A3'], 'replaced': ['Session replaced', 'accounts', '#8A91A3'], 'removed': ['Account removed', 'accounts', '#8A91A3'], 'cookie-refresh': ['Cookie refresh', 'accounts', '#8A91A3'],
    'backup-created': ['Backup saved', 'backups', '#7C9CFF'], 'backup-restored': ['Backup restored', 'backups', '#7C9CFF'],
    'client-exit': ['Client ended', 'clients', '#FF9F5E'], 'disconnect': ['Disconnected', 'clients', '#FF9F5E'], 'relaunch': ['Relaunch', 'clients', 'var(--accent)'], 'rejoin': ['Rejoin', 'clients', 'var(--accent)']
  };
  var DOT_CLASS = { 'var(--accent)': 'd-accent', '#4CC9F0': 'd-cyan', '#FF9F5E': 'd-warn', '#8A91A3': 'd-grey', '#7C9CFF': 'd-peri' };

  function describe(e) {
    var d = e.detail || '';
    var m;
    switch (e.event) {
      case 'launch': return (m = /^place (\d+)/.exec(d)) ? h('span', null, 'Place ', h('span', { class: 'mono', text: m[1] })) : d;
      case 'follow': return (m = /^user (\d+)/.exec(d)) ? h('span', null, 'Joining user ', h('span', { class: 'mono', text: m[1] })) : d;
      case 'session-expired': return 'Roblox no longer accepts this login';
      case 'session-check': return d === 'valid' ? 'Session is still valid' : d === 'expired' ? 'Roblox no longer accepts this login' : d.replace(/^unknown/, 'Could not tell') ;
      case 'periodic-check': return 'Scheduled check started';
      case 'removed': return 'Removed by you';
      case 'replaced': return 'Saved session replaced';
      case 'imported': return 'Cookie import';
      case 'added': return 'Browser login or web API';
      case 'backup-created': return 'Encrypted .rambak file';
      case 'cookie-refresh': return d === 'ok' ? 'Cookie renewed' : 'Refresh failed';
      default: return d;
    }
  }

  function renderActivity() {
    var chips = $('#act-chips'); clear(chips);
    [['all', 'All'], ['launches', 'Launches'], ['sessions', 'Sessions'], ['accounts', 'Accounts'], ['clients', 'Clients'], ['backups', 'Backups']].forEach(function (c) {
      chips.appendChild(h('button', { class: 'chip', 'aria-pressed': S.actFilter === c[0] ? 'true' : 'false', on: { click: function () { S.actFilter = c[0]; renderActivity(); } } }, c[1]));
    });
    var wrap = $('#act-wrap'); clear(wrap);
    var rows = S.activity.filter(function (e) { var k = EVENTS[e.event]; return S.actFilter === 'all' || (k && k[1] === S.actFilter); });
    if (!rows.length) {
      wrap.appendChild(h('div', { class: 'empty' }, h('h2', { text: S.actEnabled ? 'Nothing here yet' : 'Activity history is off' }),
        h('p', { text: S.actEnabled ? 'Launches, session checks, imports and backups will show up here.' : 'Turn on "Record activity history" in Settings to start keeping it.' })));
      return;
    }
    var body = h('tbody');
    rows.forEach(function (e) {
      var k = EVENTS[e.event] || [e.event, 'other', '#8A91A3'];
      var who = e.user ? e.user : (/^\d+ accounts?/.test(e.detail || '') ? e.detail : '');
      var det = !e.user && /^\d+ accounts?/.test(e.detail || '') ? describe(e) : describe(e);
      if (e.event === 'backup-restored') det = e.detail;
      body.appendChild(h('tr', null,
        h('td', { class: 'timecell', text: dayLabel(e.when) }),
        h('td', null, h('span', { class: 'ev' }, h('i', { class: DOT_CLASS[k[2]] || 'd-grey' }), k[0])),
        h('td', { class: e.user ? '' : 'muted', text: who }),
        h('td', { class: 'detail' }, det)));
    });
    wrap.appendChild(h('table', { class: 't' }, h('thead', null, h('tr', null, h('th', { scope: 'col', class: 'c-time', text: 'Time' }), h('th', { scope: 'col', class: 'c-event', text: 'Event' }), h('th', { scope: 'col', class: 'c-who', text: 'Account' }), h('th', { scope: 'col', class: 'c-detail', text: 'Detail' }))), body));
  }

  function loadActivity() {
    call('getActivity').then(function (r) { S.activity = r.entries || []; S.actEnabled = r.enabled; renderActivity(); }).catch(fail);
  }

  // ---------- views ----------
  function showView(v) {
    S.view = v;
    $$('[data-view]').forEach(function (el) { el.hidden = el.dataset.view !== v; });
    $('#launch').hidden = v !== 'accounts';
    $$('.navbtn').forEach(function (b) { var on = b.dataset.nav === v; b.classList.toggle('active', on); if (on) b.setAttribute('aria-current', 'page'); else b.removeAttribute('aria-current'); });
    if (v === 'games') showGTab(G.tab);
    if (v === 'activity') loadActivity();
    if (v === 'backups') { loadBackupInfo(); renderBackupScope(); }
    if (v === 'settings') refreshSettings();
    document.body.classList.toggle('live-view', v === 'live');
    if (v === 'live') { window.scrollTo(0, 0); loadClients(); renderLive(); }
    else { document.body.classList.remove('spotting'); sendLayout(); } // at once: the feeds must not linger over the next view
  }

  // ---------- live wall ----------
  // The page draws empty boxes and says where they are; the app lays the live pictures (and the spotlighted window) on top of them.
  var LV = { spot: 0, tiles: {}, hung: [], small: null, sent: '', frame: 0, focus: 0 };

  function liveName(c) { var a = c.userId ? byId(c.userId) : null; return a ? label(a) : 'Unknown client ' + c.pid; }
  function liveStatus(c) {
    if (LV.hung.indexOf(c.pid) >= 0) return ['warn', 'Not responding'];
    if (c.state === 'disconnected') return ['warn', 'Disconnected'];
    if (c.window === 'visible') return ['ingame', 'Running'];
    return ['', c.window === 'none' ? 'Starting' : cap1(c.window)];
  }

  function spotlight(pid) {
    LV.spot = pid;
    LV.focus++; // also for the tile already in the spotlight: its window gets the keyboard back
    window.scrollTo(0, 0);
    renderLive();
    sendLayout(); // not on the next frame: the page may be covered by the game, and frames pause then
  }

  function liveTile(pid) {
    var t = { c: null };
    t.ph = h('span', { class: 'live-ph' });
    t.btn = h('button', { type: 'button', class: 'live-tile', on: { click: function () { spotlight(pid); } } }, t.ph);
    t.name = h('span', { class: 'nm' }); t.status = h('span'); t.use = h('span', { class: 'run-sub mono' });
    t.show = h('button', { type: 'button', class: 'btn btn-sm', on: { click: function () { doWindow([t.c.userId], 'restore'); } } }, 'Show window');
    t.el = h('li', { class: 'live-item' }, t.btn, h('div', { class: 'live-meta' }, t.name, t.status, t.use, t.show));
    return t;
  }

  // Tiles are kept by pid and updated in place, so the 2 second updates keep focus and hover.
  function renderLive() {
    if (S.view !== 'live') return;
    var cs = CL.clients, grid = $('#live-grid'), alive = {};
    if (LV.spot && !cs.some(function (c) { return c.pid === LV.spot; })) { LV.spot = 0; toast('The spotlighted client closed.'); }

    cs.forEach(function (c, i) {
      var t = LV.tiles[c.pid] || (LV.tiles[c.pid] = liveTile(c.pid)), st = liveStatus(c), name = liveName(c), spot = c.pid === LV.spot;
      t.c = c; alive[c.pid] = true;
      if (grid.children[i] !== t.el) grid.insertBefore(t.el, grid.children[i] || null);
      t.name.textContent = name; t.name.title = name;
      t.status.className = 'pres ' + st[0]; clear(t.status); append(t.status, [h('i'), st[1]]);
      t.use.textContent = Math.round(c.cpu) + '% · ' + memText(c.mem);
      t.show.hidden = !c.userId || (c.window !== 'hidden' && c.window !== 'minimized');
      t.ph.textContent = spot ? 'In spotlight' : c.window === 'visible' ? '' : st[1];
      if (spot) t.btn.setAttribute('aria-current', 'true'); else t.btn.removeAttribute('aria-current');
      t.btn.setAttribute('aria-label', 'Spotlight ' + name + ', ' + st[1]);
    });
    Object.keys(LV.tiles).forEach(function (pid) { if (!alive[pid]) { LV.tiles[pid].el.remove(); delete LV.tiles[pid]; } });

    var sub = $('#live-sub'), small = !!(LV.spot && LV.small);
    sub.textContent = small ? "Roblox can't be smaller than " + LV.small.w + ' x ' + LV.small.h + ', so it covers part of this window.'
      : plural(cs.length, 'client', 'clients') + (cs.length ? ' · click a tile to play it' : '');
    sub.classList.toggle('warn', small);
    $('#live-empty').hidden = cs.length > 0;
    $('#live-stage').hidden = !cs.length;
    $('#live-slot').hidden = !LV.spot;
    $('#live-back').hidden = !LV.spot;
    document.body.classList.toggle('spotting', !!LV.spot);
    scheduleLayout();
  }

  // Physical pixels relative to the WebView.
  function box(left, top, right, bottom) {
    var k = window.devicePixelRatio || 1, x = Math.round(left * k), y = Math.round(top * k);
    return { x: x, y: y, w: Math.max(0, Math.round(right * k) - x), h: Math.max(0, Math.round(bottom * k) - y) };
  }
  function boxOf(el) { var r = el.getBoundingClientRect(); return box(r.left, r.top, r.right, r.bottom); }

  function liveLayout() {
    var l = { suspended: false, clip: box(0, 0, 0, 0), tiles: [], spot: null };
    if (S.view !== 'live') return l;
    var area = { left: 0, top: $('#titlebar').getBoundingClientRect().bottom, right: window.innerWidth, bottom: window.innerHeight };
    if (LV.spot) { // the small tiles scroll inside their own column
      var g = $('#live-grid').getBoundingClientRect();
      area = { left: Math.max(area.left, g.left), top: Math.max(area.top, g.top), right: Math.min(area.right, g.right), bottom: Math.min(area.bottom, g.bottom) };
      l.spot = boxOf($('#live-slot-area')); l.spot.pid = LV.spot; l.spot.focus = LV.focus;
    }
    l.suspended = !overlay.hidden || !ndOverlay.hidden;
    l.clip = box(area.left, area.top, area.right, area.bottom);
    CL.clients.forEach(function (c) {
      var t = LV.tiles[c.pid];
      if (!t || c.pid === LV.spot || l.tiles.length >= 64) return;
      var b = boxOf(t.ph); b.pid = c.pid; l.tiles.push(b);
    });
    return l;
  }

  function sendLayout() {
    cancelAnimationFrame(LV.frame); LV.frame = 0;
    if (S.view !== 'live' && !LV.sent) return; // never shown, or already told the app it is gone
    var l = liveLayout(), json = JSON.stringify(l);
    if (json === LV.sent) return;
    LV.sent = S.view === 'live' ? json : '';
    call('liveLayout', l).catch(function () { LV.sent = ' '; });
  }
  function scheduleLayout() { if (!LV.frame) LV.frame = requestAnimationFrame(sendLayout); }

  function wireLive() {
    $('#live-back').addEventListener('click', function () { LV.spot = 0; renderLive(); sendLayout(); });
    document.addEventListener('scroll', scheduleLayout, true);
    window.addEventListener('resize', scheduleLayout);
    var sizes = new ResizeObserver(scheduleLayout); // sidebar toggle, window size
    sizes.observe($('#view-live')); sizes.observe($('#live-grid'));
    var modals = new MutationObserver(sendLayout); // every dialog, present and future, shows one of these two
    [overlay, $('#dlg-overlay')].forEach(function (el) { modals.observe(el, { attributes: true, attributeFilter: ['hidden'] }); });
  }

  // ---------- dialogs ----------
  var overlay = $('#overlay'), lastFocus = null, dialogLocked = false;

  function openDialog(node) {
    lastFocus = document.activeElement;
    node.setAttribute('aria-modal', 'true');
    clear(overlay); overlay.appendChild(node); overlay.hidden = false;
    $('#app').inert = true;
    focusDialog(node);
  }
  // the first field, else the recommended or safe choice; never the close button
  function focusDialog(node) {
    var f = $('[autofocus]', node) || $('input, textarea, select', node) || $('.optcard.primary, .btn-primary', node) || $('.dfoot .btn:not(.btn-warn):not(.btn-quiet)', node) || $('.dfoot .btn:not(.btn-warn)', node) || $('button:not(.icon-btn)', node);
    if (f) f.focus();
  }
  function closeDialog() {
    if (dialogLocked) return;
    if (imp && imp.final) imp = null;
    overlay.hidden = true; clear(overlay);
    $('#app').inert = !ndOverlay.hidden;
    if (lastFocus && lastFocus.focus) lastFocus.focus();
    if (missQueue.length) openMissing(missQueue.shift());
  }
  function dialogOpen() { return !overlay.hidden; }

  function askText(opts) {
    return new Promise(function (resolve) {
      var input = h('input', { class: 'field', value: opts.value || '', maxlength: opts.max || 100, autocomplete: 'off', spellcheck: 'false', placeholder: opts.placeholder || '' });
      var done = function (v) { closeDialog(); resolve(v); };
      var form = h('form', { class: 'dialog narrow', role: 'dialog', 'aria-label': opts.title, on: { submit: function (e) { e.preventDefault(); done(input.value); } } },
        h('div', null, h('h2', { text: opts.title }), opts.sub ? h('p', { class: 'dsub', text: opts.sub }) : null),
        h('label', { class: 'lbl-col' }, opts.label, input),
        h('div', { class: 'dfoot' }, h('button', { type: 'button', class: 'btn btn-quiet', on: { click: function () { done(null); } } }, 'Cancel'), h('button', { type: 'submit', class: 'btn btn-primary' }, opts.ok || 'OK')));
      openDialog(form); input.select();
    });
  }

  // ----- add account dialog -----
  var imp = null;

  function openAdd(mode) {
    var body = h('div', { class: 'dialog', role: 'dialog', 'aria-label': 'Add account' });
    renderAddChoices(body);
    openDialog(body);
    if (mode === 'import') renderAddImport(body);
  }

  function addHeader(body) {
    return h('div', { class: 'dhead' },
      h('div', null, h('h1', { text: 'Add account' }), h('p', { class: 'dsub', text: 'You log in yourself. The app never types passwords or solves captchas.' })),
      h('button', { class: 'icon-btn', 'aria-label': 'Close', on: { click: closeDialog } }, svg('M6 6l12 12M18 6 6 18')));
  }

  function renderAddChoices(body) {
    clear(body);
    body.appendChild(addHeader(body));
    body.appendChild(h('div', { class: 'optcards' },
      h('button', { class: 'optcard primary', on: { click: function () { startBrowserLogin(); } } }, h('b', { text: 'Log in with browser' }), h('span', { text: "Opens Roblox's login page. Works with 2-step verification." }), h('kbd', { text: 'Ctrl N' })),
      h('button', { class: 'optcard', on: { click: function () { renderAddImport(body); } } }, h('b', { text: 'Import cookies' }), h('span', { text: 'Paste saved sessions, one per line, or drop them on the list.' }), h('kbd', { text: 'Ctrl I' }))));
  }

  function renderAddImport(body) {
    clear(body);
    body.appendChild(addHeader(body));
    var ta = h('textarea', { class: 'field', rows: 6, placeholder: 'One saved session per line', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Saved sessions, one per line' });
    var err = h('div', { class: 'formerr', role: 'alert' });
    body.appendChild(h('div', { class: 'pastebox stack' }, ta, err));
    body.appendChild(h('div', { class: 'dfoot' },
      h('button', { class: 'btn btn-quiet', on: { click: function () { renderAddChoices(body); } } }, 'Back'),
      h('button', { class: 'btn btn-primary', on: { click: function () {
        var text = ta.value; ta.value = '';
        if (!text.trim()) { err.textContent = 'Paste at least one session first.'; return; }
        beginImport(body, text);
      } } }, 'Import')));
    ta.focus();
  }

  function startBrowserLogin() {
    call('addViaBrowser').then(function () { if (dialogOpen()) closeDialog(); toast('Log in in the window that opened. The account shows up here when you finish.'); }).catch(fail);
  }

  function beginImport(body, text) {
    call('importCookies', { text: text }).then(function (r) {
      text = '';
      imp = { total: r.total, done: 0, start: Date.now(), results: [] };
      dialogLocked = true;
      renderImportProgress(body);
    }).catch(function (e) { text = ''; fail(e); renderAddImport(body); });
  }

  function renderImportProgress(body) {
    if (!imp) return;
    clear(body);
    body.appendChild(addHeader(body));
    var finished = !!imp.final;
    var left = imp.total - imp.done, per = imp.done > 0 ? (Date.now() - imp.start) / imp.done : 1000;
    var top = h('div', { class: 'top' }, h('b', { text: finished ? (imp.final.cancelled ? 'Stopped after ' + imp.final.done + ' of ' + imp.total : 'Imported ' + imp.final.added + ' of ' + imp.total) : 'Importing ' + Math.min(imp.done + 1, imp.total) + ' of ' + imp.total }),
      h('span', { text: finished ? (imp.final.failed ? plural(imp.final.failed, 'problem', 'problems') : 'All done') : 'About ' + Math.max(1, Math.round(left * per / 1000)) + ' s left' }));
    var fill = h('div');
    var bar = h('div', { class: 'bar', 'aria-hidden': 'true' }, fill);
    var log = h('div', { class: 'log' });
    imp.results.forEach(function (r) {
      log.appendChild(r.ok ? h('div', null, h('i'), 'Added ', h('b', { text: r.name || 'an account' }))
        : h('div', { class: 'bad' }, h('i'), 'Line ' + r.line + ': ' + r.error));
    });
    body.appendChild(h('div', { class: 'progress' }, top, bar, log));
    var pct = imp.total ? Math.round(100 * (finished ? imp.final.done : imp.done) / imp.total) : 0;
    fill.style.width = pct + '%'; // CSSOM, allowed by the CSP
    body.appendChild(h('div', { class: 'dfoot' }, finished
      ? h('button', { class: 'btn btn-primary', on: { click: function () { imp = null; dialogLocked = false; closeDialog(); } } }, 'Done')
      : h('button', { class: 'btn btn-warn', on: { click: function () { call('cancelImport').catch(fail); } } }, 'Cancel import')));
  }

  function currentAddBody() { return $('.dialog', overlay); }

  function importText(text) {
    if (!text || !text.trim()) return;
    openAdd();
    beginImport(currentAddBody(), text);
  }

  // ---------- events from the app ----------
  function onEvent(name, d) {
    if (name === 'accounts') {
      S.accounts = d.accounts; S.hide = d.hide;
      Object.keys(S.selected).forEach(function (id) { if (!byId(Number(id))) delete S.selected[id]; });
      renderAccounts(); renderLaunch(); renderBackupScope(); renderNav(); renderLive();
      if (S.profiles.length) loadProfiles(); // group sizes and removed accounts change the counts
    } else if (name === 'clients') { CL = d; paintClients(); }
    else if (name === 'multi') { if (S.settings) { S.settings.multiState = d.state; renderNav(); } }
    else if (name === 'launchRun') { S.run = d; if (!d.active) S.cancelling = false; renderRun(); renderProfiles(); }
    else if (name === 'status') { S.statusText = d.text || ''; renderStatus(); }
    else if (name === 'importProgress' && imp) { imp.done = d.done; renderImportProgress(currentAddBody()); }
    else if (name === 'importItem' && imp) { imp.results.push(d); imp.done = d.line; renderImportProgress(currentAddBody()); }
    else if (name === 'winState') winIcons(d.maximized);
    else if (name === 'liveState') { LV.hung = d.hung; LV.small = d.small; renderLive(); }
    else if (name === 'liveSpot') {
      if (d.pid && !d.message) spotlight(d.pid); // the user brought that window up outside the page
      else { LV.spot = d.pid; if (d.message) toast(d.message, true); LV.sent = ' '; renderLive(); }
    }
    else if (name === 'dialog') { call('dialogShown', { id: d.id }).catch(function () {}); nd.queue.push(d); ndShow(); }
    else if (name === 'dialogClose') { nd.queue = nd.queue.filter(function (q) { return q.id !== d.id; }); if (nd.cur && nd.cur.id === d.id) ndFinish(); }
    else if (name === 'missingAssets') { if (dialogOpen()) missQueue.push(d); else openMissing(d); }
    else if (name === 'serverRegion') {
      G.sv.servers.forEach(function (s) { if (s.id === d.id) { s.region = d.region; s.regionLoaded = d.regionLoaded; s.ping = d.ping; s.score = d.score; s.scoreTip = d.scoreTip; s.block = d.block; } });
      if (S.view === 'games' && G.tab === 'servers') renderServers();
    } else if (name === 'serversRegionsDone') {
      G.sv.regionBusy = false; if (d.error) toast(d.error, true);
      G.sv.servers.forEach(function (s) { if (s.region === 'Loading') s.region = 'Failed'; });
      if (S.view === 'games' && G.tab === 'servers') renderServers();
    } else if (name === 'serversFind') {
      var sv = G.sv;
      if (d.state === 'progress') { sv.findText = 'searched ' + plural(d.page, 'page', 'pages') + '…'; }
      else {
        sv.finding = false;
        if (d.state === 'error') { sv.error = d.error || 'The search failed.'; sv.loaded = true; }
        else if (d.outcome === 'found' && d.server) { sv.servers = [d.server]; sv.note = 'Found the player in this server.'; }
        else if (d.outcome === 'cancelled') sv.note = 'Search cancelled.';
        else sv.note = 'That player was not found in any public server.';
      }
      if (S.view === 'games' && G.tab === 'servers') renderServers();
    }
    else if (name === 'importDone' && imp) { imp.final = d; imp.done = d.done; dialogLocked = false; renderImportProgress(currentAddBody()); }
  }

  // ---------- actions ----------
  // ---------- launching ----------
  var RUN_BUSY = 'A launch run is already in progress. Cancel it or wait for it to finish.';

  // What launching these accounts would close, or null. Every launch route asks this first.
  function launchRisk(ids) {
    var st = S.settings || {}, on = st.multiState === 'active';
    if (!ids.length) return null;
    var closes = !on ? CL.clients.length : !st.autoCloseLast ? 0 : CL.clients.filter(function (c) { return ids.indexOf(c.userId) >= 0; }).length;
    var onlyLast = !on && ids.length > 1;
    if (!closes && !onlyLast) return null;
    var why = on ? 'Each account keeps one game open, so its running game is closed first'
      : st.multiState === 'waiting' ? 'Multi-Roblox is still waiting for Roblox to close, so only one game can be open'
      : 'Multi-Roblox is off, so only one game can be open';
    return { title: closes ? 'This closes ' + plural(closes, 'running game', 'running games') : 'Only one game stays open',
      text: why + (onlyLast ? ' and only the last account would stay open.' : '.') + (!on && !st.multiRoblox ? " Use Multi-Roblox with caution: Roblox doesn't support it." : ''), canTurnOn: !on && !st.multiRoblox };
  }

  // Resolves true when the launch may go ahead.
  function guardLaunch(ids) {
    var r = launchRisk(ids);
    if (!r) return Promise.resolve(true);
    return new Promise(function (resolve) {
      var done = function (v) { closeDialog(); resolve(v); };
      openDialog(h('div', { class: 'dialog narrow guard', role: 'dialog', 'aria-label': r.title },
        h('div', null, h('h2', { text: r.title }), h('p', { class: 'dsub', text: r.text })),
        h('div', { class: 'dfoot' },
          h('button', { class: 'btn btn-quiet', autofocus: true, on: { click: function () { done(false); } } }, 'Cancel'),
          r.canTurnOn ? h('button', { class: 'btn', on: { click: function () { done(false); setSetting('multiRoblox', true); } } }, 'Turn on Multi-Roblox') : null,
          h('button', { class: 'btn btn-warn', on: { click: function () { done(true); } } }, 'Launch anyway'))));
    });
  }

  // The one Join: the panel, game cards, favorites and servers all come here. Several accounts go through a launch run.
  function startJoin(place, job) {
    var ids = selIds(), n = ids.length, many = n > 1 && n <= 50 && !(S.settings || {}).asyncJoin; // a launch run takes 50 accounts and has its own pace
    place = String(place).trim();
    if (!ids.length) { toast('Select an account on the Accounts page first.', true); return; }
    if (!place) { toast("Enter a game's Place ID.", true); return; }
    if (many && S.run && S.run.active) { toast(RUN_BUSY, true); return; }
    guardLaunch(ids).then(function (yes) {
      if (!yes) return;
      if (!many) return call('join', { userIds: ids, placeId: place, jobId: job }).then(function (r) { setPlace(r.placeId); $('#job').value = r.jobId; toast('Launching ' + plural(n, 'account', 'accounts') + '…'); }).catch(fail);
      return call('launchStart', { userIds: ids, placeId: place, jobId: job, concurrency: 1, delaySeconds: defaultDelay(), skipRunning: false, useSaved: true }).then(function (r) {
        setPlace(place); $('#job').value = job; S.run = r.run; S.cancelling = false; showView('accounts'); renderRun(); renderProfiles(); toast('Launch run started.');
      }).catch(fail);
    });
  }
  function doJoin() { startJoin($('#place').value, $('#job').value); }

  // ---------- the game's name under Place ID ----------
  var placeNames = {}, placeTimer = null, placeWanted = 0;
  function showPlaceName() {
    var id = parseId($('#place').value), el = $('#place-name');
    placeWanted = id; clearTimeout(placeTimer);
    el.textContent = el.title = placeNames[id] || '';
    if (!id || placeNames[id]) return;
    placeTimer = setTimeout(function () {
      call('placeName', { placeId: id }).then(function (r) {
        if (r.name) placeNames[id] = r.name;
        if (placeWanted === id) el.textContent = el.title = r.name || '';
      }).catch(function () {});
    }, 500);
  }
  function setPlace(v) { $('#place').value = String(v); showPlaceName(); }
  function doFollow() {
    var ids = selIds();
    if (!ids.length) { toast('Select an account first.', true); return; }
    askText({ title: 'Follow a user', sub: 'The selected account(s) join the same server as this user, if they allow it.', label: 'Roblox username', value: S.follow, max: 50, ok: 'Follow' }).then(function (v) {
      if (v === null) return;
      S.follow = v.trim();
      if (!S.follow) { toast('Enter the username to follow.', true); return; }
      guardLaunch(ids).then(function (yes) {
        if (yes) call('follow', { userIds: ids, username: S.follow }).then(function () { toast('Looking up ' + S.follow + '…'); }).catch(fail);
      });
    });
  }
  function doRemove() { var ids = selIds(); if (!ids.length) return; call('remove', { userIds: ids }).then(function (r) { if (r.removed) toast('Removed.'); }).catch(fail); }
  function doCheck() { var ids = selIds(); if (!ids.length) { toast('Select the accounts to check first.', true); return; } call('checkSessions', { userIds: ids }).catch(fail); }
  function doFavorite() {
    var sel = selAccounts(); if (!sel.length) return;
    var value = !sel.every(function (a) { return a.favorite; });
    call('setFavorite', { userIds: sel.map(function (a) { return a.userId; }), value: value }).catch(fail);
  }
  function splitTags(v) { return v.split(',').map(function (t) { return t.trim(); }).filter(Boolean); }
  function doTags() {
    var sel = selAccounts(); if (!sel.length) return;
    if (sel.length > 1) return doTagsMany(sel);
    askText({ title: 'Edit tags', label: 'Comma-separated tags', value: (sel[0].tags || []).join(', '), max: 400, ok: 'Save' }).then(function (v) {
      if (v === null) return;
      call('setTags', { userIds: [sel[0].userId], tags: splitTags(v) }).catch(fail);
    });
  }
  // several accounts: add and remove, so each keeps its other tags
  function doTagsMany(sel) {
    var have = Object.create(null);
    sel.forEach(function (a) { (a.tags || []).forEach(function (t) { have[t.toLowerCase()] = t; }); });
    var add = h('input', { class: 'field', maxlength: 400, autocomplete: 'off', spellcheck: 'false', placeholder: 'Comma-separated tags' });
    var list = h('div', { class: 'checklist', role: 'group', 'aria-label': 'Remove tags' }, Object.keys(have).sort().map(function (k) {
      return h('label', null, h('input', { type: 'checkbox', data: { tag: k } }), have[k]);
    }));
    openDialog(h('form', { class: 'dialog narrow', role: 'dialog', 'aria-label': 'Edit tags', on: { submit: function (e) {
      e.preventDefault();
      var adds = splitTags(add.value), drop = Object.create(null), calls = Object.create(null), bad = false;
      $$('input:checked', list).forEach(function (c) { drop[c.dataset.tag] = true; });
      sel.forEach(function (a) {
        var next = (a.tags || []).filter(function (t) { return !drop[t.toLowerCase()]; });
        adds.forEach(function (t) { if (!next.some(function (x) { return x.toLowerCase() === t.toLowerCase(); })) next.push(t); });
        var key = JSON.stringify(next);
        if (key === JSON.stringify(a.tags || [])) return;
        if (next.length > 20 || next.some(function (t) { return t.length > 30; })) bad = true;
        (calls[key] || (calls[key] = { tags: next, userIds: [] })).userIds.push(a.userId);
      });
      if (bad) { toast('Tags must be short words (30 characters, at most 20 tags).', true); return; }
      closeDialog();
      Object.keys(calls).forEach(function (k) { call('setTags', calls[k]).catch(fail); });
    } } },
      h('h2', { text: 'Edit tags for ' + sel.length + ' accounts' }),
      h('label', { class: 'lbl-col' }, 'Add tags', add),
      list.firstChild ? h('div', { class: 'lbl-col' }, 'Remove tags', list) : null,
      h('div', { class: 'dfoot' }, h('button', { type: 'button', class: 'btn btn-quiet', on: { click: closeDialog } }, 'Cancel'), h('button', { type: 'submit', class: 'btn btn-primary' }, 'Save'))));
  }
  function doGroup() {
    var sel = selAccounts(); if (!sel.length) return;
    askText({ title: 'Move to group', label: 'Group name', value: sel[0].group || '', max: 50, ok: 'Move', sub: 'Name groups with a number first (for example 1 Main) to sort them; the number is hidden.' }).then(function (v) {
      if (v === null) return;
      call('setGroup', { userIds: sel.map(function (a) { return a.userId; }), name: v }).catch(fail);
    });
  }

  // ---------- launch planner, profiles, custom fields ----------
  function dur(s) {
    if (s < 60) return (Math.round(s * 10) / 10) + ' s';
    var t = Math.round(s), m = Math.floor(t / 60), r = t % 60;
    return m + ' min' + (r ? ' ' + r + ' s' : '');
  }
  function nameOf(id) { var a = byId(id); return a ? label(a) : 'Account ' + id; }
  function defaultDelay() { return Math.max(0.5, Number((S.settings || {}).launchDelay) || 8); }
  // the same limits the app enforces (LaunchPlanner); the app checks again
  function readOpts(conc, delay) {
    var c = Number(conc.value), d = Number(delay.value);
    if (conc.value === '' || !isFinite(c) || c !== Math.round(c) || c < 1 || c > 10) return 'Clients per wave must be 1 to 10.';
    if (delay.value === '' || !isFinite(d) || d < 0.5 || d > 300) return 'The delay must be 0.5 to 300 seconds.';
    return { concurrency: c, delaySeconds: d };
  }
  function numField(text, v, min, max, step) { return h('label', { class: 'lbl-col' }, text, h('input', { class: 'field', type: 'number', min: min, max: max, step: step, value: String(v) })); }

  function openPlanner() {
    var sel = selAccounts();
    if (!sel.length) { toast('Select the accounts to launch first.', true); return; }
    if (S.run && S.run.active) { toast(RUN_BUSY, true); return; }
    var ids = sel.map(function (a) { return a.userId; });
    var place = h('input', { class: 'field mono-in', value: $('#place').value, inputmode: 'numeric', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Place ID' });
    var job = h('input', { class: 'field mono-in', value: $('#job').value, placeholder: 'Any server', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Job ID (optional)' });
    var concL = numField('Clients per wave (1 to 10)', 1, 1, 10, 1), delayL = numField('Delay between waves, seconds (0.5 to 300)', defaultDelay(), 0.5, 300, 0.5);
    var conc = $('input', concL), delay = $('input', delayL);
    var skip = h('input', { type: 'checkbox', checked: true });
    var sum = h('div', { class: 'plan-sum', role: 'status' }), tbl = h('div'), skipped = h('div', { class: 'pskip' }), note = h('p', { class: 'plan-note' });
    var err = h('div', { class: 'formerr', role: 'alert' });
    var start = h('button', { class: 'btn btn-primary', disabled: true }, 'Start');
    var multi = h('div', { class: 'warnbox', role: 'alert', hidden: true });
    var turnOn = h('button', { class: 'btn btn-primary', hidden: true, on: { click: function () { setSetting('multiRoblox', true).then(function () { refresh(); }); } } }, 'Turn on Multi-Roblox');
    var expired = h('p', { class: 'plan-note bad', hidden: true });
    var run = 0, timer = null, plan = null;

    function show(p, text) {
      plan = p; clear(tbl); clear(skipped);
      note.className = 'plan-note' + (!p || p.error ? ' bad' : '');
      if (!p) { sum.textContent = ''; note.textContent = text || ''; start.disabled = true; multi.hidden = turnOn.hidden = expired.hidden = true; return; }
      note.textContent = p.explanation;
      var risk = launchRisk(p.entries.map(function (e) { return e.userId; }));
      multi.hidden = !risk; multi.textContent = risk ? risk.title + '. ' + risk.text : '';
      turnOn.hidden = !(risk && risk.canTurnOn);
      start.className = 'btn ' + (risk ? 'btn-warn' : 'btn-primary'); start.textContent = risk ? 'Start anyway' : 'Start';
      var old = p.entries.filter(function (e) { return (byId(e.userId) || {}).sessionStatus === 'Expired'; }).length;
      expired.hidden = !old; expired.textContent = old + (old === 1 ? ' account needs a new login and will probably fail.' : ' accounts need a new login and will probably fail.');
      start.disabled = !!p.error || !p.entries.length || !place.value.trim();
      if (p.error) { sum.textContent = ''; return; }
      sum.textContent = plural(p.entries.length, 'launch', 'launches') + ' · ' + plural(p.waveCount, 'wave', 'waves') + (p.entries.length ? ' · last launch starts after about ' + dur(p.etaSeconds) : '');
      if (p.entries.length) {
        var body = h('tbody');
        p.entries.forEach(function (e, i) {
          body.appendChild(h('tr', null, h('td', { class: 'dim', text: String(i + 1) }), h('td', { class: 'ell' }, nameOf(e.userId), (byId(e.userId) || {}).sessionStatus === 'Expired' ? [' ', h('span', { class: 'pill expired', text: 'Expired' })] : null), h('td', { class: 'prio' + (e.priority > 0 ? ' hi' : ''), text: String(e.priority) }), h('td', { text: 'Wave ' + e.wave }), h('td', { class: 'dim', text: '+' + dur(e.startAt) })));
        });
        tbl.appendChild(h('div', { class: 'plan-wrap' }, h('table', { class: 't' },
          h('thead', null, h('tr', null, h('th', { scope: 'col', class: 'c-n', text: '#' }), h('th', { scope: 'col', text: 'Account' }), h('th', { scope: 'col', class: 'c-p', text: 'Priority' }), h('th', { scope: 'col', class: 'c-w', text: 'Wave' }), h('th', { scope: 'col', class: 'c-s', text: 'Starts' }))), body)));
      }
      if (p.skippedCount) {
        p.skipped.forEach(function (s) { skipped.appendChild(h('div', { text: nameOf(s.userId) + ': ' + s.reason })); });
        if (p.skippedCount > p.skipped.length) skipped.appendChild(h('div', { text: '… and ' + (p.skippedCount - p.skipped.length) + ' more' }));
      }
    }
    function refresh() {
      clearTimeout(timer); err.textContent = '';
      var o = readOpts(conc, delay);
      if (typeof o === 'string') { run++; show(null, o); return; }
      var my = ++run;
      timer = setTimeout(function () {
        call('launchPlan', { userIds: ids, concurrency: o.concurrency, delaySeconds: o.delaySeconds, skipRunning: skip.checked }).then(function (p) { if (my === run) show(p); }).catch(function (e) { if (my === run) show(null, e.message); });
      }, 200);
    }
    [conc, delay, skip].forEach(function (el) { el.addEventListener('input', refresh); el.addEventListener('change', refresh); });
    place.addEventListener('input', function () { if (plan) start.disabled = !!plan.error || !plan.entries.length || !place.value.trim(); });
    start.addEventListener('click', function () {
      var o = readOpts(conc, delay); if (typeof o === 'string') { err.textContent = o; return; }
      start.disabled = true; err.textContent = '';
      call('launchStart', { userIds: ids, placeId: place.value, jobId: job.value, concurrency: o.concurrency, delaySeconds: o.delaySeconds, skipRunning: skip.checked }).then(function (r) {
        S.run = r.run; S.cancelling = false; closeDialog(); renderRun(); renderProfiles(); toast('Launch run started.');
      }).catch(function (e) { err.textContent = e.message; start.disabled = false; });
    });
    openDialog(h('div', { class: 'dialog planner', role: 'dialog', 'aria-label': 'Launch selected accounts' },
      h('div', { class: 'dhead' },
        h('div', null, h('h1', { text: 'Launch selected' }), h('p', { class: 'dsub', text: plural(ids.length, 'account', 'accounts') + '. Launching in waves keeps Roblox from being flooded.' })),
        h('button', { class: 'icon-btn', 'aria-label': 'Close', on: { click: closeDialog } }, svg('M6 6l12 12M18 6 6 18'))),
      multi,
      h('div', { class: 'pgrid' }, h('label', { class: 'lbl-col' }, 'Place ID', place), h('label', { class: 'lbl-col' }, 'Job ID (optional)', job)),
      h('div', { class: 'pgrid' }, concL, delayL),
      h('label', { class: 'chk' }, skip, 'Skip accounts that are already in game'),
      sum, tbl, expired, skipped, note, err,
      h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-quiet', on: { click: closeDialog } }, 'Cancel'), turnOn, start)));
    refresh();
  }

  // ----- progress panel -----
  function runStateText(r) {
    if (r.state === 'preparing') return 'Checking who is already in game…';
    if (r.state === 'running') return S.cancelling ? 'Cancelling… launches that already started will finish.' : 'Launching wave ' + r.wave + ' of ' + r.waves;
    if (r.state === 'waiting') {
      var left = r.nextAt ? Math.max(0, Math.ceil((r.nextAt - Date.now()) / 1000)) : 0;
      return (S.cancelling ? 'Cancelling… ' : '') + 'Next wave in ' + left + ' s' + (r.penalty > 0 ? ' (includes an extra ' + dur(r.penalty) + ' pause after errors)' : '');
    }
    if (r.state === 'cancelled') return 'Cancelled. Clients that were already open were left running.';
    if (r.state === 'stopped') return r.stop || 'The run stopped.';
    return r.stop || (r.launched === 0 && r.failed > 0 ? 'Finished, but no account launched.' : 'Finished.');
  }

  function renderRun() {
    var p = $('#runpanel'), r = S.run;
    if (!r || r.state === 'idle') { p.hidden = true; return; }
    p.hidden = false; clear(p);
    p.className = 'runpanel' + (r.state === 'stopped' ? ' stopped' : '');
    var done = r.launched + r.failed + r.cancelled, pct = r.total ? Math.round(100 * done / r.total) : 0;
    var fill = h('div', { class: r.failed > 0 && r.launched === 0 ? 'bad' : '' });
    var stateEl = h('div', { class: 'rp-state' + (r.state === 'stopped' ? ' warn' : ''), id: 'rp-state', role: 'status', text: runStateText(r) });
    var counts = h('div', { class: 'rp-counts' },
      h('span', null, h('b', { text: String(r.launched) }), ' launched'), h('span', null, h('b', { text: String(r.skipped) }), ' skipped'), h('span', null, h('b', { text: String(r.failed) }), ' failed'),
      r.cancelled ? h('span', null, h('b', { text: String(r.cancelled) }), ' cancelled') : null, r.queued ? h('span', null, h('b', { text: String(r.queued) }), ' waiting') : null);
    var list = h('div', { class: 'rp-list' });
    r.items.forEach(function (it) {
      var msg = it.state === 'launched' ? 'Launched (wave ' + it.wave + ')' : it.state === 'launching' ? 'Launching…' : it.state === 'queued' ? (it.message || 'Waiting for wave ' + it.wave) : (it.message || '');
      list.appendChild(h('div', { class: 'rrow' }, h('i', { class: it.state }), h('span', { class: 'rn', text: nameOf(it.userId) }), h('span', { class: 'rm' + (it.state === 'failed' ? ' bad' : ''), text: msg })));
    });
    var btn = r.active
      ? h('button', { class: 'btn btn-warn btn-sm', disabled: !!S.cancelling, on: { click: function () { S.cancelling = true; renderRun(); call('launchCancel').catch(fail); } } }, S.cancelling ? 'Cancelling…' : 'Cancel')
      : h('button', { class: 'btn btn-sm', on: { click: function () { S.run = null; renderRun(); renderProfiles(); } } }, 'Dismiss');
    p.appendChild(h('div', { class: 'rp-top' }, h('b', { text: (r.active ? 'Launching · ' : 'Launch · ') + (r.title || 'accounts') }), btn));
    p.appendChild(stateEl);
    p.appendChild(h('div', { class: 'bar', 'aria-hidden': 'true' }, fill));
    fill.style.width = pct + '%'; // CSSOM, allowed by the CSP
    p.appendChild(counts);
    if (r.items.length) p.appendChild(list);
  }
  setInterval(function () { if (S.run && S.run.state === 'waiting') { var el = $('#rp-state'); if (el) el.textContent = runStateText(S.run); } }, 500);

  // ----- profiles -----
  function loadProfiles() { return call('profilesList').then(function (r) { S.profiles = r.profiles || []; renderProfiles(); }).catch(function () {}); }

  function renderProfiles() {
    var box = $('#profiles'); if (!box) return; clear(box);
    var busy = !!(S.run && S.run.active);
    if (!S.profiles.length) { box.appendChild(h('div', { class: 'cf-empty', text: 'Save a place, a set of accounts and wave options, then launch it in one click.' })); return; }
    S.profiles.forEach(function (p) {
      var meta = 'Place ' + p.placeId + ' · ' + (p.target.type === 'group' ? groupTitle(p.target.group) : 'chosen accounts') + ' · ' + plural(p.count, 'account', 'accounts') + (p.missing ? ' (' + p.missing + ' removed)' : '');
      box.appendChild(h('div', { class: 'prow' },
        h('div', { class: 'pi' }, h('b', { text: p.name, title: p.name }), h('span', { text: meta, title: meta })),
        h('button', { class: 'btn btn-xs btn-primary', disabled: busy || !p.count, title: busy ? 'A launch run is already in progress' : 'Launch this profile now', 'aria-label': 'Launch ' + p.name, on: { click: function () {
          var go = function () { call('profileLaunch', { id: p.id }).then(function (r) { S.run = r.run; S.cancelling = false; renderRun(); renderProfiles(); toast(r.missing ? 'Launching. ' + plural(r.missing, 'account', 'accounts') + ' in this profile no longer exist.' : 'Launching ' + p.name + '…'); }).catch(fail); };
          var t = p.target, ids = (t.type === 'group' ? S.accounts.filter(function (a) { return (a.group || 'Default') === t.group; }) : t.userIds.map(byId).filter(Boolean))
            .filter(function (a) { return !(p.options.skipRunning && inGame(a)); }).map(function (a) { return a.userId; });
          guardLaunch(ids).then(function (yes) { if (yes) go(); });
        } } }, 'Launch'),
        h('button', { class: 'btn btn-xs', 'aria-label': 'Edit ' + p.name, on: { click: function () { openProfile(p); } } }, 'Edit')));
    });
  }

  function openProfile(p) {
    var sel = selAccounts(), picked = {};
    (p ? p.target.userIds : sel.map(function (a) { return a.userId; })).forEach(function (id) { picked[id] = true; });
    var type = p ? p.target.type : (sel.length ? 'accounts' : 'group');
    var name = h('input', { class: 'field', maxlength: 50, value: p ? p.name : '', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Profile name' });
    var place = h('input', { class: 'field mono-in', value: p ? String(p.placeId) : $('#place').value, inputmode: 'numeric', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Place ID' });
    var job = h('input', { class: 'field mono-in', maxlength: 500, value: p ? p.jobId : $('#job').value, placeholder: 'Any server', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Job ID, VIP code or private server link (optional)' });
    var gsel = h('select', { class: 'field', 'aria-label': 'Group' });
    var keys = groups(S.accounts).map(function (g) { return g.key; });
    if (p && p.target.group && keys.indexOf(p.target.group) < 0) keys.push(p.target.group);
    keys.forEach(function (k) { gsel.appendChild(h('option', { value: k, text: groupTitle(k) })); });
    if (p && p.target.group) gsel.value = p.target.group;
    var list = h('div', { class: 'checklist', role: 'group', 'aria-label': 'Accounts' });
    S.accounts.slice().sort(function (a, b) { return label(a).toLowerCase() < label(b).toLowerCase() ? -1 : 1; }).forEach(function (a) {
      list.appendChild(h('label', null, h('input', { type: 'checkbox', checked: !!picked[a.userId], data: { uid: String(a.userId) } }), label(a)));
    });
    var gBtn = h('button', { 'aria-pressed': 'false', on: { click: function () { type = 'group'; sync(); } } }, 'A group');
    var aBtn = h('button', { 'aria-pressed': 'false', on: { click: function () { type = 'accounts'; sync(); } } }, 'Chosen accounts');
    var targetBox = h('div', { class: 'stack' });
    function sync() {
      gBtn.setAttribute('aria-pressed', type === 'group' ? 'true' : 'false'); aBtn.setAttribute('aria-pressed', type === 'accounts' ? 'true' : 'false');
      clear(targetBox);
      if (type === 'group') targetBox.appendChild(h('label', { class: 'lbl-col' }, 'Launch every account in', gsel, h('span', { class: 'hint2', text: 'Accounts added to the group later are included too.' })));
      else targetBox.appendChild(list);
    }
    var concL = numField('Clients per wave (1 to 10)', p ? p.options.concurrency : 1, 1, 10, 1), delayL = numField('Delay between waves, seconds', p ? p.options.delaySeconds : defaultDelay(), 0.5, 300, 0.5);
    var conc = $('input', concL), delay = $('input', delayL);
    var skip = h('input', { type: 'checkbox', checked: p ? p.options.skipRunning : true });
    var err = h('div', { class: 'formerr', role: 'alert' });
    var save = h('button', { class: 'btn btn-primary' }, 'Save');
    save.addEventListener('click', function () {
      err.textContent = '';
      var pid = parseId(place.value), o = readOpts(conc, delay);
      if (!name.value.trim()) { err.textContent = 'Enter a name.'; return; }
      if (!pid) { err.textContent = "Enter a game's Place ID."; return; }
      if (typeof o === 'string') { err.textContent = o; return; }
      var target = { type: type };
      if (type === 'group') target.group = gsel.value;
      else { target.userIds = $$('input[data-uid]', list).filter(function (c) { return c.checked; }).map(function (c) { return Number(c.dataset.uid); }); if (!target.userIds.length) { err.textContent = 'Choose at least one account.'; return; } }
      save.disabled = true;
      call('profileSave', { id: p ? p.id : undefined, name: name.value, placeId: pid, jobId: job.value, target: target, options: { concurrency: o.concurrency, delaySeconds: o.delaySeconds, skipRunning: skip.checked } }).then(function (r) {
        S.profiles = r.profiles; renderProfiles(); closeDialog(); toast('Profile saved.');
      }).catch(function (e) { err.textContent = e.message; save.disabled = false; });
    });
    var del = p ? h('button', { class: 'btn btn-warn spacer', on: { click: function () {
      askConfirm({ title: 'Delete "' + p.name + '"?', sub: 'The profile is removed. Your accounts are not touched.', ok: 'Delete' }).then(function (yes) {
        if (yes) call('profileDelete', { id: p.id }).then(function (r) { S.profiles = r.profiles; renderProfiles(); toast('Profile deleted.'); }).catch(fail);
      });
    } } }, 'Delete…') : null;
    openDialog(h('div', { class: 'dialog planner', role: 'dialog', 'aria-label': p ? 'Edit profile' : 'New profile' },
      h('div', { class: 'dhead' },
        h('div', null, h('h1', { text: p ? 'Edit profile' : 'New profile' }), h('p', { class: 'dsub', text: 'A saved place, the accounts to launch and how to wave them. No logins are stored in it.' })),
        h('button', { class: 'icon-btn', 'aria-label': 'Close', on: { click: closeDialog } }, svg('M6 6l12 12M18 6 6 18'))),
      h('label', { class: 'lbl-col' }, 'Name', name),
      h('div', { class: 'pgrid' }, h('label', { class: 'lbl-col' }, 'Place ID', place), h('label', { class: 'lbl-col' }, 'Server (optional)', job)),
      h('div', null, h('div', { class: 'lbl' }, 'Accounts'), h('div', { class: 'seg', role: 'group', 'aria-label': 'Which accounts' }, gBtn, aBtn)),
      targetBox,
      h('div', { class: 'pgrid' }, concL, delayL),
      h('label', { class: 'chk' }, skip, 'Skip accounts that are already in game'),
      err, h('div', { class: 'dfoot' }, del, h('button', { class: 'btn btn-quiet', on: { click: closeDialog } }, 'Cancel'), save)));
    sync();
  }

  // ----- priority and custom fields -----
  function doPriority() {
    var sel = selAccounts(); if (!sel.length) return;
    askText({ title: sel.length === 1 ? 'Launch priority' : 'Launch priority for ' + sel.length + ' accounts', sub: 'A number from 0 to 10. Higher launches first when launching in waves.', label: 'Priority (0 to 10)', value: String(sel[0].priority || 0), max: 2, ok: 'Save' }).then(function (v) {
      if (v === null) return;
      var n = Number(v.trim());
      if (v.trim() === '' || !isFinite(n) || n !== Math.round(n) || n < 0 || n > 10) { toast('Enter a whole number from 0 to 10.', true); return; }
      call('setPriority', { userIds: sel.map(function (a) { return a.userId; }), value: n }).catch(fail);
    });
  }

  function fieldNames() {
    var seen = {}, out = [];
    S.accounts.forEach(function (a) { (a.customFields || []).forEach(function (f) { if (!seen[f.name]) { seen[f.name] = true; out.push(f.name); } }); });
    return out.sort(function (x, y) { return x.toLowerCase() < y.toLowerCase() ? -1 : 1; });
  }
  function fieldValue(a, name) { var f = (a.customFields || []).filter(function (x) { return x.name === name; })[0]; return f ? f.value : ''; }
  function showPrio() { return !!(S.settings && S.settings.sortPriority) || S.accounts.some(function (a) { return a.priority > 0; }); }
  function custColumn() { return (S.settings && S.settings.customColumn) || ''; }

  var cfSig = '';
  function cfRow(name, value) {
    var n = h('input', { class: 'field', maxlength: 30, value: name, placeholder: 'Name', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Field name' });
    var v = h('input', { class: 'field', maxlength: 100, value: value, placeholder: 'Value', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Field value' });
    var row = h('div', { class: 'cf-row' }, n, v, h('button', { class: 'icon-btn', 'aria-label': 'Remove field', on: { click: function () { row.remove(); saveFields(); } } }, svg('M6 6l12 12M18 6 6 18')));
    n.addEventListener('change', saveFields); v.addEventListener('change', saveFields);
    return row;
  }
  function renderFields(a) {
    var list = $('#cf-list'), sig = a.userId + '|' + JSON.stringify(a.customFields || []);
    if (sig === cfSig || list.contains(document.activeElement)) return; // don't rebuild under the user's cursor
    cfSig = sig; clear(list);
    var fs = a.customFields || [];
    if (!fs.length) list.appendChild(h('div', { class: 'cf-empty', text: 'None yet. Track a level, gems, or anything else.' }));
    fs.forEach(function (f) { list.appendChild(cfRow(f.name, f.value)); });
  }
  function addFieldRow() {
    var list = $('#cf-list'), rows = $$('.cf-row', list);
    if (rows.length >= 20) { toast('An account can have at most 20 custom fields.', true); return; }
    var e = $('.cf-empty', list); if (e) e.remove();
    var r = cfRow('', ''); list.appendChild(r); $('input', r).focus();
  }
  function saveFields() {
    var sel = selAccounts(); if (sel.length !== 1) return;
    var fields = [], bad = false;
    $$('.cf-row', $('#cf-list')).forEach(function (r) {
      var i = $$('input', r), n = i[0].value.trim(), v = i[1].value;
      if (!n && !v.trim()) return;
      if (!n) { bad = true; return; }
      fields.push({ name: n, value: v });
    });
    if (bad) { toast('Give each field a name.', true); return; }
    call('setCustomFields', { userId: sel[0].userId, fields: fields }).catch(fail);
  }

  // ---------- servers & games ----------
  var G = {
    tab: 'servers',
    sv: { run: 0, servers: [], loaded: false, busy: false, vipBusy: false, more: null, error: '', note: '', sel: null, sort: '', dir: 1, regionBusy: false, finding: false, findText: '', listed: 0 },
    gm: { games: null, loading: false, error: '', page: 0, more: false, list: false, term: '' },
    fv: { items: null, loading: false, error: '', list: false },
    un: { places: null, loading: false, error: '' },
    of: { outfits: null, loading: false, error: '', user: '' },
    wt: null, wtError: ''
  };
  var TABS = [['servers', 'Servers'], ['games', 'Games'], ['favorites', 'Favorites'], ['universe', 'Universe'], ['outfits', 'Outfits'], ['watcher', 'Watcher']];

  function parseId(v) {
    v = String(v || '').trim();
    var m = /\/games\/(\d+)/.exec(v); if (m) v = m[1];
    if (!/^\d{1,15}$/.test(v)) return 0;
    var n = Number(v); return n > 0 ? n : 0;
  }
  function actorId() { var a = selIds(); return a.length ? a[0] : null; }
  function needActor() { var id = actorId(); if (id === null) toast('Select an account on the Accounts page first.', true); return id; }
  function fmt(n) { return Number(n || 0).toLocaleString(); }
  function loadingBox(text) { return h('div', { class: 'state', role: 'status' }, h('span', { class: 'spin', 'aria-hidden': 'true' }), text); }
  function stateBox(title, text, cls, action) {
    return h('div', { class: 'empty ' + (cls || '') }, h('h2', { text: title }), text ? h('p', { text: text }) : null, action ? h('div', { class: 'row' }, action) : null);
  }

  function renderActor() {
    var el = $('#g-actor'); if (!el) return;
    var sel = selAccounts();
    el.textContent = sel.length === 0 ? 'No account selected. Pick one on the Accounts page to join games or use private servers.'
      : sel.length === 1 ? 'Acting as ' + label(sel[0]) : 'Joining with ' + sel.length + ' selected accounts; account actions use ' + label(sel[0]) + '.';
  }

  function renderTabs() {
    var box = $('#gtabs'); clear(box);
    TABS.forEach(function (t) {
      box.appendChild(h('button', { 'aria-pressed': G.tab === t[0] ? 'true' : 'false', on: { click: function () { showGTab(t[0]); } } }, t[1]));
    });
    $$('[data-gpane]').forEach(function (el) { el.hidden = el.dataset.gpane !== G.tab; });
  }

  function showGTab(t) {
    G.tab = t; renderTabs(); renderActor();
    if (t === 'servers') { var p = $('#sv-place'); if (document.activeElement !== p) p.value = $('#place').value; renderServers(); }
    else if (t === 'games') { renderRecent(); if (G.gm.games === null && !G.gm.loading) searchGames(0, true); else renderGames(); }
    else if (t === 'favorites') loadFavorites();
    else if (t === 'universe') renderUniverse();
    else if (t === 'outfits') renderOutfits();
    else if (t === 'watcher') loadWatcher();
  }

  // joins with every selected account, exactly like the Join button on the Accounts page
  function joinPlace(place, job) { startJoin(place, job || ''); }
  function usePlace(place, job) {
    setPlace(place); $('#job').value = job || '';
    toast('Place' + (job ? ' and server' : '') + ' set in the launch panel.');
  }
  function copy(text, what) { call('copyText', { text: String(text) }).then(function () { toast('Copied ' + what + '.'); }).catch(fail); }

  // ----- servers -----
  function listedPlace() { return parseId($('#sv-other').value) || parseId($('#sv-place').value); }

  function sortedServers() {
    var sv = G.sv, list = sv.servers.slice();
    if (sv.sort) {
      var k = sv.sort;
      list.sort(function (a, b) { var x = a[k], y = b[k]; if (x === null || x === undefined) x = -1; if (y === null || y === undefined) y = -1; return (x - y) * sv.dir; });
    }
    return list;
  }

  function renderServers() {
    var sv = G.sv, box = $('#sv-body'); if (!box) return; clear(box);
    var st = $('#sv-status'); clear(st);
    var parts = [];
    if (sv.servers.length) parts.push(plural(sv.servers.length, 'server', 'servers'));
    if (sv.busy) parts.push('loading more…');
    if (sv.vipBusy) parts.push('loading private servers…');
    if (sv.finding) parts.push(sv.findText || 'searching for the player…');
    if (sv.regionBusy) parts.push('looking up regions…');
    if (sv.note) parts.push(sv.note);
    st.appendChild(document.createTextNode(parts.join(' · ')));
    $('#sv-load').textContent = sv.busy || sv.finding ? 'Cancel' : 'Load servers';
    $('#sv-find').disabled = sv.busy || sv.finding;

    if (sv.error && !sv.servers.length) { box.appendChild(stateBox("Couldn't load servers", sv.error, 'err', h('button', { class: 'btn', on: { click: loadServers } }, 'Try again'))); return; }
    if (sv.busy && !sv.servers.length) { box.appendChild(loadingBox('Asking Roblox for servers…')); return; }
    if (sv.finding && !sv.servers.length) { box.appendChild(loadingBox(sv.findText || 'Searching for the player…')); return; }
    if (!sv.loaded) { box.appendChild(stateBox('No servers loaded', 'Enter a Place ID and press Load servers. Private servers show up too when an account is selected.')); return; }
    if (!sv.servers.length) { box.appendChild(stateBox('No servers found', sv.error || 'Nobody is playing this place right now, or the Place ID is wrong.', sv.error ? 'err' : '')); return; }

    function th(text, cls, key) {
      return h('th', { scope: 'col', class: cls, 'aria-sort': sv.sort === key ? (sv.dir > 0 ? 'ascending' : 'descending') : null },
        key ? h('button', { class: 'sortbtn', on: { click: function () { if (sv.sort === key) sv.dir = -sv.dir; else { sv.sort = key; sv.dir = -1; } renderServers(); } } }, text + (sv.sort === key ? (sv.dir > 0 ? ' ▲' : ' ▼') : '')) : text);
    }
    var other = parseId($('#sv-other').value);
    var list = sortedServers(), shown = list.slice(0, 600), body = h('tbody');
    shown.forEach(function (s, i) {
      var pub = s.type !== 'VIP';
      body.appendChild(h('tr', { class: (sv.sel === s.id ? 'pick' : '') + (s.block === 'blacklisted' ? ' blocked' : ''), on: { click: function () { sv.sel = s.id; $$('#sv-body tr.pick').forEach(function (r) { r.classList.remove('pick'); }); this.classList.add('pick'); } } },
        h('td', { class: 'jobcell', title: pub ? s.id : s.name, text: pub ? s.id : (s.name || 'Private server') }),
        h('td', null, h('span', { class: 'pill' + (pub ? '' : ' valid'), text: pub ? 'Public' : 'VIP' })),
        h('td', { text: s.playing + ' / ' + s.maxPlayers }),
        h('td', { class: 'score', title: s.scoreTip || (pub ? '' : 'Private servers are not scored'), text: s.score === null || s.score === undefined ? '' : s.block === 'blacklisted' ? 'Blocked' : s.block === 'full' ? 'Full' : String(s.score) }),
        h('td', { class: 'dim', text: s.ping ? s.ping + ' ms' : '' }),
        h('td', { class: 'dim', text: s.fps ? String(s.fps) : '' }),
        h('td', { class: 'ell', title: s.region || '', text: s.region || '' }),
        h('td', null, h('div', { class: 'acts' },
          h('button', { class: 'btn btn-xs btn-primary', on: { click: function (e) { e.stopPropagation(); joinServer(s); } } }, other && pub ? 'Set' : 'Join'),
          h('button', { class: 'btn btn-xs', title: 'Put this place and server in the launch panel', on: { click: function (e) { e.stopPropagation(); usePlace(parseId($('#sv-place').value) || listedPlace(), s.jobId); } } }, 'Use'),
          pub ? h('button', { class: 'btn btn-xs', title: s.block === 'blacklisted' ? 'Allow this server again' : 'Never pick this server for this place', on: { click: function (e) { e.stopPropagation(); blockServer(s, s.block !== 'blacklisted'); } } }, s.block === 'blacklisted' ? 'Unblock' : 'Block') : null,
          pub ? h('button', { class: 'btn btn-xs', title: 'Copy the Job ID', on: { click: function (e) { e.stopPropagation(); copy(s.id, 'the Job ID'); } } }, 'Copy') : null,
          pub ? h('button', { class: 'btn btn-xs', title: 'Look up the region of this and the next 15 servers', on: { click: function (e) { e.stopPropagation(); loadRegions(shown, i); } } }, 'Region') : null))));
    });
    box.appendChild(h('div', { class: 'wrap-x' }, h('table', { class: 't' },
      h('thead', null, h('tr', null, th('Job ID', 'c-job'), th('Type', 'c-type'), th('Players', 'c-pl', 'playing'), th('Score', 'c-score', 'score'), th('Ping', 'c-ping', 'ping'), th('FPS', 'c-fps', 'fps'), th('Region', 'c-reg'), th('', 'c-act'))), body)));
    if (list.length > shown.length) box.appendChild(h('p', { class: 'hint2', text: 'Showing the first ' + shown.length + ' of ' + list.length + ' servers. Sort by players or find a player to narrow it down.' }));
    if (sv.more && !sv.busy) box.appendChild(h('div', { class: 'row' }, h('button', { class: 'btn', on: { click: function () { loadServerPages(sv.run, sv.listed, sv.more, 0); } } }, 'Load more servers')));
  }

  // ----- server score, blacklist and history -----
  function svPlace() { return G.sv.listed || listedPlace(); }

  function takeMemory(r) {
    var sv = G.sv;
    sv.black = r.blacklist || []; sv.visits = r.visits || 0;
    sv.servers.forEach(function (s) { var n = r.scores && r.scores[s.id]; if (n) { s.score = n.score; s.scoreTip = n.scoreTip; s.block = n.block; } });
  }

  function blockServer(s, add) {
    var place = svPlace(); if (!place) { toast('Load the servers of a place first.', true); return; }
    call('serverBlacklist', { placeId: place, jobId: s.id, add: add }).then(function (r) { takeMemory(r); renderServers(); toast(add ? 'Server blacklisted. It will not be picked for this place.' : 'Server allowed again.'); }).catch(fail);
  }

  function bestServer() {
    var best = null;
    G.sv.servers.forEach(function (s) { if (s.type !== 'VIP' && !s.block && s.score > 0 && (!best || s.score > best.score)) best = s; });
    return best;
  }

  function openBlacklist() {
    var place = svPlace(); if (!place) { toast('Enter a Place ID first.', true); return; }
    call('serverMemory', { placeId: place }).then(function (r) {
      takeMemory(r);
      var list = h('div', { class: 'bl-list' });
      function paint() {
        clear(list);
        if (!G.sv.black.length) { list.appendChild(h('p', { class: 'dsub', text: 'Nothing is blacklisted for place ' + place + '.' })); return; }
        G.sv.black.forEach(function (id) {
          list.appendChild(h('div', { class: 'srow' }, h('span', { class: 'mono', text: id }),
            h('button', { class: 'btn btn-sm', on: { click: function () { call('serverBlacklist', { placeId: place, jobId: id, add: false }).then(function (m) { takeMemory(m); paint(); renderServers(); }).catch(fail); } } }, 'Remove')));
        });
      }
      paint();
      openDialog(h('div', { class: 'dialog', role: 'dialog', 'aria-label': 'Server blacklist' },
        h('div', null, h('h2', { text: 'Blacklist for place ' + place }), h('p', { class: 'dsub', text: 'These servers are scored 0 and are never picked by Join best server or by the shuffle option.' })),
        list,
        h('div', { class: 'dfoot' },
          h('button', { class: 'btn btn-quiet', on: { click: function () { askConfirm({ title: 'Clear the blacklist?', sub: 'All blacklisted servers of place ' + place + ' will be allowed again.', ok: 'Clear' }).then(function (ok) { if (ok) call('serverBlacklistClear', { placeId: place }).then(function (m) { takeMemory(m); renderServers(); toast('Blacklist cleared.'); }).catch(fail); }); } } }, 'Clear all'),
          h('button', { class: 'btn', on: { click: closeDialog } }, 'Close'))));
    }).catch(fail);
  }

  function clearHistory() {
    askConfirm({ title: 'Clear the server history?', sub: 'Forgets which servers you joined, failed to join or were disconnected from, for every place. The blacklist stays.', ok: 'Clear history' }).then(function (ok) {
      if (!ok) return;
      call('serverHistoryClear', { placeId: svPlace() || undefined }).then(function (r) { takeMemory(r); renderServers(); toast('Server history cleared.'); }).catch(fail);
    });
  }

  function loadServers() {
    var sv = G.sv;
    if (sv.busy || sv.finding) { cancelServers(); return; }
    var main = parseId($('#sv-place').value), place = listedPlace();
    if (!place) { toast("Enter a game's Place ID first.", true); return; }
    if (main) setPlace(main);
    sv.run++; sv.servers = []; sv.loaded = true; sv.error = ''; sv.note = ''; sv.more = null; sv.sel = null; sv.listed = place; sv.busy = true; sv.vipBusy = false;
    renderServers();
    loadServerPages(sv.run, place, null, 0);
  }
  function cancelServers() {
    var sv = G.sv; sv.run++; sv.busy = false; sv.vipBusy = false; sv.finding = false;
    call('serversCancel').catch(function () {}); renderServers();
  }
  // follows Roblox's cursors a page at a time, with a pause between them (Roblox rate-limits this); stops after 10 pages and offers "Load more"
  function loadServerPages(run, place, cursor, n) {
    var sv = G.sv; sv.busy = true; sv.more = null;
    var args = { placeId: place }; if (cursor) args.cursor = cursor;
    call('serversPublic', args).then(function (r) {
      if (run !== sv.run) return;
      sv.servers = sv.servers.concat(r.servers);
      if (r.next && n < 9) { renderServers(); setTimeout(function () { if (run === sv.run) loadServerPages(run, place, r.next, n + 1); }, 400); return; }
      sv.more = r.next || null; sv.busy = false; renderServers();
      if (!r.next) loadVip(run, place, null);
    }).catch(function (e) {
      if (run !== sv.run) return;
      sv.busy = false; sv.error = e.message; if (sv.servers.length) sv.note = e.message; renderServers();
    });
  }
  function loadVip(run, place, cursor) {
    var sv = G.sv, id = actorId(); if (id === null) return;
    sv.vipBusy = true; renderServers();
    var args = { userId: id, placeId: place }; if (cursor) args.cursor = cursor;
    call('serversVip', args).then(function (r) {
      if (run !== sv.run) return;
      sv.servers = sv.servers.concat(r.servers);
      if (r.next) { setTimeout(function () { if (run === sv.run) loadVip(run, place, r.next); }, 400); return; }
      sv.vipBusy = false; renderServers();
    }).catch(function (e) { if (run !== sv.run) return; sv.vipBusy = false; sv.note = 'Private servers: ' + e.message; renderServers(); });
  }

  function joinServer(s) {
    var other = parseId($('#sv-other').value);
    if (other && s.type !== 'VIP') {
      var id = needActor(); if (id === null) return;
      call('serverSet', { userId: id, placeId: other, jobId: s.id }).then(function () { toast('Server set for the next teleport.'); }).catch(fail);
      return;
    }
    if (other) { toast("Private servers can't be set for another place.", true); return; }
    joinPlace(parseId($('#sv-place').value) || listedPlace(), s.jobId);
  }

  function loadRegions(list, from) {
    var sv = G.sv;
    if (sv.regionBusy) { toast('A region lookup is already running.', true); return; }
    var ids = [];
    for (var i = from; i < list.length && ids.length < 16; i++) if (list[i].type !== 'VIP') ids.push(list[i].id);
    var args = { placeId: sv.listed || listedPlace(), ids: ids };
    var main = parseId($('#sv-place').value); if (main) args.mainPlaceId = main;
    var a = actorId(); if (a !== null) args.userId = a;
    call('serversRegions', args).then(function () { sv.regionBusy = true; renderServers(); }).catch(fail);
  }

  function findPlayer() {
    var sv = G.sv, name = $('#sv-user').value.trim(), place = listedPlace();
    if (!place) { toast("Enter a game's Place ID first.", true); return; }
    if (!name) { toast('Enter the username to look for.', true); return; }
    call('serversFindPlayer', { username: name, placeId: place }).then(function () {
      sv.run++; sv.servers = []; sv.loaded = true; sv.error = ''; sv.note = ''; sv.more = null; sv.listed = place; sv.busy = false; sv.finding = true; sv.findText = 'looking up ' + name + '…'; renderServers();
    }).catch(fail);
  }

  // ----- games, favorites, universe: the shared card / list view -----
  // items: {placeId, name, players?, likeRatio?, creator?}; actions(item) -> buttons
  function gameSet(box, items, listMode, actions) {
    clear(box);
    if (listMode) {
      var body = h('tbody');
      items.forEach(function (g) {
        body.appendChild(h('tr', null,
          h('td', { class: 'ell', title: g.name, text: g.name }),
          h('td', { class: 'cell-mono', text: String(g.placeId) }),
          h('td', { class: 'dim', text: g.players !== undefined ? fmt(g.players) : '' }),
          h('td', { class: 'dim', text: g.likeRatio !== undefined && g.likeRatio !== null ? g.likeRatio + '%' : '' }),
          h('td', null, h('div', { class: 'acts' }, actions(g)))));
      });
      box.appendChild(h('div', { class: 'wrap-x' }, h('table', { class: 't' },
        h('thead', null, h('tr', null, h('th', { scope: 'col', class: 'c-gname', text: 'Game' }), h('th', { scope: 'col', class: 'c-gid', text: 'Place ID' }), h('th', { scope: 'col', class: 'c-gnum', text: 'Playing' }), h('th', { scope: 'col', class: 'c-gnum', text: 'Like %' }), h('th', { scope: 'col', class: 'c-gact', text: '' }))), body)));
      return;
    }
    var grid = h('div', { class: 'ggrid' });
    items.forEach(function (g) {
      var meta = [h('span', { class: 'mono', text: String(g.placeId) })];
      if (g.players !== undefined) meta.push(' · ' + fmt(g.players) + ' playing');
      if (g.likeRatio !== undefined && g.likeRatio !== null) meta.push(' · ' + g.likeRatio + '% liked');
      grid.appendChild(h('article', { class: 'gcard' },
        h('div', { class: 'gtop' },
          h('span', { class: 'gimg av' + (g.placeId % 4), data: { kind: 'place', id: String(g.placeId) }, text: (g.name || '?').trim().charAt(0).toUpperCase() }),
          h('div', { class: 'ginfo' }, h('b', { class: 'gname', title: g.name, text: g.name }), h('span', { class: 'gmeta' }, meta, g.creator ? h('span', null, ' · by ' + g.creator) : null))),
        h('div', { class: 'acts' }, actions(g))));
    });
    box.appendChild(grid);
    fillThumbs(box);
  }

  // place icons and outfit pictures: only Roblox CDN addresses ever reach the page; a missing one keeps the letter
  function fillThumbs(root) {
    var want = { place: [], outfit: [] };
    $$('.gimg[data-id]', root).forEach(function (el) { var k = el.dataset.kind, id = Number(el.dataset.id); if (!el.querySelector('img') && want[k] && want[k].indexOf(id) < 0) want[k].push(id); });
    Object.keys(want).forEach(function (kind) {
      for (var i = 0; i < want[kind].length; i += 50) {
        (function (ids) {
          call('thumbs', { kind: kind, ids: ids }).then(function (r) {
            Object.keys(r.images).forEach(function (id) {
              $$('.gimg[data-kind="' + kind + '"][data-id="' + id + '"]', root).forEach(function (el) {
                var img = h('img', { src: r.images[id], alt: '', referrerpolicy: 'no-referrer', on: { error: function () { img.remove(); } } });
                el.textContent = ''; el.appendChild(img);
              });
            });
          }).catch(function () {});
        })(want[kind].slice(i, i + 50));
      }
    });
  }

  function gameButtons(g, extra) {
    var out = [
      h('button', { class: 'btn btn-xs btn-primary', on: { click: function () { joinPlace(g.placeId, ''); } } }, 'Join'),
      h('button', { class: 'btn btn-xs', title: 'Put this place in the launch panel', on: { click: function () { usePlace(g.placeId, ''); showView('accounts'); } } }, 'Use'),
      h('button', { class: 'btn btn-xs', on: { click: function () { call('favoriteAdd', { placeId: g.placeId, name: g.name || 'Game' }).then(function (r) { toast(r.added ? 'Added to favorites.' : 'Already in your favorites.'); }).catch(fail); } } }, '☆ Favorite'),
      h('button', { class: 'btn btn-xs', on: { click: function () { copyMenu(g); } } }, 'Copy…')
    ];
    return out.concat(extra || []);
  }

  function copyMenu(g) {
    var link = 'https://www.roblox.com/games/' + g.placeId + '/-';
    var item = function (text, fn) { return h('button', { class: 'btn', on: { click: function () { closeDialog(); fn(); } } }, text); };
    openDialog(h('div', { class: 'dialog narrow', role: 'dialog', 'aria-label': 'Copy' },
      h('div', null, h('h2', { text: 'Copy' }), h('p', { class: 'dsub', text: g.name })),
      h('div', { class: 'stack' },
        item('Place ID', function () { copy(g.placeId, 'the Place ID'); }),
        item('Name', function () { copy(g.name, 'the name'); }),
        item('Link', function () { copy(link, 'the link'); }),
        item('Details (JSON)', function () { var a = {placeId: g.placeId}, id = actorId(); if (id !== null) a.userId = id; call('copyPlaceDetails', a).then(function () { toast('Copied the details.'); }).catch(fail); })),
      h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-quiet', on: { click: closeDialog } }, 'Close'))));
  }

  // recent places (from the launch history)
  function renderRecent() {
    var box = $('#gm-recent'), wrap = $('#gm-recent-box');
    call('recentGames').then(function (r) {
      clear(box); wrap.hidden = !r.games.length;
      box.appendChild(h('div', { class: 'recent-row' }, r.games.slice(0, 12).map(function (g) {
        return h('button', { title: 'Put this place in the launch panel', on: { click: function () { usePlace(g.placeId, ''); } } }, h('span', { class: 'pn', text: g.name || 'Place' }), h('span', { class: 'pid', text: String(g.placeId) }));
      })));
    }).catch(function () { wrap.hidden = true; });
  }

  // ----- games tab -----
  function renderGames() {
    var gm = G.gm, box = $('#gm-body'); clear(box);
    $('#gm-cards').setAttribute('aria-pressed', gm.list ? 'false' : 'true');
    $('#gm-list').setAttribute('aria-pressed', gm.list ? 'true' : 'false');
    $('#gm-search').disabled = gm.loading;
    $('#gm-pager').hidden = gm.games === null || gm.loading || !!gm.error;
    $('#gm-page').textContent = 'Page ' + (gm.page + 1);
    $('#gm-prev').disabled = gm.page === 0; $('#gm-next').disabled = !gm.more;
    $('#gm-status').textContent = gm.loading ? '' : gm.games && gm.games.length ? (gm.term ? 'Results for "' + gm.term + '"' : 'Top games right now') : '';
    if (gm.loading) { box.appendChild(loadingBox('Searching Roblox…')); return; }
    if (gm.error) { box.appendChild(stateBox("Couldn't search games", gm.error, 'err', h('button', { class: 'btn', on: { click: function () { searchGames(gm.page); } } }, 'Try again'))); return; }
    if (!gm.games) return;
    if (!gm.games.length) { box.appendChild(stateBox('No games found', gm.term ? 'Nothing matched "' + gm.term + '". Try a different word.' : 'Roblox returned an empty list.')); return; }
    gameSet(box, gm.games, gm.list, function (g) { return gameButtons(g); });
  }
  function searchGames(page, fresh) {
    var gm = G.gm; if (gm.loading) return;
    if (fresh) gm.term = $('#gm-term').value.trim();
    gm.loading = true; gm.error = ''; gm.page = page; renderGames();
    call('gamesSearch', { term: gm.term, page: page }).then(function (r) { gm.games = r.games; gm.more = r.more; gm.loading = false; renderGames(); })
      .catch(function (e) { gm.loading = false; gm.error = e.message; gm.games = gm.games || []; renderGames(); });
  }

  // ----- favorites -----
  function loadFavorites() {
    var fv = G.fv; fv.loading = true; fv.error = ''; renderFavorites();
    call('favoritesList').then(function (r) { fv.items = r.favorites; fv.loading = false; renderFavorites(); })
      .catch(function (e) { fv.loading = false; fv.error = e.message; renderFavorites(); });
  }
  function renderFavorites() {
    var fv = G.fv, box = $('#fv-body'); clear(box);
    $('#fv-cards').setAttribute('aria-pressed', fv.list ? 'false' : 'true');
    $('#fv-list').setAttribute('aria-pressed', fv.list ? 'true' : 'false');
    if (fv.loading && !fv.items) { box.appendChild(loadingBox('Loading your favorites…')); return; }
    if (fv.error) { box.appendChild(stateBox("Couldn't load favorites", fv.error, 'err', h('button', { class: 'btn', on: { click: loadFavorites } }, 'Try again'))); return; }
    if (!fv.items || !fv.items.length) { box.appendChild(stateBox('No favorites yet', 'Star a game on the Games tab, or put a place in the launch panel and use "Favorite the game in the launch box".')); return; }
    gameSet(box, fv.items.map(function (f) { return { placeId: f.placeId, name: f.name, index: f.index, vip: f.vip }; }), fv.list, function (g) {
      var ref = { index: g.index, placeId: g.placeId };
      return [
        h('button', { class: 'btn btn-xs btn-primary', on: { click: function () { call('favoriteUse', ref).then(function (r) { joinPlace(r.placeId, r.jobId); }).catch(fail); } } }, g.vip ? 'Join (VIP)' : 'Join'),
        h('button', { class: 'btn btn-xs', title: 'Put this place in the launch panel', on: { click: function () { call('favoriteUse', ref).then(function (r) { usePlace(r.placeId, r.jobId); showView('accounts'); }).catch(fail); } } }, 'Use'),
        h('button', { class: 'btn btn-xs', on: { click: function () {
          askText({ title: 'Rename favorite', label: 'Name', value: g.name, max: 100, ok: 'Rename' }).then(function (v) {
            if (v === null || !v.trim()) return;
            call('favoriteRename', { index: g.index, placeId: g.placeId, name: v }).then(function (r) { G.fv.items = r.favorites; renderFavorites(); }).catch(fail);
          });
        } } }, 'Rename'),
        h('button', { class: 'btn btn-xs', on: { click: function () { copy(g.placeId, 'the Place ID'); } } }, 'Copy ID'),
        h('button', { class: 'btn btn-xs btn-warn', on: { click: function () {
          askConfirm({ title: 'Remove favorite', sub: g.name, ok: 'Remove' }).then(function (yes) {
            if (yes) call('favoriteRemove', ref).then(function (r) { G.fv.items = r.favorites; renderFavorites(); toast('Removed.'); }).catch(fail);
          });
        } } }, 'Remove')
      ];
    });
  }
  function favoriteCurrent() {
    var place = parseId($('#place').value);
    if (!place) { toast("Enter a game's Place ID in the launch panel first.", true); return; }
    call('favoriteAddCurrent', { placeId: place, jobId: $('#job').value }).then(function (r) { G.fv.items = r.list.favorites; renderFavorites(); toast(r.added ? 'Added to favorites.' : 'Already in your favorites.'); }).catch(fail);
  }

  // ----- universe -----
  function renderUniverse() {
    var un = G.un, box = $('#un-body'); clear(box);
    if (un.loading) { box.appendChild(loadingBox('Asking Roblox…')); return; }
    if (un.error) { box.appendChild(stateBox("Couldn't load that universe", un.error, 'err')); return; }
    if (!un.places) { box.appendChild(stateBox('No universe loaded', 'Enter a Universe ID (or look it up from a Place ID) to list every place in that game.')); return; }
    if (!un.places.length) { box.appendChild(stateBox('No places', 'That universe has no places Roblox will list.')); return; }
    gameSet(box, un.places, false, function (g) { return gameButtons(g); });
  }
  function universeFromPlace() {
    var place = parseId($('#un-place').value);
    if (!place) { toast("Enter a game's Place ID first.", true); return; }
    var args = { placeId: place }, a = actorId(); if (a !== null) args.userId = a;
    call('universeOf', args).then(function (r) { $('#un-id').value = r.universeId; toast('Universe ID found.'); }).catch(fail);
  }
  function viewUniverse() {
    var id = parseId($('#un-id').value), un = G.un;
    if (!id) { toast('Enter a numeric Universe ID first.', true); return; }
    un.loading = true; un.error = ''; un.places = null; renderUniverse();
    call('universePlaces', { universeId: id }).then(function (r) { un.places = r.places; un.loading = false; renderUniverse(); if (r.partial) toast('Roblox stopped answering part way; the list may be incomplete.', true); })
      .catch(function (e) { un.loading = false; un.error = e.message; renderUniverse(); });
  }

  // ----- outfits -----
  function renderOutfits() {
    var of = G.of, box = $('#of-body'); clear(box);
    if (of.loading) { box.appendChild(loadingBox('Loading outfits…')); return; }
    if (of.error) { box.appendChild(stateBox("Couldn't load outfits", of.error, 'err')); return; }
    if (!of.outfits) { box.appendChild(stateBox('No outfits loaded', 'Enter a username to see their saved outfits. You can wear one on the selected account.')); return; }
    if (!of.outfits.length) { box.appendChild(stateBox('No outfits', of.user + ' has no saved outfits (or they are private).')); return; }
    var grid = h('div', { class: 'ggrid' });
    of.outfits.forEach(function (o) {
      grid.appendChild(h('article', { class: 'gcard' },
        h('div', { class: 'gtop' },
          h('span', { class: 'gimg av' + (o.id % 4), data: { kind: 'outfit', id: String(o.id) }, text: (o.name || '?').trim().charAt(0).toUpperCase() }),
          h('div', { class: 'ginfo' }, h('b', { class: 'gname', title: o.name, text: o.name }), h('span', { class: 'gmeta', text: 'Outfit ' + o.id }))),
        h('div', { class: 'acts' },
          h('button', { class: 'btn btn-xs btn-primary', on: { click: function () {
            var id = needActor(); if (id === null) return;
            call('outfitWear', { userId: id, outfitId: o.id }).then(function () { toast('Wearing ' + o.name + '.'); }).catch(fail);
          } } }, 'Wear'),
          h('button', { class: 'btn btn-xs', on: { click: function () { call('outfitCopy', { outfitId: o.id }).then(function () { toast('Copied the avatar JSON.'); }).catch(fail); } } }, 'Copy JSON'))));
    });
    box.appendChild(grid);
    fillThumbs(box);
  }
  function viewOutfits() {
    var of = G.of, name = $('#of-user').value.trim();
    if (!name) { toast('Enter a username first.', true); return; }
    of.loading = true; of.error = ''; of.outfits = null; of.user = name; renderOutfits();
    call('outfits', { username: name }).then(function (r) { of.outfits = r.outfits; of.loading = false; renderOutfits(); })
      .catch(function (e) { of.loading = false; of.error = e.message; renderOutfits(); });
  }
  function wearCustom() {
    var id = needActor(); if (id === null) return;
    var ta = h('textarea', { class: 'field', rows: 10, placeholder: 'Paste avatar JSON', spellcheck: 'false', autocomplete: 'off', 'aria-label': 'Avatar JSON', maxlength: 200000 });
    var err = h('div', { class: 'formerr', role: 'alert' });
    var go = h('button', { class: 'btn btn-primary' }, 'Wear');
    go.addEventListener('click', function () {
      if (!ta.value.trim()) { err.textContent = 'Paste the avatar JSON first.'; return; }
      go.disabled = true; err.textContent = '';
      call('avatarWearCustom', { userId: id, json: ta.value }).then(function () { closeDialog(); toast('Avatar change sent.'); }).catch(function (e) { go.disabled = false; err.textContent = e.message; });
    });
    openDialog(h('div', { class: 'dialog', role: 'dialog', 'aria-label': 'Wear custom avatar' },
      h('div', { class: 'dhead' }, h('div', null, h('h1', { text: 'Wear custom avatar' }), h('p', { class: 'dsub', text: 'Applies this avatar JSON to ' + label(byId(id) || {}) + '.' })),
        h('button', { class: 'icon-btn', 'aria-label': 'Close', on: { click: closeDialog } }, svg('M6 6l12 12M18 6 6 18'))),
      h('div', { class: 'pastebox stack' }, ta, err),
      h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-quiet', on: { click: closeDialog } }, 'Cancel'), go)));
    ta.focus();
  }

  // ----- watcher -----
  var WATCH = [
    ['enabled', 'Enable Roblox Watcher', "Reads Roblox's handles with the Sysinternals Handle tool. You accept its licence the first time you turn this on.", 'bool'],
    ['scanInterval', 'Scan interval', 'How often Roblox processes are checked.', 'num', 'seconds', 2, 600],
    ['readInterval', 'Read interval', "How often Roblox's log files are read.", 'num', 'ms', 50, 3000],
    ['verifyDataModel', 'Data model verification', null, 'bool'],
    ['ignoreExisting', 'Ignore existing processes during startup', null, 'bool'],
    ['exitOnBeta', 'Exit if the beta home menu is detected', null, 'bool'],
    ['exitIfNoConnection', 'Exit if there is no connection to the server', null, 'bool'],
    ['timeout', 'No-connection timeout', null, 'num', 'seconds', 10, 3600],
    ['closeMemory', 'Close Roblox if free memory is low', null, 'bool'],
    ['memoryLow', 'Low memory limit', null, 'num', 'MB', 20, 1000],
    ['closeWindowTitle', "Close Roblox if its window title isn't the expected one", null, 'bool'],
    ['windowTitle', 'Expected window title', null, 'text'],
    ['saveWindowPositions', 'Save window positions', null, 'bool']
  ];
  function loadWatcher() {
    G.wtError = ''; renderWatcher();
    call('watcherGet').then(function (s) { G.wt = s; renderWatcher(); }).catch(function (e) { G.wtError = e.message; renderWatcher(); });
  }
  function setWatcher(key, value) {
    call('watcherSet', { key: key, value: value }).then(function (s) { G.wt = s; renderWatcher(); }).catch(function (e) { fail(e); loadWatcher(); });
  }
  function renderWatcher() {
    var box = $('#wt-body'); clear(box);
    if (G.wtError) { box.appendChild(stateBox("Couldn't read the Watcher settings", G.wtError, 'err', h('button', { class: 'btn', on: { click: loadWatcher } }, 'Try again'))); return; }
    if (!G.wt) { box.appendChild(loadingBox('Loading…')); return; }
    var card = h('section', { class: 'card wtcard' }, h('h2', { text: 'Roblox Watcher' }));
    WATCH.forEach(function (w) {
      var key = w[0], v = G.wt[key], ctl;
      if (w[3] === 'bool') {
        ctl = h('button', { class: 'sw', role: 'switch', 'aria-checked': v ? 'true' : 'false', 'aria-label': w[1], on: { click: function () { setWatcher(key, !G.wt[key]); } } }, h('span'));
      } else if (w[3] === 'num') {
        var inp = h('input', { class: 'field num', type: 'number', min: w[5], max: w[6], value: v, 'aria-label': w[1] + ' (' + w[4] + ')' });
        inp.addEventListener('change', function () { var n = Math.round(Number(inp.value)); if (!isFinite(n)) { renderWatcher(); return; } setWatcher(key, n); });
        ctl = h('div', { class: 'inl' }, inp, h('span', { class: 't3', text: w[4] }));
      } else {
        var t = h('input', { class: 'field wide', value: v, maxlength: 100, autocomplete: 'off', spellcheck: 'false', 'aria-label': w[1] });
        t.addEventListener('change', function () { setWatcher(key, t.value); });
        ctl = t;
      }
      card.appendChild(h('div', { class: 'srow' + (w[2] ? ' top' : '') }, h('div', null, h('div', { class: 't1', text: w[1] }), w[2] ? h('div', { class: 't2', text: w[2] }) : null), ctl));
    });
    card.appendChild(h('div', { class: 'btnrow' }, h('button', { class: 'btn', on: { click: function () { call('openRobloxLogs').catch(fail); } } }, 'Open Roblox logs folder')));
    box.appendChild(card);
  }

  // ---------- confirm dialog ----------
  function askConfirm(opts) {
    return new Promise(function (resolve) {
      var done = function (v) { closeDialog(); resolve(v); };
      openDialog(h('div', { class: 'dialog narrow', role: 'dialog', 'aria-label': opts.title },
        h('div', null, h('h2', { text: opts.title }), opts.sub ? h('p', { class: 'dsub', text: opts.sub }) : null),
        h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-quiet', on: { click: function () { done(false); } } }, 'Cancel'), h('button', { class: 'btn btn-warn', on: { click: function () { done(true); } } }, opts.ok || 'OK'))));
    });
  }

  // ---------- account utilities (was the AccountUtils window) ----------
  function openUtils(a) {
    var body = h('div', { class: 'dialog utils', role: 'dialog', 'aria-label': 'Account utilities' });
    var who = label(a);

    // one action: disables the button, shows what happened next to it
    function row(btnText, fields, run, extra) {
      var stat = h('div', { class: 'fstat', role: 'status' });
      var btn = h('button', { class: 'btn ' + (extra || '') }, btnText);
      btn.addEventListener('click', function () {
        stat.className = 'fstat'; stat.textContent = '';
        var args = run(stat); if (!args) return;
        btn.disabled = true; stat.textContent = 'Working…';
        call(args.cmd, Object.assign({ userId: a.userId }, args.args)).then(function (r) {
          btn.disabled = false; stat.className = 'fstat ok'; stat.textContent = args.ok(r);
          if (args.after) args.after();
        }).catch(function (e) { btn.disabled = false; stat.className = 'fstat bad'; stat.textContent = e.message; });
      });
      return h('div', null, h('div', { class: 'frow' }, fields, btn), stat);
    }
    function field(text, input) { return h('label', { class: 'lbl-col' }, text, input); }
    function bad(stat, msg) { stat.className = 'fstat bad'; stat.textContent = msg; return null; }

    var dn = h('input', { class: 'field', maxlength: 30, autocomplete: 'off', spellcheck: 'false' });
    var fp = h('select', { class: 'field', 'aria-label': 'Who can follow you into games' },
      h('option', { value: '', text: 'Choose…' }), h('option', { value: '0', text: 'Everyone' }), h('option', { value: '1', text: 'Friends, followed, followers' }), h('option', { value: '2', text: 'Friends, followed' }), h('option', { value: '3', text: 'Friends' }), h('option', { value: '4', text: 'No one' }));
    var fpStat = h('div', { class: 'fstat', role: 'status' });
    fp.addEventListener('change', function () {
      if (fp.value === '') return;
      fpStat.className = 'fstat'; fpStat.textContent = 'Working…'; fp.disabled = true;
      call('utilFollowPrivacy', { userId: a.userId, level: Number(fp.value) }).then(function () { fp.disabled = false; fpStat.className = 'fstat ok'; fpStat.textContent = 'Saved.'; })
        .catch(function (e) { fp.disabled = false; fpStat.className = 'fstat bad'; fpStat.textContent = e.message; });
    });
    var pin = h('input', { class: 'field mono-in', inputmode: 'numeric', maxlength: 4, autocomplete: 'off', spellcheck: 'false', 'aria-label': 'PIN' });
    pin.addEventListener('input', function () { pin.value = pin.value.replace(/\D/g, '').slice(0, 4); });
    var curPw = h('input', { class: 'field', type: 'password', maxlength: 200, autocomplete: 'off', spellcheck: 'false' });
    var newPw = h('input', { class: 'field', type: 'password', maxlength: 200, autocomplete: 'new-password', spellcheck: 'false' });
    var email = h('input', { class: 'field', type: 'email', maxlength: 254, autocomplete: 'off', spellcheck: 'false' });
    var target = h('input', { class: 'field', maxlength: 50, autocomplete: 'off', spellcheck: 'false' });

    var signStat = h('div', { class: 'fstat', role: 'status' });
    var signBtn = h('button', { class: 'btn btn-warn' }, 'Sign out of all other sessions');
    signBtn.addEventListener('click', function () {
      if (signBtn.dataset.sure !== '1') { signBtn.dataset.sure = '1'; signBtn.textContent = 'Click again to confirm'; signStat.className = 'fstat'; signStat.textContent = 'This signs ' + who + ' out everywhere else.'; return; }
      signBtn.dataset.sure = ''; signBtn.textContent = 'Sign out of all other sessions'; signBtn.disabled = true; signStat.textContent = 'Working…';
      call('utilSignOut', { userId: a.userId }).then(function () { signBtn.disabled = false; signStat.className = 'fstat ok'; signStat.textContent = 'Signed out of all other sessions.'; })
        .catch(function (e) { signBtn.disabled = false; signStat.className = 'fstat bad'; signStat.textContent = e.message; });
    });

    body.appendChild(h('div', { class: 'dhead' },
      h('div', null, h('h1', { text: 'Account utilities' }), h('p', { class: 'dsub', text: 'Changes are made on ' + who + '.' })),
      h('button', { class: 'icon-btn', 'aria-label': 'Close', on: { click: closeDialog } }, svg('M6 6l12 12M18 6 6 18'))));

    body.appendChild(h('div', { class: 'dsec' }, h('h2', { text: 'Profile' }),
      row('Set display name', field('Display name', dn), function (stat) {
        if (!dn.value.trim()) return bad(stat, 'Enter a display name.');
        return { cmd: 'utilDisplayName', args: { name: dn.value }, ok: function () { return 'Display name set.'; } };
      }),
      h('div', null, field('Who can follow you into games', fp), fpStat)));

    body.appendChild(h('div', { class: 'dsec' }, h('h2', { text: 'Security' }),
      h('p', { class: 'dsub', text: 'Accounts with a PIN must be unlocked first. Passwords go straight to Roblox and are never kept by this window.' }),
      row('Unlock PIN', field('PIN', pin), function (stat) {
        if (!/^\d{4}$/.test(pin.value)) return bad(stat, 'A PIN is exactly 4 digits.');
        return { cmd: 'utilUnlockPin', args: { pin: pin.value }, ok: function () { return 'PIN unlocked.'; }, after: function () { pin.value = ''; } };
      }),
      row('Change password', [field('Current password', curPw), field('New password', newPw)], function (stat) {
        if (!curPw.value) return bad(stat, 'Enter the current password.');
        if (newPw.value.length < 8) return bad(stat, 'The new password must be at least 8 characters.');
        return { cmd: 'utilChangePassword', args: { current: curPw.value, 'new': newPw.value }, ok: function () { return 'Password changed.'; }, after: function () { newPw.value = ''; } };
      }),
      row('Change email', [field('Email address', email)], function (stat) {
        if (!curPw.value) return bad(stat, 'Enter the current password above first.');
        if (!/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(email.value.trim())) return bad(stat, "That doesn't look like an email address.");
        return { cmd: 'utilChangeEmail', args: { password: curPw.value, email: email.value }, ok: function () { return 'Email changed. Roblox may ask you to verify it.'; } };
      }),
      h('div', null, h('div', { class: 'frow' }, signBtn), signStat)));

    body.appendChild(h('div', { class: 'dsec' }, h('h2', { text: 'Other players' }),
      h('div', null, h('div', { class: 'frow' }, field('Target username', target))),
      row('Block / unblock', [], function (stat) {
        if (!target.value.trim()) return bad(stat, 'Enter the username first.');
        return { cmd: 'utilBlock', args: { username: target.value }, ok: function (r) { return (r.unblocked ? 'Unblocked ' : 'Blocked ') + target.value.trim() + '.'; } };
      }),
      row('Send friend request', [], function (stat) {
        if (!target.value.trim()) return bad(stat, 'Enter the username first.');
        return { cmd: 'utilAddFriend', args: { username: target.value }, ok: function () { return 'Friend request sent.'; } };
      })));

    body.appendChild(h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-primary', on: { click: closeDialog } }, 'Done')));
    openDialog(body);
  }

  function winIcons(max) { $('#win-max-path').setAttribute('d', max ? 'M8 8V4h12v12h-4M4 8h12v12H4z' : 'M5 5h14v14H5z'); $('#win-max').setAttribute('aria-label', max ? 'Restore' : 'Maximize'); }

  // ---------- wiring ----------
  function wire() {
    $$('.navbtn').forEach(function (b) {
      b.addEventListener('click', function () { showView(b.dataset.nav); });
    });

    $('#search').addEventListener('input', function (e) { S.query = e.target.value; renderAccounts(); });
    $('#btn-add').addEventListener('click', function () { openAdd(); });
    $('#btn-import').addEventListener('click', function () { openAdd('import'); });
    $('#btn-join').addEventListener('click', doJoin);
    $('#btn-follow').addEventListener('click', doFollow);
    $('#btn-servers').addEventListener('click', function () { G.tab = 'servers'; showView('games'); });
    $('#bulk-fav').addEventListener('click', doFavorite);
    $('#bulk-tags').addEventListener('click', doTags);
    $('#bulk-group').addEventListener('click', doGroup);
    $('#bulk-check').addEventListener('click', doCheck);
    $('#bulk-remove').addEventListener('click', doRemove);
    $('#bulk-clear').addEventListener('click', clearSelection);
    $('#btn-relogin').addEventListener('click', startBrowserLogin);
    $('#btn-tray').addEventListener('click', function () { call('closeTray').then(function () { toast('Closed Roblox in the tray.'); }).catch(fail); });
    $('#place').addEventListener('input', showPlaceName);
    $('#btn-choose').addEventListener('click', function () { G.tab = 'games'; showView('games'); });
    $('#btn-waves').addEventListener('click', openPlanner);
    $('#bulk-prio').addEventListener('click', doPriority);
    $('#bulk-win').addEventListener('click', openWindows);
    $$('#clientbox [data-win]').forEach(function (b) { b.addEventListener('click', function () { var a = selAccounts()[0]; if (a) doWindow([a.userId], b.dataset.win); }); });
    $('#btn-newprofile').addEventListener('click', function () { openProfile(null); });
    $('#cf-add').addEventListener('click', addFieldRow);
    for (var pi = 0; pi <= 10; pi++) $('#prio').appendChild(h('option', { value: String(pi), text: pi === 0 ? '0 (default)' : pi === 10 ? '10 (first)' : String(pi) }));
    $('#prio').addEventListener('change', function () { var a = selAccounts(); if (a.length === 1) call('setPriority', { userIds: [a[0].userId], value: Number($('#prio').value) }).catch(fail); });
    $('#btn-utils').addEventListener('click', function () { var a = selAccounts(); if (a.length === 1) openUtils(a[0]); });

    // window buttons (the title bar itself is a drag region in the CSS)
    $('#win-min').addEventListener('click', function () { call('winMinimize').catch(fail); });

    // sidebar show/hide, remembered in the WebView's own storage
    function setSide(off) {
      $('#app').classList.toggle('side-off', off);
      var b = $('#side-toggle'); b.setAttribute('aria-expanded', String(!off)); b.setAttribute('aria-label', off ? 'Show sidebar' : 'Hide sidebar'); b.title = off ? 'Show sidebar' : 'Hide sidebar';
      try { localStorage.setItem('sideOff', off ? '1' : ''); } catch (e) { }
    }
    var sideOff = false; try { sideOff = localStorage.getItem('sideOff') === '1'; } catch (e) { }
    setSide(sideOff);
    $('#side-toggle').addEventListener('click', function () { setSide(!$('#app').classList.contains('side-off')); });
    $('#win-max').addEventListener('click', function () { call('winToggleMax').then(function (r) { winIcons(r.maximized); }).catch(fail); });
    $('#win-close').addEventListener('click', function () { call('winClose').catch(fail); });

    // servers and games
    var enter = function (sel, fn) { $(sel).addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); fn(); } }); };
    $('#sv-load').addEventListener('click', loadServers);
    $('#sv-bestsort').addEventListener('click', function () { G.sv.sort = 'score'; G.sv.dir = -1; renderServers(); });
    $('#sv-best').addEventListener('click', function () { var b = bestServer(); if (!b) { toast(G.sv.servers.length ? 'No server is available: all are full, blacklisted or private.' : 'Load the servers first.', true); return; } joinServer(b); });
    $('#sv-blacklist').addEventListener('click', openBlacklist);
    $('#sv-clearhist').addEventListener('click', clearHistory);
    $('#sv-find').addEventListener('click', findPlayer);
    $('#sv-other').addEventListener('input', function () { if (G.sv.loaded) renderServers(); });
    $('#sv-place').addEventListener('change', function () { var p = parseId(this.value); if (p) setPlace(p); });
    enter('#sv-place', loadServers); enter('#sv-other', loadServers); enter('#sv-user', findPlayer);
    $('#gm-search').addEventListener('click', function () { searchGames(0, true); });
    enter('#gm-term', function () { searchGames(0, true); });
    $('#gm-prev').addEventListener('click', function () { if (G.gm.page > 0) searchGames(G.gm.page - 1); });
    $('#gm-next').addEventListener('click', function () { if (G.gm.more) searchGames(G.gm.page + 1); });
    $('#gm-cards').addEventListener('click', function () { G.gm.list = false; renderGames(); });
    $('#gm-list').addEventListener('click', function () { G.gm.list = true; renderGames(); });
    $('#fv-cards').addEventListener('click', function () { G.fv.list = false; renderFavorites(); });
    $('#fv-list').addEventListener('click', function () { G.fv.list = true; renderFavorites(); });
    $('#fv-current').addEventListener('click', favoriteCurrent);
    $('#un-get').addEventListener('click', universeFromPlace);
    $('#un-view').addEventListener('click', viewUniverse);
    enter('#un-place', universeFromPlace); enter('#un-id', viewUniverse);
    $('#of-view').addEventListener('click', viewOutfits);
    $('#of-custom').addEventListener('click', wearCustom);
    enter('#of-user', viewOutfits);

    // alias / description are saved when the field loses focus
    $('#alias').addEventListener('blur', function () { var a = selAccounts(); if (a.length === 1 && (a[0].alias || '') !== $('#alias').value) call('setAlias', { userId: a[0].userId, text: $('#alias').value }).catch(fail); });
    $('#desc').addEventListener('blur', function () { var a = selAccounts(); if (a.length === 1 && (a[0].description || '') !== $('#desc').value) call('setDescription', { userId: a[0].userId, text: $('#desc').value }).catch(fail); });

    // settings
    buildExtraSettings();
    $$('.sw[data-setting]').forEach(function (b) {
      b.addEventListener('click', function () {
        var k = b.dataset.setting, next = b.getAttribute('aria-checked') !== 'true';
        if (k === 'classicWindow') { k = 'modernUI'; next = !next; }
        setSetting(k, next);
      });
    });
    $$('[data-theme-btn]').forEach(function (b) { b.addEventListener('click', function () { call('setSetting', { key: 'theme', value: b.dataset.themeBtn }).then(applySettings).catch(fail); }); });
    $$('[data-accent-btn]').forEach(function (b) { b.addEventListener('click', function () { call('setSetting', { key: 'accent', value: b.dataset.accentBtn }).then(applySettings).catch(fail); }); });
    $('#btn-encryption').addEventListener('click', openEncryption);
    $('#btn-clearpw').addEventListener('click', function () { call('clearPasswords').catch(fail); });

    // backups
    $('#scope-all').addEventListener('click', function () { S.scope = 'all'; renderBackupScope(); });
    $('#scope-sel').addEventListener('click', function () { S.scope = 'selected'; renderBackupScope(); });
    $('#btn-backup').addEventListener('click', function () {
      var p1 = $('#bk-pw').value, p2 = $('#bk-pw2').value, err = $('#bk-err');
      err.textContent = '';
      if (p1.length < 8) { err.textContent = 'The password must be at least 8 characters.'; return; }
      if (p1 !== p2) { err.textContent = "The two passwords don't match."; return; }
      call('backup', { scope: S.scope, userIds: S.scope === 'selected' ? selIds() : [], password: p1 }).then(function (r) {
        if (r.saved) { toast('Backed up ' + plural(r.count, 'account', 'accounts') + '.'); $('#bk-pw').value = ''; $('#bk-pw2').value = ''; loadBackupInfo(); }
      }).catch(function (e) { err.textContent = e.message; });
    });
    $('#drop').addEventListener('click', function () {
      call('pickRestoreFile').then(function (r) { if (r.name) { S.restoreFile = r.name; renderRestore(); $('#rs-pw').focus(); } }).catch(fail);
    });
    $('#rs-pw').addEventListener('input', renderRestore);
    $$('input[name="dup"]').forEach(function (r) { r.addEventListener('change', function () { $$('#dup .opt').forEach(function (o) { o.classList.toggle('on', $('input', o).checked); }); }); });
    $('#btn-restore').addEventListener('click', function () {
      var err = $('#rs-err'); err.textContent = '';
      var pw = $('#rs-pw').value, policy = $('input[name="dup"]:checked').value;
      call('restore', { password: pw, policy: policy }).then(function (r) {
        toast('Restored ' + r.added + ', replaced ' + r.replaced + ', skipped ' + r.skipped + '.');
        $('#rs-pw').value = ''; S.restoreFile = null; renderRestore();
      }).catch(function (e) { err.textContent = e.message; });
    });

    // activity
    $('#btn-clear-act').addEventListener('click', function () { call('clearActivity').then(function (r) { if (r.cleared) { toast('History cleared.'); loadActivity(); } }).catch(fail); });

    // drag and drop
    var drop = $('#drop');
    ['dragenter', 'dragover'].forEach(function (ev) { document.addEventListener(ev, function (e) { e.preventDefault(); if (S.view === 'accounts' && !dialogOpen()) document.body.classList.add('dropping'); if (S.view === 'backups' && e.target.closest && e.target.closest('#drop')) drop.classList.add('over'); }); });
    ['dragleave', 'dragend'].forEach(function (ev) { document.addEventListener(ev, function () { document.body.classList.remove('dropping'); drop.classList.remove('over'); }); });
    document.addEventListener('drop', function (e) {
      e.preventDefault(); document.body.classList.remove('dropping'); drop.classList.remove('over');
      var dt = e.dataTransfer; if (!dt) return;
      var f = dt.files && dt.files[0];
      if (S.view === 'backups') {
        if (f && /\.rambak$/i.test(f.name)) callWithFile('dropRestoreFile', f).then(function (r) { S.restoreFile = r.name; renderRestore(); $('#rs-pw').focus(); }).catch(fail);
        return;
      }
      if (S.view !== 'accounts' || dialogOpen()) return;
      if (f) {
        if (f.size > 1000000) { toast('That file is too big to be a list of sessions.', true); return; }
        var rd = new FileReader(); rd.onload = function () { importText(String(rd.result)); }; rd.readAsText(f);
      } else importText(dt.getData('text'));
    });

    // keyboard
    document.addEventListener('keydown', onKey);
  }

  function typing(t) {
    if (!t || !t.tagName) return false;
    if (t.isContentEditable) return true;
    if (t.tagName === 'TEXTAREA') return true;
    return t.tagName === 'INPUT' && t.type !== 'checkbox' && t.type !== 'radio' && t.type !== 'button';
  }

  function setSelection(ids) {
    S.selected = {}; ids.forEach(function (id) { S.selected[id] = true; });
    renderAccounts(); renderLaunch(); renderBackupScope();
  }
  function clearSelection() { setSelection([]); }

  function onKey(e) {
    var ctrl = e.ctrlKey || e.metaKey, k = e.key;
    if (dialogOpen()) {
      if (k === 'Escape') { e.preventDefault(); closeDialog(); }
      else if (k === 'Tab') trapTab(e);
      else if (ctrl && (k === 'n' || k === 'N') && $('.optcards', overlay)) { e.preventDefault(); startBrowserLogin(); }
      else if (ctrl && (k === 'i' || k === 'I') && $('.optcards', overlay)) { e.preventDefault(); renderAddImport(currentAddBody()); }
      return;
    }
    if (k === 'F5') e.preventDefault();
    if (ctrl && (k === 'f' || k === 'F')) { e.preventDefault(); showView('accounts'); var s = $('#search'); s.focus(); s.select(); return; }
    if (k === 'Escape' && e.target === $('#search')) { if (S.query) { e.preventDefault(); $('#search').value = ''; S.query = ''; renderAccounts(); } else $('#search').blur(); return; }
    if (S.view !== 'accounts') return;
    if (k === 'Enter') { // Ctrl+Enter from anywhere on the page; plain Enter only in the Place and Job fields
      if (ctrl || e.target === $('#place') || e.target === $('#job')) { e.preventDefault(); if (!e.repeat) doJoin(); }
      return;
    }
    if (typing(e.target)) return;

    if (ctrl && (k === 'a' || k === 'A')) { e.preventDefault(); setSelection(visibleOrder()); }
    else if (k === 'Escape') { if (selIds().length) { e.preventDefault(); clearSelection(); } }
    else if (ctrl && (k === 'd' || k === 'D')) { e.preventDefault(); doFavorite(); }
    else if (k === 'F5') doCheck();
    else if (ctrl && (k === 'n' || k === 'N')) { e.preventDefault(); startBrowserLogin(); }
    else if (ctrl && (k === 'i' || k === 'I')) { e.preventDefault(); openAdd('import'); }
    else if (k === 'Delete') { e.preventDefault(); doRemove(); }
  }

  function trapTab(e) {
    var f = $$('button, input, textarea, select, [tabindex]:not([tabindex="-1"])', overlay).filter(function (x) { return !x.disabled && x.offsetParent !== null; });
    if (!f.length) return;
    var first = f[0], last = f[f.length - 1];
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }

  // ---------- app dialogs: the in-page replacement of message boxes (Classes/Dialogs.cs) ----------
  // Text is only ever set as text. C# is waiting for the answer, so every dialog gets one: the cancel button answers on Escape.
  var nd = { queue: [], cur: null, prev: null }, ndOverlay = $('#dlg-overlay'), missQueue = [];
  var ND_GLYPH = { info: 'i', question: '?', warn: '!', error: '\u00d7' };

  function ndShow() {
    if (nd.cur || !nd.queue.length) return;
    var d = nd.cur = nd.queue.shift();
    var chk = d.remember ? h('input', { type: 'checkbox' }) : null;
    var answer = function (id) {
      if (nd.cur !== d) return;
      call('dialogAnswer', { id: d.id, button: id, remember: !!(chk && chk.checked) }).catch(function () {});
      ndFinish();
    };
    d.answer = answer;
    var btns = d.buttons.map(function (b, i) {
      return h('button', { type: 'button', class: 'btn ' + (i === 0 ? (d.icon === 'warn' || d.icon === 'error' ? 'btn-warn' : 'btn-primary') : 'btn-quiet'), on: { click: function () { answer(b.id); } } }, b.label);
    });
    var box = h('div', { class: 'dialog narrow', role: 'alertdialog', 'aria-modal': 'true', 'aria-labelledby': 'nd-t', 'aria-describedby': 'nd-b' },
      h('div', { class: 'ndhead' },
        d.icon !== 'none' ? h('span', { class: 'ndicon ' + d.icon, 'aria-hidden': 'true', text: ND_GLYPH[d.icon] || 'i' }) : null,
        h('div', null, d.heading ? h('div', { class: 'ndcap', text: d.title || 'Roblox Account Manager' }) : null, h('h2', { id: 'nd-t', text: d.heading || d.title || 'Roblox Account Manager' }))),
      d.text ? h('p', { id: 'nd-b', class: 'ndtext', text: d.text }) : null,
      chk ? h('label', { class: 'ndchk' }, chk, d.remember) : null,
      h('div', { class: 'dfoot' }, btns));
    if (!nd.prev) nd.prev = document.activeElement;
    clear(ndOverlay); ndOverlay.appendChild(box); ndOverlay.hidden = false;
    $('#app').inert = true;
    (btns.filter(function (b, i) { return d.buttons[i].id === d.focus; })[0] || btns[0]).focus();
  }
  function ndFinish() {
    nd.cur = null;
    if (nd.queue.length) { ndShow(); return; }
    ndOverlay.hidden = true; clear(ndOverlay);
    $('#app').inert = dialogOpen();
    if (nd.prev && nd.prev.focus) nd.prev.focus();
    nd.prev = null;
  }
  // Capture phase: while an app dialog is up, no page shortcut (Delete, Enter...) may fire behind it, and Tab stays inside it.
  document.addEventListener('keydown', function (e) {
    if (!nd.cur) return;
    e.stopPropagation();
    if (e.key === 'Escape') { e.preventDefault(); var c = nd.cur.cancel; if (c) nd.cur.answer(c); }
    else if (e.key === 'Tab') {
      var f = $$('button, input', ndOverlay).filter(function (x) { return !x.disabled; });
      if (!f.length) return;
      var i = f.indexOf(document.activeElement);
      if (i < 0 || (e.shiftKey && i === 0) || (!e.shiftKey && i === f.length - 1)) { e.preventDefault(); f[e.shiftKey ? f.length - 1 : 0].focus(); }
    }
  }, true);

  // ---------- encryption dialog (was the classic password panel) ----------
  function openEncryption() {
    var cur = S.settings.encryption, pick = cur === 'password' ? 'windows' : 'password';
    var cards = {}, fields = h('div', { class: 'dfields' }), err = h('div', { class: 'fstat bad', role: 'alert' });
    var curIn = h('input', { class: 'field', type: 'password', autocomplete: 'off', maxlength: 200 });
    var p1 = h('input', { class: 'field', type: 'password', autocomplete: 'off', maxlength: 200 });
    var p2 = h('input', { class: 'field', type: 'password', autocomplete: 'off', maxlength: 200 });
    var save = h('button', { type: 'submit', class: 'btn btn-primary' }, 'Save');
    var cancel = h('button', { type: 'button', class: 'btn btn-quiet', on: { click: function () { wipe(); closeDialog(); } } }, 'Cancel');
    function wipe() { curIn.value = p1.value = p2.value = ''; }
    function card(key, title, text) {
      var b = h('button', { type: 'button', class: 'optcard', 'aria-pressed': 'false', on: { click: function () { pick = key; sync(); } } }, h('b', null, title), h('span', null, text));
      cards[key] = b; return b;
    }
    function sync() {
      Object.keys(cards).forEach(function (k) { cards[k].classList.toggle('on', k === pick); cards[k].setAttribute('aria-pressed', k === pick ? 'true' : 'false'); });
      clear(fields);
      if (cur === 'password') fields.appendChild(h('label', { class: 'lbl-col' }, 'Current password', curIn));
      if (pick === 'password') fields.appendChild(h('div', { class: 'dfields' }, h('label', { class: 'lbl-col' }, 'New password (at least 8 characters)', p1), h('label', { class: 'lbl-col' }, 'Repeat the new password', p2)));
    }
    var form = h('form', { class: 'dialog narrow', role: 'dialog', 'aria-label': 'Encryption method', on: { submit: function (e) {
      e.preventDefault(); err.textContent = '';
      if (cur === 'password' && curIn.value.length < 4) { err.textContent = 'Enter your current password.'; return; }
      if (pick === 'password' && p1.value.length < 8) { err.textContent = 'Your password must contain 8 or more characters.'; return; }
      if (pick === 'password' && p1.value !== p2.value) { err.textContent = "The two passwords don't match."; return; }
      save.disabled = cancel.disabled = true;
      call('setEncryption', { mode: pick, current: curIn.value, password: p1.value, confirm: p2.value }).then(function (r) {
        wipe(); closeDialog(); S.settings.encryption = r.mode; renderSettings();
        toast(r.mode === 'password' ? 'Your accounts are now locked with your password.' : 'Encryption method saved.');
      }).catch(function (x) { save.disabled = cancel.disabled = false; err.textContent = x.message; });
    } } },
      h('div', null, h('h2', { text: 'Change encryption method' }), h('p', { class: 'dsub', text: 'How your saved accounts are locked on this PC. Passwords stay in the app and are never shown again.' })),
      h('div', { class: 'optcards one' },
        card('windows', 'Your Windows account', "Default. No password to type, but the file can't be moved to another PC or user."),
        card('password', 'A password (recommended)', 'You enter it every time the app starts. Lets you share the account file across devices.')),
      fields, err, h('div', { class: 'dfoot' }, cancel, save));
    sync(); openDialog(form);
  }

  // ---------- missing assets (was the MissingAssets window) ----------
  function openMissing(d) {
    var a = byId(d.userId), list = h('div', { class: 'massets' });
    (d.assetIds || []).forEach(function (id) {
      id = Number(id);
      var img = h('div', { class: 'mimg' }), name = h('div', { class: 'mname' }, 'Loading…'), price = h('div', { class: 'mprice' });
      var buy = h('button', { class: 'btn btn-xs btn-primary', disabled: true }, 'Buy');
      list.appendChild(h('div', { class: 'mrow' }, img, name, price, buy));
      call('assetInfo', { userId: d.userId, assetId: id }).then(function (r) {
        clear(name); name.appendChild(h('a', { href: 'https://www.roblox.com/catalog/' + id + '/-', target: '_blank', rel: 'noopener noreferrer' }, r.name));
        price.textContent = r.price === 0 ? 'Free' : r.price > 0 ? 'R$' + r.price : 'Not for sale';
        if (r.image) img.replaceWith(h('img', { src: r.image, alt: '' }));
        buy.disabled = !r.canBuy;
        buy.addEventListener('click', function () {
          buy.disabled = true;
          call('assetBuy', { userId: d.userId, assetId: id }).then(function (b) {
            if (b.cancelled) { buy.disabled = false; return; }
            if (b.ok) buy.textContent = 'Bought'; else buy.disabled = false;
            toast(b.message, !b.ok);
          }).catch(function (x) { buy.disabled = false; fail(x); });
        });
      }).catch(function () { name.textContent = 'Asset ' + id; price.textContent = 'Unavailable'; });
    });
    openDialog(h('div', { class: 'dialog', role: 'dialog', 'aria-label': 'Missing assets' },
      h('div', null, h('h2', { text: 'Missing assets' + (a ? ' for ' + label(a) : '') }), h('p', { class: 'dsub', text: 'These items could not be put on the avatar. Buying one needs Robux on the account.' })),
      list, h('div', { class: 'dfoot' }, h('button', { class: 'btn btn-primary', on: { click: closeDialog } }, 'Close'))));
  }

  // ---------- start ----------
  wire();
  wireLive();
  showView('accounts');

  if (!wv) { toast('Open this page inside Roblox Account Manager.', true); return; }

  // Password-locked data: the app sends nothing but the look until the password is accepted. The password only goes page -> app and the field is cleared after every try.
  // The small window behind a gate (unlock / first-run setup): theme, classes, then the grow into the main UI once it is passed.
  function openGate(look, id) {
    document.documentElement.dataset.theme = look.theme; document.documentElement.dataset.accent = look.accent;
    document.body.classList.add('locked'); document.documentElement.classList.add('locked');
    $(id).hidden = false;
  }
  function closeGate(id) {
    $(id).classList.add('leaving'); // short fade, then the window grows (once, no animation) and the main UI appears
    return new Promise(function (r) { setTimeout(r, 180); }).then(function () { return call('winExpand'); }).catch(function () {}).then(function () {
      $(id).hidden = true; document.body.classList.remove('locked'); document.documentElement.classList.remove('locked');
      boot();
    });
  }

  function showSetup(look) {
    var pick = 'password', p1 = $('#su-p1'), p2 = $('#su-p2'), err = $('#su-err'), go = $('#su-go'), busy = false;
    function sync() {
      ['windows', 'password'].forEach(function (k) { var b = $('#su-' + k); b.classList.toggle('on', k === pick); b.setAttribute('aria-pressed', k === pick ? 'true' : 'false'); });
      $('#su-fields').hidden = pick !== 'password'; err.textContent = '';
    }
    $('#su-windows').addEventListener('click', function () { pick = 'windows'; sync(); });
    $('#su-password').addEventListener('click', function () { pick = 'password'; sync(); p1.focus(); });
    openGate(look, '#setup'); sync(); p1.focus();
    $('#setup-form').addEventListener('submit', function (e) {
      e.preventDefault();
      if (busy) return;
      if (pick === 'password' && p1.value.length < 8) { err.textContent = 'Your password must contain 8 or more characters.'; p1.focus(); return; }
      if (pick === 'password' && p1.value !== p2.value) { err.textContent = "The two passwords don't match."; p2.focus(); return; }
      busy = true; go.disabled = true; err.textContent = '';
      var a = pick === 'password' ? p1.value : '', b = pick === 'password' ? p2.value : ''; p1.value = p2.value = ''; // only the app keeps it
      call('setEncryption', { mode: pick, password: a, confirm: b }).then(function () { return closeGate('#setup'); }).catch(function (x) {
        err.textContent = x && x.message ? x.message : 'Something went wrong.'; busy = false; go.disabled = false; (pick === 'password' ? p1 : go).focus();
      });
      a = b = null;
    });
  }

  function showLock(look) {
    var pw = $('#lock-pw'), err = $('#lock-err'), go = $('#lock-go'), busy = false;
    openGate(look, '#lock');
    pw.focus();
    $('#lock-form').addEventListener('submit', function (e) {
      e.preventDefault();
      if (busy) return;
      if (!pw.value) { err.textContent = 'Enter your password.'; pw.focus(); return; }
      busy = true; go.disabled = true; err.textContent = '';
      var secret = pw.value; pw.value = '';
      call('unlock', { password: secret }).then(function () { return closeGate('#lock'); }).catch(function (x) {
        err.textContent = x && x.message ? x.message : 'Wrong password';
        busy = false; go.disabled = false; pw.focus();
      });
      secret = null;
    });
  }

  call('lockState').then(function (r) { if (r.gate === 'unlock') showLock(r); else if (r.gate === 'setup') showSetup(r); else boot(); }).catch(fail);

  function boot() {
  renderTabs();
  call('launchState').then(function (r) { S.run = r; renderRun(); }).catch(function () {});
  loadProfiles();
  loadClients();
  call('winState').then(function (r) { winIcons(r.maximized); }).catch(function () {});

  call('getState').then(function (r) {
    S.accounts = r.accounts; S.hide = r.hide; S.settings = r.settings; S.recent = r.recent || []; S.follow = r.followUser || '';
    setPlace(r.placeId || '');
    renderAll();
    renderRestore();
  }).catch(fail);

  setInterval(function () { if (S.view === 'accounts' && !dialogOpen() && !typing(document.activeElement)) renderAccounts(); }, 60000); // keeps "2 min ago" honest
  }
})();
