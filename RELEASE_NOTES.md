# RTSS Game Bar v1.0.4

Maintenance release adding fractional frame limits on top of the v1.0.3 profile support.

Highlights:

- Frame limits such as `59.997 FPS` are now displayed correctly instead of being clamped to `1000`. The widget reads RTSS `FramerateLimit`/`FramerateLimitDenominator` and writes the same numerator/denominator pair.
- A `Fine step` toggle switches the frame limiter slider between the normal 1 FPS step and a 0.001 FPS step. The main slider keeps its familiar integer behavior by default, and a fractional value moves to the adjacent whole FPS instead of rounding up past it.
- The helper normalizes requested FPS to thousandths and reduces the fraction, so whole values stay compact (`60/1`) while fractional values are preserved (`59997/1000`).
- Frame-limit presets still select whole FPS values and clear any fractional part.
- Controller polish: the frame limiter and OSD size sliders adjust with Left/Right as soon as they have focus, and the `Limiter`, `Overlay`, and `Fine step` switches are vertically centered with their labels.
- Widget/Helper IPC is now protocol v21 (`RTSSGameBar.v21`).
- RTSS plugin IPC is now protocol v8 (`RTSSGameBar.RTSSPlugin.v8`) and the bundled plugin is v1.2.0. Update the integration from the widget after upgrading: the previous plugin is not compatible with this widget.
- RTSS profile awareness, the on-demand foreground hint, and the Global fallback from v1.0.3 are unchanged.
- The native x64 integration Setup and the Xbox Game Bar lifecycle hardening from v1.0.2 are unchanged.

RTSS is required and is not bundled. RTSS Game Bar is an independent third-party project.

For self-signed GitHub sideload builds, import the supplied public `RTSSGameBar-Signing.cer` into `LocalMachine\TrustedPeople` before installing the signed app package. The private PFX is never distributed.
