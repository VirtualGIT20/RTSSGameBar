# Testing

## Public v1.0.4 smoke test

1. Remove any old `VirtualGIT20.RTSSGameBar.POC` package so only the public widget is present.
2. Build/sign/install package `1.0.4.0` with a certificate whose Subject is `CN=VirtualGIT20`.
3. Open Xbox Game Bar and confirm the widget appears as `RTSS Game Bar`.
4. If the previously installed RTSS plugin is an older build, confirm Integration shows `Update`, perform the update, and confirm the plugin reports v1.2.0 afterward.
5. Verify controller navigation through Profile, Frame limiter, Fine step, Preset, Limiter type, Limiter, Overlay, OSD size, OSD position, RTSS, Integration, and Refresh. Confirm every show lands on Frame limiter (never on Profile) and that the Profile selector is reachable with Up from Frame limiter; selecting another profile loads that profile's values.
6. In Install/Update-required state, confirm repeated Down stays on Integration while Up can exit the widget.
7. Verify native B/Back closes/exits according to Xbox Game Bar behavior.
8. Test all frame-limit presets and arbitrary slider values.
9. Set a fractional limit directly in RTSS (for example `59.997`), reopen or refresh the widget, and confirm it shows `59.997 FPS` instead of `1000`. Enable `Fine step`, move the slider by 0.001, and confirm `Profiles\Global` (or the selected profile) stores `Limit=59997` and `LimitDenominator=1000` or an equivalent reduced fraction. Disable `Fine step` and confirm the slider returns to whole-FPS steps without changing the value.
10. Test all eight OSD positions and change position directly in RTSS; while the widget is visible it should reconcile on the next normal refresh.
11. Hide the widget and confirm there is no periodic RTSS state polling; show it again and confirm immediate reconciliation.
12. Test RTSS start/close and integration Install/Update/Remove. For each integration action, confirm `%LOCALAPPDATA%\RTSSGameBar\setup.log` reaches `Setup started`, completes the requested file operation, and exits with code 0.
13. On Windows 11 25H2 build 26200.9168 or newer, repeat at least one Integration Update plus Remove/Install cycle and confirm the native `RTSSGameBar.Setup.exe` returns promptly with no lingering setup process. This specifically guards the packaged/elevated .NET Framework bootstrap regression reproduced on 26200.8973 and 26200.9168.
14. Repeatedly close/reopen Game Bar and the widget. If an older `RTSSGameBar.Widget.exe` process remains alive, confirm a replacement Widget still connects and refreshes status instead of reporting an 8-second IPC timeout.
15. Exercise hide/show and Game Bar view teardown/recreation; confirm no `InvalidComObjectException` (`0x80131527`) or `Widget initialization failed` message is produced.
16. During successful operation, confirm the targeted diagnostic files do not receive per-request success traffic; they should only be created/updated for IPC failures/timeouts or lifecycle exceptions.
17. Before package uninstall, test Integration -> Remove and confirm the RTSS plugin file is removed.
18. Start a game that has an RTSS profile, confirm the widget detects and selects it, then close the game and refresh: the widget must fall back to Global and stop showing the closed game's profile.
19. Drag the Frame limiter and OSD size sliders, close Game Bar while the value is still changing, and confirm no floating value tooltip remains on screen.

## Static validation

Run from the repository root:

```powershell
python scripts\static_check.py
```

The checker validates package identity/version, XML syntax, protocol constants, controller/navigation invariants, OSD mapping, limiter presets, lightweight polling, signing/release scripts, and key integration constraints.
