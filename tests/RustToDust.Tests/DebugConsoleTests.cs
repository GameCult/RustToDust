using System.Collections.Generic;
using System.Linq;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class DebugConsoleTests
{
    private sealed class FakeFireworksBridge : IFireworksConsoleBridge
    {
        public string? LastPlayedPath { get; private set; }
        public int DemoCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int StatusCalls { get; private set; }

        public string PlayTrack(string path)
        {
            LastPlayedPath = path;
            return $"Playing {path}";
        }

        public string StartDemo()
        {
            DemoCalls++;
            return "Demo started";
        }

        public string Stop()
        {
            StopCalls++;
            return "Stopped";
        }

        public string GetStatus()
        {
            StatusCalls++;
            return "Idle";
        }
    }

    private static DebugConsoleEngine CreateStandardEngine(IFireworksConsoleBridge? bridge = null)
    {
        var engine = new DebugConsoleEngine();
        engine.Register(new DebugConsoleCommandSpec(
            "time",
            "time <0-24|night|day|dawn|dusk|golden|live>",
            "Override time.",
            (_, _) => { },
            ["day", "dawn", "golden", "dusk", "night", "live"]));
        engine.Register(new DebugConsoleCommandSpec(
            "weather",
            "weather <clear|fog|rain|snow|storm|live>",
            "Override weather.",
            (_, _) => { },
            ["clear", "fog", "rain", "snow", "storm", "live"]));
        engine.Register(new DebugConsoleCommandSpec(
            "hud",
            "hud <on|off>",
            "Toggle HUD.",
            (_, _) => { },
            ["on", "off"]));
        engine.Register(new DebugConsoleCommandSpec(
            "freecam",
            "freecam [on|off]",
            "Toggle freecam.",
            (_, _) => { },
            ["on", "off"]));
        engine.Register(new DebugConsoleCommandSpec(
            "cam",
            "cam <valere|planta|grandpont|overview|reset>",
            "Camera presets.",
            (_, _) => { },
            ["valere", "planta", "grandpont", "overview", "reset"]));
        engine.Register(new DebugConsoleCommandSpec(
            "fireworks",
            "fireworks <play <path>|demo|stop|status>",
            "Fireworks hook.",
            (c, args) => DebugConsoleEngine.DispatchFireworksCommand(c, args, bridge),
            ["play", "demo", "stop", "status"]));
        return engine;
    }

    [Fact]
    public void Tokenize_HandlesQuotedWindowsPathsAndEscapes()
    {
        List<string> tokens = DebugConsoleEngine.Tokenize("fireworks play \"C:\\Music\\track 1.mp3\"");
        Assert.Equal(["fireworks", "play", @"C:\Music\track 1.mp3"], tokens);

        List<string> escaped = DebugConsoleEngine.Tokenize("echo \"hello \\\"world\\\"\" 'two words'");
        Assert.Equal(["echo", "hello \"world\"", "two words"], escaped);

        Assert.Empty(DebugConsoleEngine.Tokenize("   \t  "));
    }

    [Fact]
    public void History_NavigatesUpDownAndRestoresDraft()
    {
        var engine = new DebugConsoleEngine();
        engine.ExecuteLine("help");
        engine.ExecuteLine("help"); // deduplicated consecutive
        engine.ExecuteLine("time night");

        Assert.Equal(2, engine.History.Count);
        Assert.Equal("time night", engine.HistoryUp("wea"));
        Assert.Equal("help", engine.HistoryUp("time night"));
        Assert.Equal("help", engine.HistoryUp("help")); // clamped at oldest
        Assert.Equal("time night", engine.HistoryDown("help"));
        Assert.Equal("wea", engine.HistoryDown("time night")); // draft restored
    }

    [Fact]
    public void Complete_MatchesCommandsAndSubcommands()
    {
        DebugConsoleEngine engine = CreateStandardEngine();

        DebugConsoleCompletionResult cmdUnique = engine.Complete("we");
        Assert.True(cmdUnique.Changed);
        Assert.Equal("weather ", cmdUnique.Text);
        Assert.Equal(["weather"], cmdUnique.Candidates);

        DebugConsoleCompletionResult cmdAmbig = engine.Complete("f");
        Assert.Equal(["fireworks", "freecam"], cmdAmbig.Candidates);

        DebugConsoleCompletionResult subUnique = engine.Complete("cam pl");
        Assert.True(subUnique.Changed);
        Assert.Equal("cam planta", subUnique.Text);

        DebugConsoleCompletionResult subAll = engine.Complete("hud ");
        Assert.Equal(["off", "on"], subAll.Candidates);
    }

    [Fact]
    public void ExecuteLine_HelpAndUnknownCommand()
    {
        DebugConsoleEngine engine = CreateStandardEngine();
        Assert.True(engine.ExecuteLine("help"));
        Assert.Contains(engine.Lines, l => l.Kind == DebugConsoleLineKind.Info && l.Text.Contains("fireworks"));

        Assert.False(engine.ExecuteLine("notacommand"));
        Assert.Contains(engine.Lines, l => l.Kind == DebugConsoleLineKind.Error && l.Text.Contains("Unknown command"));
    }

    [Fact]
    public void DispatchFireworksCommand_HandlesNullBridgeAndAllSubcommands()
    {
        DebugConsoleEngine nullEngine = CreateStandardEngine(null);
        Assert.True(nullEngine.ExecuteLine("fireworks status"));
        Assert.Contains(nullEngine.Lines, l => l.Kind == DebugConsoleLineKind.Warn && l.Text.Contains("not registered"));

        var bridge = new FakeFireworksBridge();
        DebugConsoleEngine engine = CreateStandardEngine(bridge);

        Assert.True(engine.ExecuteLine("fireworks play \"C:\\Music\\ny show 2027.wav\""));
        Assert.Equal(@"C:\Music\ny show 2027.wav", bridge.LastPlayedPath);

        Assert.True(engine.ExecuteLine("fireworks demo"));
        Assert.Equal(1, bridge.DemoCalls);

        Assert.True(engine.ExecuteLine("fireworks stop"));
        Assert.Equal(1, bridge.StopCalls);

        Assert.True(engine.ExecuteLine("fireworks status"));
        Assert.Equal(1, bridge.StatusCalls);

        Assert.True(engine.ExecuteLine("fireworks play"));
        Assert.Contains(engine.Lines, l => l.Kind == DebugConsoleLineKind.Error && l.Text.Contains("Usage: fireworks play"));

        Assert.True(engine.ExecuteLine("fireworks bogus"));
        Assert.Contains(engine.Lines, l => l.Kind == DebugConsoleLineKind.Error && l.Text.Contains("Unknown fireworks subcommand"));
    }
}
