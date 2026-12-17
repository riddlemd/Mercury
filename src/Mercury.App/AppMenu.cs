using Mercury.Core.Chat;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The menu bar. Tab shortcuts live here, not in page key handlers, so they work wherever focus is
/// (composer included). There is deliberately no Reload: it would drop every open tab's state.
/// </summary>
internal static class AppMenu
{
    public static void Install(TabStore tabs, ShellLayoutStore layout, ChatHub hub, ChatWindows windows)
    {
        MenuItem Item(string label, string accelerator, Action action) =>
            new() { Label = label, Accelerator = accelerator, Click = (_, _, _) => action() };

        var chat = new Menu
        {
            Item("Stop Response", "CmdOrCtrl+.", () => { if (tabs.ActiveId is { } id && hub.Get(id) is { TurnLive: true } s) _ = s.InterruptAsync(); }),
        };

        var view = new Menu
        {
            Item("Toggle Chats Panel", "CmdOrCtrl+B", () => layout.Update(l => l with { ChatsCollapsed = !l.ChatsCollapsed })),
            new MenuItem { Type = MenuItemType.Separator },
            Item("Next Tab", "Ctrl+Tab", () => tabs.ActivateRelative(1)),
            Item("Previous Tab", "Ctrl+Shift+Tab", () => tabs.ActivateRelative(-1)),
            Item("Next Tab", "CmdOrCtrl+Shift+]", () => tabs.ActivateRelative(1)),
            Item("Previous Tab", "CmdOrCtrl+Shift+[", () => tabs.ActivateRelative(-1)),
            new MenuItem { Type = MenuItemType.Separator },
        };
        for (var n = 1; n <= 9; n++)
        {
            var number = n;
            view.Append(Item(n == 9 ? "Last Tab" : $"Tab {n}", $"CmdOrCtrl+{n}", () => tabs.ActivateNumber(number)));
        }
        view.Append(new MenuItem { Type = MenuItemType.Separator });
        view.Append(new MenuItem { Role = MenuItemRole.ToggleDevTools });
        view.Append(new MenuItem { Role = MenuItemRole.ToggleFullScreen });

        Menu.SetApplicationMenu(new Menu
        {
            new MenuItem { Role = MenuItemRole.AppMenu },
            new MenuItem
            {
                Label = "File",
                Submenu = new Menu
                {
                    Item("New Chat", "CmdOrCtrl+T", () => tabs.NewChat("default")),
                    Item("Reopen Closed Tab", "CmdOrCtrl+Shift+T", () => tabs.ReopenClosed()),
                    new MenuItem { Type = MenuItemType.Separator },
                    // In a chat's own window ⌘W closes that window; the main window's tabs are not its to close.
                    Item("Close Tab", "CmdOrCtrl+W", () => { if (!windows.CloseFocused() && tabs.ActiveId is { } id) tabs.Close(id); }),
                    new MenuItem { Role = MenuItemRole.Close, Accelerator = "CmdOrCtrl+Shift+W" },
                },
            },
            new MenuItem { Role = MenuItemRole.EditMenu },
            new MenuItem { Label = "View", Submenu = view },
            new MenuItem { Label = "Chat", Submenu = chat },
            new MenuItem { Role = MenuItemRole.WindowMenu },
        });
    }
}
