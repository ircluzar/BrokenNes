# Homebrew Library webmodule (was: ROM Manager)

`index.html` is the Homebrew Library: shelves of game cards (screenshot, title, console badge, version, Play), one shelf
per console, read from `library/library.json`. Below them, **My ROMs** lists the desktop's recent ROMs (File > Recent ROMs)
with Play / Remove and an "Open a ROM…" button (File > Open). Lite has the same library as a Razor panel
(`WebLite/Shared/HomebrewLibrary.razor`).

- Manifest + screenshots: `Homebrew/library.json` and `Homebrew/<id>/*.png` in the repo (schema 1).
- Game files: NOT in git (except `WebLite/wwwroot/vrun.nes`, the NES build). `Homebrew/Homebrew.targets` copies them from the
  rom store (`HOMEBREW_STORE`, default `C:\BrokenNes-work\romstore\homebrew\<id>\`) into `Webmodules/RomManager/library/<id>/`
  at build time. A build without the store shows those cards as "Not in this build".
- Play: `POST /api/homebrew/play {id}` (WebApiServer.Endpoints.Homebrew.cs). The path comes from the manifest, never from the page.
  `desktop: "rom"` / `"disk"` open in the emulator (a DOS disk boots the x86 PC); `"exe"` (Windows 95 builds) starts the exe as its own program.
- `GET /api/homebrew/status`, `POST /api/homebrew/open-recent {path}` (recent paths only), `/forget {path}`, `/import`.
- `deckbuilder.html` + `rommanager.js` are the old ROM Manager (the DeckBuilder's challenge-compatible game list), linked from the footer.

To add a game: build it, put `<file>`, `<file>.sha256`, `title.png`, `gameplay.png` in the rom store under its id, copy the PNGs to
`Homebrew/<id>/`, add an entry to `Homebrew/library.json`; a Lite game also gets a `<Content>` line in `Homebrew.targets`.
