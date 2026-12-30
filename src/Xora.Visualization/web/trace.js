/* Xora Trace Explorer: execution tree of an imported D365 F&O trace. Local only: data comes from Visual Studio in pages;
   masked values never reach the page unless the user reveals them. Rendering is virtualized (only visible rows exist). */
(() => {
  'use strict';

  const PAGE = 200;
  const ROW_H = 28;
  const INDENT = 16;
  const OVERSCAN = 12;

  let api = null; // { send, esc, toast, copyText }
  const S = {
    index: null,
    containers: new Map(), // key -> { total, pages: Map<page, rows[]>, loading: Set<page> }
    waiters: new Map(),    // "key|page" -> [resolve]
    open: new Set(),       // expanded row keys: n<id> or g<parent>:<first>
    flat: [],
    selected: 0,
    selectedKey: null,
    detail: null,
    detailFor: 0,
    filter: { users: new Set(), sessions: new Set(), models: new Set(), sql: true, minUs: 0 },
    search: { query: '', matches: [], total: 0, pos: -1, pending: false, truncated: false },
    revealed: new Map(),   // "node:slot" -> text
    revealedUsers: new Map(),
    seq: 0,
    tab: 'code',
    code: null,
    showSystem: false,
    sqlWithValues: true,
    popover: null,
    mounted: false,
  };
  const els = {};

  // ---------- icons (inline SVG, currentColor) ----------
  const svg = (body, cls) => `<svg class="tx-svg ${cls || ''}" viewBox="0 0 16 16" aria-hidden="true">${body}</svg>`;
  const ICON = {
    session: svg('<circle cx="8" cy="5.4" r="2.6" fill="none" stroke="currentColor" stroke-width="1.4"/><path d="M2.8 13.6c.7-2.6 2.8-4 5.2-4s4.5 1.4 5.2 4" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"/>'),
    request: svg('<path d="M9.2 1.8 4 9h3.6l-.8 5.2L12 7H8.4z" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"/>'),
    method: svg('<rect x="2" y="2" width="12" height="12" rx="3.2" fill="none" stroke="currentColor" stroke-width="1.3"/><path d="M9.6 4.6c-1.3-.3-2 .3-2.2 1.4L6.6 11c-.2 1-.8 1.4-1.8 1.2M5.4 7.4h4" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linecap="round"/>'),
    cls: svg('<path d="M8 1.8 13.4 5v6L8 14.2 2.6 11V5z" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"/><path d="M2.8 5.1 8 8.2l5.2-3.1M8 8.2v5.8" fill="none" stroke="currentColor" stroke-width="1.1"/>'),
    sql: svg('<ellipse cx="8" cy="3.8" rx="5" ry="2" fill="none" stroke="currentColor" stroke-width="1.3"/><path d="M3 3.8v8.4c0 1.1 2.2 2 5 2s5-.9 5-2V3.8M3 8c0 1.1 2.2 2 5 2s5-.9 5-2" fill="none" stroke="currentColor" stroke-width="1.3"/>'),
    group: svg('<rect x="4.5" y="1.8" width="9.5" height="9.5" rx="2.2" fill="none" stroke="currentColor" stroke-width="1.2"/><rect x="2" y="4.6" width="9.5" height="9.5" rx="2.2" fill="var(--tx-row-bg)" stroke="currentColor" stroke-width="1.3"/>'),
    captured: svg('<circle cx="8" cy="8" r="4" fill="currentColor"/>', 'tx-vdot'),
    inferred: svg('<circle cx="8" cy="8" r="4.4" fill="none" stroke="currentColor" stroke-width="1.5" stroke-dasharray="2.2 1.8"/>', 'tx-vdot'),
    lock: svg('<rect x="3.5" y="7" width="9" height="6.8" rx="1.6" fill="none" stroke="currentColor" stroke-width="1.3"/><path d="M5.6 7V5.2a2.4 2.4 0 0 1 4.8 0V7" fill="none" stroke="currentColor" stroke-width="1.3"/>', 'tx-lock'),
    eye: svg('<path d="M1.6 8S4 3.6 8 3.6 14.4 8 14.4 8 12 12.4 8 12.4 1.6 8 1.6 8z" fill="none" stroke="currentColor" stroke-width="1.2"/><circle cx="8" cy="8" r="1.9" fill="currentColor"/>', 'tx-eye'),
    search: svg('<circle cx="7" cy="7" r="4.4" fill="none" stroke="currentColor" stroke-width="1.4"/><path d="m10.4 10.4 3.4 3.4" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/>'),
    open: svg('<path d="M6.5 3H3.5A1.5 1.5 0 0 0 2 4.5v8A1.5 1.5 0 0 0 3.5 14h8a1.5 1.5 0 0 0 1.5-1.5v-3M9 2h5v5M14 2 7.5 8.5" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round"/>'),
    chevron: svg('<path d="M6 3.5 10.5 8 6 12.5" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>', 'tx-chev-svg'),
    warn: svg('<path d="M8 2 14.5 13.5h-13z" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"/><path d="M8 6.5v3.2M8 11.6v.1" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/>'),
  };
  const OP_CLASS = { SELECT: 'op-select', INSERT: 'op-insert', UPDATE: 'op-update', DELETE: 'op-delete', CALL: 'op-call', MERGE: 'op-update' };

  // ---------- helpers ----------
  const esc = (s) => api.esc(s);
  const fmtMs = (v) => {
    if (v == null) return '—';
    if (v >= 1000) return (v / 1000).toFixed(v >= 10000 ? 1 : 2) + ' s';
    if (v >= 100) return Math.round(v) + ' ms';
    if (v >= 10) return v.toFixed(1) + ' ms';
    if (v >= 0.01) return v.toFixed(2) + ' ms';
    return v > 0 ? '<0.01 ms' : '0 ms';
  };
  const num = (v) => (v == null ? '—' : Number(v).toLocaleString('en-US'));
  const heat = (ms) => (ms >= 1000 ? 'h3' : ms >= 100 ? 'h2' : ms >= 10 ? 'h1' : 'h0');
  const rowKey = (row, containerKey) => (row.n > 1 ? `g${containerParent(containerKey)}:${row.id}` : `n${row.id}`);
  const containerParent = (key) => Number(key.split(':')[1]);
  const childContainer = (row, containerKey) => (row.n > 1 ? `g:${containerParent(containerKey)}:${row.id}` : `p:${row.id}`);
  const hasChildren = (row) => row.n > 1 || row.kids > 0;

  function send(message) { api.send(message); }

  // ---------- data loading ----------
  function request(key, page) {
    let c = S.containers.get(key);
    if (!c) { c = { total: -1, pages: new Map(), loading: new Set() }; S.containers.set(key, c); }
    if (c.pages.has(page)) return Promise.resolve();
    const waitKey = key + '|' + page;
    const promise = new Promise((resolve) => {
      const list = S.waiters.get(waitKey) || [];
      list.push(resolve);
      S.waiters.set(waitKey, list);
    });
    if (!c.loading.has(page)) {
      c.loading.add(page);
      const parts = key.split(':');
      const msg = { type: 'traceChildren', node: Number(parts[1]), offset: page * PAGE, limit: PAGE, requestId: S.seq };
      if (parts[0] === 'g') msg.group = Number(parts[2]);
      send(msg);
    }

    return promise;
  }

  function onChildren(msg) {
    if (msg.requestId !== S.seq) return; // stale (filter or trace changed)
    const key = msg.group ? `g:${msg.parent}:${msg.group}` : `p:${msg.parent}`;
    let c = S.containers.get(key);
    if (!c) { c = { total: -1, pages: new Map(), loading: new Set() }; S.containers.set(key, c); }
    const page = Math.floor(msg.offset / PAGE);
    c.total = msg.total;
    c.pages.set(page, msg.rows || []);
    c.loading.delete(page);
    const waitKey = key + '|' + page;
    (S.waiters.get(waitKey) || []).forEach((r) => r());
    S.waiters.delete(waitKey);
    scheduleFlatten();
  }

  function resetData() {
    S.seq++;
    S.containers.clear();
    S.waiters.clear();
    S.flat = [];
  }

  // ---------- flatten (tree → visible rows) ----------
  let flattenQueued = false;
  function scheduleFlatten() {
    if (flattenQueued) return;
    flattenQueued = true;
    requestAnimationFrame(() => { flattenQueued = false; flatten(); renderRows(); });
  }

  function flatten() {
    const out = [];
    const walk = (key, depth, parentDur) => {
      const c = S.containers.get(key);
      if (!c || c.total < 0) {
        out.push({ t: 'loading', depth, key });
        if (!c || !c.loading.size) request(key, 0);
        return;
      }

      if (c.total === 0) {
        if (depth > 0) out.push({ t: 'empty', depth, key });
        return;
      }

      const pages = Math.ceil(c.total / PAGE);
      const maxDur = depth === 0 ? Math.max(...[...c.pages.values()].flat().map((r) => r.dur), 0.0001) : parentDur;
      let gapStart = -1;
      const flushGap = (end) => {
        if (gapStart < 0) return;
        const count = Math.min(c.total, end * PAGE) - gapStart * PAGE;
        out.push({ t: 'gap', depth, key, page: gapStart, count });
        gapStart = -1;
      };
      for (let p = 0; p < pages; p++) {
        const rows = c.pages.get(p);
        if (!rows) { if (gapStart < 0) gapStart = p; continue; }
        flushGap(p);
        for (const row of rows) {
          const k = rowKey(row, key);
          out.push({ t: 'row', depth, key: k, container: key, row, share: maxDur > 0 ? Math.min(1, row.dur / maxDur) : 0 });
          if (hasChildren(row) && S.open.has(k)) walk(childContainer(row, key), depth + 1, row.dur);
        }
      }

      flushGap(pages);
    };
    walk('p:0', 0, 0);
    S.flat = out;
    if (els.spacer) els.spacer.style.height = out.length * ROW_H + 'px';
  }

  // ---------- rendering ----------
  function mount(body) {
    body.innerHTML = `<div class="tx" id="tx">
      <div class="tx-bar" id="tx-bar"></div>
      <div class="tx-legend" id="tx-legend"></div>
      <div class="tx-split" id="tx-split">
        <div class="tx-tree" id="tx-tree" tabindex="0" role="tree" aria-label="Execution tree">
          <div class="tx-head"><span>Call</span><span class="r">Time</span></div>
          <div class="tx-scroll" id="tx-scroll"><div class="tx-spacer" id="tx-spacer"></div><div class="tx-rows" id="tx-rows"></div></div>
        </div>
        <aside class="tx-detail" id="tx-detail" aria-label="Details"></aside>
      </div>
      <div class="tx-pop" id="tx-pop" hidden></div>
    </div>`;
    ['tx-bar', 'tx-split', 'tx-legend', 'tx-tree', 'tx-scroll', 'tx-spacer', 'tx-rows', 'tx-detail', 'tx-pop'].forEach((id) => { els[id.slice(3)] = document.getElementById(id); });
    els.scroll.addEventListener('scroll', () => requestAnimationFrame(renderRows), { passive: true });
    els.rows.addEventListener('click', onRowClick);
    els.rows.addEventListener('dblclick', onRowDblClick);
    els.tree.addEventListener('keydown', onKey);
    els.bar.addEventListener('click', onBarClick);
    els.bar.addEventListener('input', onBarInput);
    els.bar.addEventListener('keydown', onBarKey);
    els.bar.addEventListener('change', onBarChange);
    els.detail.addEventListener('click', onDetailClick);
    els.pop.addEventListener('change', onPopChange);
    els.pop.addEventListener('input', onPopInput);
    document.addEventListener('mousedown', (e) => {
      if (S.popover && !els.pop.contains(e.target) && !e.target.closest('[data-pop]')) closePopover();
    });
    new ResizeObserver(() => renderRows()).observe(els.scroll);
    S.mounted = true;
  }

  function render(body) {
    if (!S.mounted || !document.getElementById('tx')) { S.mounted = false; mount(body); }
    renderBar();
    renderLegend();
    flatten();
    renderRows();
    renderDetail();
  }

  function renderLegend() {
    const ix = S.index;
    const masking = ix && ix.masking !== 'Off' && !ix.revealAll;
    els.legend.innerHTML = `<span class="tx-leg">${ICON.captured}<b>Captured</b> recorded in the trace (SQL binds and literals)</span>
      <span class="tx-leg inf">${ICON.inferred}<b>Inferred</b> parameter value derived from the SQL the call ran, never a traced variable</span>
      ${masking ? `<span class="tx-leg">${ICON.lock}<b>Masked</b> personal data; click to reveal</span>` : ''}
      <span class="grow"></span>
      ${ix ? `<span class="tx-leg muted">${esc(ix.file)} · ${fmtMs(ix.spanMs)} · ${num(ix.calls)} calls · ${num(ix.sql)} statements · processed locally</span>` : ''}`;
  }

  function filterLabel(set, all, noun) {
    if (!set.size) return `All ${noun}`;
    if (set.size === 1) {
      const only = all.find((x) => set.has(x.index));
      return only ? (only.label || only.name) : `1 ${noun.replace(/s$/, '')}`;
    }

    return `${set.size} ${noun}`;
  }

  function renderBar() {
    const ix = S.index || { users: [], sessions: [], models: [] };
    const f = S.filter;
    const sessions = ix.sessions.map((s) => ({ index: s.index, label: 'Session ' + s.label }));
    const s = S.search;
    const pos = s.total ? `${s.pos + 1} / ${num(s.total)}${s.truncated ? '+' : ''}` : s.query && !s.pending ? 'No match' : '';
    const minOptions = [[0, 'All calls'], [100, '≥ 0.1 ms'], [1000, '≥ 1 ms'], [10000, '≥ 10 ms'], [100000, '≥ 100 ms'], [1000000, '≥ 1 s']];
    const focused = document.activeElement && document.activeElement.id === 'tx-q';
    const caret = focused ? document.activeElement.selectionStart : null;
    els.bar.innerHTML = `
      <div class="tx-search">${ICON.search}<input id="tx-q" type="text" placeholder="Search class, method, statement or value…" spellcheck="false" autocomplete="off" value="${esc(s.query)}">
        <span class="tx-pos">${s.pending ? 'Searching…' : esc(pos)}</span>
        <button class="ic" data-act="prev" title="Previous match (Shift+F3)" ${s.total ? '' : 'disabled'}>‹</button>
        <button class="ic" data-act="next" title="Next match (F3)" ${s.total ? '' : 'disabled'}>›</button>
      </div>
      <button class="tx-drop ${f.users.size ? 'on' : ''}" data-pop="users" title="Filter by user">${ICON.session}<span>${esc(filterLabel(f.users, ix.users, 'users'))}</span><i>▾</i></button>
      <button class="tx-drop ${f.sessions.size ? 'on' : ''}" data-pop="sessions" title="Filter by session">${ICON.request}<span>${esc(filterLabel(f.sessions, sessions, 'sessions'))}</span><i>▾</i></button>
      <button class="tx-drop ${f.models.size ? 'on' : ''}" data-pop="models" title="Show calls into these models (and the calls leading to them)">${ICON.cls}<span>${esc(filterLabel(f.models, ix.models, 'models'))}</span><i>▾</i></button>
      <button class="tx-tog ${f.sql ? 'on' : ''}" data-act="sql" title="Show SQL statements">${ICON.sql}<span>SQL</span></button>
      <select id="tx-min" title="Hide calls shorter than">${minOptions.map(([v, l]) => `<option value="${v}" ${f.minUs === v ? 'selected' : ''}>${l}</option>`).join('')}</select>
      <span class="grow"></span>
      ${ix.masking && ix.masking !== 'Off' ? `<button class="tx-tog ${ix.revealAll ? 'on warn' : ''}" data-act="revealAll" title="${ix.revealAll ? 'Mask personal data again' : 'Show every value of this trace unmasked (stays in this window)'}">${ix.revealAll ? ICON.eye : ICON.lock}<span>${ix.revealAll ? 'Values shown' : 'Values masked'}</span></button>` : ''}
      <button class="tx-tog" data-act="collapse" title="Collapse all">Collapse</button>
      <button class="tx-tog" data-act="close" title="Close the trace and delete its local index">Close trace</button>`;
    if (focused) {
      const q = document.getElementById('tx-q');
      q.focus();
      if (caret != null) q.setSelectionRange(caret, caret);
    }
  }

  function valueChip(v, compact, bare) {
    const key = v.node + ':' + v.slot;
    const revealed = S.revealed.get(key);
    const masked = v.masked && revealed == null;
    const text = masked ? '••••••' : revealed != null ? revealed : v.text;
    const shown = text === '' ? '(empty)' : text;
    const inferred = v.src === 'inferred';
    const name = inferred ? v.name : (v.name || '?');
    const op = inferred ? '≈' : v.op === 'SET' || v.op === 'VALUES' ? '=' : v.op || '=';
    const title = inferred
      ? `Inferred parameter ${v.name}${v.paramType ? ' (' + v.paramType + ')' : ''}. ${v.evidence || ''}`
      : `Captured ${v.src === 'bind' ? 'SQL bind' : 'literal in the statement'}${v.table ? ' · ' + v.table : ''}.${v.name}${v.sqlType ? ' · ' + v.sqlType : ''}`;
    const clipped = !compact || String(shown).length <= 28 ? shown : String(shown).slice(0, 27) + '…';
    return `<span class="tx-v ${inferred ? 'inf' : 'cap'} ${masked ? 'masked' : ''} ${revealed != null ? 'revealed' : ''}" title="${esc(title)}" ${masked ? `data-reveal="${esc(key)}"` : ''}>${inferred ? ICON.inferred : ICON.captured}${bare ? (inferred ? '<span class="o">≈</span>' : '') : `<span class="n">${esc(name)}</span><span class="o">${esc(op)}</span>`}<span class="t">${masked ? ICON.lock : ''}${esc(clipped)}</span></span>`;
  }

  function rowHtml(item, index) {
    const top = index * ROW_H;
    const pad = item.depth * INDENT;
    const guides = `<span class="tx-ind" style="width:${pad}px"></span>`;
    if (item.t !== 'row') {
      const label = item.t === 'loading' ? '<span class="tx-spin"></span>Loading…'
        : item.t === 'empty' ? 'No calls match the filters here'
          : `<button class="tx-more" data-gap="${esc(item.key)}" data-page="${item.page}">Load ${num(Math.min(item.count, PAGE))} more of ${num(item.count)} not loaded</button>`;
      return `<div class="tx-row tx-aux" style="transform:translateY(${top}px)" data-i="${index}">${guides}<span class="tx-auxt">${label}</span></div>`;
    }

    const r = item.row;
    const open = S.open.has(item.key);
    const kids = hasChildren(r);
    const chev = kids ? `<span class="tx-chev ${open ? 'open' : ''}">${ICON.chevron}</span>` : '<span class="tx-chev"></span>';
    const sel = item.key === S.selectedKey ? ' sel' : '';
    const match = S.search.matchSet && S.search.matchSet.has(r.id) ? ' match' : '';
    let icon;
    let label;
    let extra = '';
    if (r.n > 1) {
      icon = `<span class="tx-ico grp">${ICON.group}</span>`;
      const what = r.k === 'q' ? `<span class="tx-op ${OP_CLASS[r.owner] || 'op-other'}">${esc(r.owner || 'SQL')}</span><span class="tx-tbl">${esc(r.member || '')}</span>` : `<span class="tx-own">${esc(r.owner || '')}</span><span class="tx-sep">::</span><span class="tx-mem">${esc(r.member || r.text)}</span>`;
      label = `<span class="tx-count">×${num(r.n)}</span>${what}`;
      extra = `<span class="tx-sub">max ${fmtMs(r.max)}</span>`;
    } else if (r.k === 'm') {
      icon = `<span class="tx-ico m">${ICON.method}</span>`;
      label = `${r.owner ? `<span class="tx-own">${esc(r.owner)}</span><span class="tx-sep">::</span>` : ''}<span class="tx-mem">${esc(r.member || r.text)}</span>`;
      if (r.values && r.values.length) extra += `<span class="tx-vals">${r.values.map((v) => valueChip(v, true)).join('')}</span>`;
      if (r.model) extra += `<span class="tx-model" title="Model (from the traced source path)">${esc(r.model)}</span>`;
      if (r.noExit) extra += `<span class="tx-flag" title="No exit event: the call was still running when the trace stopped, or its exit was not traced">${ICON.warn}no exit</span>`;
    } else if (r.k === 'q') {
      icon = `<span class="tx-ico q ${OP_CLASS[r.owner] || 'op-other'}">${ICON.sql}</span>`;
      label = `<span class="tx-op ${OP_CLASS[r.owner] || 'op-other'}">${esc(r.owner || 'SQL')}</span><span class="tx-tbl">${esc(r.member || '')}</span>`;
      if (r.values && r.values.length) extra += `<span class="tx-vals">${r.values.map((v) => valueChip(v, true)).join('')}</span>`;
      else if (!r.member && r.text) extra += `<span class="tx-sqltext">${esc(r.text.slice(0, 160))}</span>`;
      if (r.fetches) extra += `<span class="tx-sub">${num(r.fetches)} fetch${r.fetches > 1 ? 'es' : ''}</span>`;
    } else if (r.k === 's') {
      icon = `<span class="tx-ico s">${ICON.session}</span>`;
      const revealedUser = r.userIndex != null ? S.revealedUsers.get(r.userIndex) : null;
      const user = r.user == null ? '' : r.userMasked && revealedUser == null
        ? `<span class="tx-user masked" data-ruser="${r.userIndex}" title="User id masked; click to reveal">${ICON.lock}${esc(r.user)}</span>`
        : `<span class="tx-user">${esc(revealedUser || r.user)}</span>`;
      label = `<span class="tx-mem">${esc(r.owner)}</span>${user}`;
      extra = `<span class="tx-sub">${num(r.kids)} request${r.kids === 1 ? '' : 's'}</span>`;
    } else {
      icon = `<span class="tx-ico r">${ICON.request}</span>`;
      label = `<span class="tx-mem">Request</span><span class="tx-own">${esc(r.member || '')}</span>`;
      extra = `<span class="tx-sub">${num(r.kids)} call${r.kids === 1 ? '' : 's'}</span>`;
    }

    const share = Math.max(0, Math.min(100, Math.round(item.share * 100)));
    const self = r.n > 1 || r.excl == null || r.k === 's' || r.k === 'r' ? '' : `<span class="tx-self" title="Exclusive (self) time">${fmtMs(r.excl)}</span>`;
    return `<div class="tx-row k-${r.k}${r.n > 1 ? ' grp' : ''}${sel}${match}" role="treeitem" aria-level="${item.depth + 1}" ${kids ? `aria-expanded="${open}"` : ''} style="transform:translateY(${top}px)" data-i="${index}">
      ${guides}${chev}${icon}<span class="tx-label">${label}</span>${extra}
      <span class="tx-time"><span class="tx-heat"><i class="${heat(r.dur)}" style="width:${share}%"></i></span>${self}<b class="${heat(r.dur)}">${fmtMs(r.dur)}</b></span></div>`;
  }

  function renderRows() {
    if (!els.scroll) return;
    const h = els.scroll.clientHeight || 600;
    const first = Math.max(0, Math.floor(els.scroll.scrollTop / ROW_H) - OVERSCAN);
    const last = Math.min(S.flat.length, Math.ceil((els.scroll.scrollTop + h) / ROW_H) + OVERSCAN);
    let html = '';
    for (let i = first; i < last; i++) {
      const item = S.flat[i];
      html += rowHtml(item, i);
      if (item.t === 'gap' && i >= first + OVERSCAN && i < last - OVERSCAN) request(item.key, item.page); // auto-load when scrolled into view
    }

    els.rows.innerHTML = html || (S.index ? '' : '<div class="tx-empty">No trace</div>');
  }

  // ---------- selection & detail ----------
  function select(index, opts) {
    const item = S.flat[index];
    if (!item || item.t !== 'row') return;
    S.selectedKey = item.key;
    S.selected = item.row.id;
    S.selectedIndex = index;
    if (opts && opts.scroll) scrollIntoView(index);
    renderRows();
    clearTimeout(select.timer);
    select.timer = setTimeout(() => {
      if (S.detailFor !== item.row.id) {
        S.detailFor = item.row.id;
        send({ type: 'traceDetail', node: item.row.id, requestId: S.seq });
        if (item.row.k === 'm' && !(item.row.n > 1)) send({ type: 'traceCode', node: item.row.id, requestId: S.seq });
      }
    }, 70);
  }

  function scrollIntoView(index) {
    const top = index * ROW_H;
    const h = els.scroll.clientHeight;
    if (top < els.scroll.scrollTop) els.scroll.scrollTop = top - ROW_H;
    else if (top + ROW_H > els.scroll.scrollTop + h) els.scroll.scrollTop = top - h + ROW_H * 3;
  }

  function toggle(index, expand) {
    const item = S.flat[index];
    if (!item || item.t !== 'row' || !hasChildren(item.row)) return false;
    const open = S.open.has(item.key);
    if (expand === true && open) return false;
    if (expand === false && !open) return false;
    if (open) S.open.delete(item.key); else S.open.add(item.key);
    flatten();
    renderRows();
    return true;
  }

  function sqlFormat(text) {
    return String(text || '')
      .replace(/\s+(FROM|WHERE|ORDER BY|GROUP BY|INNER JOIN|LEFT OUTER JOIN|CROSS JOIN|JOIN|VALUES|SET|OPTION)\b/g, '\n$1')
      .replace(/\s+(AND|OR)\s+/g, '\n   $1 ');
  }

  function sqlWithValues(text, values) {
    if (!S.sqlWithValues) return esc(sqlFormat(text));
    let position = 0;
    const byPos = new Map(values.filter((v) => v.src === 'bind').map((v) => [v.slot, v]));
    const formatted = esc(sqlFormat(text));
    return formatted.replace(/\?/g, () => {
      position++;
      const v = byPos.get(position);
      if (!v) return '?';
      const revealed = S.revealed.get(v.node + ':' + v.slot);
      const masked = v.masked && revealed == null;
      const shown = masked ? '••••••' : revealed != null ? revealed : v.text;
      return `<span class="tx-sqlv ${masked ? 'masked' : ''}" title="Placeholder ${position}: captured bind${v.sqlType ? ' (' + esc(v.sqlType) + ')' : ''}" ${masked ? `data-reveal="${esc(v.node + ':' + v.slot)}"` : ''}>${masked ? ICON.lock : ''}${esc(shown === '' ? "''" : shown)}</span>`;
    });
  }

  function renderDetail() {
    const box = els.detail;
    if (!box) return;
    const d = S.detail;
    if (els.split) els.split.classList.remove('code');
    if (!S.index) { box.innerHTML = ''; return; }
    if (!d || d.row.id !== S.selected) {
      box.innerHTML = `<div class="tx-dempty">${ICON.method}<p>Select a call or statement to see its timing, values and source.</p>
        <ul><li><b>↑ ↓</b> move · <b>→ ←</b> expand / collapse</li><li><b>Enter</b> open source · <b>/</b> search · <b>F3</b> next match</li></ul></div>`;
      return;
    }

    const r = d.row;
    const kindName = r.k === 'm' ? 'X++ method call' : r.k === 'q' ? 'SQL statement' : r.k === 's' ? 'Session' : 'Request';
    const title = r.k === 'm' ? `${r.owner ? `<span class="tx-own">${esc(r.owner)}</span><span class="tx-sep">::</span>` : ''}<span>${esc(r.member || r.text)}</span>`
      : r.k === 'q' ? `<span class="tx-op ${OP_CLASS[r.owner] || 'op-other'}">${esc(r.owner)}</span> ${esc(r.member || '')}`
        : esc(r.owner || '') + (r.member ? ' · ' + esc(r.member) : '');
    const crumbs = (d.path || []).filter((p) => p.id > 0);
    const compact = r.k === 'm' && !(r.n > 1) && S.tab === 'code' && crumbs.length > 3;
    const path = (compact ? [{ id: crumbs[0].id, label: '…', full: crumbs.map((p) => p.label).join(' › ') }, ...crumbs.slice(-2)] : crumbs).map((p) => p.full
      ? `<a data-goto="${p.id}" title="${esc(p.full)}">…</a>` : `<a data-goto="${p.id}" title="${esc(p.label)}">${esc(p.label.length > 42 ? p.label.slice(0, 41) + '…' : p.label)}</a>`).join('<i>›</i>');
    const grid = [['Duration', fmtMs(r.dur)]];
    if (r.k === 'm' || r.k === 'q') grid.push(['Self', fmtMs(r.excl)]);
    grid.push(['Starts at', '+' + fmtMs(r.start)]);
    if (r.k === 'q') {
      grid.push(['Prepare', fmtMs(d.prepareMs)]);
      if (r.fetches) grid.push(['Row fetches', `${num(r.fetches)} · ${fmtMs(d.fetchMs)}`]);
    }

    if (d.thread) grid.push(['Thread', String(d.thread)]);
    const totals = d.totals ? `<div class="tx-sec"><h5>${r.k === 'q' ? 'This statement' : 'This method'} in the whole trace</h5>
      <div class="tx-grid"><span>Executions</span><b>${num(d.totals.count)}</b><span>Total</span><b>${fmtMs(d.totals.totalMs)}</b>
      ${r.k === 'm' ? `<span>Self total</span><b>${fmtMs(d.totals.exclusiveMs)}</b>` : ''}<span>Longest</span><b>${fmtMs(d.totals.maxMs)}</b></div></div>` : '';

    let values = '';
    if (r.k === 'm') {
      values = `<div class="tx-sec"><h5>${ICON.inferred} Inferred parameters</h5>` +
        (d.inferred.length
          ? `<table class="tx-vt">${d.inferred.map((v) => `<tr><td class="n">${esc(v.name)}${v.paramType ? `<small>${esc(v.paramType)}</small>` : ''}</td><td>${valueChip(v, false, true)}</td></tr><tr class="ev"><td colspan="2">${esc(v.evidence || '')}</td></tr>`).join('')}</table>
             <p class="tx-note">Inferred values are not traced. X++ parameter and variable values are not in the trace; these are read from the SQL this call ran and the local source.</p>`
          : `<p class="tx-note">${esc(d.inferenceNote || 'Nothing to infer: this call ran no SQL itself.')}</p>`) + '</div>';
    } else if (r.k === 'q') {
      const shown = d.captured.filter((v) => S.showSystem || !v.system);
      const hidden = d.captured.length - shown.length;
      values = `<div class="tx-sec"><h5>${ICON.captured} Captured values <button class="tx-link" data-act="system">${S.showSystem ? 'Hide' : 'Show'} system columns${hidden ? ` (${hidden})` : ''}</button></h5>` +
        (shown.length
          ? `<table class="tx-vt cap">${shown.map((v) => `<tr class="${v.system ? 'sys' : ''}"><td class="p">${v.src === 'bind' ? '?' + v.slot : 'lit'}</td><td class="n">${esc(v.name)}<small>${esc(v.op || '')}${v.sqlType ? ' · ' + esc(v.sqlType) : ''}</small></td><td>${valueChip(v, false, true)}</td></tr>`).join('')}</table>`
          : '<p class="tx-note">No values were bound to this statement.</p>') + '</div>' +
        `<div class="tx-sec"><h5>${ICON.sql} Statement <button class="tx-link" data-act="sqlvalues">${S.sqlWithValues ? 'Show placeholders' : 'Show values'}</button><button class="tx-link" data-act="copysql">Copy</button></h5>
          <pre class="tx-sql">${sqlWithValues(d.fullText, d.captured)}</pre></div>`;
    }

    const source = r.k === 'm' ? `<div class="tx-sec"><h5>${ICON.cls} Source</h5>
        <div class="tx-src">${d.methodPath ? `<button class="primary" data-act="open">${ICON.open} Open in editor</button>` : ''}<span>${esc(d.sourceNote || '')}</span></div>
        ${d.sourceFile ? `<div class="tx-file" title="Source path recorded in the trace">${esc(d.sourceFile)}${d.sourceLine ? ` · line ${d.sourceLine}` : ''}</div>` : ''}</div>` : '';
    const context = `<div class="tx-sec"><h5>Context</h5><div class="tx-grid">
        ${d.session ? `<span>Session</span><b class="mono" title="${esc(d.session)}">${esc(d.session)}</b>` : ''}
        ${d.request ? `<span>Request</span><b class="mono">${esc(d.request)}</b>` : ''}
        ${r.model ? `<span>Model</span><b>${esc(r.model)}</b>` : ''}</div></div>`;
    const isMethod = r.k === 'm' && !(r.n > 1);
    const c = isMethod && S.code && S.code.node === r.id ? S.code : null;
    const codeAvailable = !c || c.available; // unknown until loaded: assume yes
    const showCode = isMethod && S.tab === 'code' && codeAvailable;
    els.split.classList.toggle('code', showCode);
    const tabs = isMethod ? `<div class="tx-tabs" role="tablist">
        <button data-tab="code" class="${showCode ? 'on' : ''}" ${codeAvailable ? '' : `disabled title="${esc(c.reason || '')}"`}>${ICON.cls}Code</button>
        <button data-tab="details" class="${showCode ? '' : 'on'}">${ICON.method}Details</button>
        ${d.methodPath ? `<button class="tx-openbtn" data-act="open" title="Open the method in the X++ editor">${ICON.open}Open in editor</button>` : ''}</div>` : '';
    const head = `<div class="tx-dhead"><div class="tx-kind">${r.k === 'q' ? ICON.sql : r.k === 'm' ? ICON.method : r.k === 's' ? ICON.session : ICON.request}${kindName}${r.noExit ? `<span class="tx-flag">${ICON.warn}no exit</span>` : ''}</div>
        <div class="tx-title">${title}</div>${path ? `<div class="tx-path">${path}</div>` : ''}${tabs}</div>`;
    if (showCode) {
      box.innerHTML = head + codeHtml(r, c);
      return;
    }

    box.innerHTML = head + `
      <div class="tx-sec"><div class="tx-grid">${grid.map(([k, v]) => `<span>${k}</span><b>${v}</b>`).join('')}</div></div>
      ${values}${isMethod && c && !c.available ? `<div class="tx-sec"><p class="tx-note">${ICON.warn} No code view: ${esc(c.reason || '')}</p></div>` : ''}${source}${totals}${context}`;
  }

  // ---------- code view: the method's local source with what this call did on each line ----------
  const XPP_KW = new Set(('abstract as asc avg break case catch changecompany class client container continue count crosscompany default delete_from desc display do edit else ' +
    'exists extends false final finally firstfast firstonly forceliterals forceplaceholders forupdate from group if implements in index insert_recordset ' +
    'internal is join like maxof minof new next nofetch notexists null optimisticlock order outer pessimisticlock private protected public readonly ' +
    'repeatableread retry return reverse select server static sum super switch this throw true try ttsabort ttsbegin ttscommit update_recordset using ' +
    'var void where while anytype boolean date int int64 real str guid utcdatetime exists').split(' '));

  /** Highlights one line of X++; <paramref name="state"/>.comment carries an open block comment to the next line. */
  function highlight(line, state) {
    let out = '';
    let i = 0;
    const push = (cls, text) => { out += cls ? `<span class="${cls}">${esc(text)}</span>` : esc(text); };
    while (i < line.length) {
      if (state.comment) {
        const end = line.indexOf('*/', i);
        const stop = end < 0 ? line.length : end + 2;
        push('c-com', line.slice(i, stop));
        i = stop;
        if (end >= 0) state.comment = false;
        continue;
      }

      const ch = line[i];
      if (ch === '/' && line[i + 1] === '/') { push('c-com', line.slice(i)); break; }
      if (ch === '/' && line[i + 1] === '*') { state.comment = true; continue; }
      if (ch === "'" || ch === '"') {
        let j = i + 1;
        while (j < line.length && line[j] !== ch) j += line[j] === '\\' ? 2 : 1;
        push('c-str', line.slice(i, j + 1));
        i = j + 1;
        continue;
      }

      if (/[A-Za-z_]/.test(ch)) {
        let j = i + 1;
        while (j < line.length && /\w/.test(line[j])) j++;
        const word = line.slice(i, j);
        push(XPP_KW.has(word.toLowerCase()) ? 'c-kw' : /^[A-Z]/.test(word) ? 'c-type' : '', word);
        i = j;
        continue;
      }

      if (/\d/.test(ch)) {
        let j = i + 1;
        while (j < line.length && /[\d.]/.test(line[j])) j++;
        push('c-num', line.slice(i, j));
        i = j;
        continue;
      }

      push('', ch);
      i++;
    }

    return out;
  }

  function codeHtml(r, c) {
    const metrics = `<div class="tx-cmetrics"><span><i>Duration</i><b class="${heat(r.dur)}">${fmtMs(r.dur)}</b></span><span><i>Self</i><b>${fmtMs(r.excl)}</b></span>
      <span><i>Starts</i><b>+${fmtMs(r.start)}</b></span>${c && c.model ? `<span><i>Model</i><b>${esc(c.model)}</b></span>` : ''}</div>`;
    if (!c) return metrics + '<div class="tx-cloading"><span class="tx-spin"></span>Reading the local source…</div>';
    const lines = c.lines || [];
    const params = new Map();
    for (const p of c.params || []) if (p.value) { const list = params.get(p.line) || []; list.push(p); params.set(p.line, list); }
    const notes = new Map();
    const ran = new Map(); // line -> share of this call's time spent by statements spanning it
    for (const a of c.annotations || []) {
      const list = notes.get(a.line) || [];
      list.push(a);
      notes.set(a.line, list);
      for (let l = a.start >= 0 ? a.start : a.line; l <= a.line; l++) ran.set(l, (ran.get(l) || 0) + a.totalMs / Math.max(r.dur, 0.0001));
    }
    // Parameters without a value: say so once, under the last of them, so an empty signature is not a mystery.
    const missing = (c.params || []).filter((p) => !p.value);
    const missingLine = missing.length ? Math.max(...(c.params || []).map((p) => p.line)) : -1;
    const hasCaptured = (c.annotations || []).some((a) => a.kind === 'sql' && (a.values || []).length);
    const hasCalls = (c.annotations || []).some((a) => a.kind === 'call');
    let first = 0;
    while (first < lines.length - 1 && !lines[first].trim()) first++;
    let last = lines.length - 1;
    while (last > first && !lines[last].trim()) last--;
    const state = { comment: false };
    let html = '';
    for (let i = first; i <= last; i++) {
      const text = lines[i];
      const here = notes.get(i) || [];
      const share = ran.get(i) || 0;
      const indent = (text.match(/^\s*/)[0] || '').replace(/\t/g, '    ').length;
      // One parameter on a short line: its value goes at the end of the line; otherwise in a row under it.
      const inferredHere = params.get(i) || [];
      const inlineParam = inferredHere.length === 1 && text.trim().length <= 60;
      const chips = (inlineParam ? valueChip(inferredHere[0].value, true) : '') + here.filter((a) => a.kind === 'call').map((a) => `<button class="tx-call ${heat(a.totalMs)}" data-goto="${a.node}" title="${esc(a.label)}: ${a.count} call${a.count > 1 ? 's' : ''} from this call, ${fmtMs(a.totalMs)} in total (max ${fmtMs(a.maxMs)}). Click to show it in the tree.">▶ ${a.count > 1 ? `${num(a.count)}× · ` : ''}${fmtMs(a.totalMs)}</button>`).join('');
      html += `<div class="tx-ln${ran.has(i) ? ' ran' : ''}${share >= 0.1 ? ' hot' : ''}"><span class="no">${i + 1}</span><span class="src">${highlight(text, state) || ' '}</span>${chips ? `<span class="tx-lchips">${chips}</span>` : ''}</div>`;
      if (inferredHere.length && !inlineParam) {
        html += `<div class="tx-anote inf" style="margin-left:${44 + indent * 7}px" title="Inferred from the SQL this call ran; X++ parameter values are not in the trace">
          <span class="tx-ameta">parameters</span>${inferredHere.map((p) => valueChip(p.value, false)).join('')}</div>`;
      }
      if (i === missingLine) {
        html += `<div class="tx-anote none" style="margin-left:${44 + indent * 7}px">
          <span class="tx-ameta">No value for ${missing.map((p) => `<code>${esc(p.name)}</code>`).join(', ')}.</span>
          <span class="tx-sub">A trace records method calls and SQL, not X++ arguments. Xora infers a parameter only when this call's own select compares a field to it${hasCaptured ? '' : ', and this call ran no SQL with values'}.</span></div>`;
      }

      for (const a of here.filter((x) => x.kind === 'sql')) {
        html += `<div class="tx-anote" style="margin-left:${44 + indent * 7}px" data-goto="${a.node}" title="Click to show this statement in the tree">
          <span class="tx-op ${OP_CLASS[a.label] || 'op-other'}">${esc(a.label)}</span><span class="tx-tbl">${esc(a.table || '')}</span>
          <span class="tx-ameta"><b class="${heat(a.totalMs)}">${fmtMs(a.totalMs)}</b>${a.count > 1 ? ` · ${num(a.count)}×` : ''}${a.fetches ? ` · ${num(a.fetches)} fetch${a.fetches > 1 ? 'es' : ''}` : ''}</span>
          ${(a.values || []).map((v) => valueChip(v, true)).join('')}
          ${a.otherValues ? `<span class="tx-sub">+${num(a.otherValues)} run${a.otherValues > 1 ? 's' : ''} with other values</span>` : ''}</div>`;
      }
    }

    const unplaced = (c.unplaced || []).length ? `<details class="tx-unplaced"><summary>${num(c.unplacedTotal)} not placed on a line</summary>
        ${c.unplaced.map((a) => `<div class="tx-urow" data-goto="${a.node}">${a.kind === 'sql' ? `<span class="tx-op ${OP_CLASS[a.label] || 'op-other'}">${esc(a.label)}</span><span class="tx-tbl">${esc(a.table || '')}</span>` : `<span class="tx-mem">${esc(a.label)}</span>`}<span class="grow"></span><span>${a.count > 1 ? num(a.count) + '× · ' : ''}${fmtMs(a.totalMs)}</span></div>`).join('')}</details>` : '';
    return metrics +
      // Legend: only the marks this view actually uses.
      ((params.size || hasCaptured || hasCalls) ? `<div class="tx-clegend">${params.size ? `<i class="lg-inf">${ICON.inferred}</i><span>inferred parameter</span>` : ''}${hasCaptured ? `<i class="lg-cap">${ICON.captured}</i><span>captured SQL value</span>` : ''}${hasCalls ? `<span class="tx-call h0">▶</span><span>calls made from this line</span>` : ''}</div>` : '') +
      `<div class="tx-code" role="region" aria-label="Source with trace values">${html}</div>` +
      `<p class="tx-note">Local source (${esc(c.path || '')}); it may differ from the traced build. Values and timings are this call's only.${c.note ? ' ' + esc(c.note) : ''}</p>${unplaced}`;
  }

  // ---------- events ----------
  function onRowClick(e) {
    const more = e.target.closest('[data-gap]');
    if (more) { request(more.dataset.gap, Number(more.dataset.page)); return; }
    const reveal = e.target.closest('[data-reveal]');
    if (reveal) { revealValue(reveal.dataset.reveal); return; }
    const ruser = e.target.closest('[data-ruser]');
    if (ruser) { send({ type: 'traceReveal', user: Number(ruser.dataset.ruser) }); return; }
    const rowEl = e.target.closest('.tx-row');
    if (!rowEl) return;
    const index = Number(rowEl.dataset.i);
    if (e.target.closest('.tx-chev')) { toggle(index); select(index); return; }
    select(index);
    els.tree.focus({ preventScroll: true });
  }

  function onRowDblClick(e) {
    const rowEl = e.target.closest('.tx-row');
    if (!rowEl || e.target.closest('[data-reveal],[data-gap]')) return;
    const index = Number(rowEl.dataset.i);
    const item = S.flat[index];
    if (item && item.t === 'row' && item.row.k === 'm' && item.row.n == null) send({ type: 'traceOpenSource', node: item.row.id });
    else toggle(index);
  }

  function onKey(e) {
    const i = S.flat.findIndex((x) => x.key === S.selectedKey);
    const move = (to) => { e.preventDefault(); const n = Math.max(0, Math.min(S.flat.length - 1, to)); for (let k = n; k >= 0 && k < S.flat.length; k += to >= i ? 1 : -1) { if (S.flat[k].t === 'row') { select(k, { scroll: true }); break; } } };
    switch (e.key) {
      case 'ArrowDown': move(i < 0 ? 0 : i + 1); break;
      case 'ArrowUp': move(i - 1); break;
      case 'PageDown': move(i + Math.floor(els.scroll.clientHeight / ROW_H)); break;
      case 'PageUp': move(i - Math.floor(els.scroll.clientHeight / ROW_H)); break;
      case 'Home': move(0); break;
      case 'End': move(S.flat.length - 1); break;
      case 'ArrowRight': e.preventDefault(); if (i >= 0 && !toggle(i, true)) move(i + 1); break;
      case 'ArrowLeft': {
        e.preventDefault();
        if (i < 0) break;
        if (!toggle(i, false)) {
          const depth = S.flat[i].depth;
          for (let k = i - 1; k >= 0; k--) if (S.flat[k].t === 'row' && S.flat[k].depth < depth) { select(k, { scroll: true }); break; }
        }

        break;
      }
      case 'Enter': {
        e.preventDefault();
        const item = S.flat[i];
        if (item && item.row.k === 'm' && item.row.n == null) send({ type: 'traceOpenSource', node: item.row.id });
        else if (i >= 0) toggle(i);
        break;
      }
      case 'F3': e.preventDefault(); stepMatch(e.shiftKey ? -1 : 1); break;
      case '/': e.preventDefault(); document.getElementById('tx-q').focus(); break;
      default: return;
    }

    e.stopPropagation();
  }

  function onBarClick(e) {
    const b = e.target.closest('button');
    if (!b) return;
    if (b.dataset.pop) { openPopover(b.dataset.pop, b); return; }
    switch (b.dataset.act) {
      case 'prev': stepMatch(-1); break;
      case 'next': stepMatch(1); break;
      case 'sql': S.filter.sql = !S.filter.sql; applyFilter(); break;
      case 'revealAll': send({ type: 'traceRevealAll', on: !(S.index && S.index.revealAll) }); break;
      case 'collapse': S.open.clear(); flatten(); renderRows(); break;
      case 'close': send({ type: 'traceClose' }); break;
      default: break;
    }
  }

  let searchTimer = 0;
  function onBarInput(e) {
    if (e.target.id !== 'tx-q') return;
    clearTimeout(searchTimer);
    const q = e.target.value;
    searchTimer = setTimeout(() => runSearch(q), 350);
  }

  function onBarKey(e) {
    if (e.target.id !== 'tx-q') return;
    if (e.key === 'Enter') { e.preventDefault(); clearTimeout(searchTimer); if (S.search.query === e.target.value.trim() && S.search.total) stepMatch(e.shiftKey ? -1 : 1); else runSearch(e.target.value); }
    else if (e.key === 'Escape') { e.target.value = ''; runSearch(''); els.tree.focus(); }
    else if (e.key === 'F3') { e.preventDefault(); stepMatch(e.shiftKey ? -1 : 1); }
    e.stopPropagation();
  }

  function onBarChange(e) {
    if (e.target.id === 'tx-min') { S.filter.minUs = Number(e.target.value); applyFilter(); }
  }

  function onDetailClick(e) {
    const reveal = e.target.closest('[data-reveal]');
    if (reveal) { revealValue(reveal.dataset.reveal); return; }
    const go = e.target.closest('[data-goto]');
    if (go) { locate(Number(go.dataset.goto)); return; }
    const tab = e.target.closest('[data-tab]');
    if (tab) { S.tab = tab.dataset.tab; renderDetail(); return; }
    const b = e.target.closest('button');
    if (!b) return;
    if (b.dataset.act === 'open') send({ type: 'traceOpenSource', node: S.selected });
    else if (b.dataset.act === 'system') { S.showSystem = !S.showSystem; renderDetail(); }
    else if (b.dataset.act === 'sqlvalues') { S.sqlWithValues = !S.sqlWithValues; renderDetail(); }
    else if (b.dataset.act === 'copysql') {
      const pre = els.detail.querySelector('.tx-sql');
      if (pre) api.copyText(pre.textContent, 'Copied the statement' + (S.sqlWithValues ? ' (with the values shown)' : ''));
    }
  }

  function revealValue(key) {
    const [node, slot] = key.split(':').map(Number);
    send({ type: 'traceReveal', node, slot });
  }

  // ---------- filters ----------
  function applyFilter() {
    closePopover();
    const f = S.filter;
    send({ type: 'traceFilter', users: [...f.users], sessions: [...f.sessions], models: [...f.models], sql: f.sql, minUs: f.minUs });
    resetData();
    renderBar();
    flatten();
    renderRows();
    if (S.search.query) runSearch(S.search.query);
  }

  function openPopover(kind, anchor) {
    if (S.popover === kind) { closePopover(); return; }
    S.popover = kind;
    const ix = S.index || { users: [], sessions: [], models: [] };
    const f = S.filter;
    let items;
    let set;
    if (kind === 'users') {
      set = f.users;
      items = ix.users.map((u) => ({ index: u.index, label: S.revealedUsers.get(u.index) || u.label, sub: `${num(u.sessions)} session${u.sessions === 1 ? '' : 's'} · ${num(u.calls)} calls`, masked: u.masked && !S.revealedUsers.has(u.index) }));
    } else if (kind === 'sessions') {
      set = f.sessions;
      items = ix.sessions.map((s) => {
        const user = ix.users.find((u) => u.index === s.user);
        return { index: s.index, label: 'Session ' + s.label, sub: `${user ? (S.revealedUsers.get(user.index) || user.label) + ' · ' : ''}${num(s.calls)} calls` };
      });
    } else {
      set = f.models;
      items = ix.models.map((m) => ({ index: m.index, label: m.name, sub: num(m.calls) + ' calls' }));
    }

    const rect = anchor.getBoundingClientRect();
    const host = document.getElementById('tx').getBoundingClientRect();
    els.pop.style.left = Math.max(8, rect.left - host.left) + 'px';
    els.pop.style.top = rect.bottom - host.top + 4 + 'px';
    els.pop.dataset.kind = kind;
    els.pop.innerHTML = `${items.length > 8 ? '<input class="tx-popq" type="text" placeholder="Filter…" spellcheck="false">' : ''}
      <div class="tx-popl">${items.map((x) => `<label data-label="${esc(x.label.toLowerCase())}"><input type="checkbox" value="${x.index}" ${set.has(x.index) ? 'checked' : ''}><span>${x.masked ? ICON.lock : ''}${esc(x.label)}</span><small>${esc(x.sub)}</small></label>`).join('') || '<div class="tx-note">None in this trace.</div>'}</div>
      <div class="tx-popf"><button data-clear="1">Show all</button></div>`;
    els.pop.hidden = false;
    els.pop.querySelector('[data-clear]').addEventListener('click', () => { set.clear(); applyFilter(); });
    const q = els.pop.querySelector('.tx-popq');
    if (q) q.focus();
  }

  function onPopChange(e) {
    const box = e.target;
    if (box.type !== 'checkbox') return;
    const kind = els.pop.dataset.kind;
    const set = S.filter[kind];
    const value = Number(box.value);
    if (box.checked) set.add(value); else set.delete(value);
    const f = S.filter;
    send({ type: 'traceFilter', users: [...f.users], sessions: [...f.sessions], models: [...f.models], sql: f.sql, minUs: f.minUs });
    resetData();
    renderBar();
    flatten();
    renderRows();
  }

  function onPopInput(e) {
    if (!e.target.classList.contains('tx-popq')) return;
    const q = e.target.value.trim().toLowerCase();
    els.pop.querySelectorAll('label').forEach((l) => { l.hidden = q && !l.dataset.label.includes(q); });
  }

  function closePopover() {
    S.popover = null;
    if (els.pop) els.pop.hidden = true;
  }

  // ---------- search & locate ----------
  function runSearch(query) {
    const q = (query || '').trim();
    S.search = { query: q, matches: [], total: 0, pos: -1, pending: !!q, truncated: false, matchSet: null };
    renderBar();
    renderRows();
    if (q) send({ type: 'traceSearch', query: q, requestId: S.seq });
  }

  function onSearch(msg) {
    if (msg.query !== S.search.query) return;
    S.search = { query: msg.query, matches: msg.matches || [], total: msg.total, pos: -1, pending: false, truncated: msg.truncated, matchSet: new Set((msg.matches || []).map((m) => m.id)) };
    renderBar();
    if (S.search.matches.length) stepMatch(1);
    else renderRows();
  }

  function stepMatch(delta) {
    const s = S.search;
    if (!s.matches.length) return;
    s.pos = (s.pos + delta + s.matches.length) % s.matches.length;
    renderBar();
    locate(s.matches[s.pos].id);
  }

  const locateWaiters = new Map();
  function locate(node) {
    send({ type: 'traceLocate', node });
    return new Promise((resolve) => locateWaiters.set(node, resolve));
  }

  async function onLocate(msg) {
    const done = locateWaiters.get(msg.node);
    locateWaiters.delete(msg.node);
    if (msg.hidden) { api.toast('That call is hidden by the current filters.', 'info'); if (done) done(); return; }
    const seq = S.seq;
    for (const step of msg.steps) {
      const key = `p:${step.parent}`;
      await request(key, Math.floor(step.item / PAGE));
      if (seq !== S.seq) return;
      if (step.group) {
        const groupKey = `g${step.parent}:${step.group}`;
        S.open.add(groupKey);
        await request(`g:${step.parent}:${step.group}`, Math.floor(step.member / PAGE));
        if (seq !== S.seq) return;
      }

      if (step.node !== msg.node) S.open.add(`n${step.node}`);
    }

    flatten();
    const index = S.flat.findIndex((x) => x.t === 'row' && x.row.id === msg.node && !(x.row.n > 1));
    if (index >= 0) select(index, { scroll: true });
    renderRows();
    if (done) done();
  }

  function onRevealed(msg) {
    if (msg.user >= 0) S.revealedUsers.set(msg.user, msg.text || '(empty)');
    else S.revealed.set(msg.node + ':' + msg.slot, msg.text == null ? '' : msg.text);
    renderRows();
    renderDetail();
  }

  // ---------- public ----------
  window.XoraTrace = {
    init(hostApi) { api = hostApi; },
    hasTrace() { return !!S.index; },
    /** Test hook (Xora.Diagnostics page tracesearch - text): searches and reveals the first match. */
    testSearch(query) {
      const input = document.getElementById('tx-q');
      if (input) input.value = query;
      runSearch(query);
    },
    render(body) { render(body); },
    unmount() { S.mounted = false; closePopover(); },
    onMessage(msg) {
      switch (msg.type) {
        case 'traceIndex': {
          const sameTrace = S.index && S.index.file === msg.file && S.index.events === msg.events;
          S.index = msg;
          resetData();
          if (!sameTrace) {
            S.open = new Set();
            S.selected = 0;
            S.selectedKey = null;
            S.code = null;
            S.detail = null;
            S.detailFor = 0;
            S.revealed.clear();
            S.revealedUsers.clear();
            S.filter = { users: new Set(), sessions: new Set(), models: new Set(), sql: true, minUs: 0 };
            S.search = { query: '', matches: [], total: 0, pos: -1, pending: false, truncated: false };
          } else {
            S.detailFor = 0;
            if (S.selected) send({ type: 'traceDetail', node: S.selected, requestId: S.seq });
          }

          if (!msg.revealAll) { S.revealed.clear(); S.revealedUsers.clear(); }
          return true;
        }

        case 'traceChildren': onChildren(msg); return false;
        case 'traceDetail': {
          const changed = !S.detail || S.detail.row.id !== msg.row.id;
          S.detail = msg;
          renderDetail();
          if (changed && els.detail) els.detail.scrollTop = 0;
          return false;
        }
        case 'traceCode':
          if (msg.node === S.selected) { S.code = msg; renderDetail(); }
          return false;
        case 'traceSearch': onSearch(msg); return false;
        case 'traceLocate': onLocate(msg); return false;
        case 'traceRevealed': onRevealed(msg); return false;
        case 'traceClosed':
          S.index = null;
          resetData();
          S.detail = null;
          return true;
        default: return false;
      }
    },
  };
})();
