## What this changes

<!-- One or two sentences. Link the issue if there is one: Fixes #123 -->

## How it was tested

<!-- Which capture card, which format, which encoder. Say so plainly if you have no card and could not test the capture path. -->

- [ ] `dotnet build -c Release` passes
- [ ] Tested with a real capture card
- [ ] `RipsawStudio.exe --encoder-test <dir> --quiet` still passes (recording or encoder changes only)
- [ ] Interface strings go through `Tr(...)` and are translated in `Strings.cs` (interface changes only)

## Anything to know

<!-- Trade-offs, things left undone, a frame path that got slower. -->
