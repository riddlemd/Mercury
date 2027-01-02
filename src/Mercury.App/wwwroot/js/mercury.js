// Page-side behaviour that must not round-trip through .NET per event: the splitter drag, draft saving, sending on
// Enter, transcript scrolling, revealing the active tab. .NET is told only results (a width on release, a draft
// after a pause, a prompt to send).
window.mercury = (() => {
  let app = null;

  function init(dotnet) {
    app = dotnet;
    document.addEventListener('pointerdown', onSplitterDown);
    document.addEventListener('dblclick', e => {
      if (e.target.id === 'chats-splitter') app.invokeMethodAsync('ResetChatsWidth');
      else if (e.target.id === 'preview-splitter') app.invokeMethodAsync('ResetPreviewWidth');
    });
    window.addEventListener('message', onPreviewMessage);
    document.addEventListener('input', onDraftInput);
    document.addEventListener('keydown', onComposerKey);
    document.addEventListener('keydown', onWindowEscape);
    document.addEventListener('keydown', onSettingsKey);
    document.addEventListener('keydown', onFindKey, true);
    document.addEventListener('click', onClick);
    // A MEDIA card is focusable: Enter opens it, ⌘Enter shows it in Finder.
    document.addEventListener('keydown', e => {
      const card = e.key === 'Enter' && e.target.classList?.contains('file-card') ? e.target : null;
      if (card) { e.preventDefault(); openReplyFile(card, e.metaKey); }
    });
    document.addEventListener('pointerdown', closePopupsOutside, true);
    document.addEventListener('pointerdown', () => { menuOpener = null; }, true);
    document.addEventListener('keydown', onMenuKey);
    document.addEventListener('keydown', e => { if (e.key === 'Escape') closePopups(null); });
    document.addEventListener('pointerdown', onSortDown);
    document.addEventListener('keydown', onSortKey);
    document.addEventListener('paste', onComposerPaste);
    document.addEventListener('dragover', onFileDrag);
    document.addEventListener('dragleave', onFileDragLeave);
    document.addEventListener('drop', onFileDrop);
    window.addEventListener('click', swallowClickAfterSort, true);
    // Diagrams are drawn when a message's markdown arrives or stops streaming; one pass per frame at most.
    new MutationObserver(queueDiagrams).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
    queueDiagrams();
  }

  // Popups (model, effort, approvals menus) close on a press anywhere outside them, or Escape. Each open popup
  // root carries data-popup-open and a hidden [data-popup-close] button wired to its own close, so the owning
  // component closes itself and stays the only one that knows its state.
  function closePopups(keep) {
    for (const root of document.querySelectorAll('[data-popup-open]'))
      if (root !== keep) root.querySelector('[data-popup-close]')?.click();
  }
  function closePopupsOutside(e) {
    // The open menu's own anchor (the row's ⋯) toggles it in its click; closing here first would reopen it.
    if (e.target.closest?.('[data-popup-anchor]')) return;
    closePopups(e.target.closest?.('[data-popup-open]') ?? null);
  }

  // Right-click menus from the keyboard. Shift+F10 or the context-menu key on a focused [data-context-menu] element
  // raises the same contextmenu event a right-click would, at the element; inside an open [role=menu] the arrows,
  // Home and End move between its rows (swatches also by Left/Right). Closing from the keyboard (Escape) hands
  // focus back to the element that opened it; a pick sends focus where the action goes instead.
  let menuOpener = null;
  function onMenuKey(e) {
    if (e.defaultPrevented || e.isComposing) return;
    const opener = e.target.closest?.('[data-context-menu]');
    if (opener && (e.key === 'ContextMenu' || (e.key === 'F10' && e.shiftKey && !e.altKey && !e.ctrlKey && !e.metaKey))) {
      e.preventDefault();
      const r = opener.getBoundingClientRect();
      menuOpener = opener;
      opener.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2, clientX: Math.round(r.left + 28), clientY: Math.round(r.bottom - 4) }));
      return;
    }
    const menu = e.target.closest?.('[role="menu"]');
    if (!menu || e.altKey || e.metaKey || e.ctrlKey || e.target.matches?.('input, textarea, select')) return;
    const side = e.target.matches?.('.agent-swatch') ? { ArrowLeft: -1, ArrowRight: 1 }[e.key] : undefined;
    const step = side ?? { ArrowUp: -1, ArrowDown: 1 }[e.key];
    if (!step && e.key !== 'Home' && e.key !== 'End') return;
    const rows = [...menu.querySelectorAll('[role="menuitem"], .agent-swatch')].filter(el => !el.hidden && el.offsetParent !== null);
    if (rows.length === 0) return;
    e.preventDefault();
    const at = rows.indexOf(e.target.closest('[role="menuitem"], .agent-swatch'));
    const next = e.key === 'Home' ? 0 : e.key === 'End' ? rows.length - 1 : (at < 0 ? (step > 0 ? 0 : rows.length - 1) : (at + step + rows.length) % rows.length);
    rows[next].focus({ preventScroll: true });
  }
  function refocusOpener() {
    const opener = menuOpener;
    if (!opener) return;
    requestAnimationFrame(() => requestAnimationFrame(() => {
      const active = document.activeElement;
      if (opener.isConnected && (!active || active === document.body || !active.isConnected || !document.querySelector('[data-popup-open]'))) opener.focus({ preventScroll: true });
    }));
    menuOpener = null;
  }

  // A fixed popup opened at a click point: kept inside the window, flipped above the point when it would
  // run off the bottom.
  function fitPopup(el) {
    if (!el) return;
    const r = el.getBoundingClientRect(), pad = 8;
    let left = r.left, top = r.top;
    if (r.right > innerWidth - pad) left = Math.max(pad, innerWidth - pad - r.width);
    if (r.bottom > innerHeight - pad) top = Math.max(pad, Math.min(r.top - r.height, innerHeight - pad - r.height));
    el.style.left = left + 'px';
    el.style.top = top + 'px';
    el.querySelector('button:not([disabled]):not([hidden])')?.focus({ preventScroll: true });
  }

  function onSplitterDown(e) {
    const splitter = e.target.closest?.('#chats-splitter, #preview-splitter');
    if (!splitter || e.button !== 0) return;
    e.preventDefault();
    if (splitter.id === 'preview-splitter') return onPreviewSplitterDown(e, splitter);
    const shell = splitter.closest('.shell');
    const panel = shell.querySelector('.chats-panel');
    const startX = e.clientX, startW = panel.getBoundingClientRect().width;
    let width = startW;
    try { splitter.setPointerCapture(e.pointerId); } catch { /* a synthetic pointer has nothing to capture */ }
    splitter.classList.add('dragging');
    document.body.classList.add('resizing');
    const move = ev => {
      width = Math.round(Math.min(560, Math.max(220, startW + ev.clientX - startX)));
      shell.style.setProperty('--chats-width', width + 'px');
    };
    const up = () => {
      splitter.removeEventListener('pointermove', move);
      splitter.classList.remove('dragging');
      document.body.classList.remove('resizing');
      app.invokeMethodAsync('SetChatsWidth', width);
    };
    splitter.addEventListener('pointermove', move);
    splitter.addEventListener('pointerup', up, { once: true });
    splitter.addEventListener('pointercancel', up, { once: true });
  }

  // The preview pane's grip: the pane sits right of the chat, so dragging left widens it. The page moves it and .NET
  // hears the width once, on release (clamped as the pane clamps: 300 to 900, and never so wide the chat vanishes).
  function onPreviewSplitterDown(e, splitter) {
    const shell = splitter.closest('.shell');
    const pane = shell.querySelector('.preview-pane');
    const startX = e.clientX, startW = pane.getBoundingClientRect().width;
    let width = startW;
    try { splitter.setPointerCapture(e.pointerId); } catch { /* a synthetic pointer has nothing to capture */ }
    splitter.classList.add('dragging');
    document.body.classList.add('resizing');
    const move = ev => {
      const room = shell.getBoundingClientRect().width - 78 - 340;
      width = Math.round(Math.min(900, Math.max(300, Math.min(startW - (ev.clientX - startX), Math.max(300, room)))));
      pane.style.width = width + 'px';
    };
    const up = () => {
      splitter.removeEventListener('pointermove', move);
      splitter.classList.remove('dragging');
      document.body.classList.remove('resizing');
      app.invokeMethodAsync('SetPreviewWidth', width);
    };
    splitter.addEventListener('pointermove', move);
    splitter.addEventListener('pointerup', up, { once: true });
    splitter.addEventListener('pointercancel', up, { once: true });
  }

  // Drafts: saved 300 ms after typing stops, and at once when the composer loses focus.
  const draftTimers = new Map();
  function onDraftInput(e) {
    const tab = e.target.dataset?.draftTab;
    if (!tab) return;
    clearTimeout(draftTimers.get(tab));
    draftTimers.set(tab, setTimeout(() => saveDraft(e.target), 300));
  }
  function saveDraft(el) {
    const tab = el.dataset.draftTab;
    clearTimeout(draftTimers.get(tab));
    draftTimers.delete(tab);
    app?.invokeMethodAsync('SetDraft', tab, el.value);
  }
  document.addEventListener('focusout', e => { if (e.target.dataset?.draftTab && draftTimers.has(e.target.dataset.draftTab)) saveDraft(e.target); });

  // Enter sends, Shift+Enter is a newline; an IME composition's Enter only confirms the composition.
  function onComposerKey(e) {
    const input = e.target;
    // A message being edited in place: Enter sends, Shift+Enter adds a line, Escape cancels (the reference client).
    if (input.classList?.contains('edit-input')) {
      const box = input.closest('.edit-composer');
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); box?.querySelector('.edit-cancel')?.click(); }
      else if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && e.keyCode !== 229) { e.preventDefault(); box?.querySelector('.send-edit')?.click(); }
      return;
    }
    if (!input.dataset?.draftTab) return;
    if (input.value.trim() === '' && approvalKey(e, input.closest('.tabpane'))) return;
    if (onSlashKey(e, input)) return;
    if (onAtKey(e, input)) return;
    // Escape backs out of a recall first; with none, it stops a running reply (the draft stays).
    if (e.key === 'Escape' && !recall.get(input)) { stopTurn(e, input.closest('.tabpane')); return; }
    if (e.key === 'ArrowUp' || e.key === 'ArrowDown' || e.key === 'Escape') { onRecallKey(e, input); return; }
    if (e.key !== 'Enter' || e.shiftKey || e.isComposing || e.keyCode === 229) return;
    e.preventDefault();
    send(input);
  }

  // One Escape stops the shown chat's running reply, as in the reference client: from its composer, or from
  // anywhere not being typed in. Not while a card waits on the person (Escape answers it) or a menu is open
  // (Escape closes it), and only where the Stop button shows, so a finished turn is never touched.
  function stopTurn(e, pane) {
    if (e.defaultPrevented || e.isComposing || e.shiftKey || e.altKey || e.metaKey || e.ctrlKey) return false;
    if (!pane || document.querySelector('[data-popup-open]') || pane.querySelector('.prompt-card')) return false;
    const stop = pane.querySelector('.composer-stop');
    if (!stop) return false;
    e.preventDefault();
    stop.click();
    return true;
  }
  function onWindowEscape(e) {
    if (e.key !== 'Escape' || e.target.closest?.('.tabpane')?.querySelector('.composer-input') === e.target) return;
    const active = document.activeElement;
    if (active?.matches?.('input, textarea, select, [contenteditable=""], [contenteditable="true"]')) return;
    if (document.querySelector('.shell.agents-open, .shell.settings-open')) return;
    stopTurn(e, document.querySelector('.tabpane.active'));
  }

  // The Settings page's keys. Escape backs out one step: a typed value goes back to the saved one, a search is
  // cleared, else the page closes (never while a menu is open: Escape closes that). ⌘F jumps to the search.
  function onSettingsKey(e) {
    // The app's Settings page, or one agent's page (same layout and keys; the last Escape closes only Settings,
    // since CloseSettings acts only while Settings is the shown section).
    const page = document.querySelector('.settings-page') || document.querySelector('.agents-page .settings-shell')?.closest('.agents-page');
    if (!page || e.defaultPrevented || e.isComposing) return;
    if ((e.metaKey || e.ctrlKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'f') {
      e.preventDefault();
      const box = page.querySelector('.settings-search input');
      box?.focus();
      box?.select();
      return;
    }
    if (e.key !== 'Escape' || e.shiftKey || e.altKey || e.metaKey || e.ctrlKey || document.querySelector('[data-popup-open]')) return;
    const target = e.target;
    if (target?.matches?.('.settings-search input')) {
      if (!target.value) return;
      e.preventDefault();
      target.value = '';
      target.dispatchEvent(new Event('input', { bubbles: true }));
      return;
    }
    if (target?.matches?.('input[data-committed]') && page.contains(target)) {
      e.preventDefault();
      target.value = target.dataset.committed;
      target.blur();
      return;
    }
    if (target?.matches?.('input, textarea, select') && page.contains(target)) { target.blur(); return; }
    e.preventDefault();
    app?.invokeMethodAsync('CloseSettings');
  }

  // A jump under the Settings rail's shown area: that panel scrolls to the top of the pane.
  function scrollToPanel(id) {
    const panel = document.getElementById(id);
    if (!panel) return;
    panel.scrollIntoView({ block: 'start', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
    panel.classList.remove('flash');
    void panel.offsetWidth;
    panel.classList.add('flash');
  }

  // The machine menu's "Machine settings"/Update: Settings > Machines with that machine's version row in view (and its
  // open confirm card with it), briefly outlined.
  function scrollToMachine(id) {
    const row = document.querySelector(`.mver[data-machine-version="${CSS.escape(id)}"]`);
    if (!row) return false;
    row.scrollIntoView({ block: 'center', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
    row.classList.remove('flash');
    void row.offsetWidth;
    row.classList.add('flash');
    return true;
  }

  // The slash menu: while a command's name is being typed ("/co"), the gateway's completions list above the
  // composer. Arrows move, Tab or a click fills the command in, Enter fills it in (or runs it when what is typed
  // already is that command), Escape or leaving the composer closes it. Only the latest request may paint.
  const slash = new WeakMap();
  const SLASH_NAME = /^\/[\w:.-]*$/;
  document.addEventListener('input', e => {
    const input = e.target;
    if (!input.dataset?.draftTab) return;
    const text = input.value;
    // A recalled command ("/usage" brought back by Up) is not being typed: no menu over the recall.
    if (!SLASH_NAME.test(text) || recall.get(input)?.showing === text) { hideSlash(input); return; }
    const state = slash.get(input) ?? { index: 0, seq: 0, items: [] };
    slash.set(input, state);
    const seq = ++state.seq;
    app?.invokeMethodAsync('CompleteCommand', input.dataset.draftTab, text).then(items => {
      if (seq !== state.seq || input.value !== text || slash.get(input) !== state) return;
      state.items = (items ?? []).slice(0, 14);
      state.index = 0;
      renderSlash(input, state);
    });
  });
  document.addEventListener('focusout', e => { if (e.target.dataset?.draftTab) hideSlash(e.target); });
  function renderSlash(input, state) {
    if (!state.items.length) { state.el?.remove(); state.el = null; return; }
    if (!state.el) {
      state.el = document.createElement('div');
      state.el.className = 'slash-menu';
      state.el.setAttribute('role', 'listbox');
      // pointerdown, not click, and no default: the composer keeps focus, so the menu is not closed by its blur.
      state.el.addEventListener('pointerdown', e => {
        const row = e.target.closest('[data-index]');
        e.preventDefault();
        if (row) { state.index = +row.dataset.index; acceptSlash(input, state); }
      });
      input.closest('.composer')?.appendChild(state.el);
    }
    state.el.replaceChildren(...state.items.map((item, i) => {
      const row = document.createElement('div');
      row.className = 'slash-item' + (i === state.index ? ' active' : '');
      row.dataset.index = i;
      row.dataset.slash = item.name;
      const name = document.createElement('span');
      name.className = 'slash-name';
      name.textContent = item.display;
      const desc = document.createElement('span');
      desc.className = 'slash-desc';
      desc.textContent = item.description;
      row.append(name, desc);
      return row;
    }));
    state.el.querySelector('.active')?.scrollIntoView({ block: 'nearest' });
  }
  function hideSlash(input) {
    const state = slash.get(input);
    if (!state) return;
    state.seq++;
    state.el?.remove();
    slash.delete(input);
  }
  function acceptSlash(input, state) {
    const item = state.items[state.index];
    hideSlash(input);
    if (!item) return;
    bankUndo(input, true);
    input.value = '/' + item.name + ' ';
    input.setSelectionRange(input.value.length, input.value.length);
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.focus();
  }
  // True when the key was the menu's.
  function onSlashKey(e, input) {
    const state = slash.get(input);
    if (!state?.items.length || e.isComposing) return false;
    switch (e.key) {
      case 'ArrowDown':
      case 'ArrowUp':
        e.preventDefault();
        state.index = (state.index + (e.key === 'ArrowDown' ? 1 : state.items.length - 1)) % state.items.length;
        renderSlash(input, state);
        return true;
      case 'Tab':
        e.preventDefault();
        acceptSlash(input, state);
        return true;
      case 'Escape':
        e.preventDefault();
        hideSlash(input);
        return true;
      case 'Enter':
        if (e.shiftKey) return false;
        // What is typed already names a listed command: let Enter run it, whichever row is highlighted.
        if (state.items.some(item => input.value.trim() === '/' + item.name)) { hideSlash(input); return false; }
        e.preventDefault();
        acceptSlash(input, state);
        return true;
    }
    return false;
  }

  function openModelPicker(tab) {
    document.querySelector(`.tabpane[data-tab="${tab}"] .route-button[data-route=model]`)?.click();
  }

  // The @ menu (the reference client's composer trigger popover): while an `@…` token is typed before the caret,
  // the gateway's complete.path listing for this chat shows above the composer. Arrows move, Enter or a click puts
  // the reference in (`@file:`…`` as the reference client's chip sends it), Tab on a folder walks into it,
  // Backspace inside a path climbs out one folder, Escape or leaving the composer closes it. A starter
  // (`@folder:`) goes in as typed and keeps the menu open. Lookups wait 60 ms of quiet; only the latest paints.
  const at = new WeakMap();
  const AT_TRIGGER = /(?:^|\s)(@)([^\s@]*)$/;
  const AT_SCOPE = /^(file|folder|url|image|tool|git):(.*)$/;
  const AT_SCOPE_LABEL = { file: 'Files', folder: 'Folders', url: 'Links', image: 'Images', tool: 'Tools', git: 'Git' };
  const AT_ICONS = {
    file: '<path d="M14 3v4a1 1 0 0 0 1 1h4"/><path d="M17 21H7a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h7l5 5v11a2 2 0 0 1-2 2z"/>',
    folder: '<path d="M5 4h4l3 3h7a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2"/>',
    url: '<circle cx="12" cy="12" r="9"/><path d="M3.6 9h16.8M3.6 15h16.8M11.5 3a17 17 0 0 0 0 18M12.5 3a17 17 0 0 1 0 18"/>',
    image: '<rect x="3" y="3" width="18" height="18" rx="2"/><circle cx="9" cy="9" r="2"/><path d="m21 15-5-5L5 21"/>',
    tool: '<path d="M7 10h3V7L6.5 3.5a6 6 0 0 1 8 8l6 6a2 2 0 0 1-3 3l-6-6a6 6 0 0 1-8-8L7 10"/>',
    git: '<circle cx="7" cy="6" r="2"/><circle cx="7" cy="18" r="2"/><circle cx="17" cy="8" r="2"/><path d="M7 8v8M17 10a5 5 0 0 1-5 5H7"/>',
    diff: '<path d="M12 5v14M5 12h14"/>', staged: '<path d="M12 5v14M5 12h14"/>',
    simple: '<circle cx="12" cy="12" r="4"/><path d="M16 12v1.5a2.5 2.5 0 0 0 5 0V12a9 9 0 1 0-3.5 7.1"/>',
  };
  function atTrigger(input) {
    if (input.selectionStart !== input.selectionEnd) return null;
    const m = AT_TRIGGER.exec(input.value.slice(0, input.selectionStart));
    if (!m) return null;
    const query = m[2], scoped = AT_SCOPE.exec(query);
    return { query, tokenLength: 1 + query.length, scope: scoped ? scoped[1] : '', value: scoped ? scoped[2] : query };
  }
  document.addEventListener('input', e => { if (e.target.dataset?.draftTab) refreshAt(e.target); });
  document.addEventListener('focusout', e => { if (e.target.dataset?.draftTab) hideAt(e.target); });
  function refreshAt(input) {
    const trigger = atTrigger(input);
    if (!trigger || recall.get(input)?.showing === input.value) { hideAt(input); return; }
    const state = at.get(input) ?? { index: 0, seq: 0, items: [], loading: false };
    at.set(input, state);
    if (state.trigger?.query === trigger.query) return;
    state.trigger = trigger;
    const seq = ++state.seq;
    clearTimeout(state.timer);
    state.timer = setTimeout(() => {
      if (seq !== state.seq) return;
      state.loading = true;
      if (!state.items.length) renderAt(input, state);
      app?.invokeMethodAsync('CompletePath', input.dataset.draftTab, trigger.query).then(items => {
        if (seq !== state.seq || at.get(input) !== state) return;
        state.loading = false;
        state.items = (items ?? []).slice(0, 30);
        state.index = 0;
        renderAt(input, state);
      });
    }, 60);
  }
  function renderAt(input, state) {
    if (!state.el) {
      state.el = document.createElement('div');
      state.el.className = 'slash-menu at-menu';
      state.el.setAttribute('role', 'listbox');
      state.el.addEventListener('pointerdown', e => {
        const row = e.target.closest('[data-index]');
        e.preventDefault();
        if (row) { state.index = +row.dataset.index; acceptAt(input, state, false); }
      });
      input.closest('.composer')?.appendChild(state.el);
    }
    const children = [];
    if (state.trigger?.scope) {
      const header = document.createElement('div');
      header.className = 'at-scope';
      header.textContent = AT_SCOPE_LABEL[state.trigger.scope];
      children.push(header);
    }
    if (!state.items.length) {
      const empty = document.createElement('div');
      empty.className = 'at-empty';
      if (state.loading) empty.textContent = 'Looking up…';
      else empty.innerHTML = '<span class="at-empty-title">No matches.</span> Try <code>@file:</code> or <code>@folder:</code>.';
      children.push(empty);
    }
    state.items.forEach((item, i) => {
      const row = document.createElement('div');
      row.className = 'slash-item at-item' + (i === state.index ? ' active' : '');
      row.dataset.index = i;
      row.dataset.kind = item.kind;
      row.setAttribute('role', 'option');
      const icon = document.createElement('span');
      icon.className = 'at-icon';
      icon.innerHTML = `<svg viewBox="0 0 24 24">${AT_ICONS[item.kind] ?? AT_ICONS.file}</svg>`;
      const name = document.createElement('span');
      name.className = 'slash-name';
      name.textContent = item.display;
      const desc = document.createElement('span');
      desc.className = 'slash-desc';
      desc.textContent = item.meta;
      row.append(icon, name, desc);
      children.push(row);
    });
    state.el.replaceChildren(...children);
    state.el.querySelector('.active')?.scrollIntoView({ block: 'nearest' });
  }
  function hideAt(input) {
    const state = at.get(input);
    if (!state) return;
    state.seq++;
    clearTimeout(state.timer);
    state.el?.remove();
    at.delete(input);
  }
  // Puts `text` where the typed token was, the caret `skip` past its end. The input event that follows re-reads the
  // token: a path or starter still open before the caret lists what follows it, a committed reference closes the menu.
  function replaceAtToken(input, trigger, text, skip = 0) {
    const end = input.selectionStart, start = end - trigger.tokenLength;
    bankUndo(input, true);
    input.value = input.value.slice(0, start) + text + input.value.slice(end);
    const caret = start + text.length + skip;
    input.setSelectionRange(caret, caret);
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.focus();
  }
  function acceptAt(input, state, descend) {
    const item = state.items[state.index], trigger = state.trigger;
    if (!item || !trigger) return;
    if (descend && item.kind === 'folder' && item.value) {
      const path = item.value.endsWith('/') ? item.value : item.value + '/';
      replaceAtToken(input, trigger, `@${trigger.scope ? trigger.scope + ':' : ''}${path}`);
      return;
    }
    // A starter (`@folder:`) goes in as typed, so the menu goes on to list what it scopes.
    if (item.keepOpen) { replaceAtToken(input, trigger, item.insert); return; }
    // The trailing space is for typing on; a pick made before a space already there adds none, and steps over it.
    if (/^\s/.test(input.value.slice(input.selectionStart))) replaceAtToken(input, trigger, item.insert, 1);
    else replaceAtToken(input, trigger, item.insert + ' ');
  }
  // Backspace in a browsed path drops its last folder (`a/b/` → `a/`), then the scope (`@folder:` → `@`).
  function ascendAt(input, state) {
    const trigger = state.trigger;
    const scope = trigger.scope ? trigger.scope + ':' : '';
    if (!trigger.value.includes('/') && !scope) return false;
    const trimmed = trigger.value.replace(/\/$/, '');
    const parent = trimmed.slice(0, trimmed.lastIndexOf('/') + 1);
    replaceAtToken(input, trigger, '@' + (trigger.value ? scope + parent : ''));
    return true;
  }
  // True when the key was the menu's.
  function onAtKey(e, input) {
    const state = at.get(input);
    if (!state?.trigger || e.isComposing) return false;
    switch (e.key) {
      case 'ArrowDown':
      case 'ArrowUp':
        if (!state.items.length) return false;
        e.preventDefault();
        state.index = (state.index + (e.key === 'ArrowDown' ? 1 : state.items.length - 1)) % state.items.length;
        renderAt(input, state);
        return true;
      case 'Tab':
      case 'Enter':
        if (e.shiftKey || !state.items.length) return false;
        e.preventDefault();
        acceptAt(input, state, e.key === 'Tab');
        return true;
      case 'Escape':
        e.preventDefault();
        hideAt(input);
        return true;
      case 'Backspace':
        if (e.metaKey || e.altKey || e.ctrlKey || input.selectionStart !== input.selectionEnd) return false;
        if (!ascendAt(input, state)) return false;
        e.preventDefault();
        return true;
    }
    return false;
  }

  // An approval card answers to the keyboard as in the reference client: Enter runs the command, Escape rejects it,
  // from an empty composer or with nothing editable focused. True when the key was the card's.
  function approvalKey(e, pane) {
    if ((e.key !== 'Enter' && e.key !== 'Escape') || e.isComposing || e.shiftKey || e.altKey || e.repeat) return false;
    const stack = (pane ?? document.querySelector('.tabpane.active'))?.querySelector('[data-approval-stack]');
    const button = stack?.querySelector(e.key === 'Enter' ? '[data-approval-run]:not(:disabled)' : '[data-approval-deny]:not(:disabled)');
    if (!button || stack.querySelector('[data-popup-open]')) return false;
    e.preventDefault();
    e.stopPropagation();
    button.click();
    return true;
  }
  document.addEventListener('keydown', e => {
    const t = e.target;
    if (t?.dataset?.draftTab || t?.isContentEditable || /^(INPUT|TEXTAREA|SELECT|BUTTON)$/.test(t?.tagName ?? '')) return;
    approvalKey(e, null);
  });

  // Up-arrow recall, as in a shell: Up on the first line steps back through this chat's own messages, Down on the
  // last line steps forward, and past the newest (or Escape) the draft that was being typed comes back. Inside a
  // multi-line text the arrows still move between lines; any typing ends the recall and keeps what is there.
  // Past this chat's oldest message, Up goes on into the owner's shared prompt history (the CLI's and TUI's too,
  // prompt.history.list), asked once per recall; .NET caches it per machine and leaves out this chat's own entries.
  const recall = new WeakMap();
  async function onRecallKey(e, input) {
    if (e.shiftKey || e.altKey || e.metaKey || e.ctrlKey || e.isComposing) return;
    const state = recall.get(input);
    if (e.key === 'Escape') {
      if (!state) return;
      e.preventDefault();
      recall.delete(input);
      show(input, state.draft, null);
      return;
    }
    const collapsed = input.selectionStart === input.selectionEnd;
    if (e.key === 'ArrowUp') {
      if (!collapsed || input.value.slice(0, input.selectionStart).includes('\n')) return;
      e.preventDefault();
      let run = state;
      if (!run) {
        const items = await app?.invokeMethodAsync('PromptHistory', input.dataset.draftTab) ?? [];
        if (recall.get(input)) return;
        run = { items, index: items.length, draft: input.value };
      }
      if (run.index === 0 && !run.shared) {
        run.shared = true;
        const before = input.value;
        const older = await app?.invokeMethodAsync('SharedPromptHistory', input.dataset.draftTab).catch(() => []) ?? [];
        // The box moved on while the gateway answered (typing, a send, another press): this press is dropped.
        if (recall.get(input) !== state || input.value !== before) return;
        if (older.length) {
          run.items = [...older, ...run.items];
          run.index += older.length;
        }
      }
      if (run.index === 0) return;
      recall.set(input, run);
      run.index--;
      show(input, run.items[run.index], run);
      return;
    }
    // ArrowDown
    if (!state || !collapsed || input.value.slice(input.selectionEnd).includes('\n')) return;
    e.preventDefault();
    state.index++;
    if (state.index >= state.items.length) {
      recall.delete(input);
      show(input, state.draft, null);
    } else {
      show(input, state.items[state.index], state);
    }
  }
  function show(input, text, run) {
    if (run) run.showing = text;
    bankUndo(input, true);
    input.value = text;
    input.setSelectionRange(text.length, text.length);
    // The draft saver and the composer's own height follow the new text.
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }
  // Typing into a recalled message makes it the draft: the next Up starts from the newest again.
  document.addEventListener('input', e => {
    const state = recall.get(e.target);
    if (state && e.target.value !== state.showing) recall.delete(e.target);
  });

  // The composer's own undo history, as the reference client's: every change the page makes to the box (a recall,
  // a picked command, an undo itself) bypasses the textarea's native history, so the box keeps one of its own.
  // Snapshots are text and caret, at most 200; typing or deleting within 600 ms of the last such edit is one step;
  // a new edit drops the redo side; ⌘Z undoes, ⌘⇧Z or Ctrl+Y redoes. A sent message starts the history afresh.
  const UNDO_LIMIT = 200, UNDO_COALESCE_MS = 600;
  const undoState = new WeakMap();
  function undoOf(input) {
    let state = undoState.get(input);
    if (!state) undoState.set(input, state = { undo: [], redo: [], burstAt: 0 });
    return state;
  }
  // Records the box as it is now, before a change. A typing burst records only its first keystroke.
  function bankUndo(input, endsBurst, coalescable = false) {
    const state = undoOf(input);
    const now = performance.now();
    const inBurst = coalescable && now - state.burstAt < UNDO_COALESCE_MS;
    state.burstAt = coalescable ? now : 0;
    if (inBurst && !endsBurst) return;
    const top = state.undo[state.undo.length - 1];
    if (top?.text === input.value) return;
    state.undo.push({ text: input.value, caret: input.selectionStart ?? input.value.length });
    if (state.undo.length > UNDO_LIMIT) state.undo.shift();
    state.redo.length = 0;
  }
  function stepUndo(input, back) {
    const state = undoOf(input);
    const from = back ? state.undo : state.redo;
    const to = back ? state.redo : state.undo;
    state.burstAt = 0;
    const snapshot = from.pop();
    if (!snapshot) return;
    to.push({ text: input.value, caret: input.selectionStart ?? input.value.length });
    input.value = snapshot.text;
    input.setSelectionRange(snapshot.caret, snapshot.caret);
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }
  function isComposer(el) { return !!el?.dataset?.draftTab; }
  document.addEventListener('beforeinput', e => {
    if (!isComposer(e.target)) return;
    // The Edit menu's Undo/Redo (it can take ⌘Z before the page sees the key) arrive here as history steps.
    if (e.inputType === 'historyUndo' || e.inputType === 'historyRedo') {
      e.preventDefault();
      stepUndo(e.target, e.inputType === 'historyUndo');
      return;
    }
    bankUndo(e.target, false, e.inputType === 'insertText' || e.inputType === 'deleteContentBackward');
  }, true);
  document.addEventListener('keydown', e => {
    if (!isComposer(e.target) || e.altKey || e.isComposing) return;
    const mod = e.metaKey || e.ctrlKey;
    const key = e.key.toLowerCase();
    const undo = mod && key === 'z' && !e.shiftKey;
    const redo = (mod && key === 'z' && e.shiftKey) || (e.ctrlKey && !e.metaKey && !e.shiftKey && key === 'y');
    if (!undo && !redo) return;
    e.preventDefault();
    stepUndo(e.target, undo);
  }, true);

  function send(input) {
    const text = input.value;
    // Files alone are a message too (the composer's chips carry them; .NET holds the bytes).
    if (!text.trim() && !Number(input.dataset.attachments)) return;
    // The machine is reconnecting: keep the text in the box; the composer notice says why.
    if (input.dataset.offline) return;
    const tab = input.dataset.draftTab;
    recall.delete(input);
    undoState.delete(input);
    input.value = '';
    clearTimeout(draftTimers.get(tab));
    draftTimers.delete(tab);
    // A sent prompt always brings the reader to the bottom, where the reply will appear.
    const scroller = input.closest('.chat')?.querySelector('.transcript');
    if (scroller?._mercury) scroller._mercury.pin();
    app?.invokeMethodAsync('Send', tab, text);
  }

  // Attachments. A pasted or dropped file's bytes go to the chat's .NET view, which makes the chip and keeps them
  // until the message is sent; a picked file never passes through here (the native picker gives .NET its path).
  // Over this size a file can't go at all (file.attach's 256 MB), so it is refused before it is read.
  const MAX_ATTACH_BYTES = 256 * 1024 * 1024;
  // The reference client's large-paste threshold: longer text becomes a pasted_content file.
  const LARGE_PASTE_CHARS = 3000;

  async function attachFiles(chat, files) {
    const view = chat?._view;
    if (!view) return;
    for (const file of files) {
      if (file.size > MAX_ATTACH_BYTES) {
        view.invokeMethodAsync('AttachProblem', `${file.name || 'That file'} is too large to attach (the limit is 256 MB).`);
        continue;
      }
      const base64 = await new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(String(reader.result).replace(/^data:[^,]*,/, ''));
        reader.onerror = () => reject(reader.error);
        reader.readAsDataURL(file);
      }).catch(() => null);
      if (base64 === null) view.invokeMethodAsync('AttachProblem', `Couldn't read ${file.name || 'that file'}.`);
      else await view.invokeMethodAsync('AddFileBytes', file.name || 'image.png', base64);
    }
  }

  function onComposerPaste(e) {
    const input = e.target.closest?.('.composer-input');
    if (!input) return;
    const chat = input.closest('.chat');
    const files = [...(e.clipboardData?.files ?? [])];
    if (files.length) {
      e.preventDefault();
      attachFiles(chat, files);
      return;
    }
    const text = e.clipboardData?.getData('text/plain') ?? '';
    if (text.length > LARGE_PASTE_CHARS && chat?._view) {
      e.preventDefault();
      chat._view.invokeMethodAsync('AddPastedText', text);
    }
  }

  const carriesFiles = e => [...(e.dataTransfer?.types ?? [])].includes('Files');
  let dropChat = null;
  function setDropChat(chat) {
    if (dropChat === chat) return;
    dropChat?.classList.remove('drop-active');
    dropChat = chat;
    dropChat?.classList.add('drop-active');
  }
  // Every file drag is claimed, so a file let go anywhere never makes the window navigate to it.
  function onFileDrag(e) {
    if (!carriesFiles(e)) return;
    e.preventDefault();
    const chat = e.target.closest?.('.chat');
    e.dataTransfer.dropEffect = chat ? 'copy' : 'none';
    setDropChat(chat);
  }
  function onFileDragLeave(e) {
    // Leaving the window (no element to enter) ends the hint; moving between children doesn't.
    if (carriesFiles(e) && !e.relatedTarget) setDropChat(null);
  }
  function onFileDrop(e) {
    if (!carriesFiles(e)) return;
    e.preventDefault();
    const chat = e.target.closest?.('.chat');
    setDropChat(null);
    if (chat) attachFiles(chat, [...e.dataTransfer.files]);
  }

  function onClick(e) {
    const undoRestore = e.target.closest?.('[data-restore-undo]');
    if (undoRestore) {
      const input = undoRestore.closest('.composer')?.querySelector('.composer-input');
      if (!input) return;
      app?.invokeMethodAsync('UndoRestoredDraft', undoRestore.dataset.restoreUndo, input.value).then(empty => {
        if (!empty) return;
        bankUndo(input, true);
        input.value = '';
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.focus();
      });
      return;
    }
    const sendButton = e.target.closest?.('[data-send-tab]');
    if (sendButton) {
      const input = sendButton.closest('.composer')?.querySelector('.composer-input');
      if (input) { send(input); input.focus(); }
      return;
    }
    // A ::preview card: "Open in pane" shows it beside the chat; the other button shows the file in Finder or opens the address.
    const pdPane = e.target.closest?.('.preview-directive .pd-pane');
    if (pdPane) { openPreviewCard(pdPane); return; }
    const pdOther = e.target.closest?.('.preview-directive .pd-external');
    if (pdOther) { openPreviewCardExternally(pdOther); return; }
    const fileRef = e.target.closest?.('a.file-ref, .file-card');
    if (fileRef) {
      e.preventDefault();
      // Click opens the file; the card's magnifier or ⌘-click shows it in Finder (the reference client's pair).
      const reveal = e.metaKey || !!e.target.closest('.file-card-reveal');
      openReplyFile(fileRef, reveal);
      return;
    }
    const link = e.target.closest?.('a.ext-link');
    if (link) {
      e.preventDefault();
      const href = link.getAttribute('href');
      if (href) app?.invokeMethodAsync('OpenExternal', href);
      return;
    }
    const codeCopy = e.target.closest?.('.code-copy');
    if (codeCopy) {
      const code = codeCopy.closest('.code-block')?.querySelector('pre code, pre');
      if (code) copyText(code.textContent ?? '', codeCopy);
      return;
    }
    const diagram = e.target.closest?.('.diagram');
    if (diagram) { openDiagram(diagram); return; }
  }

  // Copies through the app (the page's own clipboard API needs a secure origin this scheme may not be), then shows
  // a tick on the button for 1.5 s, as the reference client's copy buttons do.
  const COPY_ICON = '<svg viewBox="0 0 24 24"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>';
  const CHECK_ICON = '<svg viewBox="0 0 24 24"><path d="M20 6 9 17l-5-5"/></svg>';
  async function copyText(text, button) {
    if (!text) return;
    let ok = true;
    try { await app?.invokeMethodAsync('CopyText', text); } catch { ok = false; }
    if (!button) return;
    const label = button.getAttribute('aria-label');
    clearTimeout(button._copyReset);
    button.classList.toggle('copied', ok);
    if (button.classList.contains('code-copy')) button.innerHTML = ok ? CHECK_ICON : COPY_ICON;
    button.setAttribute('aria-label', ok ? 'Copied' : 'Copy failed');
    button.title = button.getAttribute('aria-label');
    button._copyLabel ??= label;
    button._copyReset = setTimeout(() => {
      button.classList.remove('copied');
      if (button.classList.contains('code-copy')) button.innerHTML = COPY_ICON;
      button.setAttribute('aria-label', button._copyLabel);
      button.title = button._copyLabel;
    }, 1500);
  }

  // ```mermaid fences become diagrams, drawn by Pele (the renderer the reference client uses) once the message has
  // finished streaming (half-written syntax fails to parse). The picture is an <img> of the SVG: its own document,
  // with no scripts and no links, as the reference client shows it. A fence that won't parse keeps its source.
  const DIAGRAM_PALETTE = [
    ['--pele-bg', '--card'], ['--pele-fg', '--foreground'], ['--pele-muted', '--muted-foreground'],
    ['--pele-line', '--muted-foreground'], ['--pele-surface', '--muted'], ['--pele-surface-alt', '--background'],
    ['--pele-border', '--muted-foreground'], ['--pele-accent', '--primary'], ['--pele-critical', '--destructive'],
  ];
  const diagramCache = new Map();
  let peleLoading = null;
  let diagramQueued = false;
  function loadPele() {
    if (window.pele) return Promise.resolve(window.pele);
    peleLoading ??= new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.src = 'lib/pele/pele.global.js';
      script.onload = () => resolve(window.pele);
      script.onerror = () => { peleLoading = null; reject(new Error('diagram renderer failed to load')); };
      document.head.append(script);
    });
    return peleLoading;
  }
  function diagramTheme() {
    const root = getComputedStyle(document.documentElement);
    const vars = DIAGRAM_PALETTE.map(([pele, token]) => {
      const value = root.getPropertyValue(token).trim();
      return value ? `${pele}:${value}` : '';
    }).filter(Boolean).join(';');
    return { vars, font: root.getPropertyValue('--font-sans').trim() || 'sans-serif', mono: root.getPropertyValue('--font-mono').trim() || 'monospace' };
  }
  function queueDiagrams() {
    if (diagramQueued) return;
    diagramQueued = true;
    requestAnimationFrame(() => { diagramQueued = false; focusOpened(); drawDiagrams(); highlightCode(); checkReplyFiles(); drawPreviewWidgets(); drawMath(); drawChips(); });
  }

  // ::preview{file="…"} / ::preview{url="…"}: the reply holds a card (Blazor draws the bar). A page is also drawn live
  // here, once the reply has stopped streaming (a half-written file renders as garbage that never corrects): the app
  // frames the text, the page puts it in a sandboxed iframe (scripts run, opaque origin, no way to this document), and
  // the page's own height comes back by postMessage tagged with this frame's token.
  const previewFrames = new Map();
  function themeBridge() {
    const root = getComputedStyle(document.documentElement);
    const names = { '--foreground': '--foreground', '--muted-foreground': '--muted-foreground', '--accent': '--primary', '--border': '--border', '--card': '--card' };
    const vars = {};
    for (const [alias, source] of Object.entries(names)) { const v = root.getPropertyValue(source).trim(); if (v) vars[alias] = v; }
    return { vars, font: getComputedStyle(document.body).fontFamily, scheme: matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark' };
  }
  async function drawPreviewWidgets() {
    if (!app) return;
    const fresh = [...document.querySelectorAll('.markdown:not(.streaming) .preview-directive[data-kind="frame"]:not([data-drawn])')];
    if (!fresh.length) return;
    for (const [token, entry] of previewFrames) if (!entry.frame.isConnected) previewFrames.delete(token);
    for (const el of fresh) {
      el.dataset.drawn = '1';
      const slot = el.querySelector('.pd-frame');
      if (!slot) continue;
      const token = Math.random().toString(36).slice(2) + Math.random().toString(36).slice(2);
      const theme = themeBridge();
      let doc = null;
      try { doc = await app.invokeMethodAsync('PreviewFrameDoc', el.dataset.target, tabOf(el), token, theme.vars, theme.font, theme.scheme); } catch { /* the card stays */ }
      if (!el.isConnected) continue;
      if (!doc) { el.classList.add('pd-failed'); continue; }
      const frame = document.createElement('iframe');
      frame.setAttribute('sandbox', 'allow-scripts');
      frame.title = el.querySelector('.pd-name')?.textContent ?? 'Preview';
      frame.srcdoc = doc;
      slot.style.height = Math.min(1200, Math.max(120, Number(el.dataset.height) || 280)) + 'px';
      slot.append(frame);
      previewFrames.set(token, { frame, slot });
    }
  }
  function onPreviewMessage(e) {
    const d = e.data;
    if (!d || typeof d !== 'object' || d.type !== 'mercury-preview-size' || typeof d.token !== 'string') return;
    const entry = previewFrames.get(d.token);
    if (!entry || e.source !== entry.frame.contentWindow) return;
    if (typeof d.height !== 'number' || !Number.isFinite(d.height) || d.height <= 0) return;
    const height = Math.min(1200, Math.max(120, Math.round(d.height)));
    if (Math.abs(height - entry.slot.offsetHeight) > 4) entry.slot.style.height = height + 'px';
  }
  async function openPreviewCard(button) {
    const card = button.closest('.preview-directive');
    const problem = await app?.invokeMethodAsync('OpenPreview', card.dataset.target, tabOf(card));
    if (problem) showCardProblem(button, problem);
  }
  async function openPreviewCardExternally(button) {
    const card = button.closest('.preview-directive');
    if (card.dataset.kind === 'url') { app?.invokeMethodAsync('OpenExternal', card.dataset.target); return; }
    const problem = await app?.invokeMethodAsync('OpenFile', card.dataset.target, tabOf(card), true);
    if (problem) showCardProblem(button, problem);
  }
  function showCardProblem(button, problem) {
    const tip = document.createElement('span');
    tip.className = 'file-problem-tip';
    tip.textContent = problem;
    button.after(tip);
    setTimeout(() => tip.remove(), 2600);
  }

  // Files a reply names (a MEDIA card, a link to a path, a path in the text). The page asks the app once per file
  // whether it opens here (a remote chat's or a deleted file greys out, saying why) and fetches an image's thumbnail.
  const tabOf = el => el.closest('[data-tab]')?.dataset.tab ?? '';
  function showFileProblem(el, problem) {
    el.classList.add('file-missing');
    el.title = problem;
    el.querySelector('.file-card-dir')?.replaceChildren(problem);
  }
  async function openReplyFile(el, reveal) {
    const problem = await app?.invokeMethodAsync('OpenFile', el.dataset.path, tabOf(el), reveal);
    if (!problem) return;
    showFileProblem(el, problem);
    const tip = document.createElement('span');
    tip.className = 'file-problem-tip';
    tip.textContent = problem;
    el.after(tip);
    setTimeout(() => tip.remove(), 2600);
  }
  async function checkReplyFiles() {
    const fresh = [...document.querySelectorAll('.markdown:not(.streaming) :is(a.file-ref, .file-card):not([data-checked])')];
    if (!fresh.length || !app) return;
    const byTab = new Map();
    for (const el of fresh) {
      el.dataset.checked = '1';
      const tab = tabOf(el);
      if (!byTab.has(tab)) byTab.set(tab, []);
      byTab.get(tab).push(el);
    }
    for (const [tab, els] of byTab) {
      let problems;
      try { problems = await app.invokeMethodAsync('FileProblems', els.map(el => el.dataset.path), tab); }
      catch { continue; }
      els.forEach((el, i) => {
        if (problems[i]) { showFileProblem(el, problems[i]); return; }
        if (el.dataset.kind !== 'image') return;
        app.invokeMethodAsync('FileThumb', el.dataset.path, tab).then(src => {
          if (!src || !el.isConnected) return;
          const img = document.createElement('img');
          img.className = 'file-card-thumb';
          img.alt = el.querySelector('.file-card-name')?.textContent ?? '';
          img.src = src;
          el.prepend(img);
          el.classList.add('has-thumb');
        }).catch(() => {});
      });
    }
  }

  // Syntax colours for finished code blocks and for edit diffs (highlight.js with GitHub's themes, the pair Electron
  // uses). Like Electron: never while a reply streams, plain past 150,000 characters or 3,000 lines, plain for a
  // language it doesn't know, and the library loads only when the first block needs it.
  const HIGHLIGHT_MAX_CHARS = 150000, HIGHLIGHT_MAX_LINES = 3000;
  // Fence names and file names the grammars don't know by alias (Electron's LEXER_FALLBACK and filename map).
  const LANGUAGE_ALIASES = { cfg: 'ini', toml: 'ini', dotenv: 'bash', env: 'bash', fish: 'bash', zsh: 'bash', sh: 'bash',
    dockerfile: 'dockerfile', makefile: 'makefile', mk: 'makefile', h: 'c', hpp: 'cpp', cc: 'cpp', cxx: 'cpp',
    mjs: 'javascript', cjs: 'javascript', mts: 'typescript', cts: 'typescript', yml: 'yaml', razor: 'xml', csproj: 'xml',
    props: 'xml', targets: 'xml', slnx: 'xml', plist: 'xml', svg: 'xml', ps1: 'powershell', psm1: 'powershell' };
  let hljsLoading = null;
  function loadHighlighter() {
    if (window.hljs) return Promise.resolve(window.hljs);
    hljsLoading ??= new Promise((resolve, reject) => {
      const link = document.createElement('link');
      link.rel = 'stylesheet';
      link.href = 'lib/highlight/highlight-theme.css';
      document.head.append(link);
      const script = document.createElement('script');
      script.src = 'lib/highlight/highlight.bundle.js';
      script.onload = () => resolve(window.hljs);
      // The failed tags leave with it, so each later retry doesn't stack another pair in the head.
      script.onerror = () => { hljsLoading = null; link.remove(); script.remove(); reject(new Error('highlighter failed to load')); };
      document.head.append(script);
    });
    return hljsLoading;
  }
  function knownLanguage(hljs, name) {
    if (!name) return null;
    const lower = name.toLowerCase();
    const picked = LANGUAGE_ALIASES[lower] ?? lower;
    return hljs.getLanguage(picked) ? picked : null;
  }
  // A file's language: its extension, or a whole name like Dockerfile or Makefile.
  function languageForFile(hljs, file) {
    const base = (file || '').split('/').pop();
    const dot = base.lastIndexOf('.');
    return knownLanguage(hljs, dot > 0 ? base.slice(dot + 1) : base);
  }
  function withinBudget(text) {
    if (text.length > HIGHLIGHT_MAX_CHARS) return false;
    let lines = 1;
    for (let i = 0; i < text.length; i++) if (text.charCodeAt(i) === 10 && ++lines > HIGHLIGHT_MAX_LINES) return false;
    return true;
  }
  async function highlightCode() {
    const blocks = [...document.querySelectorAll('.code-block:not([data-diagram]) pre > code[class*="language-"]:not([data-hl])')]
      .filter(code => !code.closest('.markdown.streaming'));
    const diffs = [...document.querySelectorAll('.diff-view[data-lang-file]:not([data-hl])')];
    if (blocks.length === 0 && diffs.length === 0) return;
    let hljs;
    try { hljs = await loadHighlighter(); } catch { return; }
    for (const code of blocks) {
      code.dataset.hl = 'plain';
      const language = knownLanguage(hljs, /language-(\S+)/.exec(code.className)?.[1]);
      const text = code.textContent;
      if (!language || !withinBudget(text)) continue;
      try {
        code.innerHTML = hljs.highlight(text, { language, ignoreIllegals: true }).value;
        code.classList.add('hljs');
        code.dataset.hl = language;
      } catch (e) { console.error('highlight failed', e); }
    }
    for (const view of diffs) {
      view.dataset.hl = 'plain';
      const language = languageForFile(hljs, view.dataset.langFile);
      const lines = view.querySelectorAll('.diff-text');
      if (!language || lines.length > HIGHLIGHT_MAX_LINES) continue;
      // Line by line, as the diff shows them; a construct spanning lines (a block comment) colours per line.
      for (const line of lines) line.innerHTML = hljs.highlight(line.textContent, { language, ignoreIllegals: true }).value;
      view.classList.add('hljs');
      view.dataset.hl = language;
    }
  }
  // A box that just opened for typing (an in-place edit) takes the caret, at the end of its text.
  function focusOpened() {
    for (const el of document.querySelectorAll('[data-autofocus]:not([data-focused])')) {
      el.dataset.focused = '1';
      el.focus();
      if (typeof el.value === 'string') el.setSelectionRange(el.value.length, el.value.length);
    }
  }
  async function drawDiagrams() {
    const blocks = [...document.querySelectorAll('.code-block[data-diagram]:not([data-drawn])')]
      .filter(block => !block.closest('.markdown.streaming'));
    if (blocks.length === 0) return;
    let pele;
    try { pele = await loadPele(); } catch { return; }
    const theme = diagramTheme();
    for (const block of blocks) {
      const code = block.querySelector('pre')?.textContent ?? '';
      block.dataset.drawn = '1';
      const key = JSON.stringify([theme, code]);
      let svg = diagramCache.get(key);
      if (svg === undefined) {
        try {
          svg = pele.render(code, { fontFamily: theme.font, fontFamilyMono: theme.mono, images: false, links: false }).svg;
          // The palette goes on the root's own style, so Pele's var(--pele-*, default) picks it up inside the image.
          if (theme.vars) svg = svg.replace(/^<svg\b[^>]*?\sstyle="/, root => `${root}${theme.vars};`);
        } catch { svg = null; }
        diagramCache.set(key, svg);
        if (diagramCache.size > 32) diagramCache.delete(diagramCache.keys().next().value);
      }
      if (!svg) { block.dataset.drawn = 'failed'; continue; }
      const figure = document.createElement('div');
      figure.className = 'diagram';
      figure.title = 'Open diagram';
      const img = document.createElement('img');
      img.alt = 'Mermaid diagram';
      img.draggable = false;
      img.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
      figure.append(img);
      block.prepend(figure);
      block.classList.add('has-diagram');
    }
  }
  function openDiagram(figure) {
    const src = figure.querySelector('img')?.src;
    if (!src) return;
    const overlay = document.createElement('div');
    overlay.className = 'diagram-overlay';
    overlay.setAttribute('role', 'dialog');
    overlay.setAttribute('aria-label', 'Diagram');
    const img = document.createElement('img');
    img.src = src;
    img.alt = 'Mermaid diagram';
    overlay.append(img);
    const close = () => { overlay.remove(); document.removeEventListener('keydown', onKey, true); };
    const onKey = e => { if (e.key === 'Escape') { e.stopPropagation(); close(); } };
    overlay.addEventListener('click', close);
    document.addEventListener('keydown', onKey, true);
    document.body.append(overlay);
  }

  // Transcript scrolling. While the reader is at the bottom ("pinned"), new content keeps them there; once they
  // scroll up, nothing moves under them (the browser's scroll anchoring keeps their place as older messages load
  // above), and a button offers the way back down.
  const PIN_SLACK = 48;
  // The timeline rail (option 7 of the scroll mockups): one evenly spaced dash per message you sent. The dash for the
  // answer you're reading grows and fills left to right as you read through that answer, so a long answer still
  // shows movement; earlier dashes stay lightly filled. A click glides to a message, and the dot under the dashes says whether the view follows new output
  // (filled) or stays where you left it (hollow; click to follow). Built from the page's own bubbles, so it covers
  // what is loaded; the dashed top line loads earlier messages.
  const RAIL_PITCH = 9;
  function timelineRail(root, scroller, content, state) {
    root.replaceChildren();
    const ticksBox = document.createElement('div');
    ticksBox.className = 'rail-ticks';
    const live = document.createElement('button');
    live.type = 'button';
    live.className = 'rail-live';
    root.append(ticksBox, live);
    live.addEventListener('click', () => state.pin());
    let entries = [];
    let active = -1, frame = 0, queued = 0;

    const preview = text => {
      const line = text.replace(/\s+/g, ' ').trim();
      return line.length > 120 ? line.slice(0, 119).trimEnd() + '…' : line;
    };
    const build = () => {
      const bubbles = [...content.querySelectorAll(':scope > .message.from-user .user-bubble')];
      const older = content.querySelector('[data-older] button');
      const next = bubbles.map(b => ({ el: b.closest('.message'), text: preview(b.textContent) })).filter(e => e.text);
      if (older) next.unshift({ el: null, text: 'Show earlier messages', older });
      const same = next.length === entries.length && next.every((e, i) => e.el === entries[i].el && e.text === entries[i].text);
      if (!same) {
        entries = next;
        ticksBox.replaceChildren(...entries.map((entry, i) => {
          const tick = document.createElement('button');
          tick.type = 'button';
          tick.className = 'rail-tick' + (entry.older ? ' older' : '');
          tick.title = entry.text;
          tick.setAttribute('aria-label', entry.text);
          tick.dataset.index = i;
          const bar = document.createElement('span');
          bar.className = 'rail-bar';
          bar.append(document.createElement('b'));
          tick.append(bar);
          return tick;
        }));
        root.style.height = `min(${entries.length * RAIL_PITCH + 22}px, 60%)`;
        active = -1;
      }
      root.classList.toggle('empty', entries.length === 0);
    };
    const topOf = el => el.getBoundingClientRect().top - scroller.getBoundingClientRect().top + scroller.scrollTop;
    // The answer being read: the last message you sent whose top has passed the top of the view (the newest while
    // following), and how far through its answer the view is, 0..1, up to the next message or the end.
    const current = () => {
      const last = entries.length - 1;
      if (last < 0) return { i: -1, p: 0 };
      if (state.pinned) return { i: last, p: 1 };
      const view = scroller.scrollTop + 24;
      let lo = 0, hi = last, found = -1;
      while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        const el = entries[mid].el;
        if (!el || topOf(el) <= view) { found = mid; lo = mid + 1; } else hi = mid - 1;
      }
      if (found < 0) return { i: entries[0].el ? 0 : Math.min(1, last), p: 0 };
      if (!entries[found].el) return { i: found, p: 0 };
      const start = topOf(entries[found].el);
      const end = found < last ? topOf(entries[found + 1].el) : scroller.scrollHeight;
      return { i: found, p: Math.max(0, Math.min(1, (view - start) / Math.max(1, end - start))) };
    };
    const paint = () => {
      frame = 0;
      const { i: next, p } = current();
      const ticks = ticksBox.children;
      if (next !== active) {
        ticks[active]?.removeAttribute('aria-current');
        ticks[next]?.setAttribute('aria-current', 'location');
        active = next;
        // Keep the lit dash in sight when the rail itself scrolls (a very long chat).
        const tick = ticks[next];
        if (tick) {
          const y = tick.offsetTop, h = ticksBox.clientHeight;
          if (y < ticksBox.scrollTop) ticksBox.scrollTop = y;
          else if (y + RAIL_PITCH > ticksBox.scrollTop + h) ticksBox.scrollTop = y + RAIL_PITCH - h;
        }
      }
      for (const tick of ticks) {
        const i = +tick.dataset.index;
        tick.classList.toggle('done', i < active);
        const fill = tick.firstChild.firstChild;
        const width = i === active ? `${(p * 100).toFixed(1)}%` : '0%';
        if (fill.style.width !== width) fill.style.width = width;
      }
      const following = state.pinned;
      live.title = following ? 'Following new messages' : 'Not following new messages · click to follow';
      live.setAttribute('aria-label', live.title);
      paintPin();
    };
    // The prompt pin: the message whose answer is at the top of the view (the section being read), shown only while
    // no message you sent is on screen: its own bubble has scrolled away above and no newer one is in view yet.
    // Click goes back to it.
    const pin = root.parentElement.querySelector('[data-prompt-pin]');
    let pinned = null;
    const paintPin = () => {
      if (!pin) return;
      const view = scroller.getBoundingClientRect();
      const boxOf = e => (e.el.querySelector('.user-bubble') ?? e.el).getBoundingClientRect();
      let section = -1;
      for (let i = entries.length - 1; i >= 0; i--) {
        if (!entries[i].el) break;
        if (entries[i].el.getBoundingClientRect().top <= view.top + 2) { section = i; break; }
      }
      let found = section >= 0 ? entries[section] : null;
      for (let i = Math.max(section, 0); found && i < entries.length; i++) {
        if (!entries[i].el) continue;
        const box = boxOf(entries[i]);
        if (box.bottom > view.top + 2 && box.top < view.bottom - 2) found = null;
      }
      if (found === pinned) return;
      pinned = found;
      pin.classList.toggle('shown', !!found);
      pin.setAttribute('aria-hidden', found ? 'false' : 'true');
      pin.tabIndex = found ? 0 : -1;
      if (found) { pin.textContent = found.text; pin.title = `You said: ${found.el.querySelector('.user-bubble')?.textContent.trim() ?? found.text}`; }
    };
    pin?.addEventListener('click', () => { if (pinned) glideTo(pinned.el); });
    const update = () => { if (!frame) frame = requestAnimationFrame(paint); };
    const rebuild = () => {
      if (queued) return;
      queued = requestAnimationFrame(() => { queued = 0; build(); paint(); });
    };

    ticksBox.addEventListener('click', e => {
      const tick = e.target.closest('.rail-tick');
      const entry = entries[+tick?.dataset.index];
      if (!entry) return;
      if (entry.older) { entry.older.click(); return; }
      glideTo(entry.el);
    });
    // A click glides there (170 ms, easing out); a wheel on the chat takes over at once.
    let jumping = 0;
    const glideTo = el => {
      if (!el?.isConnected) return;
      cancelAnimationFrame(jumping);
      const from = scroller.scrollTop;
      const to = Math.max(0, Math.min(scroller.scrollHeight - scroller.clientHeight,
        from + el.getBoundingClientRect().top - scroller.getBoundingClientRect().top - 8));
      if (to < from - 2) state.unpin?.();
      const start = performance.now();
      const step = now => {
        const p = Math.min(1, (now - start) / 170);
        scroller.scrollTop = from + (to - from) * (1 - Math.pow(1 - p, 3));
        jumping = p < 1 ? requestAnimationFrame(step) : 0;
      };
      jumping = requestAnimationFrame(step);
    };
    scroller.addEventListener('wheel', () => { cancelAnimationFrame(jumping); jumping = 0; }, { passive: true });
    new MutationObserver(rebuild).observe(content, { childList: true });
    build();
    paint();
    return { update, rebuild };
  }

  function attachTranscript(scroller, view, tab) {
    if (!scroller || scroller._mercury) return;
    // Pastes and drops on this chat hand their files to this view.
    const chat = scroller.closest('.chat');
    if (chat) chat._view = view;
    const content = scroller.querySelector('.transcript-content');
    const jump = scroller.parentElement.querySelector('.jump-latest');
    const jumpLabel = jump?.querySelector('.jump-label');
    const railEl = scroller.parentElement.querySelector('[data-timeline]');
    const state = {
      pinned: true,
      pin() { setPinned(true); follow(true); },
    };
    scroller._mercury = state;
    const gap = () => scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;
    // Pinned (following new output) shows on the rail; unpinned, the pill says how much is below.
    const setPinned = pinned => {
      if (state.pinned === pinned && railEl?.classList.contains('following') === pinned) return;
      state.pinned = pinned;
      railEl?.classList.toggle('following', pinned);
      if (pinned) jump?.classList.remove('shown');
      rail?.update();
    };

    // Glide, don't jump: streamed text lands in 40 ms chunks, and snapping to each one reads as a stutter. The glide
    // is time-based (the distance left shrinks by e every 45 ms, whatever the frame rate), so it trails a fast stream
    // by about a line and settles within a few frames. A gap of more than half a screen (a chat just opened, a tab
    // come back to, a burst) snaps, since there is nothing to watch on the way.
    const GLIDE_MS = 45;
    let gliding = 0;
    let lastFrame = 0;
    const follow = (snap = false) => {
      if (!state.pinned) return;
      if (snap || gap() > scroller.clientHeight / 2) { scroller.scrollTop = scroller.scrollHeight; return; }
      if (gliding) return;
      lastFrame = performance.now();
      const step = now => {
        const left = gap();
        if (!state.pinned || left <= 1) { gliding = 0; return; }
        const share = 1 - Math.exp(-Math.max(1, now - lastFrame) / GLIDE_MS);
        lastFrame = now;
        scroller.scrollTop += Math.max(1, Math.ceil(left * share));
        gliding = requestAnimationFrame(step);
      };
      gliding = requestAnimationFrame(step);
    };

    // Only the reader unpins: a wheel or key that moves up, or any scroll we did not make that leaves the bottom.
    // Content growing or the viewport shrinking never fires a scroll, and the glide's own steps are excluded.
    let lastTop = scroller.scrollTop;
    // Whether the view sat right at the end when the content last changed: measured before content grows, since by
    // the time the resize is seen the new content already pushed the end away.
    let restingAtEnd = true;
    const unpin = () => { setPinned(false); if (gliding) { cancelAnimationFrame(gliding); gliding = 0; } };
    state.unpin = unpin;
    scroller.addEventListener('wheel', e => { if (e.deltaY < 0) unpin(); }, { passive: true });
    scroller.addEventListener('keydown', e => { if (['ArrowUp', 'PageUp', 'Home'].includes(e.key)) unpin(); });
    scroller.addEventListener('scroll', () => {
      const atBottom = gap() < PIN_SLACK;
      restingAtEnd = gap() <= 2;
      if (atBottom) setPinned(true);
      else if (!gliding && Math.abs(scroller.scrollTop - lastTop) > 2) unpin();
      if (!state.pinned && !atBottom) showJump();
      lastTop = scroller.scrollTop;
      rail?.update();
    }, { passive: true });

    // The pill: how many messages lie below what's shown, or "Scroll to bottom" (the reference client's wording).
    const showJump = () => {
      if (!jump) return;
      const bottom = scroller.getBoundingClientRect().bottom + 1;
      let below = 0;
      for (const m of content.querySelectorAll(':scope > .message')) if (m.getBoundingClientRect().bottom > bottom) below++;
      const label = below > 0 ? `${below} ${below === 1 ? 'message' : 'messages'}` : 'Scroll to bottom';
      if (jumpLabel && jumpLabel.textContent !== label) jumpLabel.textContent = label;
      jump.setAttribute('aria-label', below > 0 ? `Scroll to bottom · ${label}` : label);
      jump.classList.add('shown');
    };

    // Content growing (streamed text, a new tool) and the viewport shrinking (the activity strip, a queued message or
    // a prompt card appearing under it) both push the newest line out of sight; either way a pinned reader follows.
    // A reader resting right at the bottom follows too, even if a stray upward wheel (the trackpad's bounce at the
    // end) marked them as reading back: nothing above them moved, so there is nothing to keep in place.
    new ResizeObserver(() => {
      if (!state.pinned && restingAtEnd) setPinned(true);
      if (state.pinned) follow();
      else showJump();
      restingAtEnd = gap() <= 2;
      rail?.update();
    }).observe(content);
    new ResizeObserver(() => { follow(); rail?.update(); }).observe(scroller);
    jump?.addEventListener('click', () => state.pin());
    const rail = railEl ? timelineRail(railEl, scroller, content, state) : null;
    railEl?.classList.toggle('following', state.pinned);

    // Reaching the top loads earlier messages; the observer re-arms when the sentinel is re-rendered.
    let loading = false;
    const older = new IntersectionObserver(async entries => {
      if (loading || !entries.some(en => en.isIntersecting)) return;
      loading = true;
      // A failed load (the connection dropped) must not become an unhandled rejection; the next intersection retries.
      try { await view.invokeMethodAsync('LoadOlder'); } catch { /* retried on the next intersection */ } finally { loading = false; }
    }, { root: scroller, rootMargin: '400px 0px 0px 0px' });
    const watchSentinel = () => {
      older.disconnect();
      const sentinel = content.querySelector('[data-older]');
      if (sentinel) older.observe(sentinel);
    };
    new MutationObserver(watchSentinel).observe(content, { childList: true });
    watchSentinel();
    follow(true);
  }

  // Reordering in the chats panel: machines, a machine's agents, an agent's chats. A list is a [data-sort] element whose
  // direct children are [data-sort-item]s; a press on an item's own [data-sort-handle] that moves 5 px starts a drag,
  // and items only trade places with siblings in the same list and [data-sort-band] (pinned chats stay among pinned).
  // Only transforms move during the drag (Blazor owns the DOM order); on release .NET gets the new order and
  // re-renders, and the transforms come off as Blazor moves the nodes, so nothing flashes back to the old order.
  const SORT_THRESHOLD = 5;
  let sortEndedAt = -1e9;

  function sortableOf(handle) {
    const item = handle.closest('[data-sort-item]');
    const list = item?.parentElement;
    if (!item || !list?.matches('[data-sort]') || list.closest('[data-sort-off]')) return null;
    return { item, list };
  }

  function sortIds(list) {
    return [...list.children].filter(c => c.matches('[data-sort-item]')).map(c => c.dataset.sortItem);
  }

  function onSortDown(e) {
    if (e.button !== 0) return;
    const handle = e.target.closest?.('[data-sort-handle]');
    if (!handle) return;
    // A control inside the handle (the row's ⋯, the card's +) keeps its own press, unless it is the item itself
    // ([data-sort-grab]: the footer's approvals button), whose click is then swallowed after a drag like any other.
    const control = e.target.closest('button, input, a, select, textarea');
    if (control && control !== handle && handle.contains(control) && !control.hasAttribute('data-sort-grab')) return;
    const target = sortableOf(handle);
    if (!target) return;
    const startX = e.clientX, startY = e.clientY;
    const across = target.list.dataset.sortAxis === 'x';
    let drag = null;
    const move = ev => {
      if (!drag) {
        if (Math.abs(ev.clientY - startY) < SORT_THRESHOLD && Math.abs(ev.clientX - startX) < SORT_THRESHOLD) return;
        drag = beginSort(target, across ? startX : startY, across);
        if (!drag) { cleanup(); return; }
      }
      ev.preventDefault();
      drag.pointer = across ? ev.clientX : ev.clientY;
      drag.px = ev.clientX; drag.py = ev.clientY;
      updateSort(drag);
    };
    const up = () => { cleanup(); if (drag) endSort(drag, true); };
    const cancel = () => { cleanup(); if (drag) endSort(drag, false); };
    const key = ev => { if (ev.key === 'Escape' && drag) { ev.stopPropagation(); cancel(); } };
    function cleanup() {
      removeEventListener('pointermove', move);
      removeEventListener('pointerup', up);
      removeEventListener('pointercancel', cancel);
      removeEventListener('keydown', key, true);
    }
    addEventListener('pointermove', move);
    addEventListener('pointerup', up);
    addEventListener('pointercancel', cancel);
    addEventListener('keydown', key, true);
  }

  // A list runs down (the chats panel) or across ([data-sort-axis=x]: the footer); "top"/"height" below are along it.
  function beginSort({ item, list }, start, across = false) {
    const band = item.dataset.sortBand ?? '';
    const items = [...list.children].filter(c => c.matches('[data-sort-item]') && (c.dataset.sortBand ?? '') === band);
    if (items.length < 2 && !item.hasAttribute('data-sort-move') && !item.hasAttribute('data-chat-move')) return null;
    const scroller = across ? null : list.closest('.panel-body');
    const scrolled = () => scroller?.scrollTop ?? 0;
    const edge = el => { const r = el.getBoundingClientRect(); return across ? { top: r.left, height: r.width } : { top: r.top, height: r.height }; };
    const before = edge(item).top + scrolled();
    // A machine or agent travels folded: its chats hide while it (and its peers) move, so only headers trade places.
    if (!across) list.classList.add('sort-folding');
    const scroll0 = scrolled();
    const rects = items.map(el => { const r = edge(el); return { el, top: r.top + scroll0, height: r.height }; });
    const from = items.indexOf(item);
    // Folding what is above moves the pressed header; the drag starts from where it is now, under the pointer.
    const fold = rects[from].top - before;
    const gap = rects.length > 1 ? Math.max(0, rects[1].top - rects[0].top - rects[0].height) : 0;
    document.body.classList.add('sorting');
    item.classList.add('sort-dragging');
    for (const r of rects) if (r.el !== item) r.el.style.transition = 'transform 150ms ease';
    return { item, list, band, items, rects, from, to: from, start: start + fold, scroll0, scroller, scrolled, across,
      pointer: start, shift: rects[from].height + gap, raf: 0, velocity: 0, done: false };
  }

  function updateSort(d) {
    const dy = d.pointer - d.start + (d.scrolled() - d.scroll0);
    const axis = d.across ? 'X' : 'Y';
    d.item.style.transform = `translate${axis}(${dy}px)`;
    const me = d.rects[d.from];
    const top = me.top + dy, bottom = top + me.height;
    // A neighbour is passed once the dragged item covers half of the smaller of the two.
    let to = d.from;
    for (let i = d.from + 1; i < d.rects.length; i++)
      if (bottom > d.rects[i].top + Math.min(d.rects[i].height, me.height) / 2) to = i;
    for (let i = d.from - 1; i >= 0; i--)
      if (top < d.rects[i].top + d.rects[i].height - Math.min(d.rects[i].height, me.height) / 2) to = i;
    if (to !== d.to) {
      d.to = to;
      d.rects.forEach((r, i) => {
        if (i === d.from) return;
        const off = d.from < to && i > d.from && i <= to ? -d.shift : d.from > to && i >= to && i < d.from ? d.shift : 0;
        r.el.style.transform = off ? `translate${axis}(${off}px)` : '';
      });
    }
    if (d.item.hasAttribute('data-sort-move')) markDrop(d);
    else if (d.item.hasAttribute('data-chat-move')) window.mercury.markChatDrop?.(d);
    if (d.scroller) autoScroll(d);
  }

  // Near the panel's top or bottom edge the list scrolls under the dragged item, faster the closer to the edge.
  function autoScroll(d) {
    const r = d.scroller.getBoundingClientRect(), edge = 36;
    d.velocity = d.pointer < r.top + edge ? -Math.ceil((r.top + edge - d.pointer) / 3)
      : d.pointer > r.bottom - edge ? Math.ceil((d.pointer - (r.bottom - edge)) / 3) : 0;
    if (!d.velocity || d.raf) return;
    const tick = () => {
      if (!d.velocity || d.done) { d.raf = 0; return; }
      const before = d.scroller.scrollTop;
      d.scroller.scrollTop += d.velocity;
      if (d.scroller.scrollTop === before) { d.raf = 0; return; }
      updateSort(d);
      d.raf = d.velocity ? requestAnimationFrame(tick) : 0;
    };
    d.raf = requestAnimationFrame(tick);
  }

  // Agent folders: a card of a machine with folders can also be dropped on a folder row (into it) or, from inside a folder, below the
  // folders on the machine's loose list (out of it, at the pointer's place). Hit-testing is by rectangle: the panel ignores pointer
  // events while a drag runs. The drop is by folder id; .NET moves the agent and keeps the loose order.
  function markDrop(d) {
    const section = d.item.closest('.device-group');
    if (!section || d.px === undefined) return;
    const inRect = (el, extra = 0) => { const r = el.getBoundingClientRect(); return d.px >= r.left && d.px <= r.right && d.py >= r.top && d.py <= r.bottom + extra; };
    const own = d.item.closest('.agent-folder');
    const head = [...section.querySelectorAll('[data-folder-drop]')].find(h => h.closest('.agent-folder') !== own && inRect(h));
    const loose = section.querySelector(':scope > .device-profiles[data-sort]');
    const folders = section.querySelector('.device-folders');
    let drop = null;
    if (head) drop = { folder: head.dataset.folderDrop, el: head.closest('.agent-folder') };
    else if (own && loose && folders && d.py > folders.getBoundingClientRect().bottom && d.py <= loose.getBoundingClientRect().bottom + 40) {
      const peers = [...loose.children].filter(c => c.matches('[data-sort-item]'));
      const index = peers.filter(c => { const r = c.getBoundingClientRect(); return d.py > r.top + r.height / 2; }).length;
      drop = { loose: true, index, el: loose };
    }
    section.querySelectorAll('.drop-into').forEach(e => { if (e !== drop?.el) e.classList.remove('drop-into'); });
    drop?.el.classList.add('drop-into');
    d.drop = drop;
  }

  function finishMove(d) {
    const section = d.item.closest('.device-group');
    const machine = d.item.dataset.sortMove, agent = d.item.dataset.sortItem;
    section?.querySelectorAll('.drop-into').forEach(e => e.classList.remove('drop-into'));
    let ids = null;
    if (d.drop.loose) {
      const loose = section.querySelector(':scope > .device-profiles[data-sort]');
      ids = [...loose.children].filter(c => c.matches('[data-sort-item]')).map(c => c.dataset.sortItem).filter(id => id !== agent);
      ids.splice(Math.min(d.drop.index, ids.length), 0, agent);
    }
    const clear = () => {
      d.list.classList.remove('sort-folding');
      for (const r of d.rects) { r.el.style.transition = 'none'; r.el.style.transform = ''; }
      d.item.classList.remove('sort-dragging');
      requestAnimationFrame(() => { for (const r of d.rects) r.el.style.transition = ''; });
    };
    let cleared = false;
    const once = () => { if (cleared) return; cleared = true; observer.disconnect(); clear(); };
    const observer = new MutationObserver(once);
    if (section) observer.observe(section, { childList: true, subtree: true });
    setTimeout(once, 500);
    if (d.drop.chat) app?.invokeMethodAsync('MoveChat', ...d.drop.chat);
    else app?.invokeMethodAsync('MoveAgent', machine, agent, d.drop.folder ?? null, ids);
  }

  function endSort(d, commit) {
    d.done = true;
    if (d.raf) cancelAnimationFrame(d.raf);
    if (!commit || !d.drop) d.item.closest('.device-group')?.querySelectorAll('.drop-into').forEach(e => e.classList.remove('drop-into'));
    if (commit && d.drop) { document.body.classList.remove('sorting'); sortEndedAt = performance.now(); finishMove(d); return; }
    document.body.classList.remove('sorting');
    sortEndedAt = performance.now();
    const clear = () => {
      d.list.classList.remove('sort-folding');
      for (const r of d.rects) { r.el.style.transition = 'none'; r.el.style.transform = ''; }
      d.item.classList.remove('sort-dragging');
      requestAnimationFrame(() => { for (const r of d.rects) r.el.style.transition = ''; });
    };
    if (!commit || d.to === d.from) {
      // Nothing moved: everything glides back.
      for (const r of d.rects) { r.el.style.transition = 'transform 150ms ease'; r.el.style.transform = ''; }
      setTimeout(() => { d.list.classList.remove('sort-folding'); d.item.classList.remove('sort-dragging'); for (const r of d.rects) r.el.style.transition = ''; }, 160);
      return;
    }
    const band = d.items.map(el => el.dataset.sortItem);
    const [moved] = band.splice(d.from, 1);
    band.splice(d.to, 0, moved);
    let k = 0;
    const ids = [...d.list.children].filter(c => c.matches('[data-sort-item]'))
      .map(c => (c.dataset.sortBand ?? '') === d.band ? band[k++] : c.dataset.sortItem);
    commitOrder(d.list, ids, clear);
  }

  // The transforms come off in the same task Blazor reorders the nodes (a mutation callback runs before paint).
  function commitOrder(list, ids, clear) {
    let cleared = false;
    const once = () => { if (cleared) return; cleared = true; observer.disconnect(); clear(); };
    const observer = new MutationObserver(once);
    observer.observe(list, { childList: true });
    setTimeout(once, 500);
    return app?.invokeMethodAsync('Reorder', list.dataset.sort, ids);
  }

  // The click that ends a drag must not also open the chat or toggle the card it started on.
  function swallowClickAfterSort(e) {
    if (performance.now() - sortEndedAt > 400) return;
    sortEndedAt = -1e9;
    e.stopPropagation();
    e.preventDefault();
  }

  // Alt+↑ / Alt+↓ (Alt+← / Alt+→ in the footer) on a focused item moves it one place, for the keyboard.
  async function onSortKey(e) {
    const step = { ArrowUp: -1, ArrowDown: 1, ArrowLeft: -1, ArrowRight: 1 }[e.key];
    if (!e.altKey || !step) return;
    const handle = e.target.closest?.('[data-sort-handle]');
    const target = handle && sortableOf(handle);
    if (!target || (target.list.dataset.sortAxis === 'x') !== (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) return;
    e.preventDefault();
    const { item, list } = target;
    const band = item.dataset.sortBand ?? '';
    const peers = [...list.children].filter(c => c.matches('[data-sort-item]') && (c.dataset.sortBand ?? '') === band);
    const from = peers.indexOf(item), to = from + step;
    if (to < 0 || to >= peers.length) return;
    const ids = sortIds(list);
    const a = ids.indexOf(item.dataset.sortItem), b = ids.indexOf(peers[to].dataset.sortItem);
    [ids[a], ids[b]] = [ids[b], ids[a]];
    const id = item.dataset.sortItem, name = list.dataset.sort;
    await commitOrder(list, ids, () => {});
    // Moving a focused node blurs it; focus follows the item to its new place.
    requestAnimationFrame(() => {
      const moved = [...document.querySelectorAll('[data-sort]')].find(l => l.dataset.sort === name)
        ?.querySelector(`:scope > [data-sort-item="${CSS.escape(id)}"]`);
      (moved?.matches('[data-sort-handle]') ? moved : moved?.querySelector('[data-sort-handle]'))?.focus({ preventScroll: true });
    });
  }

  function revealTab(id) {
    document.querySelector(`.tab[data-tab="${id}"]`)?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const pane = document.querySelector(`.tabpane[data-tab="${id}"]`);
    // A hidden pane may have grown while away; a pinned reader comes back to the latest.
    const scroller = pane?.querySelector('.transcript');
    if (scroller?._mercury?.pinned) scroller.scrollTop = scroller.scrollHeight;
    // The shown pane's composer takes focus, so typing goes to the chat just switched to.
    focusComposer(id);
  }

  function focusComposer(id) {
    const pane = id ? document.querySelector(`.tabpane[data-tab="${id}"]`) : document.querySelector('.tabpane.active');
    const input = pane?.querySelector('.composer-input');
    if (input && mayTakeFocus()) input.focus({ preventScroll: true });
  }

  // Taking focus is right unless the user is typing somewhere else that is still on screen (the panel's search,
  // a rename box) or a menu is open; a click on a chat row or tab leaves focus on a button, which may move.
  function mayTakeFocus() {
    if (document.querySelector('[data-popup-open]')) return false;
    const active = document.activeElement;
    if (!active || active === document.body || active.matches('.composer-input')) return true;
    if (active.closest('.tabpane:not(.active)') || !active.offsetParent) return true;
    return !active.matches('input, textarea, select, [contenteditable=""], [contenteditable="true"]');
  }

  // A box that keeps to its end as lines arrive (a subagent's transcript tail).
  function scrollToEnd(el) { if (el) el.scrollTop = el.scrollHeight; }

  // A link out of the app (a provider's sign-in page) opens in the default browser through .NET.
  function openExternal(url) { app?.invokeMethodAsync('OpenExternal', url); }


  // ═══ Reading features: math, link chips, find in chat ═══════════════════════════════════════════════════════════

  // Math. The page gets every formula as `<span class="math" data-tex>` holding the source as written; once typeset
  // the span holds KaTeX's output. Reply text still streaming typesets every block the writer has left behind (the
  // finished formulas come from a cache within the same frame the markup was replaced, so nothing flickers) and
  // leaves the block being written as source. TeX KaTeX rejects keeps its source, never an error box.
  const MATH_CACHE_MAX = 512;
  const mathCache = new Map();
  let katexLoading = null;
  function loadKatex() {
    if (window.katex) return Promise.resolve(window.katex);
    katexLoading ??= new Promise((resolve, reject) => {
      const link = document.createElement('link');
      link.rel = 'stylesheet';
      link.href = 'lib/katex/katex.min.css';
      document.head.append(link);
      const script = document.createElement('script');
      script.src = 'lib/katex/katex.min.js';
      script.onload = () => resolve(window.katex);
      script.onerror = () => { katexLoading = null; reject(new Error('math renderer failed to load')); };
      document.head.append(script);
    });
    return katexLoading;
  }
  function typeset(katex, tex, display) {
    const key = (display ? 'd' : 'i') + '\u0001' + tex;
    if (mathCache.has(key)) {
      const held = mathCache.get(key);
      mathCache.delete(key);
      mathCache.set(key, held);
      return held;
    }
    let html = null;
    try { html = katex.renderToString(tex, { displayMode: display, throwOnError: true, strict: 'ignore', output: 'html' }); } catch { html = null; }
    mathCache.set(key, html);
    if (mathCache.size > MATH_CACHE_MAX) mathCache.delete(mathCache.keys().next().value);
    return html;
  }
  async function drawMath() {
    const pending = [...document.querySelectorAll('.markdown .math:not([data-typeset])')].filter(el => {
      const root = el.closest('.markdown');
      if (!root.classList.contains('streaming')) return true;
      let block = el;
      while (block.parentElement && block.parentElement !== root) block = block.parentElement;
      return block !== root.lastElementChild;
    });
    if (pending.length === 0) return;
    let katex = window.katex;
    if (!katex) { try { katex = await loadKatex(); } catch { return; } }
    for (const el of pending) {
      if (!el.isConnected || el.dataset.typeset) continue;
      el.dataset.typeset = '1';
      const html = typeset(katex, el.dataset.tex ?? '', el.classList.contains('math-display'));
      if (html === null) { el.classList.add('math-bad'); continue; }
      el.innerHTML = html;
      el.classList.add('math-done');
    }
  }

  // Link chips. A GitHub pull request / issue or Linear issue link is a chip (the markup carries its target); a chip
  // near the viewport asks the gateway for its state, as the reference client does, and shows it as a coloured glyph
  // (open, draft, merged, closed; a Linear issue's workflow state) with the title in the tooltip. No answer (an issue,
  // no credentials, offline) leaves the plain chip. Nothing here calls GitHub or Linear from the page.
  let chipWatcher = null;
  function drawChips() {
    const fresh = document.querySelectorAll('.markdown:not(.streaming) a.link-chip:not([data-chip-seen])');
    if (fresh.length === 0) return;
    chipWatcher ??= new IntersectionObserver(entries => {
      for (const entry of entries) {
        if (!entry.isIntersecting) continue;
        chipWatcher.unobserve(entry.target);
        fillChip(entry.target);
      }
    }, { rootMargin: '200px' });
    for (const chip of fresh) {
      chip.dataset.chipSeen = '1';
      if (chip.dataset.chip === 'issue') continue;
      chipWatcher.observe(chip);
    }
  }
  async function fillChip(chip) {
    const view = chip.closest('.chat')?._view;
    if (!view) return;
    const d = chip.dataset;
    let preview = null;
    try { preview = await view.invokeMethodAsync('LinkPreview', d.chip, d.owner ?? '', d.repo ?? '', Number(d.number) || 0, d.workspace ?? '', d.identifier ?? ''); }
    catch { return; }
    if (!preview || !chip.isConnected) return;
    chip.dataset.state = preview.state;
    const head = d.chip === 'pr' ? `#${d.number} ` : '';
    chip.title = `${head}${preview.title}${preview.detail ? ` · ${preview.detail}` : ''}`;
  }

  // Find in chat (⌘F). Counting, stepping and painting are the page's; what the page cannot see is the .NET side's:
  // `FindPrepare` loads the older history, draws back to the oldest message holding a match and opens the folded steps
  // that hold one, then the page walks the drawn text. Matches are painted with the CSS Custom Highlight API, so
  // the transcript's DOM is never touched (Blazor owns it) and a streaming reply re-renders freely under them.
  const FIND_SKIP = '.find-bar, .code-copy, .math-done, .tool-raw, .message-actions, .timeline-rail, .edit-composer, textarea, script, style';
  const FIND_BLOCK = 'p, li, pre, div, td, th, h1, h2, h3, h4, h5, h6, summary, button, blockquote, tr';
  const FIND_MAX_HITS = 20000;

  function activeChat() {
    if (document.querySelector('.settings-page, .agents-page, .shell.agents-open, .shell.settings-open')) return null;
    return [...document.querySelectorAll('.chat')].find(c => c.offsetParent !== null && c._view) ?? null;
  }
  const findBar = chat => chat.querySelector('[data-find]');
  const findOpen = chat => { const bar = findBar(chat); return !!bar && !bar.hidden; };

  function onFindKey(e) {
    if (e.isComposing) return;
    const plain = !e.shiftKey && !e.altKey;
    if ((e.metaKey || e.ctrlKey) && plain && e.key.toLowerCase() === 'f') {
      const chat = activeChat();
      if (!chat) return;
      e.preventDefault();
      e.stopPropagation();
      openFind(chat);
      return;
    }
    const chat = activeChat();
    if (!chat || !findOpen(chat)) return;
    if ((e.metaKey || e.ctrlKey) && !e.altKey && e.key.toLowerCase() === 'g') {
      e.preventDefault();
      stepFind(chat, e.shiftKey ? -1 : 1);
      return;
    }
    const inBar = !!e.target.closest?.('[data-find]');
    if (e.key === 'Escape' && !e.shiftKey && !e.altKey && !e.metaKey && !e.ctrlKey && (inBar || !e.target.matches?.('input, textarea, select'))) {
      e.preventDefault();
      e.stopImmediatePropagation();
      closeFind(chat);
      return;
    }
    if (!inBar) return;
    if (e.key === 'Enter' || (!e.altKey && !e.metaKey && !e.ctrlKey && (e.key === 'ArrowDown' || e.key === 'ArrowUp'))) {
      e.preventDefault();
      e.stopPropagation();
      stepFind(chat, e.key === 'ArrowUp' || (e.key === 'Enter' && e.shiftKey) ? -1 : 1);
    }
  }

  function openFind(chat) {
    const bar = findBar(chat);
    if (!bar) return;
    const input = bar.querySelector('[data-find-input]');
    chat._find ??= { token: 0, ranges: [], index: -1, query: '', prepared: false, more: false, timer: 0, watcher: null };
    if (!bar._wired) {
      bar._wired = true;
      input.addEventListener('input', () => { clearTimeout(chat._find.timer); chat._find.timer = setTimeout(() => runFind(chat), 140); });
      bar.querySelector('[data-find-next]').addEventListener('click', () => stepFind(chat, 1));
      bar.querySelector('[data-find-prev]').addEventListener('click', () => stepFind(chat, -1));
      bar.querySelector('[data-find-close]').addEventListener('click', () => closeFind(chat));
    }
    const picked = window.getSelection()?.toString().trim() ?? '';
    const wasOpen = !bar.hidden;
    bar.hidden = false;
    if (picked && picked.length <= 200 && !picked.includes('\n') && !document.activeElement?.matches?.('.composer-input')) input.value = picked;
    else if (!wasOpen && document.activeElement?.matches?.('.composer-input')) {
      const sel = document.activeElement;
      const text = sel.value.slice(sel.selectionStart, sel.selectionEnd).trim();
      if (text && text.length <= 200 && !text.includes('\n')) input.value = text;
    }
    input.focus();
    input.select();
    if (input.value && (!wasOpen || input.value !== chat._find.query)) runFind(chat);
  }

  function closeFind(chat) {
    const bar = findBar(chat);
    const state = chat._find;
    if (!bar || bar.hidden) return;
    bar.hidden = true;
    if (state) {
      state.token++;
      clearTimeout(state.timer);
      state.watcher?.disconnect();
      state.watcher = null;
      state.ranges = [];
      state.index = -1;
      state.query = '';
      if (state.prepared) { state.prepared = false; chat._view?.invokeMethodAsync('FindClose').catch(() => {}); }
    }
    paintFind(chat, [], null);
    setFindCount(chat, '');
    focusComposer(chat.closest('[data-tab]')?.dataset.tab);
  }

  function setFindCount(chat, text) {
    const el = findBar(chat)?.querySelector('[data-find-count]');
    if (el) el.textContent = text;
  }
  // The highlight registry is page-wide: only the chat on screen may set or clear it, or a background chat's stream or
  // close would repaint or wipe the visible chat's matches.
  function paintFind(chat, ranges, active) {
    if (!window.CSS?.highlights || chat.offsetParent === null) return;
    if (ranges.length === 0) { CSS.highlights.delete('find-hit'); CSS.highlights.delete('find-active'); return; }
    CSS.highlights.set('find-hit', new Highlight(...ranges));
    if (active) CSS.highlights.set('find-active', new Highlight(active)); else CSS.highlights.delete('find-active');
  }
  const nextFrames = n => new Promise(resolve => { const tick = k => k <= 0 ? resolve() : requestAnimationFrame(() => tick(k - 1)); tick(n); });
  async function waitFor(test, ms) {
    const until = performance.now() + ms;
    while (!test() && performance.now() < until) await nextFrames(1);
  }

  // The ranges of every occurrence of `query` in the transcript text that is drawn, in reading order. Text is joined
  // per block (a paragraph, a list item, a code block), so a match can span inline markup but never two blocks.
  function collectHits(root, query) {
    const needle = query.toLowerCase();
    const ranges = [];
    const skipped = new Map();
    const skip = el => {
      if (!skipped.has(el)) skipped.set(el, !!el.closest(FIND_SKIP));
      return skipped.get(el);
    };
    let block = null, parts = [];
    const lower = text => {
      const l = text.toLowerCase();
      return l.length === text.length ? l : [...text].map(ch => { const c = ch.toLowerCase(); return c.length === ch.length ? c : ch; }).join('');
    };
    const flush = () => {
      if (parts.length === 0) return;
      const hay = lower(parts.map(p => p.node.data).join(''));
      let k = 0;
      for (let hit = hay.indexOf(needle); hit >= 0 && ranges.length < FIND_MAX_HITS; hit = hay.indexOf(needle, hit + needle.length)) {
        while (k < parts.length - 1 && parts[k].start + parts[k].node.data.length <= hit) k++;
        const range = document.createRange();
        range.setStart(parts[k].node, hit - parts[k].start);
        let j = k;
        const end = hit + needle.length;
        while (j < parts.length - 1 && parts[j].start + parts[j].node.data.length < end) j++;
        range.setEnd(parts[j].node, end - parts[j].start);
        ranges.push(range);
      }
      parts = [];
    };
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    let offset = 0;
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const el = node.parentElement;
      if (!el || node.data.length === 0 || skip(el)) continue;
      const owner = el.closest(FIND_BLOCK) ?? root;
      if (owner !== block) { flush(); block = owner; offset = 0; }
      parts.push({ node, start: offset });
      offset += node.data.length;
    }
    flush();
    return ranges;
  }

  async function runFind(chat, keepPlace = false) {
    const state = chat._find;
    const bar = findBar(chat);
    if (!state || !bar || bar.hidden) return;
    const query = bar.querySelector('[data-find-input]').value;
    const mine = ++state.token;
    state.query = query;
    if (!query) {
      state.ranges = [];
      state.index = -1;
      paintFind(chat, [], null);
      setFindCount(chat, '');
      if (state.prepared) { state.prepared = false; chat._view?.invokeMethodAsync('FindClose').catch(() => {}); }
      return;
    }
    setFindCount(chat, 'Searching…');
    let answer = { id: '', more: false };
    try { answer = await chat._view.invokeMethodAsync('FindPrepare', query); state.prepared = true; } catch { /* the page's own text still counts */ }
    if (mine !== state.token) return;
    state.more = answer.more;
    if (answer.id) await waitFor(() => chat.querySelector(`[data-message="${CSS.escape(answer.id)}"]`), 4000);
    await nextFrames(2);
    if (mine !== state.token) return;
    collectFind(chat, true);
    // Nothing drawn matches but older messages do: draw further back until one shows (or there is nothing older).
    while (mine === state.token && state.ranges.length === 0 && state.more) {
      setFindCount(chat, 'Searching…');
      let more;
      try { more = await chat._view.invokeMethodAsync('FindMore'); } catch { break; }
      state.more = more.more;
      if (more.id) await waitFor(() => chat.querySelector(`[data-message="${CSS.escape(more.id)}"]`), 4000);
      await nextFrames(2);
      if (mine !== state.token) return;
      collectFind(chat, true);
    }
    if (mine === state.token) watchFind(chat);
  }

  // Re-reads the drawn text for the current query; the first match at or below the top of the view becomes the
  // current one (or the same ordinal again when the transcript only grew).
  function collectFind(chat, jump) {
    const state = chat._find;
    const content = chat.querySelector('.transcript-content');
    if (!state || !content) return;
    state.ranges = state.query ? collectHits(content, state.query) : [];
    if (state.ranges.length === 0) {
      state.index = -1;
      paintFind(chat, [], null);
      setFindCount(chat, 'No matches');
      return;
    }
    if (jump) {
      const top = chat.querySelector('.transcript').getBoundingClientRect().top;
      const first = state.ranges.findIndex(r => r.getBoundingClientRect().bottom > top + 1);
      state.index = first >= 0 ? first : 0;
      showFind(chat, true);
    } else {
      state.index = Math.min(Math.max(state.index, 0), state.ranges.length - 1);
      showFind(chat, false);
    }
  }

  function showFind(chat, scroll) {
    const state = chat._find;
    const range = state.ranges[state.index];
    setFindCount(chat, `${state.index + 1} of ${state.ranges.length}${state.more || state.ranges.length >= FIND_MAX_HITS ? '+' : ''}`);
    paintFind(chat, state.ranges, range);
    if (!scroll || !range) return;
    // A match inside a folded part (the reader's collapsed thought process, a notice) opens it.
    for (let d = range.startContainer.parentElement?.closest('details:not([open])'); d; d = d.parentElement?.closest('details:not([open])')) d.open = true;
    const scroller = chat.querySelector('.transcript');
    scroller?._mercury?.unpin?.();
    const off = () => {
      const box = range.getBoundingClientRect();
      const view = scroller.getBoundingClientRect();
      return box.top - view.top - (view.height - box.height) / 2;
    };
    // Off-screen messages are skipped by the layout (content-visibility), so their size firms up as they come near:
    // scroll, let a frame or two pass, and correct until the match sits at the middle of the view.
    range.startContainer.parentElement?.scrollIntoView({ block: 'nearest' });
    (async () => {
      for (let pass = 0; pass < 12; pass++) {
        const delta = off();
        if (Math.abs(delta) < 6 && pass > 0) break;
        scroller.scrollTop += delta;
        await nextFrames(2);
        if (chat._find.ranges[chat._find.index] !== range || !range.startContainer.isConnected) return;
      }
    })();
  }

  async function stepFind(chat, direction) {
    const state = chat._find;
    if (!state) return;
    if (state.ranges.length === 0) { if (state.query) runFind(chat); return; }
    // Back past the oldest drawn match while older ones exist: draw further back, then step onto the one before.
    if (direction < 0 && state.index === 0 && state.more) {
      if (state.stepping) return;
      state.stepping = true;
      const before = state.ranges.length, mine = state.token;
      try {
        const answer = await chat._view.invokeMethodAsync('FindMore');
        state.more = answer.more;
        if (answer.id) await waitFor(() => chat.querySelector(`[data-message="${CSS.escape(answer.id)}"]`), 4000);
        await nextFrames(2);
        if (mine !== state.token) return;
        collectFind(chat, false);
        const added = state.ranges.length - before;
        state.index = added > 0 ? added - 1 : state.ranges.length - 1;
        showFind(chat, true);
      } catch { /* stay where we are */ } finally { state.stepping = false; }
      return;
    }
    state.index = (state.index + direction + state.ranges.length) % state.ranges.length;
    showFind(chat, true);
  }

  // Text arriving while the bar is open (a streaming reply, a step finishing, an older page) is counted again.
  function watchFind(chat) {
    const state = chat._find;
    const content = chat.querySelector('.transcript-content');
    if (!state || !content || state.watcher) return;
    let queued = 0;
    state.watcher = new MutationObserver(() => {
      if (queued) return;
      queued = setTimeout(() => {
        queued = 0;
        if (findOpen(chat) && state.query) collectFind(chat, false);
      }, 300);
    });
    state.watcher.observe(content, { childList: true, subtree: true, characterData: true });
  }

  return { origin: () => location.origin, init, revealTab, focusComposer, attachTranscript, openModelPicker, fitPopup, refocusOpener, scrollToEnd, scrollToPanel, scrollToMachine, openExternal };
})();

/* ---- Collaboration groups ---- */
// The group view's page-side bits: Enter sends the composer (Shift+Enter is a new line), the conversation pane follows
// to its newest end, and a card's link scrolls a Bot Chat to the message it came from.
window.mercuryGroups = (() => {
  document.addEventListener('keydown', e => {
    const box = e.target.closest?.('textarea[data-group-input]');
    if (!box || e.key !== 'Enter' || e.shiftKey || e.isComposing) return;
    e.preventDefault();
    box.form?.querySelector('[data-group-send]:not([disabled])')?.click();
  });

  // Follows to the end when the person was at (or near) it, and on the first draw.
  function followEnd(id) {
    const pane = document.getElementById(id);
    if (!pane) return;
    if (pane.dataset.stuck !== 'false') requestAnimationFrame(() => { pane.scrollTop = pane.scrollHeight; });
    if (!pane.dataset.watching) {
      pane.dataset.watching = 'true';
      pane.addEventListener('scroll', () => { pane.dataset.stuck = String(pane.scrollHeight - pane.scrollTop - pane.clientHeight < 80); }, { passive: true });
    }
  }

  // The Bot Chat's tab was just brought forward; its transcript may still be loading.
  async function scrollToMessage(tabId, messageId) {
    const deadline = performance.now() + 4000;
    while (performance.now() < deadline) {
      const el = document.querySelector(`.tabpane[data-tab="${CSS.escape(tabId)}"] [data-message="${CSS.escape(messageId)}"]`);
      if (el) {
        el.scrollIntoView({ block: 'center' });
        el.classList.add('group-flash');
        setTimeout(() => el.classList.remove('group-flash'), 1800);
        return;
      }
      await new Promise(r => setTimeout(r, 150));
    }
  }

  return { followEnd, scrollToMessage };
})();

// ---- Member tags ----
// Enter in a tag box adds the typed tag (the component does that); it must never submit the dialog's form.
document.addEventListener('keydown', e => {
  if (e.key === 'Enter' && e.target instanceof Element && e.target.classList.contains('tag-input')) e.preventDefault();
}, true);

// ---- Chatter tracker ----
// "jump to it" in a group's header: scroll to the thread (its id may hold slashes, so compare the attribute, not a selector) and flash it.
window.mercuryGroups.scrollToThread = (id) => {
  const el = [...document.querySelectorAll('.tabpane.active [data-thread]')].find(t => t.dataset.thread === id);
  if (!el) return false;
  el.scrollIntoView({ block: 'center', behavior: 'smooth' });
  el.classList.add('group-flash');
  setTimeout(() => el.classList.remove('group-flash'), 1800);
  return true;
};

// ---- Agent problem popover ----
// Opens under its warning mark, kept inside the window (flips above when it would run off the bottom).
window.mercuryProblem = {
  place(pop, anchor) {
    if (!pop || !anchor) return;
    const a = anchor.getBoundingClientRect(), r = pop.getBoundingClientRect(), pad = 8;
    const left = Math.max(pad, Math.min(a.left, innerWidth - pad - r.width));
    const below = a.bottom + 6;
    const top = below + r.height > innerHeight - pad ? Math.max(pad, a.top - 6 - r.height) : below;
    pop.style.left = left + 'px';
    pop.style.top = top + 'px';
    pop.querySelector('button:not([hidden])')?.focus({ preventScroll: true });
  },
};

// ---- Overview tab ----
window.mercuryOverview = {
  // The Overview button asks for the Items section: bring it into view once the tab is drawn.
  revealItems: () => requestAnimationFrame(() => document.querySelector('.ov-pane [data-section="items"]')?.scrollIntoView({ block: 'nearest' })),
  // "Review" on a Needs-you row: the waiting card in the transcript, scrolled into view with its first control focused.
  reviewPrompt: (id) => {
    const card = [...document.querySelectorAll('[data-prompt]')].find(el => el.dataset.prompt === id);
    if (!card) return false;
    card.scrollIntoView({ block: 'center' });
    card.querySelector('button, textarea, input')?.focus({ preventScroll: true });
    return true;
  },
};

// ---- Attention notifications (docs/notifications.md) ----
// A clicked notification: the tab's waiting card (approval or question) in view with its first control focused, else
// its composer. The tab was only just activated, so its pane and card may land a little later.
window.mercury.revealPrompt = (tabId) => {
  const started = performance.now();
  const step = () => {
    const pane = document.querySelector(`.tabpane[data-tab="${tabId}"]`);
    const card = pane?.classList.contains('active') ? pane.querySelector('.prompt-card') : null;
    if (card) {
      card.scrollIntoView({ block: 'nearest' });
      const target = card.querySelector('button:not([disabled]), textarea, input');
      target?.focus({ preventScroll: true });
      // The tab bar's own switch handling lands a moment later and hands the composer the keyboard; for a short while
      // the card keeps it, unless the person clicks or types first.
      if (target) {
        const keep = (e) => { if (e.target.matches?.('.composer-input')) target.focus({ preventScroll: true }); };
        const stop = () => { pane.removeEventListener('focusin', keep); removeEventListener('pointerdown', stop, true); removeEventListener('keydown', stop, true); };
        pane.addEventListener('focusin', keep);
        addEventListener('pointerdown', stop, true);
        addEventListener('keydown', stop, true);
        setTimeout(stop, 800);
      }
      return;
    }
    if (performance.now() - started < 3000) setTimeout(step, 50);
    else window.mercury.focusComposer(tabId);
  };
  step();
};

// ---- Chat folders (docs/group-store-protocol.md § Chat folders) ----
// While a chat row of an agent with folders is dragged: over another chat folder's row it goes into that folder; from inside a folder,
// over the agent's loose chats (or just below the folders) it comes out. Hit-testing is by rectangle, like agent folders, and the drop
// is by folder id. The sort code calls this and, on release, hands d.drop.chat to .NET's MoveChat.
window.mercury.markChatDrop = (d) => {
  const card = d.item.closest('.profile-card');
  if (!card || d.px === undefined) return;
  const inRect = (el, extra = 0) => { const r = el.getBoundingClientRect(); return d.px >= r.left && d.px <= r.right && d.py >= r.top && d.py <= r.bottom + extra; };
  const own = d.item.closest('.chat-folder');
  const head = [...card.querySelectorAll('[data-chat-folder-drop]')].find(h => h.closest('.chat-folder') !== own && inRect(h));
  const folders = card.querySelector(':scope > .chat-folders');
  const loose = card.querySelector(':scope > .session-list[data-sort]');
  let drop = null;
  if (head) drop = { el: head.closest('.chat-folder'), folder: head.dataset.chatFolderDrop };
  else if (own && loose && folders && d.py > folders.getBoundingClientRect().bottom && d.py <= loose.getBoundingClientRect().bottom + 40) drop = { el: loose, folder: null };
  card.querySelectorAll('.drop-into').forEach(e => { if (e !== drop?.el) e.classList.remove('drop-into'); });
  drop?.el.classList.add('drop-into');
  d.drop = drop && { el: drop.el, chat: [d.item.dataset.chatMove, card.dataset.profile, d.item.dataset.sortItem, drop.folder] };
};


// ---- Updates window (docs/mercury-plugin.md § Updates window) ----
// While the window is open it owns the keyboard: Escape closes it and nothing behind it (no stopped turn, no closed Settings), Tab
// stays inside, focus starts in the window and goes back to where it came from on close. .NET hears only the Escape.
window.mercury.updatesWindow = (() => {
  let shown = null;
  const focusables = root => [...root.querySelectorAll('button, a[href], input, select, textarea, summary, [tabindex]')]
    .filter(el => !el.disabled && el.tabIndex >= 0 && el.offsetParent !== null);
  function onKey(e) {
    if (!shown) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopImmediatePropagation();
      shown.ref.invokeMethodAsync('CloseFromKey');
      return;
    }
    if (e.key !== 'Tab') return;
    const items = focusables(shown.root);
    const at = document.activeElement;
    if (items.length === 0) { e.preventDefault(); shown.root.focus(); return; }
    if (!shown.root.contains(at) || at === shown.root) { e.preventDefault(); (e.shiftKey ? items[items.length - 1] : items[0]).focus(); return; }
    if (e.shiftKey && at === items[0]) { e.preventDefault(); items[items.length - 1].focus(); }
    else if (!e.shiftKey && at === items[items.length - 1]) { e.preventDefault(); items[0].focus(); }
  }
  function open(root, ref) {
    if (shown) return;
    shown = { root, ref, opener: document.activeElement };
    document.addEventListener('keydown', onKey, true);
    root.focus();
  }
  function close() {
    if (!shown) return;
    const { opener } = shown;
    shown = null;
    document.removeEventListener('keydown', onKey, true);
    // The opener may have been redrawn (a row that hid itself); the search box is then the nearest stable place.
    (opener?.isConnected && opener !== document.body ? opener : document.querySelector('#chats-search'))?.focus();
  }
  function scrollTo(id) {
    document.querySelector(`.updates-dialog [data-update-section="${CSS.escape(id)}"]`)?.scrollIntoView({ block: 'nearest' });
  }
  return { open, close, scrollTo };
})();
