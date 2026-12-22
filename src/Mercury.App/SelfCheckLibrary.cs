namespace Mercury.App;

/// <summary>The Library page's self-check step. Read only: it lists and searches what the connected machines' recent chats hold.</summary>
internal static class SelfCheckLibrary
{
    /// <summary>Opens the Library, waits for the reading to finish (30 s at most), reads the tab counts, searches, and leaves by the Chats button.</summary>
    internal const string Script = """
        (async () => {
          const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
          const type = (el, v) => { el.value = v; el.dispatchEvent(new Event('input', { bubbles: true })); };
          document.querySelector('#rail-library').click();
          const head = await wait(() => document.querySelector('.library-page .agents-header h1')?.textContent === 'Library' && document.querySelectorAll('.library-page .ci-tab').length === 4, 10000);
          if (!head) return 'no header';
          // Reading is over when the page has said so for a moment (the first read starts just after it opens).
          await new Promise(z => setTimeout(z, 600));
          const t0 = performance.now();
          while (performance.now() - t0 < 30000 && document.querySelector('.library-page')?.dataset.reading === 'true') await new Promise(z => setTimeout(z, 100));
          const counts = [...document.querySelectorAll('.library-page .ci-tab')].map(t => t.querySelector('.ci-count')?.textContent.trim() ?? '');
          const numeric = counts.length === 4 && counts.every(c => /^\d+$/.test(c));
          const all = numeric ? parseInt(counts[0], 10) : -1;
          const rows = document.querySelectorAll('.library-page .lib-row').length;
          let narrowed = 'no rows';
          if (rows > 0) {
            const word = (document.querySelector('.library-page .lib-row .ci-title')?.textContent ?? '').trim();
            const box = document.querySelector('#library-search');
            type(box, word);
            await wait(() => document.querySelectorAll('.library-page .lib-row').length <= rows, 3000);
            const some = document.querySelectorAll('.library-page .lib-row').length;
            const countNow = parseInt(document.querySelector('.library-page .ci-tab .ci-count')?.textContent ?? '-1', 10);
            type(box, 'zzqx-no-such-item-zzqx');
            const none = !!await wait(() => document.querySelectorAll('.library-page .lib-row').length === 0, 3000);
            type(box, '');
            const back = !!await wait(() => document.querySelectorAll('.library-page .lib-row').length === rows, 3000);
            narrowed = [some > 0 && some <= rows && countNow > 0 && countNow <= all, none, back].join(':');
          }
          document.querySelector('#rail-chats').click();
          const left = !await wait(() => !document.querySelector('.library-page'), 3000);
          return [numeric, all, rows, narrowed, document.querySelector('.library-page') ? 'open' : 'left'].join('|');
        })()
        """;

    internal static bool Passed(string result)
    {
        var p = result.Split('|');
        return p.Length == 5 && p[0] == "true" && p[4] == "left" && (p[3] == "no rows" || p[3] == "true:true:true");
    }
}
