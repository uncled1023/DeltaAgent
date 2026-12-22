using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// The part of a person's page you and Delta write together: who they're related to (what Delta noticed waits for an answer), and
/// how they communicate. The same as the website's person.js.
/// </summary>
internal static class PersonParts
{
    /// <param name="reload">Reads the person's page (<paramref name="page"/>) again.</param>
    public static List<View> Relations(Page page, DeltaClient delta, JsonObject person, string name, string where, Func<Task> reload)
    {
        var (asked, kept) = NotebookForm.RelationsOf(person);
        var views = new List<View> { DeltaTheme.SectionLabel("Connections") };
        async Task Do(string failed, HttpMethod method, string path, JsonObject? body = null)
        {
            await GoalUi.TryAsync(failed, () => delta.ActionAsync(where, method, path, body));
            await reload();
        }
        foreach (var r in asked)
        {
            var id = (long?)r["id"] ?? 0;
            Task Answer(bool keep) => Do("Couldn't save that", HttpMethod.Post, $"/people/relations/{id}/decide", new JsonObject { ["answer"] = keep ? "keep" : "turnDown" });
            var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
            buttons.Add(DeltaTheme.SheetButton(Icons.Close, "Not right", false, () => Answer(false)), 0, 0);
            buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Keep", true, () => Answer(true)), 1, 0);
            var stack = new VerticalStackLayout
            {
                Spacing = 6,
                Children = { DeltaTheme.Secondary("Is this right? Used only if you keep it."), DeltaTheme.Body(Text(r), 16).Apply(l => l.FontAttributes = FontAttributes.Bold) },
            };
            if ((string?)r["why"] is { Length: > 0 } why)
            {
                stack.Children.Add(DeltaTheme.Secondary(why));
            }
            stack.Children.Add(buttons);
            views.Add(DeltaTheme.Card(stack));
        }
        foreach (var r in kept)
        {
            var (id, text) = ((long?)r["id"] ?? 0, Text(r));
            views.Add(DeltaTheme.Card(DeltaTheme.Body(text), () =>
            {
                DeltaSheet.ShowContent(close => new VerticalStackLayout
                {
                    Spacing = 12,
                    Children =
                    {
                        DeltaSheet.Title(name), DeltaTheme.Body(text), DeltaTheme.Secondary((string?)r["why"] ?? "").Apply(l => l.IsVisible = l.Text.Length > 0),
                        DeltaTheme.SheetButton(Icons.Delete, "Remove", false, async () =>
                        {
                            close();
                            if (await DeltaSheet.ConfirmAsync("Remove this?", $"{name}: {text}. Delta won't suggest it again.", "Remove", Icons.Delete))
                            {
                                await Do("Couldn't remove it", HttpMethod.Delete, $"/people/relations/{id}");
                            }
                        }),
                        HistoryPage.Button(page, delta, "personRelation", $"{id}", text, where, close),
                    },
                });
                return Task.CompletedTask;
            }));
        }
        views.Add(DeltaTheme.SheetButton(Icons.Add, "Add a connection", false, () =>
        {
            Add(delta, name, where, reload);
            return Task.CompletedTask;
        }));
        return views;
    }

    private static string Text(JsonObject relation) => ActionForm.Capital((string?)relation["text"] ?? "");

    private static void Add(DeltaClient delta, string name, string where, Func<Task> reload)
    {
        var how = new Entry { Placeholder = "sibling of", FontSize = 16, MaxLength = 40 };
        var who = new Entry { Placeholder = "Someone's name", FontSize = 16, MaxLength = 80 };
        var ideas = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        foreach (var relation in NotebookForm.Relations)
        {
            var chip = DeltaTheme.SuggestionChip(relation, () =>
            {
                how.Text = relation;
                who.Focus();
                return Task.CompletedTask;
            });
            chip.Margin = new Thickness(0, 0, 6, 6);
            ideas.Children.Add(chip);
        }
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title($"{name.Split(' ')[0]} is…"), ideas, DeltaTheme.Field(how), DeltaTheme.Field(who),
                DeltaTheme.SheetButton(Icons.Add, "Add", true, async () =>
                {
                    if (string.IsNullOrWhiteSpace(how.Text) || string.IsNullOrWhiteSpace(who.Text))
                    {
                        (string.IsNullOrWhiteSpace(how.Text) ? how : who).Focus();
                        return;
                    }
                    if (await GoalUi.TryAsync("Couldn't add it", () => delta.ActionAsync(where, HttpMethod.Post, "/people/relations",
                            new JsonObject { ["person"] = name, ["relation"] = how.Text.Trim(), ["other"] = who.Text.Trim() })))
                    {
                        close();
                        await reload();
                    }
                }),
            },
        });
    }

    /// <summary>The five fields of how they communicate: tap one to change it, or to give it back to Delta.</summary>
    public static List<View> Style(Page page, DeltaClient delta, JsonObject style, string name, string where, Func<Task> reload)
    {
        var yours = (style["userEdited"] as JsonArray ?? []).Select(f => (string?)f).ToHashSet();
        var rows = new VerticalStackLayout { Spacing = 0 };
        foreach (var (key, title, hint, max) in NotebookForm.Style)
        {
            if (rows.Children.Count > 0)
            {
                rows.Children.Add(DeltaTheme.Divider());
            }
            var text = (string?)style[key] ?? "";
            var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
            head.Add(DeltaTheme.Secondary(title), 0, 0);
            if (yours.Contains(key))
            {
                head.Add(DeltaTheme.Chip("Changed by you", DeltaTheme.WarningSoft, DeltaTheme.Warning), 1, 0);
            }
            var row = new VerticalStackLayout
            {
                Spacing = 2, Padding = new Thickness(0, 12),
                Children = { head, text.Length > 0 ? DeltaTheme.Body(text) : DeltaTheme.Body(hint).Themed(Label.TextColorProperty, DeltaTheme.TextMuted) },
            };
            GoalUi.OnTap(row, () =>
            {
                Edit(key, title, hint, max, text, yours.Contains(key));
                return Task.CompletedTask;
            });
            rows.Children.Add(row);
        }
        return
        [
            DeltaTheme.SectionLabel("How they communicate"),
            DeltaTheme.Secondary("Used when Delta drafts a message to them. Delta fills this in from their messages; what you write yourself, it leaves alone."),
            DeltaTheme.Card(rows),
            HistoryPage.Button(page, delta, "personStyle", name, name, where),
        ];

        void Edit(string key, string title, string hint, int max, string text, bool mine)
        {
            var box = GoalUi.TextBox(text, hint, max);
            DeltaSheet.ShowContent(close =>
            {
                async Task Save(JsonObject? body)
                {
                    if (body is null)
                    {
                        close();  // nothing changed
                        return;
                    }
                    if (await GoalUi.TryAsync("Couldn't save it", () => delta.ActionAsync(where, HttpMethod.Put, $"/people/{Uri.EscapeDataString(name)}/style", body)))
                    {
                        close();
                        await reload();
                    }
                }
                var stack = new VerticalStackLayout
                {
                    Spacing = 12,
                    Children = { DeltaSheet.Title(title), DeltaTheme.Field(box), DeltaTheme.SheetButton(Icons.Check, "Save", true, () => Save(NotebookForm.StyleEdit(key, text, box.Text))) },
                };
                if (mine)
                {
                    stack.Children.Add(DeltaTheme.SheetButton(Icons.Undo, "Let Delta update it", false, () => Save(NotebookForm.Release(key))));
                }
                return stack;
            });
        }
    }
}
