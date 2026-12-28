# AGENTS.md

Operating guide for humans and AI agents working on **Nexus**, the code EDNexus and OrbitOS share. [README.md](README.md) says what is
here and how a change reaches the apps.

## Rules

1. **No game code.** Nothing here may reference `EDNexus.*`, `OrbitOS.*`, `SignalThread.*` or `StarCitizen.*`, and `Nexus.Core` may not reference
   Avalonia (architecture tests enforce it). An app passes in what is its own: `AppIdentity`, licence list, keybind sources, modes.
2. **Both apps.** Before a breaking change, look at how both use it. Each needs a matching change when its pin moves.
3. **OrbitOS is under the Star Citizen Developer Terms.** Nothing here may send or log what an app reads from its game on its own. Crash
   reports, usage statistics, Discord, the online voices (`VoiceEngine.Edge`) and lookups stay opt-in.
4. **No hardcoded colors.** Every color comes from `src/Nexus.UI/Themes/Palettes`; a new key goes into both palettes.
5. **No silent failures.** A `catch` that carries on calls `Failures.Report("Area: step", ex)`. The area text is constant and free of user data. Start
   background work with `.Forget(...)`, never `_ =`.
6. **Cross-platform.** OS-specific code sits behind an interface with a no-op fallback.
7. Warnings are errors. Nullable enabled, file-scoped namespaces, XML docs on public types.

An older `#NNN` in a comment is a [Signal-Thread/EDNexus](https://github.com/Signal-Thread/EDNexus/issues) issue: this code lived there until 2026-12-25.
