(function () {
  const listeners = [];
  const ago = (h) => new Date(Date.now() - h * 3600e3).toISOString();
  const send = (m) => setTimeout(() => listeners.forEach(fn => fn({ data: JSON.parse(JSON.stringify(m)) })), 0);
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    addEventListener: (t, fn) => { if (t === 'message') listeners.push(fn); },
    postMessage: (m) => {
      if (m.type !== 'ready') return;
      send({ type: 'models', scanning: false, available: true, store: 'C:\\AOSService\\PackagesLocalDirectory', models: [
        { name: 'ContosoCore', displayName: 'Contoso Core', package: 'ContosoCore', publisher: 'Contoso', built: ago(26), stale: false, locked: [] },
        { name: 'FleetManagementExtension', displayName: 'Fleet Management Extension', package: 'FleetManagementExtension', publisher: 'Contoso', built: ago(0.1), stale: false, locked: [] },
        { name: 'FleetManagementUnitTests', displayName: 'Fleet Management Unit Tests', package: 'FleetManagementUnitTests', publisher: 'Contoso', built: ago(50), stale: true, locked: [] },
      ] });
      setTimeout(() => {
        const op = (state, line, result) => send({ type: 'modelOp', state, op: 'replace', model: 'FleetManagementExtension', line, result });
        op('running', 'Backing up FleetManagementExtension to C:\\Users\\dev\\AppData\\Local\\Xora\\ude\\model-backups\\FleetManagementExtension-20261123-101500.axmodel…');
        op('running', "Deleting the installed FleetManagementExtension: answer Y in ModelUtil's console window.");
        op('running', 'Deleted. Backup: C:\\Users\\dev\\AppData\\Local\\Xora\\ude\\model-backups\\FleetManagementExtension-20261123-101500.axmodel');
        op('running', 'Importing FleetManagementExtension-1.2.axmodel…');
        op('running', 'Installation Finished Successfully');
        op('done', null, { backup: 'C:\\Users\\dev\\AppData\\Local\\Xora\\ude\\model-backups\\FleetManagementExtension-20261123-101500.axmodel', nextSteps: ['In Visual Studio: Extensions › Dynamics 365 › Model Management › Refresh models.', 'Build it (Extensions › Dynamics 365 › Build models, select FleetManagementExtension) and synchronize the database, or deploy it with UDE Manager, which builds it first.'] });
      }, 200);
    },
  };
})();
