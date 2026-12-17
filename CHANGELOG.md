# Changelog

All notable changes to `vetro-dv-bridge` will be documented in this file.

## [0.1.0-beta.1] - 2026-12-17

### Added
- **Module TOP 1 (DV P8.1 / P7 MEL & FEL-BL → native hardware HDR10+ `ST 2094-40`):**
  - Real-time binary Dolby Vision RPU (`UNSPEC62`) parser (L1/L2/L6/L8) with 9-anchor degree-10 Bernstein Bezier HDR10+ synthesis calibrated to `400 / 600 / 1000 / 1300` nits.
  - On-demand local HTTP proxy (`:47626`) supporting MKV (EBML) and MP4/fMP4 with GOP-batched HTTP `Range`, full `mvex/mehd` duration, keyframe `?start=` seeking, bit-exact audio/subtitle passthrough, and automatic idle exit (`0 MB` RAM idle).
- **Stage 2 System-Wide Layer-0A Video Hook (`layer0a-muse`):**
  - RAM-only 4-byte atomic Thumb-2 `blx ioctl@PLT` hook inside `libOMX.SDP.DVDE.Decoder.so.1.1.0` (`muse-server`), zero collision with `vetro-audio-bridge`.
  - Dual `hvc1` (4-byte BE length prefix) + Annex-B byte-stream HEVC framing support via ARM `REV`, pre-JIT warmup, persistent `/proc/<pid>/mem` fd, `50 ms` cold-frame poll timeout (`65 ms` drain), and `1 ms` active polling on `framesSeen > 0`.
  - Built-in `Verify Stock` SHA-256 check (`diskRxpSha256 == memRxpSha256`) and automatic `ExecStopPost` 1:1 restore.
- **Module TOP 2 (Opt-In Profile 5 `IPTPQc2` → BT.2020 PQ):**
  - Strictly opt-in (`passthrough` default = `0` MMIO writes); `pq-bridge` mode programs SPS VUI `9/16/9`, `DE_XVYCC` Q3.13, and double-buffered 17³ `WCR_MAIN` LUT with verified 1:1 SHA-256 restore.
- **Offline & Live Verification:**
  - Verified live on Samsung `QE65S90CATXXH` (PontusM, Tizen 9, armv7l) alongside active `vetro-audio-bridge`: hardware `[V4L2-VDEC:sdp-dvde-dec0](_hdr_10_plus_info)(1)` confirmed in `dmesg`, 1:1 exact SHA-256 restore on disable.
