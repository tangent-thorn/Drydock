# Drydock

An in-game dashboard for your FFXIV submarines. It started from the giant
spreadsheets a lot of people with big fleets end up keeping, so Drydock
pulls the data the other plugins already have and puts it in one window
you can actually read.

Everything stays on your PC. No network calls, no telemetry.

![Overview](docs/overview.png)

## What's in it

- **Overview**: salvage today, who's farming and back, your next
  milestone, what's coming back in the next 24 hours, and who's low on
  ceruleum or kits.
- **Fleet**: every sub by FC, with rank, route and a countdown.
  Collapse every FC in one click, or tick Back only to see just the subs
  that are back.
- **FC Points**: each FC's credits and how many days of ceruleum they buy.
- **Restock**: tanks and kits each character needs so its subs last 30 days.
- **Levelling**: subs not on a gil route yet and roughly when they get
  there, off their real parts, route and how often you resend.
- **Salvage**: daily averages, a 90 day chart, net after fuel and kits,
  and real gil per voyage against what the route should make.
- **Gil**: gil across characters and retainers plus unsold salvage.
- **History**: one row a day, charted against what the model expected.
- **Projection**: where your gil is headed over the next year.
- **Tracking**: what it reads per character. Untick one to leave it out.

Most tables have a Copy button for spreadsheets, and there's a server info
bar entry like "Subs 3 back, next in 1h 12m".

A sub counts as farming when it's on a gil route (OJ, MOJ, ROJ, JOZ, MROJ,
MOJZ, JORZ, MROJZ, RZVOJ, MRVOJ), whatever its rank.

## Screenshots

Taken with privacy mode on, so the names are stand-ins.

| | |
|---|---|
| ![Fleet](docs/fleet.png) | ![Salvage](docs/salvage.png) |
| ![Gil](docs/gil.png) | ![Projection](docs/projection.png) |

## Install

In Dalamud go to Settings > Experimental > Custom Plugin Repositories and
add

    https://raw.githubusercontent.com/tangent-thorn/Drydock/main/repo.json

then install Drydock from /xlplugins.

## What you need

- AutoRetainer, from the Puni.sh repo (https://love.puni.sh/ment.json). Required.
- Submarine Tracker. Required.
- Allagan Tools is optional. It adds the salvage you haven't sold yet.

Repair kit prices come from what you pay on the market board. If you had
CashFlow, Drydock brings its kit purchases and gil history over once.

`/drydock setup` tells you what's missing.

## Commands

`/drydock` opens it, `/drydock fleet` (or any page's name) opens it on that
page. There's also `/drydock setup`, `/drydock refresh`, `/drydock config`
and `/drydock what's new`, which shows the changelog. That's also at the
bottom of the sidebar, with a dot after an update until you've looked.

Privacy mode in settings swaps every character, FC, world and sub name for
a stand-in, handy for screenshots or streaming. Settings has a search box
at the top, and you can pick an accent colour there too if you don't want
your Dalamud theme's.

## License

AGPL-3.0.
