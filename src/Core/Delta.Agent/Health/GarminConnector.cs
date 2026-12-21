using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Delta.Agent;

/// <summary>Result of a UI-driven Garmin Connect sign-in or token import.</summary>
public sealed record GarminLoginResult(bool Ok, bool MfaRequired = false, string? Account = null, string? Error = null);

/// <summary>
/// Garmin Connect health connector: invokes <c>Scripts/garmin_sync.py</c> (using <c>garth</c> + <c>garminconnect</c> in
/// Delta's existing Python venv, same subprocess pattern as <see cref="Transcriber"/>) with OAuth tokens stored under
/// <c>&lt;data&gt;\garmin\</c>. <see cref="HealthSync"/> says when.
/// </summary>
public sealed class GarminConnector(DeltaOptions options, HealthStore health) : IHealthConnector
{
    public string Name => "garmin";
    public string Title => "Garmin";
    public HealthSource Source => HealthSource.Garmin;

    public static string TokenDirectory(DeltaOptions options) => options.DataPath("garmin");
    public static string PythonPath(DeltaOptions options) => options.TranscribePython.Length > 0 ? options.TranscribePython
        : Path.Combine(options.WakeWordWork, ".venv", "Scripts", "python.exe");
    public static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "scripts", "garmin_sync.py");

    public static bool HasPython(DeltaOptions options) => File.Exists(PythonPath(options)) && File.Exists(ScriptPath);

    public static bool HasTokens(DeltaOptions options)
    {
        var dir = TokenDirectory(options);
        return Directory.Exists(dir)
            && (File.Exists(Path.Combine(dir, "oauth1_token.json")) || File.Exists(Path.Combine(dir, "oauth2_token.json")));
    }

    private string TokenDir => TokenDirectory(options);
    private string Python => PythonPath(options);
    private static string Script => ScriptPath;

    public string Unavailable => !options.Engine || !HasTokens(options) ? "Garmin isn't connected."
        : HasPython(options) ? "" : "Delta's Python environment isn't set up, so Garmin can't be read. Re-run install-service.ps1 as Administrator.";

    /// <summary>
    /// Headless sign-in or token import driven by Settings → Workspaces → Connectors (passes credentials on stdin, never argv).
    /// Supports email/password, step-2 MFA resume, or direct <c>oauth1_token.json</c> + <c>oauth2_token.json</c> paste.
    /// </summary>
    public static async Task<GarminLoginResult> LoginAsync(DeltaOptions options, string? email, string? password,
        string? mfaCode, string? oauth1Json, string? oauth2Json, CancellationToken ct)
    {
        var python = PythonPath(options);
        if (!File.Exists(python) || !File.Exists(ScriptPath))
        {
            return new GarminLoginResult(false, Error: $"Delta's Python environment isn't set up at {python}. Re-run install-service.ps1 as Administrator.");
        }
        var tokenDir = TokenDirectory(options);
        Directory.CreateDirectory(tokenDir);

        var start = new ProcessStartInfo(python)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-u", ScriptPath, "--tokens", tokenDir, "--login-stdin" })
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        using var proc = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start Python for Garmin sign-in.");
        using var kill = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });

        var payload = JsonSerializer.Serialize(new
        {
            email = email?.Trim(),
            password,
            mfaCode = mfaCode?.Trim(),
            oauth1 = oauth1Json,
            oauth2 = oauth2Json,
        });
        await proc.StandardInput.WriteAsync(payload);
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var stdout = (await stdoutTask).Trim();
        var stderr = (await stderrTask).Trim();

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try
            {
                // Take the last JSON line in case a library printed a notice earlier.
                var lastLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
                using var doc = JsonDocument.Parse(lastLine);
                var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                var account = doc.RootElement.TryGetProperty("account", out var a) ? a.GetString() : null;
                var err = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
                return status switch
                {
                    "ok" => new GarminLoginResult(true, MfaRequired: false, Account: account),
                    "mfa_required" => new GarminLoginResult(true, MfaRequired: true, Account: account),
                    _ => new GarminLoginResult(false, Error: err ?? (stderr.Length > 0 ? Quarantine.Clip(stderr, 300) : "Garmin sign-in failed.")),
                };
            }
            catch (JsonException)
            {
            }
        }
        return new GarminLoginResult(false, Error: stderr.Length > 0 ? Quarantine.Clip(stderr, 300) : $"Garmin sign-in failed (exit {proc.ExitCode}).");
    }

    /// <summary>Deletes stored Garmin OAuth tokens and any pending MFA state.</summary>
    public static void Disconnect(DeltaOptions options)
    {
        var dir = TokenDirectory(options);
        if (!Directory.Exists(dir))
        {
            return;
        }
        foreach (var file in new[] { "oauth1_token.json", "oauth2_token.json", ".mfa_pending.pkl" })
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    public async Task<HealthFetch> SyncAsync(IReadOnlyList<DateOnly> days, CancellationToken ct)
    {
        if (Unavailable is { Length: > 0 } why)
        {
            throw new InvalidOperationException(why);
        }
        var outFile = Path.Combine(Path.GetTempPath(), $"delta-garmin-{Guid.NewGuid():N}.json");
        try
        {
            var start = new ProcessStartInfo(Python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-u", Script, "--tokens", TokenDir, "--dates", string.Join(',', days.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))), "--out", outFile })
            {
                start.ArgumentList.Add(arg);
            }
            start.Environment["PYTHONIOENCODING"] = "utf-8";

            using var proc = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start Python for Garmin sync.");
            using var kill = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
            var printed = proc.StandardOutput.ReadToEndAsync(ct);  // read, or a full pipe would stop it
            var stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            await printed;
            if (proc.ExitCode != 0 || !File.Exists(outFile))
            {
                // The last line says what went wrong; those before it are where in the script.
                var last = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                throw new InvalidOperationException(last is null ? $"Reading Garmin failed (exit code {proc.ExitCode})." : Quarantine.Clip(last, 300));
            }

            var json = await File.ReadAllTextAsync(outFile, ct);
            return new HealthFetch(IngestJson(health, json), Missed(json));
        }
        finally
        {
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch (IOException) { }
        }
    }

    /// <summary>The days the script says Garmin didn't answer for.</summary>
    public static IReadOnlyList<DateOnly> Missed(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("missed", out var missed) && missed.ValueKind == JsonValueKind.Array
            ? [.. missed.EnumerateArray().Select(d => DateOnly.ParseExact(d.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture))] : [];
    }

    /// <summary>Parses normalized JSON emitted by <c>Scripts/garmin_sync.py</c> into <see cref="HealthStore"/>.</summary>
    public static int IngestJson(HealthStore health, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var count = 0;

        if (root.TryGetProperty("days", out var daysEl) && daysEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in daysEl.EnumerateArray())
            {
                if (!d.TryGetProperty("day", out var dayEl) || !DateOnly.TryParse(dayEl.GetString(), CultureInfo.InvariantCulture, out var day))
                {
                    continue;
                }
                health.UpsertDaily(day, HealthSource.Garmin, new HealthDailyPatch(
                    SleepMinutes: IntOrNull(d, "sleepMinutes"),
                    DeepMinutes: IntOrNull(d, "deepMinutes"),
                    RemMinutes: IntOrNull(d, "remMinutes"),
                    SleepScore: IntOrNull(d, "sleepScore"),
                    BodyBatteryHigh: IntOrNull(d, "bodyBatteryHigh"),
                    BodyBatteryLow: IntOrNull(d, "bodyBatteryLow"),
                    BodyBatteryNow: IntOrNull(d, "bodyBatteryNow"),
                    RestingHr: IntOrNull(d, "restingHr"),
                    HrvStatus: StrOrNull(d, "hrvStatus"),
                    HrvMs: DblOrNull(d, "hrvMs"),
                    AvgStress: IntOrNull(d, "avgStress"),
                    Steps: IntOrNull(d, "steps"),
                    ActiveMinutes: IntOrNull(d, "activeMinutes")));
                count++;
            }
        }

        if (root.TryGetProperty("workouts", out var workoutsEl) && workoutsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var w in workoutsEl.EnumerateArray())
            {
                var extId = StrOrNull(w, "externalId");
                var activity = StrOrNull(w, "activityType") ?? "workout";
                if (extId is null || !DateTimeOffset.TryParse(StrOrNull(w, "start"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var start))
                {
                    continue;
                }
                health.UpsertWorkout(extId, HealthSource.Garmin, start, DblOrNull(w, "durationMinutes") ?? 0, activity,
                    DblOrNull(w, "distanceMeters"), IntOrNull(w, "avgHr"), IntOrNull(w, "calories"), DblOrNull(w, "trainingLoad"));
                count++;
            }
        }

        if (root.TryGetProperty("samples", out var samplesEl) && samplesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in samplesEl.EnumerateArray())
            {
                var metric = StrOrNull(s, "metric");
                var val = DblOrNull(s, "value");
                if (metric is null || val is null || !DateTimeOffset.TryParse(StrOrNull(s, "recordedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                {
                    continue;
                }
                health.AddSample(metric, val.Value, StrOrNull(s, "unit") ?? "", at, HealthSource.Garmin);
                count++;
            }
        }

        return count;
    }

    private static int? IntOrNull(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static double? DblOrNull(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static string? StrOrNull(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
