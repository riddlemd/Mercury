// Preview drive: lets the agent operate the page in the preview pane (the gateway's drive_preview / annotate_preview /
// desktop_preview read). Two halves in one file:
//  * frameEngine(token): the engine that runs INSIDE the sandboxed frame (it is stringified into the page's srcdoc by the
//    pane, so it names nothing outside itself). It answers only messages from its parent that carry the frame's token.
//  * window.mercuryPreviewDrive: the app page's side. run() posts one command to a pane frame and waits for the engine's
//    answer; it checks the answer came from that frame's window with that frame's token.
// The wall stays: the frame keeps its opaque origin (no allow-same-origin), so nothing here lets the page reach the app.
// The engine ports the reference client's act engine (naming, durable refs with deltas, visibility, secret handling) and acts
// with synthetic events: Mercury has no trusted-input channel into a frame.

function frameEngine(token) {
  'use strict';
  var w = window, doc = document;
  if (w.__mercuryDriveToken === token) return;
  w.__mercuryDriveToken = token;

  var MAX_ELEMENTS = 120, MAX_MARKS = 600, REBIND_BAR = 0.6, SETTLE_MS = 220;
  var LOADING = 'Page is loading \u2014 call elements to see what is on it.';
  var holder = { book: [], coined: {}, url: null, aimed: null, nodes: [], field: [] };

  // ---- secrets: what a page holds that must never be read back to the agent -------------------------------------
  var secretName = /key|token|secret|password|auth|session|credential|one-time-code/;
  var looksSecret = function (v) { return secretName.test(String(v).toLowerCase()); };
  var passwordBoxes = new WeakSet();
  var isSecret = function (n) {
    var tag = n.tagName.toLowerCase(), type = (n.getAttribute('type') || '').toLowerCase();
    if (tag === 'input' && type === 'password') { passwordBoxes.add(n); return true; }
    if (passwordBoxes.has(n) || (tag === 'input' && type === 'hidden') || n.hasAttribute('data-secret') ||
        looksSecret(n.getAttribute('autocomplete') || '')) return true;
    if (tag === 'input' || tag === 'textarea' || tag === 'select') return looksSecret(n.getAttribute('name') || '') || looksSecret(n.id || '');
    return false;
  };
  var echoes = function (n, text) { var v = n.value; return isSecret(n) && typeof v === 'string' && v.length > 0 && text.indexOf(v) !== -1; };
  var textOf = function (node) {
    for (var up = node.parentElement; up; up = up.parentElement) if (isSecret(up)) return { text: '', whole: true };
    var out = '', budget = 2000, whole = true;
    (function walk(n) {
      if (budget <= 0) { whole = false; return; }
      budget--;
      if (n.nodeType === 3) { out += n.nodeValue || ''; return; }
      if (n.nodeType !== 1 || isSecret(n)) return;
      for (var c = n.firstChild; c; c = c.nextSibling) walk(c);
    })(node);
    return { text: out, whole: whole };
  };

  // ---- naming ---------------------------------------------------------------------------------------------------
  var cssEscape = function (v) { return typeof CSS !== 'undefined' && CSS.escape ? CSS.escape(v) : String(v).replace(/["\\]/g, '\\$&'); };
  var clamp = function (t, max) { return t.length > max ? t.slice(0, max - 1) + '\u2026' : t; };
  var labelOf = function (el) {
    var secret = isSecret(el);
    var usable = function (t) { return !!t && !echoes(el, t); };
    var aria = el.getAttribute('aria-label') || '';
    if (usable(aria)) return clamp(aria, 80);
    var lb = el.getAttribute('aria-labelledby');
    var labelled = lb ? doc.getElementById(lb) : null;
    var source = labelled || (secret ? null : el);
    var read = source ? textOf(source) : { text: '', whole: true };
    var text = read.text.trim().replace(/\s+/g, ' ');
    if ((read.whole || !secret) && usable(text)) return clamp(text, 80);
    // A field is named by its <label> too (the reference ladder lists the label itself, but a field with only a label would drop out).
    if (el.labels && el.labels.length) {
      var lt = textOf(el.labels[0]).text.trim().replace(/\s+/g, ' ');
      if (usable(lt)) return clamp(lt, 80);
    }
    var attrs = secret ? ['placeholder', 'title', 'alt', 'name'] : ['placeholder', 'title', 'alt', 'name', 'value'];
    for (var i = 0; i < attrs.length; i++) {
      var v = el.getAttribute(attrs[i]) || '';
      if (usable(v)) return clamp(v, 80);
    }
    return '';
  };
  var stableOf = function (el) { return el.id || el.getAttribute('data-testid') || el.getAttribute('name') || el.getAttribute('aria-label') || ''; };
  var stemOf = function (role) {
    if (role === 'button' || role === 'summary') return 'btn';
    if (role === 'a' || role === 'link') return 'lnk';
    if (role === 'input:search' || role === 'searchbox') return 'srch';
    if (role === 'input:checkbox' || role === 'checkbox') return 'chk';
    if (role === 'input:radio' || role === 'radio') return 'rdo';
    if (role === 'select' || role === 'combobox') return 'sel';
    if (role === 'textarea') return 'txt';
    if (role === 'switch') return 'sw';
    if (role === 'tab') return 'tab';
    if (role === 'menuitem') return 'mi';
    if (role === 'option') return 'opt';
    return role.indexOf('input') === 0 || role === 'textbox' ? 'inp' : 'el';
  };
  var slug = function (name) {
    var out = '', dash = false;
    for (var i = 0; i < name.length && out.length < 24; i++) {
      var ch = name[i];
      if (/[a-zA-Z0-9]/.test(ch)) { out += ch.toLowerCase(); dash = false; }
      else if (!dash && out) { out += '-'; dash = true; }
    }
    return out.replace(/-+$/, '');
  };
  var anchorOf = function (el) {
    var near = el.closest('main,nav,header,footer,aside,[role="main"],[role="navigation"],[role="banner"],[role="contentinfo"],[role="complementary"],[role="search"],form[aria-label],section[aria-label]');
    if (!near) return 'root';
    var named = near.getAttribute('aria-label') || '';
    return near.tagName.toLowerCase() + (named ? '#' + slug(named) : '');
  };
  var selectorFor = function (el) {
    if (el.id) return '#' + cssEscape(el.id);
    var tid = el.getAttribute('data-testid');
    return tid ? '[data-testid="' + cssEscape(tid) + '"]' : '';
  };
  var valueOf = function (el) {
    var kind = (el.type || '').toLowerCase();
    if (kind === 'checkbox' || kind === 'radio') return el.checked ? 'checked' : 'unchecked';
    var role = el.getAttribute('role') || '';
    if (role === 'checkbox' || role === 'radio' || role === 'switch') return el.getAttribute('aria-checked') === 'true' ? 'checked' : 'unchecked';
    if (isSecret(el)) return el.value ? 'filled' : '';
    if (typeof el.value === 'string' && el.value) return clamp(el.value, 60);
    return '';
  };

  // ---- identity: a ref outlives a re-render ---------------------------------------------------------------------
  var shifted = function (was, entry) {
    var off = !!entry.disabled, value = entry.value || '';
    if (was.label === entry.label && was.value === value && was.off === off) return null;
    var moved = { ref: was.ref };
    if (was.label !== entry.label) moved.label = entry.label;
    if (was.value !== value) moved.value = value;
    if (was.off !== off) moved.disabled = off;
    return moved;
  };
  var alike = function (a, b) {
    if (!a || !b) return false;
    var one = a.toLowerCase().split(/\s+/).filter(Boolean), two = b.toLowerCase().split(/\s+/).filter(Boolean);
    var both = one.filter(function (x) { return two.indexOf(x) !== -1; }).length;
    var all = one.length + two.filter(function (x) { return one.indexOf(x) === -1; }).length;
    return all > 0 && both / all >= 0.5;
  };
  var affinity = function (was, now) {
    if (was.role !== now.role) return 0;
    if (was.stable && now.stable) return was.stable === now.stable ? 1 : 0;
    var score = 0;
    if (was.name && was.name === now.name) score += 0.6; else if (alike(was.name, now.name)) score += 0.4;
    if (was.path && was.path === now.path) score += 0.3;
    return score;
  };
  var coin = function (coined, role, name) {
    var named = slug(name), stem = stemOf(role) + (named ? '-' + named : '');
    var nth = coined[stem] || 0;
    coined[stem] = nth + 1;
    return nth ? stem + '-' + nth : stem;
  };

  // ---- visibility -----------------------------------------------------------------------------------------------
  var onScreen = function (el) {
    var b = el.getBoundingClientRect();
    if (b.right <= 0 || b.bottom <= 0 || b.left >= w.innerWidth || b.top >= w.innerHeight) return false;
    return !(b.width >= w.innerWidth * 0.95 && b.height >= w.innerHeight * 0.9);
  };
  var shown = function (el) {
    if (typeof el.checkVisibility === 'function' && !el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })) return false;
    var s = w.getComputedStyle ? w.getComputedStyle(el) : null;
    if (s) {
      if (s.display === 'none' || s.visibility === 'hidden' || s.opacity === '0') return false;
      if ((s.clip && s.clip !== 'auto') || (s.clipPath || '').indexOf('inset(50%') !== -1) return false;
    }
    return true;
  };
  var visible = function (el) {
    if (!shown(el)) return false;
    if (el.closest('[aria-hidden="true"], [inert]')) return false;
    var r = el.getBoundingClientRect();
    if (r.right <= 0 || r.bottom <= 0 || r.width < 3 || r.height < 3) return false;
    var mx = r.left + r.width / 2, my = r.top + r.height / 2;
    if (mx >= 0 && my >= 0 && mx < w.innerWidth && my < w.innerHeight) {
      var over = doc.elementFromPoint(mx, my);
      if (!over || !(over === el || el.contains(over) || over.contains(el))) return false;
    }
    return true;
  };

  // ---- the marks the agent leaves (pin / hold / strobe) and the cue for what it just did ------------------------
  var watch = (function () {
    var host = null, root = null, marks = [], ticking = false;
    var ensure = function () {
      if (host && host.isConnected) return;
      host = doc.createElement('mercury-watch');
      host.setAttribute('style', 'all:initial;position:fixed;inset:0;pointer-events:none;z-index:2147483647');
      root = host.attachShadow({ mode: 'closed' });
      var st = doc.createElement('style');
      st.textContent = '.m{position:fixed;box-sizing:border-box;border:2px solid #f5a524;border-radius:4px;background:rgba(245,165,36,.12)}' +
        '.m.hold{border-color:#3b82f6;background:rgba(59,130,246,.10)}.m.cue{border-color:#22c55e;background:rgba(34,197,94,.16)}' +
        '.t{position:absolute;left:-2px;top:-19px;max-width:220px;padding:1px 5px;font:600 11px/16px system-ui,sans-serif;color:#111;background:#f5a524;border-radius:3px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}' +
        '.hold .t{background:#3b82f6;color:#fff}';
      root.appendChild(st);
      (doc.body || doc.documentElement).appendChild(host);
      for (var i = 0; i < marks.length; i++) root.appendChild(marks[i].node);
    };
    var drop = function (m) { var i = marks.indexOf(m); if (i !== -1) marks.splice(i, 1); if (m.node.parentNode) m.node.parentNode.removeChild(m.node); };
    var tick = function () {
      ticking = false;
      var now = Date.now();
      marks.slice().forEach(function (m) {
        if (!doc.contains(m.el) || (m.until && now > m.until)) { drop(m); return; }
        var r = m.el.getBoundingClientRect();
        m.node.style.cssText = 'left:' + r.left + 'px;top:' + r.top + 'px;width:' + r.width + 'px;height:' + r.height + 'px';
      });
      if (marks.length) schedule();
    };
    var schedule = function () {
      if (ticking) return;
      ticking = true;
      // rAF stops in a hidden frame; the timer keeps expiring cues.
      var done = false, go = function () { if (done) return; done = true; tick(); };
      w.requestAnimationFrame(go);
      w.setTimeout(go, 120);
    };
    var add = function (el, label, cls, ttl) {
      ensure();
      var node = doc.createElement('div');
      node.className = 'm ' + cls;
      if (label) { var t = doc.createElement('div'); t.className = 't'; t.textContent = clamp(String(label), 40); node.appendChild(t); }
      root.appendChild(node);
      var m = { el: el, node: node, cls: cls, until: ttl ? Date.now() + ttl : 0 };
      marks.push(m);
      schedule();
      return m;
    };
    return {
      cue: function (el) { if (el) add(el, '', 'cue', 900); },
      pin: function (el, label) { marks.filter(function (m) { return m.cls === 'pin' && m.el === el; }).forEach(drop); add(el, label, 'pin', 0); },
      unpin: function (el) { marks.filter(function (m) { return m.cls === 'pin' && m.el === el; }).forEach(drop); },
      clear: function () { marks.slice().forEach(drop); },
      hold: function (els, labelFor) {
        marks.filter(function (m) { return m.cls === 'hold'; }).forEach(drop);
        els.forEach(function (el) { add(el, labelFor(el), 'hold', 0); });
      },
      strobe: function (els) {
        els.slice(0, 30).forEach(function (el, i) { w.setTimeout(function () { if (doc.contains(el)) add(el, '', 'cue', 260); }, i * 90); });
      }
    };
  })();

  // ---- the inventory --------------------------------------------------------------------------------------------
  var CANDIDATES = 'a[href], button, input:not([type="hidden"]), select, textarea, summary, label[for], ' +
    '[role="button"], [role="link"], [role="checkbox"], [role="radio"], [role="tab"], [role="menuitem"], [role="switch"], ' +
    '[role="option"], [role="combobox"], [role="searchbox"], [role="textbox"], [contenteditable=""], [contenteditable="true"], ' +
    '[onclick], [tabindex]:not([tabindex="-1"])';

  var sight = function (max) {
    var nodes = [], field = [], elements = [];
    var list = doc.querySelectorAll(CANDIDATES);
    for (var i = 0; i < list.length; i++) {
      var el = list[i];
      if (elements.length >= max && field.length >= MAX_MARKS) break;
      if (!visible(el)) continue;
      if (field.length < MAX_MARKS && onScreen(el)) field.push(el);
      if (elements.length >= max) continue;
      var tag = el.tagName.toLowerCase();
      var role = el.getAttribute('role') || (tag === 'input' ? 'input:' + (el.type || 'text') : tag);
      var label = labelOf(el), value = valueOf(el);
      if (!label && !value) continue;
      var entry = { label: label, ref: '', role: role };
      var sel = selectorFor(el);
      if (sel) entry.selector = sel;
      if (el.disabled) entry.disabled = true;
      if (value) entry.value = value;
      nodes.push(el);
      elements.push(entry);
    }
    holder.nodes = nodes;
    holder.field = field;
    return { elements: elements, nodes: nodes };
  };

  var survey = function (max, full) {
    var here = doc.location ? doc.location.href : '';
    var fresh = holder.url !== here;
    if (fresh) { holder.book = []; holder.coined = {}; }
    var book = holder.book, coined = holder.coined;
    var seen = sight(max);
    var claimed = {}, kept = [], added = [], changed = [], rebound = [], known = new Map(), waiting = [], same = 0;
    book.forEach(function (b) { known.set(b.el, b); });
    for (var i = 0; i < seen.elements.length; i++) {
      var entry = seen.elements[i], bound = known.get(seen.nodes[i]);
      if (!bound) { waiting.push(i); continue; }
      var moved = shifted(bound, entry);
      entry.ref = bound.ref;
      claimed[bound.ref] = true;
      kept.push(bound);
      if (!moved) { same++; continue; }
      bound.label = entry.label; bound.name = entry.label || entry.value || ''; bound.off = !!entry.disabled; bound.value = entry.value || '';
      changed.push(moved);
    }
    var pool = book.filter(function (b) { return !claimed[b.ref] && !doc.contains(b.el); });
    waiting.forEach(function (idx) {
      var entry = seen.elements[idx], el = seen.nodes[idx];
      var now = { el: el, label: entry.label, name: entry.label || entry.value || '', off: !!entry.disabled, path: anchorOf(el), ref: '', role: entry.role, stable: stableOf(el), value: entry.value || '' };
      var best = null, score = 0;
      pool.forEach(function (b) {
        if (claimed[b.ref]) return;
        var rung = affinity(b, now);
        if (rung >= REBIND_BAR && rung > score) { best = b; score = rung; }
      });
      if (best) {
        entry.ref = best.ref;
        best.el = el; best.label = now.label; best.name = now.name; best.off = now.off; best.path = now.path; best.stable = now.stable; best.value = now.value;
        claimed[best.ref] = true; kept.push(best); rebound.push(best.ref);
        return;
      }
      now.ref = coin(coined, entry.role, now.name);
      entry.ref = now.ref;
      claimed[now.ref] = true; kept.push(now); added.push(entry);
    });
    var removed = [];
    book.forEach(function (b) {
      if (claimed[b.ref]) return;
      if (doc.contains(b.el) && visible(b.el)) { kept.push(b); return; }
      removed.push(b.ref);
    });
    holder.book = kept;
    holder.url = here;
    var churn = added.length + changed.length;
    if (fresh || full || churn * 2 >= seen.elements.length) return { elements: seen.elements, success: true };
    var delta = { same: same };
    if (added.length) delta.added = added;
    if (changed.length) delta.changed = changed;
    if (removed.length) delta.removed = removed;
    if (rebound.length) delta.rebound = rebound;
    return { delta: delta, success: true };
  };

  var refOf = function (el) {
    for (var i = 0; i < holder.book.length; i++) if (holder.book[i].el === el) return holder.book[i].ref;
    return '';
  };

  var answer = function (r) { r.title = doc.title || ''; r.url = doc.location ? doc.location.href : ''; return r; };
  var fail = function (error) { return answer({ error: error, success: false }); };
  var describe = function (el) { var l = labelOf(el); return el.tagName.toLowerCase() + (l ? ' "' + l + '"' : ''); };
  var pointAt = function (el) { var r = el.getBoundingClientRect(); return { clientX: Math.round(r.left + r.width / 2), clientY: Math.round(r.top + r.height / 2) }; };

  var resolve = function (a) {
    var ref = (a.ref || '').trim();
    var here = doc.location ? doc.location.href : '';
    if (ref) {
      if (holder.url !== here) return { error: 'The page navigated since the last snapshot, so ' + ref + ' no longer points anywhere. Call elements again.' };
      var bound = holder.book.filter(function (b) { return b.ref === ref; })[0];
      if (!bound) return { error: 'Unknown element ' + ref + '. Call elements to get current refs.' };
      if (!doc.contains(bound.el)) return { error: ref + ' has been removed from the page since the last snapshot. Call elements again.' };
      return { el: bound.el };
    }
    var selector = (a.selector || '').trim();
    if (!selector) return { error: 'Pass a ref from elements, or a CSS selector.' };
    var el = null;
    try { el = doc.querySelector(selector); } catch (e) { return { error: 'Not a valid CSS selector: ' + selector }; }
    return el ? { el: el } : { error: 'No element matches ' + selector + '.' };
  };

  var key = function (name) {
    var one = name.length === 1;
    return { bubbles: true, cancelable: true, code: one ? 'Key' + name.toUpperCase() : name, key: name,
      keyCode: name === 'Enter' ? 13 : name === 'Escape' ? 27 : name === 'Tab' ? 9 : name === ' ' ? 32 : one ? name.toUpperCase().charCodeAt(0) : 0 };
  };

  var perform = function (a) {
    var still = !!(w.matchMedia && w.matchMedia('(prefers-reduced-motion: reduce)').matches);
    var glide = still ? 'auto' : 'smooth';
    if (a.kind === 'scroll') {
      var target = a.ref || a.selector ? resolve(a) : {};
      if (target.error) return fail(target.error);
      // A page scroll aims at nothing; keeping the last target would cue the element from an earlier command.
      holder.aimed = target.el || null;
      var by = a.to === 'top' ? -1e7 : a.to === 'bottom' ? 1e7 : (typeof a.amount === 'number' ? a.amount : Math.round(w.innerHeight * 0.9));
      if (target.el) target.el.scrollBy({ behavior: glide, top: by }); else w.scrollBy({ behavior: glide, top: by });
      return answer({ acted: target.el ? 'scrolled ' + describe(target.el) : 'scrolled the page', success: true });
    }
    var t = resolve(a);
    if (t.error || !t.el) return fail(t.error || 'No target.');
    var el = t.el;
    holder.aimed = el;
    if (el.scrollIntoView) el.scrollIntoView({ behavior: 'instant', block: 'center', inline: 'nearest' });
    if (a.kind === 'hover') {
      var hi = Object.assign({ bubbles: true, cancelable: true }, pointAt(el));
      if (typeof PointerEvent === 'function') { el.dispatchEvent(new PointerEvent('pointerover', hi)); el.dispatchEvent(new PointerEvent('pointermove', hi)); }
      el.dispatchEvent(new MouseEvent('mouseover', hi));
      el.dispatchEvent(new MouseEvent('mousemove', hi));
      return answer({ acted: 'hovered over ' + describe(el), success: true });
    }
    if (el.disabled) return fail(describe(el) + ' is disabled.');
    if (a.kind === 'click') {
      var ci = Object.assign({ bubbles: true, cancelable: true }, pointAt(el));
      if (typeof PointerEvent === 'function') { el.dispatchEvent(new PointerEvent('pointerdown', ci)); el.dispatchEvent(new PointerEvent('pointerup', ci)); }
      el.dispatchEvent(new MouseEvent('mousedown', ci));
      el.dispatchEvent(new MouseEvent('mouseup', ci));
      if (el.tagName === 'OPTION' && el.parentElement && el.parentElement.closest('select')) {
        var sel = el.parentElement.closest('select');
        sel.value = el.value;
        sel.dispatchEvent(new Event('input', { bubbles: true }));
        sel.dispatchEvent(new Event('change', { bubbles: true }));
      } else el.click();
      return answer({ acted: 'clicked ' + describe(el), success: true });
    }
    if (a.kind === 'type') {
      var text = a.text == null ? '' : String(a.text);
      var editable = el.isContentEditable || (el.getAttribute('contenteditable') || 'false') !== 'false';
      el.focus();
      if (editable) {
        try { doc.execCommand('insertText', false, text); }
        catch (e) { el.textContent = text; el.dispatchEvent(new InputEvent('input', { data: text, inputType: 'insertText', bubbles: true })); }
      } else if (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') {
        var proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        var d = Object.getOwnPropertyDescriptor(proto, 'value');
        if (d && d.set) d.set.call(el, text); else el.value = text;
      } else if (el.tagName === 'SELECT') return fail(describe(el) + ' is a dropdown \u2014 click it and click the option you want.');
      else return fail(describe(el) + ' is not a text field.');
      el.dispatchEvent(new InputEvent('input', { data: text, inputType: 'insertText', bubbles: true }));
      el.dispatchEvent(new Event('change', { bubbles: true }));
      if (a.submit) {
        var enter = key('Enter');
        el.dispatchEvent(new KeyboardEvent('keydown', enter));
        el.dispatchEvent(new KeyboardEvent('keyup', enter));
        var form = el.form;
        if (form) { if (form.requestSubmit) form.requestSubmit(); else form.submit(); }
      }
      return answer({ acted: 'typed into ' + describe(el) + (a.submit ? ' and submitted' : ''), success: true });
    }
    if (a.kind === 'press') {
      var name = a.key || '';
      if (!name) return fail('Pass the key to press, e.g. "Enter" or "Escape".');
      var root = el.tagName === 'BODY' || el.tagName === 'HTML';
      if (name.length === 1 && root && a.allowShortcut !== true)
        return fail('Refused to press a printable key on ' + el.tagName + '. That would be a page shortcut; pass allowShortcut to opt in.');
      var ki = key(name);
      el.focus();
      var go = el.dispatchEvent(new KeyboardEvent('keydown', ki));
      el.dispatchEvent(new KeyboardEvent('keyup', ki));
      // What the browser does with the key when the page lets it: a synthetic key has no default action of its own.
      if (go) {
        if ((name === 'Enter' || name === ' ') && (el.tagName === 'BUTTON' || el.tagName === 'A' || el.tagName === 'SUMMARY')) el.click();
        else if (name === 'Enter' && el.tagName === 'INPUT' && el.form) { if (el.form.requestSubmit) el.form.requestSubmit(); else el.form.submit(); }
      }
      return answer({ acted: 'pressed ' + name + ' on ' + describe(el), success: true });
    }
    return fail('Unknown action: ' + String(a.kind));
  };

  var wait = function (ms) { return new Promise(function (r) { w.setTimeout(r, ms); }); };

  // The acted verb answers once the page has had a moment to react, with what moved (a delta) or the whole inventory.
  var settled = function (result) {
    if (!result.success) return result;
    return wait(SETTLE_MS).then(function () {
      try {
        var after = survey(MAX_ELEMENTS, false);
        result.elements = after.elements;
        result.delta = after.delta;
        result.url = doc.location ? doc.location.href : '';
        result.title = doc.title || '';
      } catch (e) { result.note = 'The page changed before it could be re-read: ' + e; }
      return result;
    });
  };

  var bodyText = function () {
    var root = doc.body || doc.documentElement;
    var text = (root && root.innerText) || '';
    // A control that holds a secret never leaves with the page text: not its contents, nor a page that echoes them.
    var controls = doc.querySelectorAll('input, textarea, select');
    for (var i = 0; i < controls.length; i++) {
      var c = controls[i];
      if (isSecret(c) && typeof c.value === 'string' && c.value.length >= 4) text = text.split(c.value).join('');
    }
    return text;
  };

  var run = function (cmd) {
    var kind = cmd.kind;
    if (kind === 'read') return { success: true, text: bodyText(), title: doc.title || '', url: doc.location ? doc.location.href : '' };
    if (kind === 'back' || kind === 'forward') { w.history[kind === 'back' ? 'back' : 'forward'](); return { acted: kind, note: LOADING, success: true }; }
    if (kind === 'elements') {
      var looked = survey(Math.max(1, Math.min(cmd.max || MAX_ELEMENTS, MAX_ELEMENTS)), !!cmd.full);
      var empty = !looked.delta && !(looked.elements || []).length;
      if (empty) looked.note = 'No interactive elements found \u2014 the page may still be loading.';
      watch.strobe(holder.field);
      return answer(looked);
    }
    if (kind === 'strobe' || kind === 'hold') {
      var found = survey(MAX_ELEMENTS, false);
      if (kind === 'hold') watch.hold(holder.field, refOf); else watch.strobe(holder.field);
      found.acted = kind === 'hold' ? 'held the field' : 'strobed the field';
      return answer(found);
    }
    if (kind === 'pin' || kind === 'unpin') {
      if (kind === 'unpin' && !cmd.ref && !cmd.selector) { watch.clear(); holder.aimed = null; return answer({ acted: 'cleared every pin', success: true }); }
      var t = resolve(cmd);
      if (t.error || !t.el) return fail(t.error || 'No target.');
      if (t.el.scrollIntoView && kind === 'pin') t.el.scrollIntoView({ behavior: 'instant', block: 'center', inline: 'nearest' });
      var what = describe(t.el);
      if (kind === 'pin') watch.pin(t.el, cmd.text || ''); else watch.unpin(t.el);
      return answer({ acted: (kind === 'pin' ? 'pinned ' : 'unpinned ') + what, success: true });
    }
    var result = perform(cmd);
    if (result.success && holder.aimed) watch.cue(holder.aimed);
    return settled(result);
  };

  w.addEventListener('message', function (e) {
    var d = e.data;
    if (e.source !== w.parent || !d || d.type !== 'mercury-preview-drive' || d.token !== token) return;
    var id = d.id;
    var reply = function (result) {
      // Only plain data crosses the frame boundary; an answer that can't be cloned still gets an answer.
      var out;
      try { out = JSON.parse(JSON.stringify(result === undefined ? { success: true } : result)); }
      catch (err) { out = { success: false, error: 'The page could not report its answer: ' + String(err) }; }
      w.parent.postMessage({ type: 'mercury-preview-drive-reply', token: token, id: id, result: out }, '*');
    };
    new Promise(function (resolveRun) { resolveRun(run(d.cmd || {})); }).then(reply, function (err) { reply({ success: false, error: 'The page rejected the action: ' + String(err) }); });
  });
  w.parent.postMessage({ type: 'mercury-preview-drive-ready', token: token }, '*');
}

(function () {
  // The app page's side of the bridge. The pane marks each driven iframe with data-pv-frame (its tab id) and data-pv-token.
  var readyWin = new Map();   // token -> the contentWindow that said it is ready
  var pending = new Map();    // command id -> { win, token, resolve }
  var seq = 0;

  var frameOf = function (tabId) { return document.querySelector('iframe[data-pv-frame="' + String(tabId).replace(/[^0-9a-f-]/gi, '') + '"]'); };

  window.addEventListener('message', function (e) {
    var d = e.data;
    if (!d || typeof d !== 'object') return;
    if (d.type === 'mercury-preview-drive-ready' && typeof d.token === 'string') {
      // Trust a ready only from the window of the iframe that carries that token.
      var frames = document.querySelectorAll('iframe[data-pv-token]');
      for (var i = 0; i < frames.length; i++)
        if (frames[i].dataset.pvToken === d.token && frames[i].contentWindow === e.source) readyWin.set(d.token, e.source);
      return;
    }
    if (d.type === 'mercury-preview-drive-reply') {
      var p = pending.get(d.id);
      if (p && e.source === p.win && d.token === p.token) { pending.delete(d.id); p.resolve({ state: 'answered', result: d.result }); }
    }
  });

  var sleep = function (ms) { return new Promise(function (r) { setTimeout(r, ms); }); };

  window.mercuryPreviewDrive = {
    // The engine's source, for the pane to write into a page's srcdoc next to the frame's token.
    frameEngine: function () { return frameEngine.toString(); },
    // One command to the page in a tab's frame. Resolves to JSON: {state: 'answered'|'silent'|'noframe', result?}.
    run: async function (tabId, commandJson, timeoutMs) {
      var f = frameOf(tabId);
      if (!f || !f.contentWindow) return JSON.stringify({ state: 'noframe' });
      var token = f.dataset.pvToken, win = f.contentWindow;
      for (var t0 = Date.now(); readyWin.get(token) !== win; await sleep(40))
        if (Date.now() - t0 > 3000) return JSON.stringify({ state: 'noframe' });
      var id = 'c' + (++seq);
      var answered = new Promise(function (resolve) {
        pending.set(id, { win: win, token: token, resolve: resolve });
        setTimeout(function () { if (pending.delete(id)) resolve({ state: 'silent' }); }, timeoutMs || 6000);
      });
      var cmd;
      try { cmd = JSON.parse(commandJson); } catch (err) { pending.delete(id); return JSON.stringify({ state: 'noframe' }); }
      win.postMessage({ type: 'mercury-preview-drive', token: token, id: id, cmd: cmd }, '*');
      return JSON.stringify(await answered);
    }
  };
})();
