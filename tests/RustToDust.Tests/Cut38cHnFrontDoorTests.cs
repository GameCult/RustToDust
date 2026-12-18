using System;
using System.Collections.Generic;
using System.IO;
using GameCult.Networking.Quic;
using GameCult.Thing.Contract;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

public sealed class Cut38cHnFrontDoorTests
{
    private static string ResolveKryptonFontPath()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "assets", "fonts", "Krypton.ttf");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            string? parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir)
            {
                break;
            }
            dir = parent;
        }
        throw new FileNotFoundException("Could not locate assets/fonts/Krypton.ttf from test output directory.");
    }

    private static ThingHostSession CreateThingHost()
    {
        byte[] ttfBytes = File.ReadAllBytes(ResolveKryptonFontPath());
        var host = new ThingHostSession("rtd.cut38c.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);
        return host;
    }

    private static CommandInvocation MakeInvocation(string surfaceKey, string command, params CapturedInput[] captured) =>
        new(
            Guid.NewGuid().ToString("N"),
            surfaceKey,
            1L,
            command,
            new RecordPayload("rtd.test", ReadOnlyMemory<byte>.Empty),
            captured,
            "test-client",
            "2026-12-18T00:00:00Z",
            null,
            command,
            Array.Empty<string>());

    private sealed class HostMainMenuUi : IMainMenuUi
    {
        private readonly ThingHostSession _host;
        public HostMainMenuUi(ThingHostSession host) => _host = host;

        public void AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray) =>
            _host.AdmitStateArray(providerId, schemaId, key, writeArray);

        public void ShowSurface(string providerId, string surfaceKey, bool isModal) { }
        public void ClearSurface(string surfaceKey) { }
        public bool IsNodeTextInputFocused(string surfaceKey, string nodeId) => false;
        public string? LiveImeTextForFocusedNode(string surfaceKey, string nodeId) => null;
        public void ResetActiveSurfaceDrafts() { }
    }

    private sealed class HostBrowserUi : IServerBrowserUi
    {
        private readonly ThingHostSession _host;
        public HostBrowserUi(ThingHostSession host) => _host = host;

        public void AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray) =>
            _host.AdmitStateArray(providerId, schemaId, key, writeArray);

        public void PurgeRecords(string providerId, string schemaId) =>
            _host.PurgeRecords(providerId, schemaId);

        public bool IsNodeTextInputFocused(string surfaceKey, string nodeId) => false;
        public void ResetActiveSurfaceDrafts() { }
    }

    [Fact]
    public void ToggleMap_IsUnboundByDefault_AndKeyMHasNoDefaultBinding()
    {
        var bindings = new InputBindings();
        Assert.Equal(InputBindingCode.None, bindings.GetPrimary(InputActionId.ToggleMap));
        Assert.Equal(InputBindingCode.None, bindings.GetSecondary(InputActionId.ToggleMap));
        Assert.Null(bindings.FindConflict(InputBindingCode.FromKey(CanonicalKey.M), excludeAction: null, scope: InputConflictScope.Global));
    }

    [Fact]
    public void SoloColdStartDefaults_AreClearDaylight_WhileLobbyStillOffersLiveSion()
    {
        var settings = new GameSettings();
        Assert.Equal(WeatherMode.Clear, settings.DefaultWeatherMode);
        Assert.Equal(TimeOfDayMode.Day, settings.DefaultTimeOfDayMode);

        // Live Sion & Live Time of Day remain explicit opt-in choices in Solo Lobby & Settings
        Assert.Equal(WeatherMode.LiveSion, LobbySurfaceBuilder.OptionIndexToWeatherMode(LobbySurfaceBuilder.WeatherModeToOptionIndex(WeatherMode.LiveSion)));
        Assert.Equal(TimeOfDayMode.Live, LobbySurfaceBuilder.OptionIndexToTimeOfDay(LobbySurfaceBuilder.TimeOfDayToOptionIndex(TimeOfDayMode.Live)));
        using var localLobby = new LocalArenaSession(
            seed: 42,
            mapKind: ArenaMapKind.Desert,
            callsign: "Pilot",
            skipInitialDrop: true,
            squadSize: 1,
            startInLobby: true,
            weatherMode: WeatherMode.LiveSion,
            timeOfDayMode: TimeOfDayMode.Live);
        Assert.NotNull(localLobby.LobbyState);
        Assert.Equal((byte)WeatherMode.LiveSion, localLobby.LobbyState!.SelectedWeatherMode);
        Assert.Equal((byte)TimeOfDayMode.Live, localLobby.LobbyState.SelectedTimeOfDayMode);
    }

    [Fact]
    public void ServerBrowser_EmitsBackfillHintOnLowPopAndWiresReconnectCommand()
    {
        using ThingHostSession host = CreateThingHost();
        host.RegisterSchema(ServerBrowserSurfaceBuilder.BrowserStateSchema, ServerBrowserSurfaceBuilder.BrowserStateMembers);
        host.RegisterSchema(ServerBrowserSurfaceBuilder.BrowserRowSchema, ServerBrowserSurfaceBuilder.BrowserRowMembers);
        SurfaceDocument doc = ServerBrowserSurfaceBuilder.BuildBrowserSurface();
        host.AdmitSurface(doc);

        var controller = new ServerBrowserController();
        controller.AttachUi(new HostBrowserUi(host));

        // 0 servers -> AI backfill hint visible, RECONNECT hidden
        controller.PushBrowserState();
        Assert.True(controller.ShowBackfillHint);
        Assert.False(controller.CanReconnect);
        ThingFrameResult emptyFrame = host.Frame(1, 1280f, 720f, 1f);
        Assert.Empty(emptyFrame.Diagnostics);

        // 0/12 reachable server -> AI backfill hint remains visible
        QuicPeerId peer1 = QuicPeerId.Parse(new string('a', 64));
        var emptyServerRow = new ServerBrowserRowModel
        {
            Key = "dir:sion:1.2.3.4:3076",
            RecordKey = controller.NextRowRecordKey("sion"),
            Host = "1.2.3.4",
            Port = 3076,
            PingPort = 3077,
            ExpectedPeerId = peer1,
            Name = "Sion Official",
            Map = "SION",
            Humans = 0,
            MaxHumans = 12,
            Phase = "LOBBY",
            IsLocalProbe = false,
            Probing = false,
            TimedOut = false,
            PingMs = 24
        };
        controller.AddRow(emptyServerRow);
        controller.PushBrowserState();
        Assert.True(controller.ShowBackfillHint);

        // Populated server (> 2 humans) only -> backfill hint hides
        emptyServerRow.Humans = 5;
        controller.PushRowState(emptyServerRow);
        controller.PushBrowserState();
        Assert.False(controller.ShowBackfillHint);

        // Activate reconnect token and invoke sb_reconnect via ThingHostSession
        Guid token = Guid.NewGuid();
        var reconnectCalls = new List<(string Endpoint, string Callsign, Guid Token)>();
        controller.ReconnectRequested += (ep, cs, tok) => reconnectCalls.Add((ep, cs, tok));
        controller.SetReconnectAvailable("rtd.gamecult.org:3076", token);
        Assert.True(controller.CanReconnect);

        CommandResult res = controller.HandleBrowserCommand(MakeInvocation(
            ServerBrowserSurfaceBuilder.ServerBrowserSurfaceKey,
            "sb_reconnect",
            new CapturedInput("sb_callsign", new TextValue("Nomad"))));
        host.AdmitCommandResult(ServerBrowserSurfaceBuilder.DefaultProviderId, res);
        ThingFrameResult reconnFrame = host.Frame(2, 1280f, 720f, 1f);
        Assert.Empty(reconnFrame.Diagnostics);

        var call = Assert.Single(reconnectCalls);
        Assert.Equal("rtd.gamecult.org:3076", call.Endpoint);
        Assert.Equal("Nomad", call.Callsign);
        Assert.Equal(token, call.Token);
    }

    [Fact]
    public void MainMenu_HasFfaDefaultNoShopLinkAndTogglesFieldBriefingCleanly()
    {
        using ThingHostSession host = CreateThingHost();
        host.RegisterSchema(MainMenuSurfaceBuilder.MainMenuStateSchema, MainMenuSurfaceBuilder.BuildMainMenuSchemaMembers());
        host.RegisterSchema(MainMenuSurfaceBuilder.PauseStateSchema, MainMenuSurfaceBuilder.PauseStateMembers);

        SurfaceDocument mmDoc = MainMenuSurfaceBuilder.BuildMainMenuSurface();
        SurfaceDocument pauseDoc = MainMenuSurfaceBuilder.BuildPauseSurface();
        host.AdmitSurface(mmDoc);
        host.AdmitSurface(pauseDoc);

        // No BIFROST SHOP command on MainMenu surface
        foreach (var cmd in mmDoc.Commands)
        {
            Assert.NotEqual("mm_cos_shop", cmd.Id);
        }

        // Field Briefing has 4 concise bullets and zero [M] Switch Map references
        Assert.Equal(4, MainMenuSurfaceBuilder.FieldBriefingBullets.Length);
        foreach (var (_, body) in MainMenuSurfaceBuilder.FieldBriefingBullets)
        {
            Assert.DoesNotContain("Switch Map", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[M]", body, StringComparison.OrdinalIgnoreCase);
        }

        var controller = new MainMenuController();
        controller.AttachUi(new HostMainMenuUi(host));
        Assert.Equal((byte)1, controller.SelectedHostSquadSize);

        // Toggle MainMenu Field Briefing open and check mutual exclusivity + 0 ThingHost diagnostics
        controller.SetHostPanelOpen(true);
        Assert.True(controller.IsHostPanelOpen);
        controller.HandleMainMenuCommand(MakeInvocation(MainMenuSurfaceBuilder.MainMenuSurfaceKey, "mm_toggle_briefing"));
        Assert.True(controller.IsBriefingPanelOpen);
        Assert.False(controller.IsHostPanelOpen);
        Assert.False(controller.IsCustomizePanelOpen);
        Assert.Empty(host.Frame(1, 1280f, 720f, 1f).Diagnostics);

        controller.HandleMainMenuCommand(MakeInvocation(MainMenuSurfaceBuilder.MainMenuSurfaceKey, "mm_briefing_close"));
        Assert.False(controller.IsBriefingPanelOpen);
        Assert.Empty(host.Frame(2, 1280f, 720f, 1f).Diagnostics);

        // Toggle Pause Overlay Field Briefing open & close with 0 diagnostics
        controller.HandlePauseCommand(MakeInvocation(MainMenuSurfaceBuilder.PauseOverlaySurfaceKey, "pause_toggle_briefing"));
        Assert.True(controller.IsPauseBriefingOpen);
        Assert.Empty(host.Frame(3, 1280f, 720f, 1f).Diagnostics);

        controller.HandlePauseCommand(MakeInvocation(MainMenuSurfaceBuilder.PauseOverlaySurfaceKey, "pause_briefing_close"));
        Assert.False(controller.IsPauseBriefingOpen);
        Assert.Empty(host.Frame(4, 1280f, 720f, 1f).Diagnostics);
    }
}
