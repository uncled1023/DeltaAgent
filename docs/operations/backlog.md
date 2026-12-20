# Delta backlog: ideas not built yet

What's been asked for or proposed and isn't built, in the order agreed on
2026-11-27. Each item says where the idea came from. When one is built, move
it to [delta.md](../architecture/delta.md) and delete it here.

Already built on branch `worktree-delta-learning`: the five steps of
[learning.md](../architecture/learning.md) (corrections, the watchtower, patterns,
reflection, self-tuning), phone actions through the app, standing
watches, packages and the post office, people profiles, and the watchtower's
missing checks (IDs expiring, emails left waiting, promises, double charges,
plans too close together, check-in), and the pattern gaps (lists, lights and
locks, calendar rhythms, what follows what, "is this right?", habits kept as
routines Delta runs, when briefs are opened), and spending (subscriptions, bills
and payments, price increases, a month's notice for bigger renewals).

## 1. Packages: what's left

Built on 2026-11-27 (see [delta.md](../architecture/delta.md#packages-and-the-post-office-packagescs)).
What's left:
- **Carrier tracking:** built 2026-11-28 (`CarrierTracking.cs`). It's off
  until the user signs up with each carrier and saves the keys: see
  [carrier-tracking.md](../connectors/carrier-tracking.md). Once keys are in, try it on a
  real number (`track <carrier> <number>`); the request formats follow the
  carriers' documentation but haven't been tried with real keys yet.
  - **Tried 2026-11-28:** UPS's "add app" form kept reloading after submit
    (likely Firefox's tracking protection blocking `fp.ups.com`; try with it
    off for developer.ups.com, or in Edge or Chrome). FedEx's account
    update was down. USPS keys need a separate business account. The user
    turned on every carrier's email notifications instead, which Delta
    already reads.

**Answered 2026-11-27:** the box is #118 at the Ridgeview post office. UPS,
FedEx, OnTrac and the other carriers deliver to the box or the house either
way, so only USPS needs the box number (built: the address check, see
[delta.md](../architecture/delta.md#packages-and-the-post-office-packagescs)).

**Answered 2026-11-28:** the user turned on Informed Delivery's email
alerts for all packages. They're read as shipping emails, so "available for
pickup" starts the 15-day clock without a photo of the slip. Only "Your
Daily Digest" emails are read as digests.

## 2. People: what's left

Built on 2026-11-27 (see
[delta.md](../architecture/delta.md#people-what-delta-learns-about-the-people-you-deal-with-peoplecs)).
"What someone usually needs from you" and drafting replies in the user's
voice were built the same day (see
[delta.md](../architecture/delta.md#what-someone-usually-needs-from-you-peopleneedscs)),
and package cards in chat with them
([delta.md](../architecture/delta.md#cards-under-a-chat-reply)). Nothing else is left here.

Robin's calendar was built on 2026-11-27 (see
[delta.md](../architecture/delta.md#calendars-yours-and-the-ones-shared-with-you-calendarreadercs)).

The council's calendar (`calendar.the_council`) was added the same day,
checked against HGC's.

## 3. Monarch: what's left

Connected and built on 2026-11-28 (see
[delta.md](../architecture/delta.md#monarch-your-finances-monarchcs)):
- the daily sync;
- spending from Monarch;
- running short before bills;
- double charges, price increases and the budget from transactions;
- the cash plan (what's free for the cards, what stays in checking);
- chat.

What's left:
- **Card statement balances:** Monarch has the balance but not the statement
  balance or due date, so a card paid in full each month is only planned for
  by its minimum (from its emails). Card statement emails with the full
  balance would fill this in.
- **Choosing the cash accounts and cushion** from the website (today:
  `CashCushion` and which accounts pay bills).

## 4. Self-tuning: what's left

Nothing: the memory threshold is now raised as well as lowered (2026-11-28,
from judging whether what came up was relevant; see
[delta.md](../architecture/delta.md#self-tuning-delta-measures-and-adjusts-itself-selftuningcs-tuningcs)).

## 5. After the deploy

Deployed 2026-11-27: the server (from this branch's worktree) and the phone
app (adb, 192.168.1.118). The branch isn't merged into `main` yet. What's
left:
- **Merge the branch** into `main` (a PR), so deploys come from `main` again.
- **Phone commands on the actual phone:** alarms, timers, Do Not Disturb,
  through the app.
- **Reading all six months of bill and delivery emails** (about 0.8M Haiku
  tokens). It's happening on its own now, 25 notices a pass. The
  shipping emails and digests for packages happen the same way, 15 a pass.
- **Real data building up:** corrections, reactions, the home history, list
  changes and brief opens. The learning steps, self-tuning, the people
  profiles and the "follows" patterns all get better with it.

## 6. Notes: what's left

Built on 2026-12-01 (see [delta.md](../architecture/delta.md#notes-what-you-save-to-keep-capturescs-capturetextcs-transcribercs)).
What's left:
- **Zoom, once HGC has its own account:** HGC's meetings run on the user's
  work Zoom for now, which Delta can't be connected to, so transcripts are
  downloaded (`.vtt`) or copied in by hand. Once HGC has its own Zoom (a paid
  plan: cloud recording, with audio transcripts on), a Server-to-Server OAuth
  app in it (scope `cloud_recording:read`) lets Delta pull each transcript
  when it's ready (the `recording.transcript_completed` webhook, or polling
  `/users/me/recordings`), with its meeting time and participants for the
  calendar match.
- **Telling voices apart in recordings:** Whisper gives the words, not who
  said them, so an in-person conversation has no speaker names. Speaker
  diarization (pyannote, in the same venv) would add "Speaker 1, 2…", to be
  named once.
- **Try it on the phone:** the recorder with the screen off for a whole
  meeting, and Share → Delta from Zoom, Drive and the recorder app.

## 7. Workspaces: siloed, end-to-end encrypted agents Delta can ask

Asked for on 2026-12-14. Work (on the work laptop, work API key) and HGC
(converted from personal Delta) become workspaces. Each has its own agent,
model account and settings. Delta asks them questions (`askWorkspace`) and
gets digests. Each result has a cleaned part the model may read and a part
end-to-end encrypted to the user's devices, which Delta only relays. Design
and build order: [workspaces.md](../architecture/workspaces.md).
