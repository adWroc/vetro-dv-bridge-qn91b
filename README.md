# Dolby Vision Bridge — QN91B

A fork of [vetro-dv-bridge](https://github.com/swiezaczek/vetro-dv-bridge) for Samsung QN91B TVs running [Vetro](https://github.com/andrearicci93/vetro).

Tested on QE65QN91BATXXH (65″), Tizen 6.5, firmware T-PTMDEUC-1720.7. Other firmware is not verified.

## Changes from upstream

- Adapted the Stage 2 hook, buffer handling and firmware/driver checks for QN91B. Stage 2 is the default transport.
- Corrected RPU parsing (DM block alignment and L1 validation). The original HDR10+ metadata generation algorithm is retained.
- Separated the Stage 2 controller from the HTTP proxy; the proxy port is 47726.
- Added more target peak options (1700 nits by default for the 65″ model), Polish and English UI, and a separate report section.

Profile 5 conversion is disabled because it has not been tested on QN91B. P7 MEL, P7 FEL base layer and P8.1 are supported without video re-encoding; FEL residuals are not reconstructed.

## Picture settings

For consistent HDR comparisons, use Film or FILMMAKER MODE, Contrast Enhancer Off and Local Dimming High.

## Installation

Generate the plugin locally with `node pack.cjs` (Linux with Node.js, .NET SDK 8, Python 3, Clang/LLD and GCC or compatible C compiler). Install the generated `.vplugin` from `dist/` through Vetro. No prebuilt plugin is published.

## License

MIT — [LICENSE](LICENSE). Based on the work of the original Vetro Dolby Vision Bridge contributors.
