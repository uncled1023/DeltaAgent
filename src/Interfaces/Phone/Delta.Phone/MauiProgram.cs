using Delta.Phone.Assistant;
using Delta.Phone.Voice;
using Delta.Phone.WatchLink;

namespace Delta.Phone;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>()
            .ConfigureFonts(fonts => fonts.AddFont("MaterialSymbolsRounded.ttf", DeltaTheme.IconFont))
            .ConfigureMauiHandlers(handlers => handlers.AddHandler(typeof(Shell), typeof(DeltaShellRenderer)));  // Midnight bottom tabs
        // Filled icons (a favorite's star): the icon font's FILL axis.
        Microsoft.Maui.Handlers.LabelHandler.Mapper.AppendToMapping("FilledIcon", (handler, label) =>
        {
            if (label is FilledIcon)
            {
                handler.PlatformView.SetFontVariationSettings("'FILL' 1");
            }
        });
        MidnightControls.Register();

        builder.Services.AddSingleton<AssistantSettings>();
        builder.Services.AddSingleton<DeltaClient>();
        builder.Services.AddSingleton<PhoneUpdates>();
        // Working without Delta: the phone's own actions, the on-device models and the local assistant.
        builder.Services.AddSingleton<OnDevice.PhoneActions>();
        builder.Services.AddSingleton<OnDevice.GeminiNano>();
        builder.Services.AddSingleton<OnDevice.GemmaModel>();
        builder.Services.AddSingleton(sp => new Assistant.Local.LocalAssistant(sp.GetRequiredService<DeltaClient>(),
            sp.GetRequiredService<OnDevice.PhoneActions>(),
            [sp.GetRequiredService<OnDevice.GeminiNano>(), sp.GetRequiredService<OnDevice.GemmaModel>()],
            () => Connectivity.Current.NetworkAccess == NetworkAccess.Internet && !DeltaClient.ForceNoInternet));
        builder.Services.AddSingleton<SpeechListener>();
        builder.Services.AddSingleton<ReplySpeaker>();
        builder.Services.AddSingleton<RoomDevice>();
        builder.Services.AddSingleton<ConnectIQBridge>();
        builder.Services.AddSingleton<WatchPairing>();
        builder.Services.AddSingleton<WatchMessageRouter>();
        builder.Services.AddSingleton<AppLog>();
        // Pages are per window (see App.CreateWindow).
        builder.Services.AddTransient<SettingsPage>();
        builder.Services.AddTransient<MainPage>();
        builder.Services.AddTransient<ChatPage>();
        builder.Services.AddTransient<NotebookPage>();
        builder.Services.AddTransient<LoopsPage>();
        builder.Services.AddTransient<TodayPage>();
        builder.Services.AddTransient<TripsPage>();
        builder.Services.AddTransient<SettingsHomePage>();

        var app = builder.Build();
        var delta = app.Services.GetRequiredService<DeltaClient>();
        delta.LocalAssistant = app.Services.GetRequiredService<Assistant.Local.LocalAssistant>();
        // Delta just became unreachable: if the on-device models will be answering, get Gemma loaded now (~30 s).
        delta.ReachabilityChanged += reachable =>
        {
            if (!reachable)
            {
                _ = OnDevice.GemmaModel.WarmIfNeededAsync();
            }
        };
        return app;
    }
}
