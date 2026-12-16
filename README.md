# vetro-dv-bridge

100% on-TV, RAM-only Dolby Vision bridge shard for Samsung Tizen 9 (PontusM / QE65S90C) under Vetro.

## Modular Architecture

- **Module TOP 1 (Active MVP — Zero Video Re-encoding):**
  - Parses real binary Dolby Vision RPU (`UNSPEC62` — Profile 8.1, Profile 7 MEL & Profile 7 FEL Base Layer) in real time.
  - Evaluates L1 (`min/avg/max PQ`) + L2/L8 creative trim passes + L6 mastering data into a strictly monotonic 9-anchor degree-10 Bernstein Bezier curve (`SMPTE ST 2094-40` HDR10+ `PREFIX_SEI`), calibrated to target display peak (`400 / 600 / 1000 / 1300` nits) with shot-level caching.
  - Rewrites MKV (Matroska EBML) and MP4/fMP4 streams on-the-fly with zero video re-encoding, strips `UNSPEC62`/`UNSPEC63` and `dvcC`/`dvvC` markers (`dvh1 -> hvc1`), preserves all audio (TrueHD, DTS-HD MA, E-AC-3, AC-3, Opus, FLAC) and subtitle tracks bit-exact, and supports `?start=` keyframe seeking + HTTP `Range` (`206 Partial Content`).
  - Zero overhead at idle: helper runs on-demand via `systemd-run --collect` (`vetro-dv-bridge.service` in `/tmp/vetro-dv-bridge`) and exits automatically after `idleTimeoutSec` (0 MB RAM / 0% CPU in idle).
- **Stage 2 Seam (`IDvMuseVideoHook` — Reserved):** Clean interface for future Layer-0A `GstPadProbe` on `h265parse:src` (`stream-format=hvc1`), strictly isolated from `vetro-audio-bridge` (`mmpcmsink` / audio decoders).
- **Module TOP 2 Seam (`IP5PqCorrectionEngine` — Reserved):** Clean interface for future Profile 5 (`IPTPQc2`) hardware PQ correction (`DE_XVYCC` signed Q3.13 + `WCR_MAIN` 17³ 3D LUT in `dp-map`), strictly passive (0 MMIO writes) in Module TOP 1.

## Port & Coexistence Map

- Local proxy port: `47626` (internal C# helper: `47627`) — zero collision with `vetro-spatial-bridge` (`47622`/`47623`), `vetro-audio-bridge`, or `vetro-lldv-bridge`.

## Build & Verify (Offline Host)

```powershell
node pack.cjs
node test.cjs
dotnet test tests/DvBridge.Tests.csproj -c Release
```
