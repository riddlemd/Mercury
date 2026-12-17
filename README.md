# Mercury

A desktop client for [Hermes Agent](https://github.com/NousResearch/hermes-agent), written in C# with Blazor
Hybrid on [Riftway](https://github.com/riddlemd/Riftway).

Early work in progress; see [docs/PLAN.md](docs/PLAN.md).

## Build and run

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```sh
dotnet build src/Mercury.App
dotnet run --project src/Mercury.App --no-build
```

`--self-check` opens the window, checks it, prints `PASS`/`FAIL` lines and exits with the result.
