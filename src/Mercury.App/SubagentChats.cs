using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>Opens a subagent's own chat: a stored session of the parent's agent on the parent's machine, in a tab of
/// its own (or the window already showing it).</summary>
public static class SubagentChats
{
    public static void Open(TabStore tabs, ChatWindows windows, ChatTab parent, string childSessionId, string goal)
    {
        var child = new SessionRef(parent.Profile, childSessionId, parent.Gateway);
        if (windows.TryFocus(child)) return;
        var title = goal.Trim();
        tabs.OpenSession(child, title.Length > 48 ? title[..48] + "…" : title);
    }
}
