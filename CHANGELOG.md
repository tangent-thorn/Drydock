# Changelog

What changed in each release. The section for a version is what shows in
the plugin installer when you update.

## 1.5.0

- Collapse all at the top of Fleet folds every FC in one click. Click it
  again (it says Expand all then) to open them back up.
- Back only next to it hides everything still out, so you just see the
  subs waiting on you. It stays ticked until you untick it.

## 1.4.0

- Settings is split into sections you can fold: General, Warnings,
  Levelling, Upkeep and Projection. Only General is open at first.
- Search box at the top of settings. Type "kit" or "fuel" and you only
  see the settings that have to do with it.
- Pick an accent colour in General. It follows your Dalamud theme by
  default, or there's blue, teal, green, gold, orange, rose and violet.

## 1.3.0

- What's new at the bottom of the sidebar shows what changed in each
  update. After an update it gets a little dot until you open it, no
  popup.
- /drydock what's new opens it too.

## 1.2.2

- New sidebar instead of the tab row, with a short line at the top of each
  page saying what it's for. The window opens bigger (940x600).
- FC Points and Restock keep the names readable: the name column stays
  put and the table scrolls sideways when it doesn't fit.
- /drydock <page> opens straight to that page, like /drydock salvage or
  /drydock fc points.
- Privacy mode in settings swaps every character, world, FC and sub name
  for a stand-in, for screenshots and streaming. Your saved history keeps
  the real names.
- If AutoRetainer's exclude list is the reason nothing counts, Drydock
  says so now.
- Works on Linux and the Steam Deck. It wouldn't load there before.

## 1.2.1

- The top line on FC Points now counts the tanks you have on hand, so it
  tells you which FC actually runs out first instead of whichever has the
  fewest credits.
- Hover the Characters column on FC Points to see the full list when it
  gets cut off.

## 1.2.0

- New Restock tab. Per character it shows how many ceruleum tanks and
  repair kits to buy so its subs last 30 days, with what the kits cost in
  gil and a total at the bottom. The character running out first is at
  the top. Change the 30 under Upkeep in settings.

## 1.1.0

- New FC Points tab. One row per FC with its credits, how many ceruleum
  tanks they'll buy, and how many days that lasts on what that FC's subs
  burn now.
- It also shows the tanks you already have on hand and the days with
  those added in, and the top line tells you which FC runs out first.

## 1.0.13

- History bug fixed with AutoRetainer exclusion
- Excluded sub mats bug fixed with AutoRetainer exclusion

## 1.0.12

- AutoRetainer no longer has to write to a file for it to load in Drydock,
  new IPC call that grabs if a character is excluded on next refresh.

## 1.0.11

- A character you've excluded from deployables in AutoRetainer is now left
  out of everything sub related in Drydock, its gil still counts on the Gil
  tab. It stays listed on Tracking greyed out, and turning the setting back
  off in AutoRetainer brings it back.

## 1.0.10

- The Projection chart has a faint second line for the best case, where
  every levelling sub starts farming on its best date instead of its worst.
  Hover the chart to see both. Everything else on the tab still goes off
  the worst case.

## 1.0.9

- The tables on Gil, Salvage, Levelling and Tracking have a Copy button
  now, it copies the table the way it's sorted so you can paste it straight
  into a spreadsheet. Numbers come out as plain numbers so you can add them
  up.
- Reworded the plugin description in the installer.

## 1.0.8

- If an Allagan Tools update changes what inventories.csv's columns mean,
  salvage now shows as unavailable with the reason instead of as wrong
  numbers.
- Only the recent part of Submarine Tracker's loot is read in full; the
  lifetime counters come from the database itself. Refreshes stay fast
  however old the database grows, and nothing visible changes.
- Days silent no longer shows -1 when a voyage is filed under tomorrow's
  day.
- An FC header no longer shows another same-named character's "sent today".
- Column sorting reuses its order between frames instead of resorting
  every frame.

## 1.0.7

- Click a column header to sort the tables on Gil, Salvage (per character),
  Levelling and Tracking. Click again to flip it, a third time to go back.

## 1.0.6

- What changed in an update now shows in the plugin installer.
- Settings are saved before Drydock stops reading when the plugin unloads.

## 1.0.5

- Early subs that would take forever on their current route get a typical
  levelling range instead (marked *), from 68 real subs levelled from rank 1.
- FCs Submarine Tracker remembers for a character who has since moved FC are
  left out.

## 1.0.4

- The milestone step on the Overview and Projection is a setting (250M by
  default).

## 1.0.3

- Settings grouped under headings, and a cog in the window's title bar.

## 1.0.2

- Setup and the installer show AutoRetainer's repo URL.

## 1.0.1

- Sharper big numbers on the Overview.

## 1.0.0

- First public release.
