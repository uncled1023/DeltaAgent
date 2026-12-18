using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Delta.Agent;

/// <summary>One stretch of a transcript: who said it (when known), when (seconds from the start, when known), and what.</summary>
public sealed record Segment(string? Speaker, double? Start, string Text);

/// <summary>A passage of a capture, for search: a few turns of a transcript, or a few paragraphs of a document.</summary>
public sealed record Passage(int Index, string Speakers, double? Start, string Text);

/// <summary>
/// Turning what's captured into text Delta can read and search (<see cref="Captures"/>): Zoom's transcript files (.vtt) and
/// transcripts copied from Zoom's web page, subtitles (.srt), Word (.docx), PDFs, plain text; and cutting it into passages.
/// No model is involved here: it's all parsing.
/// </summary>
public static partial class CaptureText
{
    /// <summary>
    /// The text of a file: what kind of file it is decides how it's read. Null for what isn't text (pictures, audio: they're
    /// read by the model or transcribed). Segments are set for transcripts (who said what).
    /// </summary>
    public static (string Text, List<Segment>? Segments)? FromFile(string path, string fileName, string? mediaType)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".pdf" || mediaType == "application/pdf")
        {
            return (Pdf(path), null);
        }
        if (ext == ".docx" || mediaType == "application/vnd.openxmlformats-officedocument.wordprocessingml.document")
        {
            return (Docx(path), null);
        }
        if (IsAudio(fileName, mediaType) || IsImage(fileName, mediaType))
        {
            return null;
        }
        var raw = File.ReadAllText(path);
        return FromText(raw, ext);
    }

    /// <summary>Text pasted or typed in, or a text file: a transcript is recognized (and its speakers kept), anything else stays as it is.</summary>
    public static (string Text, List<Segment>? Segments) FromText(string raw, string ext = "")
    {
        raw = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim('﻿', ' ', '\n');
        var segments = ext is ".vtt" or ".srt" || raw.StartsWith("WEBVTT", StringComparison.Ordinal) || CueTimeRegex().IsMatch(raw[..Math.Min(raw.Length, 400)])
            ? Cues(raw)
            : Transcript(raw);
        return segments is { Count: > 0 } ? (Render(segments), segments) : (raw.Trim(), null);
    }

    public static bool IsAudio(string fileName, string? mediaType) =>
        mediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
        || (mediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
        || Path.GetExtension(fileName).ToLowerInvariant() is ".m4a" or ".mp3" or ".wav" or ".ogg" or ".opus" or ".oga" or ".webm" or ".aac"
            or ".flac" or ".amr" or ".3gp" or ".mp4" or ".m4v" or ".mov" or ".wma";

    public static bool IsImage(string fileName, string? mediaType) =>
        mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
        || Path.GetExtension(fileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".heic";

    // ---- transcripts -----------------------------------------------------------------------------------------------

    /// <summary>
    /// A .vtt or .srt file: cues with times, the speaker in front ("Jordan Ellis: …", or a &lt;v Name&gt; tag). A speaker's
    /// cues in a row become one segment.
    /// </summary>
    public static List<Segment> Cues(string raw)
    {
        var list = new List<Segment>();
        foreach (var block in BlankLinesRegex().Split(raw))
        {
            var lines = block.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var timeLine = lines.FindIndex(l => CueTimeRegex().IsMatch(l));
            if (timeLine < 0)
            {
                continue;  // the header, a NOTE or STYLE block
            }
            var start = Seconds(CueTimeRegex().Match(lines[timeLine]).Groups["start"].Value);
            var text = string.Join(" ", lines.Skip(timeLine + 1));
            string? speaker = null;
            if (VoiceTagRegex().Match(text) is { Success: true } voice)
            {
                speaker = voice.Groups["name"].Value.Trim();
                text = voice.Groups["text"].Value;
            }
            else if (SpeakerPrefixRegex().Match(text) is { Success: true } prefix && LooksLikeName(prefix.Groups["name"].Value))
            {
                speaker = prefix.Groups["name"].Value.Trim();
                text = prefix.Groups["text"].Value;
            }
            text = TagRegex().Replace(text, "").Trim();
            if (text.Length > 0)
            {
                Append(list, speaker, start, text);
            }
        }
        return list;
    }

    /// <summary>
    /// A transcript copied from somewhere (Zoom's web page or the meeting's own transcript panel, Otter, Teams, a notes app):
    /// "Name: what they said" lines, or a "Name  00:01:23" (or "[Name] 14:03:22") line over what they said. Null when it
    /// doesn't look like one (fewer than three turns, or one speaker throughout): it's read as plain text then.
    /// </summary>
    public static List<Segment>? Transcript(string raw)
    {
        var lines = raw.Split('\n');
        var list = new List<Segment>();
        string? speaker = null;
        double? start = null;
        var pending = new StringBuilder();
        var turns = 0;

        void Flush()
        {
            if (pending.Length > 0)
            {
                Append(list, speaker, start, pending.ToString().Trim());
                pending.Clear();
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }
            if (HeaderLineRegex().Match(line) is { Success: true } header && LooksLikeName(header.Groups["name"].Value))
            {
                Flush();
                speaker = header.Groups["name"].Value.Trim();
                start = Seconds(header.Groups["time"].Value);
                turns++;
                continue;
            }
            // A name alone on its line, then a time alone on the next (Zoom's transcript panel, copied).
            if (i + 1 < lines.Length && TimeOnlyRegex().IsMatch(lines[i + 1].Trim()) && LooksLikeName(line) && line.Length <= 50)
            {
                Flush();
                speaker = line;
                start = Seconds(lines[i + 1].Trim().Trim('[', ']', '(', ')'));
                turns++;
                i++;
                continue;
            }
            if (LineSpeakerRegex().Match(line) is { Success: true } said && LooksLikeName(said.Groups["name"].Value))
            {
                Flush();
                speaker = said.Groups["name"].Value.Trim();
                start = said.Groups["time"].Success ? Seconds(said.Groups["time"].Value) : start;
                pending.Append(said.Groups["text"].Value);
                turns++;
                continue;
            }
            pending.Append(pending.Length > 0 ? " " : "").Append(TimePrefixRegex().Replace(line, ""));
        }
        Flush();
        var speakers = list.Select(s => s.Speaker).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return turns >= 3 && speakers >= 2 && list.Count(s => s.Speaker is null) <= list.Count / 4 ? list : null;
    }

    /// <summary>The same speaker continuing joins their segment; a new one starts otherwise.</summary>
    private static void Append(List<Segment> list, string? speaker, double? start, string text)
    {
        if (list.Count > 0 && list[^1] is var last && string.Equals(last.Speaker, speaker, StringComparison.OrdinalIgnoreCase)
            && last.Text.Length + text.Length < 1500)
        {
            list[^1] = last with { Text = $"{last.Text} {text}" };
            return;
        }
        list.Add(new Segment(speaker, start, text));
    }

    /// <summary>A name, not a sentence that happens to have a colon ("Note: the agenda…", "Action items: …").</summary>
    private static bool LooksLikeName(string s)
    {
        s = s.Trim();
        if (s.Length is < 2 or > 50 || s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5 || !char.IsLetter(s[0]))
        {
            return false;
        }
        return !NotANameRegex().IsMatch(s);
    }

    /// <summary>A transcript as Delta stores it: "[00:01:23] Name: text", a line per turn.</summary>
    public static string Render(IEnumerable<Segment> segments)
    {
        var sb = new StringBuilder();
        foreach (var s in segments)
        {
            if (s.Start is { } t)
            {
                sb.Append('[').Append(Clock(t)).Append("] ");
            }
            if (s.Speaker is { Length: > 0 } who)
            {
                sb.Append(who).Append(": ");
            }
            sb.Append(s.Text).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Back from the stored form (for passages and search after a restart).</summary>
    public static List<Segment> Parse(string stored)
    {
        var list = new List<Segment>();
        foreach (var line in stored.Split('\n'))
        {
            if (StoredLineRegex().Match(line) is { Success: true } m && m.Groups["text"].Value.Trim() is { Length: > 0 } text)
            {
                list.Add(new Segment(m.Groups["name"].Success ? m.Groups["name"].Value : null,
                    m.Groups["time"].Success ? Seconds(m.Groups["time"].Value) : null, text));
            }
        }
        return list;
    }

    /// <summary>The speakers, most words first.</summary>
    public static List<string> Speakers(IEnumerable<Segment> segments) =>
        [.. segments.Where(s => s.Speaker is { Length: > 0 }).GroupBy(s => s.Speaker!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(s => s.Text.Length)).Select(g => g.Key)];

    /// <summary>
    /// Which speaker is the user: their full name, else their first name as a whole word ("Jordan", "Jordan E", "Jordan Ellis
    /// (HGC)"), and only when one speaker matches. Null when it can't be told: the reader is told so.
    /// </summary>
    public static string? Me(IReadOnlyList<string> speakers, string userName, string fullName)
    {
        if (fullName.Length > 0 && speakers.FirstOrDefault(s => Norm(s).StartsWith(Norm(fullName), StringComparison.Ordinal)) is { } full)
        {
            return full;
        }
        var first = (fullName.Length > 0 ? fullName : userName).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? userName;
        var matches = speakers.Where(s => Norm(s).Split(' ').FirstOrDefault() == Norm(first)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9 ]", " ").Trim() is var t ? Regex.Replace(t, " +", " ") : "";

    // ---- passages ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Cuts the text into passages of about <paramref name="size"/> characters for search: whole turns of a transcript (a
    /// long turn is split at sentences), or whole paragraphs of anything else.
    /// </summary>
    public static List<Passage> Passages(string text, List<Segment>? segments, int size = 1200)
    {
        var list = new List<Passage>();
        if (segments is { Count: > 0 })
        {
            var turns = new List<Segment>();
            var length = 0;
            void Close()
            {
                if (turns.Count == 0)
                {
                    return;
                }
                list.Add(new Passage(list.Count, string.Join(", ", turns.Select(t => t.Speaker).OfType<string>().Distinct()), turns[0].Start,
                    string.Join("\n", turns.Select(t => t.Speaker is { Length: > 0 } s ? $"{s}: {t.Text}" : t.Text))));
                turns.Clear();
                length = 0;
            }
            foreach (var s in segments)
            {
                foreach (var piece in Split(s.Text, size))
                {
                    if (length > 0 && length + piece.Length > size)
                    {
                        Close();
                    }
                    turns.Add(s with { Text = piece });
                    length += piece.Length + (s.Speaker?.Length ?? 0) + 2;
                }
            }
            Close();
            return list;
        }
        var chunk = new StringBuilder();
        foreach (var paragraph in BlankLinesRegex().Split(text.Replace("\r\n", "\n")).Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            foreach (var piece in Split(paragraph, size))
            {
                if (chunk.Length > 0 && chunk.Length + piece.Length > size)
                {
                    list.Add(new Passage(list.Count, "", null, chunk.ToString().Trim()));
                    chunk.Clear();
                }
                chunk.Append(piece).Append("\n\n");
            }
        }
        if (chunk.Length > 0)
        {
            list.Add(new Passage(list.Count, "", null, chunk.ToString().Trim()));
        }
        return list;
    }

    /// <summary>Text longer than <paramref name="size"/> in pieces, cut after a sentence where there is one.</summary>
    private static IEnumerable<string> Split(string text, int size)
    {
        while (text.Length > size)
        {
            var cut = text.LastIndexOfAny(['.', '?', '!', '\n'], size - 1, size / 2);
            cut = cut < 0 ? text.LastIndexOf(' ', size - 1) : cut + 1;
            if (cut <= 0)
            {
                cut = size;
            }
            yield return text[..cut].Trim();
            text = text[cut..].Trim();
        }
        if (text.Length > 0)
        {
            yield return text;
        }
    }

    // ---- files ------------------------------------------------------------------------------------------------------

    /// <summary>A Word document's text, a paragraph per line (tables a row per line, cells tab-separated).</summary>
    public static string Docx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("Not a Word document (no word/document.xml).");
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var sb = new StringBuilder();
        foreach (var p in doc.Descendants(w + "p"))
        {
            var line = new StringBuilder();
            foreach (var node in p.Descendants())
            {
                if (node.Name == w + "t")
                {
                    line.Append(node.Value);
                }
                else if (node.Name == w + "tab")
                {
                    line.Append('\t');
                }
                else if (node.Name == w + "br" || node.Name == w + "cr")
                {
                    line.Append('\n');
                }
            }
            sb.Append(line).Append('\n');
        }
        return Regex.Replace(sb.ToString(), "\n{3,}", "\n\n").Trim();
    }

    /// <summary>A PDF's text, page by page (empty for a scan: the model reads those).</summary>
    public static string Pdf(string path)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        var sb = new StringBuilder();
        foreach (var page in pdf.GetPages())
        {
            var text = UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page);
            if (!string.IsNullOrWhiteSpace(text))
            {
                sb.Append(text.Trim()).Append("\n\n");
            }
        }
        return sb.ToString().Trim();
    }

    // ---- times --------------------------------------------------------------------------------------------------------

    /// <summary>"01:02:03.500", "01:02:03,5", "02:03", "1:02:03" as seconds.</summary>
    public static double? Seconds(string text)
    {
        var parts = text.Trim().Replace(',', '.').Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return null;
        }
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                return null;
            }
            total = total * 60 + v;
        }
        return Math.Round(total, 1);
    }

    /// <summary>Seconds as "0:01:23".</summary>
    public static string Clock(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds))).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?<start>\d{1,2}:\d{2}(?::\d{2})?[.,]\d{1,3})\s*-->\s*\d{1,2}:\d{2}(?::\d{2})?[.,]\d{1,3}")]
    private static partial Regex CueTimeRegex();

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex BlankLinesRegex();

    [GeneratedRegex(@"^<v(?:\.[^ >]+)?\s+(?<name>[^>]+)>(?<text>.*)$")]
    private static partial Regex VoiceTagRegex();

    [GeneratedRegex(@"</?[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^(?<name>[^:]{2,50}):\s+(?<text>.+)$")]
    private static partial Regex SpeakerPrefixRegex();

    /// <summary>"Jordan Ellis  00:01:23", "[Jordan Ellis] 14:03:22", "Jordan Ellis (00:01:23)".</summary>
    [GeneratedRegex(@"^\[?(?<name>[^\[\]\d:][^\[\]:]{1,49}?)\]?\s+[\[(]?(?<time>\d{1,2}:\d{2}(?::\d{2})?)[\])]?$")]
    private static partial Regex HeaderLineRegex();

    [GeneratedRegex(@"^[\[(]?\d{1,2}:\d{2}(?::\d{2})?[\])]?$")]
    private static partial Regex TimeOnlyRegex();

    /// <summary>"Jordan: text", "[00:01:23] Jordan: text", "00:01:23 Jordan: text".</summary>
    [GeneratedRegex(@"^(?:[\[(]?(?<time>\d{1,2}:\d{2}(?::\d{2})?)[\])]?\s+)?(?<name>[^:\[\]]{2,50}):\s+(?<text>.+)$")]
    private static partial Regex LineSpeakerRegex();

    [GeneratedRegex(@"^[\[(]?\d{1,2}:\d{2}(?::\d{2})?[\])]?\s+")]
    private static partial Regex TimePrefixRegex();

    /// <summary>The stored form: "[0:01:23] Name: text", either part optional.</summary>
    [GeneratedRegex(@"^(?:\[(?<time>\d+:\d{2}:\d{2})\]\s)?(?:(?<name>[^:\[\]]{2,50}):\s)?(?<text>.*)$")]
    private static partial Regex StoredLineRegex();

    /// <summary>Words before a colon that make it a heading or a sentence, not a speaker.</summary>
    [GeneratedRegex(@"^(note|notes|action items?|next steps?|agenda|summary|decisions?|attendees|present|absent|re|subject|date|time|location|where|when|todo|to do|update|q|a|question|answer|motion|vote|result|www|http|https|ps|fyi|tip|warning|important|minutes)$|\b(the|is|are|was|were|will|and|to|of|for|that|this)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotANameRegex();
}
