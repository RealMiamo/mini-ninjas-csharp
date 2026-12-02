window.__ERRORS = [];
window.onerror = function (m, s, l, c, e) { window.__ERRORS.push(m + ' @' + l + ':' + c); };
window.addEventListener('unhandledrejection', function (e) { window.__ERRORS.push('reject: ' + e.reason); });
window.pywebview = { api: new Proxy({}, { get: function (t, k) {
  return function () {
    if (k === 'achievements') return Promise.resolve(ACHV_PAYLOAD);
    return Promise.resolve({ ok: true });
  };
} }) };
window.addEventListener('load', function () { setTimeout(async function () {
  var out = [];
  try {
    if (typeof refreshAchievements !== 'function') throw new Error('refreshAchievements is not defined');
    if (typeof achvBadge !== 'function') throw new Error('achvBadge is not defined');
    if (typeof achvFilter !== 'function') throw new Error('achvFilter is not defined');
    await refreshAchievements();
    var list = document.getElementById('achv-list');
    var head = document.getElementById('achv-head');
    // ⚠ MEASURE WITH THE PANEL SHOWING. Every panel starts display:none, and render() also hides
    // the whole tab body until a game path is configured — which the stub has none of. A
    // getBoundingClientRect taken through either reports 0x0, so every size assertion would pass
    // vacuously. Reveal the ancestors, then switch the tab, then measure.
    document.getElementById('no-path').style.display = 'none';
    document.getElementById('tab-bar').style.display = 'flex';
    document.getElementById('tab-body').style.display = 'flex';
    switchTab('achv');
    out.push('rows=' + list.querySelectorAll('.achv-row').length);
    out.push('badges=' + list.querySelectorAll('svg.achv-badge').length);
    out.push('imgBadges=' + list.querySelectorAll('img.achv-badge').length);
    // ⚠ A BROKEN IMAGE IS SILENT. A corrupt or wrongly-typed file renders as an empty box with no
    // error anywhere, so wait for every <img> to settle and report what actually decoded.
    var imgs = Array.prototype.slice.call(list.querySelectorAll('img.achv-badge'));
    await Promise.all(imgs.map(function (im) {
      if (im.complete) return null;
      return new Promise(function (res) { im.onload = im.onerror = res; });
    }));
    out.push('imgDecoded=' + imgs.filter(function (im) { return im.naturalWidth > 0; }).length);
    out.push('imgBroken=' + JSON.stringify(imgs.filter(function (im) {
      return im.naturalWidth === 0; }).map(function (im) { return im.alt; })));
    var nat = {};
    imgs.forEach(function (im) {
      if (!im.naturalWidth) return;
      var k = im.naturalWidth + 'x' + im.naturalHeight;
      nat[k] = (nat[k] || 0) + 1;
    });
    out.push('imgNaturalSizes=' + JSON.stringify(nat));
    // every row must have exactly one badge, drawn or real
    out.push('rowsMissingBadge=' + Array.prototype.filter.call(
      list.querySelectorAll('.achv-row'),
      function (r) { return r.querySelectorAll('.achv-badge').length !== 1; }).length);
    var b0 = list.querySelector('.achv-badge');
    var bb = b0.getBoundingClientRect();
    out.push('badgeSize=' + Math.round(bb.width) + 'x' + Math.round(bb.height));
    // the panel must be a column: it is listed by id in the shared panel rule, and leaving it out
    // laid head and list side by side, which showed up here as a 175px first row
    out.push('panelDir=' + getComputedStyle(document.getElementById('achv-panel')).flexDirection);
    out.push('rowHeights=' + Array.prototype.map.call(
      list.querySelectorAll('.achv-row'),
      function (r) { return Math.round(r.getBoundingClientRect().height); })
      .filter(function (h, i, a) { return a.indexOf(h) === i; }).sort(function (x, y) { return x - y; }));
    out.push('listScrolls=' + (list.scrollHeight > list.clientHeight));
    out.push('titleFont=' + getComputedStyle(list.querySelector('.achv-name')).fontSize);
    out.push('descFont=' + getComputedStyle(list.querySelector('.achv-desc')).fontSize);
    out.push('iconHint=' + (head.textContent.indexOf('Icons folder') >= 0));
    // the slot picker: which save is being shown must be visible, or a freshly earned achievement
    // sitting in another slot looks like a bug in the game
    var sel = document.getElementById('achv-slot');
    out.push('slotOptions=' + sel.options.length);
    out.push('slotSelected=' + JSON.stringify(sel.value) + ' ' + JSON.stringify(sel.selectedOptions[0].textContent));
    out.push('slotDisabled=' + Array.prototype.filter.call(sel.options, function (o) { return o.disabled; }).length);
    out.push('headNamesSlot=' + (head.textContent.indexOf('SLOT 1') >= 0));
    // one auto margin only, or the header controls scatter
    out.push('slotPickerRight=' + (sel.getBoundingClientRect().left >
      document.querySelector('#achv-panel .mhdr').getBoundingClientRect().width / 2));
    out.push('earnedRows=' + list.querySelectorAll('.achv-row:not(.locked)').length);
    out.push('lockedRows=' + list.querySelectorAll('.achv-row.locked').length);
    out.push('progressBars=' + list.querySelectorAll('.achv-prog').length);
    out.push('pct=' + (head.querySelector('.achv-bigpct b') || {}).textContent);
    out.push('sub=' + (head.querySelector('.achv-bigpct span') || {}).textContent);
    out.push('tiers=' + (head.querySelector('.achv-tiers') || {}).textContent);
    var empty = [];
    list.querySelectorAll('svg.achv-badge').forEach(function (s, i) {
      if (s.querySelectorAll('g path, g circle').length === 0) empty.push(i);
    });
    out.push('glyphlessBadges=' + JSON.stringify(empty));
    // the C# table names a glyph per achievement; achvBadge falls back to 'star' for an unknown
    // name, so a typo on either side shows a plausible WRONG icon instead of failing. Compare the
    // two lists head-on rather than trusting the rendered result.
    var missing = ACHV_PAYLOAD.items.map(function (a) { return a.Glyph; })
      .filter(function (g, i, arr) { return arr.indexOf(g) === i; })
      .filter(function (g) { return !Object.prototype.hasOwnProperty.call(ACHV_GLYPH, g); });
    out.push('unknownGlyphNames=' + JSON.stringify(missing));
    out.push('unusedGlyphs=' + JSON.stringify(Object.keys(ACHV_GLYPH).filter(function (k) {
      return !ACHV_PAYLOAD.items.some(function (a) { return a.Glyph === k; }); })));
    achvFilter('got'); out.push('filterGot=' + list.querySelectorAll('.achv-row').length);
    achvFilter('not'); out.push('filterNot=' + list.querySelectorAll('.achv-row').length);
    achvFilter('all'); out.push('filterAll=' + list.querySelectorAll('.achv-row').length);
    var btn = document.querySelector('.tab[data-tab="achv"]');
    out.push('navButton=' + (btn ? JSON.stringify(btn.textContent) : 'MISSING'));
    switchTab('achv');
    out.push('panelDisplay=' + getComputedStyle(document.getElementById('achv-panel')).display);
    out.push('navActive=' + btn.classList.contains('active'));
    var ids = ['mods-panel', 'browse-panel', 'shader-panel', 'shaders-panel', 'fixes-panel',
               'achv-panel', 'updates-panel', 'socials-panel'];
    out.push('visiblePanels=' + JSON.stringify(ids.filter(function (id) {
      return getComputedStyle(document.getElementById(id)).display !== 'none';
    })));
    var r = list.querySelectorAll('.achv-row');
    out.push('row1=' + JSON.stringify(r[1].textContent.replace(/\s+/g, ' ').trim()));
    out.push('row21=' + JSON.stringify(r[21].textContent.replace(/\s+/g, ' ').trim()));
    out.push('row35=' + JSON.stringify(r[35].textContent.replace(/\s+/g, ' ').trim()));
  } catch (e) { out.push('THREW: ' + (e && e.message || e)); }
  out.push('jsErrors=' + JSON.stringify(window.__ERRORS));
  var pre = document.createElement('pre'); pre.id = 'RESULT';
  pre.textContent = out.join('\n'); document.body.appendChild(pre);
}, 400); });
