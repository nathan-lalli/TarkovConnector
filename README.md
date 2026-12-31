# Tarkov Connector

A personal companion app for Escape from Tarkov. Look up an item and it tells you whether to keep it for a task or
the hideout, sell it (and to whom), or leave it.

It runs as a small local web app at <http://localhost:5178>, reachable only from the same PC unless you turn on phone access. Game data comes from the
community-run [tarkov.dev JSON API](https://tarkov.dev/api). PvP, PvE and Seasonal progress are kept separately.

It never touches the game: the only things it uses are log files and ordinary screenshots. No memory reading, no network interception, no game login, no simulated input.

## Run it on Windows

Download `TarkovConnector-windows.zip` from the [Releases page](https://github.com/nathan-lalli/TarkovConnector/releases), extract it and run
`TarkovConnector.exe`. To update, close the app and replace the folder.

To publish a release, push a version tag such as `v0.1.0`. GitHub builds, tests and uploads it. A tag with a dash, such as
`v0.2.0-test.1`, becomes a pre-release.

Or build a self-contained copy yourself (works from Linux too):

    dotnet publish src/TarkovConnector.App -c Release -r win-x64 --self-contained -o publish

Your progress is saved in `%LOCALAPPDATA%\TarkovConnector`. Set `TARKOV_CONNECTOR_DATA` to use another folder.

## Develop

Needs the .NET 10 SDK.

    dotnet run --project src/TarkovConnector.App
    dotnet test

- `src/TarkovConnector.Core`: game data, needs and sell advice. No UI or Windows dependencies.
- `src/TarkovConnector.Vision`: recognises items in a screenshot. Runs anywhere.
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

## Story

The Story tab has the ten story chapters. tarkov.dev and the game's logs don't cover them, so you tick the steps yourself.
"Done up to here" marks a step and everything before it.

- Items a chapter needs are set aside like task items, and show up in Hand-ins, scans and the overlay.
- Steps that depend on a choice only count once you tick "This applies to me".
- Pure quest items you pick up along the way aren't tracked, and neither are money or vague hand-ins such as "any electronics".
- A chapter that isn't started or finished yet counts as needed later. Mark the ones you have finished, or their items stay set aside.

The steps in `src/TarkovConnector.Core/Resources/story.json` are adapted from the
[Escape from Tarkov Wiki](https://escapefromtarkov.fandom.com/wiki/Story_chapters) and are licensed CC BY-NC-SA, like the wiki.

## Scan items in the game

Turn on "Scan with a key" in Settings, in the mode you play, and run the game in borderless. The first time it downloads
about 50 MB of item pictures. Then point at an item in your stash or a container and press the key (F8 unless you change
it). The Live tab shows the answer, followed by the other items it recognises nearby, most useful first.

If the game's tooltip covers the item, move the mouse off it after pressing the key. For three seconds the app looks at the
same spot again whenever the mouse moves, so the tooltip is out of the way.

Pressing the key takes a Windows screenshot, or a few if the first isn't clear. They are compared with tarkov.dev's pictures on your PC
and then thrown away. Battlestate Games hasn't approved tools that read the screen, so using it is at your own risk.

### Fill in your stash

1. In the game, open your stash and click Search. Leave the name empty and include items inside containers.
2. Rest the mouse on the page arrows and press the key. The Live tab confirms the page.
3. Go through every page the same way. Reading a page twice doesn't count it twice.
4. In the Stash tab, name anything the app wasn't sure about, then save. This replaces your list unless you choose to keep the rest.

Money isn't counted. Guns are recognised by name, whatever is attached to them, and priced as the bare gun.

### What it gets wrong

It says so when it isn't sure. Known weak spots: locked (hatched) items, items turned sideways with long names, and items
whose picture on tarkov.dev differs from the game, such as Pile of meds. Prices are for the bare item: a weapon's
attachments and remaining uses aren't read.

## Overlay in the game

After a scan, a small box in a corner of the game shows whether to keep or sell the item, why, and what it's worth. It
fades after a few seconds. Choose the corner and the time in Settings, or turn it off there. When it's off, nothing is
drawn on your screen and the Live tab still works.

It is an ordinary Windows window on top of the borderless game. It doesn't touch the game, clicks go through it, and it only
exists while an answer is showing. Battlestate Games hasn't approved overlays either, so using it is at your own risk.

## Hand-ins and Sell

Both lists work from your saved stash. While one is open it updates by itself after a scan, a saved stash scan, a task
change or new prices. Scanning a single item shows it at the top of the list. It isn't added to your stash unless you
press "Add 1 to stash", because the app can't tell whether it was already counted.

- **Hand-ins** covers started and available tasks: what you can hand in now, what to take into raid, and what is still
  missing. "Handed in" records the progress and takes the items out of your stash list.
- **Sell** groups spare items by who pays the most. Only loot is included at first. Tick the other kinds to sell them
  too, or press "Always keep" for a single item. "Sold" takes the items out of your stash list.
  Fence is listed at ₽0 for items he accepts but doesn't pay for.

Things sold or handed in without pressing those buttons stay in the list until the next stash scan.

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
3. ~~Hotkey item scanning for use in raid~~
4. ~~Stash scanning~~
5. ~~Overlay on top of the game (needs borderless)~~
