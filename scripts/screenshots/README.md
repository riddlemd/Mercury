# README screenshots

`screenshots.cs` rebuilds every picture in `docs/assets/screenshots/` from an invented demo world, so they can be
regenerated after a UI change without showing anyone's real machines, agents or chats.

```sh
dotnet run scripts/screenshots/screenshots.cs
```

Needs macOS, the .NET 10 SDK, `clang` (Xcode command line tools), and a source install of
[Hermes Agent](https://github.com/NousResearch/hermes-agent) (the launcher at `~/.hermes/hermes-agent/.hermes/bin/hermes`;
pass `--hermes <path>` for another one). `pngquant` is used to shrink the files when it is installed. A full run takes
about five minutes; the first one also downloads Hermes's Python dependencies into the demo world.

Options: `--only hero,group` captures some shots, `--world <dir>` picks the world folder (default
`$TMPDIR/mercury-demo-world`), `--out <dir>` writes the pictures elsewhere, `--keep` leaves the demo gateways running
(their addresses go to `<world>/gateways.json`), `--no-build` skips `dotnet build`.

## What it does

1. Makes two Hermes homes in the world folder, **Laptop** and **Studio**, with sample agents (Coder, Scribe, Researcher;
   Designer, Ops), their chats, two schedules, an agent folder, a chat folder and a collab group (Tally) whose
   members talked through their Bot Chats. Chats go in through Hermes's own store API (`hermes_state.SessionDB`),
   run on Hermes's own interpreter; nothing calls a model. The model setting points at a local port nobody listens on.
2. Starts `hermes gateway run` and `hermes serve` for each home on free loopback ports, with a throwaway session token.
3. Runs a headless Mercury (`--headless --data-dir <world>/mercury-data --gateway-url <Laptop> --remotes`) with Studio
   registered as a remote, installs Mercury's plugin on both machines with the Install buttons in Mercury's Updates window, then takes each
   shot with `--capture` and `--capture-js`.
4. Stops every process it started (and the sessions-only gateway Hermes may start on its own).

Each run starts from fresh homes, so chat times are always relative to now.

## Isolation

Every child process gets an empty environment plus `HOME`, `HERMES_HOME`, `HERMES_GATEWAY_LOCK_DIR` and the `XDG_*`
folders inside the world, so neither Hermes nor Mercury can see your own `~/.hermes`, your Mercury data folder, your
running gateways or any API key in your shell. The script refuses to run when the world folder is, contains or sits
inside your Hermes home or Mercury data folder (a `cache/scratch` folder inside a Hermes home is allowed), or when it
exists without its `.mercury-demo-world` marker. A small `DYLD_INSERT_LIBRARIES` shim, compiled into the world, makes the
demo processes report the host names "Laptop" and "Studio" instead of your computer's name.

## What is staged

- The demo machines run without peer links, which would need each gateway's API server opened. So every shot hides
  the collab group row's broken-link warning mark, and the group shot hides the composer's "Not linked — Set up
  connections" hint.
- The gateway warnings for "no service supervisor" are snoozed in the demo `layout.json`: the demo gateways run as
  plain child processes.
- The light-theme shot switches the stylesheet's `prefers-color-scheme` blocks in the page, since Mercury follows the
  OS appearance.
