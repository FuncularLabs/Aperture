# AGENTS.md

Before changing code in Aperture:

- Read `CONVENTIONS.md` for domain glossary terms, the test-window rule (`OnScreen.OffScreen`), and Paul's official Microsoft .NET libraries preference (touched code only).
- Build and analyzer rules live in `Directory.Build.props` and `.editorconfig` (`EnableNETAnalyzers=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`).
- Check `docs/CARRIED.md` for open carried findings before opening new work.
- Verify with `dotnet build Aperture.slnx -c Release` and `dotnet test tests/Aperture.Core.Tests/Aperture.Core.Tests.csproj -c Release`.
