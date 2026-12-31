<p align="center">
  <img src="docs/icon.png" width="128" height="128" alt="Game Deck icon">
</p>

<h1 align="center">Game Deck</h1>

A lightweight game launcher that lives in the Windows system tray.
Click the tray icon and a small panel opens with the covers of every game installed on your PC, from all your stores, in one place.

<p align="center">
  <img src="docs/library-dark.png" width="490" alt="The panel with the covers of the games, each with the logo of its store">
</p>

| Right-click menu | Settings | Light theme |
| --- | --- | --- |
| <img src="docs/game-menu.png" width="260" alt="Menu of a game: play, favorites, install folder, cover, rename, hide"> | <img src="docs/settings.png" width="260" alt="Settings page inside the panel"> | <img src="docs/library-light.png" width="260" alt="The library with the light theme"> |

<p align="center"><sub>The games and their covers are made up for these pictures. Transparency effects are off.</sub></p>

## Features

- **All your stores, found automatically**: Steam, Epic Games, Xbox / Microsoft Store (Game Pass), GOG, Ubisoft Connect, EA app and Battle.net. No paths to set up: the launchers and libraries are read wherever they are installed.
- **Add anything else**: pick from the apps installed on the PC, or add programs, shortcuts and addresses by hand, with optional launch arguments.
- **Covers**: official Steam covers, plus [SteamGridDB](https://www.steamgriddb.com) covers for games from every store (free API key). Right-click a game → *Set cover* to choose another one, even of another game.
- **Rename**: right-click → *Rename* to write a name of your own or pick the right game from SteamGridDB, and its cover comes along. The name stays after every rescan.
- **Sorted by last played**: the library follows what you actually play, including games started from Steam itself.
- **Favorites and hidden games** from the right-click menu.
- **Type to search**: start typing while the panel is open and the search opens by itself; it folds away when the field is empty. Press Enter to start the first result.
- **Tray menu**: right-click the tray icon for your 5 most recent games.
- **Windows 11 look**: acrylic panel, system accent color and theme (light/dark), Fluent icons, smooth scrolling, and a 3D tilt on hover drawn by the Windows compositor.
- **Light on resources**: no background work while the panel is closed, memory handed back to Windows a few seconds after closing, store scans at low priority.

## Tray icon

The icon follows the taskbar theme.

| Dark taskbar | Light taskbar |
| --- | --- |
| <img src="docs/tray-dark.png" width="48" height="48" alt="Tray icon, dark taskbar"> | <img src="docs/tray-light.png" width="48" height="48" alt="Tray icon, light taskbar"> |

## Requirements

- Windows 10 or 11 (64-bit). The acrylic panel needs Windows 11 22H2 or later; older versions get a simpler transparent panel.
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64).

## Install

1. Download `GameDeck.exe` and put it in any folder.
2. Run it: the icon appears in the system tray and the first store scan starts.
3. To start it with Windows, put the exe (or a shortcut to it) in the Startup folder: press `Win + R`, type `shell:startup` and press Enter.

## Usage

| Action | Result |
| --- | --- |
| Left-click the tray icon | Open / close the panel |
| Right-click the tray icon | Recent games and Quit |
| Click a cover | Start the game |
| Right-click a cover | Play, favorites, install folder, set cover, rename, hide |
| Type in the panel | Search |
| `Esc` | Close the current page / the panel |

### SteamGridDB key (optional)

1. Create a free account on [steamgriddb.com](https://www.steamgriddb.com) and get an API key from *Preferences → API*.
2. In Game Deck open *Settings → Covers*, paste the key and press *Test*.

The key is stored encrypted with your Windows account (DPAPI).

## Data

Library, favorites, chosen covers and settings are stored in `%AppData%\GameDeck`. Delete that folder to start from scratch.

## Build

```
dotnet publish -c Release -o out
```

The project targets `net10.0-windows` (WPF) and publishes a single framework-dependent `GameDeck.exe` (x64, ReadyToRun).
Dependencies: [WPF-UI](https://github.com/lepoco/wpfui).

## Credits

- Covers from [SteamGridDB](https://www.steamgriddb.com) and Steam.

## Disclaimer

- Game Deck is an unofficial, personal project. It is not affiliated with, endorsed by or sponsored by Valve, Epic Games, Microsoft, GOG, Ubisoft, Electronic Arts, Blizzard Entertainment, SteamGridDB or any game publisher.
- Store names, logos, game titles and cover art belong to their respective owners. The logos are used only to show which store a game comes from.
- The software is provided "as is", without warranty of any kind.

## License

[MIT](LICENSE). It covers the code of Game Deck, not the store logos, names and cover art, which belong to their owners.
