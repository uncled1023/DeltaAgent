# Sheet

Delta's dialog: a bottom sheet over the `veil`. It replaces every stock Android dialog and action sheet (no white popups).

**Kinds**
- `choices` — a title in `headline`, then rows (icon badge + label) for each option; tapping one acts and closes. Used for "+" in chat, "Track something", a loop's actions.
- `confirm` — title, one or two lines of `secondary`, then a full-width primary (or destructive) button and a tertiary "Cancel". Used before anything that can't be undone.
- `form` — a title and up to three fields; the primary button saves.

**Anatomy**: `surface-raised`, top corners `radius-xl`, `shadow-float`, a 36×4px `hairline` grab handle centred at the top, padding `space-5`, bottom padding includes the gesture bar. Rises in 220ms ease-out; dismisses by swipe down, tapping the veil, or back.

**Rules**: one sheet at a time; never more than six choices (use a page); the destructive button names the action ("Forget topic"), never "OK".
