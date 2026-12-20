namespace Delta.Agent.Picture;

/// <summary>
/// A loop record's structure read as values, however the workspace that sent it spells them (one on an older version still
/// writes <c>notMine</c> and <c>email-sent</c>).
/// </summary>
public static class LoopRecords
{
    public static LoopStatus Status(this PictureRecord r) => EnumText.Parse<LoopStatus>((string?)r.Structure["status"]) ?? LoopStatus.Open;

    public static LoopDirection Direction(this PictureRecord r) => EnumText.Parse<LoopDirection>((string?)r.Structure["direction"]) ?? Loops.Mine;

    public static LoopSource Source(this PictureRecord r) => EnumText.Parse<LoopSource>((string?)r.Structure["source"]) ?? LoopSource.Unknown;

    public static LoopCloser? ClosedBy(this PictureRecord r) => EnumText.Parse<LoopCloser>((string?)r.Structure["closedBy"]);

    /// <summary>Open and not merged into another: one still to do.</summary>
    public static bool IsOpen(this PictureRecord r) => r.Status() == LoopStatus.Open && (string?)r.Structure["mergedInto"] is null;
}
