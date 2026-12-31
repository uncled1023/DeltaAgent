using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>Sharing one of the user's goals at home, and the goals others there share with the user.</summary>
internal static class GoalShareUi
{
    public static View Button(DeltaClient delta, long id, JsonObject state, Func<Task> changed) =>
        DeltaTheme.SheetButton(Icons.People, GoalSharing.With(state).Any(p => p.Level.Length > 0) ? "Change who sees it" : "Share at home", false, () =>
        {
            Open(delta, id, state, changed);
            return Task.CompletedTask;
        });

    private static void Open(DeltaClient delta, long id, JsonObject state, Func<Task> changed) => DeltaSheet.ShowContent(close =>
    {
        var content = new VerticalStackLayout
        {
            Spacing = 10,
            Children = { DeltaTheme.Heading($"Share \"{(string?)state["name"]}\"", 20), DeltaTheme.Secondary("What they see follows your goal, and stops when you stop it.", 14) },
        };
        PersonShareUi.AddProblems(content, state);
        var picks = new List<(string Person, Picker Pick)>();
        foreach (var person in GoalSharing.With(state))
        {
            var pick = new Picker
            {
                Title = $"What {person.Name} may do", ItemsSource = GoalSharing.Levels.Select(l => l.Text).ToList(),
                SelectedIndex = Math.Max(0, GoalSharing.Levels.ToList().FindIndex(l => l.Level == person.Level)),
            };
            picks.Add((person.Id, pick));
            content.Children.Add(DeltaTheme.Secondary($"What {person.Name} may do", 13));
            content.Children.Add(DeltaTheme.Field(pick));
        }
        content.Children.Add(DeltaTheme.Secondary(GoalSharing.Hint, 12));
        content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
        {
            close();
            var request = GoalSharing.Request(picks.Select(x => (x.Person, GoalSharing.Levels[Math.Max(0, x.Pick.SelectedIndex)].Level)));
            await GoalUi.TryAsync("Couldn't change who sees it", async () =>
            {
                if (await delta.ShareGoalAsync(id, request))
                {
                    await DeltaSheet.NoticeAsync("Saved", "It's on its way; it can take a minute.");
                }
            });
            await changed();
        }));
        return content;
    });

    /// <summary>A goal of someone else's, with its milestones: to tick and add to when the user works on it too.</summary>
    public static View Theirs(DeltaClient delta, JsonObject goal, Func<Task> changed)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var together = GoalSharing.Together(goal);
        var stack = new VerticalStackLayout
        {
            Spacing = 4,
            Children = { DeltaTheme.Body((string?)goal["title"] ?? "", 16).Apply(l => l.FontAttributes = FontAttributes.Bold), DeltaTheme.Secondary(GoalSharing.About(goal, today)) },
        };
        // Their Delta makes the change, so it can take a moment: it's asked once.
        var asking = false;
        async Task Ask(JsonObject request)
        {
            if (asking)
            {
                return;
            }
            asking = true;
            stack.Opacity = 0.5;
            var done = await GoalUi.TryAsync("Couldn't save that", () => delta.ChangeTheirGoalAsync(request));
            asking = false;
            stack.Opacity = 1;
            if (done)
            {
                await changed();
            }
        }
        foreach (var step in GoalSharing.Steps(goal))
        {
            var title = (string?)step["title"] ?? "";
            var done = (string?)step["status"] == "done";
            var due = GoalForm.Day(step["due"]);
            var late = !done && due < today;
            var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
            if (together)
            {
                var check = DeltaTheme.IconButton(done ? Icons.Check : Icons.Open, () => Ask(GoalSharing.Mark(goal, step)));
                SemanticProperties.SetDescription(check, done ? $"Not done: {title}" : $"Done: {title}");
                row.Add(check, 0, 0);
            }
            else
            {
                row.Add(DeltaTheme.Icon(done ? Icons.Check : Icons.Open, 18, DeltaTheme.TextMuted), 0, 0);
            }
            var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
            text.Children.Add(DeltaTheme.Body(title).Themed(Label.TextColorProperty, done ? DeltaTheme.TextSecondary : DeltaTheme.Text));
            if (due is { } d)
            {
                text.Children.Add(DeltaTheme.Secondary($"{(late ? "was due" : "due")} {GoalForm.Words(d, today)}").Themed(Label.TextColorProperty, late ? DeltaTheme.Warning : DeltaTheme.TextSecondary));
            }
            row.Add(text, 1, 0);
            stack.Children.Add(row);
        }
        if (together)
        {
            var name = new Entry { Placeholder = "Add a milestone", FontSize = 16, MaxLength = 200, ReturnType = ReturnType.Done };
            Task Add() => string.IsNullOrWhiteSpace(name.Text) ? Task.CompletedTask : Ask(GoalSharing.Add(goal, name.Text));
            name.Completed += async (_, _) => await Add();
            var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 10, Margin = new Thickness(0, 6, 0, 0) };
            row.Add(DeltaTheme.Field(name), 0, 0);
            row.Add(DeltaTheme.ActionButton(Icons.Add, Add, 48), 1, 0);
            stack.Children.Add(row);
        }
        return DeltaTheme.Card(stack);
    }
}
