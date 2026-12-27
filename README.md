# DSD Player

![DSD Player logo](assets/logo.png)

![Playing a DSD256 album over ASIO](docs/screenshot.png)

A Windows Forms app that sends DSF and DFF files to your DAC as **native DSD over ASIO**. It never touches the
sound: no volume, no conversion, no DoP, no filtering, no resampling — and no settings menu either.

## Usage

- Open `publish\DSDPlayer.exe`.
- Three ways to add files or folders: drag them onto the window, drag them onto the exe icon, or use the
  **Add…** button. If the list is empty, playback starts on its own.
- While the app is running, files dragged onto the exe are added to the open window's list (single instance).
  Two programs cannot use the DAC at the same time.
- Double-click a track (or press Enter) to play it. Click the progress bar to seek.
- Keyboard: Space play/pause · ←/→ 10 s · N next · P previous · Del removes from list (when stopped) ·
  Ctrl+O add · Ctrl+A select all.
- Media keys work too: play/pause, next, previous, stop.
- Title, artist and album are read from the DSF ID3 tag (DIIN/ID3 in DFF). Without tags the file name is shown.

## DAC control panel (reference)

What the negotiated link looks like on a Topping E30 II — DSD256 at 11289600 Hz, and the ASIO buffer
settings the app talks to:

![Topping control panel status](docs/panel-status.png)
![Topping control panel buffer settings](docs/panel-buffer.png)

## License

Proprietary — © HopeTech. All rights reserved. See [LICENSE](LICENSE): you may read the source and install and use the official release builds; copying, modification and redistribution require written permission.

The ASIO driver interface is implemented from
Steinberg's published API contract (constants and vtable layout, no SDK code copied), and there are no NuGet
dependencies. The self-contained build includes the Microsoft .NET runtime (.NET Library License and MIT); see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Assets and screenshots are
original work.

## How it works

- **Driver choice is automatic.** Installed ASIO drivers are tried in order: hardware drivers first, virtual
  drivers such as JRiver/ASIO4ALL last. The first driver that can switch to native DSD at the file's rate wins.
- **The DAC's rate is the file's own rate** (DSD64/128/256/512). The program puts the DAC into DSD mode with
  `kAsioSetIoFormat(kASIODSDFormat)`.
- **No byte is touched.** The DSD bytes from the file are copied into the driver buffer as-is. The only
  operation is bit order: DSF files are LSB-first while Topping drivers expect MSB-first (`DSDInt8MSB1`), so the
  order of the 8 samples inside each byte is reversed. Sample values never change.
- **DSF:** the 0x00 padding of the last block and the ID3 info at the end of the file are not played.
- **DFF:** only uncompressed raw DSD is played. DST-compressed files are rejected.
- **Gapless:** consecutive tracks with the same rate and channel count flow without a gap, including tracks
  added while playing. When the rate changes, the driver is reopened at the new rate.
- **Silence pattern:** at moments without data (pause, end of track, the first 0.5 s while the DAC enters DSD
  mode) the DSD silence pattern 0x69 is sent.
- **When playback stops or the window closes, the DAC returns to PCM mode.**

## Important

Only one program can use the Topping driver at a time. If a program such as foobar2000 (`ASIOhost64.exe`) or
JRiver keeps the driver open, the DAC will not enter DSD mode. In that case the app shows the name of the program
holding the DAC — close that program.

## Diagnostics (not a setting; from the command line)

```
DSDPlayer.exe --probe    # list ASIO drivers, their DSD rates and buffer negotiation details
DSDPlayer.exe --info     # list the tracks of the given files (rate, channels, tags, length)
DSDPlayer.exe --dump out.bin [--lsb] [--buf N] files   # raw per-channel buffer dump for inspection
DSDPlayer.exe --keytest  # interactive keyboard/pipe command loop (single-instance plumbing test)
```