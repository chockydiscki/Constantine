# Constantine

A [Dalamud](https://github.com/goatcorp/Dalamud) plugin for Final Fantasy
XIV that ticks off your progress, like duties, quests and collectibles, on
[FFXIV Dungeon Tracker](https://www.basicff14dungeontracker.quest).

## Installation

Constantine is not in Dalamud's main plugin list; add its repository once:

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste:
   `https://raw.githubusercontent.com/chockydiscki/Constantine/main/repo.json`
3. Click **+**, make sure **Enabled** is ticked, then **Save and Close**.
4. Type `/xlplugins`, search for **Constantine**, and click **Install**.

## Usage

1. Create an account on
   [FFXIV Dungeon Tracker](https://www.basicff14dungeontracker.quest).
2. Go to your **Account** page.
3. Open the **step-by-step setup guide** and follow it.

## What it sends

The plugin sends your own character's progress, like duties, quests and
collectibles, your character's name and home world, and a SHA-256 hash of
your character's internal game ID, made by the plugin, so alts can be told
apart. It sends them only to FFXIV Dungeon Tracker.

The sync token is separate from your website login and only works for
syncing. You can revoke it on your Account page at any moment.

## Licence

[GNU Affero General Public License v3.0](LICENSE).

FINAL FANTASY is a registered trademark of Square Enix Holdings Co., Ltd.
FINAL FANTASY XIV © SQUARE ENIX. Constantine is a fan-made plugin, not
affiliated with or endorsed by Square Enix.
