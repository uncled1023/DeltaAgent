"""Turns short recordings into words for Delta while someone waits (Ears.cs): what you say to the desktop app.

Stays running with its model loaded, which is what makes it quick: starting Python and loading Whisper takes longer than
the words do. One JSON line in, one out. Nothing is kept: Delta deletes the recording as soon as it has the answer.

    python listen.py [--model small.en] [--device auto|cpu|cuda]
    -> {"ready": true, "device": "cuda"}
    <- {"id": 1, "audio": "C:\\\\...\\\\heard.webm"}
    -> {"id": 1, "text": "What's on today?", "seconds": 2.1}   or   {"id": 1, "error": "..."}
"""

import argparse
import json
import sys

from transcribe import load


def say(answer: dict) -> None:
    print(json.dumps(answer), flush=True)


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--model", default="small.en")
    p.add_argument("--device", default="auto")
    p.add_argument("--language", default="en")
    a = p.parse_args()

    whisper, device = load(a.model, a.device)
    say({"ready": True, "device": device})
    for line in sys.stdin:
        if not line.strip():
            continue
        ask = json.loads(line)
        try:
            segments, info = whisper.transcribe(
                ask["audio"],
                language=a.language or None,
                beam_size=5,
                vad_filter=True,  # a recording with no speech in it gives no words, instead of invented ones
                condition_on_previous_text=False,
            )
            say({"id": ask["id"], "text": " ".join(s.text.strip() for s in segments).strip(), "seconds": round(float(info.duration or 0), 1)})
        except Exception as e:  # one bad recording isn't the end of listening
            say({"id": ask["id"], "error": f"{type(e).__name__}: {e}"})
    return 0


if __name__ == "__main__":
    sys.exit(main())
