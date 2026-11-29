# Carried items

Findings a batch's review budget didn't spend a round on, and hand checks (`review-budget` section 5). One row each; the
history is in git. A batch that touches a row's file fixes or deletes the row in its first commit that touches it.

| Id | Date | Batch | Severity | File | Finding | Who hits it | Status |
|---|---|---|---|---|---|---|---|
| C-093-1 | 2026-11-27 | 0.9.3 | Minor (behaviour: a test touches the machine) | `tests/Aperture.Core.Tests/Support/OnScreen.cs` | Windows can activate any window the suite shows, so closing your own window during a run hands your keyboard to an off-screen test window; every test window gets `WS_EX_NOACTIVATE` through one helper, and the on-screen watch fails a shown window without it | Paul, typing while the suite runs | fixed in 0.9.4 (carried item 1) |
| C-093-2 | 2026-11-27 | 0.9.3 | Minor (test) | `tests/Aperture.Core.Tests/ToolbarLayoutTests.cs` | The status width on a tight toolbar (1000 wide) is a row of a theory skipped below 1600 px, so CI's narrow screen skips it with the wide rows | CI | fixed in 0.9.4 (carried item 2) |
| C-093-3 | 2026-11-27 | 0.9.3 | Minor (test) | `tests/Aperture.Core.Tests/DeleteFilesTests.cs` | Two fixed 500 ms waits read the grid before its rebuild can have landed on a busy runner, and the folder-tree check reads the tree once | CI | fixed in 0.9.4 (carried item 3) |
| C-093-4 | 2026-11-27 | 0.9.3 | Nit | `tests/Aperture.Core.Tests/DeleteDialogTests.cs` | The Delete press harness's "keeps looking until stopped" is pinned by nothing (a look that stopped 10 s on survived) | the next agent | fixed in 0.9.4 (carried item 4) |
| C-093-5 | 2026-11-27 | 0.9.3 | Nit | `tests/Aperture.Core.Tests/ToolbarLayoutTests.cs` | Toolbar and window tests run at about 1036 px on CI; what they check doesn't depend on the width | CI | closed, no change (0.9.4 carried item 5) |
| C-093-6 | 2026-11-27 | 0.9.3 | Nit (stated limit) | `tests/Aperture.Core.Tests/Support/OnScreen.cs` | The on-screen watch sees only while a test's dispatcher runs and as it ends; its comments say so | the next agent | closed, a stated limit (0.9.4 carried item 6) |
