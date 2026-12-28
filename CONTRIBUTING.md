# Contributing to Bibliotaph

[Bibliotaph](README.md) › Contributing

Bibliotaph is a WPF app on .NET 11, with a native Mac app and a web version built from the same code. PDFium runs in a small pool of isolated worker processes, user work lives in one
SQLite file (`catalog.db`, EF Core with migrations) and a rebuildable search index in another (`index.db`, plain SQL
with FTS5), and an in-process durable job queue does the reading.

- [docs/architecture.md](docs/architecture.md) is the design.
- [docs/features.md](docs/features.md) describes what each feature does.
- [docs/bibliotaph-ui-mockups.html](docs/bibliotaph-ui-mockups.html) is the visual target.
- The user guide starts at the [README](README.md) and lives in [docs/guide/](docs/guide/).

## Build and run

Needs the .NET 11 SDK on Windows x64.

```powershell
dotnet build Bibliotaph.slnx
dotnet test --solution Bibliotaph.slnx
dotnet run --project src\Bibliotaph.App
```

Bibliotaph builds on the .NET 11 SDK (11.0.100 or a later feature band). The .NET version lives in three places that
move together: `global.json` names the SDK, `DotNetPackagesVersion` in `Directory.Packages.props` names the runtime,
EF Core and ASP.NET Core packages, and the workflows and the server's Dockerfile install that exact SDK.

The app keeps its databases and logs in `%LOCALAPPDATA%\Bibliotaph`. To try it against a throwaway folder instead:

```powershell
dotnet run --project src\Bibliotaph.App -- --data-root $env:TEMP\bibliotaph-scratch
```

`--smoke-test` opens the window, visits every screen in light and dark, and exits with 0 or 1. CI runs it on every pull
request and every push to main that changes the Windows app.

## Build the Mac app

The Mac app (`src/Bibliotaph.Mac`) needs a Mac with Apple silicon on macOS 26 or later, Xcode (opened once, so it
finishes installing), the .NET 11 SDK for Arm64 and the macOS workload. It isn't in `Bibliotaph.slnx`, whose build and
CI run on Windows without that workload.

```zsh
dotnet workload install macos
dotnet build src/Bibliotaph.Mac -c Release
open src/Bibliotaph.Mac/bin/Release/net11.0-macos/osx-arm64/Bibliotaph.app
```

It keeps its databases, logs and secrets in `~/Library/Application Support/Bibliotaph`; `--data-root` works as on
Windows (`open -n Bibliotaph.app --args --data-root ~/BibliotaphScratch`), and keeps secrets in memory so a throwaway
library can't sync into your web library. The build bundles the PDF worker in the app's `Resources/pdfworker`. New Mac
views follow [docs/mac-design.md](docs/mac-design.md).

Connecting OneDrive, Dropbox or Google Drive inside the desktop apps needs OAuth client IDs of your own, registered
with each provider for a desktop app with a loopback redirect, given at build time as the environment variables
`BIBLIOTAPH_ONEDRIVE_CLIENT_ID`, `BIBLIOTAPH_DROPBOX_CLIENT_ID` and `BIBLIOTAPH_GOOGLEDRIVE_CLIENT_ID`. A build without
them offers WebDAV only. The release workflow sets them for the Windows installer.

## The verify script

Before pushing, run the same checks as CI (in PowerShell 7):

```powershell
./build/verify.ps1             # restore, engine, build, licences, test, smoke test, banned-API probe, Release build
./build/verify.ps1 -SkipSmoke  # the same without opening the app's window
./build/verify.ps1 -Step Build, Test
./build/verify.ps1 -Step Restore, AppBuild, Licenses, Smoke  # just the smoke test, building only the app
./build/verify.ps1 -Step Build, Test -OnlyTests Server  # just the web server's tests (-SkipTests leaves projects out)
./build/changes.ps1 -Base origin/main  # which of CI's checks this branch's commits need
```

CI runs each step of this script, so a green run here should mean a green run there. It checks only the parts a
change touches. Its first job, **Changed parts**, runs `build/changes.ps1`, which matches each changed file to the
projects that build it (its own folder, or a project that links or embeds it from elsewhere) and follows the project
references up to the two apps:

- **The Windows app** (the app, its tests and every other test project but the server's, the tools):
  **Build and test (Windows)** (build, licences, tests but the server's, banned-API probe) and **App smoke test
  (Windows)** (just the app's build, licences and the smoke test), side by side.
- **The web app** (the server, its tests, the Blazor UI, storage, the container and `infra/`): **Web tests (Linux)**
  (the server's tests, building only their project) and **Server image (Linux)** (the image starts and its PDF worker
  is confined).

A change to a shared project (Core, Catalog, Index, Processing, Api.Contracts and the PDF projects) runs both, and so
do the user guide and `CHANGELOG.md`, which the site embeds, and the app files the web UI embeds (the icons and the
e-book reader). Docs and markdown no project embeds run neither. Build scripts, workflows, `Directory.*.props`,
`global.json` and any file the script doesn't recognise run both, so getting it wrong costs time rather than a missed
check. The jobs left out show as skipped. **Run workflow** on the CI workflow's Actions page runs everything on a
branch. Pull requests skip the Release build, which pushes to main run. CI's runner draws at 100% scaling, so a change
to layout under other scaling is still worth a smoke run on your own PC. Off Windows the Engine and Smoke steps are
skipped. The Test step ends with the fifteen slowest tests, which is where to look when it gets slow.

## Layout

| Folder | What |
| --- | --- |
| `src/Bibliotaph.Core` | Domain types and policies. References nothing, does no I/O. |
| `src/Bibliotaph.Catalog` | `catalog.db` (the user's work): EF Core, migrations, backup before migrating. |
| `src/Bibliotaph.Index` | `index.db` (derived, rebuildable): plain SQL, FTS5, the single writer. |
| `src/Bibliotaph.Processing` | Scanner, job queue and pipeline. The only reader of source files. |
| `src/Bibliotaph.Classification` | Rule hints and AI adapters. |
| `src/Bibliotaph.Pdf.Contracts` | Messages between the app and the PDF worker. References nothing. |
| `src/Bibliotaph.Pdf.Host` | Worker pool, job objects, restarts, poison-page tracking. |
| `src/Bibliotaph.PdfWorker` | The only process that runs PDFium. Ships in the app's `pdfworker\` folder. |
| `src/Bibliotaph.Viewer` | The page viewer. |
| `src/Bibliotaph.Audio` | An audio file's tags, length and artwork, read only (ATL.NET). |
| `src/Bibliotaph.Ebooks` | EPUB and Kindle books: their pages, contents and text. |
| `src/Bibliotaph.Storage` | Connected storage (OneDrive, Dropbox, Google Drive, WebDAV), shared by the server and the desktop apps. |
| `src/Bibliotaph.Presentation` | The view models and the services they use, with no UI framework, shared by the Windows and Mac apps. |
| `src/Bibliotaph.App` | The WPF shell, theme, fonts, icons and composition root. |
| `src/Bibliotaph.Mac` | The native Mac app: AppKit views in C# over Presentation's view models. Not in the solution. |
| `src/Bibliotaph.Server` | bibliotaph.munkyc.dev: the ASP.NET Core host, API, sign-in and the public site. |
| `src/Bibliotaph.Web` | The web app's browser side, Blazor WebAssembly. |
| `src/Bibliotaph.Api.Contracts` | The web API's requests and responses, shared by the server and its clients. |
| `src/Bibliotaph.Extension` | The Send to Bibliotaph browser extension for Chrome and Edge. |
| `tests/` | xUnit v3 on Microsoft Testing Platform. PDF tests build synthetic PDFs at run time. |
| `build/` | The verify script, and the script that fetches the built-in AI's engine. |
| `tools/IconGen` | Turns the Lucide SVGs it holds into `src/Bibliotaph.App/Icons/Icons.xaml`. |
| `tools/AppIcon` | Draws the app icon (`src/Bibliotaph.App/Assets/Bibliotaph.ico` and `.svg`) from the mockup's monogram. |
| `tools/LicenseNotices` | Writes the licence file of every shipped package into `licenses\packages` (verify's Licenses step). |
| `tools/OcrBakeoff` | Compares OCR engines on your own scanned books. Its report quotes them, so keep it out of the repository. |
| `tools/Screenshots` | Fetches the public-domain books for the README's screenshots (see below). |
| `spikes/pdf-feasibility` | The PDF spike, kept for reference. Its own solution; not built by CI. |

## Rules the build enforces

- Warnings are errors, with the `latest-recommended` analyzers.
- Write-capable file APIs (`FileStream`, `File.Write*`, `File.Delete` and friends) are banned by `BannedSymbols.txt`
  everywhere except Processing, Pdf.Host, the PDF worker, tests and tools. CI proves it by adding `File.WriteAllText`
  to Core and expecting `RS0030`.
- Package versions live only in `Directory.Packages.props`.
- A new package must be permissive or GPL-3.0-compatible; verify's Licenses step fails on any other.
- A package with a known vulnerability, direct or transitive and of any severity, fails the restore (NuGet audit,
  set in `Directory.Build.props`).
- Code scanning (CodeQL, GitHub's default setup) runs on every pull request, and the ruleset on main refuses to merge one
  that adds an alert. A release refuses to start while main has any open alert (see "Releases"). Fix the code; dismiss
  an alert only when it's a false positive, with the reason.
- No fixture cut from a purchased book is ever committed. Test PDFs are generated with PDFsharp when the tests run, and
  the repository ignores `*.pdf`.

## Writing tests

- Test a rule, a text or a store's query where it lives, against fakes, in that project's unit tests: they run in
  milliseconds. The end-to-end tests (Processing's `PipelineTests`, the server's `ApiTests`) start the real pipeline
  or the whole web server, so each costs seconds; keep them to a path per feature through the parts that have to meet.
- Never wait on the clock for background work. `IndexingService.WhenIdleAsync` completes once indexing has nothing in
  hand: `PipelineTests.SettleAsync` and the server tests' `WaitAsync` wait on it, then look once. A fixed delay is slow
  and races on a busy runner, and polling the server's API holds its background work back, since that steps aside
  for requests.
- What indexing doesn't count (a watched folder's change settling, a retry after a failure, a connected PC's sync)
  still needs a condition, asked again after a moment, with a timeout whose message says what it was waiting for.
- The server's tests start a server each, with its own data folder. Its accounts.db and each new library's
  catalog.db and index.db are copies of databases made once per run (`TemplateDatabases`, put in place where the
  server would restore them from its replica), so a test doesn't spend a second migrating; Catalog's tests cover
  the migrations.
- A test that takes more than a few seconds is worth a look: verify's Test step lists the fifteen slowest.

## Common tasks

Add a catalog migration (needs `dotnet tool install --global dotnet-ef`):

```powershell
dotnet ef migrations add <Name> --project src\Bibliotaph.Catalog --output-dir Migrations
```

The app copies `catalog.db` into `backups\` before applying a pending migration. `index.db` has no migrations: change
`src\Bibliotaph.Index\Schema\index.sql`, bump `IndexSchema.Version` and the `user_version` at the end of the script,
and the index is rebuilt on next start.

Add an icon: copy its SVG from the same `lucide-static` version into `tools\IconGen\lucide\`, then:

```powershell
dotnet run --project tools\IconGen
```

Redraw the app icon after changing the monogram (needs Python with `pip install pillow fonttools`):

```powershell
python tools\AppIcon\make_icon.py
```

## Docs go with the change

Every feature and every fix updates the docs in the same pull request, so main always describes the app as it is:

- The user guide ([README](README.md) and [docs/guide/](docs/guide/)) wherever the change alters what someone sees or
  does.
- [docs/features.md](docs/features.md) for what the feature does, and [docs/architecture.md](docs/architecture.md)
  when the design changes.
- A bullet under `## Unreleased` at the top of [CHANGELOG.md](CHANGELOG.md), written for the people using the app.
  Start the heading if it isn't there.

## Releases

A version tag `vMAJOR.MINOR.PATCH` runs `.github/workflows/release.yml`:
a self-contained win-x64 publish, Velopack's pack, and a draft GitHub Release holding `BibliotaphApp-win-Setup.exe`
and the update files. The draft stays private until it's published, and installed copies update from published
releases only. See "Installer", "Releases" and "Updates" in [docs/architecture.md](docs/architecture.md).

PATCH is the build number: the count of commits on main at the tagged commit. The workflow refuses a tag whose PATCH
doesn't match. `build/release.ps1` cuts a release from the head of main:

```powershell
./build/release.ps1          # -WhatIf shows what it would do without pushing anything
```

It fetches, counts the commits on `origin/main`, checks `CHANGELOG.md` and the tags, shows the version and the commit
it will tag, and asks before anything is pushed. If `## Unreleased` still holds bullets, it moves them into a "New in
MAJOR.MINOR.PATCH (date):" block at the top of that MAJOR.MINOR's section (the release notes are that section),
commits "Release notes for MAJOR.MINOR.PATCH" in a temporary worktree and pushes it to main first, so the notes are in
the tagged commit and PATCH counts it. Then it tags and pushes the tag. By hand, the same is:

```powershell
git fetch origin
$n = git rev-list --count origin/main
git tag "v1.7.$n" origin/main
git push origin "v1.7.$n"
```

Since CI checks only what each change touches, the release is the sanity check that nothing slipped through between
them: its **Tests (Windows)** job runs every test project the Windows app is built from on the tagged commit, beside the
build and pack, and the draft waits for it. The web server's tests are left out there: the server doesn't ship in the
app, and they run on Linux before each deploy. When main's own **Build and test (Windows)** job, which runs that same
set, passed on a commit behind the tag and `build/changes.ps1` finds nothing since that reaches the Windows app (as
with the release-notes commit `build/release.ps1` pushes), the job takes that run and doesn't run them again, so a
test that hangs or races now and then can't fail a release of code that has already passed. Before anything is built, the release job also checks that main has no open code scanning
alert, and stops with the list if it has; fix or dismiss them, then **Re-run failed jobs**. A flaky test needs only **Re-run failed jobs** on the release run, not a new tag. Publish the draft keeping every file: Setup.exe, the
full and delta packages and `releases.win.json`, or installed copies can't update.

`Directory.Build.props` keeps `MAJOR.MINOR.0` for local builds. A new MINOR starts its own `## MAJOR.MINOR · date`
section in `CHANGELOG.md` and changes the version in `Directory.Build.props`, the tag commands above, the README and
`docs/architecture.md` in the same pull request.

## README screenshots

`docs\images\library.png` and `docs\images\reader.png` show public-domain books, never a real library. To take them
again, fetch the books (the first time), then run a Release build with an empty data root:

```powershell
.\tools\Screenshots\get-books.ps1 -Folder $env:TEMP\bibliotaph-demo\books
.\src\Bibliotaph.App\bin\Release\net11.0-windows10.0.19041.0\Bibliotaph.exe --screenshots docs\images `
    --screenshot-files $env:TEMP\bibliotaph-demo\books --data-root $env:TEMP\bibliotaph-demo\data `
    --screenshot-open "Treasure Island|1"
```

It indexes the books, then saves the Library and the named book open at that PDF page, in the light theme at 1440 by
900. Run it again on the same data root to retake them without indexing again. A screenshot or measurement run never
uses the PC's web library connection, so it can't sync the demo library into yours.

## Contributing

Issues and ideas are welcome: [open an issue](https://github.com/munkycdev/bibliotaph/issues). Pull requests aren't
being taken yet, so start with an issue.

- Never attach or commit a file cut from a purchased book, or a page or text from one.
- The repository is public, so examples, tests and issues use invented book titles and paths.

Security problems go through private vulnerability reporting; see [SECURITY.md](SECURITY.md).

## Licence

Bibliotaph is `GPL-3.0-or-later` ([LICENSE](LICENSE)), with one additional permission under section 7 so the app
can ship Microsoft's Windows SDK projection, which it uses for Windows' text recognition
([LICENSE-EXCEPTION.md](LICENSE-EXCEPTION.md)). Fonts, icons and packages keep their own licences
([THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)).

Any contribution is made under the same licence.
