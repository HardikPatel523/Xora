/* Xora — Impact, Flow, Relations and History views. Local only: no network access, no external resources. */
(() => {
  'use strict';

  const host = window.chrome && window.chrome.webview;
  const send = (message) => { if (host) host.postMessage(message); };
  const $ = (id) => document.getElementById(id);
  window.addEventListener('error', (e) => send({ type: 'log', text: 'JS error: ' + e.message + ' @' + e.lineno }));

  const FONT = '"Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif';
  const MONO = '"Cascadia Mono", "Cascadia Code", Consolas, monospace';
  const REL_TEXT = {
    focus: 'Focus', caller: 'Caller', callee: 'Call', coc: 'CoC wrapper', handler: 'Event handler',
    overriddenBy: 'Overridden by', overrides: 'Overrides', more: 'More',
  };
  const LANE_ORDER = { overrides: 0, coc: 1, handler: 2, overriddenBy: 3 };
  const COLUMN_GAP = 104;
  const ROW_GAP = 12;

  // Structure Map card metrics; must match .card* rules in app.css.
  const CARD = { w: 480, wOpen: 760, border: 2, head: 34, owner: 22, line: 16, codePad: 11, foot: 22, colGap: 80, rowGap: 8 };
  // Element kinds with X++ code (ElementKindInfo.HasCode); only these get a Structure Map button.
  const CODE_KINDS = new Set(['Class', 'Table', 'Form', 'View', 'Map', 'DataEntityView', 'Query']);
  const XPP_KEYWORDS = new Set(('abstract as asc avg break breakpoint by case catch changecompany class client container continue count ' +
    'crosscompany default delegate delete_from desc display div do edit else event exists extends false final finally firstfast firstonly ' +
    'flush for forceliterals forcenestedloop forceplaceholders forceselectorder forupdate from group if implements in index insert_recordset ' +
    'interface internal is join like maxof minof mod new next nofetch notexists null optimisticlock order outer pessimisticlock private ' +
    'protected public readonly repeatableread retry return reverse select server static sum super switch this throw true try ttsabort ' +
    'ttsbegin ttscommit update_recordset using validtimestate var void where while anytype boolean date int int64 real str guid ' +
    'utcdatetime').split(' '));

  const state = {
    focus: null,
    focusPath: null,
    lastView: null,
    structureSeq: 0,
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
    hist: null,
    impact: null,
    diffView: (() => { try { return localStorage.getItem('xora.diffView') === 'whole' ? 'whole' : 'changes'; } catch (e) { return 'changes'; } })(),
    diffLayout: (() => { try { return localStorage.getItem('xora.diffLayout') === 'inline' ? 'inline' : 'split'; } catch (e) { return 'split'; } })(),
    relations: [],
    relSearchRequest: -1,
    relSuggest: [],
    relSuggestIndex: 0,
    relDetailRequest: 0,
    relDetail: null,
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
      // Structure Map: the canvas node is only a hit area; the HTML card (#cards) draws it.
      {
        selector: 'node.card',
        style: { 'background-opacity': 0, 'border-width': 0, label: '', 'underlay-opacity': 0, 'background-image': 'none', 'transition-duration': 0 },
      },
      { selector: 'node.card:selected, node.card.match, node.card.hover', style: { 'border-width': 0, 'underlay-opacity': 0 } },
      // Relations lines: coloured by kind (call = teal, CoC/extension = amber, handler = violet, inheritance = override),
      // labelled with what the link is; links through in-between elements are lighter.
      {
        selector: 'edge.rel',
        style: {
          'line-color': tint(c.callee, 0.65), 'target-arrow-color': tint(c.callee, 0.85), width: 1.6, 'arrow-scale': 0.75,
          label: 'data(label)', 'font-size': 10.5, color: c.text, 'text-rotation': 'none', 'text-wrap': 'wrap', 'text-max-width': 150,
          // The label ("uses ×29") is clickable too, not only the thin line: it opens the line's references in the panel.
          'text-events': 'yes',
        },
      },
      { selector: 'edge.rel.coc', style: { 'line-color': tint(c.coc, 0.8), 'target-arrow-color': c.coc, 'line-style': 'solid' } },
      { selector: 'edge.rel.handler', style: { 'line-color': tint(c.handler, 0.8), 'target-arrow-color': c.handler } },
      { selector: 'edge.rel.override', style: { 'line-color': tint(c.override, 0.8), 'target-arrow-color': c.override } },
      { selector: 'edge.rel.via', style: { width: 1.2, opacity: 0.75, 'line-style': 'dashed', 'line-dash-pattern': [5, 4] } },
      { selector: 'edge.rel:selected', style: { width: 2.6, 'line-color': c.accent, 'target-arrow-color': c.accent, opacity: 1 } },
      { selector: 'edge.rel.hover', style: { width: 2.4, color: c.accent, opacity: 1 } },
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

    return depCardSize(m);
  }

  // Dependencies cards (methods and elements) follow the Flow card style: access/kind chip and name on the first line,
  // the class (or module) on the second. Must match .card.dep rules in app.css.
  const DEP = { head: 30, sub: 18, border: 2, minW: 170, maxW: 400 };

  function depChipText(m) {
    if (m.kind === 'element') return (m.owner || m.elementKind || '').toLowerCase();
    return m.access ? m.access : (m.access === '' ? 'public' : '');
  }

  function depSubText(m) {
    return m.kind === 'element' ? (m.module || '') : [m.owner, m.module].filter(Boolean).join(' · ');
  }

  function depBadgeText(m) {
    if (m.rel === 'inBetween') return `connects ${m.count}`;
    if (m.kind === 'element') return m.count > 1 ? `${m.count} refs` : '';
    return ({ coc: 'CoC', handler: 'handler', overrides: 'base', overriddenBy: 'override' })[m.rel] || '';
  }

  function depCardSize(m) {
    const chip = depChipText(m);
    const chipW = chip ? measure(chip, `600 9.5px ${FONT}`) + 18 : 0;
    const badge = depBadgeText(m);
    const badgeW = badge ? measure(badge, `10px ${FONT}`) + 18 : 0;
    // 36px slack: padding plus room so the image export (canvas text metrics) never has to cut the name.
    const line1 = 36 + chipW + measure(m.label, `600 12px ${MONO}`) + badgeW + (m.custom ? 14 : 0);
    const line2 = 24 + measure(depSubText(m), `10.5px ${FONT}`);
    return { w: Math.round(Math.max(DEP.minW, Math.min(DEP.maxW, Math.max(line1, line2)))), h: DEP.border + DEP.head + DEP.sub };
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
        access: n.access,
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
      m.card = m.kind === 'method' || m.kind === 'element';
      Object.assign(m, nodeSize(m));
      state.meta.set(m.id, m);
      const classes = [m.rel, m.kind, m.card ? 'card' : '', m.custom && !m.card ? 'custom' : '', m.collapsed ? 'collapsed' : ''].filter(Boolean).join(' ');
      const display = m.kind === 'more' ? m.label : m.kind === 'category' ? categoryText(m) : '';
      const start = anchor ? cy.getElementById(anchor.id).position() : { x: 0, y: 0 };
      cy.add({ group: 'nodes', data: { id: m.id, display, w: m.w, h: m.h, label: m.label, owner: m.owner, rel: m.rel }, classes, position: { x: start.x, y: start.y } });
      if (m.card) renderCard(m);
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
      if (state.mode === 'relations') {
        // Relations: labelled lines (kind · count); in-between links are lighter.
        classes.push('rel', 'labeled');
        if (s.rel === 'inBetween' || t.rel === 'inBetween') classes.push('via');
        cy.add({ group: 'edges', data: { id: e.id, source: e.source, target: e.target, kind: e.kind, conf: e.conf, label: e.label || '', refs: e.refs, line: 0 }, classes: classes.join(' ') });
        continue;
      }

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

  let activeLayout = null;

  function runLayout(options) {
    const { animate = true, fit = false, after } = options || {};
    // A layout started while another one is animating would be queued behind it and its positions lost.
    if (activeLayout) {
      const previous = activeLayout;
      activeLayout = null;
      previous.stop();
    }

    cy.nodes().stop(true);
    hideHandles();
    state.animating = true;
    const done = () => {
      state.animating = false;
      syncCards();
      updateHandles();
      if (after) after();
    };

    // Relations always uses the layered (dagre) layout: dependents to the left of what they depend on, room for labels.
    const relations = state.mode === 'relations';
    if (relations || (state.layout === 'layered' && state.mode !== 'structure')) {
      const layout = cy.elements(':visible').layout({
        name: 'dagre', rankDir: 'LR', nodeSep: relations ? 34 : 14, rankSep: relations ? 170 : 96, edgeSep: 8, ranker: 'network-simplex',
        animate, animationDuration: 260, fit, padding: relations ? 90 : 64,
      });
      layout.one('layoutstop', () => {
        const pos = {};
        cy.nodes().forEach((n) => { pos[n.id()] = n.position(); });
        applyCurves(pos);
        done();
      });
      activeLayout = layout;
      layout.run();
      return;
    }

    const pos = state.mode === 'structure' ? computeTree() : computeMindMap();
    applyCurves(pos);
    const layout = cy.layout({
      name: 'preset', positions: (n) => pos[n.id()] || n.position(), animate, animationDuration: 280,
      animationEasing: 'ease-out-cubic', fit, padding: 64,
    });
    layout.one('layoutstop', done);
    activeLayout = layout;
    layout.run();
  }

  function fitAll(duration) {
    const eles = cy.elements();
    if (!eles.length) return;
    if (state.mode === 'relations') {
      fitRelations();
      return;
    }

    // Fit into the part of the canvas that is not under the toolbar, the details panel or the status line.
    const area = visibleArea();
    const box = eles.boundingBox();
    const zoom = Math.max(cy.minZoom(), Math.min(1.15, (area.x2 - area.x1) / (box.w + 48), (area.y2 - area.y1) / (box.h + 48)));
    const pan = { x: (area.x1 + area.x2) / 2 - (box.x1 + box.w / 2) * zoom, y: (area.y1 + area.y2) / 2 - (box.y1 + box.h / 2) * zoom };
    cy.animate({ zoom, pan }, {
      duration: duration == null ? 260 : duration,
      complete: () => { syncCards(); updateHandles(); },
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

  /** Relations: fit the whole graph into the area not covered by the component bar and the details panel (zoom ≤ 1). */
  function fitRelations() {
    const bb = cy.elements().boundingBox();
    if (!bb.w || !bb.h) return;
    const top = 112; // toolbar + component bar
    const width = cy.width() - (state.panelOpen ? 336 : 0) - 48;
    const height = cy.height() - top - 48;
    const zoom = Math.max(0.15, Math.min(1, width / bb.w, height / bb.h));
    cy.zoom(zoom);
    cy.pan({ x: 24 + (width - bb.w * zoom) / 2 - bb.x1 * zoom, y: top + (height - bb.h * zoom) / 2 - bb.y1 * zoom });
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
      case 'structure': loadStructure(msg); break;
      case 'structureCalls': applyStructureCalls(msg); break;
      case 'status': showError(msg.title, msg.text); break;
      case 'toast': toast(msg.text, msg.level); break;
      case 'showFinder': openFinder(msg.text); break;
      case 'searchResult': if (msg.requestId === state.relSearchRequest) applyRelSearch(msg); else renderResults(msg); break;
      case 'relationDetail': applyRelationDetail(msg); break;
      case 'history': loadHistory(msg); break;
      case 'historyDiff': renderHistoryDiff(msg); break;
      case 'commitDetail': renderCommitDetail(msg); break;
      case 'impact': loadImpact(msg); break;
      case 'perfOpen':
        if (msg.preset === 'unused') { // Find Unused Code: only that option, findings view
          $('perf-opt-rules').checked = false;
          $('perf-opt-unused').checked = true;
        }
        if (msg.preset === 'trace') {
          state.perf.view = 'trace';
          if (window.XoraTrace && window.XoraTrace.hasTrace()) state.perf.hot = 'exec';
        }

        enterPerf(msg.preset === 'unused' ? 'findings' : msg.preset === 'trace' ? 'trace' : undefined);
        break;
      case 'perfContext': state.perf.ctx = msg; $('perf-model').dataset.filled = ''; renderPerf(); break;
      case 'perfProgress': applyPerfProgress(msg); break;
      case 'perfResult': applyPerfResult(msg); break;
      case 'perfObserved': applyPerfObserved(msg); break;
      case 'traceProgress': {
        const was = state.perf.importing;
        state.perf.importing = msg.fraction < 1;
        if (was !== state.perf.importing && state.mode === 'perf' && state.perf.view === 'trace') renderTrace();
        break;
      }
      case 'traceResult': applyTraceResult(msg); break;
      case 'traceIndex':
      case 'traceChildren':
      case 'traceDetail':
      case 'traceCode':
      case 'traceSearch':
      case 'traceLocate':
      case 'traceRevealed':
      case 'traceClosed':
        if (window.XoraTrace && window.XoraTrace.onMessage(msg)) {
          if (msg.type === 'traceClosed') { state.perf.trace = null; state.perf.hot = 'xpp'; }
          if (state.mode === 'perf' && state.perf.view === 'trace') renderTrace();
        }

        break;
      case 'modelOpen': enterModels(); break;
      case 'modelInit': applyModelInit(msg); break;
      case 'modelGraph': loadModelGraph(msg); break;
      case 'test': runTest(msg); break;
      default: break;
    }
  }

  function applyTheme(msg) {
    document.documentElement.dataset.theme = msg.dark ? 'dark' : 'light';
    if (msg.background) document.documentElement.style.setProperty('--bg', msg.background);
    restyle();
    if (mg) mg.style(mgStyle());
  }

  function showLoading(text) {
    $('progress').hidden = false;
    $('state-error').hidden = true;
    if (text) {
      state.lastRequested = null;
      $('crumb-title').textContent = text;
    }
  }

  /** Records the view being left in the Back history and resets the canvas for a new map. */
  function beginMap(path, view) {
    closeFinder();
    $('progress').hidden = true;
    $('state-empty').hidden = true;
    $('state-error').hidden = true;
    const previousView = state.mode === 'structure' ? 'structure' : null;
    // Relations is not a single address, so it is not recorded in Back history (leaving it to another view is).
    if (state.focusPath && state.mode !== 'relations' && (state.focusPath !== path || previousView !== view) && !state.goingBack) {
      state.history.push({ id: state.focusPath, view: previousView });
    }

    state.goingBack = false;
    $('btn-back').disabled = state.history.length === 0;
    state.focusPath = path;
    state.lastRequested = path;
    state.lastView = view;
    state.pending.clear();
    state.meta.clear();
    cy.elements().remove();
    clearCards();
    clearSearch();
  }

  function setMode(mode) {
    state.mode = mode;
    document.body.classList.toggle('mode-structure', mode === 'structure');
    document.body.classList.toggle('mode-relations', mode === 'relations');
    document.body.classList.toggle('mode-history', mode === 'history');
    document.body.classList.toggle('mode-impact', mode === 'impact');
    document.body.classList.toggle('mode-method', mode === 'method');
    document.body.classList.toggle('mode-element', mode === 'element');
    document.body.classList.toggle('mode-perf', mode === 'perf');
    document.body.classList.toggle('mode-models', mode === 'models');
    $('tab-hist').classList.toggle('active', mode === 'history');
    $('tab-impact').classList.toggle('active', mode === 'impact');
    $('tab-perf').classList.toggle('active', mode === 'perf');
    $('tab-models').classList.toggle('active', mode === 'models');
    if (mode === 'perf' || mode === 'models') hideHandles();
    if (mode === 'impact') hideHandles();
    $('tab-flow').classList.toggle('active', mode === 'structure');
    $('tab-rel').classList.toggle('active', mode === 'relations');
    $('relbar').hidden = mode !== 'relations';
    $('btn-layout').disabled = mode === 'structure' || mode === 'relations';
    // Impact and History hide the canvas; coming back from them, the graph must re-measure it before fitting or panning.
    cy.resize();
  }

  function loadGraph(msg) {
    const relations = msg.mode === 'relations';
    beginMap(relations ? 'relations' : msg.focus, relations ? 'relations' : null);
    state.focus = msg.focus;
    state.counters = msg.counters || {};
    state.source = msg.source || '';
    state.elapsed = msg.elapsedMs || 0;

    setMode(msg.mode || 'method');
    state.members = msg.members || [];
    addNodes(msg.nodes, null);
    addEdges(msg.edges);
    applyCollapsed();
    const focusMeta = state.meta.get(msg.focus);
    if (relations) {
      state.relations = (msg.nodes || []).filter((n) => n.category === 'component').map((n) => n.id);
      renderRelationChips();
    }

    $('crumb-title').textContent = relations ? `${state.relations.length} component${state.relations.length === 1 ? '' : 's'}`
      : !focusMeta ? msg.focus
        : state.mode === 'element' ? `${focusMeta.label} · ${focusMeta.owner}` : `${focusMeta.owner}.${focusMeta.label}`;

    runLayout({ animate: false });
    if (relations) fitRelations(); else fitNearFocus();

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

  // ---------- history ----------
  // Commits (local Git) that changed the element, filtered by part (method, field, field group, control, …); the
  // selected commit shows that part before/after side by side. Every commit lists its changed parts, so filtering by
  // part needs no round-trip; only diffs and commit details are requested.
  const HIST_SOURCE = 'Source'; // pseudo part: the element's whole X++ code
  const HIST_CATEGORY = {
    Declaration: 'Declaration', Methods: 'Methods', Properties: 'Properties', Fields: 'Fields', FieldGroups: 'Field groups',
    Indexes: 'Indexes', Relations: 'Relations', DeleteActions: 'Delete actions', Mappings: 'Mappings', DataSources: 'Data sources',
    Controls: 'Controls', Design: 'Design',
  };

  /** Opens History for what is being looked at: a method preselects that method, otherwise the whole element. */
  function enterHistory() {
    if (state.mode === 'history') return;
    let id = null;
    if (state.mode === 'impact') {
      const s = state.impact;
      const picked = s.selected && s.byId.get(s.selected);
      id = picked && picked.kind === 'method' ? picked.id : s.target.includes('/Methods/') ? s.target : s.element;
    } else if (state.mode === 'structure') {
      const m = state.meta.get(selectedId()) || state.meta.get(state.focus);
      id = m && m.path;
    } else if (state.mode === 'relations') {
      id = selectedId() || state.relations[0];
    } else {
      const m = state.meta.get(selectedId());
      id = (m && (m.kind === 'method' || m.kind === 'element') ? m.id : null) || state.focus;
    }

    if (!id) {
      openFinder('Search for a class, table or form to see its history.');
      return;
    }

    const element = elementOf(id) || id;
    send({ type: 'history', id: element, part: id !== element ? id : undefined });
  }

  function loadHistory(msg) {
    closeFinder();
    $('progress').hidden = true;
    $('state-empty').hidden = true;
    $('state-error').hidden = true;
    state.hist = {
      element: msg.element, title: msg.title, kind: msg.kind, file: msg.file, versioned: !!msg.versioned,
      parts: msg.parts || [], commits: msg.commits || [], part: msg.part || null, hash: null, filter: '',
      byKey: new Map((msg.parts || []).map((p) => [p.key, p])),
    };
    if (state.hist.part && !state.hist.byKey.has(state.hist.part)) state.hist.part = null;
    $('hist-filter').value = '';
    setMode('history');
    $('btn-back').disabled = !state.focusPath && state.history.length === 0;
    $('crumb-title').textContent = `${msg.title} · ${(msg.kind || '').toLowerCase()} history`;
    renderNotices(msg.notices);
    $('statusline').textContent = msg.versioned
      ? [`${state.hist.commits.length} commits${msg.truncated ? ' (latest)' : ''}`, `${state.hist.parts.length} parts`, msg.file, msg.elapsedMs ? `${msg.elapsedMs} ms` : '', 'local Git (read-only)'].filter(Boolean).join('  ·  ')
      : 'No local Git history';
    renderHistParts();
    renderHistCommits();
    const first = histCommits()[0];
    if (first) selectHistCommit(first.hash);
    else {
      $('hist-commit').innerHTML = '';
      $('hist-body').innerHTML = `<div class="empty">${esc(msg.versioned ? 'No commits changed this part.' : ((msg.notices || [])[0] || {}).text || 'No history.')}</div>`;
    }
  }

  const histCommits = () => {
    const h = state.hist;
    return !h ? [] : h.part ? h.commits.filter((c) => c.changes.some((x) => x.key === h.part)) : h.commits;
  };

  function renderHistParts() {
    const h = state.hist;
    const q = h.filter.toLowerCase();
    const groups = new Map();
    for (const p of h.parts) {
      if (q && !p.name.toLowerCase().includes(q)) continue;
      if (!groups.has(p.category)) groups.set(p.category, []);
      groups.get(p.category).push(p);
    }

    let html = `<li class="part all${h.part ? '' : ' active'}" data-key=""><span class="nm">Whole element</span><span class="ct">${h.commits.length}</span></li>`;
    for (const [category, parts] of groups) {
      html += `<li class="cat">${esc(HIST_CATEGORY[category] || category)} · ${parts.length}</li>`;
      html += parts.map((p) => `<li class="part${p.key === h.part ? ' active' : ''}${p.exists ? '' : ' gone'}${p.changes > 1 ? ' hot' : ''}" data-key="${esc(p.key)}" title="${esc(p.key)}${p.exists ? '' : ' (removed)'}">
        <span class="nm">${esc(p.name)}</span><span class="ct">${p.changes || ''}</span></li>`).join('');
    }

    $('hist-parts').innerHTML = html;
  }

  function renderHistCommits() {
    const h = state.hist;
    const list = histCommits();
    const part = h.part && h.byKey.get(h.part);
    $('hist-commits-head').innerHTML = part
      ? `<span class="hist-title">${list.length} commit${list.length === 1 ? '' : 's'} changed</span><b>${esc(part.name)}</b>`
      : `<span class="hist-title">${list.length} commit${list.length === 1 ? '' : 's'}</span><b>${esc(h.title)}</b>`;
    $('hist-commits').innerHTML = list.map((c) => {
      const change = h.part && c.changes.find((x) => x.key === h.part);
      const badge = change ? `<span class="kind ${change.kind}">${change.kind}</span>`
        : `<span class="kind parts">${c.changes.length} part${c.changes.length === 1 ? '' : 's'}</span>`;
      return `<li class="commit${c.hash === h.hash ? ' active' : ''}${c.hash === 'WORKING' ? ' working' : ''}" data-hash="${esc(c.hash)}">
        <span class="sub" title="${esc(c.subject)}">${esc(c.subject)}</span>
        <span class="who">${esc(c.author)} · ${esc(c.date)}</span>${badge}</li>`;
    }).join('') || '<li class="cat">No commits</li>';
  }

  function selectHistPart(key) {
    const h = state.hist;
    h.part = key || null;
    renderHistParts();
    renderHistCommits();
    const list = histCommits();
    const keep = list.find((c) => c.hash === h.hash);
    if (keep || list[0]) selectHistCommit((keep || list[0]).hash);
    else {
      $('hist-commit').innerHTML = '';
      $('hist-body').innerHTML = '<div class="empty">No loaded commit changed this part.</div>';
    }
  }

  function selectHistCommit(hash) {
    const h = state.hist;
    const commit = h.commits.find((c) => c.hash === hash);
    if (!commit) return;
    h.hash = hash;
    for (const li of $('hist-commits').children) li.classList.toggle('active', li.dataset.hash === hash);
    const active = $('hist-commits').querySelector('li.active');
    if (active) active.scrollIntoView({ block: 'nearest' });
    const working = hash === 'WORKING';
    $('hist-commit').innerHTML = `
      <div class="line1"><span class="subject">${esc(commit.subject)}</span></div>
      <div class="meta">${esc(commit.author)}${commit.email ? ` &lt;${esc(commit.email)}&gt;` : ''} · ${esc(commit.date)}${working ? '' : ` · <span class="hash">${esc(hash.slice(0, 10))}</span>`}</div>
      ${working ? '' : `<div class="actions">
        <button data-hist="copy" title="Copy the full commit hash">Copy hash</button>
        <button data-hist="details" title="Commit message and all files changed in this commit">Commit details</button>
        <button data-hist="open" title="Open this commit in Azure DevOps (in your browser)">Open in Azure DevOps</button>
      </div>`}`;
    $('hist-body').innerHTML = '<div id="hist-detail"></div><div id="hist-content"></div>';
    h.diff = null;
    if (h.part) {
      $('hist-content').innerHTML = '<div id="hist-diff"><div class="empty">Loading the change…</div></div>';
      send({ type: 'historyDiff', id: h.element, part: h.part, hash });
    } else {
      // Whole element: the parts this commit changed, then the element's whole X++ code with the commit's changes.
      const hasCode = h.parts.some((p) => p.code);
      const changed = commit.changes.map((x) => ({ x, p: h.byKey.get(x.key) })).filter((v) => v.p);
      $('hist-content').innerHTML = `<h4>Changed in this commit · click to see the change</h4>
        <ul class="changed">${changed.map(({ x, p }) => `<li data-key="${esc(p.key)}"><span class="kind ${x.kind}">${x.kind}</span>${esc(p.name)} <span class="c">${esc(HIST_CATEGORY[p.category] || p.category)}</span></li>`).join('') || '<li class="c">No tracked part changed (formatting or metadata outside the parts).</li>'}</ul>
        ${hasCode ? '<div id="hist-diff"><div class="empty">Loading the X++ code…</div></div>' : ''}`;
      if (hasCode) send({ type: 'historyDiff', id: h.element, part: HIST_SOURCE, hash });
      if (!working) requestCommitDetail();
    }
  }

  function requestCommitDetail() {
    const h = state.hist;
    if (!h || !h.hash || h.hash === 'WORKING') return;
    $('hist-detail').innerHTML = '<div class="empty">Loading the commit…</div>';
    send({ type: 'commitDetail', id: h.element, hash: h.hash });
  }

  function renderHistoryDiff(msg) {
    const h = state.hist;
    if (!h || msg.part !== (h.part || HIST_SOURCE) || msg.hash !== h.hash || !$('hist-diff')) return;
    if (msg.error) {
      $('hist-diff').innerHTML = `<div class="empty">${esc(msg.error)}</div>`;
      return;
    }

    h.diff = msg;
    h.change = -1;
    renderDiff();
  }

  /** Folds runs of unchanged lines, keeping `context` lines around each change. */
  function foldRows(rows, context) {
    const keep = rows.map(() => false);
    rows.forEach((r, i) => {
      if (r.t === 'eq') return;
      for (let k = Math.max(0, i - context); k <= Math.min(rows.length - 1, i + context); k++) keep[k] = true;
    });
    const out = [];
    for (let i = 0; i < rows.length;) {
      if (keep[i]) { out.push(rows[i++]); continue; }
      let j = i;
      while (j < rows.length && !keep[j]) j++;
      out.push({ t: 'skip', n: j - i });
      i = j;
    }

    return out;
  }

  /** Draws the stored diff with the chosen view (changes only / whole code) and layout (side by side / inline). */
  function renderDiff() {
    const h = state.hist;
    const msg = h && h.diff;
    if (!msg || !$('hist-diff')) return;
    const whole = state.diffView === 'whole';
    const inline = state.diffLayout === 'inline';
    const all = msg.rows || [];
    const rows = whole ? all : foldRows(all, 3);
    const added = all.filter((r) => r.t === 'add' || r.t === 'mod').length;
    const removed = all.filter((r) => r.t === 'del' || r.t === 'mod').length;
    const fmt = (text) => (text == null ? '' : msg.code ? (highlightXpp(text) || ' ') : esc(text));
    // A change block starts where a changed row follows an unchanged one; it is an anchor for next/previous change.
    let block = 0;
    const startsBlock = (r, i) => r.t !== 'eq' && r.t !== 'skip' && (i === 0 || rows[i - 1].t === 'eq' || rows[i - 1].t === 'skip');
    const line = (cls, ln, rn, sign, text, mark) => `<tr class="${cls}"${mark}><td class="no">${ln || ''}</td><td class="no">${rn || ''}</td><td class="sign">${sign}</td><td class="code">${fmt(text)}</td></tr>`;
    const body = rows.map((r, i) => {
      if (r.t === 'skip') return `<tr class="skip"><td colspan="${inline ? 4 : 5}">⋯ ${r.n} unchanged line${r.n === 1 ? '' : 's'}</td></tr>`;
      const mark = startsBlock(r, i) ? ` data-change="${block++}"` : '';
      if (!inline) {
        return `<tr class="${r.t}"${mark}><td class="no">${r.ln || ''}</td><td class="code l">${fmt(r.l)}</td><td class="sep"></td><td class="no">${r.rn || ''}</td><td class="code r">${fmt(r.r)}</td></tr>`;
      }

      if (r.t === 'eq') return line('eq', r.ln, r.rn, '', r.r, '');
      if (r.t === 'del') return line('del', r.ln, '', '−', r.l, mark);
      if (r.t === 'add') return line('add', '', r.rn, '+', r.r, mark);
      return line('del', r.ln, '', '−', r.l, mark) + line('add', '', r.rn, '+', r.r, '');
    }).join('');
    const changes = block;
    const unchanged = msg.part === HIST_SOURCE
      ? 'The X++ code did not change in this commit (the change is in properties, fields or other parts).'
      : 'This part did not change in this commit.';
    const note = { unchanged, absent: 'This part does not exist at this commit.', present: 'Oldest loaded commit: earlier history is not loaded, so this shows the part as it was then.' }[msg.kind];
    const seg = (option, value, label, title) => `<button data-opt="${option}" data-value="${value}" class="${state[option] === value ? 'on' : ''}" title="${title}">${label}</button>`;
    const cols = inline ? '<col class="no"><col class="no"><col class="sign"><col>' : '<col class="no"><col><col style="width:1px"><col class="no"><col>';
    const showTable = rows.length && !(msg.kind === 'unchanged' && !whole);
    $('hist-diff').innerHTML = `
      <div class="diff-head">
        <span class="kind ${esc(msg.kind)}">${esc(msg.kind)}</span><b>${esc(msg.name || '')}</b>
        <span class="stat"><i class="plus">+${added}</i> <i class="minus">−${removed}</i></span>
        <span class="grow"></span>
        <span class="seg">${seg('diffView', 'changes', 'Changes only', 'Only the changed lines, with 3 lines around them (W)')}${seg('diffView', 'whole', 'Whole code', 'All of the code, with the changes highlighted in place (W)')}</span>
        <span class="seg">${seg('diffLayout', 'split', 'Side by side', 'Before on the left, after on the right (I)')}${seg('diffLayout', 'inline', 'Inline', 'One column: removed lines (−) above added lines (+) (I)')}</span>
        ${changes ? `<span class="seg nav"><button data-nav="-1" title="Previous change (Shift+N)">↑</button><button data-nav="1" title="Next change (N)">↓</button><span class="pos">${changes} change${changes === 1 ? '' : 's'}</span></span>` : ''}
      </div>
      ${note ? `<div class="empty">${esc(note)}</div>` : ''}
      ${showTable ? `<table class="diff${inline ? ' inline' : ''}"><colgroup>${cols}</colgroup><tbody>${body}</tbody></table>` : ''}`;
    if (whole && changes) jumpChange(1, true);
  }

  /** Scrolls to the next (1) or previous (-1) change block of the diff. */
  function jumpChange(delta, first) {
    const h = state.hist;
    const marks = [...document.querySelectorAll('#hist-diff tr[data-change]')];
    if (!h || !marks.length) return;
    h.change = first ? 0 : (h.change + delta + marks.length) % marks.length;
    marks.forEach((m, i) => m.classList.toggle('current', i === h.change));
    marks[h.change].scrollIntoView({ block: 'center', behavior: first ? 'auto' : 'smooth' });
    const pos = document.querySelector('#hist-diff .pos');
    if (pos) pos.textContent = `${h.change + 1} of ${marks.length}`;
  }

  function setDiffOption(option, value) {
    state[option] = value;
    try { localStorage.setItem('xora.' + option, value); } catch (e) { /* storage unavailable: the choice lasts for this session */ }
    renderDiff();
  }

  function renderCommitDetail(msg) {
    const h = state.hist;
    if (!h || msg.hash !== h.hash || !$('hist-detail')) return;
    if (msg.error) {
      $('hist-detail').innerHTML = `<div class="empty">${esc(msg.error)}</div>`;
      return;
    }

    const files = msg.files || [];
    $('hist-detail').innerHTML = `${msg.message ? `<div class="msg">${esc(msg.message)}</div>` : ''}
      ${files.length ? `<h4>${files.length} file${files.length === 1 ? '' : 's'} in this commit</h4><ul class="files">${files.map((f) => `<li><b>${esc(f.status)}</b>${esc(f.path)}</li>`).join('')}</ul>` : ''}`;
  }

  $('hist-parts').addEventListener('click', (e) => {
    const li = e.target.closest('li.part');
    if (li) selectHistPart(li.dataset.key);
  });
  $('hist-commits').addEventListener('click', (e) => {
    const li = e.target.closest('li.commit');
    if (li) selectHistCommit(li.dataset.hash);
  });
  $('hist-filter').addEventListener('input', () => {
    state.hist.filter = $('hist-filter').value.trim();
    renderHistParts();
  });
  $('hist-body').addEventListener('click', (e) => {
    const li = e.target.closest('.changed li[data-key]');
    if (li) selectHistPart(li.dataset.key);
    const option = e.target.closest('button[data-opt]');
    if (option) setDiffOption(option.dataset.opt, option.dataset.value);
    const nav = e.target.closest('button[data-nav]');
    if (nav) jumpChange(Number(nav.dataset.nav));
  });
  $('hist-commit').addEventListener('click', (e) => {
    const button = e.target.closest('button[data-hist]');
    const h = state.hist;
    if (!button || !h || !h.hash) return;
    if (button.dataset.hist === 'copy') copyText(h.hash, 'Copied the commit hash');
    else if (button.dataset.hist === 'details') requestCommitDetail();
    else if (button.dataset.hist === 'open') send({ type: 'openCommit', id: h.element, hash: h.hash });
  });

  /** ↑/↓ in History move through the commits. */
  function moveHistCommit(delta) {
    const list = histCommits();
    const index = list.findIndex((c) => c.hash === state.hist.hash);
    const next = list[Math.max(0, Math.min(list.length - 1, index + delta))];
    if (next && next.hash !== state.hist.hash) selectHistCommit(next.hash);
  }

  // ---------- impact ----------
  // Everything a change to a method, element, field, enum value or other part (field group, index, control, data source, …)
  // can affect, followed upward to
  // the entry points a tester can run. Every item names the item it was reached from, so "why" is answered on the page.
  const ENTRY_ORDER = ['menuItem', 'form', 'entity', 'service', 'batch', 'report', 'workflow', 'test'];
  const ENTRY_TEXT = {
    menuItem: 'Menu items', form: 'Forms', entity: 'Data entities', service: 'Services', batch: 'Batch & SysOperation',
    report: 'Reports', workflow: 'Workflows', test: 'Tests',
  };
  const ENTRY_BADGE = {
    menuItem: 'menu item', form: 'form', entity: 'entity', service: 'service', batch: 'batch', report: 'report', workflow: 'workflow', test: 'test',
  };
  const KIND_BADGE = { method: 'method', field: 'field', enumValue: 'enum value', element: 'element', part: 'part' };
  /** How an item relates to the one it was reached from, read from the item's side ("called by X"). */
  const STEP_TEXT = {
    calls: 'called by', uses: 'used by', attribute: 'attribute on', 'field type': 'type of field', extends: 'extended by',
    implements: 'implemented by', declares: 'declared in', 'data source': 'data source of', 'menu item': 'on menu item',
    'service operation': 'service', 'wrapped by': 'wrapped method', triggers: 'runs on', handles: 'handled by',
    contains: 'in', starts: 'started by', class: 'in class', test: 'tested by', dispatch: 'called through', overrides: 'overridden by',
  };
  /** The same relation read from the item towards the one it was reached from ("calls X"). */
  const ROW_TEXT = {
    calls: 'calls', uses: 'uses', attribute: 'has attribute', 'field type': 'typed by', extends: 'extends', implements: 'implements',
    declares: 'declares', 'data source': 'uses', 'menu item': 'points to', 'service operation': 'exposes', 'wrapped by': 'wrapped by',
    triggers: 'triggers handler', handles: 'handles', contains: 'contains', starts: 'starts', class: 'contains', test: 'tests',
    dispatch: 'may dispatch to', overrides: 'overrides',
  };
  const TARGET_CATEGORY = {
    Methods: 'Methods', Fields: 'Fields', FieldGroups: 'Field groups', Indexes: 'Indexes', Relations: 'Relations', DeleteActions: 'Delete actions',
    Mappings: 'Mappings', DataSources: 'Data sources', Controls: 'Controls', EnumValues: 'Enum values', StateMachines: 'State machines',
  };

  /** Groups open by default when small; the user's choice (key / -key) wins. */
  const impactExpanded = (key, count, limit) => (state.impact.open.has(key) ? true : state.impact.open.has('-' + key) ? false : count <= limit);

  const impactName = (x) => (!x ? '' : x.kind === 'element' ? x.label : `${x.owner}.${x.label}`);

  /** Opens Impact for what is being looked at: the selected method or element, otherwise the focus. */
  function enterImpact(id) {
    if (!id) {
      if (state.mode === 'impact') return;
      if (state.mode === 'history') id = state.hist && (state.hist.part && state.hist.part.includes('/Methods/') ? state.hist.part : state.hist.element);
      else if (state.mode === 'structure') {
        const m = state.meta.get(selectedId()) || state.meta.get(state.focus);
        id = m && m.path;
      } else {
        const m = state.meta.get(selectedId());
        id = (m && (m.kind === 'method' || m.kind === 'element') && !m.id.startsWith('/Xora/') ? m.id : null) || state.focus;
      }
    }

    if (!id) {
      openFinder('Search for a method, table, EDT or other element to see what a change to it can affect.');
      return;
    }

    send({ type: 'impact', id });
  }

  function loadImpact(msg) {
    closeFinder();
    $('progress').hidden = true;
    $('state-empty').hidden = true;
    $('state-error').hidden = true;
    const items = msg.items || [];
    const previous = state.impact;
    state.impact = {
      msg, items, target: msg.target, element: msg.element || elementOf(msg.target) || msg.target,
      byId: new Map(items.map((i) => [i.id, i])),
      targets: msg.targets || [],
      filter: '',
      customOnly: !!(previous && previous.customOnly),
      selected: null,
      open: new Set(),
    };
    $('imp-filter').value = '';
    // Impact is a view with its own address (the target): record the view being left for Back, like a map.
    if (!msg.error) {
      if (state.focusPath && state.mode !== 'relations' && !state.goingBack &&
        (state.focusPath !== msg.target || state.mode !== 'impact')) {
        state.history.push({ id: state.focusPath, view: state.mode === 'structure' ? 'structure' : null });
      }

      state.goingBack = false;
      state.focusPath = msg.target;
      state.lastRequested = msg.target;
      state.lastView = null;
    }

    setMode('impact');
    $('btn-back').disabled = state.history.length === 0;
    $('crumb-title').textContent = msg.error ? 'Impact' : `${msg.targetKind === 'element' ? msg.label : `${msg.owner}.${msg.label}`} · impact`;
    renderNotices(msg.notices);
    const entries = items.filter((i) => i.entry).length;
    $('statusline').textContent = msg.error ? '' : [`${items.length} affected`, `${entries} entry point${entries === 1 ? '' : 's'}`, msg.depth ? `${msg.depth} level${msg.depth === 1 ? '' : 's'}` : '',
      msg.elapsedMs ? `${msg.elapsedMs} ms` : '', msg.source, 'static references (read-only)'].filter(Boolean).join('  ·  ');
    renderImpactTargets();
    renderImpact();
  }

  function renderImpactTargets() {
    const s = state.impact;
    const q = s.filter.toLowerCase();
    const elementLabel = (s.element || '').split('/').pop();
    let html = `<li class="part all${s.target === s.element ? ' active' : ''}" data-id="${esc(s.element)}" title="${esc(s.element)}"><span class="nm">Whole element · ${esc(elementLabel)}</span></li>`;
    const groups = new Map();
    for (const t of s.targets) {
      if (q && !t.name.toLowerCase().includes(q)) continue;
      if (!groups.has(t.category)) groups.set(t.category, []);
      groups.get(t.category).push(t);
    }

    for (const [category, list] of groups) {
      html += `<li class="cat">${esc(TARGET_CATEGORY[category] || category)} · ${list.length}</li>`;
      html += list.map((t) => `<li class="part${t.id === s.target ? ' active' : ''}" data-id="${esc(t.id)}" title="${esc(t.id)}"><span class="nm">${esc(t.name)}</span></li>`).join('');
    }

    if (!s.targets.length) {
      html += '<li class="cat">Methods, fields and enum values appear here when the element\'s source file is found.</li>';
    }

    $('imp-targets').innerHTML = html;
    const active = $('imp-targets').querySelector('li.active');
    if (active) active.scrollIntoView({ block: 'nearest' });
  }

  /** Items shown with the current filter (custom only). */
  const impactVisible = () => {
    const s = state.impact;
    return s.customOnly ? s.items.filter((i) => i.custom) : s.items;
  };

  function renderImpact() {
    const s = state.impact;
    const msg = s.msg;
    const kind = msg.partType || KIND_BADGE[msg.targetKind] || 'element';
    if (msg.error) {
      $('imp-head').innerHTML = '';
      $('imp-body').innerHTML = `<div class="empty">${esc(msg.error)}</div>`;
      return;
    }

    const visible = impactVisible();
    // Entry points reached only through a base-class or interface call are possible, not certain: listed apart.
    const entries = visible.filter((i) => i.entry && !i.possible);
    const possibleEntries = visible.filter((i) => i.entry && i.possible);
    const custom = s.items.filter((i) => i.custom).length;
    const allPossible = s.items.filter((i) => i.entry && i.possible).length;
    $('imp-head').innerHTML = `
      <div class="line1"><span class="k">${esc(kind)}</span><span class="title">${esc(msg.targetKind === 'element' ? msg.label : `${msg.owner}.${msg.label}`)}</span>
        ${msg.targetKind === 'element' ? `<span class="hist-title">${esc(msg.owner)}</span>` : ''}</div>
      <div class="imp-sum">
        <span class="stat"><b>${s.items.length}${msg.truncated ? '+' : ''}</b>affected</span>
        <span class="stat entry"><b>${s.items.filter((i) => i.entry && !i.possible).length}</b>entry points${allPossible ? ` <span class="poss" title="Reached only through a call to a base-class or interface method">+${allPossible} possible</span>` : ''}</span>
        <span class="stat custom"><b>${custom}</b>in custom models</span>
        <span class="stat"><b>${msg.depth || 0}${msg.depthLimited ? '+' : ''}</b>${msg.depth === 1 && !msg.depthLimited ? 'level' : 'levels'}</span>
      </div>
      <div class="imp-tools">
        <button data-imp="custom" class="${s.customOnly ? 'on' : ''}" title="Show only items in custom models (U)">Custom only</button>
        <button data-imp="copy" title="Copy the entry points and affected items as a list (for a test plan or pull request)">Copy as list</button>
        <span class="grow"></span>
        <button data-imp="flow" title="Open the Flow of the target (S)">Show flow</button>
      </div>`;

    if (!msg.found) {
      $('imp-body').innerHTML = `<div class="empty">${esc(((msg.notices || [])[0] || {}).text || 'Not found in the cross-reference database.')}</div>`;
      return;
    }

    if (!visible.length) {
      const hidden = msg.hiddenTests ? ` ${msg.hiddenTests} test${msg.hiddenTests === 1 ? '' : 's'} in test models reference it but are hidden (Tools › Options › Xora › Exclude test models).` : '';
      $('imp-body').innerHTML = `<div class="empty">${s.items.length ? 'Nothing in custom models is affected.'
        : hidden ? 'Nothing outside test models references this.' + esc(hidden) : 'Nothing references this in the cross-reference database.'}</div>${impactFoot()}`;
      return;
    }

    let html = `<h4>Entry points to retest · ${entries.length}</h4>`;
    if (!entries.length) html += '<div class="empty">No entry point was reached (see the affected items below).</div>';
    for (const key of ENTRY_ORDER) {
      const list = entries.filter((i) => i.entry === key);
      if (!list.length) continue;
      const open = impactExpanded('e:' + key, list.length, 12);
      html += `<h4 class="toggle" data-group="e:${key}" data-open="${open ? 1 : 0}"><span class="chev">${open ? '▾' : '▸'}</span>${esc(ENTRY_TEXT[key])} · ${list.length}</h4>`;
      if (open) html += `<ul class="imp-list">${list.map((i) => impactRow(i, 'e')).join('')}</ul>`;
    }

    if (possibleEntries.length) {
      const open = impactExpanded('e:possible', possibleEntries.length, 0);
      html += `<h4 class="toggle" data-group="e:possible" data-open="${open ? 1 : 0}"><span class="chev">${open ? '▾' : '▸'}</span>Possible entry points · ${possibleEntries.length}
        <span class="d">— reached only through a call to a base-class or interface method; affected if that call runs on this class at runtime</span></h4>`;
      if (open) html += `<ul class="imp-list">${possibleEntries.map((i) => impactRow(i, 'e')).join('')}</ul>`;
    }

    const levels = new Map();
    for (const i of visible) {
      if (!levels.has(i.depth)) levels.set(i.depth, []);
      levels.get(i.depth).push(i);
    }

    html += `<h4>All affected · ${visible.length} by level</h4>`;
    for (const [depth, list] of [...levels].sort((a, b) => a[0] - b[0])) {
      const key = 'l:' + depth;
      const expanded = impactExpanded(key, list.length, 40);
      html += `<h4 class="toggle" data-group="${key}" data-open="${expanded ? 1 : 0}"><span class="chev">${expanded ? '▾' : '▸'}</span>Level ${depth} · ${list.length}
        <span class="d">${depth === 1 ? '— use the target directly' : ''}</span></h4>`;
      if (expanded) html += `<ul class="imp-list">${list.map((i) => impactRow(i, 'l')).join('')}</ul>`;
    }

    $('imp-body').innerHTML = html + impactFoot();
  }

  const impactFoot = () => `<div class="imp-foot">Static analysis of the cross-reference database at the last build: what <i>can</i> be affected, not what will change at runtime.
    Dynamic calls (reflection, SysExtension, SysOperation services started by their controller, framework callbacks) are not visible.
    Chain of Command and event-handler links are derived from attributes. Security, labels and configuration keys are left out.</div>`;

  /** One item row; an item listed twice (entry point and level) expands only where it was selected (sec e / l). */
  function impactRow(i, sec) {
    const s = state.impact;
    const via = i.via === s.target ? { kind: s.msg.targetKind, label: s.msg.label, owner: s.msg.owner } : s.byId.get(i.via);
    const badge = i.entry ? `<span class="ek entry${i.entry === 'test' ? ' test' : ''}">${esc(ENTRY_BADGE[i.entry])}</span>` : `<span class="ek">${esc(KIND_BADGE[i.kind] || i.kind)}</span>`;
    const name = i.kind === 'element' ? `${esc(i.label)} <span class="o">${esc(i.owner)}</span>` : `<span class="o">${esc(i.owner)}.</span>${esc(i.label)}`;
    const sub = [
      `${esc(ROW_TEXT[i.rel] || i.rel)} ${esc(impactName(via))}`,
      i.detail ? esc(i.detail) : '',
      i.entryNote ? esc(i.entryNote) : '',
    ].filter(Boolean).join(' · ');
    const meta = [
      i.possible ? '<span class="poss" title="Reached only through a call to a base-class or interface method: affected if that call runs on this class at runtime">possible</span>'
        : i.conf === 'derived' ? '<span class="derived" title="Derived from attributes (Chain of Command, event handler, framework), not a recorded call">derived</span>' : '',
      i.more ? `<span title="Dependents not listed (limit per item)">+${i.more} not listed</span>` : '',
      i.module ? `<span class="${i.custom ? 'custom' : ''}">${esc(i.module)}</span>` : '',
    ].filter(Boolean).join('');
    const active = s.selected === i.id && s.selectedSec === sec;
    const why = active ? impactWhy(i) : '';
    return `<li class="row${active ? ' active' : ''}" data-id="${esc(i.id)}" data-sec="${sec}">${badge}<span class="nm">${name}</span><span class="meta">${meta}</span><span class="sub">${sub}</span>${why}</li>`;
  }

  /** The chain from the target to the item, with the actions for it. */
  function impactWhy(i) {
    const s = state.impact;
    const chain = [];
    for (let x = i, guard = 0; x && guard < 40; x = s.byId.get(x.via), guard++) chain.unshift(x);
    const target = { id: s.target, kind: s.msg.targetKind, label: s.msg.label, owner: s.msg.owner };
    const steps = [`<li class="target"><span class="step">change to</span><a data-go="${esc(target.id)}">${esc(impactName(target))}</a></li>`]
      .concat(chain.map((x) => `<li><span class="step">${esc(STEP_TEXT[x.rel] || x.rel)}</span><a data-go="${esc(x.id)}" title="${esc(x.id)}">${esc(impactName(x))}</a>${x.line ? `<span>line ${x.line}</span>` : ''}</li>`));
    const canFlow = i.kind === 'method' || (i.kind === 'element' && CODE_KINDS.has(i.elementKind));
    return `<div class="imp-why">
      <ol>${steps.join('')}</ol>
      ${i.note ? `<div class="note derived">${esc(i.note)}</div>` : ''}
      <div class="buttons">
        <button data-act="open" title="Open the source (Enter)">Open</button>
        ${canFlow ? '<button data-act="flow" title="Open its Flow: its code and the methods it calls">Show flow</button>' : ''}
        <button data-act="impact" title="Analyse what a change to this item can affect">Analyse impact of this</button>
        <button data-act="copy" title="Copy the path">Copy path</button>
      </div></div>`;
  }

  /**
   * Show flow for an item: the chain from it down to the target, as one Flow with every step expanded. The chain is the
   * run of methods from the item (or the first method below it, e.g. a form's init) towards the target; each step says
   * how the next method is reached (calls, dispatch, wrapped by, triggers). Without a chain the item's own Flow opens.
   */
  function showImpactFlow(i) {
    const s = state.impact;
    const target = { id: s.target, kind: s.msg.targetKind };
    const chain = [];
    for (let x = i, guard = 0; x && guard < 60; guard++) {
      chain.push(x);
      if (x.via === s.target) {
        chain.push(target);
        break;
      }

      x = s.byId.get(x.via);
    }

    const start = chain.findIndex((x) => x.kind === 'method');
    const ids = [];
    const links = [];
    for (let k = start; k >= 0 && k < chain.length && chain[k].kind === 'method' && ids.length < 40; k++) {
      if (ids.length) links.push(chain[k - 1].rel || 'calls');
      ids.push(chain[k].id);
    }

    if (ids.length >= 2) send({ type: 'flowPath', ids, links });
    else send({ type: 'focus', id: i.kind === 'method' ? i.id : '/' + i.id.split('/').slice(1, 3).join('/'), view: 'structure' });
  }

  function selectImpactItem(id, toggle, sec) {
    const s = state.impact;
    const item = id && s.byId.get(id);
    sec = sec || (item && item.entry ? 'e' : 'l');
    const same = s.selected === id && s.selectedSec === sec;
    s.selected = toggle && same ? null : id;
    s.selectedSec = sec;
    if (s.selected && item) {
      // A selected item is always visible: open its group.
      const group = sec === 'e' ? 'e:' + item.entry : 'l:' + item.depth;
      s.open.delete('-' + group);
      s.open.add(group);
    }
    renderImpact();
    const row = $('imp-body').querySelector('li.row.active');
    if (row) row.scrollIntoView({ block: 'nearest' });
  }

  /** Opens an item's source: a method at the line where it uses the item it was reached from. */
  function openImpactItem(id) {
    const s = state.impact;
    const i = s.byId.get(id);
    if (!i) {
      send({ type: 'open', id: id.includes('/Methods/') ? id : '/' + id.split('/').slice(1, 3).join('/') });
      return;
    }

    if (i.kind === 'method') {
      const via = s.byId.get(i.via) || { kind: s.msg.targetKind, label: s.msg.label };
      const callTarget = /^[A-Za-z0-9_]+$/.test(via.label || '') ? via.label : undefined;
      send({ type: 'open', id: i.id, module: i.module || undefined, line: i.line > 0 ? i.line : undefined, callTarget });
    } else {
      send({ type: 'open', id: '/' + i.id.split('/').slice(1, 3).join('/'), module: i.module || undefined });
    }
  }

  function moveImpact(delta) {
    const rows = [...$('imp-body').querySelectorAll('li.row')];
    if (!rows.length) return;
    const index = rows.findIndex((r) => r.classList.contains('active'));
    const next = rows[Math.max(0, Math.min(rows.length - 1, index < 0 ? 0 : index + delta))];
    if (next) selectImpactItem(next.dataset.id, false, next.dataset.sec);
  }

  /** Plain-text list for a test plan or pull request. */
  function copyImpact() {
    const s = state.impact;
    const msg = s.msg;
    const visible = impactVisible();
    const lines = [`Impact of ${msg.targetKind === 'element' ? `${msg.label} (${msg.owner})` : `${msg.owner}.${msg.label} (${msg.partType || KIND_BADGE[msg.targetKind]})`}`,
      `${visible.length}${msg.truncated ? '+' : ''} affected${s.customOnly ? ' in custom models' : ''}, ${visible.filter((i) => i.entry).length} entry points. Static references from the cross-reference database; dynamic calls are not included.`, ''];
    lines.push('Entry points to retest');
    for (const key of ENTRY_ORDER) {
      const list = visible.filter((i) => i.entry === key && !i.possible);
      if (!list.length) continue;
      lines.push(`${ENTRY_TEXT[key]} (${list.length})`);
      for (const i of list) lines.push(`- ${impactName(i)}${i.entryNote ? ` (${i.entryNote})` : ''}${i.module ? ` [${i.module}]` : ''}`);
    }

    const possible = visible.filter((i) => i.entry && i.possible);
    if (possible.length) {
      lines.push('', `Possible entry points, through a base-class or interface call (${possible.length})`);
      for (const i of possible) lines.push(`- ${impactName(i)} (${ENTRY_BADGE[i.entry]})${i.module ? ` [${i.module}]` : ''}`);
    }

    lines.push('', 'Affected code');
    for (const i of visible.filter((x) => !x.entry && x.kind === 'method')) {
      lines.push(`- L${i.depth} ${impactName(i)}${i.module ? ` [${i.module}]` : ''}`);
    }

    copyText(lines.join('\r\n'), `Copied ${visible.length} affected items`);
  }

  /** Opens the Flow of the target: a method opens its element with the method expanded; other targets open their element. */
  function leaveImpact() {
    const s = state.impact;
    send({ type: 'focus', id: s.target.includes('/Methods/') ? s.target : s.element, view: 'structure' });
  }

  $('imp-targets').addEventListener('click', (e) => {
    const li = e.target.closest('li.part');
    if (li && li.dataset.id && li.dataset.id !== state.impact.target) enterImpact(li.dataset.id);
  });
  $('imp-filter').addEventListener('input', () => {
    state.impact.filter = $('imp-filter').value.trim();
    renderImpactTargets();
  });
  $('imp-head').addEventListener('click', (e) => {
    const button = e.target.closest('button[data-imp]');
    if (!button) return;
    if (button.dataset.imp === 'custom') {
      state.impact.customOnly = !state.impact.customOnly;
      renderImpact();
    } else if (button.dataset.imp === 'copy') copyImpact();
    else if (button.dataset.imp === 'flow') leaveImpact('structure');
  });
  $('imp-body').addEventListener('click', (e) => {
    const s = state.impact;
    const group = e.target.closest('h4.toggle');
    if (group) {
      const key = group.dataset.group;
      s.open.delete(key);
      s.open.delete('-' + key);
      s.open.add(group.dataset.open === '1' ? '-' + key : key);
      renderImpact();
      return;
    }

    const go = e.target.closest('a[data-go]');
    if (go) {
      openImpactItem(go.dataset.go);
      return;
    }

    const act = e.target.closest('button[data-act]');
    if (act && s.selected) {
      const i = s.byId.get(s.selected);
      if (act.dataset.act === 'open') openImpactItem(s.selected);
      else if (act.dataset.act === 'flow') showImpactFlow(i);
      else if (act.dataset.act === 'impact') enterImpact(i.id);
      else if (act.dataset.act === 'copy') copyText(i.id, 'Copied the path');
      return;
    }

    if (e.target.closest('.imp-why')) return;
    const row = e.target.closest('li.row');
    if (row) selectImpactItem(row.dataset.id, true, row.dataset.sec);
  });
  $('imp-body').addEventListener('dblclick', (e) => {
    const row = e.target.closest('li.row');
    if (row && !e.target.closest('.imp-why')) openImpactItem(row.dataset.id);
  });

  // ---------- relations ----------
  // The components are element ids (/Tables/CustTable). The map shows direct links between them and in-between elements
  // that connect two or more of them; a line's references load on demand into the panel.
  const REL_SEARCH_BASE = 1000000; // request ids for the component search, apart from the finder's

  function enterRelations() {
    if (state.mode === 'relations') return;
    if (state.mode === 'history') state.relations = [...new Set([state.hist.element, ...state.relations])].slice(0, 20);
    if (state.mode === 'impact') state.relations = [...new Set([state.impact.element, ...state.relations])].slice(0, 20);
    if (!state.relations.length) {
      const seed = state.mode === 'structure' ? (state.meta.get(state.focus) || {}).path : state.focus;
      const element = seed && (elementOf(seed) || seed);
      if (element) state.relations = [element];
    }

    requestRelations(true);
  }

  /** Asks VS for the relations of the current components; with none, shows an empty Relations view. */
  function requestRelations(switching) {
    renderRelationChips();
    if (!state.relations.length) {
      beginMap('relations', 'relations');
      setMode('relations');
      state.focus = null;
      state.counters = {};
      $('crumb-title').textContent = 'Add components';
      renderNotices([]);
      renderStatus();
      $('panel-body').innerHTML = `<div class="rel-tag focus"><i></i>Relations</div><h2>How do they relate?</h2>
        <div class="note">Add two or more classes, tables, forms, data entities or other elements above. Xora shows the direct links between them and the elements that connect two or more of them, from the cross-reference database.</div>`;
      $('rel-input').focus();
      return;
    }

    if (switching && state.mode !== 'relations') setMode('relations');
    send({ type: 'relations', ids: state.relations.slice(0, 20) });
  }

  function addRelation(id) {
    const element = elementOf(id) || id;
    if (!element || state.relations.some((x) => x.toLowerCase() === element.toLowerCase())) {
      toast('Already in the components', 'info');
      return;
    }

    if (state.relations.length >= 20) {
      toast('Up to 20 components', 'warning');
      return;
    }

    state.relations.push(element);
    requestRelations(true);
  }

  function removeRelation(id) {
    state.relations = state.relations.filter((x) => x.toLowerCase() !== id.toLowerCase());
    requestRelations(true);
  }

  function renderRelationChips() {
    $('rel-chips').innerHTML = state.relations.map((id) => {
      const parts = id.split('/');
      const kind = ({ Classes: 'class', Tables: 'table', Forms: 'form', Views: 'view', Maps: 'map', DataEntityViews: 'data entity', Queries: 'query', Edts: 'EDT', Enums: 'enum' })[parts[1]] || parts[1];
      return `<span class="rel-chip" data-id="${esc(id)}"><span class="k">${esc(kind)}</span>${esc(parts[2] || id)}<button title="Remove" data-remove="${esc(id)}">×</button></span>`;
    }).join('');
    $('rel-count').textContent = state.relations.length ? `${state.relations.length}/20` : '';
  }

  $('rel-chips').addEventListener('click', (e) => {
    const remove = e.target.closest('[data-remove]');
    if (remove) removeRelation(remove.dataset.remove);
  });
  $('rel-clear').addEventListener('click', () => {
    state.relations = [];
    requestRelations(true);
  });

  // Component search: same search as the finder; methods count as their element.
  let relSearchTimer = 0;
  $('rel-input').addEventListener('input', () => {
    clearTimeout(relSearchTimer);
    const q = $('rel-input').value.trim();
    if (q.length < 2) {
      $('rel-suggest').hidden = true;
      return;
    }

    relSearchTimer = setTimeout(() => {
      state.relSearchRequest = REL_SEARCH_BASE + (++state.searchRequest);
      send({ type: 'search', query: q, requestId: state.relSearchRequest });
    }, 140);
  });

  $('rel-input').addEventListener('keydown', (e) => {
    const items = state.relSuggest;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      if (!items.length) return;
      state.relSuggestIndex = (state.relSuggestIndex + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length;
      renderRelSuggest();
    } else if (e.key === 'Enter') {
      e.preventDefault();
      if (items[state.relSuggestIndex]) chooseRelSuggest(state.relSuggestIndex);
    } else if (e.key === 'Escape') {
      $('rel-suggest').hidden = true;
    }
  });

  $('rel-suggest').addEventListener('mousedown', (e) => {
    const li = e.target.closest('li[data-index]');
    if (li) {
      e.preventDefault();
      chooseRelSuggest(Number(li.dataset.index));
    }
  });
  $('rel-input').addEventListener('blur', () => setTimeout(() => { $('rel-suggest').hidden = true; }, 150));

  function applyRelSearch(msg) {
    const seen = new Set();
    state.relSuggest = (msg.items || []).map((item) => {
      const id = item.type === 'element' ? item.id : elementOf(item.id);
      if (!id || seen.has(id.toLowerCase())) return null;
      seen.add(id.toLowerCase());
      const parts = id.split('/');
      return { id, label: parts[2], owner: item.type === 'element' ? item.owner : parts[1], module: item.module, custom: item.custom };
    }).filter(Boolean).slice(0, 12);
    state.relSuggestIndex = 0;
    renderRelSuggest();
  }

  function renderRelSuggest() {
    const list = $('rel-suggest');
    list.innerHTML = state.relSuggest.length
      ? state.relSuggest.map((s, i) => `<li data-index="${i}" class="${i === state.relSuggestIndex ? 'active' : ''}">${s.custom ? '<i class="c"></i>' : ''}<span class="m">${esc(s.label)}</span><span class="o">${esc(s.owner)}</span><span class="k">${esc(s.module || '')}</span></li>`).join('')
      : '<li class="empty">No elements found</li>';
    list.hidden = false;
  }

  function chooseRelSuggest(index) {
    const item = state.relSuggest[index];
    if (!item) return;
    $('rel-input').value = '';
    $('rel-suggest').hidden = true;
    addRelation(item.id);
  }

  /** Short, readable form of a referencing or referenced path for the line details. */
  function shortPath(path) {
    if (path.startsWith('/')) {
      const parts = path.split('/').filter(Boolean);
      const method = parts.indexOf('Methods');
      if (method > 0) return [parts[1], ...parts.slice(2, method).filter((_, i) => i % 2 === 1)].join(' › ') + '.' + parts[method + 1];
      return parts.slice(1).join(' › ');
    }

    const parts = path.replace(/\?.*$/, '').split('/');
    return parts.slice(1).filter((p, i) => i === 0 || !/^(Form|Table|FormDataSource|FormDesign|FormDataSourceRoot|FormDataSourceField|TableRelation|AxTable)/.test(p) || i === parts.length - 2).join(' › ');
  }

  function showRelationDetail(edge) {
    const requestId = ++state.relDetailRequest;
    state.relDetail = { requestId, edgeId: edge.id(), items: null, error: null };
    send({ type: 'relationDetail', id: edge.source().id(), target: edge.target().id(), requestId });
    renderRelationEdgePanel(edge);
  }

  function applyRelationDetail(msg) {
    if (!state.relDetail || msg.requestId !== state.relDetail.requestId) return;
    state.relDetail.items = msg.items || [];
    state.relDetail.error = msg.error;
    const edge = cy.getElementById(state.relDetail.edgeId);
    if (edge.length) renderRelationEdgePanel(edge);
  }

  function renderRelationEdgePanel(edge) {
    const s = state.meta.get(edge.source().id());
    const t = state.meta.get(edge.target().id());
    const detail = state.relDetail && state.relDetail.edgeId === edge.id() ? state.relDetail : null;
    let list = '<div class="note">Loading the references…</div>';
    if (detail && detail.error) list = `<div class="note">${esc(detail.error)}</div>`;
    else if (detail && detail.items) {
      list = detail.items.length
        ? `<ul class="rel-refs">${detail.items.map((r, i) => {
          const openable = r.source.startsWith('/') && r.source.includes('/Methods/') && r.line > 0;
          return `<li data-ref="${i}" class="${openable ? 'open' : ''}" title="${esc(r.source)} → ${esc(r.target)}">
            <span class="src">${esc(shortPath(r.source))}</span>${r.line > 0 ? `<span class="ln">line ${r.line}</span>` : ''}
            <span class="arrow">→ ${esc(shortPath(r.target))}</span><span class="kind">${esc(r.kind)}${r.refs > 1 ? ' ×' + r.refs : ''}</span></li>`;
        }).join('')}</ul>${detail.items.length >= 200 ? '<div class="note">Showing the first 200.</div>' : ''}`
        : '<div class="note">No individual references are recorded for this link (for example an extension found by its name, or a relationship inferred from attributes).</div>';
    }

    $('panel-body').innerHTML = `
      <div class="rel-tag ${esc(edge.data('kind') === 'call' ? 'callee' : edge.data('kind'))}"><i></i>Link</div>
      <h2 class="rel-link">${esc(s ? s.label : edge.source().id())} <span>→</span> ${esc(t ? t.label : edge.target().id())}</h2>
      <div class="owner">${esc(edge.data('label') || '')}</div>
      <div class="section"><div class="section-title">References${detail && detail.items ? ` (${detail.items.length})` : ''} · click a code reference to open it</div>${list}</div>
      <div class="note">Static references recorded at the last build, from ${esc(s ? s.label : '')} (and its members) to ${esc(t ? t.label : '')}. Dynamic references are not shown.</div>`;
  }

  $('panel-body').addEventListener('click', (e) => {
    const li = e.target.closest('li[data-ref]');
    if (!li || !state.relDetail || !state.relDetail.items) return;
    const r = state.relDetail.items[Number(li.dataset.ref)];
    if (!r || !(r.source.startsWith('/') && r.source.includes('/Methods/'))) return;
    const target = r.target.split('/').filter(Boolean).pop();
    send({ type: 'open', id: r.source, line: r.line > 0 ? r.line : undefined, callTarget: /^[\w. ]+$/.test(target || '') ? target : undefined });
    toast(`Opening ${shortPath(r.source)}${r.line > 0 ? ' at line ' + r.line : ''}…`, 'info');
  });

  function renderRelationsPanel(m) {
    const component = m.rel === 'focus';
    const chips = [
      m.elementKind ? `<span class="chip">${esc(m.owner || m.elementKind)}</span>` : '',
      m.module ? `<span class="chip">${esc(m.module)}</span>` : '',
      m.module ? (m.custom ? '<span class="chip custom">Custom</span>' : '<span class="chip">Microsoft</span>') : '',
    ].join('');
    const links = cy.getElementById(m.id).connectedEdges().map((e) => {
      const outgoing = e.source().id() === m.id;
      const other = state.meta.get(outgoing ? e.target().id() : e.source().id());
      return other ? `<div class="relation rel-edge" data-edge="${esc(e.id())}">${outgoing ? '' : `<b>${esc(other.label)}</b> `}${esc(e.data('label'))}${outgoing ? ` <b>${esc(other.label)}</b>` : ` <b>${esc(m.label)}</b>`}</div>` : '';
    }).join('');
    return `
      <div class="rel-tag ${component ? 'focus' : 'handler'}"><i></i>${component ? 'Component' : 'In-between'}</div>
      <h2>${esc(m.label)}</h2>
      <div class="owner">${esc(m.owner)}</div>
      <div class="chips">${chips}</div>
      <div class="section"><div class="actions">
        <button class="primary wide" data-action="open">${m.elementKind === 'Class' ? 'Open source' : 'Open designer'}</button>
        ${component ? `<button class="wide" data-action="relremove">Remove from components</button>` : `<button class="wide" data-action="reladd">Add to components</button>`}
        <button data-action="focus">Impact</button>
        ${CODE_KINDS.has(m.elementKind) ? `<button data-action="structure" data-target="${esc(m.id)}">Flow</button>` : ''}
      </div></div>
      ${links ? `<div class="section"><div class="section-title">Links · click for references</div>${links}</div>` : ''}
      ${m.note ? `<div class="note">${esc(m.note)}</div>` : ''}
      <div class="note">Direct links between the components, plus elements that connect two or more of them (one step), from X++ and metadata references recorded at the last build. Generic framework classes and data types are not used as connectors.</div>`;
  }

  $('panel-body').addEventListener('click', (e) => {
    const row = e.target.closest('.rel-edge[data-edge]');
    if (!row) return;
    const edge = cy.getElementById(row.dataset.edge);
    if (!edge.length) return;
    cy.$(':selected').unselect();
    edge.select();
    showRelationDetail(edge);
  });

  cy.on('tap', 'edge.rel', (e) => showRelationDetail(e.target));

  // ---------- structure map ----------
  // Cards are instances ("s12"), not paths: the same method can appear under several callers.
  function loadStructure(msg) {
    beginMap(msg.selected || msg.focus, 'structure');
    setMode('structure');
    state.counters = msg.counters || {};
    state.source = msg.source || '';
    state.elapsed = msg.elapsedMs || 0;
    state.members = [];

    const root = addStructureNode(msg.root, null);
    state.focus = root.id;
    $('crumb-title').textContent = msg.selected ? msg.selected.split('/').slice(-3).filter((s, i) => i !== 1).join('.') : root.label;

    // A path from Impact: follow it card by card from the root, mark it, and select its last card.
    const pathCards = [];
    for (let parent = root, k = 0; msg.path && k < msg.path.length; k++) {
      const card = [...state.meta.values()].find((m) => m.from === parent.id && m.path === msg.path[k]);
      if (!card) break;
      card.onPath = true;
      const el = cardEls.get(card.id);
      if (el) el.classList.add('onpath');
      pathCards.push(card);
      parent = card;
    }

    if (pathCards.length > 1) {
      const first = pathCards[0];
      const last = pathCards[pathCards.length - 1];
      $('crumb-title').textContent = `${first.owner}.${first.label} → ${last.owner}.${last.label}`;
      // Open every card on the path and mark the line where it calls the next one, so the chain reads as code.
      pathCards.forEach((card, k) => {
        const next = pathCards[k + 1];
        card.callsite = next && !next.link ? callLineIndex(card, next.label) : -1;
        if (card.code.length) setCardOpen(card, true);
      });
    }

    const selected = pathCards.length > 1 ? pathCards[pathCards.length - 1]
      : msg.selected && [...state.meta.values()].find((m) => m.from === root.id && m.path === msg.selected);
    // A path opens on its last step: the caller with its call line highlighted, next to the change.
    runLayout({
      animate: false,
      after: pathCards.length > 1 ? () => {
        const caller = pathCards[pathCards.length - 2];
        const node = cy.getElementById(caller.id);
        const focusY = caller.callsite >= 0 ? node.position().y - caller.h / 2 + CARD.head + CARD.owner + 5 + caller.callsite * CARD.line : null;
        cy.zoom(0.85);
        revealCards([caller.id, selected.id], focusY);
      } : null,
    });
    cy.$(':selected').unselect();
    if (selected) cy.getElementById(selected.id).select();
    if (pathCards.length <= 1) fitStructure(selected || root);
    syncCards();
    renderNotices(msg.notices);
    renderStatus();
    renderPanel(selected ? selected.id : root.id);
    updateHandles();
  }

  /** Adds a card for a server node (and, recursively, its loaded children). */
  function addStructureNode(n, parent) {
    const instance = ++state.structureSeq;
    const id = 's' + instance;
    const m = {
      id,
      instance,
      path: n.id,
      label: n.label || '',
      owner: n.owner || '',
      kind: n.kind === 'element' ? 'element' : 'method',
      rel: parent ? (parent.kind === 'element' ? 'member' : 'callee') : 'focus',
      elementKind: n.elementKind,
      module: n.module,
      custom: !!n.custom,
      code: n.code || [],
      header: n.header,
      access: n.access,
      modifiers: n.modifiers || [],
      returnType: n.returnType,
      params: n.params,
      open: false,
      codeLines: n.codeLines || 0,
      hasSource: !!n.hasSource,
      calls: n.calls == null ? 0 : n.calls,
      line: n.line || 0,
      refs: n.refs || 0,
      note: n.note,
      implements: n.implements || null,
      link: n.link || null,
      total: n.total || 0,
      depth: parent ? parent.depth + 1 : 0,
      from: parent ? parent.id : null,
      dir: parent ? 'down' : null,
      lane: false,
      col: parent ? parent.depth + 1 : 0,
      loadedUp: true,
      loadedDown: !!n.children,
      order: state.meta.size,
    };
    m.recursive = !!parent && m.kind === 'method' && isAncestorPath(parent, m.path);
    if (m.recursive) m.note = 'Recursive call: this method is already shown above in this branch.';
    Object.assign(m, cardSize(m));
    state.meta.set(id, m);
    const start = parent ? cy.getElementById(parent.id).position() : { x: 0, y: 0 };
    const search = `${m.label} ${m.owner} ${m.code.join(' ')}`;
    // Connectors are drawn as SVG next to the cards (see syncCards), so canvas nodes have no edges here.
    cy.add({ group: 'nodes', data: { id, display: '', w: m.w, h: m.h, label: m.label, owner: m.owner, search }, classes: 'card ' + m.kind, position: { x: start.x, y: start.y } });
    renderCard(m);
    if (n.children && !m.recursive) {
      for (const child of n.children) addStructureNode(child, m);
    }

    return m;
  }

  function isAncestorPath(m, path) {
    for (let a = m; a; a = a.from && state.meta.get(a.from)) {
      if (a.path === path) return true;
    }

    return false;
  }

  function applyStructureCalls(msg) {
    const id = 's' + msg.instance;
    state.pending.delete(id + '|down');
    const anchor = state.meta.get(id);
    if (!anchor || state.mode !== 'structure') return;
    if (msg.error) {
      toast(msg.error, 'error');
      updateHandles();
      return;
    }

    const items = msg.items || [];
    const before = new Set(state.meta.keys());
    for (const item of items) addStructureNode(item, anchor);
    anchor.loadedDown = true;
    anchor.total = msg.total || 0;
    if (msg.note) anchor.note = msg.note;
    if (!items.length) toast(msg.note || `No calls recorded for ${anchor.label}`, 'info');
    else if (msg.total > items.length) toast(`Showing the first ${items.length} of ${msg.total} calls of ${anchor.label}`, 'info');

    const added = [...state.meta.keys()].filter((k) => !before.has(k));
    // The card and the calls it just opened come into view (zooming out a little when needed).
    runLayout({ after: () => { if (added.length) revealCards([anchor.id, ...added]); } });
    renderPanel(selectedId() || state.focus);
    renderStatus();
  }

  /** Collapsed cards are one line (the signature); an open card shows the whole method below it. */
  function cardSize(m) {
    let h = CARD.border + CARD.head;
    if (m.open && m.kind === 'method') h += CARD.owner;
    if (m.open && m.code.length) h += m.code.length * CARD.line + CARD.codePad;
    if (cardFooter(m)) h += CARD.foot;
    return { w: m.open ? CARD.wOpen : CARD.w, h };
  }

  function cardFooter(m) {
    if (!m.open) return null;
    if (m.kind === 'method' && !m.hasSource) return { text: m.note || 'No X++ source found' };
    const more = m.codeLines - m.code.length;
    if (more > 0) return { text: `… +${more} more line${more === 1 ? '' : 's'} · double-click to open the source` };
    return null;
  }

  /** Opens or closes a card's code in place and reflows the tree. */
  function toggleCode(id, force) {
    const m = state.meta.get(id);
    if (!m || !m.instance) return;
    const open = force == null ? !m.open : force;
    if (open === !!m.open) return;
    setCardOpen(m, open);
    // The opened (or closed) card stays in view, with as much of its code as fits.
    runLayout({ after: () => revealCards([id]) });
    renderPanel(selectedId() || state.focus);
  }

  /** Index of the first code line of a card that calls `name(`, or -1 (a light text match on the shown code). */
  function callLineIndex(card, name) {
    const call = new RegExp('(^|[^A-Za-z0-9_])' + String(name).replace(/[^A-Za-z0-9_]/g, '') + '\\s*\\(');
    return card.code.findIndex((line, i) => i > 0 && call.test(line.replace(/\/\/.*$/, '')));
  }

  /** Opens or closes a card's code without a new layout (the caller lays out). */
  function setCardOpen(m, open) {
    m.open = open;
    Object.assign(m, cardSize(m));
    cy.getElementById(m.id).data({ w: m.w, h: m.h });
    const el = cardEls.get(m.id);
    if (el) {
      el.classList.toggle('open', m.open);
      el.style.width = m.w + 'px';
      el.style.height = m.h + 'px';
      el.innerHTML = cardHtml(m);
    }
  }

  /**
   * Tree layout: each card is top-aligned with its first child; children stack below each other in source order and
   * start one gap to the right of their parent (cards have different widths when open).
   */
  function computeTree() {
    const pos = {};
    const children = new Map();
    for (const m of state.meta.values()) {
      if (!m.from) continue;
      if (!children.has(m.from)) children.set(m.from, []);
      children.get(m.from).push(m);
    }

    for (const list of children.values()) list.sort((a, b) => a.order - b.order);
    const place = (m, top, left) => {
      pos[m.id] = { x: left + m.w / 2, y: top + m.h / 2 };
      let bottom = top + m.h;
      let y = top;
      for (const child of children.get(m.id) || []) {
        const end = place(child, y, left + m.w + CARD.colGap);
        bottom = Math.max(bottom, end);
        y = end + CARD.rowGap;
      }

      return bottom;
    };

    const root = state.meta.get(state.focus);
    if (root) place(root, 0, 0);
    return pos;
  }

  /** Opens at a readable zoom with the given card near the top left (its calls are to its right). */
  /** The part of the canvas not covered by the toolbar, the details panel and the status line (rendered pixels). */
  function visibleArea() {
    const panel = state.panelOpen && !$('panel').classList.contains('collapsed') ? $('panel').getBoundingClientRect().width + 24 : 0;
    return { x1: 16, y1: 64, x2: cy.width() - 16 - panel, y2: cy.height() - 40 };
  }

  /**
   * Brings changed cards into view after an action (expand, collapse, open code, a path from Impact). Nothing moves when
   * they are already visible. Otherwise the view pans, and zooms out only as far as needed (never below 35 %); when they
   * still do not fit, the first id (the card acted on) is kept in view, top-left. `focusY` (model y) is a point of the
   * first card that should stay visible, e.g. a highlighted call line.
   */
  function revealCards(ids, focusY) {
    const eles = cy.collection(ids.map((id) => cy.getElementById(id)).filter((n) => n.length));
    if (!eles.length) return;
    const area = visibleArea();
    const box = eles.renderedBoundingBox();
    if (box.x1 >= area.x1 && box.y1 >= area.y1 && box.x2 <= area.x2 && box.y2 <= area.y2) return;
    const model = eles.boundingBox();
    const fitZoom = Math.min((area.x2 - area.x1) / (model.w + 40), (area.y2 - area.y1) / (model.h + 40));
    const zoom = Math.max(0.35, Math.min(cy.zoom(), fitZoom));
    let pan;
    if (fitZoom >= 0.35) {
      // Everything fits: centre the cards in the visible area.
      pan = { x: (area.x1 + area.x2) / 2 - (model.x1 + model.w / 2) * zoom, y: (area.y1 + area.y2) / 2 - (model.y1 + model.h / 2) * zoom };
    } else {
      // Too big: keep the acted-on card (and the focus line) in view, from its top-left corner.
      const first = eles[0].boundingBox();
      const y = focusY != null ? Math.max(first.y1, focusY - (area.y2 - area.y1) * 0.35 / zoom) : first.y1;
      pan = { x: area.x1 + 20 - first.x1 * zoom, y: area.y1 + 12 - y * zoom };
    }

    cy.animate({ zoom, pan }, { duration: 280, easing: 'ease-out-cubic', complete: () => { syncCards(); updateHandles(); } });
  }

  function fitStructure(m) {
    const zoom = 0.85;
    cy.zoom(zoom);
    const p = cy.getElementById(m.id).position();
    cy.pan({ x: 40 - (p.x - m.w / 2) * zoom, y: 72 - (p.y - m.h / 2) * zoom });
  }

  // HTML cards. Text is always escaped; code is tokenized for light X++ highlighting.
  const SVG_NS = 'http://www.w3.org/2000/svg';
  const cardEls = new Map();
  const wireEls = new Map(); // child card id -> connector path from its parent

  function wireLayer() {
    let svg = $('cards').querySelector('svg.wires');
    if (!svg) {
      svg = document.createElementNS(SVG_NS, 'svg');
      svg.setAttribute('class', 'wires');
      $('cards').prepend(svg); // painted below the cards
    }

    return svg;
  }

  function renderCard(m) {
    const el = document.createElement('div');
    el.className = m.instance
      ? 'card ' + (m.kind === 'element' ? 'root' : m.depth >= 2 ? 'call' : 'member') + (m.open ? ' open' : '') + (m.implements ? ' possible' : '')
      : `card dep rel-${m.rel}${m.kind === 'element' ? ' el' : ''}${m.rel === 'focus' ? ' root' : ''}`;
    el.style.width = m.w + 'px';
    el.style.height = m.h + 'px';
    el.dataset.id = m.id;
    el.innerHTML = m.instance ? cardHtml(m) : depCardHtml(m);
    $('cards').appendChild(el);
    cardEls.set(m.id, el);
    if (m.instance && m.from) {
      const wire = document.createElementNS(SVG_NS, 'path');
      wire.setAttribute('class', 'wire ' + (m.depth >= 2 ? 'call' : 'member'));
      wireLayer().appendChild(wire);
      wireEls.set(m.id, wire);
    }
  }

  function removeCard(id) {
    for (const map of [cardEls, wireEls]) {
      const el = map.get(id);
      if (el) {
        el.remove();
        map.delete(id);
      }
    }
  }

  function clearCards() {
    cardEls.clear();
    wireEls.clear();
    handleEls.clear();
    $('cards').innerHTML = '';
  }

  /** Orthogonal connector from the parent's header (right side) to the child's header (left side), rounded corners. */
  function wirePath(parentPos, parent, childPos, child, arrow) {
    const header = CARD.head / 2 + 1;
    const x0 = parentPos.x + parent.w / 2;
    const y0 = parentPos.y - parent.h / 2 + header;
    const x1 = childPos.x - child.w / 2;
    const y1 = childPos.y - child.h / 2 + header;
    const xt = x0 + CARD.colGap / 2;
    const dy = y1 - y0;
    const r = Math.min(8, Math.abs(dy) / 2);
    const s = Math.sign(dy);
    const d = Math.abs(dy) < 1
      ? `M${x0} ${y0} H${x1}`
      : `M${x0} ${y0} H${xt - r} Q${xt} ${y0} ${xt} ${y0 + s * r} V${y1 - s * r} Q${xt} ${y1} ${xt + r} ${y1} H${x1}`;
    return arrow ? `${d} M${x1 - 6} ${y1 - 4} L${x1} ${y1} L${x1 - 6} ${y1 + 4}` : d;
  }

  function cardHtml(m) {
    const badges = [];
    const parentCard = m.from && state.meta.get(m.from);
    if (m.implements) badges.push(`<span class="impl" title="${esc(m.note || 'Possible implementation')}">implements ${esc(m.implements.split('/').slice(-3, -2)[0] || '')}</span>`);
    else if (m.link) badges.push(`<span class="impl" title="${esc(m.note || '')}">${esc(m.link)} ${esc(parentCard ? parentCard.label : '')}</span>`);
    else if (m.line > 0) badges.push(`<span title="First call in the parent method">line ${m.line}</span>`);
    if (m.kind === 'element') badges.push(`<span>${state.counters.methods ?? 0} methods</span>`);
    else if (m.recursive) badges.push('<span class="warn">recursive</span>');
    else if (m.calls > 0) badges.push(`<span class="calls">${m.calls} call${m.calls === 1 ? '' : 's'}</span>`);
    else if (m.calls < 0) badges.push('<span class="warn" title="Not in the cross-reference database">calls unknown</span>');
    else badges.push('<span>no calls</span>');
    // Collapsed cards keep only a dot for custom code so the method name stays visible; the module is on the owner line.
    if (m.custom) badges.push(`<i class="custom-dot" title="Custom code${m.module ? ' · ' + esc(m.module) : ''}"></i>`);

    const foot = cardFooter(m);
    const owner = m.open && m.kind === 'method' ? `<div class="card-owner">${ownerHtml(m)}</div>` : '';
    const code = m.open && m.code.length
      ? `<div class="card-code">${m.code.map((l, i) => `<div class="ln${i === m.callsite ? ' callsite' : ''}"${i === m.callsite ? ' title="Calls the next method on the path"' : ''}>${highlightXpp(l) || ' '}</div>`).join('')}</div>`
      : '';
    const chevron = `<span class="chev" title="${m.open ? 'Hide code' : 'Show code'} (click)">${m.open ? '▾' : '▸'}</span>`;
    // Only the header (passed through to the canvas) opens/closes the card. The body takes its own pointer events so
    // code can be selected and copied without collapsing the card.
    const body = owner || code || foot ? `<div class="card-body">${owner}${code}${foot ? `<div class="card-foot">${esc(foot.text)}</div>` : ''}</div>` : '';
    return `<div class="card-head">${chevron}${signatureHtml(m)}<div class="card-badges">${badges.join('')}</div></div>${body}`;
  }

  /** Dependencies card: chip (access or element kind) + name, a relation badge, and the class or module below. */
  function depCardHtml(m) {
    const chipText = depChipText(m);
    const chip = !chipText ? ''
      : m.kind === 'element' ? `<span class="acc acc-kind">${esc(chipText)}</span>`
        : m.access ? `<span class="acc acc-${esc(m.access)}">${esc(m.access)}</span>`
          : '<span class="acc acc-implicit" title="No access modifier written: public by default">public</span>';
    const badge = depBadgeText(m);
    const badges = (badge ? `<span class="rel">${esc(badge)}</span>` : '') +
      (m.custom ? `<i class="custom-dot" title="Custom code${m.module ? ' · ' + esc(m.module) : ''}"></i>` : '');
    return `<div class="card-head">${chip}<span class="name" title="${esc(m.owner)}.${esc(m.label)}">${esc(m.label)}</span><div class="card-badges">${badges}</div></div>` +
      `<div class="card-sub">${esc(depSubText(m))}</div>`;
  }

  /** Owner line of an open card: class (and nested form member), module, custom/Microsoft. */
  function ownerHtml(m) {
    const kind = (m.elementKind || '').toLowerCase();
    return `<span class="k">${esc(kind || 'in')}</span><b>${esc(m.owner)}</b>` +
      (m.module ? `<span class="sep">·</span><span class="${m.custom ? 'mod-custom' : ''}">${esc(m.module)}</span>` : '');
  }

  /**
   * Collapsed: access and name only. Open: access, modifiers, return type, name(parameters); for the root the full
   * element declaration. The owner line and the code follow below an open card.
   */
  function signatureHtml(m) {
    if (m.kind === 'element') {
      const kind = `<span class="acc acc-kind">${esc((m.owner || m.elementKind || '').toLowerCase())}</span>`;
      return m.open && m.header
        ? `${kind}<span class="sig">${highlightXpp(m.header)}</span>`
        : `${kind}<span class="sig">${esc(m.label)}</span>`;
    }

    const access = m.access
      ? `<span class="acc acc-${esc(m.access)}">${esc(m.access)}</span>`
      : (m.hasSource ? '<span class="acc acc-implicit" title="No access modifier written: public by default">public</span>' : '');
    if (!m.open) return `${access}<span class="name" title="${esc(m.owner)}.${esc(m.label)}">${esc(m.label)}</span>`;
    const modifiers = (m.modifiers || []).map((x) => `<span class="mod">${esc(x)}</span>`).join('');
    const returnType = m.returnType ? `<span class="ret" title="${esc(m.returnType)}">${esc(m.returnType)}</span>` : '';
    const params = m.hasSource && m.params != null ? esc(m.params) : (m.hasSource ? '' : '…');
    // The name never shrinks; long return types and parameter lists are cut with an ellipsis instead.
    return `${access}${modifiers}${returnType}<span class="name" title="${esc(m.owner)}.${esc(m.label)}">${esc(m.label)}</span><span class="params">(${params})</span>`;
  }

  /** Escapes and lightly highlights one line of X++ (keywords, strings, comments, numbers). Not a parser. */
  function highlightXpp(line) {
    return tokenizeXpp(line).map((t) => (t.kind ? `<span class="tk-${t.kind}">${esc(t.text)}</span>` : esc(t.text))).join('');
  }

  /** Splits one line of X++ into tokens: kind is com, str, num, kw or '' (plain). Shared by the cards and the image export. */
  function tokenizeXpp(line) {
    const trimmed = line.trimStart();
    if (trimmed.startsWith('/*') || trimmed.startsWith('*')) return [{ text: line, kind: 'com' }];
    const pattern = /(\/\/.*$)|("(?:[^"\\]|\\.)*"?|'(?:[^'\\]|\\.)*'?)|(\b\d+(?:\.\d+)?\b)|([A-Za-z_]\w*)|([^A-Za-z_\d"'/]+|.)/g;
    const tokens = [];
    let match;
    while ((match = pattern.exec(line)) !== null) {
      const [text, comment, string, number, word] = match;
      const kind = comment ? 'com' : string ? 'str' : number ? 'num' : (word && XPP_KEYWORDS.has(word.toLowerCase())) ? 'kw' : '';
      const last = tokens[tokens.length - 1];
      if (last && last.kind === kind) last.text += text; else tokens.push({ text, kind });
    }

    return tokens;
  }

  /**
   * Keeps the HTML cards on top of their canvas nodes (pan, zoom, layout animation) and mirrors node state.
   * Runs inside Cytoscape's per-frame 'render' event; requestAnimationFrame is not used because it can stall while
   * the page is hidden, which left cards unsynced.
   */
  function syncCards() {
    if (!cardEls.size) return;
    const pan = cy.pan();
    $('cards').style.transform = `translate(${pan.x}px, ${pan.y}px) scale(${cy.zoom()})`;
    for (const [id, el] of cardEls) {
      const node = cy.getElementById(id);
      const m = state.meta.get(id);
      if (!node.length || !m) continue;
      const p = node.position();
      el.style.transform = `translate(${p.x - m.w / 2}px, ${p.y - m.h / 2}px)`;
      el.classList.toggle('selected', node.selected());
      el.classList.toggle('hover', node.hasClass('hover'));
      el.classList.toggle('match', node.hasClass('match'));
      el.classList.toggle('faded', node.hasClass('faded'));
      el.classList.toggle('hidden', node.hasClass('hidden'));
      const wire = wireEls.get(id);
      const parentNode = m.from && cy.getElementById(m.from);
      if (wire && parentNode && parentNode.length) {
        wire.setAttribute('d', wirePath(parentNode.position(), state.meta.get(m.from), p, m, m.depth >= 2));
        wire.classList.toggle('active', node.selected() || parentNode.selected());
        wire.classList.toggle('hidden', node.hasClass('hidden'));
      }
    }

    // Handles sit just outside the card: Flow at header height, Dependencies at the card's middle (where edges attach).
    for (const el of handleEls.values()) {
      const m = state.meta.get(el.dataset.id);
      const node = cy.getElementById(el.dataset.id);
      if (!m || !node.length) continue;
      const p = node.position();
      const x = el.dataset.dir === 'up' ? p.x - m.w / 2 - 16 : p.x + m.w / 2 + 16;
      const y = m.instance ? p.y - m.h / 2 + CARD.head / 2 + 1 : p.y;
      el.style.transform = `translate(${x}px, ${y}px)`;
      el.classList.toggle('hidden', node.hasClass('hidden'));
      el.classList.toggle('faded', node.hasClass('faded'));
    }
  }

  cy.on('render', syncCards);

  function renderStructurePanel(m) {
    const isRoot = m.kind === 'element';
    const parent = m.from && state.meta.get(m.from);
    const chips = [
      m.elementKind ? `<span class="chip">${esc(m.elementKind)}</span>` : '',
      m.module ? `<span class="chip">${esc(m.module)}</span>` : '',
      m.module ? (m.custom ? '<span class="chip custom">Custom</span>' : '<span class="chip">Microsoft</span>') : '',
    ].join('');
    const down = handleState(m, 'down');
    const element = isRoot ? m.path : elementOf(m.path);
    const signature = isRoot
      ? m.header
      : (m.hasSource ? `${[m.access, ...(m.modifiers || []), m.returnType].filter(Boolean).join(' ')} ${m.label}(${m.params || ''})`.trim() : null);
    const facts = [
      isRoot ? ['Methods', String(state.counters.methods ?? 0)] : null,
      !isRoot ? ['Calls', m.calls < 0 ? 'unknown (not in cross-reference)' : String(m.calls)] : null,
      m.hasSource ? ['Lines', String(m.codeLines)] : null,
      parent && parent.kind === 'method' ? ['Called from', `${parent.owner}.${parent.label}${m.line > 0 ? `, line ${m.line}` : ''}${m.refs > 1 ? ` (${m.refs}×)` : ''}`] : null,
      m.implements ? ['Implements', m.implements.split('/').slice(-3).filter((x) => x !== 'Methods').join('.')] : null,
      m.loadedDown && m.total > 0 ? ['Shown', `${[...state.meta.values()].filter((x) => x.from === m.id && !x.implements).length} of ${m.total} calls`] : null,
    ].filter(Boolean);
    return `
      <div class="rel-tag ${isRoot ? 'focus' : m.depth >= 2 ? 'callee' : 'caller'}"><i></i>${isRoot ? 'Element' : m.depth >= 2 ? 'Call' : 'Method'}</div>
      <h2>${esc(m.label)}</h2>
      <div class="owner">${esc(m.owner)}</div>
      <div class="chips">${chips}</div>
      <div class="section"><div class="actions">
        <button class="primary wide" data-action="open">${isRoot && m.elementKind !== 'Class' ? 'Open designer' : 'Open source'}</button>
        ${m.code.length ? `<button data-action="code">${m.open ? 'Hide code' : 'Show code'}</button><button data-action="copycode" title="Copy the method's code to the clipboard">Copy code</button>` : ''}
        ${down && down !== 'busy' ? `<button class="wide" data-action="down">${down === 'collapse' ? 'Hide calls' : 'Show calls'}</button>` : ''}
        ${parent && parent.kind === 'method' && m.line > 0 ? `<button class="wide" data-action="callsite">Open call site · line ${m.line}</button>` : ''}
        ${isRoot ? '' : `<button data-action="methodmap" data-target="${esc(m.path)}">Impact</button>`}
        ${element ? `<button class="wide" data-action="element" data-target="${esc(element)}">Impact · ${esc(element.split('/')[2])}</button>` : ''}
        ${!isRoot && m.depth >= 2 && element && element !== (state.meta.get(state.focus) || {}).path ? `<button class="wide" data-action="structure" data-target="${esc(m.path)}">Flow · ${esc(element.split("/")[2])}</button>` : ''}
      </div></div>
      ${signature ? `<div class="section"><div class="section-title">${isRoot ? 'Declaration' : 'Signature'}</div><div class="path signature">${highlightXpp(signature)}</div></div>` : ''}
      ${facts.length ? `<div class="section"><div class="facts">${facts.map(([k, v]) => `<span>${esc(k)}</span><b>${esc(v)}</b>`).join('')}</div></div>` : ''}
      ${m.note ? `<div class="note">${esc(m.note)}</div>` : ''}
      <div class="section">
        <div class="section-title">${isRoot ? 'Element' : 'Cross-reference path'}</div>
        <div class="path">${esc(m.path)}</div>
        ${isRoot ? '<div class="note">Methods are listed A–Z; click a card for its signature and code (from the element files). The › handle shows the methods it calls, in the order of their first call site, as recorded in the cross-reference database at the last build. Dynamic calls (callObject, SysExtension, delegates, menu items, methods called by name), Chain of Command wrappers and event handlers are not shown here; see the Impact tab. A call to an interface or abstract method lists its possible implementations right after it.</div>' : ''}
      </div>`;
  }

  // ---------- image export (whole map → PNG on the clipboard) ----------
  // Up to 3× resolution so text stays readable when zoomed in; capped so very large maps cannot exhaust memory.
  const SNAP = { maxScale: 3, maxSide: 32000, maxArea: 160e6, pad: 40 };

  function snapshotScale(w, h) {
    return Math.max(0.05, Math.min(SNAP.maxScale, SNAP.maxSide / w, SNAP.maxSide / h, Math.sqrt(SNAP.maxArea / (w * h))));
  }

  /** Renders the whole map, not only the visible part. Resolves to { blob, width, height, scale }. */
  async function snapshot() {
    if (!state.focus || !cy.nodes().length) throw new Error('open a map first');
    if (state.mode === 'structure') return snapshotStructure();
    return snapshotGraph();
  }

  /**
   * Dependencies: Cytoscape draws the connectors and group pills, then the HTML cards are drawn on top with the same
   * transform. cy.png maps model (x, y) to ((x - bb.x1) * k, (y - bb.y1) * k) for elements().boundingBox() and
   * multiplies the requested scale by devicePixelRatio, which is divided out here.
   */
  async function snapshotGraph() {
    const bb = cy.elements().boundingBox();
    const scale = snapshotScale(bb.w, bb.h);
    const dpr = window.devicePixelRatio || 1;
    const png = await cy.png({ output: 'blob-promise', full: true, scale: scale / dpr, bg: css('--bg') });
    const image = await createImageBitmap(png);
    const canvas = document.createElement('canvas');
    canvas.width = image.width;
    canvas.height = image.height;
    const ctx = canvas.getContext('2d');
    ctx.drawImage(image, 0, 0);
    const k = image.width / Math.ceil(bb.w);
    ctx.scale(k, k);
    ctx.translate(-bb.x1, -bb.y1);
    const c = snapshotColors();
    for (const m of state.meta.values()) {
      if (m.card && !m.hidden) drawDepCard(ctx, m, cy.getElementById(m.id).position(), c);
    }

    return new Promise((resolve, reject) => canvas.toBlob(
      (blob) => (blob ? resolve({ blob, width: canvas.width, height: canvas.height, scale: k }) : reject(new Error('the image is too large to encode'))),
      'image/png'));
  }

  function drawChip(ctx, text, color, faded, x, mid) {
    ctx.font = `600 9.5px ${FONT}`;
    const tw = ctx.measureText(text).width;
    ctx.globalAlpha = faded ? 0.55 : 1;
    ctx.strokeStyle = color;
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.roundRect(x, mid - 7.5, tw + 12, 15, 4);
    ctx.stroke();
    ctx.fillStyle = color;
    ctx.fillText(text, x + 6, mid + 0.5);
    ctx.globalAlpha = 1;
    return tw + 18;
  }

  function drawDepCard(ctx, m, p, c) {
    const x = p.x - m.w / 2;
    const y = p.y - m.h / 2;
    const right = x + m.w;
    const root = m.rel === 'focus';
    ctx.save();
    ctx.beginPath();
    ctx.roundRect(x, y, m.w, m.h, 8);
    ctx.fillStyle = root ? c.cardRoot : c.card;
    ctx.fill();
    ctx.clip();
    ctx.fillStyle = root ? c.accent
      : ({ caller: c.caller, callee: c.callee, coc: c.coc, handler: c.handler, overrides: c.override, overriddenBy: c.override })[m.rel] || c.borderStrong;
    ctx.fillRect(x, y, 3, m.h);

    const mid = y + 1 + DEP.head / 2;
    ctx.textBaseline = 'middle';
    let cx = x + 11;
    const chip = depChipText(m);
    if (chip) {
      const color = m.kind === 'element' ? c.accent : ({ public: c.callee, protected: c.coc, private: c.error, internal: c.handler })[m.access] || c.callee;
      cx += drawChip(ctx, chip, color, m.kind !== 'element' && !m.access, cx, mid);
    }

    let bx = right - 10;
    if (m.custom) {
      bx -= 8;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 1.5;
      ctx.beginPath();
      ctx.arc(bx + 3.5, mid, 3.5, 0, Math.PI * 2);
      ctx.stroke();
      bx -= 6;
    }

    const badge = depBadgeText(m);
    if (badge) {
      ctx.font = `10px ${FONT}`;
      const pw = ctx.measureText(badge).width + 14;
      bx -= pw;
      ctx.fillStyle = c.pill;
      ctx.beginPath();
      ctx.roundRect(bx, mid - 8, pw, 16, 8);
      ctx.fill();
      ctx.fillStyle = ({ coc: c.coc, handler: c.handler, overrides: c.override, overriddenBy: c.override })[m.rel] || c.muted;
      ctx.fillText(badge, bx + 7, mid + 0.5);
      bx -= 4;
    }

    drawRuns(ctx, [{ text: m.label, color: root ? c.accent : c.text, font: `600 12px ${c.mono}` }], cx, mid, bx - 6);
    drawRuns(ctx, [{ text: depSubText(m), color: c.muted, font: `10.5px ${FONT}` }], x + 13, y + 1 + DEP.head + DEP.sub / 2 - 2, right - 12);
    ctx.restore();
    ctx.lineWidth = root ? 1.5 : 1;
    ctx.strokeStyle = root ? c.accent : c.borderStrong;
    ctx.beginPath();
    ctx.roundRect(x + 0.5, y + 0.5, m.w - 1, m.h - 1, 8);
    ctx.stroke();
  }

  async function copySnapshot() {
    if (!navigator.clipboard || !window.ClipboardItem) {
      toast('The clipboard is not available here.', 'error');
      return;
    }

    toast('Rendering the whole map…', 'info');
    const job = snapshot();
    try {
      // The blob is passed as a promise so the click still counts as the user gesture the clipboard requires.
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': job.then((r) => r.blob) })]);
      const r = await job;
      const scaled = r.scale < 1 ? ` · scaled to ${Math.round(r.scale * 100)}% (very large map)` : '';
      toast(`Map copied to the clipboard · ${r.width} × ${r.height} px${scaled}`, 'info');
      send({ type: 'log', text: `snapshot ${state.mode} ${r.width}x${r.height} scale=${r.scale.toFixed(2)} bytes=${r.blob.size}` });
    } catch (e) {
      job.catch(() => {});
      toast('Could not copy the map: ' + ((e && e.message) || e), 'error');
    }
  }

  function snapshotColors() {
    return {
      bg: css('--bg'), text: css('--text'), muted: css('--text-muted'), faint: css('--text-faint'), accent: css('--accent'),
      callee: css('--callee'), caller: css('--caller'), coc: css('--coc'), handler: css('--handler'), override: css('--override'), error: css('--error'),
      warning: css('--warning'), card: css('--card-bg'), cardRoot: css('--card-root'), codeBg: css('--code-bg'),
      border: css('--border'), borderStrong: css('--border-strong'), pill: css('--surface-hover'), mono: css('--mono'),
      kw: css('--code-kw'), str: css('--code-str'), com: css('--code-com'), num: css('--code-num'),
    };
  }

  /** Structure Map cards are HTML, so the export draws them itself: cards, chips, badges, code and connectors. */
  function snapshotStructure() {
    const cards = [...state.meta.values()].filter((m) => m.instance && !m.hidden);
    const pos = new Map();
    let x1 = Infinity, y1 = Infinity, x2 = -Infinity, y2 = -Infinity;
    for (const m of cards) {
      const p = cy.getElementById(m.id).position();
      pos.set(m.id, p);
      x1 = Math.min(x1, p.x - m.w / 2);
      y1 = Math.min(y1, p.y - m.h / 2);
      x2 = Math.max(x2, p.x + m.w / 2 + CARD.colGap / 2);
      y2 = Math.max(y2, p.y + m.h / 2);
    }

    const w = x2 - x1 + 2 * SNAP.pad;
    const h = y2 - y1 + 2 * SNAP.pad;
    const scale = snapshotScale(w, h);
    const canvas = document.createElement('canvas');
    canvas.width = Math.ceil(w * scale);
    canvas.height = Math.ceil(h * scale);
    const ctx = canvas.getContext('2d');
    const c = snapshotColors();
    ctx.scale(scale, scale);
    ctx.translate(SNAP.pad - x1, SNAP.pad - y1);
    ctx.fillStyle = c.bg;
    ctx.fillRect(x1 - SNAP.pad, y1 - SNAP.pad, w, h);

    ctx.lineWidth = 1.4;
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    for (const m of cards) {
      const parent = m.from && state.meta.get(m.from);
      if (!parent || !pos.has(parent.id)) continue;
      ctx.strokeStyle = m.depth >= 2 ? c.callee : c.caller;
      ctx.globalAlpha = m.depth >= 2 ? 0.8 : 0.5;
      ctx.stroke(new Path2D(wirePath(pos.get(parent.id), parent, pos.get(m.id), m, m.depth >= 2)));
    }

    ctx.globalAlpha = 1;
    for (const m of cards) drawCard(ctx, m, pos.get(m.id), c);
    return new Promise((resolve, reject) => canvas.toBlob(
      (blob) => (blob ? resolve({ blob, width: canvas.width, height: canvas.height, scale }) : reject(new Error('the image is too large to encode'))),
      'image/png'));
  }

  function drawCard(ctx, m, p, c) {
    const x = p.x - m.w / 2;
    const y = p.y - m.h / 2;
    const right = x + m.w;
    ctx.save();
    ctx.beginPath();
    ctx.roundRect(x, y, m.w, m.h, 8);
    ctx.fillStyle = m.kind === 'element' ? c.cardRoot : c.card;
    ctx.fill();
    ctx.clip();
    if (m.kind === 'method' && m.depth >= 2) {
      ctx.fillStyle = c.callee;
      ctx.fillRect(x, y, 3, m.h);
    }

    // Header: chevron, chip, signature runs, badges on the right.
    const mid = y + 1 + CARD.head / 2;
    ctx.textBaseline = 'middle';
    let cx = x + 10;
    ctx.font = `9px ${FONT}`;
    ctx.fillStyle = m.open ? c.accent : c.faint;
    ctx.fillText(m.open ? '▾' : '▸', cx, mid);
    cx += 14;

    const chip = m.kind === 'element'
      ? { text: (m.owner || m.elementKind || '').toLowerCase(), color: c.accent }
      : m.access ? { text: m.access, color: ({ public: c.callee, protected: c.coc, private: c.error, internal: c.handler })[m.access] || c.callee }
        : m.hasSource ? { text: 'public', color: c.callee, faded: true } : null;
    if (chip) {
      ctx.font = `600 9.5px ${FONT}`;
      const tw = ctx.measureText(chip.text).width;
      ctx.globalAlpha = chip.faded ? 0.55 : 1;
      ctx.strokeStyle = chip.color;
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.roundRect(cx, mid - 7.5, tw + 12, 15, 4);
      ctx.stroke();
      ctx.fillStyle = chip.color;
      ctx.fillText(chip.text, cx + 6, mid + 0.5);
      ctx.globalAlpha = 1;
      cx += tw + 18;
    }

    let bx = right - 10;
    ctx.font = `10px ${FONT}`;
    const badges = cardBadges(m, c);
    if (m.custom) {
      bx -= 8;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 1.5;
      ctx.beginPath();
      ctx.arc(bx + 3.5, mid, 3.5, 0, Math.PI * 2);
      ctx.stroke();
      bx -= 6;
    }

    for (const b of badges.reverse()) {
      const pw = ctx.measureText(b.text).width + 14;
      bx -= pw;
      ctx.fillStyle = c.pill;
      ctx.beginPath();
      ctx.roundRect(bx, mid - 8, pw, 16, 8);
      ctx.fill();
      ctx.fillStyle = b.color;
      ctx.fillText(b.text, bx + 7, mid + 0.5);
      bx -= 4;
    }

    drawRuns(ctx, signatureRuns(m, c), cx, mid, bx - 8, c);

    let top = y + 1 + CARD.head;
    const rule = () => {
      ctx.fillStyle = c.border;
      ctx.fillRect(x, top, m.w, 1);
    };
    if (m.open && m.kind === 'method') {
      rule();
      ctx.font = `10.5px ${FONT}`;
      const kind = (m.elementKind || 'in').toLowerCase();
      ctx.fillStyle = c.faint;
      ctx.fillText(kind, x + 26, top + CARD.owner / 2);
      const ox = x + 26 + ctx.measureText(kind).width + 6;
      drawRuns(ctx, [{ text: m.owner, color: c.text, font: `600 11px ${c.mono}` },
        ...(m.module ? [{ text: '  ·  ' + m.module, color: m.custom ? c.accent : c.muted, font: `10.5px ${FONT}` }] : [])],
      ox, top + CARD.owner / 2, right - 12, c);
      top += CARD.owner;
    }

    if (m.open && m.code.length) {
      rule();
      ctx.fillStyle = c.codeBg;
      ctx.fillRect(x, top + 1, m.w, m.code.length * CARD.line + CARD.codePad - 1);
      const colors = { com: c.com, str: c.str, num: c.num, kw: c.kw, '': c.text };
      ctx.font = `11.5px ${c.mono}`;
      m.code.forEach((line, i) => {
        let lx = x + 12;
        const ly = top + 6 + i * CARD.line + CARD.line / 2;
        for (const t of tokenizeXpp(line)) {
          ctx.fillStyle = colors[t.kind] || c.text;
          ctx.fillText(t.text, lx, ly);
          lx += ctx.measureText(t.text).width;
        }
      });
      top += m.code.length * CARD.line + CARD.codePad;
    }

    const foot = cardFooter(m);
    if (foot) {
      rule();
      ctx.font = `10.5px ${FONT}`;
      ctx.fillStyle = c.faint;
      ctx.fillText(foot.text, x + 12, top + CARD.foot / 2 + 0.5);
    }

    ctx.restore();
    ctx.lineWidth = 1;
    ctx.strokeStyle = m.kind === 'element' ? c.accent : c.borderStrong;
    ctx.beginPath();
    ctx.roundRect(x + 0.5, y + 0.5, m.w - 1, m.h - 1, 8);
    ctx.stroke();
  }

  function cardBadges(m, c) {
    const list = [];
    if (m.implements) list.push({ text: 'implements ' + (m.implements.split('/').slice(-3, -2)[0] || ''), color: c.muted });
    else if (m.link) list.push({ text: m.link + ' ' + ((state.meta.get(m.from) || {}).label || ''), color: c.muted });
    else if (m.line > 0) list.push({ text: `line ${m.line}`, color: c.muted });
    if (m.kind === 'element') list.push({ text: `${state.counters.methods ?? 0} methods`, color: c.muted });
    else if (m.recursive) list.push({ text: 'recursive', color: c.warning });
    else if (m.calls > 0) list.push({ text: `${m.calls} call${m.calls === 1 ? '' : 's'}`, color: c.callee });
    else if (m.calls < 0) list.push({ text: 'calls unknown', color: c.warning });
    else list.push({ text: 'no calls', color: c.muted });
    return list;
  }

  /** The header text of a card as coloured runs, matching signatureHtml. */
  function signatureRuns(m, c) {
    const bold = `600 12px ${c.mono}`;
    const plain = `12px ${c.mono}`;
    if (m.kind === 'element') {
      return m.open && m.header
        ? tokenizeXpp(m.header).map((t) => ({ text: t.text, color: t.kind === 'kw' ? c.kw : c.text, font: bold }))
        : [{ text: m.label, color: c.text, font: bold }];
    }

    if (!m.open) return [{ text: m.label, color: c.text, font: bold }];
    return [
      ...(m.modifiers || []).map((x) => ({ text: x + ' ', color: c.kw, font: plain })),
      ...(m.returnType ? [{ text: m.returnType + ' ', color: c.muted, font: plain }] : []),
      { text: m.label, color: c.text, font: bold },
      { text: `(${m.hasSource ? (m.params || '') : '…'})`, color: c.faint, font: plain },
    ];
  }

  /** Draws text runs left to right and ends with an ellipsis when they do not fit before maxX. */
  function drawRuns(ctx, runs, x, y, maxX) {
    for (const run of runs) {
      ctx.font = run.font;
      ctx.fillStyle = run.color;
      let text = run.text;
      let width = ctx.measureText(text).width;
      if (x + width > maxX) {
        while (text.length && x + ctx.measureText(text + '…').width > maxX) text = text.slice(0, -1);
        ctx.fillText(text + '…', x, y);
        return;
      }

      ctx.fillText(text, x, y);
      x += width;
    }
  }

  // ---------- expand / collapse ----------
  function expand(id, dir, offset) {
    const key = id + '|' + dir;
    if (state.pending.has(key)) return;
    state.pending.add(key);
    updateHandles();
    const m = state.meta.get(id);
    if (state.mode === 'structure') send({ type: 'calls', id: m.path, instance: m.instance });
    else send({ type: 'expand', id, dir, offset: offset || 0 });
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

    // After hiding a branch, the card it hung from stays in view.
    runLayout({ after: () => revealCards([id]) });
    renderPanel(selectedId());
  }

  function removeNodes(ids) {
    for (const id of ids) {
      cy.getElementById(id).remove();
      state.meta.delete(id);
      removeCard(id);
    }
  }

  // ---------- handles ----------
  // Every card has its own expand/collapse buttons (‹ callers, › calls, − hide), clickable whether or not the card is
  // selected. They live in the card layer, so they move and scale with their card (positioned in syncCards).
  const handleEls = new Map(); // `${id}|${dir}` -> button

  function hideHandles() {
    // Kept for callers; per-card handles follow their cards, including during layout animations.
  }

  function handleState(m, dir) {
    if (!m || m.kind !== 'method') return null;
    if (state.mode === 'structure' && (dir === 'up' || m.recursive || (!m.loadedDown && m.calls <= 0))) return null;
    if (state.pending.has(m.id + '|' + dir)) return 'busy';
    const loaded = dir === 'up' ? m.loadedUp : m.loadedDown;
    if (!loaded) return (dir === 'up' ? m.emptyUp : m.emptyDown) ? null : 'expand';
    return childrenOf(m.id, dir).length ? 'collapse' : null;
  }

  /** Creates, updates or removes the handle buttons of all cards to match their current state. */
  function updateHandles() {
    const wanted = new Set();
    for (const id of cardEls.keys()) {
      const m = state.meta.get(id);
      for (const dir of ['up', 'down']) {
        const s = handleState(m, dir);
        if (!s) continue;
        const key = id + '|' + dir;
        wanted.add(key);
        let el = handleEls.get(key);
        if (!el) {
          el = document.createElement('button');
          el.className = 'xhandle';
          el.dataset.id = id;
          el.dataset.dir = dir;
          $('cards').appendChild(el);
          handleEls.set(key, el);
        }

        el.dataset.state = s;
        el.classList.toggle('busy', s === 'busy');
        el.classList.toggle('collapse', s === 'collapse');
        el.textContent = s === 'busy' ? '•' : s === 'collapse' ? '−' : (dir === 'up' ? '‹' : '›');
        el.title = s === 'collapse' ? (dir === 'up' ? 'Hide callers' : 'Hide calls') : (dir === 'up' ? 'Show callers' : 'Show calls');
      }
    }

    for (const [key, el] of handleEls) {
      if (!wanted.has(key)) {
        el.remove();
        handleEls.delete(key);
      }
    }

    syncCards();
  }

  function onHandleFor(id, dir) {
    const s = handleState(state.meta.get(id), dir);
    if (s === 'expand') expand(id, dir);
    else if (s === 'collapse') collapse(id, dir);
  }

  /** Keyboard (← →) acts on the selected card. */
  function onHandle(dir) {
    const id = selectedId();
    if (id) onHandleFor(id, dir);
  }

  $('cards').addEventListener('click', (e) => {
    const handle = e.target.closest('.xhandle');
    if (!handle) return;
    e.stopPropagation();
    onHandleFor(handle.dataset.id, handle.dataset.dir);
  });

  // Card bodies (owner line, code, footer of an open Flow card) take their own pointer events: selecting text there
  // never collapses the card. Only the header (which passes through to the canvas) opens and closes it.
  const cardIdOf = (target) => {
    const el = target.closest('.card');
    return el ? el.dataset.id : null;
  };

  $('cards').addEventListener('mousedown', (e) => {
    if (e.button !== 0 || !e.target.closest('.card-body')) return;
    const id = cardIdOf(e.target);
    if (id && selectedId() !== id) {
      cy.$(':selected').unselect();
      cy.getElementById(id).select();
    }
  });

  $('cards').addEventListener('dblclick', (e) => {
    if (e.target.closest('.card-foot')) openNode(cardIdOf(e.target));
  });

  // Right-click in code copies the selection, or the whole method when nothing is selected.
  $('cards').addEventListener('contextmenu', (e) => {
    if (!e.target.closest('.card-code')) return;
    e.preventDefault();
    const m = state.meta.get(cardIdOf(e.target));
    const selection = window.getSelection().toString();
    if (selection) copyText(selection, 'Copied the selection');
    else if (m) copyCode(m);
  });

  // The wheel over a card body or a handle still zooms the map, like everywhere else.
  $('cards').addEventListener('wheel', (e) => {
    e.preventDefault();
    const rect = $('cy').getBoundingClientRect();
    const step = (e.deltaMode === 1 ? e.deltaY * 33 : e.deltaY) / 250 * 0.3;
    const level = Math.max(cy.minZoom(), Math.min(cy.maxZoom(), cy.zoom() * Math.pow(10, -step)));
    cy.zoom({ level, renderedPosition: { x: e.clientX - rect.left, y: e.clientY - rect.top } });
  }, { passive: false });

  function copyText(text, message) {
    if (!navigator.clipboard) {
      toast('The clipboard is not available here.', 'error');
      return;
    }

    navigator.clipboard.writeText(text)
      .then(() => toast(message, 'info'))
      .catch((err) => toast('Could not copy: ' + ((err && err.message) || err), 'error'));
  }

  function copyCode(m) {
    if (!m || !m.code.length) return;
    const partial = m.codeLines > m.code.length ? ` (first ${m.code.length} of ${m.codeLines} lines)` : '';
    copyText(m.code.join('\r\n'), `Copied the code of ${m.label}${partial}`);
  }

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
      // Structure Map is read as a whole tree; selection only labels the card's call lines.
      if (state.mode !== 'structure') cy.elements().not(near).addClass('faded');
      near.edges().addClass('labeled');
    });
  }

  function openNode(id) {
    const m = state.meta.get(id);
    if (!m || (m.kind !== 'method' && m.kind !== 'element')) return;
    send({ type: 'open', id: m.path || m.id, module: m.module || undefined });
    toast(m.kind === 'element' ? `Opening ${m.label}…` : `Opening ${m.owner}.${m.label}…`, 'info');
  }

  function openEdge(edge) {
    const source = state.meta.get(edge.source().id());
    const target = state.meta.get(edge.target().id());
    if (!source || source.kind !== 'method') return;
    const line = edge.data('line');
    send({ type: 'open', id: source.path || source.id, module: source.module || undefined, line: line > 0 ? line : undefined, callTarget: line > 0 && target ? target.label : undefined });
    toast(`Opening call in ${source.owner}.${source.label}…`, 'info');
  }

  /** Structure Map: opens the parent method at the line where it first calls this card's method. */
  function openCallSite(m) {
    const parent = m && m.from && state.meta.get(m.from);
    if (!parent || parent.kind !== 'method' || !(m.line > 0)) return;
    send({ type: 'open', id: parent.path, module: parent.module || undefined, line: m.line, callTarget: m.label });
    toast(`Opening call in ${parent.owner}.${parent.label}…`, 'info');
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
  // Structure Map: a click opens/closes the card's code; a double-click opens the source instead (the pending toggle is dropped).
  let cardTapTimer = 0;
  cy.on('tap', 'node.card', (e) => {
    const id = e.target.id();
    clearTimeout(cardTapTimer);
    cardTapTimer = setTimeout(() => toggleCode(id), 240);
  });
  cy.on('dbltap', 'node', (e) => {
    clearTimeout(cardTapTimer);
    openNode(e.target.id());
  });
  cy.on('dbltap', 'edge', (e) => openEdge(e.target));
  cy.on('mouseover', 'node', (e) => { e.target.addClass('hover'); $('cy').style.cursor = 'pointer'; });
  cy.on('mouseout', 'node', (e) => { e.target.removeClass('hover'); $('cy').style.cursor = ''; });
  cy.on('mouseover', 'edge', (e) => {
    e.target.addClass('labeled');
    if (e.target.hasClass('rel')) {
      e.target.addClass('hover');
      $('cy').style.cursor = 'pointer';
    }
  });
  cy.on('mouseout', 'edge', (e) => {
    e.target.removeClass('hover');
    $('cy').style.cursor = '';
    if (!e.target.connectedNodes(':selected').length) e.target.removeClass('labeled');
  });
  cy.on('tap', (e) => { if (e.target === cy) cy.$(':selected').unselect(); });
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

    if (state.mode === 'relations') {
      body.innerHTML = renderRelationsPanel(m);
      return;
    }

    if (state.mode === 'structure') {
      body.innerHTML = renderStructurePanel(m);
      return;
    }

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
          ${ownerElement ? `<button class="wide" data-action="element" data-target="${esc(ownerElement)}">Impact · ${esc(ownerElement.split("/")[2])}</button>` : ''}
          <button class="wide" data-action="structure" data-target="${esc(m.id)}">Flow</button>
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
      <div class="section"><div class="section-title">Methods (${state.members.length}) · click for its dependencies</div>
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
        ${isFocus ? '' : '<button class="wide" data-action="focus">Impact of this</button>'}
        ${CODE_KINDS.has(m.elementKind) ? `<button class="wide" data-action="structure" data-target="${esc(m.id)}">Flow</button>` : ''}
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
    else if (action === 'element' || action === 'methodmap') send({ type: 'focus', id: button.dataset.target });
    else if (action === 'structure') send({ type: 'focus', id: button.dataset.target, view: 'structure' });
    else if (action === 'callsite') openCallSite(state.meta.get(id));
    else if (action === 'code') toggleCode(id);
    else if (action === 'copycode') copyCode(state.meta.get(id));
    else if (action === 'reladd') addRelation(id);
    else if (action === 'relremove') removeRelation(id);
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
    if (state.mode === 'relations') {
      $('statusline').textContent = state.focus
        ? [`${c.components ?? 0} components`, `${c.direct ?? 0} direct link${c.direct === 1 ? '' : 's'}`,
          `${c.inBetween ?? 0} in-between${c.inBetweenTotal > c.inBetween ? ` (of ${c.inBetweenTotal})` : ''}`,
          state.elapsed ? `${state.elapsed} ms` : '', state.source].filter(Boolean).join('  ·  ')
        : '';
      return;
    }

    if (state.mode === 'structure') {
      $('statusline').textContent = state.focus
        ? [`${c.methods ?? 0} methods`, `${state.meta.size} cards on map`, state.elapsed ? `${state.elapsed} ms` : '', state.source].filter(Boolean).join('  ·  ')
        : '';
      return;
    }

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
    if (state.mode === 'perf' || state.mode === 'models') {
      // Performance Lens and Model Dependencies keep their content; e.g. Show flow without a cross-reference database.
      toast(`${title || 'Something went wrong'}: ${(text || '').split('\n').filter(Boolean)[0] || ''}`, 'error');
      return;
    }

    $('state-empty').hidden = true;
    cy.elements().remove();
    state.meta.clear();
    clearCards();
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

      const matches = cy.nodes().filter((n) => !n.hasClass('more') && (n.data('search') || `${n.data('label')} ${n.data('owner')}`).toLowerCase().includes(q));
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
  const FINDER_HINT = 'Type a class, table, form or other element name or Class.method. Start with a dot (.methodName) to search all method names (slower).';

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
        ${item.type === 'element' ? '<span class="tag">Element</span>' : ''}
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
    // The Structure Map stays the active view when picking another element or method.
    if (state.mode === 'relations') {
      addRelation(item.id); // in Relations, picking an element adds it to the components
      return;
    }

    send({ type: 'focus', id: item.id, view: state.mode === 'structure' ? 'structure' : undefined });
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

  // ---------- performance lens ----------
  // A static, read-only review of one model (or the active project's elements): every finding shows its evidence, the
  // likely consequence, a next step and how to verify it. A trace (Xora trace CSV) adds observed timings; observed
  // activity is shown next to a finding only when the trace method resolves to the finding's method.
  const PERF_CATEGORIES = ['Index coverage', 'Loops and repeated lookups', 'Record fetch', 'Writes and transactions', 'Forms, views and queries', 'Unused code'];
  const LEVELS = ['high', 'medium', 'low'];
  const LEVEL_TEXT = { high: 'High', medium: 'Medium', low: 'Low' };
  const RULE_TEXT = {
    'index-gap': 'No index contains the predicate fields', 'index-leading-key': 'Leading index key not constrained',
    'select-in-loop': 'Select inside a loop', 'lookup-in-loop': 'Table lookup inside a loop', 'repeated-lookup': 'Repeated lookup',
    'broad-fetch': 'Broad record fetch', 'form-deep-join': 'Deep join in a form query', 'form-nested-view': 'Nested view',
    'form-startup-queries': 'Queries at form startup', 'form-unconstrained-root': 'Unconstrained root data source',
    'form-display-method': 'Grid display method queries per row', 'form-repeated-query': 'Repeated query execution',
    'missing-firstonly': 'Single-record select without firstonly', 'forupdate-unused': 'Selected forupdate, never written',
    'write-in-loop': 'Insert/update/delete row by row in a loop', 'setbased-downgrade': 'Set-based statement that runs row by row',
    'dialog-in-transaction': 'User interaction inside a transaction',
    'unused-method': 'Unused method', 'unused-class': 'Unused class', 'test-only-method': 'Used only by test code',
  };
  const GAP_TEXT = { unreadable: 'Unreadable files', unsupported: 'Unsupported patterns', metadata: 'Failed metadata resolutions', dynamic: 'Dynamic queries' };
  const CHECK_TEXT = { established: 'established', unverified: 'unverified', observed: 'observed' };
  state.perf = {
    ctx: null, result: null, trace: null, view: 'findings', scanning: false, importing: false, filter: '',
    cats: new Set(PERF_CATEGORIES), sev: new Set(LEVELS), conf: new Set(LEVELS), selected: null, gaps: null,
    hot: 'xpp', sort: 'total', showPreview: true, openTree: new Set(), openSql: new Set(), choice: '',
  };
  const ms = (v) => (v == null ? '—' : v >= 100 ? Math.round(v).toLocaleString('en-US') : v >= 10 ? v.toFixed(1) : v.toFixed(2));
  const num = (v) => (v == null ? '—' : Number(v).toLocaleString('en-US'));

  function enterPerf(view) {
    closeFinder();
    $('progress').hidden = true;
    setMode('perf');
    if (view) state.perf.view = view;
    $('crumb-title').textContent = 'Performance Lens';
    renderNotices([]);
    $('statusline').textContent = 'Static analysis of installed metadata (read-only)  ·  traces stay local';
    if (!state.perf.ctx) send({ type: 'perfInit' });
    renderPerf();
  }

  function perfModelValue(m) { return m.package + '|' + m.model; }

  function renderPerfSide() {
    const p = state.perf;
    const ctx = p.ctx;
    const project = ctx && ctx.project;
    const scope = ctx && ctx.scope;
    $('perf-project').innerHTML = !ctx ? 'Reading the installed models…'
      : project && project.name
        ? `Active project <b>${esc(project.name)}</b> (${esc(project.source || '')})<br>model <b>${esc(project.model || '(none)')}</b>${scope && scope.problem ? `<br><span class="warn">${esc(scope.problem)}</span>` : ''}`
        : `<span class="warn">${esc((scope && scope.problem) || (project && project.problem) || 'No active Dynamics 365 project.')}</span>`;

    const select = $('perf-model');
    if (ctx && select.dataset.filled !== '1') {
      const activeLabel = scope && scope.model ? `Active project's model: ${scope.model}` : 'Choose a model…';
      const custom = ctx.models.filter((m) => m.custom);
      const microsoft = ctx.models.filter((m) => !m.custom);
      const option = (m) => `<option value="${esc(perfModelValue(m))}">${esc(m.model)}${m.package !== m.model ? ` (${esc(m.package)})` : ''}${m.test ? ' · test' : ''}</option>`;
      select.innerHTML = `<option value="">${esc(activeLabel)}</option>` +
        (custom.length ? `<optgroup label="Custom models">${custom.map(option).join('')}</optgroup>` : '') +
        (microsoft.length ? `<optgroup label="Microsoft models">${microsoft.map(option).join('')}</optgroup>` : '');
      select.value = p.choice || '';
      select.dataset.filled = '1';
    }

    const hasProject = !!(project && project.name && project.model);
    $('perf-scope-project').disabled = !hasProject;
    $('perf-scope-project').closest('label').classList.toggle('disabled', !hasProject);
    if (!hasProject && $('perf-scope-project').checked) $('perf-scope-model').checked = true;
    const chosen = select.value ? select.value.split('|') : null;
    const target = chosen ? chosen[1] : scope && scope.model;
    const projectOnly = $('perf-scope-project').checked;
    const lookFor = $('perf-opt-rules').checked || $('perf-opt-unused').checked;
    const note = $('perf-scope-note');
    note.classList.toggle('warn', (!target && !!ctx) || !lookFor);
    note.textContent = !ctx ? '' : !target ? 'Select a model to scan.' : !lookFor ? 'Choose what to look for below.'
      : (projectOnly ? `Scans the ${num(project.elements)} elements of project ${project.name} in model ${project.model}; other code in the model is not reviewed.`
        : `Scans all code and forms of model ${target}${chosen ? ` (package ${chosen[0]})` : ''}, including its extensions of standard elements. Standard metadata is read to resolve tables, indexes, views and queries.`) +
        ($('perf-opt-unused').checked ? ' Unused code is checked against the cross-reference database (as of the last build with cross-references).' : '');
    $('perf-scan').disabled = p.scanning || !ctx || (!target && !projectOnly) || !lookFor;
    $('perf-cancel').hidden = !p.scanning;
    $('perf-view-findings').classList.toggle('on', p.view === 'findings');
    $('perf-view-trace').classList.toggle('on', p.view === 'trace');
    $('perf-filters').hidden = p.view !== 'findings';
    renderPerfChips();
    renderPerfCoverage();
  }

  function renderPerfChips() {
    const p = state.perf;
    const findings = (p.result && p.result.findings) || [];
    const count = (key, value) => findings.filter((f) => f[key] === value).length;
    $('perf-cat').innerHTML = PERF_CATEGORIES.map((c) => `<button data-chip="cats" data-v="${esc(c)}" class="${p.cats.has(c) ? 'on' : ''}">${esc(c)}<span class="n">${count('category', c)}</span></button>`).join('');
    $('perf-sev').innerHTML = LEVELS.map((l) => `<button data-chip="sev" data-v="${l}" class="${p.sev.has(l) ? 'on' : ''}" title="Severity: how much it may cost if real">Severity ${LEVEL_TEXT[l]}<span class="n">${count('severity', l)}</span></button>`).join('');
    $('perf-conf').innerHTML = LEVELS.map((l) => `<button data-chip="conf" data-v="${l}" class="${p.conf.has(l) ? 'on' : ''}" title="Confidence: how sure the scanner is that the pattern is there">Confidence ${LEVEL_TEXT[l]}<span class="n">${count('confidence', l)}</span></button>`).join('');
    const previews = findings.filter((f) => f.preview).length;
    $('perf-preview').innerHTML = `<button data-chip="preview" class="${p.showPreview ? 'on' : ''}" title="Preview rules are heuristics with weaker evidence (code can change what runs at form startup; callers can add dynamic links)">Include preview rules<span class="n">${previews}</span></button>`;
  }

  function renderPerfCoverage() {
    const r = state.perf.result;
    const box = $('perf-coverage');
    if (!r || r.error) {
      box.innerHTML = '';
      return;
    }

    const kinds = Object.keys(GAP_TEXT).map((k) => [k, (r.gaps || []).filter((g) => g.kind === k).length]);
    const u = r.unused;
    const unusedBlock = !u ? ''
      : !u.available ? `<div class="perf-label" style="margin-top:10px">Unused code</div><div class="perf-scope-note warn">${esc(u.problem || 'Not checked.')}</div>`
        : `<div class="perf-label" style="margin-top:10px">Unused code</div><div class="cov">
          <span>Classes and tables</span><b>${num(u.elements)}</b>
          <span>Methods checked</span><b>${num(u.methods)}</b>
          <span title="Unused classes and methods, and methods used only by tests${u.found > (r.findings || []).filter((f) => f.category === 'Unused code').length ? '; the list shows the most certain first' : ''}">Found</span><b>${num(u.found)}</b>
          <span title="${esc((u.excludedBy || []).map((x) => `${x.reason}: ${x.count}`).join('\n'))}">Left out (framework can call them)</span><b>${num(u.excluded)}</b>
          ${(u.excludedBy || []).map((x) => `<span class="sub">· ${esc(x.reason)}</span><b class="sub">${num(x.count)}</b>`).join('')}
        </div>`;
    box.innerHTML = `<div class="perf-label">Coverage</div><div class="cov">
      <span>Files scanned</span><b>${num(r.files)}</b>
      ${r.rules !== false ? `<span>Methods</span><b>${num(r.methods)}</b>
      <span>Selects analysed</span><b>${num(r.selectsAnalyzed)} / ${num(r.selects)}</b>
      <span>Forms</span><b>${num(r.forms)}</b>
      ${kinds.map(([k, n]) => `<span>${n ? `<a data-gaps="${k}">${esc(GAP_TEXT[k])}</a>` : esc(GAP_TEXT[k])}</span><b class="${n && k !== 'dynamic' ? 'warn' : ''}">${num(n)}</b>`).join('')}
      ${r.gapsOmitted ? `<span class="warn">Gaps not listed</span><b class="warn">${num(r.gapsOmitted)}</b>` : ''}` : ''}
    </div>${unusedBlock}`;
  }

  function perfVisible() {
    const p = state.perf;
    const q = p.filter.toLowerCase();
    return ((p.result && p.result.findings) || []).filter((f) => p.cats.has(f.category) && p.sev.has(f.severity) && p.conf.has(f.confidence) && (p.showPreview || !f.preview) &&
      (!q || [f.title, f.elementName, f.method, f.rule, (f.evidence || []).join(' ')].join(' ').toLowerCase().includes(q)));
  }

  const findingWhere = (f) => {
    const method = f.method ? shortMethod(f.method) : f.extension || f.elementName;
    return `${method}${f.line ? `, line ${f.line}` : ''}`;
  };

  function shortMethod(id) {
    const parts = (id || '').split('/').filter(Boolean);
    if (parts.length < 4) return parts[1] || id;
    const owner = parts.length > 4 ? `${parts[1]} › ${parts[parts.length - 3]}` : parts[1];
    return `${owner}.${parts[parts.length - 1]}`;
  }

  function renderPerf() {
    if (state.mode !== 'perf') return;
    const t = state.perf.trace;
    const exec = state.perf.view === 'trace' && !!t && !t.error && !!t.explorer && state.perf.hot === 'exec';
    $('perf').classList.toggle('exec-wide', exec);
    $('perf-body').classList.toggle('exec-mode', exec);
    if (!exec && window.XoraTrace) window.XoraTrace.unmount();
    renderPerfSide();
    if (state.perf.view === 'trace') renderTrace();
    else renderFindings();
  }

  function perfIntro() {
    return `<div class="perf-intro"><h3>Review a model before it reaches production</h3>
      Confirm the scope on the left and choose <b>Scan</b>. Xora reads the model's X++ and form metadata (read-only, no runtime trace needed) and reports:
      <ul>
        <li><b>Index coverage</b> of static selects in find/exist and other methods: predicate fields against the ordered keys of declared table and table-extension indexes.</li>
        <li><b>Selects and table lookups inside loops</b>, repeated lookups, broad record fetches, single-record selects without firstonly and forupdate selects that never write.</li>
        <li><b>Writes and transactions</b>: insert/update/delete row by row in a loop, set-based statements the platform runs row by row (overridden insert/update/delete), and dialogs inside a transaction.</li>
        <li><b>Form, view and query structure</b>: the path form → data source → view/query → tables, deep joins, nested views, startup queries and grid display methods that query per row.</li>
        <li><b>Unused code</b> (tick it under Look for; needs the cross-reference database): methods and classes nothing references, and methods used only by tests. Overrides, interface implementations, Chain of Command wrappers, event handlers and other attributed methods, and kernel entry points are left out.</li>
      </ul>
      Each finding has its evidence, a likely consequence, a next step and how to verify it. Severity (cost if real) and confidence (how sure the pattern is there) are separate.
      What the scanner cannot understand (dynamic queries, OR conditions, missing metadata) is listed under Coverage, never guessed.
      Use <b>Trace</b> to import observed timings.</div>`;
  }

  function renderFindings() {
    const p = state.perf;
    const r = p.result;
    if (!r) {
      $('perf-head').innerHTML = '<div class="line1"><span class="title">Findings</span></div>';
      $('perf-body').innerHTML = p.scanning ? '<div class="empty">Scanning…</div>' : perfIntro();
      return;
    }

    if (r.error) {
      $('perf-head').innerHTML = '<div class="line1"><span class="title">Findings</span></div>';
      $('perf-body').innerHTML = `<div class="empty">${esc(r.error)}${r.needsModel ? '<br><br>Choose a model in the list on the left, then Scan.' : ''}</div>`;
      return;
    }

    const visible = perfVisible();
    const all = r.findings || [];
    $('perf-head').innerHTML = `
      <div class="line1"><span class="k">${r.projectOnly ? 'project' : 'model'}</span><span class="title">${esc(r.scopeText)}</span></div>
      <div class="imp-sum">
        <span class="stat"><b>${num(all.length)}${r.truncated ? '+' : ''}</b>findings</span>
        <span class="stat"><b style="color:var(--error)">${num(all.filter((f) => f.severity === 'high').length)}</b>high severity</span>
        <span class="stat"><b>${num(all.filter((f) => f.confidence === 'high').length)}</b>high confidence</span>
        ${all.some((f) => f.observed) ? `<span class="stat"><b style="color:var(--handler)">${num(all.filter((f) => f.observed).length)}</b>observed in trace</span>` : ''}
        <span class="stat"><b>${num(r.elapsedMs)}</b>ms</span>
      </div>
      <div class="imp-tools">
        <button data-perf="copy" title="Copy the filtered findings as Markdown (for a pull request or team discussion)">Copy report (Markdown)</button>
        <button data-perf="gaps" class="${p.gaps ? 'on' : ''}" title="Where coverage is partial">Coverage gaps · ${num((r.gaps || []).length)}</button>
        <span class="grow"></span>
        <span class="hist-title">${visible.length === all.length ? '' : `${num(visible.length)} of ${num(all.length)} shown`}</span>
      </div>`;

    if (p.gaps) {
      renderGaps();
      return;
    }

    if (r.cancelled) {
      renderNotices([{ level: 'warning', text: 'The scan was cancelled; the findings cover only the files scanned before that.' }]);
    } else if (r.unused && !r.unused.available) {
      renderNotices([{ level: 'warning', text: 'Unused code was not checked: ' + (r.unused.problem || 'the cross-reference database is unavailable.') }]);
    }

    if (!all.length) {
      $('perf-body').innerHTML = `<div class="empty">No findings in ${esc(r.scopeText)}.<br>Check Coverage on the left for what could not be analysed.</div>`;
      return;
    }

    if (!visible.length) {
      $('perf-body').innerHTML = '<div class="empty">No finding matches the filters.</div>';
      return;
    }

    let html = '';
    for (const category of PERF_CATEGORIES) {
      const list = visible.filter((f) => f.category === category);
      if (!list.length) continue;
      html += `<h4>${esc(category)} · ${list.length}</h4><ul class="imp-list perf-list">${list.slice(0, 400).map(findingRow).join('')}</ul>`;
      if (list.length > 400) html += `<div class="empty">${list.length - 400} more — narrow the filters to see them.</div>`;
    }

    $('perf-body').innerHTML = html + `<div class="imp-foot">Static analysis of installed metadata: findings are candidates to investigate, not proof of slowness.
      Declared index coverage comes from table and table-extension metadata; whether an index exists physically and whether SQL Server uses it is unverified until a plan or trace shows it.
      ${r.unused && r.unused.available ? 'Unused code reflects the cross-reference database at the last build with cross-references; calls made by name at runtime and callers in models not installed here are not visible. ' : ''}Xora never changes code, metadata or the database.</div>`;
  }

  function findingRow(f) {
    const active = state.perf.selected === f.id;
    return `<li class="row${active ? ' active' : ''}" data-fid="${esc(f.id)}"><span class="sev ${f.severity}" title="Severity">${LEVEL_TEXT[f.severity]}</span>
      <span class="nm">${esc(f.title)}</span>
      <span class="meta">${f.preview ? '<span class="pv" title="Preview rule: a heuristic with weaker evidence">Preview</span>' : ''}${f.observed ? '<span class="obs" title="Observed in the imported trace">● trace</span>' : ''}<span class="conf ${f.confidence}" title="Confidence">${LEVEL_TEXT[f.confidence]} confidence</span></span>
      <span class="sub">${esc(RULE_TEXT[f.rule] || f.rule)} · ${esc(findingWhere(f))}${f.extension ? ` · extension ${esc(f.extension)}` : ''} · ${esc(f.model)}</span>
      ${active ? findingDetail(f) : ''}</li>`;
  }

  function findingDetail(f) {
    const list = (items) => `<ul>${items.map((x) => `<li>${esc(x)}</li>`).join('')}</ul>`;
    const designer = f.extension ? '/FormExtensions/' + f.extension : f.element;
    const designerLabel = /^\/Classes\//.test(designer || '') ? 'Open class' : 'Open designer';
    return `<div class="perf-detail">
      ${f.preview ? '<div class="pvnote">Preview rule: a heuristic with weaker evidence than the other rules. Treat it as a pointer for review and confirm with a trace before acting.</div>' : ''}<h5>Evidence</h5>${list(f.evidence || [])}
      ${f.path && f.path.length ? `<h5>Query path</h5><pre class="path">${esc(f.path.join('\n'))}</pre>` : ''}
      ${f.closestIndexes && f.closestIndexes.length ? `<h5>Closest declared indexes</h5>${list(f.closestIndexes)}` : ''}
      ${f.candidateKey ? `<h5>Candidate key order to evaluate</h5><div>${esc(f.candidateKey)}</div>` : ''}
      <h5>Likely consequence</h5><div>${esc(f.consequence)}</div>
      <h5>Next step</h5><div>${esc(f.next)}</div>
      <h5>How to verify</h5><div>${esc(f.validation)}</div>
      ${f.checks && f.checks.length ? `<h5>What is established</h5><div class="checks">${f.checks.map((c) => `<span>${esc(c.aspect)}</span><span class="st ${c.status}">${esc(CHECK_TEXT[c.status] || c.status)}</span><span>${esc(c.text)}</span>`).join('')}</div>` : ''}
      ${f.observed ? `<h5>Observed in the trace</h5><div class="observed"><b>${esc(f.observed.name)}</b>: ${num(f.observed.count)} calls, ${ms(f.observed.totalMs)} ms total, ${ms(f.observed.avgMs)} ms average${f.observed.maxMs != null ? `, ${ms(f.observed.maxMs)} ms max` : ''}.
        This shows the method ran and how long it took (inclusive); it does not show that this finding is the cause or that a fix would help.</div>` : ''}
      <div class="buttons">
        ${f.method ? '<button data-fact="source" title="Open the X++ source at this line (Enter)">Open source</button>' : ''}
        ${designer ? `<button data-fact="designer">${designerLabel}</button>` : ''}
        ${f.method ? '<button data-fact="flow" title="Open the Flow of this method (needs the cross-reference database)">Show flow</button>' : ''}
        <button data-fact="copy">Copy as Markdown</button>
      </div></div>`;
  }

  function renderGaps() {
    const r = state.perf.result;
    const kind = state.perf.gaps;
    const gaps = (r.gaps || []).filter((g) => kind === 'all' || g.kind === kind);
    const tabs = ['all', ...Object.keys(GAP_TEXT)].map((k) => `<button data-gapkind="${k}" class="${k === kind ? 'on' : ''}">${k === 'all' ? 'All' : esc(GAP_TEXT[k])} · ${(r.gaps || []).filter((g) => k === 'all' || g.kind === k).length}</button>`).join('');
    $('perf-body').innerHTML = `<div class="chips" style="margin:4px 0 10px">${tabs}</div>
      <div class="note" style="font-size:11px;color:var(--text-muted);margin-bottom:8px">Where the scan could not see everything. These are not findings; they show where coverage is partial.</div>
      <ul class="gap-list">${gaps.slice(0, 1000).map((g) => `<li><span class="k">${esc(g.kind)}</span><span>${g.method || g.element ? `<a data-gopen="${esc(g.method || g.element)}" data-goff="${g.line || ''}">${esc(g.method ? shortMethod(g.method) : g.element)}${g.line ? `, line ${g.line}` : ''}</a> — ` : ''}${esc(g.detail)}</span></li>`).join('')}</ul>`;
  }

  function findingMarkdown(f) {
    const lines = [`### [${LEVEL_TEXT[f.severity]} severity · ${LEVEL_TEXT[f.confidence]} confidence] ${f.title}`, '',
      `- **Rule:** ${RULE_TEXT[f.rule] || f.rule} (\`${f.rule}\`, ${f.category})${f.preview ? ' — preview rule (heuristic, weaker evidence)' : ''}`,
      `- **Where:** \`${findingWhere(f)}\`${f.extension ? ` (extension \`${f.extension}\`)` : ''}, model ${f.model}`,
      '- **Evidence:**', ...(f.evidence || []).map((e) => `  - ${e}`)];
    if (f.path && f.path.length) lines.push('- **Query path:**', '', '  ```', ...f.path.map((x) => '  ' + x), '  ```', '');
    if (f.closestIndexes && f.closestIndexes.length) lines.push(`- **Closest declared indexes:** ${f.closestIndexes.join('; ')}`);
    if (f.candidateKey) lines.push(`- **Candidate key order to evaluate:** ${f.candidateKey}`);
    lines.push(`- **Likely consequence:** ${f.consequence}`, `- **Next step:** ${f.next}`, `- **How to verify:** ${f.validation}`);
    if (f.checks && f.checks.length) lines.push(`- **Established / unverified:** ${f.checks.map((c) => `${c.aspect}: ${c.status}`).join('; ')}`);
    if (f.observed) lines.push(`- **Observed in trace:** ${f.observed.name}: ${f.observed.count} calls, ${ms(f.observed.totalMs)} ms total, ${ms(f.observed.avgMs)} ms avg (activity only, not proof of cause)`);
    return lines.join('\n');
  }

  function copyPerfReport() {
    const r = state.perf.result;
    const visible = perfVisible();
    const p = state.perf;
    const u = r.unused;
    const header = [`# Performance Lens: ${r.scopeText}`, '',
      (r.rules !== false
        ? `Static review by Xora of installed metadata (${num(r.files)} files, ${num(r.methods)} methods, ${num(r.selectsAnalyzed)}/${num(r.selects)} selects analysed, ${num(r.forms)} forms). ` +
          'Findings are candidates for investigation; physical index presence and optimizer usage are unverified unless a trace or plan shows them.'
        : `Unused-code review by Xora (${num(r.files)} files).`) +
      (u ? (u.available
        ? ` Unused code: ${num(u.methods)} methods of ${num(u.elements)} classes and tables checked against the cross-reference database; ${num(u.excluded)} left out because the framework can call them (overrides, CoC wrappers, attributes, kernel methods). Calls by name at runtime are not visible.`
        : ` Unused code not checked: ${u.problem}`) : ''),
      `Filters: ${[...p.cats].join(', ')}; severity ${[...p.sev].join('/')}; confidence ${[...p.conf].join('/')}${p.filter ? `; text "${p.filter}"` : ''}. ${visible.length} of ${(r.findings || []).length} findings.`, ''];
    copyText(header.concat(visible.map(findingMarkdown).join('\n\n')).join('\n'), `Copied ${visible.length} finding${visible.length === 1 ? '' : 's'} as Markdown`);
  }

  function openFinding(f, what) {
    if (!f) return;
    if (what === 'designer') send({ type: 'open', id: f.extension ? '/FormExtensions/' + f.extension : f.element, module: f.package || undefined });
    else if (what === 'flow') send({ type: 'focus', id: f.method, view: 'structure' });
    else if (what === 'copy') copyText(findingMarkdown(f), 'Copied the finding as Markdown');
    else if (f.method) send({ type: 'open', id: f.method, module: f.package || undefined, lineOffset: f.lineOffset > 0 ? f.lineOffset : undefined });
    else send({ type: 'open', id: f.extension ? '/FormExtensions/' + f.extension : f.element, module: f.package || undefined });
  }

  function selectFinding(id, toggle) {
    const p = state.perf;
    p.selected = toggle && p.selected === id ? null : id;
    renderFindings();
    const row = $('perf-body').querySelector('li.row.active');
    if (row) row.scrollIntoView({ block: 'nearest' });
  }

  function moveFinding(delta) {
    const rows = [...$('perf-body').querySelectorAll('li.row')];
    if (!rows.length) return;
    const index = rows.findIndex((r) => r.classList.contains('active'));
    const next = rows[Math.max(0, Math.min(rows.length - 1, index < 0 ? 0 : index + delta))];
    if (next) selectFinding(next.dataset.fid, false);
  }

  const findingById = (id) => ((state.perf.result && state.perf.result.findings) || []).find((f) => f.id === id);

  function startScan() {
    const p = state.perf;
    const chosen = $('perf-model').value ? $('perf-model').value.split('|') : null;
    p.scanning = true;
    p.selected = null;
    p.gaps = null;
    p.view = 'findings';
    send({
      type: 'perfScan', package: chosen ? chosen[0] : undefined, model: chosen ? chosen[1] : undefined, projectOnly: $('perf-scope-project').checked,
      rules: $('perf-opt-rules').checked, unused: $('perf-opt-unused').checked,
    });
    $('perf-progress').hidden = false;
    $('perf-bar').style.width = '0%';
    $('perf-progress-text').textContent = 'Starting…';
    renderPerf();
  }

  function applyPerfProgress(msg) {
    const p = state.perf;
    p.scanning = true;
    $('perf-progress').hidden = false;
    const pct = msg.total ? Math.round((msg.done / msg.total) * 100) : 0;
    $('perf-bar').style.width = pct + '%';
    $('perf-progress-text').textContent = msg.phase === 'cross-references'
      ? `Checking references in the cross-reference database… ${pct}%`
      : msg.total ? `${num(msg.done)} / ${num(msg.total)} files${msg.current ? ' · ' + msg.current : ''}` : 'Collecting files…';
    $('perf-scan').disabled = true;
    $('perf-cancel').hidden = false;
  }

  function applyPerfResult(msg) {
    const p = state.perf;
    p.scanning = false;
    p.result = msg;
    p.selected = null;
    $('perf-progress').hidden = true;
    if (msg.scope && msg.scope.model && !msg.error) {
      // The scope controls follow the result on screen (also when a command started the scan).
      p.choice = msg.scope.source === 'explicit' ? msg.scope.package + '|' + msg.scope.model : '';
      if ($('perf-model').dataset.filled === '1') $('perf-model').value = p.choice;
      $('perf-scope-project').checked = !!msg.projectOnly;
      $('perf-scope-model').checked = !msg.projectOnly;
      $('perf-opt-rules').checked = msg.rules !== false;
      $('perf-opt-unused').checked = !!msg.unused;
    }
    if (msg.scope && msg.scope.model && !msg.error && p.ctx) {
      $('statusline').textContent = `${msg.scopeText}  ·  ${num((msg.findings || []).length)} findings  ·  ${num(msg.elapsedMs)} ms  ·  static analysis (read-only)`;
    }

    if (state.mode !== 'perf') enterPerf('findings');
    else renderPerf();
  }

  // ----- trace -----
  function renderTrace() {
    const p = state.perf;
    const t = p.trace;
    const exec = !!t && !t.error && !!t.explorer && p.hot === 'exec';
    $('perf').classList.toggle('exec-wide', exec);
    $('perf-body').classList.toggle('exec-mode', exec);
    if (!exec && window.XoraTrace) window.XoraTrace.unmount();
    const tools = `<div class="imp-tools">
        <button data-trace="import" class="primary" title="Import a D365 F&amp;O trace (.etl) or a Xora trace CSV. Processed locally; never uploaded.">Import trace…</button>
        <button data-trace="sample" title="Import the bundled, sanitized sample">Open sample</button>
        ${p.importing ? '<button data-trace="cancel">Cancel</button>' : ''}
        <span class="grow"></span>
        ${t && !t.error ? `<span class="hist-title">${esc(t.file)}</span>` : ''}
      </div>`;
    if (!t || t.error) {
      $('perf-head').innerHTML = `<div class="line1"><span class="title">Trace</span><span class="pv" title="The Trace Parser native export format could not be verified; Xora imports a documented CSV">Preview</span></div>${tools}`;
      $('perf-body').innerHTML = (t && t.error ? `<div class="notice error" style="position:static;transform:none;margin:8px 0">${esc(t.file ? t.file + ': ' : '')}${esc(t.error)}</div>` : '') +
        (p.importing ? '<div class="empty">Importing…</div>' : traceIntro());
      return;
    }

    const resolved = t.xpp.filter((h) => h.resolution && h.resolution.status === 'resolved').length;
    const ambiguous = t.xpp.filter((h) => h.resolution && h.resolution.status === 'ambiguous').length;
    if (t.explorer) {
      $('perf-head').innerHTML = `<div class="line1"><span class="k">${esc(t.format)}</span><span class="title">${esc(t.file)}</span>
          <span class="imp-sum inline"><span class="stat"><b>${num(t.events)}</b>calls and statements</span><span class="stat"><b>${num(t.xppTotal)}</b>methods · ${resolved} in local source</span>
          ${state.perf.result && !state.perf.result.error ? `<span class="stat"><b style="color:var(--handler)">${num(t.matched)}</b>findings matched</span>` : ''}</span></div>
        <div class="seg exec">
          <button data-hot="exec" class="${p.hot === 'exec' ? 'on' : ''}" title="Every call and statement in execution order, with values">Execution tree</button>
          <button data-hot="xpp" class="${p.hot === 'xpp' ? 'on' : ''}">X++ hotspots · ${num(t.xppTotal)}</button>
          <button data-hot="sql" class="${p.hot === 'sql' ? 'on' : ''}">SQL hotspots · ${num(t.sqlTotal)}</button>
          <span class="grow"></span><div class="imp-tools inline">
            <button data-trace="import" title="Import another trace (.etl or Xora trace CSV). Processed locally; never uploaded.">Import trace…</button>
            ${p.importing ? '<button data-trace="cancel">Cancel</button>' : ''}</div>
        </div>`;
      if (exec) {
        window.XoraTrace.render($('perf-body'));
        return;
      }
    } else {
      $('perf-head').innerHTML = `<div class="line1"><span class="k">${esc(t.format)}</span><span class="pv" title="The Trace Parser native export format could not be verified; Xora imports a documented CSV">Preview</span><span class="title">${esc(t.file)}${t.sample ? ' (sample)' : ''}</span></div>
      <div class="imp-sum">
        <span class="stat"><b>${num(t.rows)}</b>rows${t.skipped ? ` (${num(t.skipped)} skipped)` : ''}</span>
        <span class="stat"><b>${num(t.events)}</b>${t.preAggregated ? 'calls in pre-aggregated rows' : 'individual events'}</span>
        <span class="stat"><b>${num(t.xppTotal)}</b>X++ methods · ${resolved} resolved${ambiguous ? `, ${ambiguous} ambiguous` : ''}</span>
        <span class="stat"><b>${num(t.sqlTotal)}</b>SQL statements · ${ms(t.totalSqlMs)} ms</span>
        ${state.perf.result && !state.perf.result.error ? `<span class="stat"><b style="color:var(--handler)">${num(t.matched)}</b>findings matched</span>` : ''}
      </div>${tools}
      <div class="seg">
        <button data-hot="xpp" class="${p.hot === 'xpp' ? 'on' : ''}">X++ hotspots · ${num(t.xppTotal)}</button>
        <button data-hot="sql" class="${p.hot === 'sql' ? 'on' : ''}">SQL hotspots · ${num(t.sqlTotal)}</button>
        <button data-hot="tree" class="${p.hot === 'tree' ? 'on' : ''}">Call tree</button>
      </div>`;
    }

    const units = `<div class="imp-foot" style="margin:0 0 10px">Durations in milliseconds. ${esc((t.units || []).join('; '))}.
      ${t.preAggregated ? 'Rows are pre-aggregated: durations are totals over Count calls; average = total ÷ count; max only where the file has a Max column.' : 'Each row is one event: count = events with the same name; total and max are over those events; average = total ÷ count.'}
      Total is inclusive (includes called methods and SQL)${t.hasExclusive ? '; Excl. is exclusive time' : '; the file has no exclusive column'}. Trace content stays on this machine.</div>` +
      (t.warnings && t.warnings.length ? `<div class="notice warning" style="position:static;transform:none;margin:0 0 10px"><span>${t.warnings.slice(0, 6).map(esc).join('<br>')}${t.warnings.length > 6 ? `<br>… ${t.warnings.length - 6} more` : ''}</span></div>` : '');
    if (p.hot === 'tree') {
      $('perf-body').innerHTML = units + (t.callTree && t.callTree.length ? `<ul class="tree root">${t.callTree.map((n, i) => treeNode(n, 't' + i)).join('')}</ul>` : `<div class="empty">${esc(t.callTreeNote || 'No call tree.')}</div>`);
      return;
    }

    const list = (p.hot === 'xpp' ? t.xpp : t.sql).slice().sort((a, b) => (p.sort === 'count' ? b.count - a.count : b.totalMs - a.totalMs));
    const sortHead = (key, label) => `<th class="sort${p.sort === key ? ' on' : ''}" data-sort="${key}" title="Sort by ${label.toLowerCase()}">${label}${p.sort === key ? ' ▾' : ''}</th>`;
    const head = `<tr><th class="l">${p.hot === 'xpp' ? 'X++ method (as in the trace)' : 'SQL statement'}</th>${sortHead('count', 'Count')}${sortHead('total', 'Total ms')}<th>Avg ms</th><th>Max ms</th>${t.hasExclusive ? '<th>Excl. ms</th>' : ''}</tr>`;
    const rows = list.map((h, i) => {
      const r = p.hot === 'xpp' ? h.resolution : h.callerResolution;
      const res = r ? `<span class="res ${r.status}" title="${esc(r.status === 'resolved' ? r.method : r.status === 'ambiguous' ? 'Candidates: ' + (r.candidates || []).join(', ') : r.reason || '')}">${esc(r.status)}</span>` : '';
      const acts = r && r.status === 'resolved' ? `<span class="acts"><button data-hopen="${esc(r.method)}">Open</button><button data-hflow="${esc(r.method)}">Show flow</button></span>` : '';
      const label = p.hot === 'xpp'
        ? `<span class="nm">${esc(h.name)}</span>${res}${acts}`
        : `<span class="sql" data-sql="${i}">${esc(h.name)}</span>${h.callers && h.callers.length ? `<span class="sub">Called from ${esc(h.callers.join(', '))}${res}${acts}</span>` : '<span class="sub">Caller not in the input</span>'}`;
      return `<tr class="${p.openSql.has(i) && p.hot === 'sql' ? 'open' : ''}"><td class="l">${label}</td><td>${num(h.count)}</td><td>${ms(h.totalMs)}</td><td>${ms(h.avgMs)}</td><td>${ms(h.maxMs)}</td>${t.hasExclusive ? `<td>${ms(h.exclusiveMs)}</td>` : ''}</tr>`;
    }).join('');
    const total = p.hot === 'xpp' ? t.xppTotal : t.sqlTotal;
    $('perf-body').innerHTML = units + `<table class="hot">${head}${rows}</table>${total > list.length ? `<div class="empty">Showing the top ${list.length} of ${num(total)}.</div>` : ''}`;
  }

  function treeNode(n, key) {
    const open = state.perf.openTree.has(key);
    const kids = n.children || [];
    return `<li><div class="tn" data-tree="${key}" ${n.method ? `data-tmethod="${esc(n.method)}"` : ''}>
      <span class="chev">${kids.length ? (open ? '▾' : '▸') : ''}</span>
      <span class="nm ${n.kind === 'SQL' ? 'sqlk' : ''}">${n.kind === 'SQL' ? 'SQL ' : ''}${esc(n.name.length > 160 ? n.name.slice(0, 159) + '…' : n.name)}</span>
      <span class="t">${n.count > 1 ? `${num(n.count)}× · ` : ''}${ms(n.inclusiveMs)} ms${n.exclusiveMs != null ? ` (excl. ${ms(n.exclusiveMs)})` : ''}</span></div>
      ${open && kids.length ? `<ul class="tree">${kids.map((c, i) => treeNode(c, key + '.' + i)).join('')}${n.more ? `<li class="empty">+${n.more} more</li>` : ''}</ul>` : ''}</li>`;
  }

  function traceIntro() {
    return `<div class="perf-intro"><h3>Import a runtime trace <span class="pv">Preview</span></h3>
      Static findings say what <i>can</i> be slow; a trace shows what <i>was</i> slow. Xora imports <b>Xora trace CSV v1</b>: UTF-8, comma-separated, one header row.
      <ul>
        <li>Required columns: <b>Type</b> (<code>X++</code> or <code>SQL</code>), <b>Name</b> (method such as <code>CustTable::find</code>, or the SQL text) and <b>InclusiveMs</b> (or InclusiveUs, DurationMs, DurationUs).</li>
        <li>Optional: <b>ExclusiveMs</b>, <b>MaxMs</b>, <b>Count</b> (rows are then pre-aggregated), <b>Statement</b>, <b>Caller</b> (X++ method that ran a SQL row), <b>CallId</b> and <b>ParentId</b> (call tree).</li>
      </ul>
      Prepare it from Trace Parser (copy or export the X++ and SQL grids and keep these columns) or from any tool that can produce them. See the Xora README for details.
      Use <b>Open sample</b> to see the format. The file is read locally and never sent anywhere.</div>`;
  }

  function applyTraceResult(msg) {
    const p = state.perf;
    p.importing = false;
    p.trace = msg;
    p.openTree = new Set(msg.callTree && msg.callTree.length ? ['t0'] : []);
    p.openSql = new Set();
    p.view = 'trace';
    if (msg.explorer) p.hot = 'exec';
    else if (p.hot === 'exec') p.hot = 'xpp';
    if (state.mode !== 'perf') enterPerf('trace');
    else renderPerf();
  }

  function applyPerfObserved(msg) {
    const findings = (state.perf.result && state.perf.result.findings) || [];
    for (const f of findings) f.observed = (msg.observed || {})[f.id] || null;
    if (state.perf.view === 'findings') renderPerf();
  }

  $('perf-scan').addEventListener('click', startScan);
  $('perf-cancel').addEventListener('click', () => send({ type: 'perfCancel' }));
  $('perf-model').addEventListener('change', () => { state.perf.choice = $('perf-model').value; if ($('perf-model').value) $('perf-scope-model').checked = true; renderPerfSide(); });
  $('perf-scope-model').addEventListener('change', renderPerfSide);
  $('perf-opt-rules').addEventListener('change', renderPerfSide);
  $('perf-opt-unused').addEventListener('change', renderPerfSide);
  $('perf-scope-project').addEventListener('change', () => { $('perf-model').value = ''; state.perf.choice = ''; renderPerfSide(); });
  $('perf-view-findings').addEventListener('click', () => { state.perf.view = 'findings'; renderPerf(); });
  $('perf-view-trace').addEventListener('click', () => { state.perf.view = 'trace'; renderPerf(); });
  $('perf-filter').addEventListener('input', () => { state.perf.filter = $('perf-filter').value.trim(); renderFindings(); });
  $('perf-side').addEventListener('click', (e) => {
    const chip = e.target.closest('button[data-chip]');
    if (chip && chip.dataset.chip === 'preview') {
      state.perf.showPreview = !state.perf.showPreview;
      renderPerfChips();
      renderFindings();
      return;
    }

    if (chip) {
      const set = state.perf[chip.dataset.chip];
      if (set.has(chip.dataset.v)) set.delete(chip.dataset.v); else set.add(chip.dataset.v);
      renderPerfChips();
      renderFindings();
      return;
    }

    const gaps = e.target.closest('a[data-gaps]');
    if (gaps) {
      state.perf.view = 'findings';
      state.perf.gaps = gaps.dataset.gaps;
      renderPerf();
    }
  });
  $('perf-head').addEventListener('click', (e) => {
    const b = e.target.closest('button');
    if (!b) return;
    const p = state.perf;
    if (b.dataset.perf === 'copy') copyPerfReport();
    else if (b.dataset.perf === 'gaps') { p.gaps = p.gaps ? null : 'all'; renderFindings(); }
    else if (b.dataset.trace === 'import' || b.dataset.trace === 'sample') { p.importing = true; send({ type: 'traceImport', sample: b.dataset.trace === 'sample' }); renderTrace(); }
    else if (b.dataset.trace === 'cancel') send({ type: 'traceCancel' });
    else if (b.dataset.hot) { p.hot = b.dataset.hot; renderTrace(); }
  });
  $('perf-body').addEventListener('click', (e) => {
    const p = state.perf;
    const gapKind = e.target.closest('button[data-gapkind]');
    if (gapKind) { p.gaps = gapKind.dataset.gapkind; renderFindings(); return; }
    const gapOpen = e.target.closest('a[data-gopen]');
    if (gapOpen) { send({ type: 'open', id: gapOpen.dataset.gopen }); return; }
    const sort = e.target.closest('th[data-sort]');
    if (sort) { p.sort = sort.dataset.sort; renderTrace(); return; }
    const hopen = e.target.closest('button[data-hopen]');
    if (hopen) { send({ type: 'open', id: hopen.dataset.hopen }); return; }
    const hflow = e.target.closest('button[data-hflow]');
    if (hflow) { send({ type: 'focus', id: hflow.dataset.hflow, view: 'structure' }); return; }
    const sql = e.target.closest('[data-sql]');
    if (sql) { const i = Number(sql.dataset.sql); if (p.openSql.has(i)) p.openSql.delete(i); else p.openSql.add(i); renderTrace(); return; }
    const tree = e.target.closest('.tn[data-tree]');
    if (tree) {
      if (e.detail > 1 && tree.dataset.tmethod) { send({ type: 'open', id: tree.dataset.tmethod }); return; }
      if (p.openTree.has(tree.dataset.tree)) p.openTree.delete(tree.dataset.tree); else p.openTree.add(tree.dataset.tree);
      renderTrace();
      return;
    }

    const act = e.target.closest('button[data-fact]');
    if (act) { openFinding(findingById(p.selected), act.dataset.fact); return; }
    if (e.target.closest('.perf-detail')) return;
    const row = e.target.closest('li.row[data-fid]');
    if (row) selectFinding(row.dataset.fid, true);
  });
  $('perf-body').addEventListener('dblclick', (e) => {
    const row = e.target.closest('li.row[data-fid]');
    if (row && !e.target.closest('.perf-detail')) openFinding(findingById(row.dataset.fid), 'source');
  });

  // ---------- model & package dependencies ----------
  // A bounded graph around one model or package from the installed descriptors. Arrows point from the dependent to what
  // it depends on (ModuleReferences / ModelReferences). Read-only: nothing here builds, syncs or deploys.
  state.mg = { items: [], filter: '', selected: null, deps: true, transitive: false, graph: null, focus: null, init: null, problem: null };
  let mg = null;

  function enterModels() {
    closeFinder();
    $('progress').hidden = true;
    setMode('models');
    $('crumb-title').textContent = 'Model dependencies';
    renderNotices([]);
    $('statusline').textContent = 'Installed model descriptors (read-only)';
    if (!state.mg.init) send({ type: 'modelInit' });
    renderModelList();
    renderModelHead();
    renderModelDetail();
    if (mg) { mg.resize(); }
  }

  function mgStyle() {
    const c = palette();
    return [
      { selector: 'node', style: {
        shape: 'round-rectangle', 'corner-radius': 8, width: 'data(w)', height: 30, label: 'data(label)', 'text-valign': 'center', 'text-halign': 'center',
        'font-family': FONT, 'font-size': 11.5, color: c.text, 'background-color': c.nodeFill, 'border-width': 1.5, 'border-color': c.muted,
      } },
      { selector: 'node.package', style: { shape: 'rectangle', 'border-width': 2.5, 'font-weight': 600 } },
      { selector: 'node.custom', style: { 'border-color': c.accent } },
      { selector: 'node.missing', style: { 'border-color': css('--error'), 'border-style': 'dashed', color: css('--error') } },
      { selector: 'node.test', style: { 'border-style': 'dotted' } },
      { selector: 'node.cycle', style: { 'background-color': rgba(css('--error') || '#ef6b6b', c.dark ? 0.16 : 0.10) } },
      { selector: 'node.center', style: { 'background-color': c.focusFill, color: c.focusText, 'border-width': 3 } },
      { selector: 'node:selected', style: { 'overlay-color': c.accent, 'overlay-opacity': 0.12, 'overlay-padding': 4 } },
      { selector: 'edge', style: {
        width: 1.3, 'line-color': c.faint, 'target-arrow-color': c.faint, 'target-arrow-shape': 'triangle', 'arrow-scale': 0.9, 'curve-style': 'bezier', 'line-opacity': 0.7,
        label: '', 'font-size': 10, color: c.text, 'text-background-color': c.bg, 'text-background-opacity': 0.9, 'text-background-padding': 2, 'text-rotation': 'autorotate',
      } },
      { selector: 'edge.hover, edge:selected', style: { label: 'data(label)', 'line-opacity': 1, 'z-index': 10 } },
      { selector: 'edge.contains', style: { 'line-style': 'dotted', 'target-arrow-shape': 'none', label: '' } },
      { selector: 'edge.refmodel', style: { 'line-style': 'dashed' } },
      { selector: 'edge.cycle', style: { 'line-color': css('--error'), 'target-arrow-color': css('--error'), width: 2 } },
      { selector: 'edge:selected', style: { 'line-color': c.accent, 'target-arrow-color': c.accent, width: 2.4 } },
      { selector: 'edge.hover', style: { width: 2.4, 'line-color': c.accent, 'target-arrow-color': c.accent } },
    ];
  }

  function ensureModelGraph() {
    if (mg) return mg;
    mg = cytoscape({ container: $('mg-cy'), elements: [], minZoom: 0.1, maxZoom: 2.5, wheelSensitivity: 0.3, boxSelectionEnabled: false, selectionType: 'single', autoungrabify: false, style: mgStyle() });
    mg.on('tap', 'node', (e) => { state.mg.focus = { node: e.target.id() }; renderModelDetail(); });
    mg.on('tap', 'edge', (e) => { state.mg.focus = { edge: e.target.id() }; renderModelDetail(); });
    mg.on('dbltap', 'node', (e) => { if (!e.target.hasClass('missing')) selectModel(e.target.id()); });
    mg.on('tap', (e) => { if (e.target === mg) { state.mg.focus = null; renderModelDetail(); } });
    mg.on('mouseover', 'edge', (e) => e.target.addClass('hover'));
    mg.on('mouseout', 'edge', (e) => e.target.removeClass('hover'));
    mg.on('mouseover', 'node', () => { $('mg-cy').style.cursor = 'pointer'; });
    mg.on('mouseout', 'node', () => { $('mg-cy').style.cursor = ''; });
    return mg;
  }

  function renderModelList() {
    const s = state.mg;
    const q = s.filter.toLowerCase();
    const items = s.items.filter((i) => !q || i.name.toLowerCase().includes(q) || (i.package || '').toLowerCase().includes(q) || (i.display || '').toLowerCase().includes(q));
    const shown = items.slice(0, 400);
    $('mg-list').innerHTML = !s.init ? '<li class="cat">Reading model descriptors…</li>'
      : shown.map((i) => `<li class="part${i.id === s.selected ? ' active' : ''}${i.custom ? ' custom' : ''}" data-mid="${esc(i.id)}" title="${esc(i.kind === 'model' ? `Model ${i.name} in package ${i.package}` : `Package ${i.name}`)}${i.custom ? ' · custom' : ' · Microsoft'}">
          <span class="badge">${i.kind === 'package' ? 'PKG' : 'MODEL'}</span><span class="nm">${esc(i.name)}${i.kind === 'model' && i.package !== i.name ? ` <span class="ct">${esc(i.package)}</span>` : ''}</span>${i.test ? '<span class="ct">test</span>' : ''}</li>`).join('') +
        (items.length > shown.length ? `<li class="cat">${items.length - shown.length} more — refine the search</li>` : '') +
        (s.init && !items.length ? '<li class="cat">No model or package matches.</li>' : '');
    const active = $('mg-list').querySelector('li.active');
    if (active) active.scrollIntoView({ block: 'nearest' });
  }

  function renderModelRoots() {
    const init = state.mg.init;
    if (!init) { $('mg-roots').innerHTML = ''; return; }
    const md = init.metadata || {};
    const ude = md.kind === 'UnifiedDeveloperExperience';
    $('mg-roots').innerHTML = `Based on the descriptors installed under ${md.roots && md.roots.length ? md.roots.length : 'no'} metadata folder${(md.roots || []).length === 1 ? '' : 's'} (${esc(md.kind || 'unknown')} configuration), read at ${esc(md.loaded || '')}:
      ${(md.roots || []).map((r) => `<br><code>${esc(r)}</code>`).join('')}
      ${(md.missingRoots || []).length ? `<br><span class="warn">Missing: ${(md.missingRoots || []).map(esc).join(', ')}</span>` : ''}
      ${!(md.roots || []).length ? `<br><span class="warn">No metadata folder was found. ${ude ? 'In UDE, the custom metadata folder and the reference (Microsoft) metadata folder come from the XPPConfig file; check that both exist.' : 'Check PackagesLocalDirectory or set Tools › Options › Xora › Metadata folders override.'}</span>` : ''}
      ${ude && (md.roots || []).length < 2 ? '<br><span class="warn">UDE: only one metadata folder was found; Microsoft packages in the reference folder may show as not installed.</span>' : ''}
      ${init.issueCount ? `<br>${num(init.issueCount)} descriptor issue${init.issueCount === 1 ? '' : 's'} (unresolved or ambiguous references, cycles) — select an item to see its flags.` : ''}`;
  }

  function renderModelHead() {
    const s = state.mg;
    const node = s.graph && (s.graph.nodes || []).find((n) => n.id === s.selected);
    const item = s.items.find((i) => i.id === s.selected);
    const name = node ? node.name : item ? item.name : null;
    $('mg-head').innerHTML = `<div class="line1">${name ? `<span class="k">${esc((node || item).kind)}</span><span class="title">${esc(name)}</span>` : '<span class="title">Select a model or package</span>'}
        ${s.problem ? `<span class="hist-title" style="color:var(--warning)">${esc(s.problem)}</span>` : ''}</div>
      <div class="imp-tools">
        <span class="seg"><button data-mg="deps" class="${s.deps ? 'on' : ''}" title="What the selection depends on">Dependencies</button><button data-mg="dependents" class="${s.deps ? '' : 'on'}" title="What depends on the selection">Dependents</button></span>
        <span class="seg"><button data-mg="direct" class="${s.transitive ? '' : 'on'}">Direct</button><button data-mg="transitive" class="${s.transitive ? 'on' : ''}">Transitive</button></span>
        <span class="grow"></span>
        <button data-mg="fit" title="Fit the graph (F)">Fit</button>
        <button data-mg="refresh" title="Re-read the model descriptors (after installing or changing models)">Refresh</button>
      </div>
      <div class="hist-title" style="text-transform:none;letter-spacing:0">Arrows point from a dependent to what it depends on. ${s.deps ? 'Showing what the selection needs to build.' : 'Showing what would need a rebuild if the selection changed.'} Installed metadata only; build, database sync and deployment stay separate.</div>`;
  }

  function nodeLabel(n) {
    return n.kind === 'package' ? `${n.name}  [package]` : n.kind === 'missing' ? `${n.name}  (not installed)` : n.name;
  }

  function loadModelGraph(msg) {
    const s = state.mg;
    s.graph = msg;
    s.focus = { node: msg.selected };
    const g = ensureModelGraph();
    const font = `11.5px ${FONT}`;
    g.elements().remove();
    g.add((msg.nodes || []).map((n) => ({
      group: 'nodes',
      data: { id: n.id, label: nodeLabel(n), w: Math.max(60, Math.ceil(measure(nodeLabel(n), (n.kind === 'package' ? '600 ' : '') + font)) + 26) },
      classes: [n.kind, n.custom ? 'custom' : '', n.test ? 'test' : '', n.cycle ? 'cycle' : '', n.id === msg.selected ? 'center' : ''].filter(Boolean).join(' '),
    })));
    g.add((msg.edges || []).map((e, i) => ({
      group: 'edges',
      data: { id: 'e' + i, source: e.source, target: e.target, label: e.kind === 'contains' ? '' : e.kind },
      classes: [e.kind === 'contains' ? 'contains' : e.kind === 'references model' ? 'refmodel' : 'refs', e.cycle ? 'cycle' : ''].filter(Boolean).join(' '),
    })));
    s.deps = msg.dependencies !== false;
    s.transitive = !!msg.transitive;
    g.resize();
    layoutModelGraph(g, msg);
    g.fit(g.elements(), 30);
    if (g.zoom() > 1.2) g.zoom({ level: 1.2, renderedPosition: { x: g.width() / 2, y: g.height() / 2 } });
    renderNotices([...(msg.notices || []).map((t) => ({ level: 'warning', text: t })), ...(msg.cycles || []).slice(0, 3).map((t) => ({ level: 'error', text: 'Cycle: ' + t }))]);
    const direct = (msg.nodes || []).filter((n) => n.depth === 1).length;
    $('statusline').textContent = [`${(msg.nodes || []).length} items`, `${direct} ${msg.dependencies ? 'direct dependencies' : 'direct dependents'}`, msg.transitive ? `${msg.depth} levels` : 'direct only',
      msg.truncated ? `${msg.omitted} not shown` : '', 'installed descriptors (read-only)'].filter(Boolean).join('  ·  ');
    renderModelHead();
    renderModelDetail();
  }

  /**
   * Levels by distance from the selection, left to right so every arrow points right: dependencies to the right of the
   * selection, dependents to its left. A level with many items wraps into columns of at most 14, so a model with dozens
   * of direct references stays readable.
   */
  function layoutModelGraph(g, msg) {
    const PER_COLUMN = 14;
    const ROW = 40;
    const GAP_X = 70;
    const LEVEL_GAP = 150;
    const levels = new Map();
    for (const n of msg.nodes || []) {
      const level = msg.dependencies === false ? -n.depth : n.depth;
      if (!levels.has(level)) levels.set(level, []);
      levels.get(level).push(n);
    }

    const order = (a, b) => (a.id === msg.selected ? -1 : b.id === msg.selected ? 1 : 0) || (a.kind === 'missing') - (b.kind === 'missing') ||
      (b.custom ? 1 : 0) - (a.custom ? 1 : 0) || (b.cycle ? 1 : 0) - (a.cycle ? 1 : 0) || a.name.localeCompare(b.name);
    let x = 0;
    for (const level of [...levels.keys()].sort((a, b) => a - b)) {
      const list = levels.get(level).sort(order);
      const columns = Math.ceil(list.length / PER_COLUMN);
      const rows = Math.min(list.length, PER_COLUMN);
      for (let c = 0; c < columns; c++) {
        const column = list.slice(c * PER_COLUMN, (c + 1) * PER_COLUMN);
        const width = Math.max(...column.map((n) => g.getElementById(n.id).data('w')));
        column.forEach((n, r) => {
          const y = (r - (Math.min(column.length, rows) - 1) / 2) * ROW;
          g.getElementById(n.id).position({ x: x + width / 2, y });
        });
        x += width + GAP_X;
      }

      x += LEVEL_GAP - GAP_X;
    }
  }

  function selectModel(id) {
    const s = state.mg;
    s.selected = id;
    s.problem = null;
    send({ type: 'modelGraph', node: id, dependencies: s.deps, transitive: s.transitive });
    renderModelList();
    renderModelHead();
  }

  function renderModelDetail() {
    const s = state.mg;
    const g = s.graph;
    const box = $('mg-detail');
    if (!g || !s.focus) {
      box.innerHTML = '<div class="note">Select a node or a line in the graph. Double-click a node to center the graph on it.</div>';
      return;
    }

    if (s.focus.edge) {
      const index = Number(s.focus.edge.slice(1));
      const e = (g.edges || [])[index];
      if (!e) { box.innerHTML = ''; return; }
      const nameOf = (id) => ((g.nodes || []).find((n) => n.id === id) || { name: id }).name;
      const what = e.kind === 'contains' ? `Package ${nameOf(e.source)} contains model ${nameOf(e.target)}.`
        : e.kind === 'depends on' ? `Package ${nameOf(e.source)} depends on package ${nameOf(e.target)}: at least one of its models lists it in ModuleReferences.`
          : e.kind === 'references model' ? `Model ${nameOf(e.source)} lists model ${nameOf(e.target)} in ModelReferences.`
            : `Model ${nameOf(e.source)} lists package ${nameOf(e.target)} in ModuleReferences.`;
      box.innerHTML = `<h4>${esc(e.kind)}${e.cycle ? ' · part of a cycle' : ''}</h4><div class="note">${esc(what)}</div>
        <h4>Descriptor evidence · ${e.evidenceCount}</h4>
        <ul class="ev">${(e.evidence || []).map((v) => `<li><b>${esc(v.model)}</b> (package ${esc(v.package)})<br><code>${esc(v.descriptor || '')}</code> · ${esc(v.element)} = <code>${esc(v.value)}</code>
          ${v.node ? `<div class="buttons"><button data-desc="${esc(v.node)}">Open descriptor</button></div>` : ''}</li>`).join('')}</ul>
        ${e.evidenceCount > (e.evidence || []).length ? `<div class="note">${e.evidenceCount - e.evidence.length} more entries not listed.</div>` : ''}`;
      return;
    }

    const n = (g.nodes || []).find((x) => x.id === s.focus.node);
    if (!n) { box.innerHTML = ''; return; }
    const incoming = (g.edges || []).filter((e) => e.target === n.id && e.kind !== 'contains').length;
    const outgoing = (g.edges || []).filter((e) => e.source === n.id && e.kind !== 'contains').length;
    box.innerHTML = `<h4>${esc(n.kind === 'missing' ? 'Not installed' : n.kind)}</h4>
      <div class="kv">
        <span>Name</span><span>${esc(n.name)}</span>
        ${n.display && n.display !== n.name ? `<span>Display name</span><span>${esc(n.display)}</span>` : ''}
        ${n.package && n.kind === 'model' ? `<span>Package</span><span>${esc(n.package)}</span>` : ''}
        ${n.kind !== 'missing' ? `<span>Publisher</span><span>${esc(n.publisher || '—')}</span><span>Classified as</span><span>${n.custom ? 'Custom' : 'Microsoft'}${n.test ? ', test' : ''}</span>` : ''}
        ${n.kind === 'model' ? `<span>Layer</span><span>${n.layer}</span>` : ''}
        ${n.kind === 'package' ? `<span>Models</span><span>${n.models}</span>` : ''}
        ${n.root ? `<span>Folder</span><span>${esc(n.root)}</span>` : ''}
        <span>Distance</span><span>${n.depth === 0 ? 'selected' : n.depth + (n.depth === 1 ? ' hop' : ' hops')}</span>
        <span>Lines shown</span><span>${outgoing} out, ${incoming} in</span>
      </div>
      ${(n.flags || []).map((f) => `<div class="flag">${esc(f)}</div>`).join('')}
      ${n.cycle ? '<div class="flag">Part of a package cycle (see the notices).</div>' : ''}
      <div class="buttons">
        ${n.kind !== 'missing' && n.id !== s.selected ? `<button data-center="${esc(n.id)}">Center on this</button>` : ''}
        ${n.kind !== 'missing' ? `<button data-desc="${esc(n.id)}" title="Open the model descriptor XML in Visual Studio">Open descriptor</button>` : ''}
        ${n.kind === 'model' ? `<button data-scan="${esc(n.package + '|' + n.name)}" title="Open Performance Lens for this model">Performance Lens</button>` : ''}
      </div>`;
  }

  function applyModelInit(msg) {
    const s = state.mg;
    s.init = msg;
    s.items = msg.items || [];
    if (msg.problem) s.problem = msg.problem;
    renderModelRoots();
    if (msg.selected && (msg.requested || !s.selected || msg.reloaded)) selectModel(msg.selected);
    else if (s.selected && msg.reloaded) selectModel(s.selected);
    else { renderModelList(); renderModelHead(); }
    if (msg.reloaded) toast('Model descriptors re-read', 'info');
    if (!msg.selected && !s.selected) {
      $('mg-detail').innerHTML = `<div class="note">${esc(msg.problem || (msg.project && msg.project.problem) || 'No active Dynamics 365 project model.')} Search for a model or package on the left.</div>`;
    }
  }

  $('mg-filter').addEventListener('input', () => { state.mg.filter = $('mg-filter').value.trim(); renderModelList(); });
  $('mg-list').addEventListener('click', (e) => {
    const li = e.target.closest('li[data-mid]');
    if (li) selectModel(li.dataset.mid);
  });
  $('mg-head').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-mg]');
    if (!b) return;
    const s = state.mg;
    const action = b.dataset.mg;
    if (action === 'refresh') { send({ type: 'modelRefresh' }); return; }
    if (action === 'fit') { if (mg) mg.fit(mg.elements(), 30); return; }
    if (action === 'deps' || action === 'dependents') s.deps = action === 'deps';
    if (action === 'direct' || action === 'transitive') s.transitive = action === 'transitive';
    if (s.selected) selectModel(s.selected);
    else renderModelHead();
  });
  $('mg-detail').addEventListener('click', (e) => {
    const desc = e.target.closest('button[data-desc]');
    if (desc) { send({ type: 'openDescriptor', node: desc.dataset.desc }); return; }
    const center = e.target.closest('button[data-center]');
    if (center) { selectModel(center.dataset.center); return; }
    const scan = e.target.closest('button[data-scan]');
    if (scan) {
      state.perf.choice = scan.dataset.scan;
      $('perf-model').value = scan.dataset.scan;
      $('perf-scope-model').checked = true;
      enterPerf('findings');
    }
  });

  // ---------- toolbar & keyboard ----------
  function back() {
    // From History, Back returns to the view shown before it.
    const overlay = state.mode === 'history';
    if (overlay && state.lastView === 'relations' && state.relations.length) {
      requestRelations(true);
      return;
    }

    if (overlay && state.focusPath && state.focusPath !== 'relations') {
      state.goingBack = true;
      send({ type: 'focus', id: state.focusPath, view: state.lastView || undefined });
      return;
    }

    const previous = state.history.pop();
    $('btn-back').disabled = state.history.length === 0;
    if (previous) {
      state.goingBack = true;
      send({ type: 'focus', id: previous.id, view: previous.view || undefined });
    }
  }

  /** Switches between the Flow and Dependencies tabs for the same method or element. */
  function toggleStructure() {
    if (state.mode === 'structure') {
      const m = state.meta.get(selectedId());
      const target = m && m.kind === 'method' ? m.path : state.focusPath;
      if (target) send({ type: 'focus', id: target });
      return;
    }

    const m = state.meta.get(selectedId());
    const target = m && (m.kind === 'method' || m.kind === 'element') ? m.id : state.focus;
    if (target) send({ type: 'focus', id: target, view: 'structure' });
    else openFinder('Search for a class, table or method to open its flow.');
  }

  function toggleLayout() {
    if (state.mode === 'structure') return;
    state.layout = state.layout === 'mindmap' ? 'layered' : 'mindmap';
    $('btn-layout').classList.toggle('active', state.layout === 'layered');
    toast(state.layout === 'layered' ? 'Layered layout' : 'Mind map layout', 'info');
    runLayout({ fit: true });
  }

  /** Zooms by a factor around the middle of the visible area (not under the details panel). */
  function zoomBy(factor) {
    const area = visibleArea();
    const level = Math.max(cy.minZoom(), Math.min(cy.maxZoom(), cy.zoom() * factor));
    cy.animate({ zoom: { level, renderedPosition: { x: (area.x1 + area.x2) / 2, y: (area.y1 + area.y2) / 2 } } },
      { duration: 160, complete: () => { syncCards(); updateHandles(); } });
  }

  $('btn-zoom-in').addEventListener('click', () => zoomBy(1.25));
  $('btn-zoom-out').addEventListener('click', () => zoomBy(0.8));
  $('btn-zoom-fit').addEventListener('click', () => fitAll());
  cy.on('zoom', () => { $('zoom-pct').textContent = Math.round(cy.zoom() * 100) + '%'; });

  $('btn-back').addEventListener('click', back);
  $('btn-find').addEventListener('click', () => openFinder());
  $('btn-empty-find').addEventListener('click', () => openFinder());
  $('btn-error-find').addEventListener('click', () => openFinder());
  $('btn-fit').addEventListener('click', () => fitAll());
  $('btn-center').addEventListener('click', centerFocus);
  $('btn-layout').addEventListener('click', toggleLayout);
  /** Leaving History opens the selected part (a method) or the element in another view. */
  function leaveHistory(view) {
    const h = state.hist;
    const id = h.part && h.part.includes('/Methods/') && view !== 'structure' ? h.part : h.element;
    send({ type: 'focus', id, view: view || undefined });
  }

  $('tab-hist').addEventListener('click', enterHistory);
  $('tab-impact').addEventListener('click', () => {
    if (state.mode === 'history') leaveHistory();
    else if (state.mode === 'structure') {
      const m = state.meta.get(selectedId());
      enterImpact(m && m.kind === 'method' ? m.path : state.focusPath);
    }
    else if (state.mode === 'relations') {
      const id = selectedId() || state.relations[0];
      if (id && !id.startsWith('/Xora/')) enterImpact(id);
    } else enterImpact();
  });
  $('tab-flow').addEventListener('click', () => {
    if (state.mode === 'history') leaveHistory('structure');
    else if (state.mode === 'impact') leaveImpact();
    else if (state.mode !== 'structure') toggleStructure();
  });
  $('tab-rel').addEventListener('click', enterRelations);
  $('link-empty-perf').addEventListener('click', (e) => { e.preventDefault(); enterPerf(); });
  $('link-empty-models').addEventListener('click', (e) => { e.preventDefault(); enterModels(); });
  $('tab-perf').addEventListener('click', () => { if (state.mode !== 'perf') enterPerf(); });
  $('tab-models').addEventListener('click', () => { if (state.mode !== 'models') enterModels(); });
  $('btn-snapshot').addEventListener('click', copySnapshot);
  $('btn-panel').addEventListener('click', () => togglePanel());
  $('btn-retry').addEventListener('click', () => {
    const id = state.lastRequested || state.focusPath;
    if (state.lastView === 'relations') requestRelations(true);
    else if (id) send({ type: 'focus', id, view: state.lastView || undefined });
    else openFinder();
  });

  document.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) {
      e.preventDefault();
      openFinder();
      return;
    }

    // Ctrl+C with code selected in a card copies it (also when the host would not route the copy command to the page).
    if ((e.ctrlKey || e.metaKey) && (e.key === 'c' || e.key === 'C') && e.target.tagName !== 'INPUT') {
      const selection = window.getSelection();
      const text = selection ? selection.toString() : '';
      if (text && selection.anchorNode && $('cards').contains(selection.anchorNode)) {
        e.preventDefault();
        copyText(text, 'Copied the selection');
      }

      return;
    }

    if (!$('finder').hidden || e.target.tagName === 'INPUT' || e.ctrlKey || e.metaKey) return;
    if (state.mode === 'history') {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); moveHistCommit(e.key === 'ArrowDown' ? 1 : -1); }
      else if (e.key === 'n' || e.key === 'N') jumpChange(e.shiftKey ? -1 : 1);
      else if (e.key === 'w' || e.key === 'W') setDiffOption('diffView', state.diffView === 'whole' ? 'changes' : 'whole');
      else if (e.key === 'i' || e.key === 'I') setDiffOption('diffLayout', state.diffLayout === 'inline' ? 'split' : 'inline');
      else if (e.key === 'Backspace' || (e.key === 'ArrowLeft' && e.altKey)) back();
      else if (e.key === 'p' || e.key === 'P') toast('Copy as image is for the maps; use Copy hash or select text in History.', 'info');
      return;
    }

    if (state.mode === 'perf') {
      const p = state.perf;
      if (p.view === 'findings' && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) { e.preventDefault(); moveFinding(e.key === 'ArrowDown' ? 1 : -1); }
      else if (e.key === 'Enter' && p.selected) openFinding(findingById(p.selected), 'source');
      else if (e.key === 'Escape' && p.selected) selectFinding(null);
      else if (e.key === '/') { e.preventDefault(); $('perf-filter').focus(); }
      else if (e.key === 't' || e.key === 'T') { p.view = p.view === 'trace' ? 'findings' : 'trace'; renderPerf(); }
      else if (e.key === 'Backspace' || (e.key === 'ArrowLeft' && e.altKey)) back();
      return;
    }

    if (state.mode === 'models') {
      if (e.key === '/') { e.preventDefault(); $('mg-filter').focus(); }
      else if ((e.key === 'f' || e.key === 'F') && mg) mg.fit(mg.elements(), 30);
      else if (e.key === 'Backspace' || (e.key === 'ArrowLeft' && e.altKey)) back();
      return;
    }

    if (state.mode === 'impact') {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); moveImpact(e.key === 'ArrowDown' ? 1 : -1); }
      else if (e.key === 'Enter' && state.impact.selected) openImpactItem(state.impact.selected);
      else if (e.key === 'Escape' && state.impact.selected) selectImpactItem(null);
      else if (e.key === 's' || e.key === 'S') leaveImpact();
      else if (e.key === 'u' || e.key === 'U') { state.impact.customOnly = !state.impact.customOnly; renderImpact(); }
      else if (e.key === '/') { e.preventDefault(); $('imp-filter').focus(); }
      else if (e.key === 'Backspace' || (e.key === 'ArrowLeft' && e.altKey)) back();
      else if (e.key === 'p' || e.key === 'P') toast('Use Copy as list to share the impact.', 'info');
      return;
    }

    const id = selectedId();
    switch (e.key) {
      case 'f': case 'F': fitAll(); break;
      case '+': case '=': zoomBy(1.25); break;
      case '-': case '_': zoomBy(0.8); break;
      case 'c': case 'C': centerFocus(); break;
      case 'l': case 'L': if (state.focus) toggleLayout(); break;
      case 's': case 'S': toggleStructure(); break;
      case 'i': case 'I': if (state.mode !== 'impact') enterImpact(state.mode === 'structure' ? ((state.meta.get(selectedId()) || {}).kind === 'method' ? state.meta.get(selectedId()).path : state.focusPath) : undefined); break;
      case 'p': case 'P': copySnapshot(); break;
      case 'd': case 'D': togglePanel(); break;
      case '/': e.preventDefault(); $('search').focus(); break;
      case 'Escape': cy.$(':selected').unselect(); break;
      case 'Enter': if (id) openNode(id); break;
      case ' ': if (id && state.mode === 'structure') { e.preventDefault(); toggleCode(id); } break;
      case 'Backspace': back(); break;
      case 'ArrowLeft':
        if (e.altKey) back();
        else if (id) onHandle('up');
        break;
      case 'ArrowRight': if (id) onHandle('down'); break;
      default: return;
    }
  });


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
      case 'structure': toggleStructure(); report('structure toggle from ' + state.mode); break;
      case 'hist': { // selects a part (default: the most changed method), then reports the diff of its newest commit
        const h = state.hist;
        if (!h) { report('hist: no history loaded'); break; }
        const part = msg.arg ? h.parts.find((p) => p.name === msg.arg || p.key === msg.arg)
          : h.parts.filter((p) => p.category === 'Methods').sort((x, y) => y.changes - x.changes)[0];
        if (part) selectHistPart(part.key);
        setTimeout(() => {
          const rows = document.querySelectorAll('table.diff tr');
          const count = (c) => document.querySelectorAll('table.diff tr.' + c).length;
          report(`hist part=${h.part || '-'} commits=${histCommits().length}/${h.commits.length} commit=${(h.hash || '-').slice(0, 10)} rows=${rows.length} mod=${count('mod')} add=${count('add')} del=${count('del')} text=${(($('hist-content') || {}).textContent || '').trim().replace(/\s+/g, ' ').slice(0, 100)}`);
        }, 2500);
        break;
      }
      case 'impact': { // selects the first item of an entry kind (default: any), then reports the visible list
        const s = state.impact;
        if (!s) { report('impact: none loaded'); break; }
        const pick = s.items.find((i) => (msg.arg ? i.entry === msg.arg : true));
        if (pick) selectImpactItem(pick.id);
        const why = [...document.querySelectorAll('.imp-why li')].map((li) => li.textContent.trim().replace(/\s+/g, ' ')).join(' > ');
        report(`impact target=${s.target} targets=${s.targets.length} items=${s.items.length} entries=${s.items.filter((i) => i.entry).length} rows=${document.querySelectorAll('#imp-body li.row').length} selected=${s.selected || '-'} why=${why.slice(0, 200)}`);
        break;
      }
      case 'impactflow': { // Show flow for the impact item whose id ends with arg (as the button does)
        const s = state.impact;
        const item = s && s.items.find((i) => i.id.endsWith(msg.arg || ''));
        if (!item) { report('impactflow: no item ' + msg.arg); break; }
        showImpactFlow(item);
        report('impactflow requested for ' + item.id);
        break;
      }
      case 'edgepos': {
        // Reports where the label of the line from id to arg is drawn (rendered coordinates), for click tests.
        const edge = cy.edges().filter((e) => e.source().id() === id && e.target().id() === msg.arg)[0];
        const p = edge && edge.renderedMidpoint();
        report(p ? `edgepos ${Math.round(p.x)},${Math.round(p.y)}` : 'no line from ' + id + ' to ' + msg.arg);
        break;
      }
      case 'reldetail': {
        // Relations: opens the references of the line from id to arg (as a click on it would).
        const edge = cy.edges().filter((e) => e.source().id() === id && e.target().id() === msg.arg)[0];
        if (edge) { cy.$(':selected').unselect(); edge.select(); showRelationDetail(edge); report('reldetail ' + edge.id()); } else report('no line from ' + id + ' to ' + msg.arg);
        break;
      }
      case 'snapshot':
        // Renders the export without the clipboard (no user gesture in automation); kept for inspection by test tools.
        snapshot().then((r) => { window.__xoraSnapshot = r.blob; report(`snapshot ${state.mode} ${r.width}x${r.height} scale=${r.scale.toFixed(2)} bytes=${r.blob.size}`); })
          .catch((e) => report('snapshot failed: ' + ((e && e.message) || e)));
        break;
      case 'code': toggleCode(id); setTimeout(() => report(`code ${id} open=${(state.meta.get(id) || {}).open} h=${(state.meta.get(id) || {}).h}`), 400); break;
      case 'cards': {
        // Lists Structure Map cards (instance|depth|name|owner|calls|loaded|code shown/total) in log-sized chunks.
        const unsynced = [...cardEls.values()].filter((el) => !el.style.transform).length;
        const minDepth = Number(msg.arg) || 0;
        const rows = [...state.meta.values()].filter((m) => m.instance && m.depth >= minDepth).map((m) =>
          `${m.id}|d${m.depth}|${m.label}|${m.owner}|c=${m.calls}|${m.loadedDown ? 'L' : '-'}|${m.code.length}/${m.codeLines}${m.recursive ? '|R' : ''}${m.onPath ? '|PATH' : ''}${m.link ? '|' + m.link : ''}`);
        report(`cards mode=${state.mode} count=${rows.length} dom=${cardEls.size} wires=${wireEls.size} unsynced=${unsynced} title=${$('crumb-title').textContent}`);
        let chunk = '';
        for (const row of rows.slice(0, 120)) {
          if (chunk.length + row.length > 440) { send({ type: 'log', text: 'cards: ' + chunk }); chunk = ''; }
          chunk += row + ' ; ';
        }

        if (chunk) send({ type: 'log', text: 'cards: ' + chunk });
        break;
      }
      case 'open': openNode(id); report('open ' + id); break;
      case 'openEdge': {
        const edge = cy.getElementById(id).connectedEdges().filter((e) => e.source().id() === id && e.data('line') > 0)[0];
        if (edge) { openEdge(edge); report('openEdge ' + edge.id()); } else report('no outgoing edge with a line for ' + id);
        break;
      }
      case 'perf': { // reports the Performance Lens state: findings by rule, gaps, trace
        const r = state.perf.result;
        const t = state.perf.trace;
        const rules = r && r.findings ? [...new Set(r.findings.map((f) => f.rule))].map((rule) => `${rule}=${r.findings.filter((f) => f.rule === rule).length}`).join(',') : '-';
        const un = r && r.unused ? (r.unused.available ? `unused=${r.unused.methods}m/${r.unused.excluded}x/${r.unused.elapsedMs}ms ` : `unused=unavailable(${r.unused.problem}) `) : '';
        report(`perf mode=${state.mode} view=${state.perf.view} scanning=${state.perf.scanning} scope=${r ? r.scopeText || r.error : '-'} findings=${r && r.findings ? r.findings.length : 0} [${rules}] gaps=${r && r.gaps ? r.gaps.length : 0} ${un}` +
          `trace=${t ? (t.error || `${t.file} xpp=${t.xppTotal} sql=${t.sqlTotal} matched=${t.matched}`) : '-'} project=${state.perf.ctx && state.perf.ctx.project ? state.perf.ctx.project.name + '/' + state.perf.ctx.project.model : '-'}`);
        break;
      }
      case 'perfopen': { // selects the first finding of a rule (arg) and opens its source
        const f = ((state.perf.result && state.perf.result.findings) || []).find((x) => !msg.arg || x.rule === msg.arg);
        if (f) { selectFinding(f.id); openFinding(f, id === 'designer' ? 'designer' : 'source'); report(`perfopen ${f.id} ${f.rule} ${f.method || f.element} offset=${f.lineOffset}`); } else report('perfopen: no finding');
        break;
      }
      case 'perfscan': // presses Scan with the scope on screen; arg "project" selects the project-only scope first, "unused"/"both" the options
        if (msg.arg === 'project') { $('perf-model').value = ''; $('perf-scope-project').checked = true; } else $('perf-scope-model').checked = true;
        if (msg.arg === 'unused' || msg.arg === 'both') { $('perf-opt-unused').checked = true; $('perf-opt-rules').checked = msg.arg === 'both'; }
        startScan();
        report('perfscan ' + (msg.arg || 'model'));
        break;
      case 'tracesample': state.perf.importing = true; send({ type: 'traceImport', sample: true }); report('tracesample'); break;
      case 'tracesearch': if (window.XoraTrace) window.XoraTrace.testSearch(msg.arg || id); report('tracesearch ' + (msg.arg || id)); break;
      case 'mgdir': { // mgdir - dependents|dependencies [transitive]
        state.mg.deps = !(msg.arg || '').startsWith('dependents');
        state.mg.transitive = (msg.arg || '').includes('transitive');
        if (state.mg.selected) selectModel(state.mg.selected);
        report('mgdir ' + msg.arg);
        break;
      }
      case 'mg': { // reports the model graph
        const g = state.mg.graph;
        report(`models mode=${state.mode} selected=${state.mg.selected} deps=${state.mg.deps} transitive=${state.mg.transitive} nodes=${g ? g.nodes.length : 0} edges=${g ? g.edges.length : 0} ` +
          `truncated=${g ? g.truncated : '-'} cycles=${g ? g.cycles.length : 0} items=${state.mg.items.length}`);
        break;
      }
      default: report('unknown action ' + msg.action);
    }
  }

  // ---------- start ----------
  restyle();
  togglePanel(true);
  renderPanel(null);
  if (window.XoraTrace) window.XoraTrace.init({ send, esc, toast, copyText });
  if (host) {
    host.addEventListener('message', (e) => handleMessage(e.data));
  }

  send({ type: 'ready' });
})();
