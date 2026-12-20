# Live tracking from USPS, UPS and FedEx: signing up

Delta reads shipping emails and the Informed Delivery digests on its own. With
a carrier's API keys, it also asks that carrier directly for each package on
its way (`CarrierTracking.cs`). It checks every 2 hours, and every 30 minutes
once a package is out for delivery or waiting for pickup. Status changes
between emails then show up on the cards and in the reminders.

Each carrier is separate and optional. A carrier without keys is skipped. All
three are free for this much tracking. The sites, and what they ask for, can
change; the steps below are as of November 2026.

## What to put where

For each carrier, a file in Delta's data folder (`<data>`):

| Carrier | File |
|---|---|
| USPS | `usps-api.json` |
| UPS | `ups-api.json` |
| FedEx | `fedex-api.json` |

Each one holds the two values the carrier's site gives you:

```json
{ "clientId": "…", "clientSecret": "…" }
```

Like the other keys in that folder, only the server can read them. Delta never
shows them, sends them anywhere but the carrier, or logs them.

## USPS

1. Go to [developers.usps.com](https://developers.usps.com/getting-started).
   Its first step sends you to the **Customer Onboarding Portal (COP)**,
   where you sign in with a USPS business account or make one (free). The
   portal sets the account up for the APIs.
2. In the portal, open **My Apps** and create an app. Its default product
   includes **Tracking**.
3. Open the app and copy the **Consumer Key** (`clientId`) and **Consumer
   Secret** (`clientSecret`) from its **Credentials** section into
   `usps-api.json`.

Delta uses USPS Tracking 3.2. Tracking 3.0 is closed to new users.

## UPS

1. Go to [developer.ups.com](https://developer.ups.com) and sign in with a
   ups.com account.
2. **Create an application.** UPS may ask for a UPS account number to link;
   if so, a free one can be opened during the same sign-up.
3. Add the **Tracking** API to the application.
4. Copy its **Client ID** and **Client Secret** into `ups-api.json`.

## FedEx

1. Go to [developer.fedex.com](https://developer.fedex.com) and sign up.
2. **Create an API project** and choose the **Track API**. It may ask for a
   FedEx account number.
3. Take the project's **production** keys, not the test ones: the
   **API Key** (`clientId`) and **Secret Key** (`clientSecret`). Put them in
   `fedex-api.json`.

## Checking that it works

On the server, from Delta's folder (`<apps>\app`), with any real tracking
number from that carrier:

```bash
./Delta.Agent.exe track ups 1Z...
```

It prints which carriers have keys, then the carrier's own answer for that
number. If the keys are wrong, it prints the carrier's error. Once it works,
there's nothing to restart: Delta uses the keys on its next pass.

`./Delta.Agent.exe track` with no number checks the packages that are due now
and says how many changed.

## How Delta uses the answers

- **What it asks:** each package Delta already knows about from an email or a
  digest, with a tracking number from a carrier that has keys, that isn't
  delivered, returned or cancelled, and is from the last 45 days.
- **Reading the answer:** only when it's different from the last one. The
  quarantined model (no tools, a fixed schema) reads it into the same kind of
  update a shipping email gives: status, expected day, where it is, signature
  needed, pickup-by date. The carriers' formats differ and change, so
  nothing depends on their field names.
- **Where updates go:** into the package's history (source "carrier"). From
  there they reach the cards, the pickup reminders and the problem alerts.
