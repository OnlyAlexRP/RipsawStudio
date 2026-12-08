# "What's new" window: art direction

This file is the rule book. Every version follows it exactly: a new version adds its cards and
its pictures, it never changes the layout, the colours or the way the pictures are made.

## When it shows

- Once, on the first launch of a new major.minor version (`AppSettings.LastSeenVersion`).
- Never on a first install: everything is new then.
- Never when Windows opened the app at start-up (`StartWithWindows.LaunchedByIt`): it waits for
  an opening by hand.
- Only if the version has an entry in `WhatsNewForm.Notes` and its pictures are installed.

## The window (UI/WhatsNewForm.cs)

All sizes are pixels at 100 %.

| Part | Rule |
|---|---|
| Window | 784 × 667, borderless, `Theme.Shell` fill, 1 px `Theme.CardBorder` edge, Windows 11 rounded corners, centred on the main window |
| Margin | 32 on every side |
| Header | "What's new in Ripsaw Studio {version}", `Theme.BodyBold`, `Theme.Accent` |
| Picture | 720 × 405, 14 below the header, 8 px radius, `Theme.Rail` behind it, 1 px `Theme.CardBorder` edge |
| Title | 24 below the picture, interface face 15 pt bold, `Theme.Text`, one line |
| Body | 6 below the title, `Theme.Large`, `Theme.TextDim`, **two lines at most in every language** |
| Progress | bottom left: current card = 22 × 8 accent pill, others = 8 × 8 `Theme.Track` dots, 8 apart |
| Buttons | bottom right, right to left: "Next" (accent, "Let's go" on the last card), "Back" (normal, from the second card), "Skip" (ghost, not on the last card); 8 apart |
| Keys | Esc closes, Right / Enter / Space next, Left back |

## Cards

- 3 cards, 4 at most. One feature per card, the biggest first.
- Title: a few words, no full stop. Body: what it is and where to find it, written as an
  instruction ("In Captures, open a clip and click Edit: ..."). Translations are natural in each
  language, never word for word, and each must fit on two lines.

## Pictures

- PNG, exactly 720 × 405, shown 1:1 (no scaling at display).
- `WhatsNew/<version>/<language>/<n>.png` for a picture with interface text (one per language:
  en, fr, es, de, ru, zh-Hans, zh-Hant, ja), `WhatsNew/<version>/<n>.png` when it is the same
  for every language.
- **Identical in every language except the interface text**: same clip, same frame, same marks,
  same volumes, same window size, same crops, scales and positions. Crops are anchored on a
  control's position, never on a fixed y that a longer text above could move. Check it: between
  two languages only text areas may differ (about 1 to 2 % of the pixels).
- One clip per version, the same in all its pictures, opened from an isolated folder so no other
  capture shows. 1.8: `Replay_2026-12-18_15-49-18` (GTA VI) at 0:26, cut 0:26 to 0:56, Game 100 %,
  Microphone 140 % (a copy with its sound duplicated on a second track for the screenshots).
- Two picture styles only:
  1. **Full bleed**: the editor or a window filling the frame, the game picture above the UI.
  2. **Stage**: the clip's frame blurred (radius 12) and dimmed to 38 % brightness, with the UI
     pieces floating on it at 1:1 on `Theme.Shell` cards (radius 10, padding 14, 1 px
     `Theme.CardBorder`, black shadow blurred 10 and dropped 6). Several windows cascade from top
     left to bottom right, front one last.
- No added text, arrows or badges in the pictures: the card's title and body do the talking.

## Making them

1. Capture in every language with the test harness (fake source only, never the capture card,
   windows off screen and never activated): the editor on the clip (`RIPSAW_HARNESS_WN=1`) and
   the settings pages (`RIPSAW_HARNESS_PAGES`), with the Records, Replay and Screenshots folders
   pointed at the isolated folder.
2. `python WhatsNew/tools/compose.py WhatsNew/<version>` builds every picture with the same
   crops for each language.
3. Check the dialog in several languages (`RIPSAW_HARNESS_WNFORM=1`) and the pixel comparison.
