# Dolby Vision Bridge — QN91B

A fork of [vetro-dv-bridge](https://github.com/swiezaczek/vetro-dv-bridge) for Samsung QN91B TVs running [Vetro](https://github.com/andrearicci93/vetro).

Tested on QE65QN91BATXXH (65″), Tizen 6.5, firmware T-PTMDEUC-1720.7. Other firmware is not verified.

## What's new in v0.2.0

**Stage 3 — universal native conversion:** Dolby Vision to HDR10+ conversion now works with additional Tizen apps, including Stremio, AquaPlay and Nuvio Native Legacy. Stage 3 extends native conversion beyond the `muse-server` playback path by automatically identifying the active DVDE decoder owner. No stream URL or HTTP proxy is required.

Stage 1 and Stage 2 remain available; Stage 2 remains the default. Select Stage 3 in the DV Bridge dashboard to enable universal conversion.

## Changes from upstream

- Adapted the Stage 2 hook, buffer handling and firmware/driver checks for QN91B. Stage 2 is the default transport.
- Corrected RPU parsing (DM block alignment and L1 validation). The original HDR10+ metadata generation algorithm is retained.
- Separated the Stage 2 controller from the HTTP proxy; the proxy port is 47726.
- Added more target peak options (1700 nits by default for the 65″ model), Polish and English UI, and a separate report section.

- Added Stage 3, extending native conversion beyond the `muse-server` process. It locates the active decoder owner by checking the verified DVDE library mapping and the open decoder device descriptor.
- Stage 3 follows decoder ownership when playback moves between applications, releases the previous hook and uses the existing real-time single-replacement-buffer conversion engine. Firmware and driver fingerprint checks remain mandatory.
- Stage 1 (local HTTP proxy), Stage 2 (native muse-server) and Stage 3 are selectable, mutually exclusive transports. Stop & Restore Stock before changing modes or upgrading. URL probing and diagnostic reports remain separate.

### Stage 3 compatibility

Stage 3 was tested on the specified QN91B with Stremio and AquaPlay (AVPlay-based playback paths) as well as Nuvio Native Legacy (native muse-server playback). It supports different playback engines that use the compatible DVDE decoder. Automatic switching and restoration were verified by runtime reports. Compatibility is not guaranteed for every app, firmware, stream layout or DRM-protected service.

Profile 5 conversion is disabled because it has not been tested on QN91B. P7 MEL, P7 FEL base layer and P8.1 are supported without video re-encoding; FEL residuals are not reconstructed.

## Picture settings

For consistent HDR comparisons, use Film or FILMMAKER MODE, Contrast Enhancer Off and Local Dimming High.

## Installation

Generate the plugin locally with `node pack.cjs` (Linux with Node.js, .NET SDK 8, Python 3, Clang/LLD and GCC or compatible C compiler). Install the generated `.vplugin` from `dist/` through Vetro. No prebuilt plugin is published.

## License

MIT — [LICENSE](LICENSE). Based on the work of the original Vetro Dolby Vision Bridge contributors.
