/* Xora — Method Map graph app. Local only: no network access, no external resources. */
(() => {
  'use strict';

  const host = window.chrome && window.chrome.webview;
  const send = (message) => { if (host) host.postMessage(message); };
  const $ = (id) => document.getElementById(id);
  window.addEventListener('error', (e) => send({ type: 'log', text: 'JS error: ' + e.message + ' @' + e.lineno }));

  const FONT = '"Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif';
  const REL_TEXT = {
    focus: 'Focus', caller: 'Caller', callee: 'Call', coc: 'CoC wrapper', handler: 'Event handler',
    overriddenBy: 'Overridden by', overrides: 'Overrides', more: 'More',
  };
  const LANE_ORDER = { overrides: 0, coc: 1, handler: 2, overriddenBy: 3 };
  const COLUMN_GAP = 104;
  const ROW_GAP = 12;

  const state = {
    focus: null,
    mode: 'method',
    members: [],
    history: [],
    goingBack: false,
    meta: new Map(),
    layout: 'mindmap',
    pending: new Set(),
    lastRequested: null,
    counters: {},
    source: '',
    elapsed: 0,
    panelOpen: true,
    searchRequest: 0,
    finderItems: [],
    finderIndex: 0,
    finderTimer: 0,
    animating: false,
    matches: [],
    matchIndex: -1,
  };

  // ---------- helpers ----------
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const css = (name) => getComputedStyle(document.documentElement).getPropertyValue(name).trim();
  const avg = (values) => values.reduce((a, b) => a + b, 0) / values.length;
  const measureContext = document.createElement('canvas').getContext('2d');
  const measure = (text, font) => { measureContext.font = font; return measureContext.measureText(text).width; };
  const middleEllipsis = (text, max) => (text && text.length > max ? text.slice(0, Math.ceil(max / 2) - 1) + '…' + text.slice(-Math.floor(max / 2) + 1) : text || '');

  function rgba(hex, alpha) {
    const h = hex.replace('#', '');
    const n = parseInt(h.length === 3 ? h.split('').map((c) => c + c).join('') : h, 16);
    return `rgba(${(n >> 16) & 255}, ${(n >> 8) & 255}, ${n & 255}, ${alpha})`;
  }

  // ---------- cytoscape ----------
  const cy = cytoscape({
    container: $('cy'),
    elements: [],
    minZoom: 0.12,
    maxZoom: 2.5,
    wheelSensitivity: 0.3,
    boxSelectionEnabled: false,
    selectionType: 'single',
    autoungrabify: false,
    style: [],
  });

  function palette() {
    const dark = document.documentElement.dataset.theme !== 'light';
    const c = {
      dark,
      bg: css('--bg'),
      text: css('--text'),
      muted: css('--text-muted'),
      faint: css('--text-faint'),
      accent: css('--accent'),
      caller: css('--caller'),
      callee: css('--callee'),
      coc: css('--coc'),
      handler: css('--handler'),
      override: css('--override'),
    };
    c.nodeFill = dark ? '#252930' : '#ffffff';
    c.nodeBorder = dark ? 'rgba(255,255,255,0.10)' : 'rgba(15,23,42,0.14)';
    c.focusFill = dark ? rgba(c.accent, 0.20) : rgba(c.accent, 0.10);
    c.focusText = dark ? '#ffffff' : '#0f1a33';
    return c;
  }

  function customDot(color) {
    const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="8" height="8"><circle cx="4" cy="4" r="3" fill="none" stroke="${color}" stroke-width="1.5"/></svg>`;
    return 'data:image/svg+xml;utf8,' + encodeURIComponent(svg);
  }

  function buildStyle() {
    const c = palette();
    const tint = (color, a) => rgba(color, c.dark ? a : a * 0.7);
    return [
      {
        selector: 'node',
        style: {
          shape: 'round-rectangle',
          'corner-radius': 10,
          width: (n) => n.data('w'),
          height: (n) => n.data('h'),
          'background-color': c.nodeFill,
          'border-width': 1,
          'border-color': c.nodeBorder,
          label: 'data(display)',
          color: c.text,
          'font-family': FONT,
          'font-size': 11.5,
          'font-weight': 500,
          'text-wrap': 'wrap',
          'text-max-width': (n) => n.data('w') - 14,
          'text-valign': 'center',
          'text-halign': 'center',
          'line-height': 1.35,
          'min-zoomed-font-size': 5,
          'overlay-opacity': 0,
          'transition-property': 'opacity, border-color, background-color, border-width',
          'transition-duration': 140,
        },
      },
      { selector: 'node.caller', style: { 'border-color': tint(c.caller, 0.55) } },
      { selector: 'node.callee', style: { 'border-color': tint(c.callee, 0.6), 'background-color': c.dark ? '#212c2d' : '#f5fbfa' } },
      { selector: 'node.coc', style: { 'border-color': tint(c.coc, 0.75), 'background-color': c.dark ? '#2d2a22' : '#fdf8ee' } },
      { selector: 'node.handler', style: { 'border-color': tint(c.handler, 0.75), 'background-color': c.dark ? '#29263a' : '#f7f4fe' } },
      { selector: 'node.overriddenBy, node.overrides', style: { 'border-color': tint(c.override, 0.7), 'border-style': 'dashed' } },
      {
        selector: 'node.focus',
        style: {
          'background-color': c.focusFill,
          'border-color': c.accent,
          'border-width': 1.5,
          color: c.focusText,
          'font-size': 13,
          'font-weight': 600,
          'underlay-color': c.accent,
          'underlay-opacity': c.dark ? 0.10 : 0.07,
          'underlay-padding': 8,
          'underlay-shape': 'round-rectangle',
        },
      },
      {
        selector: 'node.custom',
        style: {
          'background-image': customDot(c.accent),
          'background-width': 8,
          'background-height': 8,
          'background-position-x': (n) => n.data('w') - 13,
          'background-position-y': 7,
          'background-fit': 'none',
          'background-clip': 'none',
          'background-image-containment': 'over',
        },
      },
      {
        selector: 'node.more',
        style: {
          'background-opacity': 0,
          'border-style': 'dashed',
          'border-color': c.faint,
          color: c.muted,
          'font-size': 11,
        },
      },
      {
        selector: 'node.category',
        style: {
          // Cytoscape ignores alpha in colours; opacity is a separate property.
          'background-color': (n) => categoryColor(c, n.data('rel')),
          'background-opacity': c.dark ? 0.14 : 0.10,
          'border-width': 0,
          color: (n) => categoryColor(c, n.data('rel')),
          'font-size': 11,
          'font-weight': 600,
          'text-wrap': 'none',
          'corner-radius': 14,
        },
      },
      { selector: 'node.category.collapsed', style: { 'border-width': 1, 'border-style': 'dashed', 'border-color': (n) => categoryColor(c, n.data('rel')), 'border-opacity': 0.6, 'background-opacity': c.dark ? 0.06 : 0.05 } },
      { selector: 'node.element.focus', style: { 'font-size': 13.5 } },
      { selector: '.hidden', style: { display: 'none' } },
      { selector: 'node.hover', style: { 'border-color': c.accent } },
      { selector: 'node.more.hover', style: { color: c.accent } },
      {
        selector: 'node:selected',
        style: {
          'border-color': c.accent,
          'border-width': 2,
          'underlay-color': c.accent,
          'underlay-opacity': c.dark ? 0.14 : 0.10,
          'underlay-padding': 6,
          'underlay-shape': 'round-rectangle',
        },
      },
      { selector: 'node.match', style: { 'border-color': c.accent, 'border-width': 2 } },
      {
        selector: 'edge',
        style: {
          'curve-style': 'unbundled-bezier',
          'edge-distances': 'node-position',
          width: 1.25,
          'line-color': tint(c.caller, 0.55),
          'target-arrow-color': tint(c.caller, 0.75),
          'target-arrow-shape': 'triangle',
          'arrow-scale': 0.62,
          'line-cap': 'round',
          'font-family': FONT,
          'font-size': 10,
          color: c.muted,
          'text-background-color': c.bg,
          'text-background-opacity': 0.92,
          'text-background-padding': 3,
          'text-background-shape': 'round-rectangle',
          'overlay-opacity': 0,
          'transition-property': 'opacity, line-color, width',
          'transition-duration': 140,
        },
      },
      { selector: 'edge.down', style: { 'line-color': tint(c.callee, 0.5), 'target-arrow-color': tint(c.callee, 0.75) } },
      { selector: 'edge.coc', style: { 'line-color': tint(c.coc, 0.75), 'target-arrow-color': c.coc, width: 1.4 } },
      { selector: 'edge.handler', style: { 'line-color': tint(c.handler, 0.75), 'target-arrow-color': c.handler, 'line-style': 'dashed', 'line-dash-pattern': [2, 3] } },
      { selector: 'edge.override', style: { 'line-color': tint(c.override, 0.7), 'target-arrow-color': c.override, 'line-style': 'dashed', 'line-dash-pattern': [6, 4] } },
      { selector: 'edge.back', style: { 'line-style': 'dashed', 'line-dash-pattern': [4, 4], opacity: 0.55 } },
      { selector: 'edge.more', style: { 'line-style': 'dashed', 'line-dash-pattern': [2, 4], 'target-arrow-shape': 'none', opacity: 0.6 } },
      { selector: 'edge.loop', style: { 'curve-style': 'bezier', 'loop-direction': '0deg', 'loop-sweep': '-70deg', 'control-point-step-size': 46 } },
      { selector: 'edge.labeled', style: { label: 'data(label)' } },
      { selector: 'edge:selected', style: { width: 2, 'line-color': c.accent, 'target-arrow-color': c.accent, label: 'data(label)' } },
      { selector: '.faded', style: { opacity: 0.16 } },
      { selector: 'edge.faded', style: { opacity: 0.08 } },
    ];
  }

  function categoryColor(c, rel) {
    switch (rel) {
      case 'callee': return c.callee;
      case 'coc': return c.coc;
      case 'handler': return c.handler;
      case 'overrides': case 'overriddenBy': return c.override;
      default: return c.caller;
    }
  }

  function restyle() {
    cy.style(buildStyle());
  }

  // ---------- graph model ----------
  function nodeSize(m) {
    if (m.kind === 'more') {
      return { w: Math.round(measure(m.label, `500 11px ${FONT}`) + 30), h: 28 };
    }

    if (m.kind === 'category') {
      return { w: Math.round(measure(categoryText(m), `600 11px ${FONT}`) + 30), h: 30 };
    }

    const focus = m.rel === 'focus';
    const size = focus ? 13 : 11.5;
    const owner = middleEllipsis(m.owner, 40);
    const width = Math.max(measure(m.label, `600 ${size}px ${FONT}`), measure(owner, `500 ${size}px ${FONT}`)) + (focus ? 40 : 30);
    return { w: Math.round(Math.max(focus ? 140 : 96, Math.min(300, width))), h: focus ? 52 : 42 };
  }

  function categoryText(m) {
    return `${m.label}  ${m.count}${m.collapsed ? '  +' : ''}`;
  }

  /** Hides or shows everything listed under a collapsed category (including its "+N more" node). */
  function applyCollapsed() {
    cy.batch(() => {
      for (const m of state.meta.values()) {
        const parent = m.from && state.meta.get(m.from);
        const hide = !!(parent && parent.kind === 'category' && parent.collapsed);
        m.hidden = hide;
        cy.getElementById(m.id).toggleClass('hidden', hide);
      }
    });
  }

  function toggleCategory(id) {
    const m = state.meta.get(id);
    if (!m || m.kind !== 'category') return;
    m.collapsed = !m.collapsed;
    const node = cy.getElementById(id);
    node.toggleClass('collapsed', m.collapsed);
    node.data('display', categoryText(m));
    Object.assign(m, nodeSize(m));
    node.data('w', m.w);
    applyCollapsed();
    runLayout();
    renderPanel(selectedId() || state.focus);
  }

  function addNodes(nodes, anchor, dir) {
    const added = [];
    for (const n of nodes || []) {
      if (state.meta.has(n.id)) {
        continue;
      }

      const m = {
        id: n.id,
        label: n.label || '',
        owner: n.owner || '',
        kind: n.kind,
        rel: n.rel,
        elementKind: n.elementKind,
        module: n.module,
        custom: !!n.custom,
        note: n.note,
        lane: anchor ? false : !!n.lane,
        col: anchor ? anchor.col + (dir === 'up' ? -1 : 1) : n.col,
        from: anchor ? anchor.id : n.parent,
        dir: anchor ? dir : n.dir,
        loadedUp: !!n.loadedUp,
        loadedDown: !!n.loadedDown,
        more: n.more,
        category: n.category,
        order: state.meta.size,
        count: n.count || 0,
        collapsed: !!n.collapsed,
      };
      Object.assign(m, nodeSize(m));
      state.meta.set(m.id, m);
      const classes = [m.rel, m.kind, m.custom ? 'custom' : '', m.collapsed ? 'collapsed' : ''].filter(Boolean).join(' ');
      const display = m.kind === 'more' ? m.label : m.kind === 'category' ? categoryText(m) : `${m.label}\n${middleEllipsis(m.owner, 40)}`;
      const start = anchor ? cy.getElementById(anchor.id).position() : { x: 0, y: 0 };
      cy.add({ group: 'nodes', data: { id: m.id, display, w: m.w, h: m.h, label: m.label, owner: m.owner, rel: m.rel }, classes, position: { x: start.x, y: start.y } });
      added.push(m);
    }

    return added;
  }

  function addEdges(edges) {
    for (const e of edges || []) {
      if (cy.getElementById(e.id).length || !state.meta.has(e.source) || !state.meta.has(e.target)) {
        continue;
      }

      const s = state.meta.get(e.source);
      const t = state.meta.get(e.target);
      const classes = [e.kind];
      if (s.kind === 'more' || t.kind === 'more') classes.push('more');
      if (e.kind === 'call' && t.col > 0 && s.col >= 0) classes.push('down');
      if (e.kind === 'call' && s.id !== t.id && t.col <= s.col && s.kind !== 'more' && t.kind !== 'more') classes.push('back');
      if (s.id === t.id) classes.push('loop');
      const label = e.label || (e.refs > 1 ? `×${e.refs}` : '');
      cy.add({ group: 'edges', data: { id: e.id, source: e.source, target: e.target, kind: e.kind, conf: e.conf, label, refs: e.refs, line: e.line }, classes: classes.join(' ') });
    }
  }

  // ---------- layout ----------
  function computeMindMap() {
    const columns = new Map();
    for (const m of state.meta.values()) {
      if (m.hidden) continue;
      if (!columns.has(m.col)) columns.set(m.col, []);
      columns.get(m.col).push(m);
    }

    const keys = [...columns.keys()];
    const minCol = Math.min(0, ...keys);
    const maxCol = Math.max(0, ...keys);
    const width = (c) => (columns.has(c) ? Math.max(...columns.get(c).map((m) => m.w)) : 120);
    const x = { 0: 0 };
    for (let c = 1; c <= maxCol; c++) x[c] = x[c - 1] + width(c - 1) / 2 + COLUMN_GAP + width(c) / 2;
    for (let c = -1; c >= minCol; c--) x[c] = x[c + 1] - width(c + 1) / 2 - COLUMN_GAP - width(c) / 2;

    const pos = {};
    // Column 0: focus, then lane (CoC, handlers, overrides) stacked beneath it.
    const zero = columns.get(0) || [];
    const focus = zero.find((m) => m.id === state.focus);
    const rest = zero.filter((m) => m !== focus).sort((a, b) =>
      (a.lane ? 0 : 1) - (b.lane ? 0 : 1) || (LANE_ORDER[a.rel] ?? 9) - (LANE_ORDER[b.rel] ?? 9) || a.label.localeCompare(b.label));
    let bottom = 0;
    if (focus) {
      pos[focus.id] = { x: 0, y: 0 };
      bottom = focus.h / 2 + 18;
    }

    for (const m of rest) {
      pos[m.id] = { x: 0, y: bottom + m.h / 2 };
      bottom += m.h + ROW_GAP;
    }

    const neighbors = (id) => cy.getElementById(id).neighborhood('node').map((n) => n.id());
    const place = (c, inner) => {
      const nodes = columns.get(c);
      for (const m of nodes) {
        const ys = neighbors(m.id).filter((id) => pos[id] && state.meta.get(id).col === inner).map((id) => pos[id].y);
        m.desired = ys.length ? avg(ys) : (pos[m.from] ? pos[m.from].y : 0);
      }

      nodes.sort((a, b) => a.desired - b.desired || (a.kind === 'more') - (b.kind === 'more') || a.order - b.order);
      const ys = [];
      let prevBottom = -Infinity;
      for (const m of nodes) {
        const y = Math.max(m.desired, prevBottom + ROW_GAP + m.h / 2);
        ys.push(y);
        prevBottom = y + m.h / 2;
      }

      const shift = -avg(nodes.map((m, i) => ys[i] - m.desired));
      nodes.forEach((m, i) => { pos[m.id] = { x: x[c], y: ys[i] + shift }; });
    };

    for (let c = -1; c >= minCol; c--) if (columns.has(c)) place(c, c + 1);
    for (let c = 1; c <= maxCol; c++) if (columns.has(c)) place(c, c - 1);
    return pos;
  }

  function applyCurves(pos) {
    cy.batch(() => {
      cy.edges().forEach((e) => {
        const s = e.source();
        const t = e.target();
        if (s.id() === t.id()) return;
        const sp = pos[s.id()] || s.position();
        const tp = pos[t.id()] || t.position();
        const sw = s.data('w') / 2;
        const tw = t.data('w') / 2;
        const dx = tp.x - sp.x;
        let a;
        let b;
        let sep;
        let tep;
        if (Math.abs(dx) < 30) {
          // Same column (e.g. CoC/handler lane): leave and enter on the right, bulging outwards.
          const bulge = 34 + Math.min(70, Math.abs(tp.y - sp.y) * 0.12);
          a = { x: sp.x + sw + bulge, y: sp.y };
          b = { x: tp.x + tw + bulge, y: tp.y };
          sep = '50% 0%';
          tep = '50% 0%';
        } else {
          const dir = Math.sign(dx);
          const ax = sp.x + dir * sw;
          const bx = tp.x - dir * tw;
          const h = (bx - ax) * 0.5;
          a = { x: ax + h, y: sp.y };
          b = { x: bx - h, y: tp.y };
          sep = dir > 0 ? '50% 0%' : '-50% 0%';
          tep = dir > 0 ? '-50% 0%' : '50% 0%';
        }

        const vx = tp.x - sp.x;
        const vy = tp.y - sp.y;
        const len2 = vx * vx + vy * vy || 1;
        const len = Math.sqrt(len2);
        const rel = (p) => {
          const px = p.x - sp.x;
          const py = p.y - sp.y;
          // Cytoscape measures control-point distances along the normal (-vy, vx).
          return { w: (px * vx + py * vy) / len2, d: (py * vx - px * vy) / len };
        };
        const ra = rel(a);
        const rb = rel(b);
        e.style({
          'source-endpoint': sep,
          'target-endpoint': tep,
          'control-point-weights': [ra.w, rb.w],
          'control-point-distances': [ra.d, rb.d],
        });
      });
    });
  }

  function runLayout(options) {
    const { animate = true, fit = false, after } = options || {};
    hideHandles();
    state.animating = true;
    const done = () => {
      state.animating = false;
      updateHandles();
      if (after) after();
    };

    if (state.layout === 'layered') {
      const layout = cy.elements(':visible').layout({
        name: 'dagre', rankDir: 'LR', nodeSep: 14, rankSep: 96, edgeSep: 8, ranker: 'network-simplex',
        animate, animationDuration: 260, fit, padding: 64,
      });
      layout.one('layoutstop', () => {
        const pos = {};
        cy.nodes().forEach((n) => { pos[n.id()] = n.position(); });
        applyCurves(pos);
        done();
      });
      layout.run();
      return;
    }

    const pos = computeMindMap();
    applyCurves(pos);
    const layout = cy.layout({
      name: 'preset', positions: (n) => pos[n.id()] || n.position(), animate, animationDuration: 280,
      animationEasing: 'ease-out-cubic', fit, padding: 64,
    });
    layout.one('layoutstop', done);
    layout.run();
  }

  function fitAll(duration) {
    const eles = cy.elements();
    if (!eles.length) return;
    cy.animate({ fit: { eles, padding: 64 } }, {
      duration: duration == null ? 260 : duration,
      complete: () => {
        if (cy.zoom() > 1.15) cy.zoom({ level: 1.15, position: cy.getElementById(state.focus).position() });
        updateHandles();
      },
    });
  }

  /** Opens on the focus and its direct neighbours at a readable zoom; deeper levels are a pan away. */
  function fitNearFocus() {
    const near = cy.nodes(':visible').filter((n) => {
      const m = state.meta.get(n.id());
      return m && Math.abs(m.col) <= 1;
    });
    const panelWidth = state.panelOpen ? 320 : 0;
    cy.fit(near.length ? near : cy.elements(), 56);
    const zoom = Math.max(0.6, Math.min(1.1, cy.zoom()));
    const focus = cy.getElementById(state.focus);
    cy.zoom(zoom);
    if (focus.length) {
      const p = focus.position();
      cy.pan({ x: (cy.width() - panelWidth) / 2 - p.x * zoom, y: cy.height() / 2 - p.y * zoom });
    }
  }

  function centerFocus() {
    const n = cy.getElementById(state.focus);
    if (n.length) cy.animate({ center: { eles: n }, zoom: Math.max(cy.zoom(), 0.85) }, { duration: 260, complete: updateHandles });
  }

  // ---------- messages from Visual Studio ----------
  function handleMessage(msg) {
    switch (msg.type) {
      case 'theme': applyTheme(msg); break;
      case 'loading': showLoading(msg.text); break;
      case 'graph': loadGraph(msg); break;
      case 'fragment': applyFragment(msg); break;
      case 'status': showError(msg.title, msg.text); break;
      case 'toast': toast(msg.text, msg.level); break;
      case 'showFinder': openFinder(msg.text); break;
      case 'searchResult': renderResults(msg); break;
      case 'test': runTest(msg); break;
      default: break;
    }
  }

  function applyTheme(msg) {
    document.documentElement.dataset.theme = msg.dark ? 'dark' : 'light';
    if (msg.background) document.documentElement.style.setProperty('--bg', msg.background);
    restyle();
  }

  function showLoading(text) {
    $('progress').hidden = false;
    $('state-error').hidden = true;
    if (text) {
      state.lastRequested = null;
      $('crumb-title').textContent = text;
    }
  }

  function loadGraph(msg) {
    closeFinder();
    $('progress').hidden = true;
    $('state-empty').hidden = true;
    $('state-error').hidden = true;
    if (state.focus && state.focus !== msg.focus && !state.goingBack) {
      state.history.push(state.focus);
    }

    state.goingBack = false;
    $('btn-back').disabled = state.history.length === 0;
    state.focus = msg.focus;
    state.lastRequested = msg.focus;
    state.counters = msg.counters || {};
    state.source = msg.source || '';
    state.elapsed = msg.elapsedMs || 0;
    state.pending.clear();
    state.meta.clear();
    cy.elements().remove();
    clearSearch();

    state.mode = msg.mode || 'method';
    state.members = msg.members || [];
    addNodes(msg.nodes, null);
    addEdges(msg.edges);
    applyCollapsed();
    const focusMeta = state.meta.get(msg.focus);
    $('crumb-title').textContent = !focusMeta ? msg.focus
      : state.mode === 'element' ? `${focusMeta.label} · ${focusMeta.owner}` : `${focusMeta.owner}.${focusMeta.label}`;
    $('crumb-mode').textContent = state.mode === 'element' ? 'Element Map' : 'Method Map';

    runLayout({ animate: false });
    fitNearFocus();

    cy.$(':selected').unselect();
    renderNotices(msg.notices);
    renderStatus();
    renderPanel(msg.focus);
    updateHandles();
  }

  function applyFragment(msg) {
    const key = msg.anchor + '|' + msg.dir;
    state.pending.delete(key);
    const anchor = state.meta.get(msg.anchor);
    if (!anchor) return;
    if (msg.error) {
      toast(msg.error, 'error');
      updateHandles();
      return;
    }

    if (msg.offset > 0) {
      removeNodes([`more:${msg.anchor}:${msg.dir}:${msg.offset}`]);
    }

    const added = addNodes(msg.nodes, anchor, msg.dir);
    addEdges(msg.edges);
    applyCollapsed();
    if (msg.dir === 'up') anchor.loadedUp = true; else anchor.loadedDown = true;
    if (!(msg.nodes || []).length && !msg.offset) {
      if (msg.dir === 'up') anchor.emptyUp = true; else anchor.emptyDown = true;
      toast(`No ${msg.dir === 'up' ? 'callers' : 'calls'} recorded for ${anchor.label}`, 'info');
    }

    runLayout({
      after: () => {
        if (!added.length) return;
        const eles = cy.getElementById(anchor.id).union(cy.collection(added.map((m) => cy.getElementById(m.id))));
        const box = eles.renderedBoundingBox();
        if (box.x1 < 0 || box.y1 < 0 || box.x2 > cy.width() || box.y2 > cy.height()) {
          cy.animate({ center: { eles } }, { duration: 260, complete: updateHandles });
        }
      },
    });
    renderPanel(selectedId());
    renderStatus();
  }

  // ---------- expand / collapse ----------
  function expand(id, dir, offset) {
    const key = id + '|' + dir;
    if (state.pending.has(key)) return;
    state.pending.add(key);
    updateHandles();
    send({ type: 'expand', id, dir, offset: offset || 0 });
  }

  function childrenOf(id, dir) {
    return [...state.meta.values()].filter((m) => m.from === id && m.dir === dir && !m.lane && m.id !== state.focus);
  }

  function collapse(id, dir) {
    const remove = new Set();
    const visit = (parent, d) => {
      for (const m of state.meta.values()) {
        if (m.from === parent && (d === null || m.dir === d) && !m.lane && m.id !== state.focus && !remove.has(m.id)) {
          remove.add(m.id);
          visit(m.id, null);
        }
      }
    };
    visit(id, dir);
    removeNodes([...remove]);
    const m = state.meta.get(id);
    if (m) {
      if (dir === 'up') m.loadedUp = false; else m.loadedDown = false;
    }

    runLayout();
    renderPanel(selectedId());
  }

  function removeNodes(ids) {
    for (const id of ids) {
      cy.getElementById(id).remove();
      state.meta.delete(id);
    }
  }

  // ---------- handles ----------
  function hideHandles() {
    $('handle-up').hidden = true;
    $('handle-down').hidden = true;
  }

  function handleState(m, dir) {
    if (!m || m.kind !== 'method') return null;
    if (state.pending.has(m.id + '|' + dir)) return 'busy';
    const loaded = dir === 'up' ? m.loadedUp : m.loadedDown;
    if (!loaded) return 'expand';
    return childrenOf(m.id, dir).length ? 'collapse' : null;
  }

  function updateHandles() {
    const id = selectedId();
    const m = id && state.meta.get(id);
    if (!m || state.animating) {
      hideHandles();
      return;
    }

    const node = cy.getElementById(id);
    const box = node.renderedBoundingBox({ includeLabels: false, includeOverlays: false, includeUnderlays: false });
    const y = (box.y1 + box.y2) / 2;
    for (const dir of ['up', 'down']) {
      const handle = $(dir === 'up' ? 'handle-up' : 'handle-down');
      const s = handleState(m, dir);
      if (!s || (dir === 'up' ? m.emptyUp && s === 'expand' : m.emptyDown && s === 'expand')) {
        handle.hidden = true;
        continue;
      }

      handle.hidden = false;
      handle.classList.toggle('busy', s === 'busy');
      handle.textContent = s === 'busy' ? '•' : s === 'collapse' ? '−' : (dir === 'up' ? '‹' : '›');
      handle.title = s === 'collapse'
        ? (dir === 'up' ? 'Hide callers' : 'Hide calls')
        : (dir === 'up' ? 'Show callers (←)' : 'Show calls (→)');
      handle.dataset.state = s;
      handle.style.left = (dir === 'up' ? box.x1 - 15 : box.x2 + 15) + 'px';
      handle.style.top = y + 'px';
    }
  }

  function onHandle(dir) {
    const id = selectedId();
    const m = id && state.meta.get(id);
    const s = handleState(m, dir);
    if (s === 'expand') expand(id, dir);
    else if (s === 'collapse') collapse(id, dir);
  }

  $('handle-up').addEventListener('click', () => onHandle('up'));
  $('handle-down').addEventListener('click', () => onHandle('down'));

  // ---------- selection, hover, navigation ----------
  const selectedId = () => {
    const sel = cy.$('node:selected');
    return sel.length ? sel[0].id() : null;
  };

  function highlight(node) {
    cy.batch(() => {
      cy.elements().removeClass('faded labeled');
      if (!node) return;
      const near = node.closedNeighborhood();
      cy.elements().not(near).addClass('faded');
      near.edges().addClass('labeled');
    });
  }

  function openNode(id) {
    const m = state.meta.get(id);
    if (!m || (m.kind !== 'method' && m.kind !== 'element')) return;
    send({ type: 'open', id, module: m.module || undefined });
    toast(m.kind === 'element' ? `Opening ${m.label}…` : `Opening ${m.owner}.${m.label}…`, 'info');
  }

  function openEdge(edge) {
    const source = state.meta.get(edge.source().id());
    const target = state.meta.get(edge.target().id());
    if (!source || source.kind !== 'method') return;
    const line = edge.data('line');
    send({ type: 'open', id: source.id, module: source.module || undefined, line: line > 0 ? line : undefined, callTarget: line > 0 && target ? target.label : undefined });
    toast(`Opening call in ${source.owner}.${source.label}…`, 'info');
  }

  cy.on('select', 'node', (e) => {
    if (e.target.hasClass('more')) return;
    highlight(e.target);
    renderPanel(e.target.id());
    updateHandles();
  });
  cy.on('unselect', 'node', () => {
    setTimeout(() => {
      if (!selectedId()) {
        highlight(state.matches.length ? null : null);
        applySearch();
        renderPanel(state.focus);
        updateHandles();
      }
    }, 0);
  });
  cy.on('tap', 'node.more', (e) => {
    const more = state.meta.get(e.target.id()).more;
    e.target.unselect();
    if (more) {
      const anchor = more.anchor;
      const key = anchor + '|' + more.dir;
      if (!state.pending.has(key)) {
        state.pending.add(key);
        e.target.data('display', 'Loading…');
        send({ type: 'expand', id: anchor, dir: more.dir, offset: more.offset });
      }
    }
  });
  cy.on('tap', 'node.category', (e) => toggleCategory(e.target.id()));
  cy.on('dbltap', 'node', (e) => openNode(e.target.id()));
  cy.on('dbltap', 'edge', (e) => openEdge(e.target));
  cy.on('mouseover', 'node', (e) => { e.target.addClass('hover'); $('cy').style.cursor = 'pointer'; });
  cy.on('mouseout', 'node', (e) => { e.target.removeClass('hover'); $('cy').style.cursor = ''; });
  cy.on('mouseover', 'edge', (e) => e.target.addClass('labeled'));
  cy.on('mouseout', 'edge', (e) => { if (!e.target.connectedNodes(':selected').length) e.target.removeClass('labeled'); });
  cy.on('tap', (e) => { if (e.target === cy) cy.$(':selected').unselect(); });
  cy.on('viewport position', () => { if (!state.animating) updateHandles(); });
  cy.on('drag', 'node', updateHandles);
  cy.on('free', 'node', () => {
    const pos = {};
    cy.nodes().forEach((n) => { pos[n.id()] = n.position(); });
    applyCurves(pos);
  });

  // ---------- details panel ----------
  const VERB_OUT = { call: 'Calls', coc: 'Wraps (CoC)', handler: 'Handles', override: 'Overrides' };
  const VERB_IN = { call: 'Called by', coc: 'Wrapped by', handler: 'Handled by', override: 'Overridden by' };

  function renderPanel(id) {
    const body = $('panel-body');
    const m = id && state.meta.get(id);
    if (!m) {
      body.innerHTML = '';
      return;
    }

    const isFocus = m.id === state.focus;
    const chips = [
      m.elementKind ? `<span class="chip">${esc(m.elementKind)}</span>` : '',
      m.module ? `<span class="chip">${esc(m.module)}</span>` : '',
      m.module ? (m.custom ? '<span class="chip custom">Custom</span>' : '<span class="chip">Microsoft</span>') : '',
    ].join('');

    const edges = cy.getElementById(id).connectedEdges().filter((e) => !e.hasClass('more'));
    const relations = edges.slice(0, 8).map((e) => {
      const outgoing = e.source().id() === id;
      const other = state.meta.get(outgoing ? e.target().id() : e.source().id());
      if (!other) return '';
      const kind = e.data('kind');
      const label = kind === 'handler' && e.data('label') ? e.data('label') : null;
      const verb = (outgoing ? VERB_OUT : VERB_IN)[kind] + (label ? ` · ${label}` : '');
      const meta = [e.data('refs') > 1 ? `${e.data('refs')} refs` : '', e.data('line') > 0 ? `line ${e.data('line')}` : ''].filter(Boolean).join(' · ');
      return `<div class="relation">${esc(verb)} <b>${esc(other.owner)}.${esc(other.label)}</b>${meta ? ` <span class="meta">· ${esc(meta)}</span>` : ''}</div>`;
    }).join('');
    const extra = edges.length > 8 ? `<div class="relation meta">+${edges.length - 8} more relationships</div>` : '';

    if (m.kind === 'category') {
      body.innerHTML = renderCategoryPanel(m);
      return;
    }

    if (state.mode === 'element') {
      body.innerHTML = renderElementPanel(m, isFocus, chips);
      return;
    }

    const up = handleState(m, 'up');
    const down = handleState(m, 'down');
    const ownerElement = elementOf(m.id);
    const counters = isFocus ? `
      <div class="section"><div class="section-title">This method</div>
        <div class="counters">
          <div class="counter"><b>${state.counters.callers ?? 0}</b><span>callers</span></div>
          <div class="counter"><b>${state.counters.calls ?? 0}</b><span>calls</span></div>
          <div class="counter"><b>${state.counters.coc ?? 0}</b><span>CoC</span></div>
          <div class="counter"><b>${state.counters.handlers ?? 0}</b><span>handlers</span></div>
          <div class="counter"><b>${(state.counters.overriddenBy ?? 0)}</b><span>overridden by</span></div>
          <div class="counter"><b>${state.counters.overrides ?? 0}</b><span>overrides</span></div>
        </div>
      </div>` : '';

    body.innerHTML = `
      <div class="rel-tag ${esc(m.rel)}"><i></i>${esc(REL_TEXT[m.rel] || m.rel)}</div>
      <h2>${esc(m.label)}</h2>
      <div class="owner">${esc(m.owner)}</div>
      <div class="chips">${chips}</div>
      <div class="section">
        <div class="actions">
          <button class="primary wide" data-action="open">Open source</button>
          ${isFocus ? '' : '<button class="wide" data-action="focus">Focus map here</button>'}
          ${up && up !== 'busy' ? `<button data-action="up">${up === 'collapse' ? 'Hide callers' : 'Show callers'}</button>` : ''}
          ${down && down !== 'busy' ? `<button data-action="down">${down === 'collapse' ? 'Hide calls' : 'Show calls'}</button>` : ''}
          ${ownerElement ? `<button class="wide" data-action="element" data-target="${esc(ownerElement)}">Element map · ${esc(ownerElement.split('/')[2])}</button>` : ''}
        </div>
      </div>
      ${relations ? `<div class="section"><div class="section-title">Relationships</div>${relations}${extra}</div>` : ''}
      ${m.note ? `<div class="note ${m.rel === 'coc' || m.rel === 'handler' ? 'derived' : ''}">${esc(m.note)}</div>` : ''}
      ${counters}
      <div class="section">
        <div class="section-title">Cross-reference path</div>
        <div class="path">${esc(m.id)}</div>
        ${isFocus ? '<div class="note">Static references recorded at the last build. Dynamic calls (callObject, SysExtension, menu items, delegates raised by name) are not shown; overrides are possible, not guaranteed, runtime targets.</div>' : ''}
      </div>`;
  }

  /** Element id (/Root/Name) that owns a method id. */
  function elementOf(id) {
    const parts = (id || '').split('/');
    return parts.length >= 5 && parts[parts.length - 2] === 'Methods' ? '/' + parts[1] + '/' + parts[2] : null;
  }

  function renderCategoryPanel(m) {
    const shown = [...state.meta.values()].filter((x) => x.from === m.id && x.kind === 'element').length;
    return `
      <div class="rel-tag ${esc(m.rel)}"><i></i>Group</div>
      <h2>${esc(m.label)}</h2>
      <div class="owner">${m.count} element${m.count === 1 ? '' : 's'} · ${shown} shown</div>
      <div class="section"><div class="actions">
        <button class="primary wide" data-action="toggle">${m.collapsed ? 'Show items' : 'Hide items'}</button>
      </div></div>
      ${m.note ? `<div class="note">${esc(m.note)}</div>` : ''}`;
  }

  function renderElementPanel(m, isFocus, chips) {
    const categories = cy.getElementById(m.id).connectedEdges()
      .map((e) => state.meta.get(e.source().id() === m.id ? e.target().id() : e.source().id()))
      .filter((x) => x && x.kind === 'category');
    const relation = isFocus ? '' : `
      <div class="section"><div class="section-title">Relationship</div>
        ${categories.map((c) => `<div class="relation">${esc(c.label)}${m.count > 1 ? ` <span class="meta">· ${m.count} references</span>` : ''}</div>`).join('')}
      </div>`;
    const groups = isFocus ? [...state.meta.values()].filter((x) => x.kind === 'category') : [];
    const counters = isFocus && groups.length ? `
      <div class="section"><div class="section-title">Related elements</div>
        <div class="counters">${groups.map((g) => `<div class="counter"><b>${g.count}</b><span>${esc(g.label)}</span></div>`).join('')}</div>
      </div>` : '';
    const methods = isFocus && state.members.length ? `
      <div class="section"><div class="section-title">Methods (${state.members.length}) · click for Method Map</div>
        <input class="member-filter" id="member-filter" placeholder="Filter methods" spellcheck="false">
        <ul class="members" id="members">${state.members.map((p) => `<li data-id="${esc(p)}">${esc(p.slice(p.lastIndexOf('/') + 1))}</li>`).join('')}</ul>
      </div>` : '';
    return `
      <div class="rel-tag ${esc(m.rel)}"><i></i>${isFocus ? 'Focus' : esc(REL_TEXT[m.rel] || m.rel)}</div>
      <h2>${esc(m.label)}</h2>
      <div class="owner">${esc(m.owner)}</div>
      <div class="chips">${chips}</div>
      <div class="section"><div class="actions">
        <button class="primary wide" data-action="open">${m.elementKind === 'Class' ? 'Open source' : 'Open designer'}</button>
        ${isFocus ? '' : '<button class="wide" data-action="focus">Element map here</button>'}
      </div></div>
      ${relation}
      ${counters}
      ${methods}
      <div class="section">
        <div class="section-title">Element</div>
        <div class="path">${esc(m.id)}</div>
        ${isFocus ? '<div class="note">Combines X++ references and metadata references (data sources, relations, extensions, menu items, security) recorded at the last build. Counts are references to the element itself, not to each of its members.</div>' : ''}
      </div>`;
  }

  $('panel-body').addEventListener('input', (e) => {
    if (e.target.id !== 'member-filter') return;
    const q = e.target.value.trim().toLowerCase();
    for (const li of $('members').children) li.hidden = q && !li.textContent.toLowerCase().includes(q);
  });

  $('panel-body').addEventListener('click', (e) => {
    const member = e.target.closest('li[data-id]');
    if (member) {
      send({ type: 'focus', id: member.dataset.id });
      return;
    }

    const button = e.target.closest('button');
    const action = button && button.dataset.action;
    const id = selectedId() || state.focus;
    if (!action || !id) return;
    if (action === 'open') openNode(id);
    else if (action === 'focus') send({ type: 'focus', id });
    else if (action === 'element') send({ type: 'focus', id: button.dataset.target });
    else if (action === 'toggle') toggleCategory(id);
    else if (action === 'up' || action === 'down') {
      const s = handleState(state.meta.get(id), action);
      if (s === 'expand') expand(id, action); else if (s === 'collapse') collapse(id, action);
      renderPanel(id);
    }
  });

  function togglePanel(force) {
    state.panelOpen = force == null ? !state.panelOpen : force;
    $('panel').classList.toggle('collapsed', !state.panelOpen);
    document.body.classList.toggle('panel-open', state.panelOpen);
    $('btn-panel').classList.toggle('active', state.panelOpen);
  }

  // ---------- status, notices, toast ----------
  function renderStatus() {
    const c = state.counters;
    if (state.mode === 'element') {
      const groups = [...state.meta.values()].filter((m) => m.kind === 'category');
      const related = groups.reduce((sum, g) => sum + g.count, 0);
      const shown = [...state.meta.values()].filter((m) => m.kind === 'element' && !m.hidden).length - 1;
      $('statusline').textContent = state.focus
        ? [`${groups.length} groups`, `${related} related elements`, `${shown} on map`, c.methods ? `${c.methods} methods` : '', state.elapsed ? `${state.elapsed} ms` : '', state.source].filter(Boolean).join('  ·  ')
        : '';
      return;
    }

    const methods = [...state.meta.values()].filter((m) => m.kind === 'method').length;
    const parts = [
      `${c.callers ?? 0} callers`, `${c.calls ?? 0} calls`,
      c.coc ? `${c.coc} CoC` : '', c.handlers ? `${c.handlers} handlers` : '',
      (c.overriddenBy || c.overrides) ? `${(c.overriddenBy || 0) + (c.overrides || 0)} overrides` : '',
      `${methods} on map`, state.elapsed ? `${state.elapsed} ms` : '', state.source,
    ].filter(Boolean);
    $('statusline').textContent = state.focus ? parts.join('  ·  ') : '';
  }

  function renderNotices(notices) {
    const box = $('notices');
    box.innerHTML = '';
    for (const n of notices || []) {
      const el = document.createElement('div');
      el.className = 'notice ' + (n.level || 'info');
      el.innerHTML = `<span>${esc(n.text)}</span><button title="Dismiss">×</button>`;
      el.querySelector('button').addEventListener('click', () => el.remove());
      box.appendChild(el);
    }
  }

  let toastTimer = 0;
  function toast(text, level) {
    const el = $('toast');
    el.textContent = text;
    el.className = 'toast ' + (level || 'info');
    el.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.hidden = true; }, level === 'error' ? 6000 : 3200);
  }

  function showError(title, text) {
    $('progress').hidden = true;
    $('state-empty').hidden = true;
    cy.elements().remove();
    state.meta.clear();
    hideHandles();
    $('panel-body').innerHTML = '';
    $('statusline').textContent = '';
    $('notices').innerHTML = '';
    $('error-title').textContent = title || 'Something went wrong';
    $('error-text').textContent = text || '';
    $('state-error').hidden = false;
  }

  // ---------- highlight search ----------
  function applySearch() {
    const q = $('search').value.trim().toLowerCase();
    cy.batch(() => {
      cy.nodes().removeClass('match');
      if (!selectedId()) cy.elements().removeClass('faded');
      state.matches = [];
      if (!q) {
        $('search-count').textContent = '';
        return;
      }

      const matches = cy.nodes().filter((n) => !n.hasClass('more') && `${n.data('label')} ${n.data('owner')}`.toLowerCase().includes(q));
      state.matches = matches.map((n) => n.id());
      matches.addClass('match');
      if (!selectedId()) {
        cy.elements().not(matches).not(matches.edgesWith(matches)).addClass('faded');
      }

      $('search-count').textContent = String(matches.length);
    });
  }

  function clearSearch() {
    $('search').value = '';
    state.matches = [];
    state.matchIndex = -1;
    $('search-count').textContent = '';
  }

  $('search').addEventListener('input', () => { state.matchIndex = -1; applySearch(); });
  $('search').addEventListener('keydown', (e) => {
    if (e.key === 'Enter' && state.matches.length) {
      state.matchIndex = (state.matchIndex + 1) % state.matches.length;
      const n = cy.getElementById(state.matches[state.matchIndex]);
      cy.$(':selected').unselect();
      n.select();
      cy.animate({ center: { eles: n } }, { duration: 220, complete: updateHandles });
    } else if (e.key === 'Escape') {
      clearSearch();
      applySearch();
      e.target.blur();
    }
  });

  // ---------- method finder ----------
  const FINDER_HINT = 'Type a class, table, form or other element name for its Element Map, or Class.method for a Method Map. Start with a dot (.methodName) to search all method names (slower).';

  function openFinder(message) {
    $('finder').hidden = false;
    $('finder-message').textContent = message || FINDER_HINT;
    const input = $('finder-input');
    input.focus();
    input.select();
  }

  function closeFinder() {
    $('finder').hidden = true;
  }

  function finderQuery() {
    const q = $('finder-input').value.trim();
    clearTimeout(state.finderTimer);
    if (q.length < 2 || (q.startsWith('.') && q.length < 4)) {
      state.searchRequest++;
      $('finder-results').innerHTML = '';
      $('finder-message').textContent = FINDER_HINT;
      return;
    }

    const slow = q.startsWith('.');
    state.finderTimer = setTimeout(() => {
      const requestId = ++state.searchRequest;
      $('finder-message').textContent = slow ? 'Searching all method names — this can take a few seconds…' : 'Searching…';
      send({ type: 'search', query: q, requestId });
    }, slow ? 650 : 140);
  }

  function renderResults(msg) {
    if (msg.requestId !== state.searchRequest) return;
    state.finderItems = msg.items || [];
    state.finderIndex = 0;
    const list = $('finder-results');
    list.innerHTML = state.finderItems.map((item, i) => `
      <li role="option" data-index="${i}" class="${i === 0 ? 'active' : ''}">
        ${item.custom ? '<i class="c" title="Custom code"></i>' : ''}
        <span class="m">${esc(item.label)}</span>
        <span class="o">${esc(item.owner)}</span>
        ${item.type === 'element' ? '<span class="tag">Element Map</span>' : ''}
        <span class="k">${item.type === 'element' ? '' : esc(item.kind)}${item.module ? (item.type === 'element' ? '' : ' · ') + esc(item.module) : ''}</span>
      </li>`).join('');
    $('finder-message').textContent = msg.error
      ? msg.error
      : (state.finderItems.length ? '' : 'No methods found. Try a shorter prefix, or .methodName to search method names.');
  }

  function moveFinder(delta) {
    if (!state.finderItems.length) return;
    state.finderIndex = (state.finderIndex + delta + state.finderItems.length) % state.finderItems.length;
    const items = $('finder-results').children;
    for (let i = 0; i < items.length; i++) items[i].classList.toggle('active', i === state.finderIndex);
    items[state.finderIndex].scrollIntoView({ block: 'nearest' });
  }

  function chooseFinder(index) {
    const item = state.finderItems[index];
    if (!item) return;
    closeFinder();
    send({ type: 'focus', id: item.id });
  }

  $('finder-input').addEventListener('input', finderQuery);
  $('finder-input').addEventListener('keydown', (e) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); moveFinder(1); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); moveFinder(-1); }
    else if (e.key === 'Enter') { e.preventDefault(); chooseFinder(state.finderIndex); }
    else if (e.key === 'Escape') { e.preventDefault(); closeFinder(); }
  });
  $('finder-results').addEventListener('click', (e) => {
    const li = e.target.closest('li');
    if (li) chooseFinder(Number(li.dataset.index));
  });
  $('finder').addEventListener('mousedown', (e) => { if (e.target === $('finder')) closeFinder(); });

  // ---------- toolbar & keyboard ----------
  function back() {
    const previous = state.history.pop();
    $('btn-back').disabled = state.history.length === 0;
    if (previous) {
      state.goingBack = true;
      send({ type: 'focus', id: previous });
    }
  }

  function toggleLayout() {
    state.layout = state.layout === 'mindmap' ? 'layered' : 'mindmap';
    $('btn-layout').classList.toggle('active', state.layout === 'layered');
    toast(state.layout === 'layered' ? 'Layered layout' : 'Mind map layout', 'info');
    runLayout({ fit: true });
  }

  $('btn-back').addEventListener('click', back);
  $('btn-find').addEventListener('click', () => openFinder());
  $('btn-empty-find').addEventListener('click', () => openFinder());
  $('btn-error-find').addEventListener('click', () => openFinder());
  $('btn-fit').addEventListener('click', () => fitAll());
  $('btn-center').addEventListener('click', centerFocus);
  $('btn-layout').addEventListener('click', toggleLayout);
  $('btn-panel').addEventListener('click', () => togglePanel());
  $('btn-retry').addEventListener('click', () => {
    if (state.lastRequested || state.focus) send({ type: 'focus', id: state.lastRequested || state.focus });
    else openFinder();
  });

  document.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) {
      e.preventDefault();
      openFinder();
      return;
    }

    if (!$('finder').hidden || e.target.tagName === 'INPUT' || e.ctrlKey || e.metaKey) return;
    const id = selectedId();
    switch (e.key) {
      case 'f': case 'F': fitAll(); break;
      case 'c': case 'C': centerFocus(); break;
      case 'l': case 'L': if (state.focus) toggleLayout(); break;
      case 'd': case 'D': togglePanel(); break;
      case '/': e.preventDefault(); $('search').focus(); break;
      case 'Escape': cy.$(':selected').unselect(); break;
      case 'Enter': if (id) openNode(id); break;
      case 'Backspace': back(); break;
      case 'ArrowLeft':
        if (e.altKey) back();
        else if (id) onHandle('up');
        break;
      case 'ArrowRight': if (id) onHandle('down'); break;
      default: return;
    }
  });

  window.addEventListener('resize', () => setTimeout(updateHandles, 0));

  // ---------- development test hook (only sent by DEBUG builds of Xora) ----------
  function report(text) {
    const methods = [...state.meta.values()].filter((m) => m.kind === 'method' || m.kind === 'element').length;
    send({ type: 'log', text: `test: ${text} | nodes=${methods} other=${state.meta.size - methods} edges=${cy.edges().length} zoom=${cy.zoom().toFixed(2)} selected=${selectedId() || '-'}` });
  }

  function runTest(msg) {
    const started = performance.now();
    const id = msg.id && msg.id !== '-' ? msg.id : state.focus;
    switch (msg.action) {
      case 'select': cy.$(':selected').unselect(); cy.getElementById(id).select(); report('select ' + id); break;
      case 'expand': {
        const dir = msg.arg || 'up';
        const before = state.meta.size;
        expand(id, dir);
        const wait = setInterval(() => {
          if (!state.pending.has(id + '|' + dir)) {
            clearInterval(wait);
            setTimeout(() => report(`expand ${dir} ${id}: +${state.meta.size - before} in ${Math.round(performance.now() - started)} ms`), 350);
          }
        }, 20);
        break;
      }
      case 'collapse': collapse(id, msg.arg || 'up'); report('collapse ' + (msg.arg || 'up') + ' ' + id); break;
      case 'more': {
        const more = [...state.meta.values()].find((m) => m.kind === 'more' && m.more && m.more.anchor === id);
        if (more) { cy.getElementById(more.id).emit('tap'); report('more requested for ' + id); } else report('no more node for ' + id);
        break;
      }
      case 'search': $('search').value = msg.arg || id; applySearch(); report('search ' + $('search').value + ' matches=' + state.matches.length); break;
      case 'layout': toggleLayout(); setTimeout(() => report('layout ' + state.layout), 600); break;
      case 'fit': fitAll(0); report('fit'); break;
      case 'finder': openFinder(); $('finder-input').value = msg.arg || ''; finderQuery(); report('finder ' + (msg.arg || '')); break;
      case 'theme': applyTheme({ dark: msg.arg !== 'light', background: msg.arg === 'light' ? '#f5f5f5' : '#1f1f1f' }); report('theme ' + msg.arg); break;
      case 'state': report('state'); break;
      case 'toggle': toggleCategory(id); report('toggle ' + id + ' collapsed=' + (state.meta.get(id) || {}).collapsed); break;
      case 'open': openNode(id); report('open ' + id); break;
      case 'openEdge': {
        const edge = cy.getElementById(id).connectedEdges().filter((e) => e.source().id() === id && e.data('line') > 0)[0];
        if (edge) { openEdge(edge); report('openEdge ' + edge.id()); } else report('no outgoing edge with a line for ' + id);
        break;
      }
      default: report('unknown action ' + msg.action);
    }
  }

  // ---------- start ----------
  restyle();
  togglePanel(true);
  renderPanel(null);
  if (host) {
    host.addEventListener('message', (e) => handleMessage(e.data));
  }

  send({ type: 'ready' });
})();
