# OpenGloves Helper

A Windows app that connects your **LucidGloves** (Prototype 3.1, 4, 5 and mods) to **SteamVR**. It replaces the
OpenGloves UI and moves all the glove handling out of SteamVR: if a glove drops out, SteamVR keeps running and the
app reconnects on its own.

![Home with bars and force feedback](docs/images/home-bars-ffb.png)

- **Works with stock firmware.** LucidVR's P3.1/P4/P5 firmware over USB or Bluetooth (alpha or legacy encoding, force
  feedback, buttons, splay), on an ESP32 or an Arduino Nano (the value range is detected by itself). Nothing to reflash.
  Wi-Fi firmware (`COMM_WIFISERIAL`) isn't supported - use USB or Bluetooth.
- **Setup that walks you through it**: connect, check the fingers, calibrate, pick the tracker on your hand, and a
  SteamVR check that fixes the usual problems. Close it at any step (bench testing) and carry on later.
- **Calibration in the app**: ranges, open/closed poses, invert, filters (smoothing, One Euro, median), applied live
  with no reflashing.
- **Gloves are the hands**: one switch stops the Index/Vive controller strapped to your hand from taking the hand
  (and your finger tracking) in games. It still tracks the glove.
- **Optional: the OpenGloves Helper firmware** (fork of DieKatzchen's katzmod) for sin/cos Hall sensor gloves: the
  app does the finger maths (sensor circles, turn counting, tilted and dented loops), stores its calibration on the
  glove, and adds Bluetooth LE. **Port my firmware** moves your current pins and settings into it.
- Graphs, raw data, recording/replay, a diagnostics bundle, a status panel in the SteamVR dashboard, dark and light
  themes.

## Install

1. Download **OpenGlovesHelper-Setup-x.y.z.exe** from [Releases](https://github.com/officialpoiuytrewq4645/opengloves-helper/releases).
2. **Close SteamVR**, then run it. No admin rights needed; it installs the app and its SteamVR driver and registers
   the driver with SteamVR.
3. Start OpenGloves Helper. Setup opens by itself the first time.

Steam's original **OpenGloves** app can stay installed, but its driver has to be off (it grabs both hands when SteamVR
starts). The installer switches it off for you (a ticked option); setup's SteamVR check and the warning bar in the app
can do it too.

**Portable zip instead of the installer:** unzip anywhere, then register the driver once (SteamVR closed):
`OpenGlovesHelper.exe --register-driver "<unzip folder>\driver\opengloves_helper"`.

## Quick start

| Step | What to do |
|---|---|
| 1 Connect | Pick the hand, then USB / Bluetooth / Bluetooth LE. **Find my glove** picks the likely USB port; for Bluetooth, pair the glove in Windows first. |
| 2 Check | Move each finger: its bar follows. Tick **Backwards** for any finger that goes the wrong way. |
| 3 Calibrate | **Start capturing range**, open and close every finger fully, **Stop**. Optional: **Set open / Set closed** at comfortable poses. |
| 4 Hand position | Pick the controller/tracker on that hand, **Use this one**, and (usually) tick **Gloves are the hands**. In VR: **Start**, line your real hand up with the virtual one, **Finish**. |
| 5 SteamVR check | Everything green? Done. Anything amber or red has a fix button. |

**Advanced** (top right) shows every tab: calibration details, per-channel tuning and filters, graphs, raw data and
firmware commands, the log. Everything has hover help.

## Firmware

| Your glove runs | What you get |
|---|---|
| LucidVR firmware (P3.1, P4, P5) or DieKatzchen's katzmod | Everything above except the sin/cos extras. Leave the firmware as it is. |
| **OpenGloves Helper firmware** | Sensor circles in the app, calibration stored on the glove, Bluetooth LE, haptics motor, live tuning. |

**Moving to the helper firmware:** Home or setup step 2 > **Port my firmware...** > pick the folder of the firmware you
flashed last. It copies your pins, connection, multiplexer, splay and force feedback settings, checks them for common
mistakes (pins used twice, an output on an input-only pin, pin numbers written into the code) and writes a ready
folder plus a report. Open `lucidgloves-firmware.ino` from it in the Arduino IDE, pick your board and port, Upload.
You can switch the glove to Bluetooth LE, classic Bluetooth or USB while porting. Only settings are copied: changes made
to the firmware's code aren't. The firmware needs the RunningMedian library, plus NimBLE-Arduino 2.x for Bluetooth LE
and ESP32Servo for force feedback. It compiles on ESP32 Arduino core 3.x and 4.0.0 (Boards Manager > "esp32 by Espressif").

Source: [lucidgloves fork, branch `helper-firmware`](https://github.com/officialpoiuytrewq4645/lucidgloves/tree/helper-firmware).

## Troubleshooting

| Problem | Fix |
|---|---|
| In games the fingers don't move / come from the controller | Setup step 4: pick the controller on that hand, tick **Gloves are the hands**. |
| The glove keeps dropping out (Bluetooth) | Settings > **Disconnect after**: 2-3 s. Keep the glove close to the PC's Bluetooth adapter. |
| The warning bar says the driver isn't loaded | SteamVR > Settings > Startup/Shutdown > Manage add-ons: turn **opengloves_helper** on, restart SteamVR. Still nothing: run the installer again with SteamVR closed. |
| The firmware won't compile: `esp_adc_cal.h: No such file or directory` | Firmware 4.3.1 or older on ESP32 core 4.0.0. Update the app and port your firmware again, or install core 3.3.13 in the Boards Manager. |
| The glove resets or stops when the app connects (USB) | Settings: leave **DTR** and **RTS** off (ESP32 auto-reset circuits). |
| Stock firmware with force feedback is laggy (about 1 update a second) | Settings: keep **Newline after each packet** on - that firmware waits for a line after every packet. |
| A finger reads backwards | Setup step 2 **Backwards**, or Advanced > Tuning > Invert. |
| Something else | Advanced > Settings > **Export diagnostics bundle** and attach it to an issue. |

## Building

- **App:** .NET 8 SDK, `dotnet build`, `dotnet test`. Release: `tools\build-release.ps1 -Version x.y.z` (needs Inno Setup 6
  and the driver built from [opengloves-helper-driver](https://github.com/officialpoiuytrewq4645/opengloves-helper-driver)).
- **Firmware** for Port my firmware lives in `firmware\` (copied from the firmware fork by `tools\sync-firmware.ps1`).

## AI disclosure

Most of the code and docs in this project were written with AI assistance (Claude, by Anthropic), directed and
reviewed by the maintainer. That covers the app, the installer, these docs, and the changes in the
[driver fork](https://github.com/officialpoiuytrewq4645/opengloves-helper-driver) and
[firmware fork](https://github.com/officialpoiuytrewq4645/lucidgloves). Commits made with it carry a
`Co-Authored-By: Claude` line.

How it was tested:
- On the maintainer's own sin/cos Hall-sensor glove (USB and Bluetooth LE) in SteamVR.
- With simulated gloves through SteamVR.
- With an automated test suite.

Stock P3.1/P4/P5 firmware and Arduino Nano support were only tested against a stand-in that copies the stock
firmware's behaviour, not on real gloves. Reports from those builds are very welcome.

## Credits

- [LucidVR](https://github.com/LucidVR): LucidGloves and the OpenGloves driver this builds on (MIT).
- [DieKatzchen](https://github.com/DasKatzchen/lucidgloves): the katzmod proto5 firmware the helper firmware is forked from.
- [WPF-UI](https://github.com/lepoco/wpfui) (MIT), [ScottPlot](https://github.com/ScottPlot/ScottPlot) (MIT),
  [32feet.NET / InTheHand](https://github.com/inthehand/32feet) (MIT).

MIT licence - see [LICENSE](LICENSE).
