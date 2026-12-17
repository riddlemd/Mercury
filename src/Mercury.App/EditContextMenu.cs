using Riftway;

namespace Mercury.App;

/// <summary>
/// The page's own right-click menu where Mercury doesn't draw one (a chat row, a tab, the footer each do, and stop
/// this one): spelling fixes, then a link's or image's actions, then the edit verbs, as the reference client's
/// context menu. Riftway, like Electron, shows nothing unless the app builds the menu.
/// </summary>
internal static class EditContextMenu
{
    public static void Install(BrowserWindow window) =>
        window.WebContents.ContextMenu += (_, p) => Show(window, p);

    private static void Show(BrowserWindow window, ContextMenuParams p)
    {
        if (Build(window.WebContents, p) is { Items.Count: > 0 } menu) menu.Popup(new PopupOptions { Window = window });
    }

    /// <summary>The menu for what was right-clicked; null when there is nothing to offer.</summary>
    internal static Menu? Build(WebContents page, ContextMenuParams p)
    {
        var sections = new List<List<MenuItem>>();
        MenuItem Item(string label, Action run, bool enabled = true) =>
            new() { Label = label, Enabled = enabled, Click = (_, _, _) => run() };

        // A misspelled word: its suggestions, each replacing it, and a way to teach the dictionary the word.
        if (p.IsEditable && !string.IsNullOrEmpty(p.MisspelledWord))
        {
            var spelling = p.DictionarySuggestions.Take(5).Select(s => Item(s, () => page.ReplaceMisspelling(s))).ToList();
            if (spelling.Count == 0) spelling.Add(Item("No suggestions", () => { }, enabled: false));
            var word = p.MisspelledWord;
            spelling.Add(Item("Add to dictionary", () => page.Session.AddWordToSpellCheckerDictionary(word)));
            sections.Add(spelling);
        }

        if (!string.IsNullOrEmpty(p.LinkUrl) && Uri.TryCreate(p.LinkUrl, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" or "mailto")
        {
            var url = p.LinkUrl;
            sections.Add([
                Item("Open in external browser", () => _ = Shell.OpenExternalAsync(url)),
                Item("Copy URL", () => _ = Clipboard.WriteTextAsync(url)),
            ]);
        }

        if (p.MediaType == ContextMenuMediaType.Image && p.HasImageContents)
        {
            var (x, y, src) = (p.X, p.Y, p.SrcUrl);
            var image = new List<MenuItem> { Item("Copy image", () => page.CopyImageAt(x, y)) };
            // An inline image's data URL is no address worth copying.
            if (!string.IsNullOrEmpty(src) && !src.StartsWith("data:", StringComparison.Ordinal))
                image.Add(Item("Copy image address", () => _ = Clipboard.WriteTextAsync(src)));
            sections.Add(image);
        }

        var edit = new List<MenuItem>();
        var flags = p.EditFlags;
        if (p.IsEditable) edit.Add(Item("Cut", page.Cut, flags.CanCut));
        if (p.IsEditable || p.SelectionText.Length > 0) edit.Add(Item("Copy", page.Copy, flags.CanCopy));
        if (p.IsEditable) edit.Add(Item("Paste", page.Paste, flags.CanPaste));
        if (p.IsEditable || p.SelectionText.Length > 0) edit.Add(Item("Select all", page.SelectAll, flags.CanSelectAll));
        if (edit.Count > 0) sections.Add(edit);

        if (sections.Count == 0) return null;
        var menu = new Menu();
        foreach (var section in sections)
        {
            if (menu.Items.Count > 0) menu.Append(new MenuItem { Type = MenuItemType.Separator });
            foreach (var item in section) menu.Append(item);
        }
        return menu;
    }
}
