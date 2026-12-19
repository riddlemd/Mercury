# Riftway gaps

Features Mercury needs that Riftway lacks. Each is fixed in Riftway (measured against the Electron feature set),
not worked around here.

| Gap | Needed for | Riftway status |
| --- | --- | --- |
| Riftway.Blazor 0.1.0-preview.3 depends on `Microsoft.AspNetCore.Components.WebView` 10.0.0, which brings `Microsoft.Extensions.Validation` 10.0.0 (GHSA-rqwp-67g9-2w53, NU1903 fails a warnings-as-errors restore). Mercury pins 10.0.16 transitively. | Restore | [riddlemd/Riftway#62](https://github.com/riddlemd/Riftway/issues/62) |
| No `webUtils.getPathForFile` (Electron renderer): a file dropped on the page arrives as a `File` with no path. | Attachments: a dropped document on this Mac is sent as bytes (`file.attach` with `data_url`, 256 MB cap) instead of by path, so it is copied rather than referenced in place. The picker gives paths and is unaffected. | Planned for M6 (`docs/ELECTRON-PARITY.md`); [riddlemd/Riftway#63](https://github.com/riddlemd/Riftway/issues/63) |
| No system sleep/wake (power) event. | Reconnecting at once on wake: Mercury infers a sleep from a wall-clock gap in a 2 s tick on each gateway channel (so the dead socket is replaced within seconds) and from the OS network-change event. | Not filed |
| The macOS bundle gets no icon: the generated `Info.plist` has no `CFBundleIconFile` and there is no property to supply an `.icns` (Electron Packager/Builder's `icon`). | The app icon in Finder, Launchpad and the app switcher. Mercury sets the Dock icon at launch (`app.Dock.SetIcon`) and ships `Assets/Mercury.icns` ready for when the bundle can take it. | Not filed |
