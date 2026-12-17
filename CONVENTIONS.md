# Aperture Conventions

Rules enforced by the compiler and analyzers live in `Directory.Build.props` and `.editorconfig`. This file holds only non-enforceable conventions for humans and coding agents.

## Glossary (one term per concept)

- **library**: An opened root folder together with its SQLite metadata and thumbnail store.
- **root**: A top-level folder added to Aperture.
- **row**: A single media item record in the library or view.
- **annotation**: User-authored metadata on a row — tags and notes.
- **camera stamp**: A camera-generated filename prefix/counter pattern (for example `IMG_0001` or `SAM_0001`) parsed by `FileNameStamp`.
- **kept-out row**: A row excluded from the active view or library filter.

## Test windows

Every shown test window or dialog in `tests/Aperture.Core.Tests/` must go through `tests/Aperture.Core.Tests/Support/OnScreen.cs` (`OnScreen.OffScreen(...)`). That helper positions the window off all monitors with `ShowActivated = false`, `ShowInTaskbar = false`, and `WS_EX_NOACTIVATE` so test runs never steal keyboard focus or flash on screen.

## Official Microsoft .NET libraries (touched code only)

When adding or modifying code that needs a capability covered by an official Microsoft .NET library, prefer the official library over third-party or hand-rolled alternatives:

- `YARP`, `HybridCache`, `Microsoft.FeatureManagement`, `System.Threading.RateLimiting`, `Microsoft.IO.RecyclableMemoryStream`, `ModelContextProtocol` C# SDK, `Kiota`, `Garnet`, `System.CommandLine`, `Microsoft.Extensions.ServiceDiscovery`.

Apply this only to code you are already touching. Do not run standalone dependency audits or swap working libraries solely for this preference.
