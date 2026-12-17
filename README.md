# vetro-dv-bridge

100% on-TV, RAM-only Dolby Vision bridge shard for Samsung Tizen 9 OLED TVs (PontusM / S90C) under [Vetro](https://github.com/andrearicci93/vetro) — zero external HDMI boxes, zero video re-encoding, and zero persistent writes to read-only firmware partitions.

## Features

### 1. Module TOP 1 — Dolby Vision P8.1 / P7 MEL & FEL-BL → Native Hardware HDR10+ (`ST 2094-40`)
- Parses binary Dolby Vision RPU (`UNSPEC62`) in real time: L1 (`min/avg/max PQ`), L2/L8 creative trims, and L6 mastering metadata.
- Synthesizes a strictly monotonic 9-anchor degree-10 Bernstein Bezier tone-mapping curve (`SMPTE ST 2094-40` HDR10+ `PREFIX_SEI`), calibrated to your target display peak (`400 / 600 / 1000 / 1300` nits) with shot-level caching.
- **Stage 1 (`http-proxy`, default):** On-demand local HTTP proxy (`:47626`) rewriting MKV (Matroska EBML) and MP4/fMP4 streams on the fly with GOP-batched Range requests, full `mvex/mehd` duration, `?start=` seeking, bit-exact audio/subtitle passthrough, and automatic idle exit (`0 MB` RAM / `0%` CPU idle).
- **Stage 2 (`layer0a-muse`, system-wide):** RAM-only 4-byte atomic Thumb-2 hook at `VIDIOC_QBUF` inside `/prd/usr/lib/openmax/libOMX.SDP.DVDE.Decoder.so.1.1.0` (`muse-server`). Works system-wide across **Nuvio, Plex, Jellyfin, USB, and DLNA** without any local proxy URL rewrite, automatically handling both `hvc1` (4-byte BE length prefix) and Annex-B byte-stream HEVC framing, with `50 ms` cold-frame poll tolerance (`1 ms` active poll).

### 2. Module TOP 2 — Opt-In Profile 5 (`IPTPQc2` → BT.2020 PQ)
- Strictly opt-in (`profile5Mode: "passthrough"` by default = `0` MMIO writes).
- When enabled (`pq-bridge`), patches SPS VUI (`9/16/9`) and programs `DE_XVYCC` Q3.13 + double-buffered 17³ `WCR_MAIN` 3D LUT in shadow slot memory with verified 1:1 SHA-256 stock restore via `ExecStopPost`.

### 3. Safety & Zero-Collision Coexistence
- **100% RAM-only:** Stages in `/tmp/vetro-dv-bridge`, runs via `systemd-run --collect`, never writes to `/usr`, `/hal`, `/prd`, or `/opt/dbspace`.
- **1:1 Stock Restore:** `Stop & Restore Stock` / `ExecStopPost` restores all patched `.text` bytes, zeros the code cave, and restores any Profile 5 registers/LUT; built-in `Verify Stock` button checks live `/proc/<pid>/mem` SHA-256 against the on-disk `.so`.
- **Zero collision with `vetro-audio-bridge`:** Hooks a completely disjoint OpenMAX video library (`libOMX.SDP.DVDE.Decoder.so.1.1.0`) and uses dedicated local ports (`47626`/`47627`), leaving `libmmfplayer.so`, `libgstffmpeg.so`, and `libgstmmpcmsink.so` untouched.

## Installation (Vetro)

1. Download `dv-bridge-<version>.vplugin` from [GitHub Releases](https://github.com/swiezaczek/vetro-dv-bridge/releases) and verify its SHA-256 checksum.
2. Open **Vetro Dashboard → Plugins → Install `.vplugin`** and upload the bundle.
3. Configure in the **DV Bridge** plugin page:
   - **Target Peak Nits:** `1000` (recommended for S90C OLED).
   - **Transport Mode:** `Stage 1: On-Demand HTTP Proxy :47626` or `Stage 2: System-Wide Layer-0A` (works automatically in Nuvio / Plex / Jellyfin / USB).
   - **Module TOP 2 (Profile 5):** keep `Passthrough` unless specifically testing Profile 5 streams.

## Build & Verify (Offline Host)

```powershell
node pack.cjs
node test.cjs
dotnet run --project tests/DvBridge.Tests.csproj -c Release
```

## License

MIT — see [LICENSE](LICENSE).
