# Temporal Aspect Loom

A Vintage Story mod adding the **Temporal Aspect Loom** -- a craftable Jonas clockwork multiblock that lets players reopen character and class selection (`.charsel`) in Survival mode at the cost of a Temporal Gear and optional **xSkills** temporal drift.

## Features

- **3-Step Lore-Friendly Crafting Chain** (documented in the in-game Survival Handbook):
  1. **Quartz Resonance Shroud** (`temporalaspectloom:resonanceshroud`) -- 16-faceted open-front quartz glass enclosure with brass support rings, a 16-gon brass floor disc, and a closed bronze halo.
  2. **Chronometric Control Pillar** (`temporalaspectloom:chronopillar`) -- bronze Jonas control column with a recessed brass gear receptacle, illuminated rotating dial, and copper Stop/Eject switch.
  3. **Temporal Aspect Loom** (`temporalaspectloom:aspectloom`) -- shapeless final assembly combining the shroud and pillar into a 2x2x1 multiblock.
- **Interactive Clockwork Operation:**
  - Insert a **Temporal Gear** into the pillar to awaken the loom (lights the floor disc, screen, and dial in cyan and spins the gear).
  - Step onto the illuminated disc inside the shroud to open character/class selection.
  - Confirming your changes drains the Temporal Gear into a spent **Rusty Gear** and ejects it in front of the pillar.
  - Pressing the copper **Stop / Eject** button or hitting `Esc` to cancel aborts cleanly, returns your Temporal Gear, and leaves your skills untouched.
- **Optional xSkills / xLib Fork Integration:**
  - When `xLib` / `xSkills` is installed, confirming a timeline weave applies **10% cumulative XP temporal drift** across all skills, allowing skills to de-level.
  - Deducts 1 skill point per level lost, automatically cascades ineligible perks (level, cross-skill, prerequisite, or class requirements), randomly trims perks only if still over budget, refunds points for cascade-invalidated perks, and syncs live to the client HUD.

## Building from Source

This repository uses Anego Studios' official `.NET 10` Vintage Story mod template (`CakeBuild`).

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Vintage Story (`1.22+`).
2. Set the `VINTAGE_STORY` environment variable to your Vintage Story installation folder (defaults to `C:\VintageStory` if unset).
3. Run `./build.ps1` (Windows) or `./build.sh` (Linux/macOS), or run the `CakeBuild` project in JetBrains Rider / Visual Studio.
4. The packaged mod archive is written to `Releases/`.

## Author & License

Created by **BakedRiemannZeta**.

Dedicated to the public domain under **CC0-1.0** (see `LICENSE`). Attribution to the original author is appreciated though not legally required.