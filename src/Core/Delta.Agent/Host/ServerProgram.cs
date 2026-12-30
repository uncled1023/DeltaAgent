using Delta.Agent;
using Delta.Installing;

namespace Delta.Host;

/// <summary>
/// What install-service.ps1 asks of the app it puts in place, so the script and Host's own updates start, check and undo the
/// same way (<see cref="EveryDelta"/>):
/// <code>
/// Delta.Agent.exe server answering                                 the services that answer now, one a line
/// Delta.Agent.exe server start --since &lt;UTC time&gt; [--must a,b]     starts everyone; when one that must doesn't answer, stops
///                                                                  them, puts back databases upgraded since, and exits 1
/// </code>
/// </summary>
public static class ServerProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Only on Windows.");
            return 2;
        }
        var options = DeltaOptions.OnThisServer();
        var data = Path.GetFullPath(options.DataDirectory);
        var every = new EveryDelta(new WindowsServices(Path.Combine(AppContext.BaseDirectory, "Delta.Agent.exe")), data,
            HostEndpoints.LocalHub(options.Urls), Console.Error.WriteLine);
        switch (args)
        {
            case ["server", "answering"]:
                foreach (var service in await every.AnsweringAsync())
                {
                    Console.WriteLine(service);
                }
                return 0;
            case ["server", "start", "--since", var time, ..] when DateTimeOffset.TryParse(time, null,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var since):
                var must = args is [_, _, _, _, "--must", var names] ? names.Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
                if (await every.StartAsync(must) is not { } problem)
                {
                    return 0;
                }
                Console.Error.WriteLine(problem);
                every.StopAll();
                await every.RestoreDatabasesAsync(since.UtcDateTime);
                return 1;
            default:
                Console.Error.WriteLine("server answering | server start --since <UTC time> [--must <service,service>]");
                return 2;
        }
    }
}
