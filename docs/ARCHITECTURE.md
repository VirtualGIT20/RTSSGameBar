# Architecture

RTSS Game Bar uses three small runtime components plus an elevation-only setup executable.

## Widget

`RTSSGameBar.Widget` is the UWP Xbox Game Bar UI. It contains the controller-first focus graph, selects which RTSS profile is being edited, and displays/updates that profile's settings (Global by default).

The widget does not access RTSS directly. It communicates with the helper through Widget/Helper protocol v21 on the per-user named pipe `RTSSGameBar.v21`.

Status reconciliation runs every five seconds only while the widget is visible. Returning to a visible state triggers an immediate refresh. Individual features, including OSD position, do not create their own polling loops.

## Helper

`RTSSGameBar.Helper` is a non-elevated x64 full-trust process packaged with the widget. It discovers RTSS, manages the local IPC bridge, starts/closes RTSS when requested, and launches integration maintenance.

The helper normally waits on named pipes when idle. Integration Install/Update/Remove uses the separate setup executable with an explicit `runas` elevation request.

## RTSS integration plugin

`RTSSGameBar.RTSSPlugin` is a Win32/x86 RTSS client plugin installed into RTSS's `Plugins\Client` directory. Its public integration version is 1.2.0 and its wire protocol is v8 on `RTSSGameBar.RTSSPlugin.v8`.

The plugin exposes only a small whitelist of commands for state, profile enumeration, frame limiting, limiter type/state, OSD visibility/size/position, and graceful RTSS close. It has no generic property setter, installer, process launcher, or general-purpose file API.

## Profiles

RTSS does not expose a public API for "which profile is currently applied to the hooked 3D application". The plugin therefore returns two separate pieces of information:

- `profile`: the profile that was explicitly requested by the widget (validated against `EnumProfiles`), with Global fallback.
- `activeHint`: an advisory match between the enumerated profile names and the executable that most likely owns the game window. Matching is name-based only, so a profile renamed in RTSS produces no hint, and neither does an application whose window belongs to a helper process that RTSS does not hook (for example the Steam client UI, owned by `steamwebhelper.exe`).

The hint is resolved by the helper only during an on-demand status read, never from a background timer or watcher. When the most likely game executable matches an enumerated profile name, the widget preselects it; a manual selection always wins until the running game changes. When the executable is resolved but RTSS has no matching profile, the widget falls back to Global. The helper distinguishes three outcomes: a resolved executable (with or without a matching profile), no game candidate after inspecting the foreground and visible windows, and a failed foreground inspection. Only the last one keeps the last resolved hint (for example a full-screen exclusive game while Game Bar is open); a closed game is a "no game candidate" result and therefore clears the hint and falls back to Global. Write responses carry the same hint instead of clearing it.

Profile-scoped mutations are written to the selected profile only; the limiter-enabled and OSD-visible bits remain global RTSS runtime flags because RTSS does not expose them as profile properties.

## Frame limit

RTSS stores a frame limit as a `Limit`/`LimitDenominator` pair and exposes it through the profile API as `FramerateLimit`/`FramerateLimitDenominator` (for example `59997/1000` for `59.997 FPS`). The plugin returns both values in `GET_STATE` as `frameLimit` and `frameLimitDenominator`; the helper computes the decimal FPS.

The widget keeps the main slider as a normal integer slider (1 FPS step). The `Fine step` toggle switches it to a 0.001 FPS step without changing the current value, so a controller can still move in whole FPS and then adjust thousandths. When the fine step is off, a fractional value moves to the adjacent whole FPS (59.997 plus Right becomes 60, not 61). On write, the helper converts the requested FPS to thousandths, reduces the fraction by GCD (`60.0` becomes `60/1`, `59.997` becomes `59997/1000`), and sends the numerator and denominator to the plugin. The plugin writes the denominator first, then the numerator, saves and updates the profile, reloads it, and verifies the effective ratio so RTSS fraction reduction is accepted.

OSD position uses RTSS's native normalized coordinates with `CoordinateSpace=0`:

- Top left: `(+1,+1)`
- Top center: `(0,+1)`
- Top right: `(-1,+1)`
- Middle left: `(+1,0)`
- Middle right: `(-1,0)`
- Bottom left: `(+1,-1)`
- Bottom center: `(0,-1)`
- Bottom right: `(-1,-1)`

The normal state request also reads the native RTSS position and resolves it back to a semantic preset, so changes made directly in RTSS are reflected by the widget without a second polling mechanism.

## Setup

`RTSSGameBar.Setup` is a native x64 Win32 executable with `requireAdministrator`. It runs only for explicit Integration Install/Update/Remove actions and copies or removes `RTSSGameBarPlugin.dll` in the RTSS installation directory. The native implementation intentionally keeps the existing Helper/Setup command-line and exit-code contract while avoiding a .NET Framework/CLR bootstrap dependency in the elevated packaged process. RTSS restart is delegated back to the normal helper.

## Focus/input principles

The UI uses a status-aware vertical XYFocus graph built from enabled/visible controls. It does not use custom Gamepad B handling, global PreviewKeyDown interception, GettingFocus redirects, `TryMoveFocus`, or controller-entry debounce.

Game Bar's spatial ingress target is not reproducible across widget shows, so the widget sets it explicitly once per show: the frame limiter receives programmatic focus (the profile is detected automatically), while the profile selector remains one Up away in the XY chain. Entry focus is only queued when the widget transitions to visible, never on periodic refreshes.

Both sliders disable focus engagement, so Left/Right adjusts the value as soon as the slider has focus instead of requiring A first. The layout is vertical, so Up/Down still moves focus away from the slider.

When integration Install/Update is blocking normal controls, Refresh is removed from controller/tab focus and Integration self-links only downward. This makes a duplicate downward ingress harmless while leaving upward navigation native so focus can exit the widget.
