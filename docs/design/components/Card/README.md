# Card

The container for one thing on a page: a section of Today, a booking, a settings group. Flat `surface` on the ground, `radius-lg`, padding `space-4` (`space-5` for hero cards).

**Kinds**
- `card` — `surface`, no border, no shadow. Title in `headline`, optional eyebrow in `label` (`ink-secondary`).
- `tinted` — a hero card in a tone (`tone-blue` for weather, `tone-teal` for the next trip), text in the tone's ink. One tinted card per screen region.
- `glass` — `glass` over the veil or gradient only (the overlay's answer card). `radius-lg`, padding `space-5`.

**Rules**: cards are told apart from the ground by lightness, never by borders (night) or shadows; tapping a card opens what it's about (whole card is the target unless it holds rows, then each row is); `space-3` between stacked cards; never nest a card in a card (use `surface-raised` panels at `radius-md` instead).
