namespace Delta.Phone;

/// <summary>Why Android opened the app: the assistant gesture, or something shared to Delta.</summary>
public abstract record LaunchRequest
{
    /// <summary>Long-press power / assistant gesture: open the chat and start listening.</summary>
    public sealed record Assist : LaunchRequest;

    /// <summary>"Open Delta" from the assistant overlay: the chat, with what was just said there.</summary>
    public sealed record OpenChat : LaunchRequest;

    /// <summary>Text or a link shared from another app.</summary>
    public sealed record Share(string Text, string? Subject) : LaunchRequest;

    /// <summary>Files shared from another app to ask Delta about (NoteShare's "Ask Delta about it").</summary>
    public sealed record Attach(IReadOnlyList<Delta.Phone.Assistant.AskAttachment> Attachments) : LaunchRequest;
}

/// <summary>
/// Hands launch requests from MainActivity (Android intents) to the chat page. If the page isn't
/// listening yet (cold start), the request waits until it is.
/// </summary>
public static class LaunchRequests
{
    private static LaunchRequest? s_pending;
    private static Action<LaunchRequest>? s_handler;

    public static void Post(LaunchRequest request)
    {
        // Both go to the chat (which creates it if this is the first visit; it then picks the request up).
        MainThread.BeginInvokeOnMainThread(() => _ = AppShell.GoToTabAsync("chat"));
        var handler = s_handler;
        if (handler is null)
        {
            s_pending = request;
            return;
        }
        MainThread.BeginInvokeOnMainThread(() => handler(request));
    }

    public static void Listen(Action<LaunchRequest> handler)
    {
        s_handler = handler;
        if (s_pending is { } pending)
        {
            s_pending = null;
            MainThread.BeginInvokeOnMainThread(() => handler(pending));
        }
    }
}
