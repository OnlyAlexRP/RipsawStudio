# Contributing to Ripsaw Studio

Thanks for taking the time. Ripsaw Studio is maintained by one person, so the most useful contributions are small, focused and easy to verify.

## Reporting a bug

Open an issue with the bug report template. The one thing that saves the most back and forth: **Settings > Save a report**, which writes `diagnostics.txt` to `%APPDATA%\RipsawStudio` with your card, formats, encoders, GPU and the last crash log. Attach it.

Capture bugs are hardware specific. Always say which card and which format (NV12, YUY2, MJPG) you are on, because the same code path behaves differently on each.

## Suggesting a feature

Use the feature request template. Ripsaw Studio has one job: getting a capture card's feed on screen and into a file, as directly as possible. Suggestions that add a second job, streaming above all, will be declined; that is OBS's work and the two run together fine.

## Building

You need the **.NET 8 SDK** and Windows. The project is x64 only.

**Install Git LFS before cloning.** The DLLs in `FrameGen` are stored with Git LFS, so without it you get 130-byte pointer files instead: the build still succeeds, then NVIDIA and FSR frame generation fail at runtime. The **Download ZIP** button has the same problem, so clone the repository rather than downloading it.

```
dotnet build -c Release
```

To build somewhere else, use `-o <dir>` rather than overriding `BaseIntermediateOutputPath`: the project's generated sources then compile twice and the build fails with CS0579.

Two checks run without a window, useful in a pull request:

```
RipsawStudio.exe --encoder-test <dir> --quiet   # encodes with every encoder found, writes encoder-test.txt
RipsawStudio.exe --inspect <file.mp4>           # writes <file>.txt with streams, duration and bitrate
```

Most changes to capture, recording or frame generation cannot be verified without a real card plugged in. If you do not have one, say so in the pull request and describe what you were able to test.

## Code

* Follow the file you are editing. Nullable reference types are on, `ImplicitUsings` is on, and comments are in English.
* No reformatting of code you are not changing: it hides the real diff.
* Interface strings go through `Tr(...)` from `Loc.cs`, never hardcoded, with their translations in `Strings.cs`. English is the source language; the other seven follow.
* Keep the preview path free of allocations per frame. Anything on the frame path is latency.

## Licence

By contributing, you agree that your contribution is licensed under the Apache License 2.0, like the rest of the project.
