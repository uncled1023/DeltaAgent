# IconButton

Round buttons that are just an icon: the primary action (mic / send / stop), ghost buttons in headers, and the tray buttons behind "+".

**Kinds**
- `action` — `control-lg` (52px) circle, `accent` fill, `on-accent` icon. One per input bar. It is a mic when there's nothing to send, send when there is, and becomes `danger-fill` with a stop icon while listening.
- `ghost` — `control-md` (44px), no fill, `ink-secondary` icon; `surface-alt` when pressed. Headers (history, new conversation), "+", close.
- `tray` — 56px circle, `surface-alt` fill, `accent-text` icon, `shadow-float` when over the veil. Camera, photos, files.

**Rules**: always round (`radius-full`); icon 24px Material Symbols Rounded (28px for "+"); every icon button has an accessible label; never add a text label beside a tray button.
