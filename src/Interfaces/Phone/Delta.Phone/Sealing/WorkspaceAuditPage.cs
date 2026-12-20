using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone.Sealing;

/// <summary>
/// A workspace's audit log (docs/orchestrator.md, "Enforcement"): a sealed item a day, opened here: what Delta asked it and
/// exactly what crossed back to Delta's model, each job and what Delta sent with it, and what came in. Delta can't read it.
/// </summary>
public sealed class WorkspaceAuditPage : ContentPage
{
    private readonly string _workspace;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 40), Spacing = 12 };

    public WorkspaceAuditPage(string workspace)
    {
        _workspace = workspace;
        Title = $"What crossed: {Workspaces.Name(workspace)}";
        this.Styled();
        _content.Children.Add(new LoadingView());
        var refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        List<string> days;
        try
        {
            var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>() ?? throw new InvalidOperationException("Not set up.");
            days = await delta.GetWorkspaceAuditAsync(_workspace);
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        if (days.Count == 0)
        {
            _content.Children.Add(TripUi.Note($"Nothing yet: {Workspaces.Name(_workspace)} sends its log once something has crossed."));
            return;
        }
        foreach (var day in days)
        {
            if (ReplyCards.View(new JsonObject { ["kind"] = "sealed", ["data"] = new JsonObject { ["id"] = day, ["ref"] = day } }) is { } card)
            {
                _content.Children.Add(card);
            }
        }
    }
}
