using System.Text.Json.Nodes;
using Android.Content;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// The "hey Delta" model on the phone, and retraining it on Delta.
///
/// The app ships with a model (assets/wakeword/hey_delta.onnx). "Retrain with my voice" uploads
/// the recordings Delta doesn't have yet ("Teach it your voice" takes, and what the listener
/// kept), then starts a retrain there. When Delta keeps a better model it says so with a
/// notification (kind "wakeword"); <see cref="UpdateAsync"/> downloads it into the app's files
/// folder, and the listener restarts on it. Delta only ever hands out a model that beat the
/// previous one on held-out audio.
/// </summary>
public static class WakeWordModels
{
    private const string VersionKey = "wakeWordModelVersion";

    private static string LocalPath(Context context) => Path.Combine(context.FilesDir!.AbsolutePath, "wakeword", "hey_delta.onnx");

    public static int LocalVersion => Preferences.Get(VersionKey, 0);

    /// <summary>The model to run: the downloaded one, else the one the app came with.</summary>
    public static byte[] Load(Context context)
    {
        var path = LocalPath(context);
        if (LocalVersion > 0 && File.Exists(path))
        {
            return File.ReadAllBytes(path);
        }
        using var stream = context.Assets!.Open("wakeword/hey_delta.onnx");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>Downloads Delta's model if it's newer than the phone's; restarts the listener on it. True if updated.</summary>
    public static async Task<bool> UpdateAsync(DeltaClient delta, CancellationToken ct = default)
    {
        var status = await delta.GetWakeStatusAsync(ct);
        var serverVersion = (int?)status["model"]?["version"] ?? 0;
        if (serverVersion <= LocalVersion)
        {
            return false;
        }
        var (version, model) = await delta.DownloadWakeModelAsync(ct);
        if (version <= LocalVersion || model.Length < 1000)
        {
            return false;
        }
        var context = Android.App.Application.Context;
        var path = LocalPath(context);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path + ".part", model, ct);
        File.Move(path + ".part", path, overwrite: true);
        Preferences.Set(VersionKey, version);
        Android.Util.Log.Info("DeltaWake", $"wake word model v{version} installed");
        if (WakeWordListener.IsRunning)
        {
            WakeWordListener.Stop();
            WakeWordListener.Start(context);
        }
        return true;
    }

    /// <summary>
    /// Uploads the recordings Delta doesn't have, then starts a retrain. <paramref name="progress"/>
    /// gets lines for the status label. Returns Delta's status after starting.
    /// </summary>
    public static async Task<JsonObject> RetrainAsync(DeltaClient delta, Action<string> progress, CancellationToken ct = default)
    {
        var context = Android.App.Application.Context;
        var have = await delta.GetWakeRecordingsAsync(ct);
        var haveVoice = (have["voice"]?.AsArray() ?? []).Select(n => (string?)n).ToHashSet();
        var haveRoom = (have["room"]?.AsArray() ?? []).Select(n => (string?)n).ToHashSet();

        var uploads = new List<(string Kind, string Name, string Path)>();
        if (context.GetExternalFilesDir("wakeword-voice") is { } voice && voice.Exists())
        {
            foreach (var session in voice.ListFiles() ?? [])
            {
                foreach (var take in session.ListFiles() ?? [])
                {
                    var name = $"{session.Name}/{take.Name}";
                    if (take.Name!.EndsWith(".wav", StringComparison.Ordinal) && !haveVoice.Contains(name))
                    {
                        uploads.Add(("voice", name, take.AbsolutePath));
                    }
                }
            }
        }
        if (WakeWordBursts.Folder(context) is { } room && room.Exists())
        {
            foreach (var file in room.ListFiles() ?? [])
            {
                if (file.IsFile && file.Name!.EndsWith(".wav", StringComparison.Ordinal) && !haveRoom.Contains(file.Name))
                {
                    uploads.Add(("room", file.Name, file.AbsolutePath));
                }
            }
        }

        for (var i = 0; i < uploads.Count; i++)
        {
            progress($"Sending recordings to Delta: {i + 1} of {uploads.Count}…");
            var (kind, name, path) = uploads[i];
            byte[] wav;
            try
            {
                wav = await File.ReadAllBytesAsync(path, ct);
            }
            catch (IOException)
            {
                continue;  // rotated out while uploading
            }
            await delta.UploadWakeRecordingAsync(kind, name, wav, ct);
        }
        var total = haveVoice.Count + haveRoom.Count + uploads.Count;
        if (haveVoice.Count == 0 && !uploads.Any(u => u.Kind == "voice"))
        {
            throw new InvalidOperationException("Record \"Teach it your voice\" first: retraining needs your takes.");
        }
        progress($"Delta has {total} recordings. Starting the retrain…");
        return await delta.StartWakeRetrainAsync(ct);
    }

    /// <summary>A line for Settings describing Delta's retrain status.</summary>
    public static string Describe(JsonObject status)
    {
        var state = (string?)status["state"];
        var step = (string?)status["step"] ?? "";
        var result = (string?)status["result"];
        var model = LocalVersion > 0 ? $"Using your trained model (v{LocalVersion})." : "Using the model the app came with.";
        return state switch
        {
            "running" => $"Retraining on Delta (about an hour; you'll get a notification). Now: {StepText(step)}",
            "done" => $"{model} Last retrain: {result}",
            "failed" => $"{model} Last retrain failed: {result}",
            _ => model,
        };
    }

    private static string StepText(string step)
    {
        var colon = step.IndexOf(':');
        return colon > 0 ? step[(colon + 1)..].Trim() : step;
    }
}
