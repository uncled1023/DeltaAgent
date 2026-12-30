using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>A switch for each person at home, to pick some of them. With only one there's nothing to pick, and it shows nothing.</summary>
internal sealed class PeoplePicker
{
    private readonly List<(string Id, Switch On)> _people;

    /// <param name="all">Everyone is picked to start with.</param>
    /// <param name="picked">Or these, by id.</param>
    public PeoplePicker(IReadOnlyList<HomePerson> people, bool all, IReadOnlyCollection<string>? picked = null)
    {
        _people = people.Count < 2 ? [] : [.. people.Select(p => (p.Id, new Switch { IsToggled = all || picked?.Contains(p.Id) == true }))];
        View = new VerticalStackLayout { Spacing = 2, IsVisible = _people.Count > 0 };
        foreach (var ((_, on), person) in _people.Zip(people))
        {
            View.Children.Add(DeltaTheme.SwitchRow(on, person.Name));
            on.Toggled += (_, _) => Changed?.Invoke();
        }
    }

    public VerticalStackLayout View { get; }

    public Action? Changed { get; set; }

    /// <summary>Who's picked, by id.</summary>
    public List<string> Picked => [.. _people.Where(p => p.On.IsToggled).Select(p => p.Id)];

    public List<string> Without => [.. _people.Where(p => !p.On.IsToggled).Select(p => p.Id)];

    /// <summary>Whether anyone is picked (the only one there is counts).</summary>
    public bool Any => _people.Count == 0 || _people.Any(p => p.On.IsToggled);

    /// <summary>Asks in a sheet of its own: the ids picked, or null when it's closed.</summary>
    /// <param name="none">What to say when nobody is picked; null: that's an answer too.</param>
    public static Task<List<string>?> AskAsync(string title, string message, IReadOnlyList<HomePerson> people, bool all, string confirm, string icon, string? none,
        IReadOnlyCollection<string>? picked = null)
    {
        var done = new TaskCompletionSource<List<string>?>();
        DeltaSheet.ShowContent(close =>
        {
            var picker = new PeoplePicker(people, all, picked);
            var missing = DeltaTheme.Secondary(none ?? "", 13);
            missing.IsVisible = false;
            return new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    DeltaTheme.Heading(title, 20), DeltaTheme.Secondary(message, 14), picker.View, missing,
                    DeltaTheme.SheetButton(icon, confirm, true, () =>
                    {
                        if (none is not null && !picker.Any)
                        {
                            missing.IsVisible = true;
                            return Task.CompletedTask;
                        }
                        done.TrySetResult(picker.Picked);
                        close();
                        return Task.CompletedTask;
                    }),
                },
            };
        }, onClosed: () => done.TrySetResult(null));
        return done.Task;
    }
}
