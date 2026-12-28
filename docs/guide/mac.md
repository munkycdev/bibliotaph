# Bibliotaph on a Mac

[Bibliotaph](../../README.md) › [Guide](../../README.md#the-guide) › Bibliotaph on a Mac

Bibliotaph has a native Mac app too, made for Macs with Apple silicon. It does what the Windows app does, from the same
code underneath: it indexes your folders where they are, searches every page, reads PDFs, e-books, pictures and video,
fills in the catalogue, plays your music and sound, keeps binders, and connects to your
[web library](web.md) so your work is the same on your PCs, your Mac and the web. What it shows is built the Mac's way,
with a sidebar, a toolbar, an inspector and the menu bar, rather than as a copy of the Windows window.

There's no download for it yet. The Mac app isn't signed or notarized by Apple, so for now you build it yourself from
this repository's source code, which takes a few commands and about ten minutes the first time.

## Build it

You need:

- a Mac with Apple silicon (M1 or later), running macOS 26 or later;
- Xcode, from the App Store, opened once so it can finish installing;
- the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) for macOS Arm64.

Then, in Terminal:

```zsh
git clone https://github.com/munkycdev/bibliotaph.git
cd bibliotaph
dotnet workload install macos
dotnet build src/Bibliotaph.Mac -c Release
open src/Bibliotaph.Mac/bin/Release/net11.0-macos/osx-arm64/Bibliotaph.app
```

Drag **Bibliotaph.app** from that folder into **Applications** to keep it, and open it from there or from Launchpad
like any other app.

To get a newer version, go back to the same folder and run:

```zsh
build/mac-update.sh --open
```

It pulls the latest code, builds the app from clean, checks its signature, quits Bibliotaph if it's open, replaces
**Bibliotaph.app** in **Applications** and opens it. Leave out `--open` to only install it, or add `--no-pull` to
build what you have. Building by hand works too, but delete `src/Bibliotaph.Mac/bin` and `src/Bibliotaph.Mac/obj`
first, and delete the old app before copying the new one in: a build or a copy over an older one can leave a file
whose signature no longer matches, and macOS then closes Bibliotaph as it opens. A Mac app you build yourself doesn't
update itself, and **Restart to Update** never appears in it.

Each build numbers itself from the code it was built from: **Bibliotaph › About Bibliotaph** shows, for example,
**Version 1.7.1394 (3335126)**. The last number counts the changes up to that build, so it goes up with every pull,
and it is the same number a Windows release built from the same code has. In brackets is the commit, which you can
match with the latest one on GitHub; **local changes** after it means the folder had changes of your own when you
built it. **Help › Copy Details for a Bug Report** copies the same version.

A Mac build you make yourself can connect **WebDAV** storage, such as Nextcloud, in **Settings > Library**. Connecting
OneDrive, Dropbox or Google Drive from inside Bibliotaph needs an app registration of your own with each of them (see
[CONTRIBUTING.md](../../CONTRIBUTING.md#build-the-mac-app)). You rarely need it: the folders those services' own Mac
apps keep in Finder are ordinary folders to Bibliotaph, so add them as you would any other.

## Finding your way around

The window has the sidebar on the left (Home, the Library, Collections, Binders, Needs review, Summary and your pins),
the page in the middle with its title and buttons in the toolbar, and the **inspector** on the right with the
details of the book you've selected, the same details panel the Windows app has. **View > Show Inspector**
(Option-Command-I) hides and shows it.

Most of what the Windows app keeps on buttons is in the menu bar as well:

- **File**: **Add Folder…** (Command-O), **Add a Folder from Storage…**, **Add a Book I Own Elsewhere…**,
  **Import from an Online Library…** and **Check a Download…**.
- **Edit**: **Undo** and **Redo**, **Find…** in the book you're reading,
  **Search Your Library** (Command-K) and **Ask Your Library** (Option-Command-F).
- **Go**: **Back** and **Forward** (Command-[ and Command-]), each page of the sidebar, and in the reader the first and
  last pages and the binder's next and previous items.
- **View**: the Library **as Covers** or **as List** (Command-1 and Command-2), **Sort By**, the reader's zoom, the
  sidebar, the inspector, the toolbar, full screen and **Appearance** (**Same as macOS**, **Light** or **Dark**).
- **Controls**: the player, with Play, Next, Previous, Shuffle, Repeat, **Loop as Ambience**, **Pause Ambience**,
  **Fade Out Everything** and **Stop and Close Player**.
- **Help**: this guide, **Keyboard Shortcuts** (Command-/) and **Copy Details for a Bug Report**.

Where the rest of this guide says to right-click, Control-click on a Mac, or click with two fingers on a trackpad. Where
it says Ctrl, the Mac's shortcut usually uses Command instead; **Keyboard Shortcuts** in the Help menu lists them.

**Bibliotaph > Settings…** (Command-,) opens Settings in a window of its own, with a pane for each part: Library,
Online, Web Library, Processing, AI, Vocabulary, Preferences, Passwords and Backup. They hold the same settings as
the Windows app's pages of the same names.

Music plays from **Now Playing** in the toolbar: its popover has the track, the queue, the ambience playing under it
and each one's volume (see [Music and ambience](reading.md#music-and-ambience)). The Mac's Now Playing in Control
Centre and the keyboard's media keys reach it too. The Mac plays MP3, M4A, FLAC and WAV. Ogg and Opus files are
catalogued and found like any other, but the Mac can't play them.

## What's the same, and what's the Mac's own

The rest of this guide is written for the Windows app, and holds for the Mac too:

- Scanned pages are read with the Mac's own text recognition, on the Mac.
- The [built-in AI](ai.md#set-it-up-built-in) runs on the Mac's graphics with llama.cpp's Apple silicon build, which
  Bibliotaph downloads once by itself. A [model server](ai.md#set-it-up-a-model-server) such as LM Studio or Ollama
  works as it does on Windows.
- [Online libraries](online-libraries.md) open in Bibliotaph's own browser window, where you sign in to each site
  yourself, as on Windows.
- A file in iCloud Drive, or in a OneDrive, Dropbox or Google Drive folder, that is only in the cloud is downloaded
  to be read, and given back to the cloud afterwards, as Finder's **Remove Download** would, as Bibliotaph does with
  OneDrive's online-only files on Windows.
- **Keep favorites and binders offline** is in **Settings > Web Library**, with **Download Now**: books you heart or
  put in a binder that only your web library or connected storage has are downloaded and kept on the Mac (see
  [OneDrive, drives and other PCs](onedrive-and-other-pcs.md#storage-without-its-app)). The Mac doesn't pin files in a
  OneDrive folder the way Windows does.
- Passwords you save for books, AI keys, storage sign-ins and the web library's key are kept in a file only your Mac
  account can read, in Bibliotaph's own folder, rather than in your keychain, which an app that isn't signed would
  have to ask you about each time it starts. They never go into your library, its backups or your web library.

## Your web library

To use the same library on your Mac and your PCs, connect the Mac to your web library: choose
**Bibliotaph > Your Web Library…**, or **Settings > Web Library**, and click **Connect…**. Your browser opens
bibliotaph.munkyc.dev, where you sign in and approve the Mac with the code it shows, as for a PC. See
[Connecting a PC or a Mac](web.md#connecting-a-pc-or-a-mac). The Mac then merges your work both ways with the web and
your PCs, and takes what your other devices already worked out about a book rather than doing it again.

## Where it keeps things

Your catalogue, the search index, logs, backups and the built-in AI's model are in
`~/Library/Application Support/Bibliotaph`. To remove Bibliotaph, drag it from **Applications** to the Trash, and delete
that folder too if you want your catalogue gone. Your books are never touched.
