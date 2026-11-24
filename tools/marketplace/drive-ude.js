// Drives the page into a scenario for a screenshot, then records errors in the DOM for --dump-dom.
(function () {
  const scenario = (location.hash || '#workspace').slice(1).split(',');
  const has = (s) => scenario.includes(s);
  const click = (sel) => { const el = document.querySelector(sel); if (el) el.click(); };
  setTimeout(() => {
    if (has('deploy')) click('.tab[data-view="deploy"]');
    if (has('activity')) click('.tab[data-view="activity"]');
    if (has('detail')) click('.env-card[data-id]');
  }, 120);
  setTimeout(() => {
    if (has('pick')) { document.querySelectorAll('.target')[0].click(); }
    if (has('select-record')) click('.h-row');
    if (has('add')) click('[data-action="add-env"]');
    if (has('palette')) document.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true }));
  }, 300);
  setTimeout(() => {
    if (has('confirm')) { document.querySelectorAll('.target')[1].click(); }
  }, 500);
  setTimeout(() => {
    if (has('confirm')) { const b = document.querySelector('[data-action="deploy"]'); if (b) { b.disabled = false; b.click(); } }
    const marker = document.createElement('pre');
    marker.id = 'harness-errors'; if (!window.__errors.length) marker.style.display = 'none'; else marker.style.cssText = 'position:fixed;top:0;left:0;right:0;background:#c00;color:#fff;font:14px monospace;padding:8px;z-index:999;white-space:pre-wrap';
    marker.textContent = 'ERRORS:' + JSON.stringify(window.__errors);
    document.body.appendChild(marker);
  }, 900);
})();

