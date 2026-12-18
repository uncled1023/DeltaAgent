using System.Text.RegularExpressions;
using Xunit;

namespace Delta.Tests;

/// <summary>
/// Everything Delta names that the model reads is camel case (docs/data.md, "Names"): the tools it's given and their
/// parameters, on Delta, a guest's agent and the phone, and the fields of every answer it gives in a schema. A name in
/// snake case fails here, so one can't come back by accident.
/// </summary>
public partial class NamesTests
{
    [Fact]
    public void EveryToolAndItsParametersAreNamedInCamelCase()
    {
        var found = Sources().SelectMany(f =>
            ToolName().Matches(f.Text).Select(m => (f.File, Name: m.Groups["n"].Value))
                .Concat(Parameter().Matches(f.Text).Select(m => (f.File, Name: m.Groups["n"].Value)))).ToList();

        Assert.True(found.Count > 150, $"only {found.Count} tool names and parameters found: has the way tools are written changed?");
        Assert.Empty(found.Where(f => !IsCamel(f.Name)).Select(f => $"{f.File}: {f.Name}"));
    }

    [Fact]
    public void EveryFieldTheModelAnswersInIsNamedInCamelCase()
    {
        var found = Sources().SelectMany(f =>
            SchemaField().Matches(f.Text).Select(m => (f.File, Name: m.Groups["n"].Value))
                .Concat(Required().Matches(f.Text).SelectMany(m => Quoted().Matches(m.Groups["n"].Value)).Select(m => (f.File, Name: m.Groups[1].Value)))).ToList();

        Assert.True(found.Count > 200, $"only {found.Count} schema fields found: has the way schemas are written changed?");
        Assert.Empty(found.Where(f => !IsCamel(f.Name)).Select(f => $"{f.File}: {f.Name}"));
    }

    private static bool IsCamel(string name) => CamelName().IsMatch(name);

    /// <summary>Delta's code and the phone's, without the conversion from before (which reads the old names on purpose).</summary>
    private static IEnumerable<(string File, string Text)> Sources()
    {
        var delta = RepoDelta();
        var phone = Path.Combine(Path.GetDirectoryName(delta)!, "phone", "Delta.Phone");
        return new[] { Path.Combine(delta, "Delta.Agent"), phone }
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Select(f => (Root: root, Path: f)))
            .Where(f => !f.Path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && !f.Path.Contains($"{Path.DirectorySeparatorChar}Conversion{Path.DirectorySeparatorChar}")
                && !f.Path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
            .Select(f => (Path.GetRelativePath(f.Root, f.Path), File.ReadAllText(f.Path)));
    }

    private static string RepoDelta()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Delta.Agent")) && Directory.Exists(Path.Combine(dir.FullName, "Delta.Tests")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Delta's source isn't above the test's folder.");
    }

    [GeneratedRegex(@"^[a-z][A-Za-z0-9]*$")]
    private static partial Regex CamelName();

    /// <summary>A tool Delta or a guest's agent gives the model: <c>Add("setAlarm", …)</c>, <c>new("getSchedule", "…", [</c>.</summary>
    [GeneratedRegex(@"(?<![.\w])Add\(""(?<n>[^""]+)"",\s*""|\bnew\(""(?<n>[^""]+)"",\s*""[^""]*"",\s*\[")]
    private static partial Regex ToolName();

    /// <summary>A tool's parameter: <c>("startDate", "string", …)</c>.</summary>
    [GeneratedRegex(@"\(""(?<n>[^""]+)"",\s*""(?:string|integer|number|boolean|array|object)""")]
    private static partial Regex Parameter();

    /// <summary>A field of an answer's schema: <c>needsReply = new { type = …</c>, <c>["forDelta"] = Schema(…)</c>.</summary>
    [GeneratedRegex(@"(?:(?<=[{,]\s*)@?(?<n>\w+)\s*=\s*new\s*\{\s*type\s*=|\[""(?<n>\w+)""\]\s*=\s*Schema\()")]
    private static partial Regex SchemaField();

    /// <summary>What an answer's schema requires: <c>required = new[] { "needsReply", … }</c>, <c>Required = ["forDelta", …]</c>.</summary>
    [GeneratedRegex(@"(?:required\s*=\s*new\[\]\s*\{(?<n>[^}]*)\}|Required\s*=\s*\[(?<n>[^\]]*)\])")]
    private static partial Regex Required();

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex Quoted();
}
