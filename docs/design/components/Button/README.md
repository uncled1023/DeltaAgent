# Button

Pill buttons for actions inside cards, sheets and settings: primary (filled Delta blue), secondary (soft), tertiary (text) and destructive.

**Use**
- `primary` for the one action a card or sheet exists for ("Save", "Set reminder"). At most one per view.
- `secondary` beside a primary, or alone when the action is optional ("Connect", "Show earlier").
- `tertiary` for low-weight actions and "Cancel" in sheets.
- `destructive` only to confirm something that can't be undone ("Forget topic"), always in a confirmation sheet.

**Anatomy**: height `control-lg` (52px) or `control-sm` (36px) for compact; `radius-full`; label in `body-strong`; optional leading Material Symbol at 20px. Primary: `accent` fill, `on-accent` label. Secondary: `accent-soft` fill, `accent-text` label. Tertiary: no fill, `accent-text`. Destructive: `danger-fill`, `on-accent`.

**States**: pressed darkens the fill by one step (`surface-alt` for tertiary); disabled at 40% opacity; busy shows the label with a small spinner, never a blank button.

**Don't**: stack two primaries; use square or 8px corners; put buttons on the orb stage; use buttons for the mic or send (that's `IconButton`).
