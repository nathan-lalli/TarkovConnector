# Tarkov Connector

A personal companion app for Escape from Tarkov. Look up an item and it tells you whether to keep it for a task or
the hideout, sell it (and to whom), or leave it.

It runs as a small local web app at <http://localhost:5178>, reachable only from the same PC unless you turn on phone access. Game data comes from the
community-run [tarkov.dev JSON API](https://tarkov.dev/api). PvP, PvE and Seasonal progress are kept separately.

It never touches the game: no memory reading, no network interception, no game login, no simulated input.

## Run it on Windows

Build a self-contained copy (works from Linux too), then copy the `publish` folder to the PC and run `TarkovConnector.App.exe`:

    dotnet publish src/TarkovConnector.App -c Release -r win-x64 --self-contained -o publish

Your progress is saved in `%LOCALAPPDATA%\TarkovConnector`. Set `TARKOV_CONNECTOR_DATA` to use another folder.

## Develop

Needs the .NET 10 SDK.

    dotnet run --project src/TarkovConnector.App
    dotnet test

- `src/TarkovConnector.Core`: game data, needs and sell advice. No UI or Windows dependencies.
- `src/TarkovConnector.App`: local web server and page.

## How advice works

- **Needed now**: tasks you marked as started, tasks whose requirements are all met, and hideout levels you can build next.
- **Maybe now**: many tasks unlock through a hidden counter or trader dialogue that the data doesn't explain. Mark them
  as started when you have them.
- Your stash is set aside for the most available needs first, using the cheapest items that fit. The rest is spare.
- **Selling** compares each trader with the lowest flea market offer minus the listing fee. It doesn't check whether you
  have unlocked a trader.
- Seasonal flea prices are listed in euros and converted at the rate traders pay. The flea market counts as locked in
  Seasonal until you tick "I can sell on the flea market" in Settings.

## Second monitor and phone

The Live tab shows the last item checked on any device, in large type. "Open in its own window" puts it on a second monitor.

For a phone, turn on "Let devices on my home network connect" in Settings and scan the QR code. That opens port 5179 on
the local network. Each device needs the key in the QR code, and you can replace the key to disconnect them all. The
connection isn't encrypted, so only use it on a network you trust.

## Task progress from game logs

In Settings, press "Check logs", review what was found, then import. After that the app follows the logs while it runs
and catches up on anything it missed when it starts. It uses only the newest character in each mode, so an old season's
tasks aren't mixed in. It never un-completes a task and it applies each log entry once, so your own corrections stick.

The logs cover tasks only. Level, traders, hideout and stash still have to be entered by hand.

## Roadmap

1. ~~Game data, needs and sell advice, manual item search~~
2. ~~Task progress from game logs~~
3. Hotkey item scanning for use in raid
4. Stash scanning from screenshots
5. Overlay on top of the game (needs borderless)
