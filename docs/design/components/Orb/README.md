# Orb

Delta itself: a network of neurons and links that changes shape to show what Delta is doing (see "Its shapes" in the design README; `delta-shapes.html` is the reference). It is the one bright thing on screen and always sits centred.

**Placement**: `orb-hero` (220px) alone in the middle of the screen with the greeting below it (a fresh conversation, the overlay); `orb-stage` (130px) top-centre with the status under it once a conversation is going; 30px inline in the Today ask bar. Never in a card, never with a background or border, never cropped (its glow stays inside its own square).

**Sizes**: each size has a network of its own, simpler as it gets smaller; never scale the big one down. `full` from 170px (the hero), `corner` from 70 (the stage), `watch` from 34, `taskbar` below that (the ask bar).

**States** (shape, colour and motion, eased over ~0.4s): idle (the shell opens and it looks at you, glancing around and blinking), listening (cyan; a sound wave through the middle, running in from the edges with your voice), thinking (violet; the two crystals in turn), speaking (the same wave, running out from the centre with the words), done (a green check mark after an action), needs you (an amber question mark: a question for you, or something went wrong), can't connect (the orb, grey, with broken links).

**Status line**: `secondary` `ink-secondary` under the orb, saying what Delta is doing in plain words ("Listening", "Checking your calendar", "Answering").

**Rules**: tap the orb to talk (or stop); keep 60fps when large, 30fps when small; respect reduced motion (hold a still frame). No face: never a pair of eyes or a mouth.
