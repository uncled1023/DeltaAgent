using System.Runtime.CompilerServices;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>
/// Before any test runs: every <see cref="DeltaOptions"/> a test makes points at an address where nothing listens, so no
/// test reaches the user's local model, Home Assistant or message bridge (a test that needs one sets its own fake).
/// </summary>
internal static class TestIsolation
{
    public const string Nowhere = "http://127.0.0.1:9";

    [ModuleInitializer]
    internal static void PointServicesNowhere()
    {
        DeltaOptions.Unconfigured.OllamaUrl = Nowhere;
        DeltaOptions.Unconfigured.HomeAssistantUrl = Nowhere;
        DeltaOptions.Unconfigured.BridgeUrl = Nowhere + "/";
    }
}
