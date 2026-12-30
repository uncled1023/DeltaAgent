using Android.App;
using Android.Content;
using Android.Media;
using AndroidX.Core.App;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Records a voice note or a conversation for Delta's Notes. It keeps recording with the screen off or another app open (the
/// app's microphone service keeps the process alive and allowed to listen), shows a notification the whole time with a Stop
/// button, and lets go of "hey Delta" while it records. When it stops, the recording (AAC in .m4a, mono, 64 kbps: about 30 MB
/// an hour) goes to Delta, which transcribes it on its own machine and reads it. If sending fails, the file stays on the phone
/// and is sent again the next time the app starts.
/// </summary>
public static class NoteRecorder
{
    private const int NotificationId = 2400;
    private const string ActionStop = "com.deltaagent.phone.RECORD_STOP";
    private static readonly Lock Gate = new();
    private static MediaRecorder? s_recorder;
    private static IDisposable? s_wakeHold;
    private static string? s_path;
    private static DateTimeOffset s_started;
    private static string? s_note;
    private static string? s_workspace;
    private static string? s_into;

    /// <summary>Changes: started, stopped, sending, sent (note id), failed (message).</summary>
    public static event Action<string, string?>? Changed;

    public static bool IsRecording => s_recorder is not null;

    public static TimeSpan Elapsed => IsRecording ? DateTimeOffset.Now - s_started : TimeSpan.Zero;

    /// <summary>How loud it is now, 0–1 (for a level meter).</summary>
    public static double Level
    {
        get
        {
            try
            {
                return s_recorder is { } r ? Math.Min(1, r.MaxAmplitude / 20000.0) : 0;
            }
            catch (Java.Lang.IllegalStateException)
            {
                return 0;
            }
        }
    }

    private static string Folder => Path.Combine(Android.App.Application.Context.FilesDir!.AbsolutePath, "recordings");

    /// <summary>Starts recording. <paramref name="note"/>: what it is, in the user's words, sent with it.</summary>
    /// <summary><paramref name="workspace"/>: sealed for that workspace when it's sent, instead of going to Delta's notes. <paramref name="into"/>: whose notes, when it isn't.</summary>
    public static async Task StartAsync(string? note, string? workspace = null, string? into = null)
    {
        if (IsRecording)
        {
            return;
        }
        if (await Permissions.RequestAsync<Permissions.Microphone>() != PermissionStatus.Granted)
        {
            throw new InvalidOperationException("Delta needs the microphone permission to record.");
        }
        if (!AssistantService.IsRunning)
        {
            AssistantService.Start();  // the microphone service: recording goes on with the screen off
        }
        var hold = await WakeWordListener.HoldAsync();  // the mic to itself
        var context = Android.App.Application.Context;
        Directory.CreateDirectory(Folder);
        var started = DateTimeOffset.Now;
        var path = Path.Combine(Folder, $"Recording {started:yyyy-MM-dd HHmm}.m4a");
        var recorder = OperatingSystem.IsAndroidVersionAtLeast(31) ? new MediaRecorder(context) : new MediaRecorder();
        try
        {
            recorder.SetAudioSource(AudioSource.Mic);
            recorder.SetOutputFormat(OutputFormat.Mpeg4);
            recorder.SetAudioEncoder(AudioEncoder.Aac);
            recorder.SetAudioChannels(1);
            recorder.SetAudioSamplingRate(44100);
            recorder.SetAudioEncodingBitRate(64000);
            recorder.SetOutputFile(path);
            recorder.Prepare();
            recorder.Start();
        }
        catch
        {
            recorder.Release();
            hold.Dispose();
            throw;
        }
        lock (Gate)
        {
            s_recorder = recorder;
            s_wakeHold = hold;
            s_path = path;
            s_started = started;
            s_note = note;
            s_workspace = workspace;
            s_into = into;
        }
        ShowRecording(context);
        Changed?.Invoke("started", null);
    }

    /// <summary>Stops, and sends it to Delta unless <paramref name="discard"/> (then the file is deleted).</summary>
    public static void Stop(bool discard = false)
    {
        MediaRecorder? recorder;
        string? path;
        DateTimeOffset started;
        string? note;
        string? workspace;
        string? into;
        lock (Gate)
        {
            workspace = s_workspace;
            into = s_into;
            recorder = s_recorder;
            path = s_path;
            started = s_started;
            note = s_note;
            s_recorder = null;
            s_wakeHold?.Dispose();
            s_wakeHold = null;
        }
        if (recorder is null || path is null)
        {
            return;
        }
        var ok = true;
        try
        {
            recorder.Stop();
        }
        catch (Java.Lang.RuntimeException)
        {
            ok = false;  // stopped straight after starting: nothing was recorded
        }
        recorder.Release();
        var context = Android.App.Application.Context;
        NotificationManagerCompat.From(context).Cancel(NotificationId);
        Changed?.Invoke("stopped", null);
        if (discard || !ok)
        {
            File.Delete(path);
            return;
        }
        // First line: when it started (a JSON string), or {started, workspace} when it's sealed for a
        // workspace, {started, into} for one's notes (as chosen when it started); then the note.
        var head = workspace is null && into is null ? (System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(started.ToString("o"))!
            : new System.Text.Json.Nodes.JsonObject { ["started"] = started.ToString("o"), ["workspace"] = workspace, ["into"] = into };
        File.WriteAllText(path + ".json", head.ToJsonString() + "\n" + (note ?? ""));
        _ = SendAsync(path);
    }

    /// <summary>Sends recordings left from before (sending failed, or the app was closed while it sent).</summary>
    public static void SendLeftovers()
    {
        if (!Directory.Exists(Folder) || IsRecording)
        {
            return;
        }
        foreach (var file in Directory.GetFiles(Folder, "*.m4a").Where(f => File.Exists(f + ".json")))
        {
            _ = SendAsync(file);
        }
    }

    private static readonly SemaphoreSlim Sending = new(1, 1);

    private static async Task SendAsync(string path)
    {
        var context = Android.App.Application.Context;
        await Sending.WaitAsync();
        try
        {
            if (!File.Exists(path) || IPlatformApplication.Current?.Services.GetService<DeltaClient>() is not { } delta)
            {
                return;
            }
            var meta = File.Exists(path + ".json") ? File.ReadAllText(path + ".json").Split('\n', 2) : [];
            var head = meta.Length > 0 ? System.Text.Json.Nodes.JsonNode.Parse(meta[0]) : null;
            var workspace = (head as System.Text.Json.Nodes.JsonObject)?["workspace"]?.GetValue<string>();
            var into = (head as System.Text.Json.Nodes.JsonObject)?["into"]?.GetValue<string>();
            var startedText = head is System.Text.Json.Nodes.JsonObject o ? (string?)o["started"] : head?.GetValue<string>();
            var started = startedText is { } s ? DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : File.GetCreationTime(path);
            var note = meta.Length > 1 && meta[1].Trim().Length > 0 ? meta[1].Trim() : null;
            if (workspace is not null)
            {
                await SendToWorkspaceAsync(context, path, workspace, note, started);
                return;
            }
            Changed?.Invoke("sending", null);
            Notify(context, "Sending the recording to Delta…", null, ongoing: true);
            await delta.GetPagePlacesAsync();
            into ??= delta.OwnWorkspace;
            var length = new FileInfo(path).Length;
            await using var stream = File.OpenRead(path);
            var saved = await delta.AddNoteFileAsync(stream, length, Path.GetFileName(path), "audio/mp4", note, started,
                new Progress<double>(p => Notify(context, $"Sending the recording to Delta: {p:P0}", null, ongoing: true)), into);
            stream.Close();
            File.Delete(path);
            File.Delete(path + ".json");
            var id = (long?)saved["id"];
            Notify(context, "Recording sent", "Delta is transcribing it and will tell you when it's read.", ongoing: false, noteId: id, into: into);
            Changed?.Invoke("sent", id?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Sending a recording failed: {ex.Message}");
            Notify(context, "Couldn't send the recording", $"It's kept on the phone and sent the next time Delta opens. ({ex.Message})", ongoing: false);
            Changed?.Invoke("failed", ex.Message);
        }
        finally
        {
            Sending.Release();
        }
    }

    /// <summary>A recording for a workspace: sealed here for it, so Delta only passes it on (and can't transcribe it).</summary>
    private static async Task SendToWorkspaceAsync(Context context, string path, string workspace, string? note, DateTimeOffset started)
    {
        Changed?.Invoke("sending", null);
        Notify(context, $"Encrypting the recording for the {workspace} workspace…", null, ongoing: true);
        var bytes = await File.ReadAllBytesAsync(path);
        await Sealing.Sealed.SendNoteAsync(workspace, NoteUi.Sent(fileName: Path.GetFileName(path), mediaType: "audio/mp4", note: note, at: started), bytes,
            new Progress<double>(p => Notify(context, $"Sending the recording to the {workspace} workspace: {p:P0}", null, ongoing: true)));
        File.Delete(path);
        File.Delete(path + ".json");
        Notify(context, "Recording sent", $"Encrypted for the {workspace} workspace, which transcribes and reads it there.", ongoing: false);
        Changed?.Invoke("sent", null);
    }

    private static void ShowRecording(Context context)
    {
        var stop = PendingIntent.GetBroadcast(context, 2401, new Intent(context, typeof(RecordStopReceiver)).SetAction(ActionStop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var builder = new NotificationCompat.Builder(context, EventPump.ChannelId)
            .SetContentTitle("Recording for Delta")!
            .SetContentText("Tap Stop to save it to Notes.")!
            .SetSmallIcon(EventPump.SmallIcon)!
            .SetOngoing(true)!
            .SetSilent(true)!
            .SetUsesChronometer(true)!
            .SetWhen(Java.Lang.JavaSystem.CurrentTimeMillis())!
            .SetContentIntent(OpenNotes(context, null))!
            .AddAction(0, "Stop and save", stop)!;
        Post(context, builder);
    }

    private static void Notify(Context context, string title, string? text, bool ongoing, long? noteId = null, string? into = null)
    {
        var builder = new NotificationCompat.Builder(context, EventPump.ChannelId)
            .SetContentTitle(title)!
            .SetSmallIcon(EventPump.SmallIcon)!
            .SetOngoing(ongoing)!
            .SetSilent(ongoing)!
            .SetOnlyAlertOnce(true)!
            .SetAutoCancel(!ongoing)!
            .SetContentIntent(OpenNotes(context, noteId, into))!;
        if (text is not null)
        {
            builder.SetContentText(text);
        }
        Post(context, builder);
    }

    private static void Post(Context context, NotificationCompat.Builder builder)
    {
        try
        {
            NotificationManagerCompat.From(context).Notify(NotificationId, builder.Build());
        }
        catch (Java.Lang.SecurityException)
        {
            // notifications not allowed: the page still shows the state
        }
    }

    private static PendingIntent OpenNotes(Context context, long? id, string? into = null) =>
        PendingIntent.GetActivity(context, 2402, new Intent(context, typeof(MainActivity)).SetAction(MainActivity.OpenLinkAction)
                .PutExtra(MainActivity.ExtraLink, id is { } n ? $"delta://notes/{n}{(into is null ? "" : $"/{Uri.EscapeDataString(into)}")}" : "delta://notes")
                .SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
}

/// <summary>The recording notification's Stop button.</summary>
[BroadcastReceiver(Exported = false)]
public sealed class RecordStopReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent) => NoteRecorder.Stop();
}
