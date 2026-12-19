// The command palette's page half (CommandPalette.razor, state in Mercury.Core CommandPaletteState). Keys are caught here,
// before the box or any other handler sees them, so arrows, Home/End, Enter and Escape work with the input focused and
// .NET hears only the result. Kept apart from mercury.js: it touches nothing of the transcript or the composer.
window.mercuryPalette = (() => {
  let app = null;
  let lastOutside = null;   // what had focus before the palette opened, for Escape to give it back
  let lastHover = null;

  const KEYS = { ArrowDown: 'down', ArrowUp: 'up', PageDown: 'pagedown', PageUp: 'pageup', Home: 'home', End: 'end', Enter: 'enter', Escape: 'escape' };

  const isOpen = () => !!document.querySelector('.palette');

  function attach(dotnet) {
    app = dotnet;
    document.addEventListener('focusin', e => { if (!e.target.closest?.('.palette')) lastOutside = e.target; }, true);
    document.addEventListener('keydown', onKey, true);
    document.addEventListener('pointermove', onPointer, true);
  }

  function onKey(e) {
    if (!isOpen() || e.isComposing) return;
    let key = null;
    if (!e.altKey && !e.shiftKey && !(e.metaKey && e.key !== 'Enter')) {
      if (e.ctrlKey && !e.metaKey) key = { n: 'down', p: 'up' }[e.key.toLowerCase()] ?? null;
      else if (!e.ctrlKey) key = KEYS[e.key] ?? null;
    }
    if (e.key === 'Tab') { e.preventDefault(); e.stopImmediatePropagation(); return; }   // focus stays in the box
    if (!key) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    app?.invokeMethodAsync('Key', key, e.metaKey || e.ctrlKey);
  }

  // Hovering a row highlights it; only a move onto a different row is reported, so a still pointer under a list that
  // re-renders while typing never steals the highlight.
  function onPointer(e) {
    const row = isOpen() ? e.target.closest?.('.palette-row') : null;
    const id = row?.dataset.id ?? null;
    if (!id || id === lastHover) return;
    lastHover = id;
    if (!row.classList.contains('active')) app?.invokeMethodAsync('Hover', id);
  }

  function opened() {
    lastHover = null;
    const input = document.getElementById('palette-input');
    input?.focus({ preventScroll: true });
  }

  // Closed: Escape (or a click outside) gives focus back to where it was; opening a chat hands it to that chat's composer.
  function closed(toComposer) {
    lastHover = null;
    requestAnimationFrame(() => requestAnimationFrame(() => {
      if (toComposer) { window.mercury?.focusComposer(); return; }
      if (lastOutside?.isConnected) lastOutside.focus({ preventScroll: true });
      else window.mercury?.focusComposer();
    }));
  }

  function reveal() { document.querySelector('.palette-row.active')?.scrollIntoView({ block: 'nearest' }); }

  // Same entry as ⌘K, for a probe or a capture script.
  function toggle() { return app?.invokeMethodAsync('Toggle'); }

  return { attach, opened, closed, reveal, toggle };
})();
