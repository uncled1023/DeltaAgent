namespace Delta.Agent;

/// <summary>
/// One queue per machine for work that can't share it (docs/orchestrator.md, "Machine services"): Delta and every workspace on
/// the machine take turns at the GPU (speech to text, the wake-word training), one at a time, whichever process asks. A turn is
/// a file held open alone in the machine's folder, so it ends with the process that held it, however that ends.
/// </summary>
public static class MachineQueue
{
    public const string Gpu = "gpu";

    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    /// <summary>Waits for the machine's turn at <paramref name="name"/>; disposing the result gives it back.</summary>
    public static async Task<IDisposable> TakeAsync(string machineDirectory, string name, CancellationToken ct, Action? waiting = null)
    {
        Directory.CreateDirectory(machineDirectory);
        var path = Path.Combine(machineDirectory, $"{name}.turn");
        var told = false;
        while (true)
        {
            try
            {
                var turn = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                turn.SetLength(0);
                var who = System.Text.Encoding.UTF8.GetBytes($"{Environment.ProcessId} {DateTimeOffset.Now:O}");
                turn.Write(who);
                turn.Flush();
                return turn;
            }
            catch (IOException)
            {
                // Another process has it (or is just giving it back): wait our turn.
                if (!told)
                {
                    waiting?.Invoke();
                    told = true;
                }
                await Task.Delay(Poll, ct);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(Poll, ct);  // being deleted as its holder closes it
            }
        }
    }
}
