// Mock Visual Studio host for the Trace Explorer screenshot: a fictional sales invoice posting in the Contoso demo
// company USMF (standard application names, made-up values). No customer data. Errors are collected in #mock-errors.
(function () {
  const listeners = [];
  const errors = [];
  window.addEventListener('error', (e) => errors.push(e.message + ' @' + e.lineno));
  window.__mockErrors = errors;
  const slow = location.hash.includes('slow');
  const post = (m) => setTimeout(() => listeners.forEach((fn) => fn({ data: JSON.parse(JSON.stringify(m)) })), slow && m.type === 'traceChildren' ? 40 + Math.random() * 160 : 0);

  // id, parent, kind (s/r/m/q), owner, member, dur, excl, extra
  const N = {};
  let next = 1;
  const add = (parent, k, owner, member, dur, excl, extra) => {
    const id = next++;
    N[id] = Object.assign({ id, parent, k, owner, member, dur, excl: excl == null ? dur : excl, kids: [], start: 0 }, extra || {});
    if (parent) N[parent].kids.push(id);
    return id;
  };
  const cap = (node, slot, name, text, extra) => Object.assign({ src: 'bind', name, op: '=', text, node, slot, sqlType: 'nvarchar', length: 42 }, extra || {});
  const inf = (node, slot, name, text, type, evidence) => ({ src: 'inferred', name, op: '≈', text, node, slot, paramType: type, evidence });

  const s1 = add(0, 's', 'Session 1042', null, 2934.6, 0, { user: 'User 1', userMasked: true, userIndex: 0 });
  const s2 = add(0, 's', 'Session 1057', null, 812.4, 0, { user: 'User 2', userMasked: true, userIndex: 1 });
  const s3 = add(0, 's', 'Session 1063', null, 96.1, 0, { user: 'User 3', userMasked: true, userIndex: 2 });
  const r1 = add(s1, 'r', 'Request', '10:41:07.233', 2934.6);
  add(s2, 'r', 'Request', '10:41:09.870', 812.4);
  add(s3, 'r', 'Request', '10:41:12.015', 96.1);
  add(r1, 'm', 'SalesFormLetter', 'construct', 0.42, 0.18, { model: 'ApplicationSuite' });
  const run = add(r1, 'm', 'SalesFormLetter_Invoice', 'run', 2918.3, 4.1, { model: 'ApplicationSuite' });
  const st = add(run, 'm', 'SalesTable', 'find', 1.94, 0.31, { model: 'ApplicationSuite', hasSql: true });
  const stq = add(st, 'q', 'SELECT', 'SALESTABLE', 1.63, 1.63, { fetches: 1 });
  N[st].values = [inf(stq, 3, '_salesId', 'SO-001234', 'SalesId', 'The select at line 12 compares salesTable.SalesId == _salesId; the statement bound SALESID (placeholder 3), and _salesId is not assigned in the method.')];
  N[stq].values = [cap(stq, 3, 'SALESID', 'SO-001234')];
  N[stq].sql = 'SELECT TOP 1 T1.SALESID,T1.CUSTACCOUNT,T1.SALESSTATUS,T1.CURRENCYCODE,T1.RECVERSION,T1.RECID FROM SALESTABLE T1 WHERE (((PARTITION=?) AND (DATAAREAID=?)) AND (SALESID=?))';
  N[stq].captured = [cap(stq, 1, 'PARTITION', '5637144576', { system: true, sqlType: 'bigint' }), cap(stq, 2, 'DATAAREAID', 'usmf', { system: true }), cap(stq, 3, 'SALESID', 'SO-001234')];
  const ctrl = add(run, 'm', 'FormLetterServiceController', 'runOperation', 2894.7, 2.4, { model: 'ApplicationSuite' });
  const create = add(ctrl, 'm', 'ContosoInvoiceJournalBuilder', 'createJournal', 2104.2, 11.8, { model: 'ContosoExtensions' });
  add(create, 'm', 'SalesLine', 'find', 412.6, 0, { n: 128, max: 9.8, model: 'ApplicationSuite' });
  const ct = add(create, 'm', 'CustTable', 'find', 1.21, 0.24, { model: 'ApplicationSuite', hasSql: true });
  const ctq = add(ct, 'q', 'SELECT', 'CUSTTABLE', 0.97, 0.97, { fetches: 1 });
  N[ct].values = [inf(ctq, 3, '_custAccount', 'US-004', 'CustAccount', 'The select at line 9 of the local source has `custTable.AccountNum == _custAccount`; its SQL on CUSTTABLE bound ACCOUNTNUM (placeholder 3), and _custAccount is not assigned in the method.')];
  N[ctq].values = [cap(ctq, 3, 'ACCOUNTNUM', 'US-004')];
  N[ctq].sql = 'SELECT TOP 1 T1.ACCOUNTNUM,T1.CUSTGROUP,T1.CURRENCY,T1.PARTY,T1.RECVERSION,T1.RECID FROM CUSTTABLE T1 WHERE (((PARTITION=?) AND (DATAAREAID=?)) AND (ACCOUNTNUM=?))';
  N[ctq].captured = [cap(ctq, 1, 'PARTITION', '5637144576', { system: true, sqlType: 'bigint' }), cap(ctq, 2, 'DATAAREAID', 'usmf', { system: true }), cap(ctq, 3, 'ACCOUNTNUM', 'US-004')];
  const dp = add(create, 'm', 'DirPartyTable', 'findRec', 0.88, 0.2, { model: 'ApplicationFoundation', hasSql: true });
  const dpq = add(dp, 'q', 'SELECT', 'DIRPARTYTABLE', 0.68, 0.68, { fetches: 1 });
  N[dp].values = [inf(dpq, 3, '_recId', '5637145329', 'RecId', 'Compared with dirPartyTable.RecId == _recId at line 7.')];
  N[dpq].values = [cap(dpq, 3, 'RECID', '5637145329', { sqlType: 'bigint' }), cap(dpq, 4, 'NAME', null, { masked: true })];
  N[dpq].sql = 'SELECT TOP 1 T1.NAME,T1.NAMEALIAS,T1.PRIMARYADDRESSLOCATION,T1.RECVERSION,T1.RECID FROM DIRPARTYTABLE T1 WHERE ((PARTITION=?) AND (RECID=?)) AND (NAME<>?)';
  N[dpq].captured = [cap(dpq, 1, 'PARTITION', '5637144576', { system: true, sqlType: 'bigint' }), cap(dpq, 2, 'RECID', '5637145329', { sqlType: 'bigint' }), cap(dpq, 3, 'NAME', null, { masked: true })];
  const it = add(create, 'm', 'InventTable', 'find', 0.74, 0.19, { model: 'ApplicationSuite', hasSql: true });
  const itq = add(it, 'q', 'SELECT', 'INVENTTABLE', 0.55, 0.55, { fetches: 1 });
  N[it].values = [inf(itq, 3, '_itemId', 'T0001', 'ItemId', 'Compared with inventTable.ItemId == _itemId at line 11.')];
  N[itq].values = [cap(itq, 3, 'ITEMID', 'T0001')];
  const ins = add(create, 'q', 'INSERT', 'CUSTINVOICEJOUR', 3.42, 3.42);
  N[ins].values = [cap(ins, 1, 'INVOICEID', 'CIV-000231'), cap(ins, 2, 'INVOICEACCOUNT', 'US-004'), cap(ins, 3, 'INVOICEAMOUNT', '18450.00', { sqlType: 'numeric' })];
  add(create, 'q', 'INSERT', 'CUSTINVOICETRANS', 141.9, 0, { n: 128, max: 2.7 });
  const lv = add(create, 'm', 'LedgerVoucher', 'end', 690.4, 8.6, { model: 'GeneralLedger' });
  add(lv, 'm', 'LedgerVoucherObject', 'post', 468.0, 0, { n: 4, max: 131.2, model: 'GeneralLedger' });
  add(lv, 'q', 'UPDATE', 'GENERALJOURNALACCOUNTENTRY', 213.7, 0, { n: 46, max: 9.1 });
  add(ctrl, 'm', 'SalesInvoicePost', 'postJournal', 781.5, 6.2, { model: 'ApplicationSuite' });
  add(ctrl, 'm', 'NumberSeq', 'num', 4.9, 1.1, { model: 'ApplicationFoundation', noExit: true });

  const row = (n) => {
    const r = { id: n.id, k: n.k, dur: n.dur, start: n.start, kids: n.kids.length };
    ['owner', 'member', 'model', 'user', 'userMasked', 'userIndex', 'n', 'max', 'fetches', 'noExit', 'values'].forEach((k) => { if (n[k] != null) r[k] = n[k]; });
    if (r.n) { r.kids = 0; } else r.excl = n.excl;
    if (n.k === 'q' && !r.values) r.values = [];
    return r;
  };

  const users = [{ index: 0, label: 'User 1', masked: true, sessions: 1, calls: 18342 }, { index: 1, label: 'User 2', masked: true, sessions: 1, calls: 5110 }, { index: 2, label: 'User 3', masked: true, sessions: 1, calls: 902 }];

  window.chrome = window.chrome || {};
  window.chrome.webview = {
    addEventListener: (t, fn) => { if (t === 'message') listeners.push(fn); },
    postMessage: (m) => {
      switch (m.type) {
        case 'ready':
          post({ type: 'theme', dark: location.hash.includes('dark'), background: location.hash.includes('dark') ? '#1f1f1f' : '#f5f5f5' });
          post({ type: 'perfOpen', preset: 'trace' });
          post({ type: 'traceResult', explorer: true, file: 'usmf-invoice-posting.etl', format: 'D365 F&O trace (.etl)', rows: 61240, skipped: 0, events: 24354, preAggregated: false, units: [], hasExclusive: true, hasMax: true, totalXppMs: 0, totalSqlMs: 0, warnings: [], matched: 0, xppTotal: 1184, sqlTotal: 312, xpp: [{ kind: 'X++', name: 'SalesTable::find', resolution: { status: 'resolved' } }], sql: [], callTree: [] });
          post({ type: 'traceIndex', file: 'usmf-invoice-posting.etl', bytes: 51380224, start: '2026-11-23 10:41:07', spanMs: 4870.2, events: 61240, calls: 23987, sql: 367, binds: 1204, build: '10.0.2095.32', elapsedMs: 912, warnings: [], matched: 0, masking: 'PersonalData', revealAll: false,
            users, sessions: [{ index: 0, label: '1042', user: 0, calls: 18342 }, { index: 1, label: '1057', user: 1, calls: 5110 }, { index: 2, label: '1063', user: 2, calls: 902 }],
            models: [{ index: 1, name: 'ApplicationSuite', calls: 15521 }, { index: 2, name: 'ApplicationFoundation', calls: 4410 }, { index: 3, name: 'GeneralLedger', calls: 3920 }, { index: 4, name: 'ContosoExtensions', calls: 136 }] });
          break;
        case 'perfInit':
          post({ type: 'perfContext', models: [], project: { name: null, problem: 'No active project' }, scope: {}, metadata: {}, hasScan: false, hasTrace: true });
          break;
        case 'traceChildren': {
          const kids = m.node === 0 ? [s1, s2, s3] : (N[m.node] ? N[m.node].kids : []);
          post({ type: 'traceChildren', requestId: m.requestId, parent: m.node, group: m.group || 0, offset: m.offset, total: kids.length, rows: kids.slice(m.offset, m.offset + m.limit).map((id) => row(N[id])) });
          break;
        }
        case 'traceDetail': {
          const n = N[m.node];
          const path = [];
          for (let p = n.parent; p; p = N[p].parent) path.unshift({ id: p, label: N[p].k === 'm' ? N[p].owner + '::' + N[p].member : N[p].k === 'r' ? 'Request ' + N[p].member : N[p].owner });
          post({ type: 'traceDetail', requestId: m.requestId, row: row(n), fullText: n.sql || (n.owner + '::' + n.member), sourceFile: n.k === 'm' ? `xppSource://Source/${n.model}\\Ax${n.owner.startsWith('Contoso') ? 'Class' : 'Table'}_${n.owner}.xpp` : null, sourceLine: 1,
            methodPath: n.k === 'm' ? `/${n.owner.startsWith('Contoso') ? 'Classes' : 'Tables'}/${n.owner}/Methods/${n.member}` : null, sourceNote: 'Local source in ' + (n.model || '') + '. It may differ from the traced build (10.0.2095.32).', thread: 7412,
            session: '1042@3108@@{6F1C…}', request: '0b5e3c1a-8d74-4c2e-9a51-2f7d6c80e913', prepareMs: 0.02, fetchMs: 0.11, modelDb: false,
            captured: n.captured || n.values || [], inferred: n.k === 'm' ? (n.values || []) : [], inferenceNote: null, path,
            totals: { count: n.k === 'm' ? 3 : 3, totalMs: n.dur * 2.6, exclusiveMs: n.excl * 2.6, maxMs: n.dur * 1.4 } });
          break;
        }
        case 'traceCode': {
          const n = N[m.node];
          const kid = (owner, k) => N[n.kids.find((id) => N[id].owner === owner && (!k || N[id].k === k))];
          const sqlNote = (line, node, start) => ({ line, start: start == null ? line : start, kind: 'sql', label: node.owner, table: node.member, count: node.n || 1, totalMs: node.dur, maxMs: node.max || node.dur, node: node.id, fetches: node.fetches, values: node.values || [] });
          const callNote = (line, node) => ({ line, kind: 'call', label: node.owner + '::' + node.member, count: node.n || 1, totalMs: node.dur, maxMs: node.max || node.dur, node: node.id });
          let code = { type: 'traceCode', requestId: m.requestId, node: m.node, available: false, reason: 'The method\'s source is not in the local metadata.' };
          if (n.owner === 'CustTable' && n.member === 'find') {
            code = { type: 'traceCode', requestId: m.requestId, node: m.node, available: true, path: '/Tables/CustTable/Methods/find', model: 'ApplicationSuite', unplaced: [], unplacedTotal: 0,
              lines: ['public static CustTable find(CustAccount _custAccount, boolean _forUpdate = false)', '{', '    CustTable custTable;', '', '    if (_custAccount)', '    {',
                '        custTable.selectForUpdate(_forUpdate);', '', '        select firstonly custTable', '            where custTable.AccountNum == _custAccount;', '    }', '', '    return custTable;', '}'],
              params: [{ line: 0, name: '_custAccount', type: 'CustAccount', value: n.values[0] }, { line: 0, name: '_forUpdate', type: 'boolean', value: null }],
              annotations: [sqlNote(9, kid('SELECT'), 8)] };
          } else if (n.owner === 'ContosoInvoiceJournalBuilder') {
            code = { type: 'traceCode', requestId: m.requestId, node: m.node, available: true, path: '/Classes/ContosoInvoiceJournalBuilder/Methods/createJournal', model: 'ContosoExtensions',
              unplaced: [], unplacedTotal: 0,
              lines: ['/// Builds the invoice journal for a sales order (Contoso extension).', 'public void createJournal(SalesId _salesId, CustAccount _invoiceAccount)', '{',
                '    CustInvoiceJour  custInvoiceJour;', '    CustInvoiceTrans custInvoiceTrans;', '    SalesLine        salesLine;', '',
                '    CustTable     custTable = CustTable::find(_invoiceAccount);', '    DirPartyTable party     = DirPartyTable::findRec(custTable.Party);', '',
                '    custInvoiceJour.InvoiceId      = this.nextInvoiceId();', '    custInvoiceJour.InvoiceAccount = custTable.AccountNum;', '    custInvoiceJour.insert();', '',
                '    for (int i = 1; i <= conLen(lineNums); i++)', '    {', '        salesLine = SalesLine::find(_salesId, conPeek(lineNums, i));',
                '        InventTable inventTable = InventTable::find(salesLine.ItemId);', '', '        custInvoiceTrans.initFromSalesLine(salesLine, custInvoiceJour);',
                '        custInvoiceTrans.insert();', '    }', '', '    ledgerVoucher.end();', '}'],
              params: [{ line: 1, name: '_salesId', type: 'SalesId', value: null }, { line: 1, name: '_invoiceAccount', type: 'CustAccount', value: null }],
              annotations: [callNote(7, kid('CustTable')), callNote(8, kid('DirPartyTable')), sqlNote(12, n.kids.map((id) => N[id]).find((x) => x.member === 'CUSTINVOICEJOUR')),
                callNote(16, kid('SalesLine')), callNote(17, kid('InventTable')), sqlNote(20, n.kids.map((id) => N[id]).find((x) => x.member === 'CUSTINVOICETRANS')), callNote(23, kid('LedgerVoucher'))] };
          }

          post(code);
          break;
        }
        case 'traceReveal':
          post({ type: 'traceRevealed', user: m.user == null ? -1 : m.user, node: m.node, slot: m.slot, text: m.user != null ? 'contoso.user@example.com' : 'Contoso Retail Seattle' });
          break;
        case 'traceSearch':
          post(m.query.toLowerCase().includes('builder')
            ? { type: 'traceSearch', requestId: m.requestId, query: m.query, total: 1, truncated: false, matches: [{ id: create, matched: 'name', label: 'ContosoInvoiceJournalBuilder::createJournal' }] }
            : m.query.toLowerCase().includes('dir')
            ? { type: 'traceSearch', requestId: m.requestId, query: m.query, total: 1, truncated: false, matches: [{ id: dpq, matched: 'statement', label: 'SELECT DIRPARTYTABLE' }] }
            : { type: 'traceSearch', requestId: m.requestId, query: m.query, total: 2, truncated: false, matches: [{ id: ct, matched: 'name', label: 'CustTable::find' }, { id: ctq, matched: 'value', label: 'SELECT CUSTTABLE' }] });
          break;
        case 'traceLocate': {
          const steps = [];
          const chain = [];
          for (let p = m.node; p; p = N[p].parent) chain.unshift(p);
          let parent = 0;
          for (const id of chain) { steps.push({ parent, item: (parent === 0 ? [s1, s2, s3] : N[parent].kids).indexOf(id), group: 0, member: -1, node: id }); parent = id; }
          post({ type: 'traceLocate', node: m.node, hidden: false, steps });
          break;
        }
        default: break;
      }
    },
  };

  // Drive: search a customer account, which reveals and selects CustTable::find; expand the SQL under it.
  window.addEventListener('load', () => {
    const q = () => document.getElementById('tx-q');
    const wait = (ms) => new Promise((r) => setTimeout(r, ms));
    (async () => {
      for (let i = 0; i < 50 && !q(); i++) await wait(50);
      if (!q()) { errors.push('explorer did not render'); return; }
      await wait(150);
      const sqlShot = location.hash.includes('sql') || location.hash.includes('builder');
      q().value = location.hash.includes('builder') ? 'ContosoInvoiceJournalBuilder' : location.hash.includes('sql') ? 'DIRPARTYTABLE' : 'CustTable::find';
      q().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await wait(600);
      if (sqlShot) { await wait(slow ? 2500 : 500); return finish(); }
      const chev = [...document.querySelectorAll('.tx-row.sel .tx-chev')][0];
      if (chev) chev.dispatchEvent(new MouseEvent('click', { bubbles: true }));
      await wait(200);
      for (const label of ['Session 1057']) {
        const r = [...document.querySelectorAll('.tx-row')].find((x) => x.textContent.includes(label));
        if (r) r.querySelector('.tx-chev').dispatchEvent(new MouseEvent('click', { bubbles: true }));
      }
      await wait(200);
      const sel = [...document.querySelectorAll('.tx-row')].find((x) => x.textContent.includes('CustTable') && !x.textContent.includes('×'));
      if (sel) sel.dispatchEvent(new MouseEvent('click', { bubbles: true }));
      await wait(300);
      finish();
    })();
    function finish() {
      const out = document.createElement('div');
      out.id = 'mock-errors';
      out.textContent = 'ERRORS:' + JSON.stringify(errors) + ' rows=' + document.querySelectorAll('.tx-row').length + ' selected=' + ((document.querySelector('.tx-row.sel') || {}).textContent || '').replace(/\s+/g, ' ').slice(0, 80);
      out.style.cssText = errors.length ? 'position:fixed;left:10px;bottom:10px;z-index:99;padding:8px;background:#c62828;color:#fff;font:12px monospace;max-width:90%' : 'display:none';
      document.body.appendChild(out);
    }
  });
})();
