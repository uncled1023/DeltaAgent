using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>Where a shopping list item stands.</summary>
[JsonConverter(typeof(CamelCaseEnum<ShoppingStatus>))]
public enum ShoppingStatus
{
    Open,
    Bought,

    /// <summary>Taken off without buying it.</summary>
    Removed,
}

/// <summary>Who put something on the shopping list.</summary>
[JsonConverter(typeof(CamelCaseEnum<ShoppingSource>))]
public enum ShoppingSource
{
    Chat,
    App,
    Web,
    Watch,
    Phone,

    /// <summary>The phone, while it was offline.</summary>
    Offline,

    /// <summary>Someone asked for it in a text.</summary>
    Text,

    /// <summary>Moved in from Home Assistant's list.</summary>
    HomeAssistant,

    /// <summary>What the activity log saw bought before Delta kept the list.</summary>
    History,

    /// <summary>Someone Delta didn't know, at a shared device (<see cref="Shopping.AddForGuest"/>).</summary>
    Guest,
}

/// <summary>A shopping list item as kept (<see cref="Shopping"/>, an engine's); <see cref="ShoppingItem"/> is what's shown of it.</summary>
[Index(nameof(Status), nameof(Key))]
[EntityTypeConfiguration(typeof(StoredShoppingItemConfiguration))]
[Logged("shopping", "Shopping item", nameof(Name), Quiet = [nameof(AddedBy)])]
public sealed class StoredShoppingItem
{
    public long Id { get; set; }

    public required string Name { get; set; }

    /// <summary>The name as it's compared (<see cref="TodoMatch.Normalize"/>): one open item per key.</summary>
    public required string Key { get; set; }

    public string Quantity { get; set; } = "";

    public string Note { get; set; } = "";

    /// <summary>A store the user wants it from ("Costco"), or "" for anywhere that sells it.</summary>
    public string Store { get; set; } = "";

    public DateTimeOffset Added { get; set; }

    public ShoppingSource Source { get; set; }

    public ShoppingStatus Status { get; set; }

    /// <summary>When it was bought or taken off.</summary>
    public DateTimeOffset? DoneAt { get; set; }

    /// <summary>A ref the phone made offline, or Home Assistant's item: the same add sent twice makes one item.</summary>
    public string? Ref { get; set; }

    /// <summary>Who added it: a member's id, "" for whoever runs the workspace; null: not known (Home Assistant's list).</summary>
    public string? AddedBy { get; set; }

    public ShoppingItem ToItem() => new(Id, Name, Key, Quantity, Note, Store, Added, Source, Status, DoneAt);
}

internal sealed class StoredShoppingItemConfiguration : IEntityTypeConfiguration<StoredShoppingItem>
{
    public void Configure(EntityTypeBuilder<StoredShoppingItem> e) => e.HasIndex(x => x.Ref).IsUnique().HasFilter("\"Ref\" IS NOT NULL");
}

/// <summary>A buy-again idea the user said not now to: it stays away until then.</summary>
[Logged("shoppingDismissal", "Not to buy again yet", nameof(Key))]
public sealed class ShoppingDismissal
{
    [Key]
    public required string Key { get; set; }

    public DateTimeOffset Until { get; set; }
}

/// <summary>The kinds of store a list item can be done at (<see cref="Errands"/>, every process's); none: not done at a store.</summary>
public sealed class ErrandKind
{
    /// <summary>The item as it's compared.</summary>
    [Key]
    public required string Key { get; set; }

    public List<PlaceKind> Kinds { get; set; } = [];

    public DateTimeOffset Created { get; set; }
}
