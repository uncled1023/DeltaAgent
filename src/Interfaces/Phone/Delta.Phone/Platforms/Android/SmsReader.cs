using Android;
using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using Android.Provider;
using Android.Telephony;
using AndroidX.Core.Content;
using Delta.Phone.Assistant;
using Uri = Android.Net.Uri;

namespace Delta.Phone;

/// <summary>
/// Reads SMS and MMS straight from Android's message store (both received and sent, whichever app
/// sent them), so texts that fell back from RCS to SMS/MMS are never missed. It keeps a bookmark
/// (the last SMS and MMS ids passed on), so after the app was closed, the phone was offline or
/// Delta was down, it picks up exactly where it left off. New messages are noticed right away
/// (content observer) and every 10 minutes as a safety net. The first run starts 48 hours back.
/// Batches go through <see cref="TextOutbox"/>, so they wait on the phone until Delta is reachable.
/// </summary>
public static class SmsReader
{
    private const string SmsKey = "smsLastId";
    private const string MmsKey = "mmsLastId";
    private static readonly TimeSpan FirstRunWindow = TimeSpan.FromHours(48);

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static CancellationTokenSource? s_cts;
    private static SmsObserver? s_observer;

    public static bool HasPermission(Context context) =>
        ContextCompat.CheckSelfPermission(context, Manifest.Permission.ReadSms) == Permission.Granted;

    private static bool Enabled(Context context) =>
        IPlatformApplication.Current?.Services.GetService<AssistantSettings>() is { ReadSms: true, IsPaired: true } && HasPermission(context);

    /// <summary>From the background service: watch the store and sync periodically (also flushes the queue).</summary>
    public static void Start(Context context)
    {
        if (s_cts is not null)
        {
            return;
        }
        var app = context.ApplicationContext!;
        var cts = s_cts = new CancellationTokenSource();
        s_observer = new SmsObserver(app);
        app.ContentResolver!.RegisterContentObserver(Uri.Parse("content://mms-sms/")!, true, s_observer);
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                await SyncAsync(app);
                await TextOutbox.FlushAsync();
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(10), cts.Token);
                }
                catch (System.OperationCanceledException)
                {
                    return;
                }
            }
        });
    }

    public static void Stop(Context context)
    {
        s_cts?.Cancel();
        s_cts = null;
        if (s_observer is not null)
        {
            context.ApplicationContext!.ContentResolver!.UnregisterContentObserver(s_observer);
            s_observer = null;
        }
    }

    /// <summary>Passes on every SMS/MMS after the bookmark. Safe to call any time; runs one at a time.</summary>
    public static async Task SyncAsync(Context context)
    {
        if (!Enabled(context) || !await s_gate.WaitAsync(0))
        {
            return;
        }
        try
        {
            var resolver = context.ContentResolver!;
            var myNumbers = OwnNumbers(context);
            var cutoff = DateTimeOffset.Now - FirstRunWindow;
            var smsAfter = Preferences.Get(SmsKey, -1L);
            if (smsAfter < 0)
            {
                smsAfter = LastIdBefore(resolver, "content://sms", "date", cutoff.ToUnixTimeMilliseconds());
            }
            var mmsAfter = Preferences.Get(MmsKey, -1L);
            if (mmsAfter < 0)
            {
                mmsAfter = LastIdBefore(resolver, "content://mms", "date", cutoff.ToUnixTimeSeconds());
            }

            var (smsBatches, smsLast) = ReadSms(context, smsAfter);
            foreach (var batch in smsBatches)
            {
                TextOutbox.Enqueue(batch);
            }
            Preferences.Set(SmsKey, smsLast);  // after queueing: the queue is on disk, so nothing is skipped

            var (mmsBatches, mmsLast) = ReadMms(context, mmsAfter, myNumbers);
            foreach (var batch in mmsBatches)
            {
                TextOutbox.Enqueue(batch);
            }
            Preferences.Set(MmsKey, mmsLast);
            if (smsBatches.Count + mmsBatches.Count > 0)
            {
                Android.Util.Log.Info("Delta", $"SMS/MMS: queued {smsBatches.Count + mmsBatches.Count} conversation batch(es) for Delta.");
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info("Delta", $"SMS/MMS sync failed: {ex.Message}");
        }
        finally
        {
            s_gate.Release();
        }
    }

    // ---- SMS ---------------------------------------------------------------------------------

    private static (List<TextBatch> Batches, long Last) ReadSms(Context context, long after)
    {
        var byAddress = new Dictionary<string, List<TextIn>>();
        var last = after;
        using var cursor = context.ContentResolver!.Query(Uri.Parse("content://sms")!,
            ["_id", "address", "date", "type", "body"], "_id > ? AND type IN (1, 2)", [after.ToString()], "_id ASC");
        while (cursor?.MoveToNext() == true)
        {
            var id = cursor.GetLong(0);
            last = Math.Max(last, id);
            var address = cursor.GetString(1) ?? "";
            var body = cursor.GetString(4) ?? "";
            if (address.Length == 0 || body.Trim().Length == 0 || MessageReader.IsSecret(body))
            {
                continue;
            }
            var fromMe = cursor.GetInt(3) == 2;
            var time = DateTimeOffset.FromUnixTimeMilliseconds(cursor.GetLong(2));
            if (!byAddress.TryGetValue(address, out var list))
            {
                byAddress[address] = list = [];
            }
            list.Add(new TextIn(fromMe ? null : ContactName(context, address), fromMe, body, time, fromMe ? null : address));
        }
        var batches = byAddress.Select(kv =>
            new TextBatch("sms", ContactName(context, kv.Key), false, "text", kv.Value, [kv.Key])).ToList();
        return (batches, last);
    }

    // ---- MMS (pictures with text, group texts) -------------------------------------------------

    private static (List<TextBatch> Batches, long Last) ReadMms(Context context, long after, HashSet<string> myNumbers)
    {
        var resolver = context.ContentResolver!;
        var byThread = new Dictionary<string, (bool IsGroup, string Name, List<string> Others, List<TextIn> Messages)>();
        var last = after;
        using var cursor = resolver.Query(Uri.Parse("content://mms")!,
            ["_id", "date", "msg_box", "sub"], "_id > ? AND msg_box IN (1, 2)", [after.ToString()], "_id ASC");
        while (cursor?.MoveToNext() == true)
        {
            var id = cursor.GetLong(0);
            last = Math.Max(last, id);
            var fromMe = cursor.GetInt(2) == 2;
            var time = DateTimeOffset.FromUnixTimeSeconds(cursor.GetLong(1));
            var text = string.Join("\n", new[] { cursor.GetString(3) ?? "", MmsText(resolver, id) }.Where(s => s.Trim().Length > 0)).Trim();
            if (text.Length == 0 || MessageReader.IsSecret(text))
            {
                continue;  // picture only
            }
            var (from, others) = MmsAddresses(resolver, id, myNumbers);
            if (fromMe)
            {
                from = null;
            }
            else if (from is not null && !others.Contains(from))
            {
                others.Insert(0, from);
            }
            if (others.Count == 0)
            {
                continue;
            }
            var isGroup = others.Count > 1;
            var key = string.Join(",", others.Select(Digits).Order());
            if (!byThread.TryGetValue(key, out var thread))
            {
                var name = isGroup
                    ? "Group: " + string.Join(", ", others.Take(4).Select(o => ContactName(context, o)))
                    : ContactName(context, others[0]);
                byThread[key] = thread = (isGroup, name, others, []);
            }
            thread.Messages.Add(new TextIn(from is null ? null : ContactName(context, from), fromMe, text, time, from));
        }
        var batches = byThread.Values.Select(t => new TextBatch("sms", t.Name, t.IsGroup, "text", t.Messages, t.Others)).ToList();
        return (batches, last);
    }

    private static string MmsText(ContentResolver resolver, long id)
    {
        var parts = new List<string>();
        using var cursor = resolver.Query(Uri.Parse("content://mms/part")!, ["ct", "text"], "mid = ?", [id.ToString()], null);
        while (cursor?.MoveToNext() == true)
        {
            if (cursor.GetString(0) == "text/plain" && cursor.GetString(1) is { Length: > 0 } t)
            {
                parts.Add(t);
            }
        }
        return string.Join("\n", parts);
    }

    /// <summary>The sender (type 137) and everyone else on the message except this phone.</summary>
    private static (string? From, List<string> Others) MmsAddresses(ContentResolver resolver, long id, HashSet<string> myNumbers)
    {
        string? from = null;
        var others = new List<string>();
        using var cursor = resolver.Query(Uri.Parse($"content://mms/{id}/addr")!, ["address", "type"], null, null, null);
        while (cursor?.MoveToNext() == true)
        {
            var address = cursor.GetString(0) ?? "";
            if (address.Length == 0 || address == "insert-address-token" || myNumbers.Contains(Digits(address)))
            {
                continue;
            }
            if (cursor.GetInt(1) == 137)
            {
                from = address;
            }
            else if (!others.Any(o => Digits(o) == Digits(address)))
            {
                others.Add(address);
            }
        }
        return (from, others);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static long LastIdBefore(ContentResolver resolver, string uri, string dateColumn, long cutoff)
    {
        using var cursor = resolver.Query(Uri.Parse(uri)!, ["_id"], $"{dateColumn} < ?", [cutoff.ToString()], "_id DESC");
        return cursor?.MoveToFirst() == true ? cursor.GetLong(0) : 0;
    }

    private static readonly Dictionary<string, string> s_names = [];

    /// <summary>The contact's name for a number (as Google Messages shows it), else the number.</summary>
    private static string ContactName(Context context, string number)
    {
        lock (s_names)
        {
            if (s_names.TryGetValue(number, out var cached))
            {
                return cached;
            }
        }
        var name = number;
        try
        {
            var uri = Uri.WithAppendedPath(ContactsContract.PhoneLookup.ContentFilterUri, Uri.Encode(number));
            using var cursor = context.ContentResolver!.Query(uri!, ["display_name"], null, null, null);
            if (cursor?.MoveToFirst() == true && cursor.GetString(0) is { Length: > 0 } n)
            {
                name = n;
            }
        }
        catch (Exception)
        {
            // no contacts permission: the number it is
        }
        lock (s_names)
        {
            s_names[number] = name;
        }
        return name;
    }

    /// <summary>This phone's own number(s), so it isn't counted as a group member.</summary>
    private static HashSet<string> OwnNumbers(Context context)
    {
        var numbers = new HashSet<string>();
        try
        {
            if (context.GetSystemService(Context.TelephonyService) is TelephonyManager tm && tm.Line1Number is { Length: > 0 } own)
            {
                numbers.Add(Digits(own));
            }
        }
        catch (Exception)
        {
            // not available on this carrier: groups may list one extra member
        }
        return numbers;
    }

    private static string Digits(string number)
    {
        var d = new string(number.Where(char.IsDigit).ToArray());
        return d.Length > 10 ? d[^10..] : d;
    }

    private sealed class SmsObserver(Context context) : ContentObserver(new Handler(Looper.MainLooper!))
    {
        private CancellationTokenSource? _debounce;

        public override void OnChange(bool selfChange)
        {
            // A message arriving fires several changes; sync once things settle.
            _debounce?.Cancel();
            var cts = _debounce = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
                    await SyncAsync(context);
                }
                catch (System.OperationCanceledException)
                {
                }
            });
        }
    }
}
