/* Game Dashboard: every running game as a live tile, and one of them played in the big slot. Talks to the app only through chrome.webview.postMessage.
   The page draws empty boxes and says where they are; the app lays the live pictures (and the played window) on top of them. */
'use strict';

// Columns and tile width that make the pictures largest in a W x H box. A tile is a 16:9 picture with "extra" px under it.
// When that would be narrower than "min", as many columns as fit at "min" and the page scrolls. (checked by src/tests/Grid.Tests.mjs)
function bestFit(n, W, H, gap, extra, min) {
  var best = { cols: 1, w: 0 }, c, rows, w;
  for (c = 1; c <= n; c++) {
    rows = Math.ceil(n / c);
    w = Math.floor(Math.min((W - (c - 1) * gap) / c, ((H - (rows - 1) * gap) / rows - extra) * 16 / 9));
    if (w > best.w) best = { cols: c, w: w };
  }
  if (best.w >= min) return best;
  c = Math.max(1, Math.min(n, Math.floor((W + gap) / (min + gap))));
  return { cols: c, w: Math.max(0, Math.floor((W - (c - 1) * gap) / c)) };
}

(function () {
  var CL = { clients: [], exits: [], pending: [] }, names = {}, loaded = false;
  var items = [], tiles = {}, spot = 0, focusNo = 0, lastKey = '', small = null, sent = '', frame = 0, head = {};
  var wrap = $('#wrap'), games = $('#games'), slot = $('#slot');

  // ---------- what there is to show ----------
  function nameOf(userId, pid) {
    if (!userId) return 'Unknown game ' + pid;
    var a = names[userId];
    return a ? a.alias || a.username || 'Hidden account' : 'Account ' + userId;
  }

  function statusOf(it) {
    var c = it.c;
    if (it.pending) return ['online', it.pending.kind === 'rejoin' ? 'Rejoining' : 'Relaunching'];
    if (!c) return ['warn', 'Crashed'];
    if (c.hung) return ['warn', 'Not responding'];
    if (c.state === 'disconnected') return ['warn', 'Disconnected'];
    if (c.window === 'visible') return ['ingame', 'Running'];
    return ['', c.window === 'none' ? 'Starting' : cap1(c.window)];
  }

  // Problems first (not responding, disconnected, crashed), then the rest in start order.
  function rankOf(it) {
    var c = it.c;
    if (c) return c.hung ? 0 : c.state === 'disconnected' ? 1 : 3;
    return it.pending ? 3 : 2;
  }

  function build() {
    var pend = {}, has = {}, out = [];
    CL.pending.forEach(function (p) { pend[p.userId] = p; });
    CL.clients.forEach(function (c) { if (c.userId) has[c.userId] = true; out.push({ key: 'p' + c.pid, c: c, userId: c.userId }); });
    crashedExits(CL).forEach(function (e) { has[e.userId] = true; out.push({ key: 'u' + e.userId, exit: e, userId: e.userId }); });
    CL.pending.forEach(function (p) { if (!has[p.userId]) out.push({ key: 'u' + p.userId, userId: p.userId }); }); // between closing and starting again
    out.forEach(function (it) {
      it.pending = it.userId ? pend[it.userId] : null;
      it.name = nameOf(it.userId, it.c && it.c.pid);
      it.st = statusOf(it);
      it.rank = rankOf(it);
    });
    return out.sort(function (a, b) { return a.rank - b.rank; }); // the sort is stable
  }

  function current() { return spot ? items.filter(function (it) { return it.c && it.c.pid === spot; })[0] : null; }
  function playable() { return items.filter(function (it) { return it.c && it.c.window === 'visible' && !it.c.hung; }); }
  // closing or rejoining one of these is asked twice
  function healthy(it) { return !!(it && it.c && !it.c.hung && it.c.state !== 'disconnected'); }

  // ---------- actions ----------
  function play(it) {
    if (!it || !it.c) return;
    spot = it.c.pid;
    focusNo++; // also for the game already played: its window gets the keyboard back
    render();
    send(); // not on the next frame: the page may be covered by the game, and frames pause then
  }
  function leave() { spot = 0; render(); send(); }
  function step(by) {
    var list = playable(), i = list.map(function (it) { return it.c.pid; }).indexOf(spot);
    if (list.length) play(list[(i + by + list.length) % list.length]);
  }
  function rejoin(it) {
    if (it.c && it.c.pid === spot) leave(); // that window is about to close
    call('clientRejoin', { userId: it.userId }).catch(fail);
  }
  function close(it) {
    var pid = it.c.pid;
    if (pid === spot) leave();
    call('clientClose', { pid: pid }).catch(fail);
  }

  // A button that, for a running game, turns into a question for 3 seconds; the second press does it.
  function actButton(label, icon, ask, item, run) {
    var text = h('span', { text: label }), timer = 0, asked = '';
    var b = h('button', { type: 'button', class: 'btn act', title: label }, svg(icon), text);
    function set(t) { text.textContent = t; b.setAttribute('aria-label', t + ' ' + b.dataset.game); }
    b.reset = function () { clearTimeout(timer); timer = 0; b.classList.remove('ask'); set(label); };
    b.paint = function (shown, game) { b.dataset.game = game; b.hidden = !shown; if (!shown || (timer && item().key !== asked)) b.reset(); else if (!timer) set(label); }; // the question was about another game: ask again
    b.addEventListener('click', function () {
      if (ask && !timer && healthy(item())) { asked = item().key; b.classList.add('ask'); set(ask); timer = setTimeout(b.reset, 3000); return; }
      b.reset();
      run(item());
    });
    return b;
  }

  // ---------- tiles ----------
  function makeTile() {
    var t = { it: null }, item = function () { return t.it; };
    t.ph = h('span', { class: 'tile-ph' });
    t.pic = h('button', { type: 'button', class: 'tile-pic', on: { click: function () { play(t.it); } } }, t.ph);
    t.name = h('span', { class: 'nm' }); t.status = h('span'); t.use = h('span', { class: 'use mono' });
    t.show = h('button', { type: 'button', class: 'btn btn-sm act keep', title: 'Show window', on: { click: function () { call('clientShow', { pid: t.it.c.pid }).catch(fail); } } }, svg('eye'), h('span', { text: 'Show window' }));
    t.rejoin = actButton('Rejoin', 'rotate', 'Rejoin?', item, rejoin);
    t.close = actButton('Close', 'x', 'Close it?', item, close);
    t.dismiss = actButton('Dismiss', 'x', null, item, function (it) { call('exitDismiss', { userId: it.userId }).catch(fail); });
    [t.rejoin, t.close, t.dismiss].forEach(function (b) { b.classList.add('btn-sm'); });
    // in the side list the whole row plays, not only its picture
    t.el = h('li', { class: 'tile', on: { click: function (e) { if (spot && !e.target.closest('button')) play(t.it); } } },
      h('div', { class: 'tile-view' }, t.pic, t.show), // Show window sits on the empty picture: nothing is drawn over a window that is not up
      h('div', { class: 'tile-meta' },
        h('div', { class: 'tile-text' }, t.name, h('span', { class: 'tile-sub' }, t.status, t.use)),
        h('div', { class: 'tile-acts' }, t.rejoin, t.close, t.dismiss)));
    return t;
  }

  function paintPres(el, st) { el.className = 'pres ' + st[0]; clear(el); append(el, [h('i'), st[1]]); }

  function paintTile(t, it) {
    var c = it.c, crashed = !c && !!it.exit && !it.pending, now = !!c && c.pid === spot;
    t.it = it;
    t.name.textContent = it.name; t.name.title = it.name;
    paintPres(t.status, it.st);
    t.use.textContent = c ? (c.state === 'disconnected' && c.reason ? c.reason : Math.round(c.cpu) + '% · ' + memText(c.mem)) : '';
    t.use.title = t.use.textContent;
    clear(t.ph);
    if (crashed) append(t.ph, [h('b', { text: 'Crashed ' + rel(it.exit.at) }), it.exit.reason ? h('span', { text: it.exit.reason }) : null]);
    else if (!c) t.ph.textContent = it.st[1];
    else if (c.window !== 'visible') t.ph.textContent = it.st[1];
    t.pic.disabled = !c;
    t.pic.setAttribute('aria-label', (c ? 'Play ' : '') + it.name + ', ' + it.st[1] + (crashed ? ' ' + rel(it.exit.at) + (it.exit.reason ? ', ' + it.exit.reason : '') : ''));
    t.el.classList.toggle('problem', it.rank < 3);
    t.el.classList.toggle('crashed', crashed);
    t.el.classList.toggle('current', now);
    if (now) t.el.setAttribute('aria-current', 'true'); else t.el.removeAttribute('aria-current');
    t.show.hidden = !c || (c.window !== 'hidden' && c.window !== 'minimized');
    t.rejoin.paint(!!it.userId && !it.pending, it.name);
    t.close.paint(!!c, it.name);
    t.dismiss.paint(crashed, it.name);
  }

  // ---------- the page ----------
  // The focused button went away: on to "All games" while playing, else to the same tile, the game just played, or the first one.
  function keepFocus(was, row, cur) {
    var a = document.activeElement;
    if (was === document.body || (a !== document.body && a.getClientRects().length)) return;
    var t = row && row.isConnected ? row : tiles[lastKey] && tiles[lastKey].el, to = cur ? $('#all-back') : (t || games).querySelector('.tile-pic:not(:disabled)');
    if (to) to.focus({ preventScroll: true });
  }

  function render() {
    var focused = document.activeElement, row = focused && focused.closest('.tile'), alive = {};
    items = build();
    if (spot && !current()) { spot = 0; toast('The game you were playing closed.'); }
    var cur = current(), bad = items.filter(function (it) { return it.rank < 3; }).length;

    items.forEach(function (it, i) {
      var t = tiles[it.key] || (tiles[it.key] = makeTile());
      alive[it.key] = true;
      paintTile(t, it);
      if (games.children[i] !== t.el) games.insertBefore(t.el, games.children[i] || null);
    });
    Object.keys(tiles).forEach(function (k) { if (!alive[k]) { tiles[k].el.remove(); delete tiles[k]; } });
    if (focused && focused !== document.activeElement && games.contains(focused)) focused.focus({ preventScroll: true }); // moving a tile drops it

    $('.tb-dot').classList.toggle('on', CL.clients.length > 0);
    document.body.classList.toggle('playing', !!cur);
    $('#hd-all').hidden = !!cur; $('#hd-play').hidden = !cur; slot.hidden = !cur;
    $('#none').hidden = !loaded || items.length > 0;
    $('#stage').hidden = !items.length;
    $('#all-sub').textContent = items.length ? plural(items.length, 'game', 'games') + (bad ? ', ' + bad + (bad === 1 ? ' needs' : ' need') + ' attention' : '') : '';
    $('#all-sub').classList.toggle('warn', bad > 0);

    if (cur) {
      $('#play-av').textContent = cur.name.charAt(0).toUpperCase();
      $('#play-name').textContent = 'Playing ' + cur.name; $('#play-name').title = cur.name;
      paintPres($('#play-status'), cur.st);
      $('#play-note').textContent = small ? "Roblox can't be smaller than " + small.w + ' x ' + small.h + ', so it covers part of this window' : '';
      $('#play-prev').disabled = $('#play-next').disabled = playable().length < 2;
      head.rejoin.paint(!!cur.userId && !cur.pending, cur.name);
      head.close.paint(true, cur.name);
    }
    keepFocus(focused, row, cur);
    if (cur) lastKey = cur.key;
    fit();
    schedule();
  }

  // All games: the tiles grow to fill the window. Playing: the side list, sized by the stylesheet.
  function fit() {
    var all = !spot && items.length;
    var best = all ? bestFit(items.length, wrap.clientWidth - 4, wrap.clientHeight - 4, 16, 54, 240) : null;
    games.style.gridTemplateColumns = best ? 'repeat(' + best.cols + ', ' + best.w + 'px)' : '';
    items.forEach(function (it) { tiles[it.key].pic.style.height = best ? Math.round((best.w - 4) * 9 / 16) + 4 + 'px' : ''; });
  }

  // ---------- where the pictures go (physical pixels relative to the page) ----------
  function box(left, top, right, bottom) {
    var k = window.devicePixelRatio || 1, x = Math.round(left * k), y = Math.round(top * k);
    return { x: x, y: y, w: Math.max(0, Math.round(right * k) - x), h: Math.max(0, Math.round(bottom * k) - y) };
  }
  function boxOf(el) { var r = el.getBoundingClientRect(); return box(r.left, r.top, r.right, r.bottom); }

  function layout() {
    var l = { clip: box(0, 0, 0, 0), tiles: [], spot: null };
    if (!items.length) return l;
    var r = wrap.getBoundingClientRect(); // the scroller: pictures must not cover its scrollbar or what is above it
    l.clip = box(r.left, r.top, r.left + wrap.clientWidth, r.top + wrap.clientHeight);
    if (spot) { l.spot = boxOf(slot); l.spot.pid = spot; l.spot.focus = focusNo; }
    items.forEach(function (it) {
      if (!it.c || it.c.pid === spot || l.tiles.length >= 64) return;
      var b = boxOf(tiles[it.key].ph); b.pid = it.c.pid; l.tiles.push(b);
    });
    return l;
  }

  function send() {
    cancelAnimationFrame(frame); frame = 0;
    if (!loaded) return;
    var l = layout(), json = JSON.stringify(l);
    if (json === sent) return;
    sent = json;
    call('liveLayout', l).catch(function () { sent = ''; });
  }
  function schedule() { if (!frame) frame = requestAnimationFrame(send); }

  // ---------- events and start ----------
  function look(l) { document.documentElement.dataset.theme = l.theme; document.documentElement.dataset.accent = l.accent; }
  function setNames(list) { names = {}; list.forEach(function (a) { names[a.userId] = a; }); }

  function onEvent(name, d) {
    if (name === 'clients') { CL = d; loaded = true; render(); }
    else if (name === 'accounts') { setNames(d.accounts); render(); }
    else if (name === 'theme') look(d);
    else if (name === 'winState') winIcons(d.maximized);
    else if (name === 'liveState') { small = d.small; render(); }
    else if (name === 'liveSpot') {
      if (d.pid && !d.message) play(items.filter(function (it) { return it.c && it.c.pid === d.pid; })[0]); // the user brought that window up outside the page
      else { spot = d.pid; if (d.message) toast(d.message, true); sent = ''; render(); }
    }
  }

  listen(onEvent);
  wireFrame();
  head.rejoin = actButton('Rejoin', 'rotate', 'Rejoin?', current, rejoin);
  head.close = actButton('Close game', 'x', 'Close it?', current, close);
  append($('#play-acts'), [head.rejoin, head.close]);
  $('#all-back').addEventListener('click', leave);
  $('#play-prev').addEventListener('click', function () { step(-1); });
  $('#play-next').addEventListener('click', function () { step(1); });
  document.addEventListener('scroll', schedule, true); // capture: the tile area scrolls, not the document
  var sizes = new ResizeObserver(function () { fit(); schedule(); });
  sizes.observe(wrap); sizes.observe(slot);
  setInterval(render, 30000); // keeps "Crashed 3 min ago" honest

  call('state').then(function (r) { look(r.look); setNames(r.accounts); return call('clientsState'); }).then(function (r) { CL = r; loaded = true; render(); }).catch(fail);
  call('winState').then(function (r) { winIcons(r.maximized); }).catch(function () {});
})();
