<p align="center"><img src="src/Bibliotaph.App/Assets/Bibliotaph.svg" width="72" alt="Bibliotaph's icon"></p>

# Bibliotaph

**Find the right book, and the right page, in the RPG library you already have.**

Bibliotaph is a free Windows app for game masters, with a native Mac app you can build yourself. Point it at the
folders where your PDFs, maps, handouts and music live, and it builds a catalogue of them, right where they are. Then you can search every page of every book, filter by game system,
type and level, and open a book at the page you need.

It's for you if you have a few hundred (or a few thousand) bundle downloads, crowdfunding rewards and scanned
handouts spread over folders, and you keep thinking "I own something for this, but where?"

- **Your files stay put.** Bibliotaph never moves, renames, edits or deletes them. It only reads them.
- **It works offline.** Everything lives on your PC. There's no account and no subscription, and the web version
  below is there only if you want it.
- **AI is optional, and local.** If you want, an AI model running on your own PC fills in each book's system, type and
  levels, quoting the page it found them on. Bibliotaph can download and run one itself (Qwen3, Llama 3.1, Mistral and
  others, or a model file you already have), or use Ollama, LM Studio or another model server you already have. Without it, everything else still works.

**Prefer a browser?** [bibliotaph.munkyc.dev](https://bibliotaph.munkyc.dev) is Bibliotaph on the web, for books kept in
OneDrive, Google Drive, Dropbox or a WebDAV server such as Nextcloud. It looks and works like the Windows app, and
keeps your catalogue, never a copy of your books. It's invite-only for now. Connect the Windows or Mac app to it and
your work is the same on every PC, Mac and browser. See [Bibliotaph on the web](docs/guide/web.md).

This is version 1.7. Everything below is in it, and [CHANGELOG.md](CHANGELOG.md) says what changed in each version.

<p align="center">
  <img src="docs/images/library.png" width="860" alt="The Library: a grid of book covers with a search box, filters and the sidebar">
</p>
<p align="center">
  <img src="docs/images/reader.png" width="860" alt="Treasure Island open in the reader at a colour plate, with the page thumbnails below">
</p>
<p align="center"><sub>The books in these pictures are public-domain scans from the
<a href="https://archive.org">Internet Archive</a>.</sub></p>

## Install

You need Windows 10 (version 1809 or later) or Windows 11, on a 64-bit PC.

1. Open the [latest release](https://github.com/munkycdev/bibliotaph/releases/latest) page.
2. Under **Assets**, click **BibliotaphApp-win-Setup.exe** to download it.
3. Run it. It installs for your Windows account only, so it doesn't ask for an administrator password, and opens
   Bibliotaph when it's done.

Bibliotaph isn't code-signed yet, so Windows may say "Windows protected your PC". Click **More info**, then
**Run anyway**. After that, open Bibliotaph from the Start menu like any other app. The first time it opens, a short
tour points out where to add your folders and, once your books are in, how to find your way around.

Updates download by themselves. When one is ready, the sidebar says **Update ready: restart to update**; click it
when it suits you. Nothing restarts in the middle of a game.

More in [Getting started](docs/guide/getting-started.md).

### On a Mac

The Mac app is a native app for Macs with Apple silicon on macOS 26 or later, built from the same code. It isn't
signed by Apple yet, so there's no download: you build it from this repository with Xcode and the .NET 11 SDK, in a
few commands. See [Bibliotaph on a Mac](docs/guide/mac.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/).

Signing isn't set up yet; this is how it will work. Releases are built only by the Release workflow
([.github/workflows/release.yml](.github/workflows/release.yml)), on GitHub-hosted runners, from a version tag in this
repository. The workflow sends the installer it built, `BibliotaphApp-win-Setup.exe`, to SignPath, and a maintainer
approves each signing request by hand. The programs the
installer carries from other projects (the .NET runtime, PDFium, llama.cpp's `llama-server` and Velopack's updater)
keep their own publishers' signatures, or none, and aren't signed as Bibliotaph's.

Team roles:

- Committers and reviewers: [munkycdev](https://github.com/munkycdev)
- Approvers: [munkycdev](https://github.com/munkycdev)

### Privacy

Bibliotaph collects nothing about you or your library and sends nothing to its maintainers. It indexes your files on
your PC, and the built-in AI runs there too. It connects to the internet only for these:

- **Updates.** An installed copy checks this repository's GitHub Releases when it starts and once a day, and downloads
  a newer version if there is one.
- **AI models.** Settings > AI downloads a model from Hugging Face only when you choose one.
- **Book catalogues.** Bibliotaph sends the ISBNs a book prints to [Open Library](https://openlibrary.org), and the
  book's title to [AdventureLookup](https://adventurelookup.com), to suggest its title, authors, publisher and year; see
  [Cataloguing](docs/guide/cataloging.md#where-suggestions-come-from). With your own token or key (Settings > Online
  libraries), it asks [RPGGeek](https://rpggeek.com) and Google Books too, sending them the same. A PC connected to
  your web library asks through bibliotaph.munkyc.dev instead, which holds its own.
- **Online libraries.** When you open D&D Beyond, Demiplane, Humble Bundle or DriveThruRPG in Bibliotaph's browser, it
  talks to that site the way any browser does, signed in as you. Bibliotaph reads a page only when you press
  **Read this page**, and never sees or keeps your password; see [Online libraries](docs/guide/online-libraries.md).
  The browser is Microsoft Edge WebView2, which follows Microsoft's own privacy statement.
- **An AI server you set up.** If you point Settings > AI at a model server instead of the built-in AI, Bibliotaph
  sends it excerpts from your books to catalogue them, and what you type into Ask and Ask this book. A server on
  another machine or a hosted service is your choice and is covered by its own terms; see
  [AI](docs/guide/ai.md#what-it-sends-and-where).

Connecting the app to [your web library](docs/guide/web.md#connecting-a-pc-or-a-mac) in Settings > Devices is your
choice too: then your work, what the AI found in your books and the text read from scanned pages are shared with your
library at bibliotaph.munkyc.dev, never the books themselves.

## What it does

**Indexes what you have, where it is.** Add your folders and Bibliotaph reads every PDF, EPUB, Kindle book (MOBI,
AZW, AZW3), JPG, PNG, WebP, WebM (animated maps) and audio (MP3, M4A, FLAC, WAV, Ogg, Opus) in them, ZIPs included. Scanned books get their text read too, so they're searchable. It works on folders on USB drives,
network drives and OneDrive, and notices when files are added, moved or changed.

**Finds books and pages.** Type into the search box and the **Documents** tab shows matching books while
**Inside documents** shows the matching pages, with a snippet. Click a page and the book opens right there. Add
`system:`, `type:adventure`, `level:3` or `players:4` to narrow things down, or use the **Filters** panel, where
setting, themes and publisher are boxes you type in: the filters you set show as chips you can clear one at a time.
With AI on, **Ask** takes a request in plain English, such as "a short heist for four players", and turns it into a
search you can check, and **Answer from my books** answers a question from the pages of your whole library, citing the
book and page of each claim. [Searching](docs/guide/searching.md)

**Reads books inside the app.** Double-click a book to open it in a fast reader with contents, find in the book, zoom,
page thumbnails and notes on pages. In an index or contents page, the printed page numbers become links. Open as many
books in their own windows as you like. With AI on, **Ask this book** answers a question from the book's own pages,
with every claim citing the page it came from. [Reading](docs/guide/reading.md)

**Fills in the catalogue for you.** Each book gets a title, game system, type, levels, players, duration, setting,
themes and more, suggested from folder names, the file itself, online book catalogues that know the ISBN it prints
and, if you turn it on, AI. Every suggestion shows where it came from; your own corrections always win, and Needs
review spots the terms in your lists that are one thing under two names. Your own tags can find their books by the words you give them,
and with AI on, whole books are read chapter by chapter, so `creature:owlbear` finds the books with an owlbear in one
of their chapters. Copies of the same book share one card, folders of maps become one image pack (a party's character
sheets can be packed together too), maps and handouts go with the book they came with and take its details, and a
search finds each adventure inside an anthology on its own.
[Cataloguing](docs/guide/cataloging.md)

**Knows the books you own online.** Bring in your D&D Beyond and Demiplane libraries, and the books waiting in your
Humble Bundle and DriveThruRPG libraries, so a search shows what you own wherever it is. You sign in to each site
yourself in Bibliotaph's own browser, then read a book online in Bibliotaph's reader, or download a store's book
into your library. Bibliotaph never stores your passwords. [Online libraries](docs/guide/online-libraries.md)

**Keeps you organized.** Mark favorites, gather books into collections, save searches you use often, and pin any of
them to the sidebar. **Organize** mode ticks many books to edit, collect or export together, and lets you drag a map
onto its book or a book into a pinned collection. Needs review offers to make your folders of books into collections, and suggests books for the
collections you have. [Collections, favorites and pins](docs/guide/organizing.md)

**Gathers the pages you need.** A binder holds books and pages in your order, with your notes: a focused set of
references, an adventure's maps and encounters, or any other pages you want together. A binder can hold pages of books
you read online, too. Step through it with **Next** and **Previous**, and keep a rules binder at hand. Music and
sound in a binder are cues: a section's play button changes the scene, cross-fading the music and starting its
ambience. [Binders](docs/guide/binders.md)

**Plays your music and sound.** Soundtracks, ambience and sound effects are catalogued like books, by their tags, with
a folder of tracks as one album. Play them in the player along the foot of the window while you read: music one track
after another, up to three loops of ambience under it with their own volumes, and sound effects played once over the
top, with cross-fades between them. The keyboard's media keys and the system's media controls work it.
[Music and ambience](docs/guide/reading.md#music-and-ambience)

**Looks after your work.** Favorites and binders kept offline for the table, weekly backups, restore on a new PC,
export to a spreadsheet, and the same work on every
PC and Mac through your web library, which also passes on what one device already looked up or read in a book, so a
new PC doesn't do it again. [OneDrive, drives and other PCs](docs/guide/onedrive-and-other-pcs.md)

**Works with Nornis.** Connect [Nornis](https://nornis.app), a campaign app from the same maker, to your web library
and your worlds get collections of their own, Nornis can search and read the books in them, your players can read the
books you share with them, and **Send to Nornis** files pages as an excerpt there. Your books stay in your own storage.
[Using Bibliotaph with Nornis](docs/guide/nornis.md)

## The guide

The guide is on the web too, a page per chapter, at [bibliotaph.munkyc.dev/guide](https://bibliotaph.munkyc.dev/guide).

1. [Getting started](docs/guide/getting-started.md): install, the tour, add your folders, find your way around.
2. [Searching](docs/guide/searching.md): search words, fields, Ask in plain English, questions to your library,
   filters and saved searches.
3. [Reading](docs/guide/reading.md): the reader, notes, Ask this book and pop-out windows.
4. [Cataloguing](docs/guide/cataloging.md): details, corrections, editing many books at once, Needs review, copies,
   packs, adventures, maps and handouts that go with a book, and your tags.
5. [Collections, favorites and pins](docs/guide/organizing.md)
6. [Binders](docs/guide/binders.md): gather books and pages and step through them.
7. [Your library in numbers](docs/guide/summary.md): the Summary page, what you have and where it came from.
8. [Online libraries](docs/guide/online-libraries.md): D&D Beyond, Demiplane, Humble Bundle and DriveThruRPG.
9. [AI](docs/guide/ai.md): what it does, what it sends, how to set it up, and scanning whole books.
10. [OneDrive, drives and other PCs](docs/guide/onedrive-and-other-pcs.md): cloud files, USB drives, backups and sync.
11. [Questions and answers](docs/guide/faq.md)
12. [Bibliotaph on the web](docs/guide/web.md): bibliotaph.munkyc.dev, your library in the browser.
13. [Bibliotaph on a Mac](docs/guide/mac.md): building the Mac app, finding your way around it, and what's its own.
14. [Using Bibliotaph with Nornis](docs/guide/nornis.md): connecting Nornis, so your Nornis sourcebooks live in your
    library.

## Help and feedback

Found a bug or have an idea? [Open an issue](https://github.com/munkycdev/bibliotaph/issues) (you'll need a free
GitHub account). **About Bibliotaph** in Settings has **Copy details**, which copies the version numbers to paste into
it. Please never attach a PDF or a page from a book you bought.

Security problems go through private vulnerability reporting; see [SECURITY.md](SECURITY.md).

## For developers

Bibliotaph is a WPF app on .NET 11, with PDFium in isolated worker processes and SQLite with FTS5 for search. The
Mac app is AppKit in C# over the same view models (`Bibliotaph.Presentation`), and the web version is ASP.NET Core
with a Blazor WebAssembly front end. Build
steps, the verify script, the project layout and how to contribute are in [CONTRIBUTING.md](CONTRIBUTING.md). The
design is in [docs/architecture.md](docs/architecture.md), and what each feature does in
[docs/features.md](docs/features.md).

## Licence

Copyright (C) 2026 munkycdev.

Bibliotaph is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later
version. It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; see [LICENSE](LICENSE) for
details. SPDX: `GPL-3.0-or-later`, with one additional permission under section 7 so the app can ship Microsoft's
Windows SDK projection, which it uses for Windows' text recognition and the e-book reader; see [LICENSE-EXCEPTION.md](LICENSE-EXCEPTION.md).

Fonts, icons and packages keep their own licences; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
