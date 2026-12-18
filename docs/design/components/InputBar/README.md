# InputBar

How you talk to Delta, in the chat and the overlay: a lifted pill with "+", the text field, and one round action.

**Anatomy**: `surface-raised` pill, `radius-xl`, `shadow-float`, padding 6px; "+" ghost `IconButton` (28px glyph) on the left; field in `body` 17px, placeholder "Ask Delta" in `ink-muted`; the `action` IconButton on the right (mic → send → stop). Suggestion chips sit in a row above it; attachment chips above those.

**Behaviour**: "+" opens the tray (camera, photos, files as round `tray` buttons) and turns into a close icon; while listening the field shows your words as you speak and the action turns red with stop.

**Rules**: never a rectangular or underlined field; one action button, never separate mic and send.
