# Latency measurements

How we measure: every frame carries the sender's capture timestamp (`VIDEO.capture_us`). The receiver
syncs clocks with PING/PONG and logs, per presented frame, `present_call_time - capture_time`.
That covers **capture → encode → transport → decode → GPU scale/convert → Present()**.
It does **not** include the last hop to the panel (DWM composition + scan-out, typically one more
refresh, ~8–17 ms at 60–120 Hz). For true glass-to-glass, photograph the phone and the PC side by side:
the test pattern and (later) the phone overlay show a millisecond clock.

Run it yourself:

```powershell
windows\tools\Tethra.TestSender\bin\Debug\net10.0-windows10.0.22621.0\Tethra.TestSender.exe --size 1920x1080 --fps 60
Tethra.exe --stats --stats-log stats.csv     # Ctrl+L toggles the overlay
```

## Phase 1: Windows test source → Windows receiver (loopback TCP)

PC: Windows 11 (26200), Intel Bluetooth, 3440×1440 display. Software H.264 encoder (Media Foundation),
hardware decode (D3D11). Values are per-second medians over ≥10 s.

| Stream            | Window mode | Shown fps | Skipped/s | p50 latency | p95 latency |
|-------------------|-------------|----------:|----------:|------------:|------------:|
| 1280×720 @ 60     | windowed    | 59–60     | 0–2       | ~12 ms      | ~19 ms      |
| 720×1280 (rotated)| windowed    | 57–60     | 0–2       | ~12 ms      | ~20 ms      |
| 1920×1080 @ 60    | windowed    | 55–58     | 0–5       | ~17 ms      | ~27 ms      |
| 1920×1080 @ 60    | fullscreen  | 59–60     | 0         | ~9.5 ms     | ~15 ms      |

| 1280×720 @ 60, all keyframes, **CPU decode** (`--no-hw-decode`) | windowed | 60 | 0 | ~8.5 ms | ~12 ms |

Rotation (new `CONFIG` mid-stream, decoder rebuilt) costs 1–3 frames and needs no reconnect.

Open: a few isolated bright pixels under the color bands in some hardware-decoded screenshots.
Probably the software test encoder; to be re-checked against a real phone stream in phase 2.

## Phase 2: Android over USB cable (adb)

Phone: Samsung Galaxy A15 (SM-A155F), Android 16, MediaTek Helio G99, encoder `c2.mtk.avc.encoder`
(rated 30 fps at 1080p, measured 36–80). Stream 880×1920 @ up to 60 fps, 8 Mbps CBR, GPU decode.

| Situation                         | Shown fps            | p50 latency | p95 latency |
|-----------------------------------|----------------------|------------:|------------:|
| Scrolling / app switching         | 48–59                | ~22–30 ms   | ~30–44 ms   |
| Light motion                      | 15–35 (content rate) | ~21–25 ms   | ~28–38 ms   |
| Static screen                     | 1–10 (by design)     | —           | —           |
| Rotation portrait ↔ landscape     | no reconnect, ~3 frames lost | | |

fps below 60 with light motion is the phone only redrawing what changed; peaks reach 59.
Compared with the Windows test source (~10–12 ms), the phone adds roughly 12–15 ms, mostly
hardware encoding. USB round-trip (ping) is ~1.5 ms.

## Phase 3: Android over Bluetooth (RFCOMM)

Same phone, PC with Intel Bluetooth. Bluetooth defaults: long edge 720, 15 fps, 450 kbps start,
100–1500 kbps adaptive, ACK flow control. Stream settled at 336×720. Latency is capture → Present.

| Build                                   | Shown fps | Bitrate        | p50 latency            | Ping RTT     |
|-----------------------------------------|-----------|----------------|------------------------|--------------|
| Before flow control (2026-12-07)        | 1–29      | 0.15–0.35 Mbps | 425–2400 ms, growing   | 670–2690 ms  |
| With ACK flow control (70 s, scrolling) | ~13 (target 15) | ~0.15 Mbps | median ~170 ms (often 50–200) | 15–55 ms |

With flow control the queue no longer builds: ping RTT dropped from seconds to tens of ms.
The remaining spikes (0.6–2 s for a few seconds, ~10% of samples) happen on large screen changes
(e.g. a full-screen redraw), when one big frame takes long to cross a ~150 kbps link. The link
carries only ~0.1–0.3 Mbps on this phone/PC pair, so Bluetooth is a fallback for mostly static
content, not for video.

Not measured yet: glass-to-glass with a camera, iPhone (phase 4, needs the user's device).
