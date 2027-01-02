using Mercury.App;
using Mercury.Core;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Preview;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Mercury.Core.Updates;
using Microsoft.Extensions.DependencyInjection;
using Riftway;
using Riftway.Blazor;

ParentConsole.TryAttach();
var options = LaunchOptions.Parse(args);
var app = RiftwayApp.Create();
// A check or headless run gets a browser profile of its own, so it runs beside the user's open Mercury
// (Chromium allows one process per profile directory) and leaves that profile's storage alone.
if (options.Ephemeral)
    app.SetPath("userData", Path.Combine(Path.GetTempPath(), $"mercury-ephemeral-{Environment.ProcessId}"));

var tabs = new TabStore();
// A throwaway data folder starts with this machine's cached gateway endpoint (a read-only copy), so a headless run
// connects as fast as the app does instead of paying `gateway ensure` and binding chats seconds late.
if (options is { AutoDataDir: true, DataDir: { } autoDir }) AppPaths.SeedEndpointCache(autoDir);
// A self-check or headless run starts from no saved state and leaves the user's untouched.
var tabsPath = options.DataDir is not null ? AppPaths.TabsPath(options.DataDir) : TabPersistence.DefaultPath;
var persistence = options.Ephemeral && options.DataDir is null ? null : new TabPersistence(tabs, tabsPath);
persistence?.Attach();
var layoutPath = options.DataDir is not null ? AppPaths.LayoutPath(options.DataDir) : ShellLayoutStore.DefaultPath;
var layout = new ShellLayoutStore(options.Ephemeral && options.DataDir is null ? null : layoutPath);
// One line per chat create / open / bind / submit / refusal (ids and source only), so a misdirected send can be traced.
if (!options.Ephemeral)
{
    ChatTrace.Sink = ChatTrace.FileSink(Path.Combine(Path.GetDirectoryName(layoutPath)!, "chat-trace.log"));
    // One line per step of a Hermes update (start answer, phases, waits, escalate, cancel, give-up, receipt): machine id and counts only.
    UpdateLog.Sink = UpdateLog.FileSink(Path.Combine(Path.GetDirectoryName(layoutPath)!, "update.log"));
    // One line per step of a peer link, unlink or test (machine, step, outcome): never a key.
    Mercury.Core.Peers.PeerLog.Sink = Mercury.Core.Peers.PeerLog.FileSink(Path.Combine(Path.GetDirectoryName(layoutPath)!, "peer-links.log"));
}
foreach (var session in options.Open) tabs.OpenSession(session, session.SessionId);

var services = new ServiceCollection();
services.AddRiftwayBlazor();
services.AddSingleton(new Mercury.Core.Shell.WindowStateStore(options.SavesWindowState ? Mercury.Core.Shell.WindowStateStore.FileIn(Path.GetDirectoryName(layoutPath)!) : null));
services.AddSingleton<MainWindow>();
services.AddSingleton(new WindowRole(Detached: false));
services.AddSingleton(new CaptureRun(options.Capture is not null));
services.AddSingleton(tabs);
services.AddSingleton(layout);
// The preview pane's width and fold are the window's layout choices; its tabs live for the session.
var previewPane = new PreviewPaneState(layout.Layout.PreviewWidth, layout.Layout.PreviewCollapsed);
previewPane.Changed += () => layout.Update(l => l with { PreviewWidth = previewPane.Width, PreviewCollapsed = previewPane.Collapsed });
services.AddSingleton(previewPane);
services.AddSingleton(sp => new PreviewLoader(sp.GetRequiredService<GatewayPool>()));
services.AddSingleton(sp => new RemoteFiles(sp.GetRequiredService<GatewayPool>()));
services.AddSingleton(sp => new PreviewHost(previewPane, tabs, sp.GetRequiredService<ChatHub>(), sp.GetRequiredService<GatewayPool>()));
services.AddSingleton(new GatewayService(options.Target, new GatewayConnector(new EndpointCache(options.DataDir is not null ? AppPaths.EndpointCachePath(options.DataDir) : EndpointCache.DefaultPath))));
services.AddSingleton(sp => new ChatsService(sp.GetRequiredService<GatewayService>(), tabs));
services.AddSingleton(sp => new ChatHub(sp.GetRequiredService<GatewayService>(), tabs, hiddenSessions: options.SelfCheck));
// The remotes Hermes desktop's Settings → Gateways registered; a self-check or capture run stays on this device.
services.AddSingleton(sp => new GatewayPool(sp.GetRequiredService<GatewayService>(), sp.GetRequiredService<ChatsService>(),
    sp.GetRequiredService<ChatHub>(), tabs, options.Ephemeral && !options.Remotes ? [] : HermesConnections.Load(HermesConnections.DefaultPath))
{
    LocalMachineName = GroupsService.LocalNames.Count > 0 ? Mercury.Core.Groups.GroupMembership.ShortHost(GroupsService.LocalNames[0]) : null,
});
// Plan limits (the footer's Anthropic meters) per machine, read from that machine's model catalog.
services.AddSingleton(sp => new UsageMonitor(gw => sp.GetRequiredService<ChatHub>() is var h && h.IsConnected(gw) ? h.GatewayFor(gw)?.Channel : null));
services.AddSingleton(new Mercury.Core.Agents.AgentsPageState());
services.AddSingleton(sp => new LibraryService(sp.GetRequiredService<GatewayPool>()));
services.AddSingleton(new Mercury.Core.Settings.SettingsPageState());
// The command palette (⌘K): full-text search over every machine's chats, and the window actions it can run.
services.AddSingleton(sp => new Mercury.Core.CommandCenter.ContentSearch(
    () => [.. sp.GetRequiredService<GatewayPool>().Hosts.Select(h => (Mercury.Core.CommandCenter.ISearchMachine)new Mercury.Core.CommandCenter.GatewaySearchMachine(h))]));
services.AddSingleton(sp => new AppPaletteHost(tabs, layout, sp.GetRequiredService<ChatHub>(), sp.GetRequiredService<ChatWindows>(),
    sp.GetRequiredService<GatewayPool>(), sp.GetRequiredService<Mercury.Core.Agents.AgentsPageState>(), previewPane));
services.AddSingleton(sp => new Mercury.Core.CommandCenter.CommandPaletteState(
    () => Mercury.Core.CommandCenter.PaletteSnapshot.Capture(sp.GetRequiredService<GatewayPool>(), tabs, sp.GetRequiredService<ChatHub>(),
        !layout.Layout.ChatsCollapsed && layout.Layout.Section == ShellSection.Chats, !previewPane.Collapsed),
    sp.GetRequiredService<Mercury.Core.CommandCenter.ContentSearch>(), sp.GetRequiredService<AppPaletteHost>()));
services.AddSingleton(sp => new ChatWindows(sp, tabs, sp.GetRequiredService<ChatHub>(), options.Headless));
// Collaboration groups (docs/collab-groups.md): kept in the group store on the Hermes machines (no folder setting).
services.AddSingleton(sp => new GroupsService(sp.GetRequiredService<GatewayPool>(), layout, tabs, sp.GetRequiredService<ChatHub>(), sp.GetRequiredService<ChatWindows>()));
// The person's own board tokens (this computer only, never in the synced group) and the Board tab built on them.
services.AddSingleton(new Mercury.Core.Groups.Board.BoardTokenStore(options.Ephemeral && options.DataDir is null ? null : Mercury.Core.Groups.Board.BoardTokenStore.FileIn(Path.GetDirectoryName(layoutPath)!)));
// What agents ask Mercury for through the plugin's collab_groups tool (docs/mercury-plugin.md): shown as a confirm card. A self-check or
// headless run reads no real machine's requests.
if (options.Ephemeral) CollabRequestService.Off = true;
services.AddSingleton(sp => new AgentFolderService(sp.GetRequiredService<GatewayPool>(), sp.GetRequiredService<Mercury.Core.Agents.AgentsPageState>(), sp.GetRequiredService<TabStore>(),
    options.Ephemeral && options.DataDir is null ? null : AppPaths.AgentFoldersCachePath(options.DataDir),
    options.Ephemeral && options.DataDir is null ? null : AppPaths.ChatFoldersCachePath(options.DataDir)));
services.AddSingleton(sp => new CollabRequestService(sp.GetRequiredService<GroupsService>(), sp.GetRequiredService<GatewayPool>(), sp.GetRequiredService<MercuryPluginService>()));
services.AddSingleton(sp => new BoardTabService(sp.GetRequiredService<GroupsService>(), sp.GetRequiredService<Mercury.Core.Groups.Board.BoardTokenStore>()));
// A self-check's group store sees no real machine (it never reads, let alone writes, a real store); its steps use in-memory machines.
if (options.SelfCheck) GroupStoreService.CheckMachines = () => [];
// Nor does a self-check's board watch (docs/board-watch-protocol.md): no real machine is read or written; its steps use memory machines.
if (options.SelfCheck) GroupsService.CheckBoardClients = _ => null;
if (options.SelfCheck) GroupsService.AutoUpgradeBoards = false;
// Nor does it ask a real gateway for agents' instructions or keep rules files on any machine (docs/mercury-plugin.md); its steps use fakes.
if (options.SelfCheck) GroupsService.RulesFilesOff = true;
// Nor does a self-check write a real agent's appearance (colour, letter): those writes stay in memory (SelfCheckAppearance).
if (options.SelfCheck) Mercury.Core.Sessions.ChatsService.CheckRoster = SelfCheckAppearance.Wrap;
// Peer links between a group's machines (docs/peer-links-protocol.md): read when a group's Connections section shows.
services.AddSingleton(sp => new GroupConnectionsService(sp.GetRequiredService<GatewayPool>(), layout, sp.GetRequiredService<GatewayHealthService>()));
// The Mercury Hermes plugin, required on each machine (docs/mercury-plugin.md). A self-check reads no real machine's plugin: every machine
// is a plugin-ready fake, so its other steps run as before; its plugin step swaps in a fake that lacks it.
if (options.SelfCheck) MercuryPluginService.CheckMachine = host => new SelfCheckPlugin.ReadyMachine(host);
services.AddSingleton(sp => new MercuryPluginService(sp.GetRequiredService<GatewayPool>(),
    new Mercury.Core.Plugin.PluginReadyMemory(options.Ephemeral && options.DataDir is null ? null : Mercury.Core.Plugin.PluginReadyMemory.FileIn(Path.GetDirectoryName(layoutPath)!)), layout,
    new Mercury.Core.Plugin.UpdateRunStore(options.Ephemeral && options.DataDir is null ? null : Mercury.Core.Plugin.UpdateRunStore.FileIn(Path.GetDirectoryName(layoutPath)!))));
// The Updates window (plugin and Hermes updates of every machine), shared by the chats panel's row and marks and the window itself.
services.AddSingleton(sp => UpdatesWindows.For(sp.GetRequiredService<MercuryPluginService>(), sp.GetRequiredService<GatewayPool>()));
// Every agent gets a Bot Chat when its machine connects (docs/bot-chat-protocol.md). A self-check or headless run reaches the user's
// real machines, so it creates none.
if (options.Ephemeral) BotChatDefaultsService.Off = true;
services.AddSingleton(sp => new BotChatDefaultsService(sp.GetRequiredService<GatewayPool>(), sp.GetRequiredService<MercuryPluginService>()));
// What is wrong with each agent (a delivered message that failed to run, a provider with no sign-in), read-only. A self-check's
// steps measure the cards as they are, so it reads none.
if (options.SelfCheck) AgentProblemsService.Off = true;
services.AddSingleton(sp => new AgentProblemsService(sp.GetRequiredService<GatewayPool>(), layout));
// What is wrong with each machine's gateway (a stand-in, a failed platform, no service, a stopped scheduler), for the mark on its header;
// GETs only. A self-check reads none.
if (options.SelfCheck) GatewayHealthService.Off = true;
services.AddSingleton(sp => new GatewayHealthService(sp.GetRequiredService<GatewayPool>(), layout, sp.GetRequiredService<MercuryPluginService>()));
// Scheduled-run results the agents' Hermes files into its Inbox (docs/schedule-results.md): listed for the Scheduled jobs page
// and noticed when a new one arrives. Reads only. A self-check's steps measure the pages as they are, so it reads none.
if (options.SelfCheck) ScheduleResultsService.Off = true;
services.AddSingleton(sp => new ScheduleResultsService(sp.GetRequiredService<GatewayPool>()));
// A chat that needs the person while its window is in the background: an OS notification and a flash (docs/notifications.md).
// Headless, self-check and capture runs never post a real notification or bounce the Dock.
var quietAttention = options.Headless || options.SelfCheck || options.Capture is not null;
services.AddSingleton(sp => new AttentionService(sp.GetRequiredService<ChatHub>(), tabs, sp.GetRequiredService<ChatWindows>(), sp.GetRequiredService<GatewayPool>(), layout,
    quietAttention ? new SilentNotifier() : new RiftwayNotifier(), quietAttention, sp.GetRequiredService<ScheduleResultsService>()));
var provider = services.BuildServiceProvider();
var gateway = provider.GetRequiredService<GatewayService>();
var chats = provider.GetRequiredService<ChatsService>();
var hub = provider.GetRequiredService<ChatHub>();
var pool = provider.GetRequiredService<GatewayPool>();
var plugins = provider.GetRequiredService<MercuryPluginService>();
// A gated machine's chats get no session (no chat traffic) until its gate opens.
hub.Blocked = plugins.Blocks;
// A plugin update's gateway restart also waits for the chats Mercury has open on that machine.
plugins.WorkingOn = hub.WorkingOn;
plugins.GateOpened += hub.Reopen;
provider.GetRequiredService<GroupsService>().WatchGate(plugins);
provider.GetRequiredService<AgentFolderService>();
provider.GetRequiredService<CollabRequestService>();
provider.GetRequiredService<BotChatDefaultsService>();
provider.GetRequiredService<AgentProblemsService>();
var attention = provider.GetRequiredService<AttentionService>();
attention.Leave = provider.GetRequiredService<Mercury.Core.Agents.AgentsPageState>().TryLeave;
provider.GetRequiredService<GatewayHealthService>().MemberMachines = provider.GetRequiredService<GroupsService>().MemberMachinesOn;
// A sender's reach names its machine by the peer name its group members use, which may differ from the machine's label.
pool.MachineAliases = provider.GetRequiredService<GroupsService>().MachineAliases;

app.Ready += (_, _) =>
{
    // The bundle carries no icon yet (Riftway writes no CFBundleIconFile; docs/riftway-gaps.md), so the Dock gets
    // it at launch; Finder and the app switcher show the generic icon until Riftway adds one.
    if (!options.Headless && File.Exists(AppIcon.Png)) app.Dock.SetIcon(AppIcon.Png);
    AppMenu.Install(tabs, layout, hub, provider.GetRequiredService<ChatWindows>(), provider.GetRequiredService<Mercury.Core.Agents.AgentsPageState>(), provider.GetRequiredService<Mercury.Core.CommandCenter.CommandPaletteState>(), previewPane);
    var window = provider.GetRequiredService<MainWindow>().Open(options.Headless);
    if (options.SavesWindowState) WindowStateSaver.Attach(window, app, provider.GetRequiredService<Mercury.Core.Shell.WindowStateStore>());
    if (options.WindowProbe is { } probe) _ = Task.Run(() => WindowProbe.RunAsync(window, app, probe));
    attention.AttachMain(window);
    gateway.KeepConnected();
    pool.Start();
    if (options.Capture is { } capturePath && !options.SelfCheck)
    {
        window.WebContents.ConsoleMessage += (_, e) => { if (e.Level >= ConsoleMessageLevel.Warning) Console.WriteLine($"console {e.Level}: {e.Message} ({e.SourceId}:{e.LineNumber})"); };
        _ = Task.Run(async () =>
        {
            // The app quits however the capture ends; a throw otherwise leaves the headless window running forever.
            try
            {
                Environment.ExitCode = await Capture.RunAsync(window, capturePath, options.CaptureScript, provider).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Console.WriteLine($"capture failed: {e}");
                Environment.ExitCode = 1;
            }
            finally
            {
                app.Quit();
            }
        });
        return;
    }
    if (!options.SelfCheck) return;
    window.WebContents.ConsoleMessage += (_, e) => Console.WriteLine($"console {e.Level}: {e.Message} ({e.SourceId}:{e.LineNumber})");
    window.WebContents.PreloadError += (_, e) => Console.WriteLine($"preload error {e.PreloadPath}: {e.Message}");
    _ = Task.Run(async () =>
    {
        try
        {
            // After the main run: it moves and resizes the window, which the steps above must not see.
            Environment.ExitCode = await SelfCheck.RunAsync(window, gateway, tabs, layout, hub, options.ExpectGateway, options.LiveTurn, options.LiveApproval, provider.GetRequiredService<ChatWindows>(), pool, previewPane, provider.GetRequiredService<GroupsService>(), provider.GetRequiredService<MercuryPluginService>(), provider.GetRequiredService<BoardTabService>(), provider.GetRequiredService<CollabRequestService>(), provider.GetRequiredService<GatewayHealthService>(), provider.GetRequiredService<AgentFolderService>(), attention).ConfigureAwait(false);
            if (!await SelfCheckWindow.RunAsync(window, options.DataDir).ConfigureAwait(false) && Environment.ExitCode == 0) Environment.ExitCode = 1;
        }
        finally
        {
            // The run's hidden test chats are deleted, pass or fail; they are never the user's (only this hub made them).
            await DeleteTestChatsAsync(hub, chats).ConfigureAwait(false);
        }
        app.Quit();
    });
};

static async Task DeleteTestChatsAsync(ChatHub hub, ChatsService chats)
{
    var made = hub.HiddenCreated;
    var deleted = 0;
    foreach (var chat in made)
    {
        try
        {
            await chats.Actions!.DeleteAsync(chat.Profile, chat.SessionId).ConfigureAwait(false);
            deleted++;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or NullReferenceException)
        {
            Console.WriteLine($"CLEANUP could not delete test chat {chat.SessionId}: {e.Message}");
        }
    }
    Console.WriteLine($"CLEANUP deleted {deleted} of {made.Count} hidden test chats");
}

var exit = app.Run();
persistence?.Flush();
hub.Dispose();
await pool.DisposeAsync();
await chats.DisposeAsync();
await gateway.DisposeAsync();
if (options.Ephemeral)
{
    try { Directory.Delete(app.GetPath("userData"), recursive: true); }
    catch (IOException) { } // Chromium may still hold a file for a moment; the temp dir is cleaned eventually.
}
return exit != 0 ? exit : Environment.ExitCode;
