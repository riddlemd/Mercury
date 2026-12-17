# Riftway gaps

Features Mercury needs that Riftway lacks. Each is fixed in Riftway (measured against the Electron feature set),
not worked around here.

| Gap | Needed for | Riftway status |
| --- | --- | --- |
| Riftway.Blazor 0.1.0-preview.3 depends on `Microsoft.AspNetCore.Components.WebView` 10.0.0, which brings `Microsoft.Extensions.Validation` 10.0.0 (GHSA-rqwp-67g9-2w53, NU1903 fails a warnings-as-errors restore). Mercury pins 10.0.16 transitively. | Restore | [riddlemd/Riftway#62](https://github.com/riddlemd/Riftway/issues/62) |
