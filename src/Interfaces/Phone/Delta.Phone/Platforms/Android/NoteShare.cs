using Android.Content;
using Android.Provider;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Files shared to Delta from another app (Share → Delta): a Zoom transcript, a PDF, a photo, a voice recording. A sheet asks
/// what to do: save them to Notes (Delta reads them and keeps them to search), or ask Delta about them in Chat (pictures, PDFs
/// and text only). Recordings and other files can only be saved.
/// </summary>
public static class NoteShare
{
    public static async Task HandleAsync(Intent intent)
    {
        var uris = new List<Android.Net.Uri>();
        if (intent.Action == Intent.ActionSendMultiple)
        {
            foreach (var item in Streams(intent, Intent.ExtraStream) ?? [])
            {
                uris.Add(item);
            }
        }
        else if (Stream(intent) is { } one)
        {
            uris.Add(one);
        }
        if (uris.Count == 0)
        {
            return;
        }
        // On a cold start the shell isn't up yet: wait for it (a few seconds at most).
        for (var i = 0; i < 50 && Shell.Current is null; i++)
        {
            await Task.Delay(100);
        }
        List<FileResult> files;
        try
        {
            files = [.. uris.Take(10).Select(u => Copy(u, intent.Type))];
        }
        catch (Exception ex)
        {
            await DeltaSheet.NoticeAsync("Couldn't open what was shared", ex.Message);
            return;
        }
        var askable = files.All(f => (f.ContentType ?? "").StartsWith("image/", StringComparison.Ordinal) || f.ContentType == "application/pdf"
            || (f.ContentType ?? "").StartsWith("text/", StringComparison.Ordinal));
        var what = files.Count == 1 ? files[0].FileName : $"{files.Count} files";
        var items = new List<DeltaSheet.Item>
        {
            new(Icons.Note, DeltaTheme.Blue, "Save to Notes", "Delta reads it, keeps it, and puts what you owe in To-dos", () => SaveAsync(files)),
        };
        if (askable)
        {
            items.Add(new(Icons.Chat, DeltaTheme.Teal, "Ask Delta about it", "Attach it to a message in Chat", () => AskAsync(files)));
        }
        DeltaSheet.Show(what, items, chevrons: false);
    }

    private static async Task SaveAsync(List<FileResult> files)
    {
        if (IPlatformApplication.Current?.Services.GetService<DeltaClient>() is not { } delta || Shell.Current is not { } shell)
        {
            return;
        }
        await delta.GetPagePlacesAsync();
        var where = delta.OwnWorkspace;
        var notes = new NotesPage(delta);
        await shell.Navigation.PushAsync(notes);
        long? last = null;
        foreach (var file in files)
        {
            try
            {
                last = (long?)(await NoteUi.SendAsync(delta, file, workspace: where))["id"];
            }
            catch (Exception ex)
            {
                await DeltaSheet.NoticeAsync($"Couldn't save {file.FileName}", ex.Message);
            }
        }
        if (files.Count == 1 && last is { } id)
        {
            await shell.Navigation.PushAsync(new NotePage(delta, id, where));
        }
    }

    private static async Task AskAsync(List<FileResult> files)
    {
        var attachments = new List<AskAttachment>();
        foreach (var file in files.Take(6))
        {
            var type = file.ContentType ?? "";
            if (type.StartsWith("image/", StringComparison.Ordinal))
            {
                if (await Attachments.FromImageAsync(file, file.FileName) is { } image)
                {
                    attachments.Add(image);
                }
                continue;
            }
            await using var stream = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            attachments.Add(type == "application/pdf"
                ? new AskAttachment("pdf", "application/pdf", Convert.ToBase64String(ms.ToArray()), null, file.FileName)
                : new AskAttachment("text", "text/plain", null, System.Text.Encoding.UTF8.GetString(ms.ToArray()), file.FileName));
        }
        LaunchRequests.Post(new LaunchRequest.Attach(attachments));
    }

    /// <summary>A shared content:// file copied into the app's cache, with its name and type, as MAUI's FileResult.</summary>
    private static FileResult Copy(Android.Net.Uri uri, string? sharedType)
    {
        var context = Android.App.Application.Context;
        var resolver = context.ContentResolver!;
        string? name = null;
        using (var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName], null, null, null))
        {
            if (cursor?.MoveToFirst() == true && cursor.GetColumnIndex(IOpenableColumns.DisplayName) is var column and >= 0)
            {
                name = cursor.GetString(column);
            }
        }
        name = string.IsNullOrWhiteSpace(name) ? $"shared-{DateTime.Now:yyyyMMdd-HHmmss}" : name;
        var type = resolver.GetType(uri) ?? sharedType ?? "application/octet-stream";
        var folder = Path.Combine(context.CacheDir!.AbsolutePath, "shared");
        Directory.CreateDirectory(folder);
        foreach (var old in new DirectoryInfo(folder).EnumerateFiles().Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)))
        {
            old.Delete();
        }
        var path = Path.Combine(folder, $"{Guid.NewGuid():N}-{string.Concat(name.Split(Path.GetInvalidFileNameChars()))}");
        using (var input = resolver.OpenInputStream(uri) ?? throw new IOException("The other app didn't hand the file over."))
        using (var output = File.Create(path))
        {
            input.CopyTo(output);
        }
        return new FileResult(path, type) { FileName = name };
    }

    private static Android.Net.Uri? Stream(Intent intent) => OperatingSystem.IsAndroidVersionAtLeast(33)
        ? intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(Android.Net.Uri))) as Android.Net.Uri
#pragma warning disable CA1422  // older Androids
        : intent.GetParcelableExtra(Intent.ExtraStream) as Android.Net.Uri;
#pragma warning restore CA1422

    private static IEnumerable<Android.Net.Uri>? Streams(Intent intent, string name) => OperatingSystem.IsAndroidVersionAtLeast(33)
        ? intent.GetParcelableArrayListExtra(name, Java.Lang.Class.FromType(typeof(Android.Net.Uri)))?.Cast<Android.Net.Uri>()
#pragma warning disable CA1422
        : intent.GetParcelableArrayListExtra(name)?.Cast<Android.Net.Uri>();
#pragma warning restore CA1422
}
