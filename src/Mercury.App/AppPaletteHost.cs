using Mercury.Core.Agents;
using Mercury.Core.Chat;
using Mercury.Core.CommandCenter;
using Mercury.Core.Gateway;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>
/// What the command palette does in the window. Every row reuses a path that already exists: a chat opens exactly as a
/// click on its panel row does (<see cref="ChatOpening"/>), an agent as the chats panel's agent menu does, and the other
/// actions as the menu bar, the icon rail and the chats panel do.
/// </summary>
internal sealed class AppPaletteHost(TabStore tabs, ShellLayoutStore layout, ChatHub hub, ChatWindows windows, GatewayPool pool, AgentsPageState agents, Mercury.Core.Preview.PreviewPaneState preview) : IPaletteHost
{
    /// <summary>Back to the chats when the Agents or Settings page covers them, so what the palette opened is seen.</summary>
    private void ShowChats()
    {
        if (layout.Layout.Section is ShellSection.Agents or ShellSection.Settings or ShellSection.Schedules or ShellSection.Library)
            agents.TryLeave(() => layout.Update(l => l with { Section = ShellSection.Chats, ChatsCollapsed = false }));
    }

    public void OpenChat(SessionRef chat, string title, bool newWindow)
    {
        if (newWindow) windows.Open(chat, title);
        else
        {
            ChatOpening.Open(tabs, windows.TryFocus, chat, title);
            ShowChats();
        }
    }

    public void NewChat(string gateway, string? agent)
    {
        var profile = agent ?? pool.Find(gateway)?.Chats?.Catalog?.Profiles.FirstOrDefault(p => p.Profile.IsDefault)?.Profile.Name ?? "default";
        tabs.NewChat(profile, gateway: gateway);
        ShowChats();
    }

    public void OpenAgentPage(string gateway, string agent, string? area = null, string? panel = null)
    {
        if (agents.OpenAgent(gateway, agent, area, panel))
            layout.Update(l => l with { Section = ShellSection.Agents });
    }

    public void Run(PaletteAction action, PaletteItem item)
    {
        switch (action)
        {
            case PaletteAction.OpenAgents:
                layout.Update(l => l with { Section = ShellSection.Agents });
                break;
            case PaletteAction.OpenSettings:
                agents.TryLeave(() => layout.Update(l => l with { Section = ShellSection.Settings }));
                break;
            case PaletteAction.ToggleChatsPanel:
                // The icon rail's Chats button: toggles the panel, or brings the chats back from a page over them.
                if (layout.Layout.Section is ShellSection.Agents or ShellSection.Settings or ShellSection.Schedules or ShellSection.Library) ShowChats();
                else layout.Update(l => l with { ChatsCollapsed = !l.ChatsCollapsed });
                break;
            case PaletteAction.TogglePreviewPane:
                // The tab bar's preview button; the pane sits beside the chat, so the chats come back from a page over them.
                ShowChats();
                preview.Toggle();
                break;
            case PaletteAction.ReopenClosedTab:
                tabs.ReopenClosed();
                ShowChats();
                break;
            case PaletteAction.StopResponse:
                if (tabs.ActiveId is { } id && hub.Get(id) is { TurnLive: true } session) _ = session.InterruptAsync();
                break;
            case PaletteAction.ReconnectMachine:
                pool.Find(item.Gateway)?.Service?.Nudge();
                break;
        }
    }
}
