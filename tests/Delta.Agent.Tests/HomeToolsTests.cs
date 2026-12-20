using System.Text.Json.Nodes;
using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Home Assistant's MCP tools as Delta's home tools: names, what's left out, and HA's schema kept.</summary>
public class HomeToolsTests
{
    [Theory]
    [InlineData("intent__HassTurnOn", "homeTurnOn")]
    [InlineData("light__HassLightSet", "homeLightSet")]
    [InlineData("homeassistant__GetLiveContext", "homeGetLiveContext")]
    [InlineData("media_player__HassMediaPlayerMute", "homeMediaPlayerMute")]
    [InlineData("script__thermostat_preset", "homeThermostatPreset")]
    public void NamesFollowHomeAssistantsIntents(string haName, string expected) =>
        Assert.Equal(expected, HomeTools.DeltaName(haName));

    [Theory]
    [InlineData("calendar__get_events")]
    [InlineData("todo__HassListAddItem")]
    [InlineData("llm__GetDateTime")]
    [InlineData("intent__HassCancelAllTimers")]
    [InlineData("script__phone_set_alarm")]
    [InlineData("climate__HassClimateSetTemperature")]  // one temperature: a heat-cool range ignores it
    public void WhatDeltaHasItsOwnOfIsLeftOut(string haName) => Assert.Null(HomeTools.DeltaName(haName));

    [Fact]
    public void HomeAssistantsDescriptionAndSchemaAreKept()
    {
        var tools = JsonNode.Parse("""
            [
              {"name": "light__HassLightSet", "description": "Sets the brightness percentage or color of a light",
               "inputSchema": {"type": "object", "properties": {"area": {"type": "string"}, "brightness": {"type": "integer", "minimum": 0, "maximum": 100}}}},
              {"name": "todo__HassListAddItem", "description": "Add item to a todo list", "inputSchema": {"type": "object"}},
              {"name": "intent__HassTurnOn", "description": "Turns on a device", "inputSchema": {"type": "object", "properties": {"name": {"type": "string"}}}}
            ]
            """)!.AsArray();

        var loaded = HomeTools.FromMcp(tools);

        Assert.Equal(["homeLightSet", "homeTurnOn"], loaded.Keys);  // sorted, the list item tool left out
        Assert.Equal("light__HassLightSet", loaded["homeLightSet"].HaName);
        Assert.True(loaded["homeLightSet"].Definition.TryPickTool(out var tool));
        Assert.StartsWith("The house (Home Assistant): Sets the brightness", tool.Description);
        var schema = System.Text.Json.JsonSerializer.Serialize(tool.InputSchema);
        Assert.Contains("\"maximum\":100", schema);
        Assert.Contains("\"area\"", schema);
    }

    [Fact]
    public void ReadingTheHouseIsNotAnAction()
    {
        Assert.True(HomeTools.ReadsOnly("homeGetLiveContext"));
        Assert.True(HomeTools.ReadsOnly("homeThermostatStatus"));
        Assert.False(HomeTools.ReadsOnly("homeThermostatSet"));
        Assert.False(HomeTools.ReadsOnly("homeTurnOff"));
    }

    [Fact]
    public void HomeAssistantsBuiltInAnswerIsNotTrustedWithTheThermostat()
    {
        Assert.True(HomeAssistant.NotForBuiltIn(["climate.hallway_nest"]));  // "Temperature set to 70", nothing changed
        Assert.False(HomeAssistant.NotForBuiltIn(["light.front_porch"]));
        Assert.False(HomeAssistant.NotForBuiltIn([]));
    }
}
