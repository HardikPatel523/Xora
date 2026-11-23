/* Xora Model Management page: models in this machine's metadata store, managed with Microsoft's ModelUtil.exe.
   Talks to Visual Studio only through window.chrome.webview messages (validated by UdeBridge on the C# side). */
(() => {
  'use strict';

  const host = window.chrome && window.chrome.webview;
  const post = (type, data) => {
    const message = Object.assign({ type }, data || {});
    if (host) host.postMessage(message); else console.log('[xora →vs]', message);
  };

  const S = { models: [], scanning: true, store: null, available: true, problem: null, op: null, q: '' };

  const $ = (sel, root) => (root || document).querySelector(sel);
  const esc = (v) => String(v == null ? '' : v).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const icon = (name, cls) => `<svg class="i ${cls || ''}"><use href="#i-${name}"/></svg>`;
  function ago(iso) {
    if (!iso) return 'never';
    const s = (Date.now() - new Date(iso).getTime()) / 1000;
    if (s < 45) return 'just now';
    if (s < 3600) return Math.round(s / 60) + ' min ago';
    if (s < 86400) return Math.round(s / 3600) + ' h ago';
    if (s < 86400 * 30) return Math.round(s / 86400) + ' d ago';
    return new Date(iso).toLocaleDateString();
  }
  const opName = { export: 'Export', import: 'Import', replace: 'Replace', delete: 'Delete' };

  function render() {
    const root = $('#view-models');
    const op = S.op;
    const busy = !!(op && op.state === 'running');
    let opCard = '';
    if (op) {
      const r = op.result || {};
      opCard = `<div class="card" style="margin-bottom:16px"><div class="card-head">${busy ? '<span class="spinner"></span>' : icon(op.state === 'done' ? 'check' : 'alert', 'sm')}<h3>${esc(opName[op.op] || op.op)} · ${esc(op.model || '')}</h3><span class="spacer"></span>
          <span class="tag ${busy ? 'accent' : op.state === 'done' ? 'ok' : 'bad'}">${busy ? 'Running' : op.state === 'done' ? 'Done' : 'Failed'}</span>
          ${busy ? '' : `<button class="icon-btn" data-action="dismiss" title="Dismiss">${icon('x', 'sm')}</button>`}</div>
        <div class="card-body">
          ${op.lines.length ? `<div class="command-preview" style="max-height:180px;overflow:auto">${op.lines.slice(-30).map(esc).join('\n')}</div>` : ''}
          ${op.state === 'failed' && op.error ? `<div class="hint" style="color:var(--bad)">${esc(op.error)}</div>` : ''}
          ${r.file ? `<div class="hint">Saved <span class="mono">${esc(r.file)}</span> (${esc(r.size || '')}) <a href="#" data-action="reveal">Show in folder</a></div>` : ''}
          ${r.backup ? `<div class="hint">Backup of the previous model: <span class="mono">${esc(r.backup)}</span></div>` : ''}
          ${r.nextSteps && r.nextSteps.length ? `<div class="section-title" style="margin-top:12px">Next in Visual Studio</div><ol class="steps">${r.nextSteps.map(s => `<li>${esc(s)}</li>`).join('')}</ol>` : ''}
        </div></div>`;
    }

    const q = S.q.trim().toLowerCase();
    const list = S.models.filter(m => !q || [m.name, m.displayName, m.package, m.publisher].some(v => (v || '').toLowerCase().includes(q)));
    const rows = list.map(m => `<div class="model-row">
        <div class="who"><div class="name ellipsis">${esc(m.displayName || m.name)} <span class="faint">${m.displayName && m.displayName !== m.name ? esc(m.name) : ''}</span></div>
          <div class="sub ellipsis">Package ${esc(m.package || '-')}${m.publisher ? ' · ' + esc(m.publisher) : ''} · ${m.built ? 'built ' + esc(ago(m.built)) : 'not built'}${m.stale ? ' · <span style="color:var(--warn)">changed since</span>' : ''}</div></div>
        <div class="actions">
          <button class="btn sm" data-action="export" data-model="${esc(m.name)}" ${busy ? 'disabled' : ''}>Export…</button>
          <button class="btn sm ghost danger" data-action="delete" data-model="${esc(m.name)}" ${busy ? 'disabled' : ''}>${icon('trash', 'sm')}Delete…</button>
        </div></div>`).join('');

    root.innerHTML = `
      ${S.available ? '' : `<div class="banner">${icon('alert')}<div><b>Model management is not available here.</b><br>${esc(S.problem || '')}</div></div>`}
      <div class="deploy-title"><h2>Models on this machine</h2><span class="faint">${esc(S.store || '')}</span><span class="spacer"></span>
        <label class="field-search" style="max-width:240px">${icon('search', 'sm')}<input id="q" placeholder="Filter models" value="${esc(S.q)}"></label>
        <button class="btn sm" data-action="rescan">${icon('refresh', 'sm')}Refresh</button>
        <button class="btn sm primary" data-action="import" ${busy || !S.available ? 'disabled' : ''}>Import model…</button></div>
      ${opCard}
      <div class="card"><div class="card-body">${rows || `<div class="faint">${S.scanning ? 'Reading the metadata store…' : q ? 'No model matches the filter.' : 'No custom models were found in this machine\'s metadata store.'}</div>`}</div></div>
      <div class="hint" style="margin-top:12px">Uses Microsoft's <span class="mono">ModelUtil.exe</span> on this machine only (not a UDE). Before a delete or replace, Xora exports a backup. Delete asks for your confirmation in ModelUtil's own console window: type <b>Y</b> there. Visual Studio can stay open. Its <i>Refresh models</i> has no public API, so it is listed as a next step.</div>`;
    const input = $('#q');
    if (input) input.addEventListener('input', () => { S.q = input.value; const pos = input.selectionStart; render(); const again = $('#q'); again.focus(); again.setSelectionRange(pos, pos); });
  }

  function openModal(html) {
    $('#overlay').innerHTML = `<div class="scrim" data-action="scrim">${html}</div>`;
    const first = $('#overlay input, #overlay button.primary');
    if (first) setTimeout(() => first.focus(), 30);
  }
  function closeModal() { $('#overlay').innerHTML = ''; }

  function importSheet(p) {
    const replace = p.exists;
    openModal(`<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>${replace ? 'Replace' : 'Import'} ${esc(p.name)}</h2><p>${esc(p.fileName)}</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <dl class="kv"><dt>Model</dt><dd>${esc(p.displayName || p.name)} <span class="mono">${esc(p.name)}</span></dd><dt>Package</dt><dd>${esc(p.package)}</dd><dt>Publisher</dt><dd>${esc(p.publisher || '-')}</dd><dt>Version</dt><dd>${esc(p.version)} · layer ${esc(String(p.layer))}</dd><dt>Into</dt><dd class="mono">${esc(p.store || '')}</dd></dl>
        ${replace ? `<p style="margin-top:12px"><b>${esc(p.name)} is already installed.</b> Xora exports a backup, deletes it (answer <b>Y</b> in ModelUtil's console window), then imports this file.</p>
          ${p.locked && p.locked.length ? `<div class="unknown-box">Files of ${esc(p.package)} are in use (${esc(p.locked.slice(0, 3).join(', '))}). Stop the local AOS (World Wide Web Publishing service) and the batch service first, or the replacement is refused.</div>` : ''}
          <div class="field" style="margin-top:12px"><label for="m-confirm">Type <span class="mono">${esc(p.name)}</span> to confirm</label><input class="input" id="m-confirm" autocomplete="off" spellcheck="false"></div>` : ''}
      </div>
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button><button class="btn primary" data-action="import-go" data-replace="${replace}">${replace ? 'Back up and replace' : 'Import'}</button></div>
    </div>`);
  }

  function deleteSheet(name) {
    const m = S.models.find(x => x.name === name) || { name };
    openModal(`<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>Delete ${esc(name)}</h2><p>From this machine's metadata store</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <p>Xora first exports a backup to <span class="mono">%LOCALAPPDATA%\\Xora\\ude\\model-backups</span>. Then Microsoft's ModelUtil asks <i>Are you sure (Y/N)</i> in its own console window: type <b>Y</b> there.</p>
        <p class="faint">Package ${esc(m.package || '?')}. Other models that depend on it will no longer build.</p>
        ${m.locked && m.locked.length ? `<div class="unknown-box">Files of ${esc(m.package)} are in use (${esc(m.locked.slice(0, 3).join(', '))}). Stop the local AOS (World Wide Web Publishing service) and the batch service first, or the deletion is refused.</div>` : ''}
        <div class="field"><label for="m-confirm">Type <span class="mono">${esc(name)}</span> to confirm</label><input class="input" id="m-confirm" autocomplete="off" spellcheck="false"></div>
      </div>
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button><button class="btn danger" data-action="delete-go" data-model="${esc(name)}">Back up and delete</button></div>
    </div>`);
  }

  function toast(kind, title, detail) {
    const el = document.createElement('div');
    el.className = 'toast ' + kind;
    el.innerHTML = `<div class="ico">${icon(kind === 'ok' ? 'check' : kind === 'error' ? 'x' : kind === 'warn' ? 'alert' : 'info', 'sm')}</div>
      <div><div class="t">${esc(title)}</div>${detail ? `<div class="d">${esc(detail)}</div>` : ''}</div><button title="Dismiss">${icon('x', 'sm')}</button>`;
    el.querySelector('button').addEventListener('click', () => el.remove());
    $('#toasts').appendChild(el);
    setTimeout(() => el.remove(), kind === 'error' ? 10000 : 5500);
  }

  const actions = {
    'export': (el) => post('modelExport', { model: el.dataset.model }),
    'import': () => post('modelImportPick'),
    'delete': (el) => deleteSheet(el.dataset.model),
    'delete-go': (el) => { const v = ($('#m-confirm') || {}).value || ''; closeModal(); post('modelDelete', { model: el.dataset.model, confirm: v.trim() }); },
    'import-go': (el) => { const v = ($('#m-confirm') || {}).value || ''; closeModal(); post('modelImport', { replace: el.dataset.replace === 'true', confirm: v.trim() }); },
    'reveal': () => post('modelReveal'),
    'rescan': () => { S.scanning = true; render(); post('rescan'); },
    'dismiss': () => { S.op = null; render(); },
    'close': () => closeModal(),
    'scrim': (el, ev) => { if (ev.target === el) closeModal(); },
  };

  document.addEventListener('click', (ev) => {
    const el = ev.target.closest('[data-action]');
    if (!el) return;
    if (el.tagName === 'A') ev.preventDefault();
    const fn = actions[el.dataset.action];
    if (fn) fn(el, ev);
  });
  document.addEventListener('keydown', (ev) => { if (ev.key === 'Escape') closeModal(); });

  const handlers = {
    models(m) {
      S.models = m.models || [];
      S.store = m.store;
      S.available = m.available !== false;
      S.problem = m.problem;
      S.scanning = !!m.scanning;
      render();
    },
    modelOp(m) {
      if (m.state === 'running' && (!S.op || S.op.state !== 'running' || S.op.model !== m.model)) S.op = { op: m.op, model: m.model, lines: [], state: 'running' };
      if (!S.op) S.op = { op: m.op, model: m.model, lines: [] };
      S.op.state = m.state;
      if (m.state === 'running' && m.line) S.op.lines.push(m.line);
      if (m.state === 'failed') S.op.error = m.line;
      if (m.result) S.op.result = m.result;
      if (m.state !== 'running') toast(m.state === 'done' ? 'ok' : 'error', (opName[S.op.op] || S.op.op) + (m.state === 'done' ? ' finished' : ' failed'), m.state === 'done' ? m.model : m.line);
      render();
    },
    modelImportPreview(m) { importSheet(m); },
    toast(m) { toast(m.kind || 'info', m.title || '', m.detail || ''); },
  };

  if (host) {
    host.addEventListener('message', (ev) => {
      const m = ev.data;
      if (m && typeof m.type === 'string' && handlers[m.type]) {
        try { handlers[m.type](m); } catch (e) { post('log', { text: 'page error in ' + m.type + ': ' + (e && e.message) }); }
      }
    });
  }

  window.addEventListener('error', (e) => post('log', { text: 'page error: ' + e.message }));
  render();
  post('ready');
})();
