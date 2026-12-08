# Store pictures (Microsoft Store, itch.io): art direction

This file is the rule book for the pictures that present Ripsaw Studio as a whole. They follow
the "What's new" art direction (`WhatsNew/DESIGN.md`) and add a caption, since nothing stands
next to them to explain what they show.

## Format

- PNG, 1920 × 1080 (the Microsoft Store asks for at least 1366 × 768, 1920 × 1080 recommended;
  itch.io takes them as they are).
- One set per language: en, fr, es, de, ru, zh-Hans, zh-Hant, ja. Upload each set to the Store
  listing of its language.
- 9 pictures, in this order (`Store/tools/texts.py`, `ORDER`): live preview, clip editor,
  instant replay and shortcuts, Captures and the player, recording, microphone track, frame
  generation, picture controls, languages.

## Every picture

| Part | Rule |
|---|---|
| Eyebrow | the app icon 34 px, then "RIPSAW STUDIO" Segoe UI Bold 20 px, `Theme.Accent`, 120 px from the left, 84 from the top |
| Headline | 58 px bold, `Theme.Text`, one line in every language |
| Line under it | 28 px regular, `Theme.TextDim`, two lines at most |
| Faces | Segoe UI; Microsoft YaHei for zh-Hans, Microsoft JhengHei for zh-Hant, Yu Gothic for ja (the app's own faces) |
| Stage | the clip's first frame, blurred (radius 18) and dimmed to 38 % brightness |
| Pieces | panel groups and windows on `Theme.Shell` cards (radius 12, padding 18, 1 px `Theme.CardBorder`, black shadow blurred 16 and dropped 10); whole windows have no padding |
| Scale | 1:1 to 1.6: large enough to read on a Store thumbnail, never larger |
| Content | starts at y = 300 in every language (below the tallest caption), so a longer caption never moves the pieces |

- The first picture is the game itself, full bleed, with the caption at the bottom left over a
  dark gradient: while you play, Ripsaw shows nothing else.
- The text is natural in each language, never word for word, with the app's own words for its
  features (`Strings.cs`). No dash in the middle of a sentence.
- No arrows, badges or added marks on the interface.

## Game footage

- One clip, the same in every picture. 1.8: `Replay_2026-12-18_15-49-18` (GTA VI trailer),
  **only 0:26 to 1:04**: the rest holds logos, the publisher's titles, the release date and
  burnt-in subtitles. That part is copied, under the clip's own name and with its sound on two
  tracks, into an isolated folder, so the player's strip, the Captures thumbnails and the stage
  show game pictures only, and no other capture shows.
- Nothing personal: crops stop before the folder fields (they show the Windows user name), and
  device lists that are empty on the test PC are left out.

## Identical in every language

Same clip, same frames, same marks and volumes, same crops, scales and positions: only the
interface text and the caption change. Crops are anchored on controls (`anchors-<page>.txt`
written by the harness), never on a fixed y that a longer text above could move. The languages
picture is the same in every set except its caption.

## Making them

1. Capture in every language with the test harness (fake source only, never the capture card,
   windows off screen and never activated): `store.sh <languages>` takes the settings pages
   with their anchors, the editor (marks 0:16 to 0:31, frame 0:21) and the player (0:14.5).
2. `python Store/tools/compose.py <output folder>` builds the nine pictures of every language.
3. Check a few languages side by side, and the pixel comparison between two languages.
