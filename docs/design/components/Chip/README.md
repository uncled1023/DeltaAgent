# Chip

Small pills: suggestions ("What's my day look like?"), toggles ("Ask about Chrome"), status ("Online", "Overdue"), tool chips under a reply, and attachment chips.

**Kinds**
- `suggestion` — `control-sm` height, `accent-soft` fill, `accent-text` label in `secondary`. Tapping sends or fills the input.
- `toggle` — like suggestion with a leading icon; selected = `accent` fill, `on-accent` label, check icon.
- `status` — compact (24px), `success-soft`/`warning-soft`/`danger-soft` fill with the matching text colour. Always a word, never colour alone.
- `tool` — 24px, `accent-soft` fill, 13px icon + `caption` label ("calendar", "web").
- `attachment` — `surface-raised` fill, 40px thumbnail at `radius-sm`, name, close icon.

**Rules**: `radius-full`; chips sit in one scrolling row, never wrapping into a wall; `space-2` between chips.
