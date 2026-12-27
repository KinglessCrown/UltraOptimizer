# UltraOptimizer

**UltraOptimizer** is a client-side performance and rendering optimization mod for **tModLoader (1.4.4 / .NET 8)** built to keep heavily modded Terraria smooth and playable across **Android, iOS, and PC**.

## What It Does

- **Smart Device & Hardware Profiles:** Automatically adapts to your device (phone, handheld, or PC) based on your GPU, CPU, RAM, and graphics renderer — staying completely clean on high-end machines while stepping in automatically when FPS drops or boss fights get intense.
- **Full Player Control:** Every optimization can be toggled live in Mod Config or via chat commands without restarting your world, and your manual choices are always respected.
- **Boss & Combat FPS Protection:** Reduces particle storms, redundant projectile afterimages, excessive off-screen lighting/sound spam, and visual clutter during bullet-hell fights while keeping boss telegraphs and important gameplay visuals clear.
- **Heavy Modpack Friendly:** Built-in, zero-dependency optimizations for popular large content mods (such as Calamity, Infernum, Calamity Overhaul, Wrath of the Gods, Fargo's Souls, Luminance, Starlight River, Redemption, and more). Optimizations for mods you don't use stay completely unloaded with zero overhead.
- **Launcher & Multiplayer Safe:** 100% client-side — never touches items, crafting recipes, worlds, or save files, and cooperates smoothly with **tML Pocket Launcher (`MobilePerfSuite`)** and multiplayer servers.

## Installation

1. Download the latest `UltraOptimizer.tmod` from the [Releases](https://github.com/KinglessCrown/UltraOptimizer/releases) page.
2. Place it in your tModLoader `Mods` folder.
3. Enable **UltraOptimizer** in the in-game Mods menu and reload.

## Quick In-Game Commands

You can adjust settings live at any time using `/uo` (or `/ou`):

- `/uo help` — View all available commands
- `/uo status` — Check live FPS, active profile, hardware detection, and current settings
- `/uo profile <auto|vanilla|bossboost|mobile|low|max|pc>` — Switch performance profile on the fly
- `/uo particles` — Adjust particle density
- `/uo light` — Change lighting mode live (restores your original lighting on exit)

For permanent settings, open **Mod Configuration → UltraOptimizer Settings** in-game.
