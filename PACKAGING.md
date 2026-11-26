# Packaging and giving PopCoop to a friend

## Build the package

```powershell
powershell -ExecutionPolicy Bypass -File build-release.ps1 -Version 0.1.0
```

Output: `release\PopCoop-0.1.0.zip` (self-contained launcher, no .NET install needed).

A smaller zip that requires the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
on the friend's PC:

```powershell
powershell -ExecutionPolicy Bypass -File build-release.ps1 -Version 0.1.0 -FrameworkDependent
```

The packaging script expects the BepInEx **6.0.0-pre.2** zip under `toolsepinex-pre2\`
(the `tools\` folder is not tracked). Download it from the BepInEx releases before packaging.

## What is inside

| Path | What it is |
|---|---|
| `PopCoop.Launcher.exe` | The launcher **and installer** (self-contained; no .NET install needed) |
| `steam_api64.dll` / `steam_appid.txt` | Valve's flat-API client DLL and AppID **480** (Spacewar), for the Steam relay |
| `payload\bepinex\BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip` | The exact BepInEx pin; installed only if missing |
| `payload\plugin\PopCoop.*.dll` | Loader, Core, Net and Bridge |
| `manifest.json` | Version, build date and the tested game executable hash |
| `README.txt` | Quickstart for the friend |

The package contains **no game files** and **no game artwork**. The friend must own
Prince of Persia: The Lost Crown, build `1.4.3+TU16.421692.3046900` (the launcher warns if the
exe hash differs; the mod's handshake is the real gate).

BepInEx is LGPL-2.1; its license and changelog are inside the bundled zip.

## Friend setup (no terminal)

1. Close the game.
2. Extract the zip anywhere.
3. Run **`PopCoop.Launcher.exe`**.
4. Browse to the folder containing `TheLostCrown.exe`, press **Set up and continue**.
   The launcher extracts BepInEx, copies the plugin and writes the required config itself.
5. Choose **Host** or **Join**, then press **Play**.

Uninstall: delete `BepInEx\plugins\PopCoop` from the game folder (BepInEx and saves are left
in place). `install.ps1` remains in the repo for developers who prefer a CLI.

## Across town

**Steam relay:** both players sign in to Steam, tick **Use Steam**, host presses **Play** and
invites the friend (or shares the lobby id); the joiner accepts/pastes it and presses **Play**.
Traffic goes through Valve's relay, so no IPs or port forwarding are needed. Both players appear as
"playing Spacewar" (AppID 480), which is expected.

Fallbacks: **Tailscale** or **ZeroTier** (use the host's virtual address), or port forwarding
(UDP 27015 + TCP 27016). Save transfer is TCP and is not carried by the Steam relay.
