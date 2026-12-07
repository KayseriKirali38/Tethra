# Tethra wire protocol (v1)

One protocol for every transport (ADB-forwarded TCP, USB tethering TCP, usbmux, RFCOMM, BLE).
The transport only has to deliver an ordered, reliable byte stream.

## Roles

- **Sender** = the phone. It listens (TCP port / abstract socket / RFCOMM service / usbmux port).
- **Receiver** = Windows. It connects.

All integers are **little-endian**. Strings are UTF-8 prefixed with a `u16` byte length.
Timestamps are **microseconds** from each side's own monotonic clock (never wall-clock time).

## Message framing

Every message is an 8-byte header followed by `length` bytes of payload:

| Offset | Size | Field    | Notes                                  |
|-------:|-----:|----------|----------------------------------------|
| 0      | 1    | `type`   | see table below                        |
| 1      | 1    | `flags`  | per-type, 0 if unused                  |
| 2      | 2    | reserved | must be 0                              |
| 4      | 4    | `length` | payload length, max 8 MiB              |

A receiver that sees an unknown `type` skips `length` bytes and keeps going.
A `length` above the maximum is a protocol error: close the connection.

## Message types

| Type | Name              | Direction | Purpose                                      |
|-----:|-------------------|-----------|----------------------------------------------|
| 0x01 | `HELLO`           | both      | version, identity, capabilities              |
| 0x02 | `CONFIG`          | S → R     | stream geometry + codec config (SPS/PPS)     |
| 0x03 | `VIDEO`           | S → R     | one encoded access unit                      |
| 0x10 | `PING`            | R → S     | clock-offset / RTT probe                     |
| 0x11 | `PONG`            | S → R     | answer to PING                               |
| 0x12 | `REQUEST_KEYFRAME`| R → S     | decoder lost sync, send an IDR now           |
| 0x13 | `SET_TARGET`      | R → S     | adaptive bitrate / fps / size                |
| 0x14 | `REPORT`          | R → S     | receiver stats (once per second)             |
| 0x15 | `ACK`             | R → S     | bytes received so far (flow control)         |
| 0x20 | `PAIR_STATUS`     | both      | "I already know you" (yes/no)                |
| 0x21 | `PAIR_REQUEST`    | S → R     | 6-digit code to confirm on the PC            |
| 0x22 | `PAIR_RESULT`     | R → S     | accepted / declined                          |
| 0x7F | `BYE`             | both      | clean shutdown, `u8 reason`                  |

`BYE` reasons: 0 = normal, 2 = version not supported, 3 = pairing declined.

### HELLO (both directions, first message on the wire)

```
u32   magic          = 0x48544554  ("TETH")
u16   version        = 1
u8    role           1 = sender, 2 = receiver
u8    platform       1 = android, 2 = ios, 3 = windows, 4 = test
u32   capabilities   bit 0 = H.264, bit 1 = H.265 (reserved), bit 8 = ACK flow control, bit 9 = pairing
u8[16] device_id     random, generated once per install
str   device_name    e.g. "Pixel 8"
```

Both sides send `HELLO` immediately after connecting. Higher versions must keep v1 readers working:
if `version` differs, each side uses `min(a, b)`; if it can't, it sends `BYE(2)`.

### Pairing (right after HELLO, before anything about the screen)

The phone sends no `CONFIG` or `VIDEO`, and the PC sends no `PING`, until pairing is done.
Both sides keep a local list of paired `device_id`s (the phone: PCs; the PC: phones).

```
PAIR_STATUS  (both)   u8 known        1 = the sender of this message has the peer in its list
PAIR_REQUEST (S → R)  u32 code        0–999999, random per attempt, shown as "123 456"
PAIR_RESULT  (R → S)  u8 accepted     1 = the user clicked Allow on the PC
```

1. Both send `PAIR_STATUS` right after `HELLO`.
2. If **both** say `known = 1`, pairing is done: the stream starts.
3. Otherwise the phone picks a random code, shows it and sends `PAIR_REQUEST`. The PC shows the same
   code and asks the user to Allow or Decline (it gives up after 60 s, which counts as Decline).
4. The PC answers `PAIR_RESULT`. On accept both sides add the peer to their list and the stream starts.
   On decline the PC also sends `BYE(3)` and closes; the phone stops sharing so the PC doesn't ask again.

Forgetting a device on either side makes the next connection ask for a code again.
The PC never asks while the phone is not sharing, and a phone that leaves during the prompt closes it.

What this protects against: a PC (or phone) the user never confirmed. The code is a confirmation
that the two screens belong to the same pair of devices, not a secret: both links already require
physical access (USB debugging authorised on the phone) or OS-level Bluetooth pairing, and the
`device_id` is not a credential. The local test source (`--connect`) skips pairing.

### CONFIG (sender → receiver)

Sent before the first `VIDEO`, and **again every time the geometry changes** (rotation, quality change).
The receiver rebuilds its decoder on every `CONFIG`, so rotation never needs a reconnect.

```
u32   config_id      increments on every change
u8    codec          1 = H.264
u16   width          coded width in pixels (already in display orientation)
u16   height
u16   rotation       0 / 90 / 180 / 270: phone orientation, informational
u16   fps            nominal frame rate
u32   bitrate        nominal bitrate, bits/s
u32   csd_length
u8[]  csd            codec config, Annex B (00 00 00 01 SPS 00 00 00 01 PPS)
```

### VIDEO (sender → receiver)

```
u32   config_id      CONFIG this frame belongs to (stale frames are dropped)
u64   capture_us     sender monotonic time when the frame was captured
u8[]  data           one access unit, Annex B start codes
```

`flags` bit 0 = keyframe (IDR).

### PING / PONG (clock offset)

```
PING:  u32 id, u64 receiver_send_us
PONG:  u32 id, u64 receiver_send_us (echoed), u64 sender_us
```

The receiver computes, at receive time `t3`:
`rtt = t3 - receiver_send_us`, `offset = sender_us - (receiver_send_us + rtt/2)`.
It keeps the sample with the lowest RTT out of the last 16 and pings once per second.
Latency of a frame displayed at receiver time `t` = `t - (capture_us - offset)`.

### REQUEST_KEYFRAME (receiver → sender)

Empty payload. The sender forces an IDR on its next frame.

### SET_TARGET (receiver → sender)

```
u32   bitrate        bits/s, 0 = keep
u16   max_fps        0 = keep
u16   max_size       longest edge in pixels, 0 = keep
```

A size change makes the sender restart its encoder and emit a new `CONFIG`.

### ACK (receiver → sender, after every VIDEO)

```
u64   bytes_received   every byte read from the link since connecting, headers included
```

Only sent when both HELLOs set capability bit 8. The sender counts every byte it writes the same
way and never lets `bytes_written - bytes_received` exceed about `maxSendDelay × bitrate`
(at least one frame). Without this, OS socket buffers (Android Bluetooth especially) silently
absorb seconds of video: the sender thinks frames are gone, the viewer sees them seconds late.
With it, unsent frames wait in the sender's own queue where the drop rule below can see them.

### REPORT (receiver → sender, once per second)

```
u32   frames_received
u32   frames_presented
u32   frames_skipped     decoded but superseded by a newer frame before vsync
u32   latency_ms_p50     capture-to-present, using the clock offset
u32   bytes_received
```

## Low-latency rules (all senders)

1. **No B-frames.** Baseline/constrained-baseline profile, or main with B-frames off.
2. **Never drop single P-frames in flight.** Every frame after a lost P-frame would be corrupt.
   When the send queue backs up, the sender instead:
   - lowers the encoder bitrate (target: capture-to-sent delay under ~80 ms cable / ~200 ms Bluetooth), and
   - if the queue is still more than 200 ms (cable) / 1000 ms (Bluetooth) behind, discards everything
     queued **up to the next keyframe** and forces one, at most once every 3 s (a keyframe on a slow
     link itself takes hundreds of ms; forcing them back to back starves the stream).
3. The receiver **decodes every frame but presents only the newest** at each vsync.
4. Keyframe every 2 s on cable, plus on demand (`REQUEST_KEYFRAME`). Bluetooth: on demand + every 4 s.
5. Audio is never captured or sent.

## Transports

| Transport                  | How the receiver reaches the sender                                  |
|----------------------------|----------------------------------------------------------------------|
| Android cable (ADB)        | `adb forward tcp:<p> localabstract:tethra` then TCP `127.0.0.1:<p>`   |
| Android cable (tethering)  | TCP to the phone's tethering gateway IP, port 27183                  |
| Android Bluetooth          | RFCOMM, service UUID `5e7a7e7a-0001-4c3e-9b1d-7e7a7e7a0001`          |
| iPhone cable               | usbmux `Connect` to device port 27183                                |
| Test source (Windows)      | TCP `127.0.0.1:27183`                                                |
