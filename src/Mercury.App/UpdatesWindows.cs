using Mercury.Core.Updates;

namespace Mercury.App;

/// <summary>Makes the <see cref="UpdatesWindow"/> over the app's machines: every plugin (the self-check's extra fakes too) and every Hermes.</summary>
internal static class UpdatesWindows
{
    internal static UpdatesWindow For(MercuryPluginService plugins, Mercury.Core.Gateway.GatewayPool pool) =>
        new(sticky => UpdatesModel.Build(plugins.All, pool.Updates.All, plugins.UpdateAll, Mercury.Core.Gateway.GatewayPool.LocalId, sticky));
}
