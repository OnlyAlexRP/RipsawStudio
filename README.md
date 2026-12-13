# Ripsaw Studio

Ripsaw Studio is a lightweight capture app for Windows, built to work with virtually any capture card, from generic AliExpress units to Elgato and AVerMedia devices, without hunting for drivers or manufacturer software. Plug your card in, see your gameplay, record it, cut the clip, with nothing sitting in between.

The picture reaches your screen the moment it arrives. Ripsaw Studio adds no buffering of its own: frames go from the card to the GPU to the glass, and the app is paced by your display rather than by a queue. VSync can be turned off or on to match your setup, which fixes the frame drops and freezing some cards show (the Razer Ripsaw HD among them), and colour range control switches between limited and full range so washed-out or crushed blacks match what your card is actually sending.

No wizard, no suite of tools you will never open. One job: getting your capture card's feed on screen and into a file, as directly as possible.

## What it does

* **Live preview** of any capture card Windows can see, at the card's own resolution and frame rate.
* **Recording** with full control: H.264 or HEVC, your choice of encoder (NVIDIA NVENC, Intel Quick Sync, AMD AMF or the CPU, on whichever GPU you want), constant bitrate, variable bitrate or constant quality. Recordings are written as fragmented MP4 by default, so the file stays playable even if the PC crashes mid take.
* **Instant Replay** keeps the last minutes of play in the background, ready to be saved as a clip the moment something worth keeping happens.
* **Clip editor**: trim a recording or a replay right in the app, to the exact frame, and balance the game and your voice before rendering. A render takes seconds and loses nothing you can see: only the first few frames are encoded again, the rest is copied as it is. The result goes to a `Renders` folder next to the original, or replaces it (the original then goes to the Recycle Bin).
* **Microphone on its own track**: your voice is recorded apart from the game, so its volume can still be changed afterwards, in the clip editor or in any editing software. A render mixes both into one track that plays everywhere, Discord included.
* **Frame generation**: smoother motion for 30 and 60 FPS games, in the preview, recordings and replays. Three methods: RSFG, Ripsaw's own, on any DirectX 12 graphics card; NVIDIA's video frame generation on RTX 40 and 50 cards; AMD FidelityFX FSR 3.1 (2X only). It adds a little latency, so it is off by default. Recordings are capped at 60 FPS by default so editing software imports them without trouble.
* **Screenshots**, saved as soon as you press the key.
* **Global shortcuts**: record, save a replay, take a screenshot or turn frame generation on and off from inside the game, without Ripsaw Studio being the focused window.
* **Captures library**: every recording, replay, render and screenshot in one grid, with filters, favourites, renaming, deletion to the Recycle Bin, and Ripsaw's own player.
* **Sound**: hear the game through your speakers or headset with adjustable latency, add a microphone with its own delay, or record the PC's own output instead so voice chat ends up in the clip.
* **Picture controls**: scaling, aspect ratio, brightness, contrast, saturation, colour range, and a smoothing pass for cheap cards that produce blocky pixels.
* **Profiles**: one per console, each with its own card, format, picture and sound settings.
* **Interface in English, French, Spanish, German, Russian, Simplified Chinese, Traditional Chinese and Japanese**, following Windows automatically.

Streaming is not part of it, and is not meant to be. Ripsaw Studio works in OBS as a **Game Capture** source when you want to stream. Window Capture will not pick its picture up, so point OBS at the Ripsaw Studio window with Game Capture instead.

## Download

**1. Install Microsoft's .NET 8 Desktop Runtime**, once and for all. It is a free Microsoft component that many Windows apps share, and you may well have it already.

[Download it here](https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe) (direct from Microsoft), or pick **.NET Desktop Runtime 8.0, x64** yourself on the [official page](https://dotnet.microsoft.com/download/dotnet/8.0). Run the installer, click through it, and that is the last time you will think about it.

**2. Download RipsawStudio\_v1.8.zip** from the [Releases page](https://github.com/OnlyAlexRP/RipsawStudio/releases/latest).

Unzip it wherever you like, open the `RipsawStudio` folder and run `RipsawStudio.exe`. Ripsaw Studio itself installs nothing, so you can keep it on a USB drive if you want. Keep the folder intact: the app loads the files next to it.

The preview starts on its own when a card is found. If the window stays empty, press **Esc** to open the menu, then go to **Capture > Source** and pick your card and its format.

If double clicking the app does nothing, or Windows offers to search online for a missing component, step 1 is what is missing.

## If Windows warns you about the app

Ripsaw Studio is a small, freely distributed app that is not code signed, so Windows does not recognise it yet. Nothing is wrong with your download.

* **"Windows protected your PC" (SmartScreen)**: click **More info**, then **Run anyway**.
* **"Smart App Control has blocked a potentially dangerous app"**: Smart App Control offers no exception for a single app, so it has to be switched off to run unsigned software. Open the Start menu, search for **Windows Security**, go to **App \& browser control**, then **Smart App Control settings**, and set it to **Off**. Bear in mind this is a system wide protection, so decide for yourself whether you want to turn it off.

If you would rather leave your security settings alone, Ripsaw Studio is also available on the [Microsoft Store](https://apps.microsoft.com/detail/9P9W4XR5XRPS), where the build is signed and verified, so it installs without any of this.

## What it touches on your PC

**Your files**

* Recordings, replays and screenshots: in your Videos folder, under `Ripsaw Studio`, each in its own subfolder. All three are configurable. Clips made in the editor go to a `Renders` folder next to the original.
* Settings, and a crash log if one is ever written: `%APPDATA%\RipsawStudio`.
* While the preview runs, Instant Replay keeps the last moments in a temporary folder (`%TEMP%\RipsawStudio`), drops the oldest as it goes, and clears it when the preview stops.

**The network**

* No account, no telemetry, no analytics. Ripsaw Studio never sends anything about you, your PC or your captures.
* The one request it makes: at launch, the download build asks GitHub's public releases page whether a newer version exists, and shows a small notice if it does. The Microsoft Store build asks the Store instead.
* The website button in About opens your browser, and only when you click it.

**Windows**

* Nothing runs when the app is closed.
* "Open Ripsaw Studio when Windows starts" is off by default. Turned on, the download build adds one entry to your user's startup list (`HKEY_CURRENT_USER\...\CurrentVersion\Run`), removed again when you turn it off; the Store build uses the startup setting Windows gives Store apps. Either way it shows in Task Manager's Startup tab, where you can turn it off too.

**Third-party components**

Ripsaw Studio ships two components it did not write, each with its licence in the `FrameGen` folder, and loads them only when you pick that frame generation method:

* AMD FidelityFX SDK (FSR 3.1), MIT licence.
* NVIDIA Video Effects runtime (video frame generation), under NVIDIA's licence.

## A word on latency

Ripsaw Studio does not delay your picture, but it cannot remove the delay your capture card creates before the frame ever reaches the PC. That delay is part of the hardware and ranges from barely noticeable to well over a tenth of a second depending on the model. If the feed still feels late, **Settings > Measure 10 s** records every frame for ten seconds and writes a plain report telling you where the time actually goes.

For the lowest latency: leave VSync off, prefer an uncompressed format (NV12 or YUY2 rather than MJPG, which has to be decoded first), keep the sound latency as low as your setup tolerates, and leave frame generation off in games where reaction time matters.

## Requirements

* Windows 10 or Windows 11, 64 bit.
* Microsoft .NET 8 Desktop Runtime, free, installed once (see Download above). The Microsoft Store build carries it, so it needs nothing.
* A capture card Windows already recognises, which covers practically every USB and PCIe card sold today.
* For frame generation: a DirectX 12 graphics card; an NVIDIA RTX 40 or 50 card for NVIDIA's method.

## Reporting a problem

The [Issues tab on GitHub](https://github.com/OnlyAlexRP/RipsawStudio/issues/new/choose) is the best way, and the only one that is actually tracked: a bug reported there is read, answered and fixed in a release, while a comment left anywhere else gets lost. Pick **Bug report**, which asks for the few things that matter, and attach the file written by **Settings > Save a report**: it carries your card, formats, encoders, graphics card and the last crash log, and usually answers the questions before they are asked.

## Licence

The code in this repository is open source under the [Apache License 2.0](LICENSE). Use it, change it, ship it, commercially or not, as long as you keep the licence and state what you changed.

It does not cover everything in a build. The libraries Ripsaw Studio ships next to its executable keep their own terms, listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md): NAudio, Vortice.Windows, SharpGen.Runtime and the AMD FidelityFX SDK are MIT, whose notice has to travel with any copy you distribute, and the NVIDIA Video Effects runtime in `FrameGen\VFG` follows NVIDIA's own agreements, which apply to you as soon as you redistribute it.

The name "Ripsaw Studio" and the logo are not licensed with the code. A fork is welcome, under another name and another logo, so nobody ends up installing a modified build thinking it is this one.

## Links

* Report a problem: https://github.com/OnlyAlexRP/RipsawStudio/issues/new/choose
* Releases: https://github.com/OnlyAlexRP/RipsawStudio/releases
* Website: https://onlyalexrp.itch.io/ripsaw-studio

## Development

Written by OnlyAlexRP, with the assistance of Claude AI for code restructuring and optimisation prior to publication.
