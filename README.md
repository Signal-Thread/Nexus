# Nexus

The code shared by Signal & Thread's two companion apps, [EDNexus](https://github.com/Signal-Thread/EDNexus) (Elite
Dangerous) and [OrbitOS](https://github.com/Signal-Thread/OrbitOS) (Star Citizen). It knows neither game.

| Path | What it is |
|---|---|
| `src/Nexus.Core` | No UI: settings and secret storage, updates, failure reporting and scrubbing, Discord client, voice, keybind backup, radio, the dashboard layout model |
| `src/Nexus.UI` | Avalonia: palettes, the card system and workspace tabs, dialogs and consent windows, crash reporting and usage statistics, shell services |
| `src/Shared/LibraryFaults.cs` | Compiled into the apps' game libraries, which can't reference `Nexus.Core`, so they can report failures |
| `src/CrashReporting.targets` | Sentry build settings, imported by each app's project |

## How the apps use it

Each app has this repository as a git submodule at `external/Nexus`, pinned to a commit, and references the projects in it.
There is no NuGet package: this is the inside of two apps, not a public API, and has no compatibility promise.

To change something here:

1. Edit it in an app's `external/Nexus` so you can try it there, and open a PR in this repository.
2. After the merge, move the pin in each app that should have it and commit that with any change the app needs:

   ```sh
   git submodule update --remote external/Nexus
   git add external/Nexus
   ```

A change reaches an app only when its pin moves, so an app is never broken by a change made for the other.

## Build and test

Requires the .NET 10 SDK.

```sh
dotnet build Nexus.slnx
dotnet test --solution Nexus.slnx
```

Rules for changes are in [AGENTS.md](AGENTS.md). Licence: [MIT](LICENSE). The bundled font, Barlow Semi Condensed, is under the
OFL 1.1 (`src/Nexus.UI/Assets/Fonts`).
