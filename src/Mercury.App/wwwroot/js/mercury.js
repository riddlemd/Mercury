// Page-side behaviour that must not round-trip through .NET per event: the splitter drag, draft saving, sending on
// Enter, transcript scrolling, revealing the active tab. .NET is told only results (a width on release, a draft
// after a pause, a prompt to send).
window.mercury = (() => {
  let app = null;

  function init(dotnet) {
    app = dotnet;
    document.addEventListener('pointerdown', onSplitterDown);
    document.addEventListener('dblclick', e => { if (e.target.id === 'chats-splitter') app.invokeMethodAsync('ResetChatsWidth'); });
    document.addEventListener('input', onDraftInput);
    document.addEventListener('keydown', onComposerKey);
    document.addEventListener('click', onClick);
    document.addEventListener('pointerdown', closePopupsOutside, true);
    document.addEventListener('keydown', e => { if (e.key === 'Escape') closePopups(null); });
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
    const splitter = e.target.closest?.('#chats-splitter');
    if (!splitter || e.button !== 0) return;
    e.preventDefault();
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
    if (!input.dataset?.draftTab) return;
    if (input.value.trim() === '' && approvalKey(e, input.closest('.tabpane'))) return;
    if (onSlashKey(e, input)) return;
    if (e.key === 'ArrowUp' || e.key === 'ArrowDown' || e.key === 'Escape') { onRecallKey(e, input); return; }
    if (e.key !== 'Enter' || e.shiftKey || e.isComposing || e.keyCode === 229) return;
    e.preventDefault();
    send(input);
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
        if (!items.length || recall.get(input)) return;
        run = { items, index: items.length, draft: input.value };
        recall.set(input, run);
      }
      if (run.index === 0) return;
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

  function send(input) {
    const text = input.value;
    if (!text.trim()) return;
    const tab = input.dataset.draftTab;
    recall.delete(input);
    input.value = '';
    clearTimeout(draftTimers.get(tab));
    draftTimers.delete(tab);
    // A sent prompt always brings the reader to the bottom, where the reply will appear.
    const scroller = input.closest('.chat')?.querySelector('.transcript');
    if (scroller?._mercury) scroller._mercury.pin();
    app?.invokeMethodAsync('Send', tab, text);
  }

  function onClick(e) {
    const sendButton = e.target.closest?.('[data-send-tab]');
    if (sendButton) {
      const input = sendButton.closest('.composer')?.querySelector('.composer-input');
      if (input) { send(input); input.focus(); }
      return;
    }
    const link = e.target.closest?.('a.ext-link');
    if (link) {
      e.preventDefault();
      const href = link.getAttribute('href');
      if (href) app?.invokeMethodAsync('OpenExternal', href);
    }
  }

  // Transcript scrolling. While the reader is at the bottom ("pinned"), new content keeps them there; once they
  // scroll up, nothing moves under them (the browser's scroll anchoring keeps their place as older messages load
  // above), and a button offers the way back down.
  const PIN_SLACK = 48;
  function attachTranscript(scroller, view, tab) {
    if (!scroller || scroller._mercury) return;
    const content = scroller.querySelector('.transcript-content');
    const jump = scroller.parentElement.querySelector('.jump-latest');
    const state = {
      pinned: true,
      pin() { state.pinned = true; jump?.classList.remove('shown'); follow(true); },
    };
    scroller._mercury = state;
    const gap = () => scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;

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
    const unpin = () => { state.pinned = false; if (gliding) { cancelAnimationFrame(gliding); gliding = 0; } };
    scroller.addEventListener('wheel', e => { if (e.deltaY < 0) unpin(); }, { passive: true });
    scroller.addEventListener('keydown', e => { if (['ArrowUp', 'PageUp', 'Home'].includes(e.key)) unpin(); });
    scroller.addEventListener('scroll', () => {
      const atBottom = gap() < PIN_SLACK;
      if (atBottom) { state.pinned = true; jump?.classList.remove('shown'); }
      else if (!gliding && Math.abs(scroller.scrollTop - lastTop) > 2) unpin();
      if (!state.pinned && !atBottom) jump?.classList.add('shown');
      lastTop = scroller.scrollTop;
    }, { passive: true });

    // Content growing (streamed text, a new tool) and the viewport shrinking (the activity strip, a queued message or
    // a prompt card appearing under it) both push the newest line out of sight; either way a pinned reader follows.
    new ResizeObserver(() => {
      if (state.pinned) follow();
      else jump?.classList.add('shown');
    }).observe(content);
    new ResizeObserver(() => follow()).observe(scroller);
    jump?.addEventListener('click', () => state.pin());

    // Reaching the top loads earlier messages; the observer re-arms when the sentinel is re-rendered.
    let loading = false;
    const older = new IntersectionObserver(async entries => {
      if (loading || !entries.some(en => en.isIntersecting)) return;
      loading = true;
      try { await view.invokeMethodAsync('LoadOlder'); } finally { loading = false; }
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

  function revealTab(id) {
    document.querySelector(`.tab[data-tab="${id}"]`)?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const pane = document.querySelector(`.tabpane[data-tab="${id}"]`);
    // A hidden pane may have grown while away; a pinned reader comes back to the latest.
    const scroller = pane?.querySelector('.transcript');
    if (scroller?._mercury?.pinned) scroller.scrollTop = scroller.scrollHeight;
    // The shown pane's composer takes focus, so typing goes to the chat just switched to.
    const input = pane?.querySelector('.composer-input');
    if (input && !document.activeElement?.closest?.('.chats-panel')) input.focus({ preventScroll: true });
  }

  return { init, revealTab, attachTranscript, openModelPicker, fitPopup };
})();
