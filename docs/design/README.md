Delta is a personal assistant, named after the calm, logical AI in Red vs Blue. Its look follows that character: a deep night-sky ground, quiet flat surfaces, and one bright thing on screen, the orb. Build every screen of the Delta app (MAUI) and its assistant overlay from these rules.

## Voice

- Speak to the user as "you"; Delta is "I" only in its own replies. Short, plain sentences.
- Say what happened or what to do: "Reminder set for 7:00", "Messenger needs you to log in". Errors say what failed and how to fix it.
- Sentence case everywhere ("Show earlier conversations"), no exclamation marks, no emoji.
- Status under the orb is a present participle: "Listening", "Checking your calendar", "Answering".

## Colour

- Night is the primary theme; Day mirrors it. Use only tokens: never a literal colour in app code.
- Pages that hold a conversation (chat, overlay) sit on a vertical gradient `ground-top` → `ground` → `ground-deep`. List pages (Today, Loops, Trips, More) use flat `ground`.
- Cards are `surface`; things lifted off them (input pill, sheets, user bubbles in Night) are `surface-raised`; pressed and tray fills are `surface-alt`. Tell layers apart by these steps of lightness, not borders.
- Delta blue has two jobs: `accent` as a fill (with `on-accent` text) and `accent-text` as text or icons on dark/light grounds. Soft fills use `accent-soft` with `accent-text`.
- Category colour comes from the `tone-*` pairs (fill + ink): blue events & weather, amber email & what you owe, teal travel, purple waiting & memory, pink people & birthdays, green tasks & done.
- Status uses `success`, `warning`, `danger` (+ `-soft` fills) and always carries a word or icon. `danger-fill` is the stop button and destructive confirms.
- The orb keeps its own colours (`orb-*`) in both themes.
- Every text colour meets 4.5:1 on the grounds its token note names, in both themes.

## Type

- Headings and numbers in Sora (`--font-display`): `greeting`, `title`, `metric` (tabular figures). Everything else in Figtree (`--font-sans`): `headline`, `body`, `body-strong`, `secondary`, `caption`, `label`.
- Delta's replies and messages are `body` (16/24). Card titles `headline`. Subtitles and chip labels `secondary`. Times and tool chips `caption`. Eyebrows `label`, uppercase, at most one per card.
- Bundle both families as TTFs in the app (`Resources/Fonts`) with the aliases `Display` and `Sans`.

## Shape

- Anything you tap is fully round: `radius-full` for buttons, icon buttons, chips, the input pill's action, toggles.
- Containers: `radius-lg` (24) for cards, grouped lists and the glass answer card; `radius-xl` (30) for the input pill and the top corners of sheets; `radius-md` (16) for panels inside a card and attachment chips; `radius-sm` (10) for thumbnails. `radius-xs` only for a bubble's tail corner.
- Never square corners, never 8px "default" corners.

## Space and size

- 4px grid: `space-1` … `space-8`. Page gutter and card padding `space-4`; hero cards `space-5`; `space-3` between cards; `space-6` between sections.
- Touch targets at least `control-md` (44). The main action is `control-lg` (52). Chips are `control-sm` (36).

## Depth and motion

- Cards cast no shadow. Only floating things use `shadow-float`: the input pill, sheets, toasts, the overlay's round buttons.
- Motion is quick and quiet: 150–250ms, ease-out in, ease-in out. Sheets rise 220ms; toasts slide 180ms; the orb moves continuously and eases colour over ~0.4s.
- Respect reduced motion: the orb holds a still frame, sheets fade instead of sliding.

## Dialogs

- Never use Android's stock dialogs, popup menus or action sheets. Every choice or confirmation is a `Sheet` (bottom sheet on `veil`).
- Choices: a `Sheet` of rows with tone badges. Confirmations: a `Sheet` with a primary (or `danger-fill`) button that names the action, and a tertiary "Cancel".
- Quick feedback after an action is a `Toast`. Persistent problems are a `Banner`.

## The orb

- Delta's identity. Centre it: `orb-hero` (220) alone mid-screen with the greeting for a fresh conversation and in the overlay; `orb-stage` (130) top-centre once a conversation is going. Never put it in a card or give it a background.
- Its state shows what Delta is doing (see `Orb`); the status line under it says it in words. Tap the orb to talk.

### Its shapes (chosen 2026-12-17)

`delta-shapes.html` is the reference: open it to see every state move, at every size. Everything draws it: the website's `js/shapes.js` (the chat and sign-in through `orb.js`, the desktop app, the `Orb` component's preview), and on the phone its port, `DeltaNetwork.cs` (the chat, the overlay, Room and loading). The icons (phone, widget, splash, watch, desktop) are drawn by `shapes.js` too, by the phone's `Resources/AppIcon/make_icons.py`, and are all the same: the resting orb with the corner-size network. It's the one exception to a network per size: resting, the smaller networks read as lumpy polyhedra rather than an orb.

- **It's the same orb, and it changes shape.** At rest it's today's 160 neurons: shell, middle layer, core. To become something else, neurons travel, split, and are absorbed, and links are cut and grown. Nothing is drawn on top and nothing is masked.
- **Every shape is one connected network with an inside**, never a hollow shell or a loose part. Only the question mark's dot is separate, and the links that break when it can't connect.
- **No face.** No pair of eyes, no mouth. Two matching openings look like a cartoon, however they're made.

| State | Shape |
| --- | --- |
| Resting | The orb |
| Ready, looking at you | The shell opens and you see the core; the whole orb turns to look |
| Listening | A sound wave through the middle, running in from the edges |
| Speaking | The same wave, running out from the center |
| Thinking | The two crystals |
| Needs you | Question mark |
| Done | Check mark |
| Can't connect | The orb, gray, with broken links |

- **The same everywhere.** Delta looks and acts the same on every device, work included: no ring, badge or color of its own there.
- **Each size has its own network**, simpler as it gets smaller; never scale the big one down: `full` (170 px and up), `corner` (70 to 170), `watch` (34 to 70), `taskbar` (below 34).
- **In the corner of the screen it hovers**, with nothing behind it. A dark background is an option, off by default. No dark edge around the neurons either, except a thin one for "can't connect", which is gray and would be lost on white. Only the icon in a light taskbar keeps its disc.
- **The check mark and question mark are thick**, and heavier still at the small sizes.
- **The sound is real in an app:** your microphone while listening, Delta's own voice while speaking. The page makes it up.

## Iconography

- Material Symbols Rounded, weight 400, 24px (20px in chips and buttons, 14px in tool chips), ligature names (`mic`, `send`, `event`). Icons take `ink`, `ink-secondary`, `accent-text` or a tone ink, never a literal colour.
- Icon-only buttons (headers, tray) carry accessible labels; tray buttons never show text beside the icon.
- No emoji in the UI; the only symbol in text is "📎" in the chat history note for attachments.

## Components

`Orb`, `Button`, `IconButton`, `Chip`, `Card`, `ListRow`, `Sheet`, `Toast`, `InputBar`, `Message`, `Banner`, `Badge`. Each component's guidelines say what it takes and when to use it.
