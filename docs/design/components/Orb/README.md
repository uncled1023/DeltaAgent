# Orb

Delta itself: a glass sphere with coloured light drifting inside, a beating heart, a luminous double ring, and a wave ring while it listens or speaks. It is the one bright thing on screen and always sits centred.

**Placement**: `orb-hero` (220px) alone in the middle of the screen with the greeting below it (a fresh conversation, the overlay); `orb-stage` (130px) top-centre with the status under it once a conversation is going; 30px inline in the Today ask bar. Never in a card, never with a background or border, never cropped (its glow stays inside its own square).

**States** (colour and motion, eased over ~0.4s): idle (blues drifting, slow breath), listening (cyan; the ring swells with your voice), thinking (violet; two arcs circling, sparks), speaking (ripples pulsing with the words), happy (green bounce after an action), concerned (amber), offline (grey and still), error (red flicker, then idle).

**Status line**: `secondary` `ink-secondary` under the orb, saying what Delta is doing in plain words ("Listening", "Checking your calendar", "Answering").

**Rules**: tap the orb to talk (or stop); keep 60fps when large, 30fps when small; respect reduced motion (hold a still frame).
