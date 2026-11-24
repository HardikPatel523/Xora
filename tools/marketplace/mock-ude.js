// Mock Visual Studio host for screenshots: answers the page like UdeManagerController would.
(function () {
  const listeners = [];
  const errors = [];
  window.__errors = errors;
  window.addEventListener('error', e => errors.push(e.message));
  const scenario = (location.hash || '#workspace').slice(1).split(',');
  const has = (s) => scenario.includes(s);
  const iso = (minAgo) => new Date(Date.now() - minAgo * 60000).toISOString();
  const caps = { available: true, reason: null, incremental: true, full: true, syncOnly: true, dbSync: true, localPackage: true };
  const ids = { pos: 'a'.repeat(31) + '1', scm: 'b'.repeat(31) + '2', cust: 'c'.repeat(31) + '3', intg: 'd'.repeat(31) + '4' };
  const envs = has('empty') ? [] : [
    { id: ids.pos, name: 'POS Development', url: 'https://pos-dev.crm4.dynamics.com/', host: 'pos-dev.crm4.dynamics.com', group: 'Internal', tenantId: '11111111-2222-4333-8444-555555555555', tenantLabel: 'Contoso', account: 'developer@contoso.com', erpUrl: 'https://pos-dev.operations.eu.dynamics.com/', erpVersion: '10.0.2428.63', method: 'pac', profile: 'xora-aaaaaaaaaaaa', status: 'Connected', statusMessage: 'Connected.', lastValidated: iso(14), lastDeployment: iso(180), lastUsed: iso(10), environmentId: 'e1e1e1e1-2222-4333-8444-555555555555', organizationId: '0f0f0f0f-2222-4333-8444-555555555555', friendlyName: 'POS Dev', capabilities: caps, preferredModel: 'FleetManagement' },
    { id: ids.scm, name: 'SCM Development', url: 'https://scm-dev.crm4.dynamics.com/', host: 'scm-dev.crm4.dynamics.com', group: 'Internal', tenantId: '11111111-2222-4333-8444-555555555555', tenantLabel: 'Contoso', account: 'dev.scm@contoso.com', erpUrl: 'https://scm-dev.operations.eu.dynamics.com/', erpVersion: '10.0.2428.63', method: 'pac', profile: 'xora-bbbbbbbbbbbb', status: 'Connected', statusMessage: 'Connected.', lastValidated: iso(50), lastDeployment: iso(2000), lastUsed: iso(60), capabilities: caps },
    { id: ids.cust, name: 'Fabrikam Dev', url: 'https://fabrikam-dev.crm.dynamics.com/', host: 'fabrikam-dev.crm.dynamics.com', group: 'Customer', tenantId: '99999999-2222-4333-8444-555555555555', tenantLabel: 'Fabrikam', account: 'guest.dev@fabrikam.com', erpUrl: 'https://fabrikam-dev.operations.dynamics.com/', erpVersion: '10.0.2345.102', method: 'pac', profile: 'xora-cccccccccccc', status: 'AuthenticationRequired', statusMessage: 'The sign-in expired or needs another step (MFA, consent). Sign in again.', lastValidated: iso(4000), lastUsed: iso(3000), capabilities: caps },
    { id: ids.intg, name: 'Integration Test', url: 'https://int-test.crm.dynamics.com/', host: 'int-test.crm.dynamics.com', group: 'Testing', tenantId: null, method: 'ado', pipelineTarget: 'int-test', status: 'NotChecked', lastUsed: null, capabilities: { available: true, incremental: false, full: true, syncOnly: false, dbSync: false, localPackage: false } },
  ];
  const stage = (key, title, state, detail, start, end) => ({ key, title, state, detail, started: start != null ? iso(start) : null, ended: end != null ? iso(end) : null });
  const running = {
    id: 'f'.repeat(32), model: 'FleetManagement', mode: 'Incremental', dbSync: 'Full', source: 'package', method: 'pac',
    packagePath: 'C:\\Builds\\FleetManagement\\bin\\FleetManagement.zip', packageHash: '3fa1c2b0d9e8f7a6b5c4d3e2f1a0b9c8d7e6f5a4b3c2d1e0f9a8b7c6d5e4f3a2', packageSize: '18.4 MB',
    commit: '9c1e2d3f4a5b6c7d8e9f0a1b2c3d4e5f6a7b8c9d', started: iso(6), state: 'Running', hasLog: true,
    stages: [stage('package', 'Verify package', 'Done', 'FleetManagement.zip · 18.4 MB · sha256 3fa1c2b0d9e8', 6, 6)],
    targets: [
      { environmentId: ids.pos, name: 'POS Development', url: envs[0] && envs[0].url, tenantId: '11111111-2222-4333-8444-555555555555', account: 'developer@contoso.com', state: 'Succeeded', verified: true, operationId: '6a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d', started: iso(6), ended: iso(3),
        stages: [stage('identity', 'Verify identity and tenant', 'Done', 'developer@contoso.com · tenant 11111111-2222-4333-8444-555555555555', 6, 6), stage('upload', 'Upload package', 'Done', null, 6, 5), stage('deploy', 'Apply changes (incremental)', 'Done', 'The service reported the deployment complete.', 5, 3), stage('sync', 'Synchronize database', 'Done', 'Requested with the deployment; the service reported the operation complete.', 3, 3)] },
      { environmentId: ids.scm, name: 'SCM Development', url: 'https://scm-dev.crm4.dynamics.com/', tenantId: '11111111-2222-4333-8444-555555555555', account: 'dev.scm@contoso.com', state: 'Running', verified: false, operationId: '7b1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d', started: iso(3),
        stages: [stage('identity', 'Verify identity and tenant', 'Done', 'dev.scm@contoso.com · tenant 11111111-2222-4333-8444-555555555555', 3, 3), stage('upload', 'Upload package', 'Done', null, 3, 2), stage('deploy', 'Apply changes (incremental)', 'Running', 'Operation 7b1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d', 2), stage('sync', 'Synchronize database', 'Pending')] },
    ],
  };
  const failed = JSON.parse(JSON.stringify(running));
  failed.id = 'e'.repeat(32); failed.started = iso(1500); failed.ended = iso(1480); failed.state = 'Failed'; failed.mode = 'Full'; failed.dbSync = 'None';
  failed.targets = [{ environmentId: ids.cust, name: 'Fabrikam Dev', url: 'https://fabrikam-dev.crm.dynamics.com/', tenantId: '99999999-2222-4333-8444-555555555555', account: 'guest.dev@fabrikam.com', state: 'Failed', verified: false, error: 'EnvironmentNotInReadyState', suggestion: 'The environment is busy (another operation is running). Retry after a few minutes.', operationId: '1c1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d', started: iso(1500), ended: iso(1480),
    stages: [stage('identity', 'Verify identity and tenant', 'Done', 'guest.dev@fabrikam.com', 1500, 1500), stage('upload', 'Upload package', 'Done', null, 1500, 1495), stage('deploy', 'Apply package (full)', 'Failed', 'EnvironmentNotInReadyState', 1495, 1480)] }];
  const ok = JSON.parse(JSON.stringify(running));
  ok.id = 'd'.repeat(32); ok.started = iso(200); ok.ended = iso(180); ok.state = 'Succeeded'; ok.targets = [Object.assign({}, running.targets[0], { started: iso(200), ended: iso(180) })];
  const history = has('empty') ? [] : (has('running') ? [running, ok, failed] : [ok, failed]);

  function send(msg) { setTimeout(() => listeners.forEach(fn => fn({ data: JSON.parse(JSON.stringify(msg)) })), 0); }
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    addEventListener: (t, fn) => { if (t === 'message') listeners.push(fn); },
    postMessage: (m) => {
      if (m.type === 'ready') {
        send({ type: 'state', environments: envs, pac: { found: !has('nopac'), version: '2.15.1', source: 'msi', windowsBuild: !has('xplat'), path: 'C:\\Users\\dev\\AppData\\Local\\Microsoft\\PowerAppsCLI\\Microsoft.PowerApps.CLI.2.15.1\\tools\\pac.exe', problem: has('nopac') ? 'Power Platform CLI (pac) was not found. Install it from https://aka.ms/PowerAppsCLI.' : null }, settings: { confirmEveryDeployment: true, adoTargetParameter: 'environment', hasAdoToken: false }, running: has('running') });
        send({ type: 'history', records: history });
        if (has('modelop')) setTimeout(() => {
          send({ type: 'modelOp', state: 'running', op: 'replace', model: 'FleetManagement', line: 'Backing up FleetManagement to C:\\Users\\dev\\AppData\\Local\\Xora\\ude\\model-backups\\FleetManagement-20261123-071500.axmodel…' });
          send({ type: 'modelOp', state: 'running', op: 'replace', model: 'FleetManagement', line: "Deleting the installed FleetManagement: answer Y in ModelUtil's console window." });
          send({ type: 'modelOp', state: 'running', op: 'replace', model: 'FleetManagement', line: 'Installation Finished Successfully' });
          send({ type: 'modelOp', state: 'done', op: 'replace', model: 'FleetManagement', result: { backup: 'C:\\Users\\dev\\AppData\\Local\\Xora\\ude\\model-backups\\FleetManagement-20261123-071500.axmodel', nextSteps: ['In Visual Studio: Extensions › Dynamics 365 › Model Management › Refresh models.', 'Build it: Extensions › Dynamics 365 › Build models, select FleetManagement.', 'Then synchronize the database (Extensions › Dynamics 365 › Synchronize database), or deploy it to a UDE from the Deploy tab.'] } });
        }, 300);
        send({ type: 'workspace', scanning: false, activeModel: 'FleetManagement', commit: '9c1e2d3f4a5b6c7d8e9f0a1b2c3d4e5f6a7b8c9d', notes: [], models: [
          { name: 'FleetManagement', displayName: 'FleetManagement', package: 'FleetManagement', projects: ['FleetManagement'], inSolution: true, solutionRoot: null, canCompile: false, customDependencies: ['FleetManagementExtension'], missingDependencies: [], packages: [], installed: { canPackage: true, problem: null, built: new Date(Date.now() - 3600e3).toISOString(), changed: new Date(Date.now() - (has('stale') ? 600e3 : 7200e3)).toISOString(), stale: has('stale'), root: 'C:\\AOSService\\PackagesLocalDirectory', canBuild: true } },
          { name: 'FleetManagementUnitTests', displayName: 'Fleet Management Unit Tests', package: 'FleetManagementUnitTests', projects: ['FleetManagementUnitTests'], inSolution: true, canCompile: false, customDependencies: ['FleetManagement'], missingDependencies: [], packages: [] },
          { name: 'FleetManagementExtension', displayName: 'Fleet Management Extension', package: 'FleetManagementExtension', projects: [], inSolution: false, publisher: 'Contoso', installed: { canPackage: true, built: new Date(Date.now() - 86400e3 * 3).toISOString(), changed: new Date(Date.now() - 86400e3 * 4).toISOString(), stale: false, root: 'C:\\AOSService\\PackagesLocalDirectory', canBuild: true }, canCompile: true, solutionRoot: 'C:\\Repos\\Foundation', customDependencies: [], missingDependencies: [], packages: ['C:\\Repos\\Foundation\\bin\\FleetManagementExtension.zip'] },
        ] });
        if (has('running')) send({ type: 'deployment', record: running, running: true });
      }
      if (m.type === 'selectModel') send({ type: 'preference', model: m.model, preference: has('instpref') ? { model: m.model, targets: [ids.pos, ids.scm], mode: 'Full', dbSync: 'Module', source: 'installed', packagePath: null, incrementalCompile: true } : has('pref') ? { model: m.model, targets: [ids.pos, ids.scm], mode: 'Incremental', dbSync: 'Full', source: 'package', packagePath: 'C:\\Builds\\FleetManagement\\bin\\FleetManagement.zip', incrementalCompile: true } : null });
      if (m.type === 'readiness') {
        const targets = m.draft.targets.map(id => envs.find(e => e.id === id));
        const issues = [];
        for (const t of targets) {
          if (t.status === 'AuthenticationRequired') issues.push({ severity: 'blocker', title: t.name + ': sign-in required', detail: t.statusMessage, action: 'signin', environmentId: t.id });
          if (t.status === 'NotChecked' && t.method !== 'ado') issues.push({ severity: 'blocker', title: t.name + ': connection not checked', action: 'validate', environmentId: t.id });
        }
        if (m.draft.source === 'installed') { issues.push({ severity: 'info', title: 'Builds FleetManagement first', detail: 'Microsoft\u2019s model build (X++ compiler, labels, reports, best practices) runs on the current metadata; nothing is packaged or deployed unless it succeeds.' }); issues.push({ severity: 'info', title: 'Version compatibility is not verifiable locally', detail: 'The binaries are built against this machine\u2019s application version. Make sure the target (version on its card) is the same or newer.' }); } else if (m.draft.mode !== 'SyncOnly' && !m.draft.packagePath && !targets.some(t => t.method === 'ado')) issues.push({ severity: 'blocker', title: 'Choose a deployable package', detail: "A .zip produced by 'pac package compile --package-type erp' or the 'Create Deployable Package' pipeline task.", action: 'package' });
        if (m.draft.model === 'FleetManagement') issues.push({ severity: 'info', title: 'Depends on custom packages', detail: 'FleetManagementExtension must already be deployed on the target (or be in this package), in dependency order.' });
        if (m.draft.packagePath) issues.push({ severity: 'info', title: 'Version compatibility is not verifiable locally', detail: 'Make sure the package was compiled against the target’s application version (shown on its card).' });
        send({ type: 'readiness', requestId: m.requestId, issues, blockers: issues.filter(i => i.severity === 'blocker').length, warnings: issues.filter(i => i.severity === 'warning').length });
      }
    },
  };
})();
