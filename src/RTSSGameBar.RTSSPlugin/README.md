# RTSSGameBar.RTSSPlugin v1.2.0

Minimal x86 RTSS client plugin. Pipe: `\\.\pipe\RTSSGameBar.RTSSPlugin.v8`.

Whitelisted commands: `PING`, `GET_STATE`, `SET_FRAME_LIMIT`, `SET_SYNC_LIMITER`, `SET_LIMITER_ENABLED`, `SET_OSD_VISIBLE`, `SET_OSD_ZOOM`, `SET_OSD_POSITION`, `CLOSE_RTSS`.

## Profiles

Profile-scoped commands accept an optional `profile=<percent-encoded name>` parameter. Omitting it targets the Global profile. Non-empty profile names are validated against RTSS `EnumProfiles` before any write, because `LoadProfile` silently falls back to Global for unknown names.

`GET_STATE` also accepts `hint=<percent-encoded executable>`. The plugin compares the hint against the enumerated profiles and returns `activeHint=<name>` when an exact profile match exists. The hint is advisory only; it never selects the profile that is written to.

Flags (`SET_LIMITER_ENABLED`, `SET_OSD_VISIBLE`) are global RTSS runtime flags, not profile properties, and stay profile-independent by design.

## Fractional frame limits

RTSS stores a frame limit as a `Limit`/`LimitDenominator` pair, exposed through the profile API as `FramerateLimit` and `FramerateLimitDenominator` (for example `59997/1000` for `59.997 FPS`). `GET_STATE` returns both values as `frameLimit` and `frameLimitDenominator`.

`SET_FRAME_LIMIT` accepts `value=<numerator>` and an optional `denominator=<1..1000>`. Omitting the denominator keeps the legacy whole-FPS behavior. The plugin writes the denominator first, then the numerator, saves and updates the profile, reloads it, and verifies the effective ratio so RTSS fraction reduction (for example `60000/1000` becoming `60/1`) is accepted.

`GET_STATE` reports the selected profile's `PositionX`, `PositionY`, `CoordinateSpace`, and the matching semantic position preset when the values match one of RTSS's eight native perimeter positions. `SET_OSD_POSITION` accepts preset indices 0-7 and writes/verifies the native normalized `PositionX` + `PositionY` pair together with `CoordinateSpace=0`.

The plugin intentionally contains no product UI, controller logic, generic property setter, file API, process launcher, installer, or arbitrary privileged command surface.
