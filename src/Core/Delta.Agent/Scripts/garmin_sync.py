#!/usr/bin/env python3
"""
Garmin Connect sync helper for DeltaAgent (modeled on transcribe.py).
Uses `garth` + `garminconnect` in Delta's Python venv so OAuth/SSO tokens persist in <data>/garmin
without re-prompting for MFA.

Usage:
  python garmin_sync.py --tokens <dir> --days 3 --out <file.json>
  python garmin_sync.py --tokens <dir> --login   # interactive one-time sign-in
"""
import argparse
import datetime as dt
import json
import os
import sys


def safe_get(fn, *args, default=None):
    try:
        return fn(*args)
    except Exception:
        return default


def login(token_dir: str) -> None:
    import getpass
    import garth

    os.makedirs(token_dir, exist_ok=True)
    email = input("Garmin email: ").strip()
    password = getpass.getpass("Garmin password: ")
    garth.login(email, password)
    garth.save(token_dir)
    print(f"Saved Garmin tokens to {token_dir}")


def sync(token_dir: str, days: int, out_path: str) -> None:
    from garminconnect import Garmin

    client = Garmin()
    client.login(token_dir)
    # Persist refreshed OAuth tokens back to disk.
    try:
        client.garth.dump(token_dir)
    except Exception:
        pass

    today = dt.date.today()
    out_days = []
    for offset in range(days):
        day = today - dt.timedelta(days=offset)
        iso = day.isoformat()

        stats = safe_get(client.get_stats, iso) or {}
        sleep = safe_get(client.get_sleep_data, iso) or {}
        hrv = safe_get(client.get_hrv_data, iso) or {}
        bb = safe_get(client.get_body_battery, iso) or []

        daily_sleep = (sleep.get("dailySleepDTO") or {}) if isinstance(sleep, dict) else {}
        sleep_sec = daily_sleep.get("sleepTimeSeconds")
        deep_sec = daily_sleep.get("deepSleepSeconds")
        rem_sec = daily_sleep.get("remSleepSeconds")
        sleep_scores = daily_sleep.get("sleepScores") or {}
        sleep_score = (sleep_scores.get("overall") or {}).get("value") if isinstance(sleep_scores, dict) else None

        hrv_summary = (hrv.get("hrvSummary") or {}) if isinstance(hrv, dict) else {}
        bb_high = stats.get("bodyBatteryHighestValue")
        bb_low = stats.get("bodyBatteryLowestValue")
        bb_now = stats.get("bodyBatteryMostRecentValue")
        if bb_now is None and isinstance(bb, list) and bb:
            last = bb[-1]
            if isinstance(last, dict):
                # [[time, level], ...]: the latest level ("charged" is how much it went up, not where it is).
                levels = [v[1] for v in (last.get("bodyBatteryValuesArray") or []) if isinstance(v, list) and len(v) > 1 and v[1] is not None]
                bb_now = levels[-1] if levels else None

        active_sec = (stats.get("moderateIntensityMinutes") or 0) + 2 * (stats.get("vigorousIntensityMinutes") or 0)
        out_days.append({
            "day": iso,
            "sleepMinutes": int(round(sleep_sec / 60)) if sleep_sec else None,
            "deepMinutes": int(round(deep_sec / 60)) if deep_sec else None,
            "remMinutes": int(round(rem_sec / 60)) if rem_sec else None,
            "sleepScore": int(sleep_score) if sleep_score is not None else None,
            "bodyBatteryHigh": int(bb_high) if bb_high is not None else None,
            "bodyBatteryLow": int(bb_low) if bb_low is not None else None,
            "bodyBatteryNow": int(bb_now) if bb_now is not None else None,
            "restingHr": int(stats["restingHeartRate"]) if stats.get("restingHeartRate") else None,
            "hrvStatus": hrv_summary.get("status"),
            "hrvMs": float(hrv_summary["lastNightAvg"]) if hrv_summary.get("lastNightAvg") else None,
            "avgStress": int(stats["averageStressLevel"]) if stats.get("averageStressLevel") else None,
            "steps": int(stats["totalSteps"]) if stats.get("totalSteps") is not None else None,
            "activeMinutes": int(active_sec) if active_sec else None,
        })

    out_workouts = []
    start_iso = (today - dt.timedelta(days=days)).isoformat()
    activities = safe_get(client.get_activities_by_date, start_iso, today.isoformat()) or []
    for a in activities:
        if not isinstance(a, dict) or not a.get("activityId"):
            continue
        start_time = a.get("startTimeGMT") or a.get("startTimeLocal")
        if not start_time:
            continue
        if " " in start_time and "T" not in start_time:
            start_time = start_time.replace(" ", "T") + ("Z" if a.get("startTimeGMT") else "")
        out_workouts.append({
            "externalId": str(a["activityId"]),
            "start": start_time,
            "durationMinutes": round(float(a.get("duration") or 0) / 60.0, 1),
            "activityType": (a.get("activityType") or {}).get("typeKey") or a.get("activityName") or "workout",
            "distanceMeters": float(a["distance"]) if a.get("distance") else None,
            "avgHr": int(round(a["averageHR"])) if a.get("averageHR") else None,
            "calories": int(round(a["calories"])) if a.get("calories") else None,
            "trainingLoad": float(a["activityTrainingLoad"]) if a.get("activityTrainingLoad") else None,
        })

    payload = {"days": out_days, "workouts": out_workouts, "samples": []}
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(payload, f)


def login_stdin(token_dir: str) -> int:
    """
    Non-interactive sign-in driven by Delta's Web UI (reads JSON on stdin so credentials never appear in argv).
    Accepts:
      - {"email": "...", "password": "..."}  -> logs in; returns {"status":"ok"} or {"status":"mfa_required"}
      - {"mfaCode": "123456"}                -> completes a pending MFA login; returns {"status":"ok"}
      - {"oauth1": "...", "oauth2": "..."}   -> imports existing garth token JSON strings and validates them
    """
    import pickle

    os.makedirs(token_dir, exist_ok=True)
    pending_file = os.path.join(token_dir, ".mfa_pending.pkl")
    raw = sys.stdin.read()
    try:
        req = json.loads(raw or "{}")
    except Exception as exc:
        print(json.dumps({"status": "error", "error": f"Invalid login payload: {exc}"}))
        return 1

    try:
        import garth
    except ImportError:
        print(json.dumps({
            "status": "error",
            "error": "garth/garminconnect are not installed in Delta's Python venv. Re-run install-service.ps1 as Administrator.",
        }))
        return 1

    # Option 1: Direct OAuth token import (paste oauth1_token.json + oauth2_token.json)
    if req.get("oauth1") or req.get("oauth2"):
        oauth1 = (req.get("oauth1") or "").strip()
        oauth2 = (req.get("oauth2") or "").strip()
        if not oauth1 or not oauth2:
            print(json.dumps({"status": "error", "error": "Provide both oauth1_token.json and oauth2_token.json."}))
            return 1
        try:
            json.loads(oauth1)
            json.loads(oauth2)
        except Exception as exc:
            print(json.dumps({"status": "error", "error": f"Token JSON is invalid: {exc}"}))
            return 1
        with open(os.path.join(token_dir, "oauth1_token.json"), "w", encoding="utf-8") as f:
            f.write(oauth1)
        with open(os.path.join(token_dir, "oauth2_token.json"), "w", encoding="utf-8") as f:
            f.write(oauth2)
        try:
            client = garth.Client()
            client.load(token_dir)
            account = getattr(client, "username", None) or (req.get("account") or "").strip() or "Garmin Connect"
            print(json.dumps({"status": "ok", "account": account}))
            return 0
        except Exception as exc:
            for fname in ("oauth1_token.json", "oauth2_token.json"):
                p = os.path.join(token_dir, fname)
                if os.path.exists(p):
                    os.remove(p)
            print(json.dumps({"status": "error", "error": f"Garmin didn't accept those tokens: {exc}"}))
            return 1

    # Option 2: Resume pending MFA login
    mfa_code = (req.get("mfaCode") or "").strip()
    if mfa_code:
        if not os.path.exists(pending_file):
            print(json.dumps({"status": "error", "error": "No Garmin MFA sign-in is waiting. Start sign-in again."}))
            return 1
        try:
            with open(pending_file, "rb") as f:
                saved = pickle.load(f)
            client = garth.Client()
            client.resume_login(saved["state"], mfa_code)
            client.dump(token_dir)
            account = saved.get("email") or getattr(client, "username", None) or "Garmin Connect"
            try:
                os.remove(pending_file)
            except OSError:
                pass
            print(json.dumps({"status": "ok", "account": account}))
            return 0
        except Exception as exc:
            print(json.dumps({"status": "error", "error": f"Garmin MFA sign-in failed: {exc}"}))
            return 1

    # Option 3: Email + password login (with return_on_mfa=True)
    email = (req.get("email") or "").strip()
    password = req.get("password") or ""
    if not email or not password:
        print(json.dumps({"status": "error", "error": "Garmin email and password are required."}))
        return 1
    try:
        client = garth.Client()
        result = client.login(email, password, return_on_mfa=True)
        if isinstance(result, tuple) and len(result) == 2 and result[0] == "needs_mfa":
            with open(pending_file, "wb") as f:
                pickle.dump({"email": email, "state": result[1]}, f)
            print(json.dumps({"status": "mfa_required", "account": email}))
            return 0
        client.dump(token_dir)
        if os.path.exists(pending_file):
            try:
                os.remove(pending_file)
            except OSError:
                pass
        print(json.dumps({"status": "ok", "account": email}))
        return 0
    except Exception as exc:
        print(json.dumps({"status": "error", "error": f"Garmin sign-in failed: {exc}"}))
        return 1


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--tokens", required=True)
    parser.add_argument("--days", type=int, default=3)
    parser.add_argument("--out", default="")
    parser.add_argument("--login", action="store_true")
    parser.add_argument("--login-stdin", action="store_true")
    args = parser.parse_args()

    if args.login:
        login(args.tokens)
        return 0
    if args.login_stdin:
        return login_stdin(args.tokens)
    if not args.out:
        print("--out is required unless --login is set", file=sys.stderr)
        return 2
    sync(args.tokens, args.days, args.out)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
