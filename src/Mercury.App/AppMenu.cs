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
    public static void Install(TabStore tabs, ShellLayoutStore layout, ChatHub hub, ChatWindows windows, Mercury.Core.Agents.AgentsPageState agents, Mercury.Core.CommandCenter.CommandPaletteState palette, Mercury.Core.Preview.PreviewPaneState preview)
    {
        MenuItem Item(string label, string accelerator, Action action) =>
            new() { Label = label, Accelerator = accelerator, Click = (_, _, _) => action() };

        var chat = new Menu
        {
            Item("Stop Response", "CmdOrCtrl+.", () => { if (tabs.ActiveId is { } id && hub.Get(id) is { TurnLive: true } s) _ = s.InterruptAsync(); }),
        };

        var view = new Menu
        {
            // The command palette: jump to any chat, agent or action, or search every chat's contents.
            Item("Command Center…", "CmdOrCtrl+K", palette.Toggle),
            new MenuItem { Type = MenuItemType.Separator },
            Item("Toggle Chats Panel", "CmdOrCtrl+B", () => layout.Update(l => l with { ChatsCollapsed = !l.ChatsCollapsed })),
            // A page, image, PDF or address beside the chat; a chat's own window toggles its own pane.
            Item("Toggle Preview Pane", "CmdOrCtrl+Alt+P", () => { if (!windows.TogglePreviewFocused()) preview.Toggle(); }),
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
            // The app menu spelled out (the reference client's order) so it can hold Settings… ⌘, like every Mac app.
            new MenuItem
            {
                Label = Mercury.Core.AppInfo.Name,
                Submenu = new Menu
                {
                    new MenuItem { Role = MenuItemRole.About },
                    new MenuItem { Type = MenuItemType.Separator },
                    Item("Settings…", "CmdOrCtrl+,", () => agents.TryLeave(() => layout.Update(l => l with { Section = ShellSection.Settings }))),
                    new MenuItem { Type = MenuItemType.Separator },
                    new MenuItem { Role = MenuItemRole.Services },
                    new MenuItem { Type = MenuItemType.Separator },
                    new MenuItem { Role = MenuItemRole.Hide },
                    new MenuItem { Role = MenuItemRole.HideOthers },
                    new MenuItem { Role = MenuItemRole.Unhide },
                    new MenuItem { Type = MenuItemType.Separator },
                    new MenuItem { Role = MenuItemRole.Quit },
                },
            },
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
