# Phone control

Alarms, timers, reminders, Do Not Disturb, ringer mode and the flashlight are
done by the **Delta app itself** (`PhoneCommands.cs`, phone
`PhoneCommandRunner.cs`). Delta never does them through Home Assistant.
- **Sending:** Delta sends a command through the channel its notifications use
  (the outbox the app long-polls; kind `command`, never shown as a
  notification).
- **Doing it:** the app runs the command with the same code it uses offline
  (`PhoneActions`). With the app open, that's the Clock app's own alarm or
  timer. In the background, it's Delta's own exact alarm.
- **Answering:** the app reports at `POST /api/commands/{id}` what it did
  ("alarm set for 6:30 AM"), and Delta tells you that.
- **When it can't:**
  - No app listening (it long-polls every 50 s while connected), or none
    answering within 8 seconds: nothing is set, and Delta says the phone
    isn't connected.
  - The app can't do it: Do Not Disturb and silent mode need **Do Not
    Disturb access** for Delta. The first time, a notification opens that
    setting. Delta passes on what the app said.
- **Stale commands:** the app ignores commands more than 2 minutes old (it
  was offline): an alarm set late is worse than none.
- **Reminders** also go on the Reminders list (`addTodo`, in the default
  workspace, whose Home Assistant has the list).

## What you can say

| Say | Tool | What happens |
|---|---|---|
| "Set an alarm for 6:30", "wake me up at 7" | `setAlarm` | A one-time alarm at the next 6:30 |
| "Set a timer for 10 minutes", "a pasta timer for 90 seconds" | `setTimer` | A timer |
| "Remind me to call mom at 9 pm" | `setReminder` | Within a day: a labelled alarm. Later: a notification at the time. Always: an item in **Reminders** |
| "Turn on do not disturb" / "…off" | `phoneSetting` | DND priority-only / off |
| "Put my phone on vibrate" / silent / normal | `phoneSetting` | Ringer mode |
| "Turn on my phone's flashlight" | `phoneSetting` | Flashlight on/off |

Reminders from the watch's **Remind me** menu, and from "remind me…" with
START, skip the model. `ReminderParser` works out the time on the phone, and
the phone sets the reminder itself (`setReminder` in its local tools). It
joins the Reminders list through the sync journal (`reminder.add`), now or
once Delta can be reached.

## The HA side

Delta doesn't use these scripts. They stay in Home Assistant for its own
Assist ("Delta fallback" agent) and the companion app.

The files live in `src/Connectors/HomeAssistant/` in this repo and are installed as:
- `src/Connectors/HomeAssistant/scripts_delta.yaml` → `/config/components/scripts/delta.yaml`
  (picked up by `script: !include_dir_merge_named components/scripts`)
- `src/Connectors/HomeAssistant/automations_delta.yaml` → `/config/components/automations/delta.yaml`
  (picked up by `automation: !include_dir_merge_list components/automations`)
- `src/Connectors/HomeAssistant/agent_prompt.txt`: the prompt of the "Delta fallback"
  Ollama agent (ministral-3:3b). It gives the model today's date, the next
  seven dates (small models get weekdays wrong otherwise), and when to use
  the phone tools.

After changing a YAML file, run **Developer tools → YAML → Reload scripts /
automations**. The six scripts and your phone's next-alarm sensor
(`sensor.<phone>_next_alarm`) are exposed to Assist.

The scripts send to `notify.mobile_app_phone`. Change `phone` to your phone's
name as the companion app registered it (Settings → Devices & services →
Mobile App), e.g. `notify.mobile_app_pixel_8`.

Notes:
- **Intent extras** use the companion app's `name:value:type` format. The
  label is passed as `String.urlencoded` so commas and colons in it are
  safe.
- **`intent_package_name: com.google.android.deskclock`** sends alarms and
  timers straight to Google Clock, with no app picker.
- **Testing with the model:** in a dry run the notify, calendar and to-do
  steps get `enabled: false`, and the script traces show what the model
  passed. Tested phrases: alarms ("6:30 tomorrow", "at 7"), timers
  ("10 minutes", "90 seconds" → 1.5 min), reminders (tonight, tomorrow noon,
  Wednesday, Friday), DND, vibrate, flashlight and next alarm. All were right
  once the prompt had the dates.
