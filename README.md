# Dolby Vision Bridge — QN91B

A fork of [vetro-dv-bridge](https://github.com/swiezaczek/vetro-dv-bridge) for Samsung QN91B TVs running [Vetro](https://github.com/andrearicci93/vetro).

Tested on QE65QN91BATXXH (65″), Tizen 6.5, firmware T-PTMDEUC-1720.7. Other firmware is not verified.

## What's new in v0.2.0

**Stage 3 — universal native conversion:** Dolby Vision to HDR10+ conversion now works with additional Tizen apps, including Stremio, AquaPlay and Nuvio Native Legacy. Stage 3 extends native conversion beyond the `muse-server` playback path by automatically identifying the active DVDE decoder owner. No stream URL or HTTP proxy is required.

Stage 1 and Stage 2 remain available; Stage 2 remains the default. Select Stage 3 in the DV Bridge dashboard to enable universal conversion.

## Changes from upstream

- Adapted the Stage 2 hook, buffer layout and firmware/driver verification to the QN91B DVDE decoder and Tizen 6.5.
- Strengthened native buffer validation and reuse checks, added a dedicated monitor with watchdog, and preserved incoming HDR10+ metadata by passing through buffers that already contain it.
- Corrected RPU parsing, including DM block alignment, signal full-range flag parsing and L1 validation.
- Separated the native controller from the HTTP proxy and changed the proxy/helper ports to 47726/47727.
- Added Stage 3, extending native conversion beyond the `muse-server` process. It identifies the active decoder owner by the verified DVDE library mapping and open decoder device descriptor, and restores the previous hook before attaching to a new decoder owner.
- Made Stage 2 the default transport and added mutually exclusive selection of Stage 1, Stage 2 and Stage 3. Use Stop & Restore Stock before changing modes or upgrading.
- Expanded the target peak options to 400–2000 nits (1700 nits by default for the 65″ model), added Polish and English UI, and separated diagnostic reports from URL probing.
- Updated helper packaging for Vetro's asset size limits and added native ARM, RPU regression and integration tests.

### Stage 3 compatibility

Stage 3 was tested on the specified QN91B with Stremio and AquaPlay (AVPlay-based playback paths) as well as Nuvio Native Legacy (native muse-server playback). It supports different playback engines that use the compatible DVDE decoder. Automatic switching and restoration were verified by runtime reports. Compatibility is not guaranteed for every app, firmware, stream layout or DRM-protected service.

Profile 5 conversion is disabled because it has not been tested on QN91B. P7 MEL, P7 FEL base layer and P8.1 are supported without video re-encoding; FEL residuals are not reconstructed.

## Picture settings

For consistent HDR comparisons, use Film or FILMMAKER MODE, Contrast Enhancer Off and Local Dimming High.

## Installation

Generate the plugin locally with `node pack.cjs` (Linux with Node.js, .NET SDK 8, Python 3, Clang/LLD and GCC or compatible C compiler). Install the generated `.vplugin` from `dist/` through Vetro. No prebuilt plugin is published.

## License

MIT — [LICENSE](LICENSE). Based on the work of the original Vetro Dolby Vision Bridge contributors.
