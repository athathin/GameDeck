# Changelog

What changed in each version of GameDeck. GameDeck installs new versions by itself when it starts (see the
[README](README.md#updates)); the newest version is always on the [releases page](https://github.com/athathin/GameDeck/releases/latest).

## 0.1.17 (27 Dec 2026)

New:
- Folders and "Show in folder" open in the program you use for folders, if that isn't File Explorer.

## 0.1.16 (24 Dec 2026)

Security:
- Updates are only installed when they carry the developer's signature. A file that somebody else puts on GameDeck's GitHub page is never
  installed; looking for updates in Settings then says so.

## 0.1.15 (23 Dec 2026)

Bug fixes:
- Updates and release notes also work when GitHub's hourly limit for this internet connection is used up: GameDeck then asks GitHub's
  normal pages. Before, it said it couldn't check and asked whether the PC was connected to the internet.

## 0.1.14 (23 Dec 2026)

New:
- Settings › System › Shortcuts: switches that put GameDeck on the desktop and in the Start menu, or take it away again.

## 0.1.13 (22 Dec 2026)

Changed:
- Looking for GOG, Rockstar and Ubisoft games lets go of the Windows registry right away, and code that was no longer used is gone.

## 0.1.12 (22 Dec 2026)

The version numbers continue from 0.1.11: this is newer than 1.10.3.

Bug fixes:
- An update whose download stalls no longer keeps GameDeck from opening: after 30 seconds without any data it gives up, GameDeck
  starts as it is, and the update is tried again later.

## 1.10.3 (13 Dec 2026)

Bug fixes:
- The window has Windows' shadow, thin border and rounded corners again: without them it blended into a light window
  behind it.

## 1.10.2 (13 Dec 2026)

Bug fixes:
- The release notes window shows its ✕ (close) button properly again: it was cut down to a "›".

## 1.10.1 (13 Dec 2026)

New:
- **A new release notes window** after each update: what changed, grouped as updates and bug fixes, with a link to report
  a bug, request a feature, or share a thought. Tick "Don't show again" to stop it.
- **Settings › System › Release notes** shows them again for the version you have, and a switch turns them on or off.

## 1.10.0 (13 Dec 2026)

A bridge to the new version numbers: this is the same program as 0.1.11. It lets copies on 1.9.0 update, because they
only install higher numbers. From here on GameDeck installs the latest release whether its number is higher or lower,
so it moves on to 0.1.11 when that becomes the latest release again.

## 0.1.11 (13 Dec 2026)

Versions are numbered anew from here: 1.9.0 is followed by 0.1.11. GameDeck now installs the latest release whether its
number is higher or lower than the one you have.

Changed and fixed:
- GameDeck uses about 45 MB less memory while it waits in the tray (the quick-launch hotkey no longer starts a hidden
  drawing window).
- Message boxes grow to fit all their buttons instead of cutting them off.
- Closing GameDeck to the tray while the tray icon is turned off now minimizes it instead of crashing.

## 1.9.0 (9 Dec 2026)

New, for the [GameDeck app for Android](https://github.com/athathin/GameDeck-Android) 0.5.0:
- **Change games from the phone**: favorite, rating, status and notes are saved here, and a game's page shows changes made
  on either side as they happen.
- **Screenshots on the phone**: your Media tab, and each game's own, over the encrypted connection only.
- **Write a game's note on its page** right here (✎ Edit / ＋ Add a note…), phone-written notes included.
- **Favorites are a heart** (the stars are for ratings), also on a game's page: click it to change. In Big Picture, X does.

Changed and fixed:
- Games an uninstall left behind (an Epic record of a deleted folder, a Rockstar launcher stub without the game, a few
  leftover files) are no longer listed, and pressing Play on them no longer starts nothing.
- The library's top bar is tidier: the search box ends under the last launcher, with refresh and filter icons under Big
  Picture and Settings.

## 1.8.0 (30 Nov 2026)

New, for the [GameDeck app for Android](https://github.com/athathin/GameDeck-Android) 0.4.0:
- **Turn the PC on from the phone** (Wake-on-LAN): the app learns where to wake the PC while it is on. The PC's network
  card must allow "Wake on Magic Packet", and GameDeck must start with Windows.
- **Close the running game** from the phone: asked the normal way first (it may want to save), or "Close anyway".
- **Sleep or turn off the PC** from the phone, after a 60-second countdown on the PC that anyone there can cancel.

Only the app can do these, not the browser page.

## 1.7.0 (29 Nov 2026)

New:
- **Remote** (Settings › Remote, off until you turn it on): pair the new
  [GameDeck app for Android](https://github.com/athathin/GameDeck-Android) with a QR code, then browse your library, start
  games on the PC from your phone and see your stats. Encrypted, home network only.
- **Link your PCs**: each PC's Stats show the play on all of them, the hours Steam and GOG counted too, and a game on two
  PCs counts once.
- **Launchers**: choose whose games are shown, a launcher icon on each tile, and a bar that opens your launchers.
- A roomier filter panel.

Changed and fixed:
- Your phone's play counts in the PC's Stats, and the PC's in the phone's.
- Big Picture's launcher icons look like the desktop's.

## 1.6.0 (28 Nov 2026)

New:
- **Game pages like GOG Galaxy**: the game's art fills the whole window, even behind the title bar, and blurs into its
  colors as you scroll. Your stats and the play history side by side.
- **About the game**: description, developer, publisher, release date and Metacritic score from the Steam, GOG, Epic and
  Microsoft stores. With your own free keys, **IGDB** fills in what the stores don't have (Settings › Library).
- **Ratings**: five stars per game, shown on the tiles; sort and filter by rating.
- **Several games at once**: Ctrl / Shift + click, then right-click to change them all.
- A tidier right-click menu, with **Edit** and **Configure** windows.
- Big Picture: the same game menu, Edit and Configure with the controller, screenshots deleted to the Recycle Bin (it asks
  first), "← Library" on a game's page, and every button clickable with the mouse.
- **Support GameDeck**: a Support section in Settings (and Big Picture's), with a Donate button.

Changed and fixed:
- Big Picture answers the controller faster; holding LB / RB goes on through the tabs, and the end of a row is silent.
- Buttons follow your accent color, and everything follows a theme change.
- Submenus no longer close on the way to them.
- Double-clicking the title bar no longer opens a game.

## 1.5.1 (28 Nov 2026)

New:
- **Games are found by themselves**: GameDeck looks for games installed or uninstalled when it starts, after a game
  closes and when you come back to it. "Scan for games" is still there.
- **Space on disk**: uninstall a game straight from the card, and **Show all** to list every game, not just the biggest.
  In Big Picture, the card opens a "Free up space" list.
- **Weekly recap**: once a week, a notice with how much you played the week before (Settings › General to turn it off).

Changed and fixed:
- Big Picture's Stats tab is laid out like the desktop one, with the Launchers card.
- The right stick scrolls the Stats tab and a game's page in Big Picture.
- The Stats tab's right column keeps a little space from the scroll bar.

## 1.5.0 (27 Nov 2026)

New:
- **Settings in their own window**, laid out like Big Picture's: sections on the left, cards with on / off switches on the right.
- **Stats** in two columns on wide screens, and a **Launchers** card: how many games each launcher on your PC has (only the
  launchers you have installed).
- The tray menu has **Settings** instead of Open (a click on the icon already opens GameDeck).

Changed and fixed:
- Playtime is now counted for games with anti-cheat (like Where Winds Meet) and for Minecraft: Java Edition.
- Steam games whose folder was deleted no longer show up, and soundtracks get their size.
- Space on disk counts DLC apart from games; the game count leaves DLC out.
- Covers of another shape are centered instead of cut on one side.
- Thin scrollbars in your accent color; menus show the tick on the right; evenly spaced tray menu.
- Long game names fit in "Where did you leave off?".
- Two-column pages keep the right layout after resizing the window.

## 1.4.0 (26 Nov 2026)

New:
- **Where you left off**: after a session, GameDeck asks; the note shows on the game's page and in Continue playing.
- **Game pages**: achievements, size on disk, a play-history calendar, and two columns on wide screens.
- **Stats**: This year in games, and the space your games take. A Largest first sort.
- **Playtime** from Steam, GOG Galaxy and itch.io, and **genres** (with a Genre filter).
- **When the game closes**: go back to GameDeck, sleep or turn off the PC, after a countdown you can cancel.
- **Launch routines** can set the screen's resolution and refresh rate, and can be set up with the controller in Big Picture.
- **DLC and soundtracks** that Steam installs separately stay out of the library (a filter shows them); a game's page lists its own.
- **Big Picture**: a home row of shelves, a status bar (battery, Wi-Fi, Bluetooth, sound), a screen saver, LT / RT to scroll.
- Break reminders, a low-battery warning, a daily backup to a folder you choose, seven accent colors, a Media filter by game.

Changed and fixed:
- Cover art for Riot games. Xbox games such as the Minecraft Launcher start again.
- The same on / off switches everywhere in Big Picture.
- Big Picture opens on the screen the desktop window is on.
- Newer controller support (SDL 2.31): no more false "empty" batteries.
- A daily check for updates while GameDeck runs.
- The desktop Media tab fills its rows.

## 1.3.0 (26 Nov 2026)

New:
- **Media tab** in both modes: every game's screenshots in one place, newest first. Open one, show it in its folder, or go to its game.
- **Now Playing**: during a game started from GameDeck, the controller's Home button brings up Big Picture with Resume and Close game. A banner shows the running game, and its page says Resume instead of Play. A game that doesn't close when asked gets a choice: go back to it, close it anyway, or keep waiting.
- **Smart filters**: Never played, Played under 1 hour and Recently added.
- **Desktop shortcuts** for games (from the game's menu). They start the game through GameDeck, so playtime and launch routines still work.
- **Big Picture settings** redone as a full screen with sections (General, Library, Appearance, Controller, Sound, Screenshots, Quick launch, System), switches and buttons.
- **Open GameDeck in Big Picture mode**, like a console. With "Launch when Windows starts" the PC starts straight into Big Picture.
- **Screenshots with the controller**: add pictures to a game's page and choose the screenshots folder without a mouse.
- **Show in folder** for screenshots.

Changed and fixed:
- Big Picture always opens on the main display.
- A game's page shows only its own Game Bar captures (Portal no longer shows Portal 2's).
- Clean-up: no compiler warnings, less duplicated code.

## 1.2.0 (24 Nov 2026)

- Controller shortcuts: hold Home and press a button for volume, songs, Alt + Tab, the on-screen keyboard or a screenshot, also in games. Their list is in the Power menu.
- A text cursor and Shift / Caps Lock on Big Picture's keyboard.
- Big Picture sound volume.
- Choose where the controller's screenshots are saved.

## 1.1.0 (15 Nov 2026)

- Continue playing (Big Picture and desktop), a weekly summary and Big Picture sounds.
- Add games and write notes with the controller; screenshots on the game page.

## 1.0.18 and earlier (15 Nov 2026)

- 1.0.18: Big Picture has all the desktop filters (Hidden games, Other launcher, categories, saved sort order).
- 1.0.17: fixed-size Big Picture tiles with an even selection ring.
- 1.0.14 to 1.0.16: the mouse wheel scrolls Big Picture panels; a cleaner selection ring at any display scale.
- 1.0.12 and 1.0.13: a purple selection ring on game cards in both modes.
- 1.0.8 to 1.0.11: the mouse pointer hides in Big Picture until the mouse moves; button hints follow the controller or the keyboard; a refresh button on the Stats tab.
- 1.0.7: ratings and notes, swap the A and B buttons, Big Picture opens on the game played last, optional SteamGridDB covers.
- 1.0.6: crash log and error window, safer updates with rollback and release notes, daily backups, Follow Windows theme, Big Picture size, itch.io and Amazon Games.
- 1.0.4 and 1.0.5: a light theme, and Check for updates in Settings.
- 1.0.1 to 1.0.3: faster cover lookups, the mouse in Big Picture, updates that leave no old files behind.
- 1.0.0: the first release.
