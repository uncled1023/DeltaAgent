namespace Delta.Phone;

public sealed class App : Application
{
    private readonly IServiceProvider _services;

    public App(IServiceProvider services)
    {
        _services = services;
        UserAppTheme = AppTheme.Dark;  // Delta is always Midnight
    }

    // A fresh page per window: Android can destroy and recreate the activity,
    // and a page reused from the old window would touch its disposed services.
    protected override Window CreateWindow(IActivationState? activationState)
        => new(_services.GetRequiredService<Assistant.AssistantSettings>().IsRoom ? new RoomPage(_services) : new AppShell(_services)) { Title = "Delta" };
}
