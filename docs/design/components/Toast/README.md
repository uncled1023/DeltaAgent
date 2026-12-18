# Toast

A short confirmation that floats above the input bar for 3 seconds: "Reminder set for 7:00", "Marked done · Undo".

**Anatomy**: `surface-raised` pill (`radius-full`), `shadow-float`, a 20px icon in `success` or `accent-text`, label in `secondary` `ink`, optional tertiary action ("Undo") in `accent-text`. Slides up 180ms, fades out 150ms.

**Rules**: one at a time; never for errors that need action (use a `Banner` or a `confirm` Sheet); words say what happened in the past tense.
