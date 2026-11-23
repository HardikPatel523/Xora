/* Xora UDE Manager page. Talks to Visual Studio only through window.chrome.webview messages (validated by
   UdeBridge on the C# side). Everything shown comes from the host; nothing here fakes a status or progress. */
(() => {
  'use strict';

  const host = window.chrome && window.chrome.webview;
  const post = (type, data) => {
    const message = Object.assign({ type }, data || {});
    if (host) host.postMessage(message); else console.log('[xora →vs]', message);
  };

  // ------------------------------------------------------------------ state

  const S = {
    view: 'workspace',
    envs: [],
    pac: {},
    installingPac: false,
    modelOp: null,
    pacInstall: {},
    settings: {},
    running: false,
    workspace: { models: [], scanning: true, notes: [] },
    history: [],
    current: null,
    selectedEnv: null,
    envQuery: '',
    group: 'All',
    draft: { model: null, source: 'package', packagePath: null, packageInfo: null, mode: 'Incremental', dbSync: 'None', targets: [], stopOnFailure: true, incrementalCompile: true, buildFirst: true },
    draftTouched: false,
    readiness: null,
    readinessReq: 0,
    act: { q: '', status: 'all', env: 'all', model: 'all', range: 'all', selected: null },
    signIn: {},
    modal: null,
    pickReq: 0,
  };

  const $ = (sel, root) => (root || document).querySelector(sel);
  const $$ = (sel, root) => Array.from((root || document).querySelectorAll(sel));
  const esc = (v) => String(v == null ? '' : v).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const icon = (name, cls) => `<svg class="i ${cls || ''}"><use href="#i-${name}"/></svg>`;
  const envById = (id) => S.envs.find(e => e.id === id);
  const modelByName = (name) => (S.workspace.models || []).find(m => m.name === name);
  const initials = (name) => (String(name || '?').replace(/[^A-Za-z0-9 \-_.]/g, '').split(/[\s\-_.]+/).filter(Boolean).slice(0, 2).map(w => w[0]).join('') || '?').toUpperCase();
  const shortId = (id) => id ? String(id).slice(0, 8) + '…' : '';

  function ago(iso) {
    if (!iso) return 'never';
    const s = (Date.now() - new Date(iso).getTime()) / 1000;
    if (s < 45) return 'just now';
    if (s < 3600) return Math.round(s / 60) + ' min ago';
    if (s < 86400) return Math.round(s / 3600) + ' h ago';
    if (s < 86400 * 30) return Math.round(s / 86400) + ' d ago';
    return new Date(iso).toLocaleDateString();
  }
  const clock = (iso) => iso ? new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '';
  const stamp = (iso) => iso ? new Date(iso).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '—';
  function duration(a, b) {
    if (!a) return '';
    const s = Math.max(0, Math.round(((b ? new Date(b) : new Date()) - new Date(a)) / 1000));
    if (s < 60) return s + 's';
    if (s < 3600) return Math.floor(s / 60) + 'm ' + String(s % 60).padStart(2, '0') + 's';
    return Math.floor(s / 3600) + 'h ' + String(Math.floor(s % 3600 / 60)).padStart(2, '0') + 'm';
  }
  const statusText = {
    Connected: 'Connected', AuthenticationRequired: 'Sign-in required', Error: 'Error', NotChecked: 'Not checked', Checking: 'Checking…',
  };
  const stateText = { Succeeded: 'Succeeded', Failed: 'Failed', Running: 'Running', Pending: 'Pending', Canceled: 'Canceled', Unknown: 'Result unknown', Skipped: 'Skipped' };
  const stateIcon = { Succeeded: 'check', Failed: 'x', Running: 'rocket', Pending: 'rocket', Canceled: 'stop', Unknown: 'alert', Skipped: 'stop' };
  const modeText = { Incremental: 'Incremental', Full: 'Full model', SyncOnly: 'Database sync only' };
  const syncText = { None: 'No database sync', Module: 'Sync model tables', Full: 'Full database sync' };

  function tenantText(env) {
    if (env.tenantLabel && env.tenantId) return env.tenantLabel;
    if (env.tenantLabel) return env.tenantLabel + ' (not verified)';
    return env.tenantId ? shortId(env.tenantId) : 'Not verified';
  }

  function envStatus(env) {
    const si = S.signIn[env.id];
    if (si && (si.state === 'waiting' || si.state === 'code' || si.state === 'validating')) return 'Checking';
    return env.status;
  }

  function statusHtml(env) {
    const st = envStatus(env);
    const si = S.signIn[env.id];
    const text = st === 'Checking' && si && si.state !== 'validating' ? 'Signing in…' : statusText[st] || st;
    return `<span class="status ${esc(st)}" title="${esc(env.statusMessage || '')}"><span class="dot"></span>${esc(text)}</span>`;
  }

  // ------------------------------------------------------------------ navigation

  function setView(view) {
    if (!['workspace', 'deploy', 'activity', 'models'].includes(view)) return;
    S.view = view;
    $$('.tab').forEach(t => t.setAttribute('aria-selected', String(t.dataset.view === view)));
    $$('.view').forEach(v => v.classList.toggle('active', v.id === 'view-' + view));
    render();
  }

  // ------------------------------------------------------------------ rendering

  function render() {
    $('#count-envs').textContent = S.envs.length;
    $('#live-dot').classList.toggle('hidden', !S.running);
    renderPill();
    if (S.view === 'workspace') renderWorkspace();
    if (S.view === 'deploy') renderDeploy();
    if (S.view === 'activity') renderActivity();
    if (S.view === 'models') renderModels();
  }

  // ------------------------------------------------------------------ models on this machine

  function renderModels() {
    const root = $('#view-models');
    const op = S.modelOp;
    const models = (S.workspace.models || []).filter(m => m.installed);
    const busy = op && op.state === 'running';
    const opTitle = op ? { export: 'Export', import: 'Import', replace: 'Replace', delete: 'Delete' }[op.op] + ' · ' + esc(op.model || '') : '';
    let opCard = '';
    if (op) {
      const r = op.result || {};
      opCard = `<div class="card" style="margin-bottom:16px"><div class="card-head">${busy ? '<span class="spinner"></span>' : icon(op.state === 'done' ? 'check' : 'alert', 'sm')}<h3>${opTitle}</h3><span class="spacer"></span>
          <span class="tag ${busy ? 'accent' : op.state === 'done' ? 'ok' : 'bad'}">${busy ? 'Running' : op.state === 'done' ? 'Done' : 'Failed'}</span>
          ${busy ? '' : '<button class="icon-btn" data-action="model-op-dismiss" title="Dismiss">' + icon('x', 'sm') + '</button>'}</div>
        <div class="card-body">
          ${op.lines.length ? `<div class="command-preview" style="max-height:180px;overflow:auto">${op.lines.slice(-30).map(esc).join('\n')}</div>` : ''}
          ${op.state === 'failed' && op.error ? `<div class="hint" style="color:var(--bad)">${esc(op.error)}</div>` : ''}
          ${r.file ? `<div class="hint">Saved <span class="mono">${esc(r.file)}</span> (${esc(r.size || '')}) <a href="#" data-action="model-reveal">Show in folder</a></div>` : ''}
          ${r.backup ? `<div class="hint">Backup of the previous model: <span class="mono">${esc(r.backup)}</span></div>` : ''}
          ${r.nextSteps && r.nextSteps.length ? `<div class="section-title" style="margin-top:12px">Next in Visual Studio</div><ol class="steps">${r.nextSteps.map(s => `<li>${esc(s)}</li>`).join('')}</ol>` : ''}
        </div></div>`;
    }

    const rows = models.map(m => {
      const i = m.installed;
      const built = i.built ? 'built ' + ago(i.built) : 'not built';
      return `<div class="model-row">
        <div class="who"><div class="name ellipsis">${esc(m.displayName || m.name)} <span class="faint">${m.displayName && m.displayName !== m.name ? esc(m.name) : ''}</span></div>
          <div class="sub ellipsis">Package ${esc(m.package || '-')}${m.publisher ? ' · ' + esc(m.publisher) : ''} · ${esc(built)}${i.stale ? ' · <span style="color:var(--warn)">changed since</span>' : ''}${m.inSolution ? ' · in this solution' : ''}</div></div>
        <div class="actions">
          <button class="btn sm" data-action="model-export" data-model="${esc(m.name)}" ${busy ? 'disabled' : ''}>Export…</button>
          <button class="btn sm ghost danger" data-action="model-delete" data-model="${esc(m.name)}" ${busy ? 'disabled' : ''}>${icon('trash', 'sm')}Delete…</button>
        </div></div>`;
    }).join('');

    root.innerHTML = `
      <div class="deploy-title"><h2>Models on this machine</h2><span class="faint">custom models in the local metadata store</span><span class="spacer"></span>
        <button class="btn sm" data-action="rescan">${icon('refresh', 'sm')}Refresh</button>
        <button class="btn sm primary" data-action="model-import" ${busy ? 'disabled' : ''}>Import model…</button></div>
      ${opCard}
      <div class="card"><div class="card-body">${rows || `<div class="faint">${S.workspace.scanning ? 'Discovering models…' : 'No custom models were found in this machine\'s metadata store.'}</div>`}</div></div>
      <div class="hint" style="margin-top:12px">Uses Microsoft's <span class="mono">ModelUtil.exe</span>. Before a delete or replace, Xora exports a backup. Delete asks for your confirmation in ModelUtil's own console window: type <b>Y</b> there. Visual Studio can stay open; Xora refreshes its own lists afterwards, and Visual Studio's <i>Refresh models</i> is listed as the next step because it has no public API.</div>`;
  }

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
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button><button class="btn primary" data-action="model-import-go" data-replace="${replace}">${replace ? 'Back up and replace' : 'Import'}</button></div>
    </div>`);
  }

  function deleteSheet(name) {
    const m = modelByName(name) || { name };
    openModal(`<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>Delete ${esc(name)}</h2><p>From this machine's metadata store</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <p>Xora first exports a backup to <span class="mono">%LOCALAPPDATA%\\Xora\\ude\\model-backups</span>. Then Microsoft's ModelUtil asks <i>Are you sure (Y/N)</i> in its own console window: type <b>Y</b> there.</p>
        <p class="faint">Package ${esc(m.package || '?')}. Other models that depend on it will no longer build.</p>
        <div class="field"><label for="m-confirm">Type <span class="mono">${esc(name)}</span> to confirm</label><input class="input" id="m-confirm" autocomplete="off" spellcheck="false"></div>
      </div>
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button><button class="btn danger" data-action="model-delete-go" data-model="${esc(name)}">Back up and delete</button></div>
    </div>`);
  }

  function renderPill() {
    const pill = $('#readiness-pill');
    const text = $('#readiness-text');
    pill.classList.remove('ok', 'warn', 'bad');
    if (S.running) {
      pill.classList.add('warn');
      text.innerHTML = 'Deploying<span class="text-long">…</span>';
      return;
    }
    if (!S.draft.targets.length) {
      text.innerHTML = S.envs.length ? 'Select a target<span class="text-long"> to check readiness</span>' : 'No environments';
      return;
    }
    const r = S.readiness;
    if (!r) { text.textContent = 'Checking…'; return; }
    if (r.blockers > 0) {
      pill.classList.add('bad');
      text.innerHTML = `${r.blockers} <span class="text-long">${r.blockers === 1 ? 'issue needs' : 'issues need'} attention</span><span class="text-short"></span>`;
    } else if (r.warnings > 0) {
      pill.classList.add('warn');
      text.innerHTML = `Ready<span class="text-long"> · ${r.warnings} ${r.warnings === 1 ? 'warning' : 'warnings'}</span>`;
    } else {
      pill.classList.add('ok');
      text.textContent = 'Ready to deploy';
    }
  }

  function pacBanner() {
    const crossPlatform = S.pac.found && S.pac.windowsBuild === false;
    if (S.pac.found !== false && !crossPlatform && !S.installingPac) return '';
    if (S.installingPac) {
      return `<div class="banner"><span class="spinner"></span><div><b>Installing Power Platform CLI…</b><br><span class="mono">${esc(S.pacInstall.line || 'Starting…')}</span></div></div>`;
    }
    const failed = S.pacInstall.state === 'failed' && S.pacInstall.line;
    const title = crossPlatform ? 'Deploying installed models needs the Windows build of Power Platform CLI.' : 'Power Platform CLI is needed for sign-in and deployment.';
    return `<div class="banner">${icon('alert')}<div><b>${title}</b><br>${failed
        ? 'Install failed: ' + esc(S.pacInstall.line)
        : 'Xora can install it for you, for your Windows user only, with no administrator rights or installer needed.'}</div><div class="spacer"></div>
      <button class="btn sm primary" data-action="install-pac">${failed ? 'Try again' : 'Install…'}</button>
      <button class="btn sm" data-action="open-url" data-url="https://aka.ms/PowerAppsCLI">Get PAC CLI ${icon('external', 'sm')}</button>
      <button class="btn sm ghost" data-action="settings">Settings</button></div>`;
  }

  // ---- workspace

  function sortedEnvs() {
    const q = S.envQuery.trim().toLowerCase();
    return S.envs
      .filter(e => S.group === 'All' || (e.group || '') === S.group)
      .filter(e => !q || [e.name, e.host, e.account, e.tenantLabel, e.erpVersion, e.group].some(v => v && String(v).toLowerCase().includes(q)))
      .sort((a, b) => (b.lastUsed || '').localeCompare(a.lastUsed || '') || a.name.localeCompare(b.name));
  }

  function renderWorkspace() {
    const root = $('#view-workspace');
    if (!S.envs.length) {
      root.innerHTML = pacBanner() + emptyState();
      return;
    }

    const connected = S.envs.filter(e => e.status === 'Connected').length;
    const weekAgo = Date.now() - 7 * 86400000;
    const recent = S.history.filter(r => new Date(r.started).getTime() > weekAgo);
    const okRecent = recent.filter(r => r.state === 'Succeeded').length;
    const lastOk = S.history.find(r => r.state === 'Succeeded');
    const groups = [...new Set(S.envs.map(e => e.group).filter(Boolean))];

    const stats = `<div class="stats">
      <div class="stat"><div class="label">Connected</div><div class="value">${connected}<small>of ${S.envs.length}</small></div><div class="sub">verified sign-ins</div></div>
      <div class="stat"><div class="label">Environments</div><div class="value">${S.envs.length}</div><div class="sub ellipsis">${groups.length ? esc(groups.join(' · ')) : 'registered'}</div></div>
      <div class="stat"><div class="label">Latest deployment</div><div class="value">${lastOk ? esc(ago(lastOk.ended || lastOk.started)) : '—'}</div><div class="sub ellipsis">${lastOk ? esc((lastOk.model || 'Package') + ' → ' + lastOk.targets.map(t => t.name).join(', ')) : 'none yet'}</div></div>
      <div class="stat"><div class="label">Activity · 7 days</div><div class="value">${recent.length}</div><div class="sub">${recent.length ? okRecent + ' succeeded' : 'no deployments'}</div></div>
    </div>`;

    const groupList = ['All', 'Personal', 'Internal', 'Customer', 'Testing'].filter(g => g === 'All' || S.envs.some(e => e.group === g));
    const toolbar = `<div class="toolbar">
      <label class="field-search">${icon('search', 'sm')}<input id="env-search" placeholder="Find an environment, account or version" value="${esc(S.envQuery)}"></label>
      ${groupList.length > 1 ? `<div class="chips">${groupList.map(g => `<button class="chip" data-action="group" data-group="${g}" aria-pressed="${S.group === g}">${g}</button>`).join('')}</div>` : ''}
    </div>`;

    const list = sortedEnvs();
    const cards = list.length ? list.map(envCard).join('') : `<div class="detail-empty">No environment matches “${esc(S.envQuery)}”.</div>`;
    const selected = envById(S.selectedEnv);
    root.innerHTML = pacBanner() + stats + toolbar +
      `<div class="workspace-layout ${selected ? 'with-detail' : ''}"><div><div class="env-grid">${cards}</div></div>${selected ? envPanel(selected) : ''}</div>`;

    const input = $('#env-search');
    input.addEventListener('input', () => {
      S.envQuery = input.value;
      const pos = input.selectionStart;
      renderWorkspace();
      const again = $('#env-search');
      again.focus();
      again.setSelectionRange(pos, pos);
    });
  }

  function envCard(env) {
    const busy = envStatus(env) === 'Checking';
    return `<div class="env-card ${S.selectedEnv === env.id ? 'selected' : ''}" tabindex="0" role="button" data-action="select-env" data-id="${env.id}" aria-label="${esc(env.name)}">
      <div class="head">
        <div class="env-avatar g-${esc(env.group || 'none')}">${esc(initials(env.name))}</div>
        <div class="ellipsis"><div class="title ellipsis">${esc(env.name)}</div><div class="host ellipsis">${esc(env.host)}</div></div>
        <button class="icon-btn more" data-action="env-menu" data-id="${env.id}" title="More actions">${icon('more')}</button>
      </div>
      <dl class="env-meta">
        <dt>Account</dt><dd title="${esc(env.account || '')}">${esc(env.account || (env.method === 'ado' ? 'Pipeline service connection' : 'Not signed in'))}</dd>
        <dt>Tenant</dt><dd title="${esc(env.tenantId || '')}">${esc(tenantText(env))}</dd>
        <dt>Version</dt><dd>${esc(env.erpVersion || '—')}</dd>
        <dt>Deployed</dt><dd>${esc(env.lastDeployment ? ago(env.lastDeployment) : 'not from Xora')}</dd>
      </dl>
      <div class="foot">
        ${statusHtml(env)}
        ${env.group ? `<span class="tag">${esc(env.group)}</span>` : ''}
        ${env.method === 'ado' ? `<span class="tag accent" title="Deploys through an Azure DevOps pipeline">${icon('pipeline', 'sm')}Pipeline</span>` : ''}
        <span class="spacer"></span>
        ${env.status === 'AuthenticationRequired' && !busy
          ? `<button class="btn sm" data-action="signin" data-id="${env.id}">${icon('key', 'sm')}<span class="label-text">Sign in</span></button>`
          : `<button class="btn sm soft" data-action="deploy-to" data-id="${env.id}" title="Deploy to ${esc(env.name)}">${icon('rocket', 'sm')}<span class="label-text">Deploy</span></button>`}
        ${env.erpUrl ? `<button class="icon-btn" data-action="open-env" data-id="${env.id}" data-target="erp" title="Open Finance and Operations">${icon('external', 'sm')}</button>` : ''}
      </div>
    </div>`;
  }

  function envPanel(env) {
    const si = S.signIn[env.id];
    const deployments = S.history.filter(r => r.targets.some(t => t.environmentId === env.id)).slice(0, 5);
    const note = signInNote(env, si) || (env.statusMessage && env.status !== 'Connected'
      ? `<div class="note ${env.status === 'Error' ? 'bad' : 'warn'}">${esc(env.statusMessage)}</div>`
      : env.statusMessage && env.status === 'Connected' && env.statusMessage !== 'Connected.' ? `<div class="note">${esc(env.statusMessage)}</div>` : '');
    const copy = (v) => v ? `<span class="copyable" data-action="copy" data-text="${esc(v)}" title="Copy">${esc(v)}</span>` : '<span class="faint">—</span>';
    return `<aside class="panel" aria-label="Environment details">
      <div class="panel-head">
        <div class="env-avatar g-${esc(env.group || 'none')}">${esc(initials(env.name))}</div>
        <div class="ellipsis"><div class="title ellipsis">${esc(env.name)}</div>${statusHtml(env)}</div>
        <span class="spacer"></span>
        <button class="icon-btn" data-action="close-panel" title="Close">${icon('x')}</button>
      </div>
      <div class="panel-body">
        <dl class="kv">
          <dt>Account</dt><dd>${env.account ? esc(env.account) : `<span class="faint">${env.method === 'ado' ? 'Pipeline service connection' : 'Not signed in'}</span>`}${env.accountHint && env.accountHint !== env.account ? `<div class="faint">intended: ${esc(env.accountHint)}</div>` : ''}</dd>
          <dt>Tenant</dt><dd>${env.tenantLabel ? esc(env.tenantLabel) + '<br>' : ''}${copy(env.tenantId)}</dd>
          <dt>Environment</dt><dd>${copy(env.url)}</dd>
          <dt>F&amp;O URL</dt><dd>${copy(env.erpUrl)}</dd>
          <dt>App version</dt><dd>${esc(env.erpVersion || '—')}</dd>
          <dt>Environment ID</dt><dd>${copy(env.environmentId)}</dd>
          <dt>Organization</dt><dd>${env.friendlyName ? esc(env.friendlyName) + '<br>' : ''}${copy(env.organizationId)}</dd>
          <dt>Deploys with</dt><dd>${env.method === 'ado' ? 'Azure DevOps pipeline · ' + esc(env.pipelineTarget || '') : 'Power Platform CLI'}</dd>
          ${env.method !== 'ado' ? `<dt>PAC profile</dt><dd class="mono">${esc(env.profile || '—')}</dd>` : ''}
          <dt>Last checked</dt><dd>${esc(env.lastValidated ? ago(env.lastValidated) : 'never')}</dd>
          <dt>Last deployed</dt><dd>${esc(env.lastDeployment ? stamp(env.lastDeployment) : 'not from Xora')}</dd>
        </dl>
        ${note}
        <div class="mini-history">
          <div class="section-title">Recent deployments</div>
          ${deployments.length ? deployments.map(r => {
            const t = r.targets.find(x => x.environmentId === env.id);
            return `<div class="row" data-action="open-record" data-id="${r.id}"><span class="tag ${tagClass(t.state)}">${esc(stateText[t.state] || t.state)}</span><span class="ellipsis">${esc(r.model || 'Package')} · ${esc(modeText[r.mode] || r.mode)}</span><span class="spacer"></span><span class="faint">${esc(ago(r.started))}</span></div>`;
          }).join('') : '<div class="faint">No deployments from Xora yet.</div>'}
        </div>
      </div>
      <div class="panel-actions">
        <button class="btn sm primary" data-action="deploy-to" data-id="${env.id}">${icon('rocket', 'sm')}Deploy here</button>
        ${env.method !== 'ado' ? `<button class="btn sm" data-action="validate" data-id="${env.id}">${icon('shield', 'sm')}Check connection</button>
        <button class="btn sm" data-action="signin" data-id="${env.id}">${icon('user', 'sm')}${env.account ? 'Switch account' : 'Sign in'}</button>` : ''}
        ${env.erpUrl ? `<button class="btn sm" data-action="open-env" data-id="${env.id}" data-target="erp">${icon('external', 'sm')}Open F&amp;O</button>` : ''}
        <button class="btn sm ghost" data-action="edit-env" data-id="${env.id}">${icon('edit', 'sm')}Edit</button>
        <button class="btn sm ghost danger" data-action="remove-env" data-id="${env.id}">${icon('trash', 'sm')}Remove</button>
      </div>
    </aside>`;
  }

  function signInNote(env, si) {
    if (!si) return '';
    if (si.state === 'code') {
      return `<div class="device-code"><div class="muted">Open <a href="#" data-action="open-url" data-url="${esc(si.url)}">${esc(si.url)}</a> and enter</div>
        <div class="code">${esc(si.code)}</div><button class="btn sm" data-action="copy" data-text="${esc(si.code)}">${icon('copy', 'sm')}Copy code</button>
        <button class="btn sm ghost" data-action="cancel-signin">Cancel</button></div>`;
    }
    if (si.state === 'waiting' || si.state === 'validating') {
      return `<div class="note"><span class="spinner"></span> ${esc(si.message || 'Signing in…')} ${si.state === 'waiting' ? `<button class="btn sm ghost" data-action="cancel-signin">Cancel</button>` : ''}</div>`;
    }
    return '';
  }

  function emptyState() {
    return `<div class="empty">
      <svg class="art" viewBox="0 0 168 120" aria-hidden="true">
        <defs><linearGradient id="g1" x1="0" x2="1" y1="0" y2="1"><stop offset="0" stop-color="#818cf8"/><stop offset="1" stop-color="#4f46e5"/></linearGradient></defs>
        <ellipse cx="84" cy="60" rx="70" ry="40" fill="none" stroke="#e3e6f5" stroke-width="1.5"/>
        <ellipse cx="84" cy="60" rx="46" ry="26" fill="none" stroke="#e3e6f5" stroke-width="1.5" stroke-dasharray="3 5"/>
        <g class="orbit"><circle cx="14" cy="60" r="7" fill="#fff" stroke="#c7cbf5" stroke-width="1.5"/><circle cx="154" cy="60" r="5" fill="#eef0ff" stroke="#c7cbf5" stroke-width="1.5"/></g>
        <rect x="62" y="38" width="44" height="44" rx="13" fill="url(#g1)"/>
        <path d="M74 64h20a6 6 0 0 0 .6-11.96A9 9 0 0 0 77.4 54 5.8 5.8 0 0 0 74 64Z" fill="none" stroke="#fff" stroke-width="2.2" stroke-linejoin="round"/>
        <circle cx="128" cy="30" r="4" fill="#a5b4fc"/><circle cx="40" cy="92" r="3" fill="#c7d2fe"/>
      </svg>
      <h2>Your UDE workspace starts here.</h2>
      <p>Connect your first development environment and simplify your deployment workflow.</p>
      <button class="btn primary lg" data-action="add-env">Connect Environment <span class="arrow">${icon('arrow', 'sm')}</span></button>
      <div class="steps"><span><b>1</b>Connect once</span><span><b>2</b>Select a model</span><span><b>3</b>Choose a UDE</span><span><b>4</b>Deploy confidently</span></div>
    </div>`;
  }

  // ---- deploy

  function selectedTargets() { return S.draft.targets.map(envById).filter(Boolean); }

  function usesUnified() {
    const d = S.draft;
    return d.mode !== 'SyncOnly' && !usesPipeline() && (d.source === 'installed' || (d.source === 'package' && /\.dll$/i.test(d.packagePath || '')));
  }

  function capabilityOf(mode) {
    if (mode === 'Incremental' && usesUnified()) return { ok: false, why: 'A unified package is applied as a whole' };
    const targets = selectedTargets();
    if (!targets.length) return { ok: true };
    for (const t of targets) {
      const c = t.capabilities || {};
      if (mode === 'Incremental' && !c.incremental) return { ok: false, why: t.name + ' deploys through a pipeline; the pipeline defines what is deployed.' };
      if (mode === 'SyncOnly' && !c.syncOnly) return { ok: false, why: t.name + ' deploys through a pipeline.' };
      if (mode === 'Full' && !c.full) return { ok: false, why: 'Not supported by ' + t.name };
    }
    return { ok: true };
  }

  function usesPipeline() { return selectedTargets().some(t => t.method === 'ado'); }

  function renderDeploy() {
    const root = $('#view-deploy');
    if (!S.envs.length) {
      root.innerHTML = pacBanner() + emptyState();
      return;
    }

    const d = S.draft;
    const models = S.workspace.models || [];
    const model = modelByName(d.model);
    const pipeline = usesPipeline();
    const sync = d.mode === 'SyncOnly';

    const inSolution = models.filter(m => m.inSolution);
    const installed = models.filter(m => !m.inSolution);
    const option = (m) => `<option value="${esc(m.name)}" ${m.name === d.model ? 'selected' : ''}>${esc(m.displayName && m.displayName !== m.name ? m.displayName + ' (' + m.name + ')' : m.name)}</option>`;
    const modelSelect = S.workspace.scanning && !models.length
      ? `<div class="skeleton select-skel"></div>`
      : `<select class="select" id="model-select"><option value="">${models.length ? 'Choose a model…' : 'No custom models found'}</option>
          ${inSolution.length ? `<optgroup label="In this solution">${inSolution.map(option).join('')}</optgroup>` : ''}
          ${installed.length ? `<optgroup label="Installed custom models">${installed.map(option).join('')}</optgroup>` : ''}
        </select>`;
    const modelHint = model
      ? [
        S.workspace.activeModel === model.name ? '<b>Suggested from the active project.</b>' : '',
        model.package ? 'Package ' + esc(model.package) + '.' : '',
        model.customDependencies && model.customDependencies.length ? 'Depends on ' + model.customDependencies.map(esc).join(', ') + '.' : '',
      ].filter(Boolean).join(' ')
      : (S.workspace.scanning ? 'Discovering models…' : 'Models of the open solution come first.');

    // Package source
    const canCompile = model && model.canCompile;
    const inst = model && model.installed;
    const canInstalled = !!(inst && inst.canPackage);
    let packageBlock = '';
    if (!sync && !pipeline) {
      const recent = (model && model.packages || []).filter(p => p !== d.packagePath).slice(0, 3);
      packageBlock = `<div class="form-row"><div class="label">Package</div><div>
        <div class="segmented" role="group">
          <button data-action="source" data-value="installed" aria-pressed="${d.source === 'installed'}" ${canInstalled ? '' : `disabled title="${esc(inst ? inst.problem : 'This model is not installed on this machine')}"`}>${icon('grid', 'sm')}Installed model</button>
          <button data-action="source" data-value="package" aria-pressed="${d.source === 'package'}">${icon('package', 'sm')}Existing package</button>
          <button data-action="source" data-value="compile" aria-pressed="${d.source === 'compile'}" ${canCompile ? '' : 'disabled'} title="${canCompile ? 'Compile with pac package compile, then deploy' : 'Needs an X++ solution folder (.erp/xpp.json) that lists this model'}">${icon('play', 'sm')}Compile &amp; deploy</button>
        </div>
        ${d.source === 'installed' && canInstalled ? `
          <div class="hint">Packages the latest build of <b>${esc(model.package)}</b> from <span class="mono">${esc(inst.root)}</span> (built ${esc(ago(inst.built))}) with Microsoft's packaging tools, converts it to a unified package once, and deploys that same package to every target. It does not compile.</div>
          ${model.inSolution
            ? `<div class="toggle-line" data-action="toggle-build-first"><span class="switch ${d.buildFirst ? 'on' : ''}"></span>Build ${esc((model.projects || []).join(', '))} in Visual Studio first <span class="faint">(nothing is deployed if the build fails)</span></div>`
            : `<div class="hint">Not in the open solution, so its last build is packaged.</div>`}
          ${inst.stale && !(model.inSolution && d.buildFirst) ? `<div class="hint" style="color:var(--warn)">${icon('alert', 'sm')} Changed ${esc(ago(inst.changed))}, after the last build.${model.inSolution ? ' Turn on building first, or build in Visual Studio.' : ' Build the model in Visual Studio first to include those changes.'}</div>` : ''}`
        : d.source === 'compile' && canCompile ? `
          <div class="hint">Runs <span class="mono">pac package compile --package-type erp --model ${esc(model.name)}</span> in <span class="mono">${esc(model.solutionRoot)}</span>, once, and deploys that exact ZIP to every target.</div>
          <div class="toggle-line" data-action="toggle" data-key="incrementalCompile"><span class="switch ${d.incrementalCompile ? 'on' : ''}"></span>Compile only changed artifacts</div>`
        : `<div class="package-row ${d.packagePath ? 'set' : ''}" style="margin-top:10px">
            ${icon('package')}
            <div class="file">${d.packagePath
              ? `<div class="name ellipsis">${esc(d.packagePath.split(/[\\/]/).pop())}</div><div class="path ellipsis" title="${esc(d.packagePath)}">${esc(d.packageInfo ? d.packageInfo.size + ' · modified ' + ago(d.packageInfo.modified) : d.packagePath)}</div>`
              : '<div class="name">Choose a deployable package</div><div class="path">.zip from pac package compile or the “Create Deployable Package” pipeline task</div>'}</div>
            <button class="btn sm" data-action="pick-package">${d.packagePath ? 'Change' : 'Browse…'}</button>
          </div>
          ${d.packageInfo && d.packageInfo.problem ? `<div class="hint" style="color:var(--bad)">${esc(d.packageInfo.problem)}</div>` : ''}
          ${recent.length ? `<div class="hint">Recent: ${recent.map(p => `<a href="#" data-action="use-package" data-path="${esc(p)}">${esc(p.split(/[\\/]/).pop())}</a>`).join(' · ')}</div>` : ''}`}
      </div></div>`;
    } else if (pipeline) {
      packageBlock = `<div class="form-row"><div class="label">Package</div><div class="hint" style="margin-top:6px">${icon('pipeline', 'sm')} The Azure DevOps pipeline builds and deploys its own artifact as defined in the pipeline.</div></div>`;
    }

    // Targets
    const targets = S.envs.slice().sort((a, b) => (b.lastUsed || '').localeCompare(a.lastUsed || '') || a.name.localeCompare(b.name)).map(env => {
      const checked = d.targets.includes(env.id);
      return `<div class="target ${checked ? 'checked' : ''}" data-action="toggle-target" data-id="${env.id}" role="checkbox" aria-checked="${checked}" tabindex="0">
        <span class="check">${icon('check')}</span>
        <div class="who"><div class="name ellipsis">${esc(env.name)}</div><div class="sub ellipsis">${esc(env.account || (env.method === 'ado' ? 'pipeline' : 'not signed in'))} · ${esc(tenantText(env))}${env.erpVersion ? ' · ' + esc(env.erpVersion) : ''}</div></div>
        ${statusHtml(env)}
      </div>`;
    }).join('');

    const modeBtn = (mode, label, ic) => {
      const cap = capabilityOf(mode);
      return `<button data-action="mode" data-value="${mode}" aria-pressed="${d.mode === mode}" ${cap.ok ? '' : `disabled title="${esc(cap.why)}"`}>${icon(ic, 'sm')}${label}</button>`;
    };
    const modeHint = {
      Incremental: 'Applies the package as an incremental update (<span class="mono">--build-type Incremental</span>).',
      Full: usesUnified() ? 'Package Deployer imports the whole unified package.' : 'Applies the whole package (<span class="mono">--build-type Full</span>).',
      SyncOnly: 'No package. Runs <span class="mono">pac package db-sync</span> on the target.',
    }[d.mode];

    const syncBtn = (value, label) => {
      const disabled = pipeline || (value === 'None' && sync) || (value === 'Module' && !(model && model.package));
      const why = pipeline ? 'The pipeline defines database synchronization' : value === 'Module' ? 'Needs the model’s package name from installed metadata' : 'Database sync only always synchronizes';
      return `<button data-action="dbsync" data-value="${value}" aria-pressed="${d.dbSync === value}" ${disabled ? `disabled title="${esc(why)}"` : ''}>${label}</button>`;
    };

    const n = d.targets.length;
    const blocked = !S.readiness || S.readiness.blockers > 0 || !n;
    const actionLabel = sync ? (n > 1 ? `Synchronize ${n} environments` : 'Synchronize database') : (n > 1 ? `Deploy to ${n} environments` : d.mode === 'Full' ? 'Deploy model' : 'Deploy changes');
    const live = S.running && S.current;
    const summary = live
      ? `<b>Deploying ${esc(S.current.model || 'package')}</b> → ${esc(S.current.targets.map(t => t.name).join(', '))}. Progress is shown alongside.`
      : n
        ? `<b>${esc(modeText[d.mode])}</b>${!sync && d.model ? ' · ' + esc(d.model) : ''} → <b>${esc(selectedTargets().map(t => t.name).join(', '))}</b>`
        : 'Select at least one environment.';

    const form = `<div class="card">
      <div class="card-body">
        <div class="form-row"><div class="label">Source</div><div>${modelSelect}<div class="hint">${modelHint}</div></div></div>
        ${packageBlock}
        <div class="form-row"><div class="label">Target${n > 1 ? 's' : ''}</div><div><div class="targets">${targets}</div>
          ${S.envs.length > 1 ? `<div class="hint"><a href="#" data-action="select-connected">Select all connected</a> · <a href="#" data-action="select-none">Clear</a>${n > 1 ? ' · Deployed one after another, each with its own account.' : ''}</div>` : ''}</div></div>
        <div class="form-row"><div class="label">Mode</div><div>
          <div class="segmented" role="group">${modeBtn('Incremental', 'Incremental', 'activity')}${modeBtn('Full', 'Full model', 'package')}${modeBtn('SyncOnly', 'Sync only', 'sync')}</div>
          <div class="hint">${modeHint}</div></div></div>
        <div class="form-row"><div class="label">Database</div><div>
          <div class="segmented" role="group">${syncBtn('None', 'No sync')}${syncBtn('Module', 'Model tables')}${syncBtn('Full', 'Full sync')}</div>
          <div class="hint">${pipeline ? 'Defined by the pipeline.' : d.dbSync === 'Module' && model ? 'Synchronizes module ' + esc(model.package) + ' only.' : 'Incremental synchronization is not offered: its parameter contract is not documented.'}</div></div></div>
        ${n > 1 ? `<div class="form-row"><div class="label">Options</div><div><div class="toggle-line" data-action="toggle" data-key="stopOnFailure"><span class="switch ${d.stopOnFailure ? 'on' : ''}"></span>Stop at the first failure</div></div></div>` : ''}
      </div>
      <div class="deploy-cta">
        <div class="summary">${summary}</div>
        ${S.running
          ? `<button class="btn lg" data-action="cancel-deploy">${icon('stop', 'sm')}Cancel</button><button class="btn primary lg" disabled><span class="spinner"></span>Deploying…</button>`
          : `<button class="btn primary lg" data-action="deploy" ${blocked ? 'disabled' : ''}>${esc(actionLabel)} <span class="arrow">${icon('arrow', 'sm')}</span></button>`}
      </div>
    </div>`;

    const side = `<div class="side-stack">
      ${S.current ? runCard(S.current, true) : ''}
      ${readinessCard()}
      ${commandCard()}
      ${S.draft.source === 'installed' ? '' : handoffCard()}
    </div>`;

    root.innerHTML = pacBanner() + `<div class="deploy-title"><h2>Deploy to UDE</h2><span class="faint">${S.workspace.commit ? 'commit ' + esc(S.workspace.commit.slice(0, 8)) : ''}</span></div>` +
      `<div class="deploy-layout ${S.running ? 'running' : ''}"><div>${form}</div>${side}</div>`;

    const select = $('#model-select');
    if (select) select.addEventListener('change', () => chooseModel(select.value || null));
  }

  function readinessCard() {
    const r = S.readiness;
    let body;
    if (!S.draft.targets.length) {
      body = '<div class="faint">Select a target environment to run the readiness checks.</div>';
    } else if (!r) {
      body = '<div class="faint"><span class="spinner"></span> Checking…</div>';
    } else if (!r.issues.length) {
      body = `<div class="ready-hero"><div class="badge">${icon('check')}</div><div><div class="t" style="font-weight:600">Ready to deploy</div><div class="faint">Identity and tenant are verified again when the deployment starts.</div></div></div>`;
    } else {
      body = `<div class="issues">${r.issues.map(i => `<div class="issue ${i.severity}">
        <div class="ico">${icon(i.severity === 'blocker' ? 'x' : i.severity === 'warning' ? 'alert' : 'info', 'sm')}</div>
        <div><div class="t">${esc(i.title)}</div>${i.detail ? `<div class="d">${esc(i.detail)}</div>` : ''}${fixButton(i)}</div></div>`).join('')}</div>`;
    }
    const label = !r || !S.draft.targets.length ? '' : r.blockers ? `<span class="tag bad">${r.blockers} blocking</span>` : r.warnings ? `<span class="tag warn">${r.warnings} warning${r.warnings > 1 ? 's' : ''}</span>` : '<span class="tag ok">Ready</span>';
    return `<div class="card" id="readiness-card"><div class="card-head"><h3>Readiness</h3><span class="spacer"></span>${label}</div><div class="card-body">${body}</div></div>`;
  }

  function fixButton(issue) {
    const id = issue.environmentId ? ` data-id="${issue.environmentId}"` : '';
    switch (issue.action) {
      case 'validate': return `<div class="fix"><button class="btn sm" data-action="validate"${id}>${icon('shield', 'sm')}Check connection</button></div>`;
      case 'signin': return `<div class="fix"><button class="btn sm" data-action="signin"${id}>${icon('key', 'sm')}Sign in</button></div>`;
      case 'settings': return `<div class="fix"><button class="btn sm" data-action="settings">Open settings</button></div>`;
      case 'package': return `<div class="fix"><button class="btn sm" data-action="pick-package">Choose package…</button></div>`;
      case 'installpac': return `<div class="fix"><button class="btn sm primary" data-action="install-pac">Install Power Platform CLI…</button></div>`;
      default: return '';
    }
  }

  function commandCard() {
    const d = S.draft;
    const targets = selectedTargets();
    if (!targets.length || usesPipeline()) return '';
    const t = targets[0];
    const model = modelByName(d.model);
    const sync = d.mode === 'SyncOnly' && d.dbSync === 'None' ? 'Full' : d.dbSync;
    const lines = [];
    if (d.mode === 'SyncOnly') {
      lines.push(`<span class="k">pac package db-sync</span> --environment ${esc(t.url)} --db-sync ${esc(sync)}${sync === 'Module' && model ? ' --modules ' + esc(model.package) : ''}`);
    } else {
      if (usesUnified()) {
        const pkg = d.source === 'installed' ? '&lt;unified package&gt;\\TemplatePackage.dll' : esc(d.packagePath);
        if (d.source === 'installed' && model && model.inSolution && d.buildFirst) lines.push(`<span class="k">Visual Studio build</span> ${esc((model.projects || []).join(', '))}`);
        if (d.source === 'installed' && model) {
          lines.push(`<span class="k">New-XppRuntimePackage</span> ${esc(model.package)} <span class="faint">(CreatePackage.psm1)</span> → <span class="k">MergePackage</span> <span class="faint">(BaseMetadataDeployablePackage.zip)</span>`);
          lines.push(`<span class="k">ModelUtil.exe</span> -convertToUnifiedPackage`);
        }
        lines.push(`<span class="k">pac package deploy</span> --package ${pkg} --environment ${esc(t.url)}`);
        if (d.dbSync !== 'None') lines.push(`<span class="k">pac package db-sync</span> --environment ${esc(t.url)} --db-sync ${esc(d.dbSync)}${d.dbSync === 'Module' && model ? ' --modules ' + esc(model.package) : ''}`);
        return `<div class="card"><div class="card-head"><h3>What runs</h3><span class="spacer"></span><span class="faint">${targets.length > 1 ? 'package once, then per environment' : 'with ' + esc(t.account || 'its own sign-in')}</span></div>
      <div class="card-body"><div class="command-preview">${lines.join('\n')}</div></div></div>`;
      }
      if (d.source === 'compile' && model && model.canCompile) lines.push(`<span class="k">pac package compile</span> --package-type erp --model ${esc(model.name)}${d.incrementalCompile ? ' --incremental' : ''}`);
      const pkg = d.source === 'compile' ? '&lt;compiled zip&gt;' : esc(d.packagePath || '<package.zip>');
      lines.push(`<span class="k">pac package deploy</span> --package-type erp --package ${pkg} --environment ${esc(t.url)} --build-type ${d.mode === 'Incremental' ? 'Incremental' : 'Full'} --db-sync ${esc(sync)}${sync === 'Module' && model ? ' --modules ' + esc(model.package) : ''}`);
    }
    return `<div class="card"><div class="card-head"><h3>What runs</h3><span class="spacer"></span><span class="faint">${targets.length > 1 ? 'per environment, in order' : 'with ' + esc(t.account || 'its own sign-in')}</span></div>
      <div class="card-body"><div class="command-preview">${lines.join('\n')}</div></div></div>`;
  }

  function handoffCard() {
    return `<div class="card"><div class="card-head">${icon('vs')}<h3>Classic Visual Studio project?</h3></div><div class="card-body handoff">
      Microsoft's own deployment builds and deploys in one step to the environment Visual Studio is connected to. It has no public API, so Xora does not drive it:
      <ol><li><code>Extensions › Dynamics 365 › Deploy › Deploy Models to Online Environment</code> (full model, optional sync)</li>
      <li>or project property <code>Deploy changes to online environment</code> = True, then build (incremental)</li></ol>
      <div class="faint" style="margin-top:8px">Progress appears in the Output window under “FinOps Cloud Runtime”.</div></div></div>`;
  }

  function tagClass(state) {
    return { Succeeded: 'ok', Failed: 'bad', Unknown: 'warn', Running: 'accent', Pending: 'accent' }[state] || '';
  }

  function stageList(stages) {
    return `<ol class="timeline">${stages.map(s => `<li class="${esc(s.state)}">
      <span class="node">${s.state === 'Done' ? icon('check') : s.state === 'Failed' ? icon('x') : ''}</span>
      <div><div class="st-title">${esc(s.title)} ${s.state === 'Running' && s.started ? `<span class="st-time" data-since="${esc(s.started)}">${duration(s.started)}</span>` : s.started && s.ended && s.state !== 'Skipped' ? `<span class="st-time">${duration(s.started, s.ended)}</span>` : ''}</div>
        ${s.detail ? `<div class="st-detail">${esc(s.detail)}</div>` : ''}</div></li>`).join('')}</ol>`;
  }

  function runCard(record, live) {
    const running = live && S.running && record.state === 'Running';
    const header = `<div class="run-head">${icon(stateIcon[record.state] || 'rocket')}<h3>${running ? 'Deploying' : esc(stateText[record.state] || record.state)}</h3>
      <span class="tag ${tagClass(record.state)}">${esc(record.model || 'Package')}</span><span class="spacer"></span>
      <span class="elapsed" ${running ? `data-since="${esc(record.started)}"` : ''}>${duration(record.started, record.ended)}</span>
      ${!running && live ? `<button class="icon-btn" data-action="dismiss-run" title="Hide">${icon('x', 'sm')}</button>` : ''}</div>`;
    const pkg = record.stages && record.stages.length ? `<div class="run-target"><div class="rt-head">${icon('package', 'sm')}<span class="name">Package</span></div>${stageList(record.stages)}</div>` : '';
    const targets = record.targets.map(t => {
      const env = envById(t.environmentId);
      let outcome = '';
      if (t.state === 'Succeeded' && t.verified) {
        outcome = `<div class="ok-box">${icon('check', 'sm')} The environment reported success${t.operationId ? ' · operation <span class="mono">' + esc(t.operationId) + '</span>' : ''}.</div>`;
      } else if (t.state === 'Failed' || t.state === 'Unknown' || t.state === 'Canceled' || t.state === 'Skipped') {
        const box = t.state === 'Failed' ? 'error-box' : 'unknown-box';
        const text = [t.error, t.operationId ? 'Operation ID: ' + t.operationId : '', 'Environment: ' + t.name + ' (' + t.url + ')', 'Deployment: ' + record.id].filter(Boolean).join('\n');
        outcome = `<div class="${box}"><div>${esc(t.error || stateText[t.state])}</div>
          ${t.suggestion ? `<div class="suggest">${icon('info', 'sm')} ${esc(t.suggestion)}</div>` : ''}
          ${t.operationId ? `<div class="suggest">Operation <span class="mono">${esc(t.operationId)}</span></div>` : ''}
          <div class="actions">
            <button class="btn sm" data-action="open-log" data-id="${record.id}" data-env="${t.environmentId}">${icon('log', 'sm')}View log</button>
            <button class="btn sm" data-action="copy" data-text="${esc(text)}">${icon('copy', 'sm')}Copy error</button>
            ${t.runUrl ? `<button class="btn sm" data-action="open-url" data-url="${esc(t.runUrl)}">${icon('external', 'sm')}Open run</button>`
              : env ? `<button class="btn sm" data-action="open-env" data-id="${env.id}" data-target="dataverse" title="Operation History is in the Finance and Operations Package Manager app">${icon('external', 'sm')}Open environment</button>` : ''}
          </div></div>`;
      }
      return `<div class="run-target"><div class="rt-head">${icon('target', 'sm')}<span class="name">${esc(t.name)}</span>
          <span class="tag ${tagClass(t.state)}">${esc(stateText[t.state] || t.state)}${t.state === 'Succeeded' && !t.verified ? ' (unverified)' : ''}</span><span class="spacer"></span>
          ${t.state !== 'Pending' ? `<button class="icon-btn" data-action="open-log" data-id="${record.id}" data-env="${t.environmentId}" title="Log">${icon('log', 'sm')}</button>` : ''}</div>
        ${t.account ? `<div class="faint" style="margin:-2px 0 6px 22px">${icon('user', 'sm')} ${esc(t.account)}</div>` : ''}
        ${stageList(t.stages)}${outcome}</div>`;
    }).join('');
    const done = !running && record.state !== 'Running';
    const retry = done && record.state !== 'Succeeded' && live ? `<div class="run-target"><button class="btn sm" data-action="retry" data-id="${record.id}">${icon('retry', 'sm')}Retry failed environments</button></div>` : '';
    return `<div class="card">${header}${record.error && record.stages && record.stages.some(s => s.state === 'Failed') ? `<div class="run-target"><div class="error-box">${esc(record.error)}<div class="actions"><button class="btn sm" data-action="open-log" data-id="${record.id}">${icon('log', 'sm')}View log</button></div></div></div>` : ''}${pkg}${targets}${retry}</div>`;
  }

  // ---- activity

  function filteredHistory() {
    const a = S.act;
    const q = a.q.trim().toLowerCase();
    const cutoff = { '24h': 1, '7d': 7, '30d': 30 }[a.range];
    return S.history.filter(r =>
      (a.status === 'all' || r.state === a.status) &&
      (a.env === 'all' || r.targets.some(t => t.environmentId === a.env)) &&
      (a.model === 'all' || r.model === a.model) &&
      (!cutoff || Date.now() - new Date(r.started).getTime() < cutoff * 86400000) &&
      (!q || [r.model, r.id, r.packagePath, r.commit, r.error, ...r.targets.map(t => t.name + ' ' + (t.account || '') + ' ' + (t.operationId || ''))].some(v => v && String(v).toLowerCase().includes(q))));
  }

  function dayLabel(iso) {
    const d = new Date(iso);
    const today = new Date();
    const y = new Date(); y.setDate(today.getDate() - 1);
    if (d.toDateString() === today.toDateString()) return 'Today';
    if (d.toDateString() === y.toDateString()) return 'Yesterday';
    return d.toLocaleDateString([], { weekday: 'short', day: 'numeric', month: 'short' });
  }

  function renderActivity() {
    const root = $('#view-activity');
    const a = S.act;
    const list = filteredHistory();
    const envOptions = [...new Map(S.history.flatMap(r => r.targets.map(t => [t.environmentId, t.name])).concat(S.envs.map(e => [e.id, e.name]))).entries()];
    const models = [...new Set(S.history.map(r => r.model).filter(Boolean))];
    const sel = (key, value, options) => `<select class="select" data-filter="${key}">${options.map(([v, l]) => `<option value="${esc(v)}" ${v === value ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`;

    let rows = '';
    let lastDay = null;
    for (const r of list) {
      const day = dayLabel(r.started);
      if (day !== lastDay) { rows += `<div class="group-label">${esc(day)}</div>`; lastDay = day; }
      rows += `<div class="h-row ${a.selected === r.id ? 'selected' : ''}" data-action="open-record" data-id="${r.id}" tabindex="0">
        <div class="s-ico s-${esc(r.state)}">${icon(stateIcon[r.state] || 'rocket', 'sm')}</div>
        <div class="main ellipsis"><div class="t ellipsis">${esc(r.model || (r.mode === 'SyncOnly' ? 'Database sync' : 'Package'))} → ${esc(r.targets.map(t => t.name).join(', '))}</div>
          <div class="d ellipsis">${esc(modeText[r.mode] || r.mode)} · ${esc(syncText[r.dbSync] || r.dbSync)}${r.targets[0] && r.targets[0].account ? ' · ' + esc(r.targets[0].account) : ''}</div></div>
        <div class="when">${esc(clock(r.started))}<div>${r.state === 'Running' ? `<span data-since="${esc(r.started)}">${duration(r.started)}</span>` : esc(duration(r.started, r.ended))}</div></div>
      </div>`;
    }

    const selected = S.history.find(r => r.id === a.selected) || (S.current && S.current.id === a.selected ? S.current : null);
    root.innerHTML = `
      <div class="filters">
        <label class="field-search">${icon('search', 'sm')}<input id="act-search" placeholder="Search model, environment, operation ID" value="${esc(a.q)}"></label>
        ${sel('status', a.status, [['all', 'Any status'], ['Succeeded', 'Succeeded'], ['Failed', 'Failed'], ['Unknown', 'Result unknown'], ['Canceled', 'Canceled'], ['Running', 'Running']])}
        ${sel('env', a.env, [['all', 'All environments'], ...envOptions])}
        ${sel('model', a.model, [['all', 'All models'], ...models.map(m => [m, m])])}
        ${sel('range', a.range, [['all', 'Any time'], ['24h', 'Last 24 hours'], ['7d', 'Last 7 days'], ['30d', 'Last 30 days']])}
      </div>
      <div class="activity-layout">
        <div>${list.length ? `<div class="history">${rows}</div>` : `<div class="card"><div class="detail-empty">${S.history.length ? 'No deployment matches these filters.' : 'No deployments yet. Deployments you start in Xora appear here with their logs.'}</div></div>`}
          <div class="faint" style="margin-top:10px;font-size:12px">${icon('info', 'sm')} Deployments started from Xora on this machine. Deployments made elsewhere (Visual Studio, pipelines, other machines) are not listed.</div></div>
        <div>${selected ? recordDetail(selected) : `<div class="card"><div class="detail-empty">${icon('history', 'lg')}<div style="margin-top:6px">Select a deployment to see its stages, errors and logs.</div></div></div>`}</div>
      </div>`;

    const input = $('#act-search');
    input.addEventListener('input', () => {
      a.q = input.value;
      const pos = input.selectionStart;
      renderActivity();
      const again = $('#act-search');
      again.focus();
      again.setSelectionRange(pos, pos);
    });
    $$('[data-filter]', root).forEach(s => s.addEventListener('change', () => { a[s.dataset.filter] = s.value; renderActivity(); }));
  }

  function recordDetail(r) {
    const copy = (v) => v ? `<span class="copyable mono" data-action="copy" data-text="${esc(v)}" title="Copy">${esc(v)}</span>` : '<span class="faint">—</span>';
    const verified = r.targets.filter(t => t.state === 'Succeeded' && t.verified).length;
    const summary = [
      `Xora deployment ${r.id}`, `Model: ${r.model || '-'}`, `Mode: ${r.mode}, database: ${r.dbSync}`, `Result: ${r.state}`,
      r.packageHash ? `Package: ${r.packagePath} (sha256 ${r.packageHash})` : '', r.commit ? `Commit: ${r.commit}` : '',
      ...r.targets.map(t => `- ${t.name} (${t.url}): ${t.state}${t.verified ? ' (verified)' : ''}${t.operationId ? ', operation ' + t.operationId : ''}${t.error ? ', ' + t.error : ''}`),
    ].filter(Boolean).join('\n');
    return `<div class="card">
      <div class="card-head"><h3>${esc(r.model || (r.mode === 'SyncOnly' ? 'Database sync' : 'Package'))}</h3><span class="tag ${tagClass(r.state)}">${esc(stateText[r.state] || r.state)}</span>
        <span class="spacer"></span><span class="faint">${verified}/${r.targets.length} verified</span></div>
      <div class="card-body">
        <dl class="kv">
          <dt>Deployment</dt><dd>${copy(r.id)}</dd>
          <dt>Started</dt><dd>${esc(stamp(r.started))}${r.ended ? ' · ' + esc(duration(r.started, r.ended)) : ''}</dd>
          <dt>Mode</dt><dd>${esc(modeText[r.mode] || r.mode)} · ${esc(syncText[r.dbSync] || r.dbSync)}</dd>
          <dt>Method</dt><dd>${r.method === 'ado' ? 'Azure DevOps pipeline' : 'Power Platform CLI'}${r.source === 'compile' ? ' · compiled by Xora' : r.source === 'installed' ? ' · packaged from the installed build' : ''}</dd>
          ${r.packagePath ? `<dt>Package</dt><dd>${esc(r.packagePath.split(/[\\/]/).pop())}${r.packageSize ? ' · ' + esc(r.packageSize) : ''}<br>${r.packageHash ? 'sha256 ' + copy(r.packageHash) : ''}</dd>` : ''}
          ${r.commit ? `<dt>Commit</dt><dd>${copy(r.commit)}</dd>` : ''}
          <dt>Recorded by</dt><dd>Xora on this machine</dd>
        </dl>
        <div style="display:flex;gap:6px;flex-wrap:wrap;margin-top:12px">
          ${r.state !== 'Succeeded' && r.state !== 'Running' ? `<button class="btn sm" data-action="retry" data-id="${r.id}">${icon('retry', 'sm')}Retry</button>` : ''}
          <button class="btn sm" data-action="copy" data-text="${esc(summary)}">${icon('copy', 'sm')}Copy summary</button>
          ${r.hasLog ? `<button class="btn sm ghost" data-action="open-log" data-id="${r.id}">${icon('log', 'sm')}Package log</button>` : ''}
        </div>
      </div>
    </div>
    <div style="margin-top:14px">${runCard(r, false)}</div>`;
  }

  // ------------------------------------------------------------------ deploy draft

  function chooseModel(name) {
    S.draft.model = name;
    const model = modelByName(name);
    defaultSource(model);
    if (S.draft.dbSync === 'Module' && !(model && model.package)) S.draft.dbSync = 'None';
    if (name) post('selectModel', { model: name });
    changed();
  }

  /// The installed model's latest build is the default when there is no X++ solution folder and no package chosen.
  function defaultSource(model) {
    const d = S.draft;
    if (d.source === 'compile' && !(model && model.canCompile)) d.source = 'package';
    const installedOk = model && model.installed && model.installed.canPackage;
    if (d.source === 'installed' && !installedOk) d.source = 'package';
    if (!S.draftTouched && d.source === 'package' && !d.packagePath && installedOk && !(model && model.canCompile)) {
      d.source = 'installed';
      if (d.mode === 'Incremental') d.mode = 'Full';
      if (d.dbSync === 'None' && model.package) d.dbSync = 'Module';
    }
  }

  function applyPreference(pref) {
    if (!pref || S.draftTouched) return;
    const d = S.draft;
    d.targets = (pref.targets || []).filter(id => envById(id));
    d.mode = pref.mode || d.mode;
    d.dbSync = pref.dbSync || d.dbSync;
    const model = modelByName(d.model);
    d.source = pref.source === 'compile' && model && model.canCompile ? 'compile'
      : pref.source === 'installed' && model && model.installed && model.installed.canPackage ? 'installed'
        : pref.source === 'package' && pref.packagePath ? 'package' : d.source;
    d.packagePath = pref.packagePath || d.packagePath;
    d.packageInfo = null;
    d.incrementalCompile = pref.incrementalCompile !== false;
    d.buildFirst = pref.buildFirst !== false;
    defaultSource(model);
  }

  let readinessTimer = 0;
  function changed() {
    // Keep the draft consistent with what the selected targets support.
    const d = S.draft;
    d.targets = d.targets.filter(id => envById(id));
    if (d.source === 'installed') {
      const m = modelByName(d.model);
      if (!(m && m.installed && m.installed.canPackage)) d.source = m && m.canCompile ? 'compile' : 'package';
    }
    if (!capabilityOf(d.mode).ok) d.mode = 'Full';
    if (usesPipeline()) { d.dbSync = 'None'; }
    if (d.mode === 'SyncOnly' && d.dbSync === 'None') d.dbSync = 'Full';
    render();
    clearTimeout(readinessTimer);
    readinessTimer = setTimeout(requestReadiness, 220);
  }

  function draftPayload() {
    const d = S.draft;
    return { model: d.model || null, source: d.source, packagePath: d.packagePath || null, mode: d.mode, dbSync: d.dbSync, targets: d.targets.slice(), stopOnFailure: d.stopOnFailure, incrementalCompile: d.incrementalCompile, buildFirst: d.buildFirst !== false };
  }

  function requestReadiness() {
    if (!S.draft.targets.length) { S.readiness = null; renderPill(); return; }
    S.readinessReq++;
    post('readiness', { requestId: S.readinessReq, draft: draftPayload() });
  }

  function startDeploy() {
    const d = S.draft;
    const targets = selectedTargets();
    if (!targets.length || S.running) return;
    const tenants = [...new Set(targets.map(t => t.tenantId).filter(Boolean))];
    const risky = targets.length > 1 || tenants.length > 1 || targets.some(t => t.group === 'Customer') || targets.some(t => !t.tenantId);
    if (!risky && S.settings.confirmEveryDeployment === false) {
      post('deploy', { draft: draftPayload(), confirmedTenants: tenants });
      return;
    }
    openConfirm(targets, tenants);
  }

  // ------------------------------------------------------------------ modals

  function openModal(html, opts) {
    closeMenu();
    S.modal = opts || {};
    $('#overlay').innerHTML = `<div class="scrim" data-action="scrim">${html}</div>`;
    const first = $('#overlay input, #overlay select, #overlay button.primary');
    if (first) setTimeout(() => first.focus(), 30);
  }

  function closeModal() {
    S.modal = null;
    $('#overlay').innerHTML = '';
  }

  function openConfirm(targets, tenants) {
    const d = S.draft;
    const model = modelByName(d.model);
    const pkg = d.mode === 'SyncOnly' ? 'No package'
      : usesPipeline() ? 'Built by the pipeline'
        : d.source === 'compile' ? 'Compiled now from ' + (model ? model.solutionRoot : '')
        : d.source === 'installed' ? 'Latest build of ' + (model ? model.package : d.model) + ', packaged now'
          : d.packagePath ? d.packagePath.split(/[\\/]/).pop() : 'No package chosen';
    const items = targets.map(t => `<div class="confirm-item" data-action="confirm-check" data-id="${t.id}">
      <span class="check">${icon('check')}</span>
      <div><div style="font-weight:600">${esc(t.name)} ${t.group ? `<span class="tag">${esc(t.group)}</span>` : ''}</div>
        <dl class="kv"><dt>URL</dt><dd>${esc(t.url)}</dd><dt>Tenant</dt><dd>${esc(t.tenantLabel || '')} <span class="mono">${esc(t.tenantId || 'not verified')}</span></dd>
        <dt>Account</dt><dd>${esc(t.account || (t.method === 'ado' ? 'pipeline service connection' : '—'))}</dd><dt>Version</dt><dd>${esc(t.erpVersion || '—')}</dd></dl></div></div>`).join('');
    const warnings = [];
    if (tenants.length > 1) warnings.push(`These environments belong to <b>${tenants.length} different tenants</b>.`);
    if (targets.some(t => t.group === 'Customer')) warnings.push('A <b>customer</b> environment is included.');
    if (targets.some(t => !t.tenantId && t.method !== 'ado')) warnings.push('A tenant could not be verified.');
    openModal(`<div class="sheet wide" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>Confirm deployment</h2><p>Check each environment. Xora verifies the identity and tenant again before anything is applied.</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <div class="confirm-summary"><span class="tag accent">${esc(d.model || 'No model')}</span><span class="tag">${esc(modeText[d.mode])}</span><span class="tag">${esc(syncText[d.dbSync])}</span><span class="tag">${icon('package', 'sm')}${esc(pkg)}</span></div>
        ${warnings.length ? `<div class="risk">${icon('alert')}<div>${warnings.join(' ')}</div></div>` : ''}
        <div class="confirm-list">${items}</div>
      </div>
      <div class="sheet-foot"><span class="left">${targets.length > 1 ? 'Deployed one after another' : ''}</span><button class="btn ghost" data-action="close">Cancel</button>
        <button class="btn primary" id="confirm-go" data-action="confirm-go" disabled>${targets.length > 1 ? 'Deploy to ' + targets.length + ' environments' : 'Deploy'} <span class="arrow">${icon('arrow', 'sm')}</span></button></div>
    </div>`, { kind: 'confirm', checked: new Set(), targets: targets.map(t => t.id) });
  }

  function envForm(env) {
    const e = env || { group: '', method: 'pac' };
    const isNew = !env;
    const groups = ['', 'Personal', 'Internal', 'Customer', 'Testing'];
    openModal(`<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>${isNew ? 'Connect an environment' : 'Edit ' + esc(e.name)}</h2>
        <p>${isNew ? 'Each environment keeps its own Microsoft account, independent of your Visual Studio sign-in.' : 'Changing the URL forgets the verified account and tenant.'}</p></div>
        <span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <div class="field"><label for="f-url">Environment URL</label><input class="input" id="f-url" placeholder="https://yourorg-dev.crm.dynamics.com" value="${esc(e.url || '')}" autocomplete="off" spellcheck="false">
          <div class="help">The Dataverse URL from the Power Platform admin center. Xora finds the linked F&amp;O URL itself.</div></div>
        <div id="form-error" class="field-error hidden"></div>
        <div class="field"><label for="f-name">Name</label><input class="input" id="f-name" placeholder="POS Development" value="${esc(e.name || '')}" maxlength="80"></div>
        <div class="field"><label>Group</label><div class="chips" id="f-group">${groups.map(g => `<button class="chip" data-action="form-group" data-group="${g}" aria-pressed="${(e.group || '') === g}">${g || 'None'}</button>`).join('')}</div></div>
        ${isNew ? `<div class="field"><label>Sign in with</label><div class="radio-cards" id="f-auth">
          <button class="radio-card" data-action="form-auth" data-value="browser" aria-pressed="true"><div class="t">${icon('user', 'sm')}Browser sign-in</div><div class="d">Microsoft sign-in window. MFA and Conditional Access apply.</div></button>
          <button class="radio-card" data-action="form-auth" data-value="device" aria-pressed="false"><div class="t">${icon('key', 'sm')}Device code</div><div class="d">Enter a code at microsoft.com/devicelogin, on any device.</div></button>
        </div></div>` : ''}
        <button class="disclosure" data-action="disclose" aria-expanded="${!isNew || e.method === 'ado' ? 'true' : 'false'}">${icon('chevron', 'sm')}More options</button>
        <div id="f-more" class="${!isNew || e.method === 'ado' ? '' : 'hidden'}" style="margin-top:10px">
          <div class="field"><label for="f-hint">Account to use <span class="faint">(reminder only)</span></label><input class="input" id="f-hint" placeholder="developer@customer.com" value="${esc(e.accountHint || '')}"><div class="help">The account that actually signs in is shown after validation.</div></div>
          <div class="field"><label for="f-tenant">Tenant label <span class="faint">(optional)</span></label><input class="input" id="f-tenant" placeholder="Contoso" value="${esc(e.tenantLabel || '')}"><div class="help">The tenant ID is read from the environment and pinned; this label is for display.</div></div>
          <div class="field"><label>Deploy with</label><div class="radio-cards" id="f-method">
            <button class="radio-card" data-action="form-method" data-value="pac" aria-pressed="${e.method !== 'ado'}"><div class="t">${icon('cloud', 'sm')}Power Platform CLI</div><div class="d">From this machine with this environment's sign-in.</div></button>
            <button class="radio-card" data-action="form-method" data-value="ado" aria-pressed="${e.method === 'ado'}"><div class="t">${icon('pipeline', 'sm')}Azure DevOps</div><div class="d">Queue your pipeline; its service connection deploys.</div></button>
          </div></div>
          <div class="field ${e.method === 'ado' ? '' : 'hidden'}" id="f-pipeline-field"><label for="f-pipeline">Pipeline target value</label><input class="input" id="f-pipeline" placeholder="pos-dev" value="${esc(e.pipelineTarget || '')}">
            <div class="help">Passed to the pipeline parameter “${esc(S.settings.adoTargetParameter || 'environment')}” (Settings).</div></div>
        </div>
      </div>
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button>
        <button class="btn primary" data-action="save-env" data-id="${env ? env.id : ''}">${isNew ? 'Connect &amp; sign in' : 'Save'} <span class="arrow">${icon('arrow', 'sm')}</span></button></div>
    </div>`, { kind: 'env', id: env ? env.id : null, isNew, auth: 'browser', method: e.method || 'pac', group: e.group || '' });
  }

  function signInSheet(id) {
    S.modal = { kind: 'signin', id };
    renderSignInSheet();
  }

  function renderSignInSheet() {
    if (!S.modal || S.modal.kind !== 'signin') return;
    const env = envById(S.modal.id);
    if (!env) return;
    const si = S.signIn[env.id] || {};
    const state = si.state || 'waiting';
    const step = (title, st, detail) => `<li class="${st}"><span class="node">${st === 'Done' ? icon('check') : st === 'Failed' ? icon('x') : ''}</span><div><div class="st-title">${title}</div>${detail ? `<div class="st-detail">${detail}</div>` : ''}</div></li>`;
    const signSt = state === 'done' || state === 'validating' ? 'Done' : state === 'failed' || state === 'canceled' ? (env.status === 'Connected' ? 'Done' : 'Failed') : 'Running';
    const valSt = state === 'done' ? (env.status === 'Connected' ? 'Done' : 'Failed') : state === 'validating' ? 'Running' : state === 'failed' && signSt === 'Done' ? 'Failed' : 'Pending';
    const done = state === 'done' && env.status === 'Connected';
    const html = `<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>${done ? 'Connected' : 'Connecting ' + esc(env.name)}</h2><p class="ellipsis">${esc(env.url)}</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <ol class="timeline">
          ${step('Environment registered', 'Done', esc(env.host))}
          ${step('Microsoft sign-in', signSt, state === 'code' ? '' : esc(signSt === 'Running' ? (si.message || 'Waiting…') : signSt === 'Failed' ? (si.message || '') : 'Signed in with PAC CLI'))}
          ${step('Verify environment', valSt, valSt === 'Done' ? esc((env.account || '') + ' · tenant ' + tenantText(env) + (env.erpVersion ? ' · F&O ' + env.erpVersion : '')) : valSt === 'Failed' ? esc(env.statusMessage || si.message || '') : '')}
        </ol>
        ${state === 'code' ? signInNote(env, si) : ''}
        ${done ? `<div class="ok-box">${icon('check', 'sm')} ${esc(env.name)} is ready. Account <b>${esc(env.account || '')}</b>${env.erpUrl ? ', F&amp;O at ' + esc(env.erpUrl.replace(/^https:\/\//, '')) : ''}.</div>
          ${env.statusMessage && env.statusMessage !== 'Connected.' ? `<div class="unknown-box">${esc(env.statusMessage)}</div>` : ''}
          <div class="faint" style="margin-top:8px;font-size:12px">A sign-in proves identity, not permissions: deploying needs the System Administrator role in the environment.</div>` : ''}
      </div>
      <div class="sheet-foot">
        ${state === 'waiting' || state === 'code' ? `<button class="btn ghost" data-action="cancel-signin">Cancel sign-in</button>` : ''}
        ${state === 'failed' || state === 'canceled' ? `<button class="btn" data-action="signin" data-id="${env.id}" data-device="1">Use device code</button><button class="btn primary" data-action="signin" data-id="${env.id}">Try again</button>` : ''}
        ${done ? `<button class="btn" data-action="close">Done</button><button class="btn primary" data-action="deploy-to" data-id="${env.id}">Deploy here <span class="arrow">${icon('arrow', 'sm')}</span></button>` : ''}
      </div></div>`;
    const existing = $('#overlay .scrim');
    if (existing) existing.innerHTML = html; else $('#overlay').innerHTML = `<div class="scrim" data-action="scrim">${html}</div>`;
  }

  function installSheet() {
    openModal(`<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>Install Power Platform CLI</h2><p>Microsoft's Windows build, for your Windows user only.</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <p>Xora downloads Microsoft's <span class="mono">Microsoft.PowerApps.CLI</span> package from nuget.org (about 60 MB) and unpacks it into
        <span class="mono">%LOCALAPPDATA%\\Microsoft\\PowerAppsCLI</span>, the folder Microsoft's own installer uses. It needs no administrator rights and does not run an installer.
        Before using <span class="mono">pac.exe</span>, Xora checks that it carries Microsoft's digital signature.</p>
        <p>Microsoft requires you to accept this package's license. <a href="#" data-action="open-url" data-url="https://www.nuget.org/packages/Microsoft.PowerApps.CLI">Read the license on nuget.org</a></p>
        <p class="faint">If your organization does not allow tools to be installed this way, ask IT to install Power Platform CLI instead.</p>
      </div>
      <div class="sheet-foot"><span class="spacer"></span><button class="btn" data-action="close">Cancel</button><button class="btn primary" data-action="install-pac-accept">Accept license and install</button></div>
    </div>`);
  }

  function settingsSheet() {
    const s = S.settings;
    const p = S.pac;
    openModal(`<div class="sheet wide" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>Settings</h2><p>Stored in your Windows profile. The Azure DevOps token is encrypted with Windows DPAPI.</p></div><span class="spacer"></span><button class="icon-btn" data-action="close">${icon('x')}</button></div>
      <div class="sheet-body">
        <div class="section-title">Power Platform CLI</div>
        <div class="field">${p.found
          ? `<div class="ok-box">${icon('check', 'sm')} PAC CLI ${esc(p.version || '')} · ${esc(p.source || '')}<div class="mono" style="color:var(--text-2);margin-top:2px;overflow-wrap:anywhere">${esc(p.path)}</div></div>`
          : `<div class="unknown-box">${esc(p.problem || 'Not found')} <a href="#" data-action="open-url" data-url="https://aka.ms/PowerAppsCLI">Get PAC CLI</a><div style="margin-top:8px"><button class="btn sm primary" data-action="install-pac" ${S.installingPac ? 'disabled' : ''}>${S.installingPac ? 'Installing…' : 'Install automatically'}</button></div></div>`}</div>
        <div class="field"><label for="s-pac">pac.exe path <span class="faint">(leave empty to detect)</span></label><input class="input" id="s-pac" value="${esc(s.pacPath || '')}" placeholder="C:\\...\\tools\\pac.exe" spellcheck="false"></div>
        <div class="section-title" style="margin-top:18px">Safety</div>
        <div class="toggle-line" data-action="settings-toggle" data-key="confirmEveryDeployment"><span class="switch ${s.confirmEveryDeployment !== false ? 'on' : ''}" id="s-confirm"></span>Confirm every deployment <span class="faint">(multiple targets, customer environments and unverified tenants always ask)</span></div>
        <div class="section-title" style="margin-top:18px">Azure DevOps pipeline <span class="faint" style="text-transform:none;letter-spacing:0;font-weight:400">· optional, for pipeline environments</span></div>
        ${s.adoProblem && (s.adoOrganizationUrl || s.hasAdoToken) ? `<div class="unknown-box" style="margin-bottom:10px">${esc(s.adoProblem)}</div>` : ''}
        <div class="field"><label for="s-org">Organization URL</label><input class="input" id="s-org" placeholder="https://dev.azure.com/yourorg" value="${esc(s.adoOrganizationUrl || '')}"></div>
        <div class="radio-cards">
          <div class="field"><label for="s-project">Project</label><input class="input" id="s-project" value="${esc(s.adoProject || '')}"></div>
          <div class="field"><label for="s-pipeline">Pipeline ID</label><input class="input" id="s-pipeline" inputmode="numeric" value="${esc(s.adoPipelineId || '')}"></div>
          <div class="field"><label for="s-param">Target parameter</label><input class="input" id="s-param" value="${esc(s.adoTargetParameter || 'environment')}"></div>
          <div class="field"><label for="s-branch">Branch <span class="faint">(optional)</span></label><input class="input" id="s-branch" placeholder="main" value="${esc(s.adoBranch || '')}"></div>
        </div>
        <div class="field"><label for="s-token">Personal access token <span class="faint">(Build: Read &amp; execute)</span></label><input class="input" id="s-token" type="password" autocomplete="off" placeholder="${s.hasAdoToken ? '•••••••• stored — type to replace' : 'Paste a token'}">
          ${s.hasAdoToken ? `<div class="help"><a href="#" data-action="clear-token">Remove the stored token</a></div>` : ''}</div>
      </div>
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button><button class="btn primary" data-action="save-settings">Save</button></div>
    </div>`, { kind: 'settings', confirm: s.confirmEveryDeployment !== false, clearToken: false });
  }

  function removeSheet(env) {
    openModal(`<div class="sheet" role="dialog" aria-modal="true">
      <div class="sheet-head"><div><h2>Remove ${esc(env.name)}?</h2><p>Xora forgets this environment and removes its sign-in profile (${esc(env.profile || '')}) from PAC CLI. Deployment history stays. Nothing changes in the environment.</p></div></div>
      <div class="sheet-foot"><button class="btn ghost" data-action="close">Cancel</button><button class="btn danger solid" data-action="confirm-remove" data-id="${env.id}">${icon('trash', 'sm')}Remove</button></div>
    </div>`, { kind: 'remove' });
  }

  // ------------------------------------------------------------------ context menu

  function openMenu(anchor, env) {
    closeMenu();
    const r = anchor.getBoundingClientRect();
    const menu = document.createElement('div');
    menu.className = 'menu';
    menu.id = 'menu';
    menu.innerHTML = `
      <button data-action="deploy-to" data-id="${env.id}">${icon('rocket', 'sm')}Deploy here</button>
      ${env.method !== 'ado' ? `<button data-action="validate" data-id="${env.id}">${icon('shield', 'sm')}Check connection</button>
      <button data-action="signin" data-id="${env.id}">${icon('user', 'sm')}${env.account ? 'Switch account / sign in again' : 'Sign in'}</button>
      <button data-action="sync-on" data-id="${env.id}">${icon('sync', 'sm')}Synchronize database…</button>` : ''}
      <hr>
      ${env.erpUrl ? `<button data-action="open-env" data-id="${env.id}" data-target="erp">${icon('external', 'sm')}Open Finance and Operations</button>` : ''}
      <button data-action="open-env" data-id="${env.id}" data-target="dataverse">${icon('external', 'sm')}Open Dataverse environment</button>
      <button data-action="open-env" data-id="${env.id}" data-target="admin">${icon('external', 'sm')}Open in admin center</button>
      <button data-action="env-history" data-id="${env.id}">${icon('history', 'sm')}Deployment history</button>
      <hr>
      <button data-action="edit-env" data-id="${env.id}">${icon('edit', 'sm')}Edit</button>
      <button class="danger" data-action="remove-env" data-id="${env.id}">${icon('trash', 'sm')}Remove</button>`;
    document.body.appendChild(menu);
    const w = menu.offsetWidth, h = menu.offsetHeight;
    menu.style.left = Math.max(8, Math.min(window.innerWidth - w - 8, r.right - w)) + 'px';
    menu.style.top = (r.bottom + h + 8 > window.innerHeight ? Math.max(8, r.top - h - 4) : r.bottom + 4) + 'px';
  }

  function closeMenu() { const m = $('#menu'); if (m) m.remove(); }

  // ------------------------------------------------------------------ command palette

  function paletteItems() {
    const items = [];
    const active = S.workspace.activeModel;
    if (active) items.push({ g: 'Deploy', t: `Deploy current model (${active})`, i: 'rocket', run: () => { chooseModel(active); setView('deploy'); } });
    for (const e of S.envs) items.push({ g: 'Deploy', t: 'Deploy to ' + e.name, d: e.host, i: 'rocket', run: () => deployTo(e.id) });
    for (const e of S.envs.filter(e => e.method !== 'ado')) items.push({ g: 'Deploy', t: 'Synchronize database on ' + e.name, d: 'pac package db-sync', i: 'sync', run: () => syncOn(e.id) });
    const last = S.history[0];
    if (last) items.push({ g: 'Activity', t: 'View last deployment', d: (last.model || 'Package') + ' · ' + (stateText[last.state] || last.state), i: 'history', run: () => openRecord(last.id) });
    for (const e of S.envs.filter(e => e.erpUrl)) items.push({ g: 'Open', t: 'Open ' + e.name, d: 'Finance and Operations', i: 'external', run: () => post('open', { id: e.id, target: 'erp' }) });
    for (const e of S.envs.filter(e => e.method !== 'ado')) items.push({ g: 'Environments', t: 'Check connection: ' + e.name, i: 'shield', run: () => post('validate', { id: e.id }) });
    for (const e of S.envs) items.push({ g: 'Environments', t: 'Switch environment: ' + e.name, d: 'show details', i: 'target', run: () => { S.selectedEnv = e.id; setView('workspace'); } });
    items.push({ g: 'Environments', t: 'Check all connections', i: 'shield', run: () => post('validateAll') });
    items.push({ g: 'Environments', t: 'Add environment', i: 'plus', run: () => envForm() });
    items.push({ g: 'General', t: 'Go to Workspace', i: 'grid', run: () => setView('workspace') });
    items.push({ g: 'General', t: 'Go to Deploy', i: 'rocket', run: () => setView('deploy') });
    items.push({ g: 'General', t: 'Go to Activity', i: 'activity', run: () => setView('activity') });
    items.push({ g: 'General', t: 'Go to Models on this machine', i: 'package', run: () => setView('models') });
    items.push({ g: 'Models', t: 'Import model…', i: 'package', run: () => post('modelImportPick') });
    items.push({ g: 'General', t: 'Rescan models', i: 'refresh', run: () => post('rescan') });
    items.push({ g: 'General', t: 'Settings', i: 'settings', run: () => settingsSheet() });
    return items;
  }

  function openPalette() {
    openModal(`<div class="palette" role="dialog" aria-modal="true">
      <div class="p-input">${icon('search')}<input id="p-input" placeholder="Search environments or run a command…" autocomplete="off"><kbd>Esc</kbd></div>
      <div class="p-list" id="p-list"></div>
      <div class="p-foot"><span><kbd>↑</kbd> <kbd>↓</kbd> move</span><span><kbd>Enter</kbd> run</span></div>
    </div>`, { kind: 'palette', index: 0, items: [] });
    const input = $('#p-input');
    const update = () => {
      const tokens = input.value.toLowerCase().split(/\s+/).filter(Boolean);
      S.modal.items = paletteItems().filter(it => tokens.every(t => (it.t + ' ' + (it.d || '') + ' ' + it.g).toLowerCase().includes(t))).slice(0, 40);
      S.modal.index = Math.min(S.modal.index, Math.max(0, S.modal.items.length - 1));
      let html = '', g = null;
      S.modal.items.forEach((it, i) => {
        if (it.g !== g) { html += `<div class="p-group">${esc(it.g)}</div>`; g = it.g; }
        html += `<div class="p-item ${i === S.modal.index ? 'active' : ''}" data-action="palette-run" data-index="${i}"><span class="ico">${icon(it.i, 'sm')}</span><div class="ellipsis"><div class="ellipsis">${esc(it.t)}</div>${it.d ? `<div class="d ellipsis">${esc(it.d)}</div>` : ''}</div></div>`;
      });
      $('#p-list').innerHTML = html || '<div class="detail-empty">No match.</div>';
      const active = $('#p-list .active');
      if (active) active.scrollIntoView({ block: 'nearest' });
    };
    input.addEventListener('input', () => { S.modal.index = 0; update(); });
    input.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowDown') { S.modal.index = Math.min(S.modal.items.length - 1, S.modal.index + 1); update(); e.preventDefault(); }
      if (e.key === 'ArrowUp') { S.modal.index = Math.max(0, S.modal.index - 1); update(); e.preventDefault(); }
      if (e.key === 'Enter') { runPalette(S.modal.index); e.preventDefault(); }
    });
    update();
  }

  function runPalette(index) {
    const item = S.modal && S.modal.items && S.modal.items[index];
    if (!item) return;
    closeModal();
    item.run();
  }

  // ------------------------------------------------------------------ actions

  function deployTo(id) {
    closeModal();
    S.draft.targets = [id];
    S.draftTouched = true;
    if (S.draft.mode === 'SyncOnly') S.draft.mode = 'Incremental';
    const env = envById(id);
    if (!S.draft.model && env && env.preferredModel && modelByName(env.preferredModel)) chooseModel(env.preferredModel);
    setView('deploy');
    changed();
  }

  function syncOn(id) {
    S.draft.targets = [id];
    S.draft.mode = 'SyncOnly';
    S.draft.dbSync = 'Full';
    S.draftTouched = true;
    setView('deploy');
    changed();
  }

  function openRecord(id) {
    S.act.selected = id;
    setView('activity');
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

  function copyText(text) {
    post('copy', { text });
    toast('ok', 'Copied', null);
  }

  const actions = {
    'palette': () => openPalette(),
    'refresh': () => { $('#refresh-btn').classList.add('spinning'); setTimeout(() => $('#refresh-btn').classList.remove('spinning'), 1200); post('refresh'); post('validateAll'); },
    'add-env': () => envForm(),
    'settings': () => settingsSheet(),
    'install-pac': () => installSheet(),
    'model-export': (el) => post('modelExport', { model: el.dataset.model }),
    'model-import': () => post('modelImportPick'),
    'model-delete': (el) => deleteSheet(el.dataset.model),
    'model-delete-go': (el) => { const v = ($('#m-confirm') || {}).value || ''; closeModal(); post('modelDelete', { model: el.dataset.model, confirm: v.trim() }); },
    'model-import-go': (el) => { const v = ($('#m-confirm') || {}).value || ''; closeModal(); post('modelImport', { replace: el.dataset.replace === 'true', confirm: v.trim() }); },
    'model-reveal': () => post('modelReveal'),
    'rescan': () => post('rescan'),
    'model-op-dismiss': () => { S.modelOp = null; render(); },
    'toggle-build-first': () => { S.draft.buildFirst = !S.draft.buildFirst; S.draftTouched = true; changed(); },
    'install-pac-accept': () => { closeModal(); S.installingPac = true; S.pacInstall = { state: 'running' }; render(); post('installPac', { acceptLicense: true }); },
    'show-readiness': () => { setView('deploy'); const c = $('#readiness-card'); if (c) c.scrollIntoView({ behavior: 'smooth', block: 'center' }); },
    'group': (el) => { S.group = el.dataset.group; renderWorkspace(); },
    'select-env': (el) => { S.selectedEnv = S.selectedEnv === el.dataset.id ? null : el.dataset.id; renderWorkspace(); },
    'close-panel': () => { S.selectedEnv = null; renderWorkspace(); },
    'env-menu': (el) => { const env = envById(el.dataset.id); if (env) openMenu(el, env); },
    'deploy-to': (el) => deployTo(el.dataset.id),
    'sync-on': (el) => syncOn(el.dataset.id),
    'env-history': (el) => { S.act.env = el.dataset.id; S.act.selected = null; setView('activity'); },
    'validate': (el) => { if (el.dataset.id) post('validate', { id: el.dataset.id }); },
    'signin': (el) => { post('signIn', { id: el.dataset.id, deviceCode: el.dataset.device === '1' }); S.signIn[el.dataset.id] = { state: 'waiting', message: 'Starting…' }; signInSheet(el.dataset.id); render(); },
    'cancel-signin': () => post('cancelSignIn'),
    'open-env': (el) => post('open', { id: el.dataset.id, target: el.dataset.target }),
    'open-url': (el) => post('openUrl', { url: el.dataset.url }),
    'edit-env': (el) => { const env = envById(el.dataset.id); if (env) envForm(env); },
    'remove-env': (el) => { const env = envById(el.dataset.id); if (env) removeSheet(env); },
    'confirm-remove': (el) => { post('removeEnvironment', { id: el.dataset.id }); if (S.selectedEnv === el.dataset.id) S.selectedEnv = null; closeModal(); },
    'copy': (el) => copyText(el.dataset.text),
    'open-record': (el) => openRecord(el.dataset.id),
    'open-log': (el) => post('openLog', { id: el.dataset.id, environmentId: el.dataset.env || null }),
    'retry': (el) => post('retry', { id: el.dataset.id }),
    'dismiss-run': () => { S.current = null; renderDeploy(); },
    'source': (el) => { if (!el.disabled) { S.draft.source = el.dataset.value; S.draftTouched = true; changed(); } },
    'mode': (el) => { if (!el.disabled) { S.draft.mode = el.dataset.value; S.draftTouched = true; changed(); } },
    'dbsync': (el) => { if (!el.disabled) { S.draft.dbSync = el.dataset.value; S.draftTouched = true; changed(); } },
    'toggle': (el) => { S.draft[el.dataset.key] = !S.draft[el.dataset.key]; S.draftTouched = true; changed(); },
    'toggle-target': (el) => {
      const id = el.dataset.id;
      const t = S.draft.targets;
      S.draft.targets = t.includes(id) ? t.filter(x => x !== id) : t.concat(id);
      S.draftTouched = true;
      changed();
    },
    'select-connected': () => { S.draft.targets = S.envs.filter(e => e.status === 'Connected').map(e => e.id); S.draftTouched = true; changed(); },
    'select-none': () => { S.draft.targets = []; changed(); },
    'pick-package': () => { S.pickReq++; post('pickPackage', { requestId: S.pickReq }); },
    'use-package': (el) => { S.draft.packagePath = el.dataset.path; S.draft.packageInfo = null; S.draft.source = 'package'; S.draftTouched = true; changed(); },
    'deploy': () => startDeploy(),
    'cancel-deploy': () => post('cancelDeploy'),
    'scrim': (el, ev) => { if (ev.target === el) closeModal(); },
    'close': () => closeModal(),
    'palette-run': (el) => runPalette(Number(el.dataset.index)),
    'confirm-check': (el) => {
      const set = S.modal.checked;
      if (set.has(el.dataset.id)) set.delete(el.dataset.id); else set.add(el.dataset.id);
      el.querySelector('.check').classList.toggle('on', set.has(el.dataset.id));
      $('#confirm-go').disabled = !S.modal.targets.every(id => set.has(id));
    },
    'confirm-go': () => {
      const targets = S.modal.targets.map(envById).filter(Boolean);
      const tenants = [...new Set(targets.map(t => t.tenantId).filter(Boolean))];
      closeModal();
      post('deploy', { draft: draftPayload(), confirmedTenants: tenants });
    },
    'form-group': (el) => { S.modal.group = el.dataset.group; $$('#f-group .chip').forEach(c => c.setAttribute('aria-pressed', String(c === el))); },
    'form-auth': (el) => { S.modal.auth = el.dataset.value; $$('#f-auth .radio-card').forEach(c => c.setAttribute('aria-pressed', String(c === el))); },
    'form-method': (el) => {
      S.modal.method = el.dataset.value;
      $$('#f-method .radio-card').forEach(c => c.setAttribute('aria-pressed', String(c === el)));
      $('#f-pipeline-field').classList.toggle('hidden', el.dataset.value !== 'ado');
      const auth = $('#f-auth'); if (auth) auth.closest('.field').classList.toggle('hidden', el.dataset.value === 'ado');
    },
    'disclose': (el) => { const open = el.getAttribute('aria-expanded') !== 'true'; el.setAttribute('aria-expanded', String(open)); $('#f-more').classList.toggle('hidden', !open); },
    'save-env': (el) => {
      const url = $('#f-url').value.trim();
      const error = $('#form-error');
      if (!url) { $('#f-url').classList.add('invalid'); error.textContent = 'Enter the environment URL.'; error.classList.remove('hidden'); return; }
      el.disabled = true;
      post('saveEnvironment', {
        environment: {
          id: el.dataset.id || null, url, name: $('#f-name').value.trim(), group: S.modal.group, method: S.modal.method,
          accountHint: ($('#f-hint') || {}).value || '', tenantLabel: ($('#f-tenant') || {}).value || '', pipelineTarget: ($('#f-pipeline') || {}).value || '',
        },
        deviceCode: S.modal.auth === 'device',
      });
      setTimeout(() => { if (el.isConnected) el.disabled = false; }, 1500);
    },
    'settings-toggle': (el) => { S.modal.confirm = !S.modal.confirm; $('#s-confirm').classList.toggle('on', S.modal.confirm); },
    'clear-token': (el) => { S.modal.clearToken = true; el.closest('.help').textContent = 'The token will be removed when you save.'; },
    'save-settings': () => {
      const pipeline = parseInt($('#s-pipeline').value, 10);
      post('saveSettings', {
        settings: {
          pacPath: $('#s-pac').value.trim(), adoOrganizationUrl: $('#s-org').value.trim(), adoProject: $('#s-project').value.trim(),
          adoPipelineId: isFinite(pipeline) && pipeline > 0 ? pipeline : null, adoTargetParameter: $('#s-param').value.trim(), adoBranch: $('#s-branch').value.trim(),
          adoToken: $('#s-token').value ? $('#s-token').value.trim() : null, clearAdoToken: S.modal.clearToken, confirmEveryDeployment: S.modal.confirm,
        },
      });
      closeModal();
    },
  };

  document.addEventListener('click', (ev) => {
    const el = ev.target.closest('[data-action]');
    if (!$('#menu') || !ev.target.closest('#menu')) {
      if (!(el && el.dataset.action === 'env-menu')) closeMenu();
    }
    if (el && el.closest('#menu')) closeMenu();
    if (!el) return;
    const tab = ev.target.closest('.tab');
    if (tab) return;
    if (el.tagName === 'A') ev.preventDefault();
    // Buttons inside a clickable card act on their own.
    if (el.dataset.action !== 'select-env' && el.dataset.action !== 'scrim') ev.stopPropagation();
    const fn = actions[el.dataset.action];
    if (fn) fn(el, ev);
  });

  $$('.tab').forEach(t => t.addEventListener('click', () => setView(t.dataset.view)));

  document.addEventListener('keydown', (ev) => {
    if ((ev.ctrlKey || ev.metaKey) && ev.key.toLowerCase() === 'k') { ev.preventDefault(); if (S.modal && S.modal.kind === 'palette') closeModal(); else openPalette(); return; }
    if (ev.key === 'Escape') { if ($('#menu')) closeMenu(); else if (S.modal) closeModal(); else if (S.selectedEnv) { S.selectedEnv = null; renderWorkspace(); } return; }
    if ((ev.key === 'Enter' || ev.key === ' ') && ev.target.matches('[role="button"][data-action], [role="checkbox"][data-action], .h-row')) {
      ev.preventDefault();
      ev.target.click();
    }
  });

  // Elapsed timers: only text updates, no re-render.
  setInterval(() => $$('[data-since]').forEach(el => { el.textContent = duration(el.dataset.since); }), 1000);

  // ------------------------------------------------------------------ messages from Visual Studio

  const handlers = {
    state(m) {
      S.envs = m.environments || [];
      S.pac = m.pac || {};
      S.installingPac = !!m.installingPac;
      S.settings = m.settings || {};
      S.running = !!m.running;
      if (S.selectedEnv && !envById(S.selectedEnv)) S.selectedEnv = null;
      for (const id of Object.keys(S.signIn)) {
        const env = envById(id);
        if (!env) delete S.signIn[id];
      }
      changed();
      if (S.modal && S.modal.kind === 'signin') renderSignInSheet();
    },
    workspace(m) {
      if (m.scanning) { S.workspace.scanning = true; render(); return; }
      S.workspace = Object.assign({ models: [] }, m, { scanning: false });
      if (!S.draft.model && m.activeModel) {
        S.draft.model = m.activeModel;
        post('selectModel', { model: m.activeModel }); // remembered targets/mode for this project
      }
      defaultSource(modelByName(S.draft.model));
      if (S.draft.model && !modelByName(S.draft.model)) S.draft.model = null;
      changed();
    },
    preference(m) {
      if (m.model && m.model === S.draft.model) { applyPreference(m.preference); changed(); }
    },
    readiness(m) {
      if (m.requestId !== S.readinessReq) return;
      S.readiness = m;
      renderPill();
      if (S.view === 'deploy') renderDeploy();
    },
    deployment(m) {
      S.current = m.record;
      S.running = !!m.running;
      const i = S.history.findIndex(r => r.id === m.record.id);
      if (i >= 0) S.history[i] = m.record; else S.history.unshift(m.record);
      if (S.running && S.view !== 'deploy' && S.view !== 'activity') { /* keep the user where they are */ }
      render();
    },
    history(m) { S.history = m.records || []; render(); },
    modelOp(m) {
      if (m.state === 'running' && (!S.modelOp || S.modelOp.state !== 'running' || S.modelOp.model !== m.model)) S.modelOp = { op: m.op, model: m.model, lines: [], state: 'running' };
      if (!S.modelOp) S.modelOp = { op: m.op, model: m.model, lines: [] };
      S.modelOp.state = m.state;
      if (m.state === 'running' && m.line) S.modelOp.lines.push(m.line);
      if (m.state === 'failed') S.modelOp.error = m.line;
      if (m.result) S.modelOp.result = m.result;
      if (m.state !== 'running') toast(m.state === 'done' ? 'ok' : 'error', S.modelOp.op + ' ' + (m.state === 'done' ? 'finished' : 'failed'), m.state === 'done' ? m.model : m.line);
      if (S.view !== 'models') setView('models'); else render();
    },
    modelImportPreview(m) { importSheet(m); },
    pacInstall(m) {
      S.pacInstall = { state: m.state, line: m.line || (m.state === 'running' ? S.pacInstall.line : null) };
      S.installingPac = m.state === 'running';
      render();
    },
    signIn(m) {
      S.signIn[m.id] = Object.assign({}, S.signIn[m.id], { state: m.state, message: m.message }, m.state === 'code' ? { code: m.code, url: m.url } : {});
      if (m.state === 'done' || m.state === 'failed' || m.state === 'canceled') {
        const env = envById(m.id);
        if (!S.modal || S.modal.kind !== 'signin' || S.modal.id !== m.id) {
          toast(m.state === 'done' ? 'ok' : 'warn', (env ? env.name + ': ' : '') + (m.state === 'done' ? 'connected' : m.state === 'canceled' ? 'sign-in canceled' : 'not connected'), m.message);
        }
        // Finished entries stay (the sign-in sheet reads them); only waiting/code/validating count as busy.
      }
      if (S.modal && S.modal.kind === 'signin' && S.modal.id === m.id) renderSignInSheet();
      render();
    },
    environmentSaved(m) {
      const modal = S.modal;
      if (modal && modal.kind === 'env' && modal.isNew && modal.method !== 'ado') {
        S.signIn[m.id] = { state: 'waiting', message: 'Starting…' };
        signInSheet(m.id);
      } else {
        closeModal();
        toast('ok', 'Environment saved', null);
      }
      S.selectedEnv = m.id;
    },
    formError(m) {
      const error = $('#form-error');
      if (!error) { toast('error', 'Not saved', m.message); return; }
      error.textContent = m.message;
      error.classList.remove('hidden');
      const url = $('#f-url'); if (url) url.classList.add('invalid');
      const btn = $('[data-action="save-env"]'); if (btn) btn.disabled = false;
    },
    packagePicked(m) {
      if (m.requestId !== S.pickReq) return;
      S.draft.packagePath = m.path;
      S.draft.packageInfo = { size: m.size, modified: m.modified, problem: m.problem };
      S.draft.source = 'package';
      S.draftTouched = true;
      changed();
    },
    draft(m) {
      const d = m.draft || {};
      Object.assign(S.draft, {
        model: d.model && modelByName(d.model) ? d.model : S.draft.model,
        mode: d.mode || S.draft.mode, dbSync: d.dbSync || S.draft.dbSync, source: d.source || 'package',
        packagePath: d.packagePath || null, packageInfo: null, targets: (d.targets || []).filter(id => envById(id)),
      });
      S.draftTouched = true;
      setView('deploy');
      changed();
      if (m.note) toast('info', 'Retry prepared', m.note + ' Review and deploy.');
    },
    navigate(m) { setView(m.view); },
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
