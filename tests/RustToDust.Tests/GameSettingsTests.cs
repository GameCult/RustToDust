using System;
using System.IO;
using RustToDust.Client;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class GameSettingsTests
{
    [Fact]
    public void Defaults_MatchExpectedBaseline()
    {
        var settings = new GameSettings();
        Assert.Equal("Pilot", settings.Callsign);
        Assert.True(settings.KillShotCamEnabled);
        Assert.Equal(TacticalRadarMode.PlayerRelative, settings.RadarMode);
        Assert.True(settings.ShowDropBrackets);
        Assert.Equal(WeatherMode.LiveSion, settings.DefaultWeatherMode);
    }

    [Theory]
    [InlineData(null, "Pilot")]
    [InlineData("", "Pilot")]
    [InlineData("   \t\r\n  ", "Pilot")]
    [InlineData("\u0007\u001b\u0000", "Pilot")]
    [InlineData("  Valkyrie  ", "Valkyrie")]
    [InlineData("Ace\t\nOne\r\0", "AceOne")]
    [InlineData("123456789012345678901234567890", "123456789012345678901234")]
    [InlineData("  PilotTwentyFourChars  PlusMore  ", "PilotTwentyFourChars  Pl")]
    [InlineData("NameWithTrailing        Space", "NameWithTrailing")]
    public void SanitizeCallsign_TrimsStripsControlsClampsAndFallsBack(string? raw, string expected)
    {
        string actual = GameSettings.SanitizeCallsign(raw);
        Assert.Equal(expected, actual);
        Assert.InRange(actual.Length, 1, GameSettings.MaxCallsignLength);
        foreach (char c in actual)
        {
            Assert.False(char.IsControl(c));
        }
    }

    [Fact]
    public void SaveAndReload_RoundtripsAllFieldsAndFiresChanged()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-game-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, GameSettings.DefaultFileName);
            var settings = GameSettings.Load(path);
            int changes = 0;
            settings.Changed += _ => changes++;

            settings.Apply(
                callsign: "  Kestrel\n09  ",
                killShotCamEnabled: false,
                radarMode: TacticalRadarMode.NorthUp,
                showDropBrackets: false,
                persist: true);
            Assert.Equal(1, changes);
            Assert.True(File.Exists(path));

            // No-op apply with equivalent sanitized values must not fire Changed
            settings.Apply(
                callsign: "Kestrel09",
                killShotCamEnabled: false,
                radarMode: TacticalRadarMode.NorthUp,
                showDropBrackets: false,
                persist: true);
            Assert.Equal(1, changes);

            var reloaded = GameSettings.Load(path);
            Assert.Equal("Kestrel09", reloaded.Callsign);
            Assert.False(reloaded.KillShotCamEnabled);
            Assert.Equal(TacticalRadarMode.NorthUp, reloaded.RadarMode);
            Assert.False(reloaded.ShowDropBrackets);

            reloaded.SetCallsign("SionVanguard", persist: true);
            Assert.Equal("SionVanguard", GameSettings.Load(path).Callsign);

            reloaded.SetRadarMode(TacticalRadarMode.PlayerRelative, persist: true);
            Assert.Equal(TacticalRadarMode.PlayerRelative, GameSettings.Load(path).RadarMode);

            reloaded.SetShowDropBrackets(true, persist: true);
            Assert.True(GameSettings.Load(path).ShowDropBrackets);

            reloaded.SetKillShotCamEnabled(true, persist: true);
            Assert.True(GameSettings.Load(path).KillShotCamEnabled);

            reloaded.SetDefaultWeatherMode(WeatherMode.StormBreak, persist: true);
            Assert.Equal(WeatherMode.StormBreak, GameSettings.Load(path).DefaultWeatherMode);

            reloaded.ResetToDefaults(persist: true);
            var afterReset = GameSettings.Load(path);
            Assert.Equal("Pilot", afterReset.Callsign);
            Assert.True(afterReset.KillShotCamEnabled);
            Assert.Equal(TacticalRadarMode.PlayerRelative, afterReset.RadarMode);
            Assert.True(afterReset.ShowDropBrackets);
            Assert.Equal(WeatherMode.LiveSion, afterReset.DefaultWeatherMode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LegacyMigration_InheritsKillShotCamOnceWhenGameSettingsMissing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-game-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string gamePath = Path.Combine(tempDir, GameSettings.DefaultFileName);
            string gfxPath = Path.Combine(tempDir, GraphicsSettings.DefaultFileName);

            File.WriteAllText(gfxPath, """
                {
                  "vfxResolutionScale": "Full",
                  "volumetricSamples": "High",
                  "sdfgiQuality": "Balanced",
                  "borderlessFullscreen": false,
                  "killShotCamEnabled": false
                }
                """);

            // One-way inheritance on first load when game_settings.json does not yet exist
            var migrated = GameSettings.Load(gamePath, gfxPath, persistMigrated: true);
            Assert.False(migrated.KillShotCamEnabled);
            Assert.Equal("Pilot", migrated.Callsign);
            Assert.Equal(TacticalRadarMode.PlayerRelative, migrated.RadarMode);
            Assert.True(migrated.ShowDropBrackets);
            Assert.True(File.Exists(gamePath));

            // Once game_settings.json exists, it is authoritative and never overwritten by legacy graphics_settings.json
            migrated.SetKillShotCamEnabled(true, persist: true);
            var reloaded = GameSettings.Load(gamePath, gfxPath, persistMigrated: true);
            Assert.True(reloaded.KillShotCamEnabled);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CorruptOrOutOfRangeJson_FallsBackSafely()
    {
        var corrupt = new GameSettings();
        Assert.False(corrupt.LoadFromJson("{ invalid json"));
        Assert.Equal("Pilot", corrupt.Callsign);
        Assert.True(corrupt.KillShotCamEnabled);
        Assert.Equal(TacticalRadarMode.PlayerRelative, corrupt.RadarMode);
        Assert.True(corrupt.ShowDropBrackets);

        var outOfRange = new GameSettings();
        Assert.True(outOfRange.LoadFromJson("""{"callsign":"   ","killShotCamEnabled":false,"radarMode":99,"showDropBrackets":false}"""));
        Assert.Equal("Pilot", outOfRange.Callsign);
        Assert.False(outOfRange.KillShotCamEnabled);
        Assert.Equal(TacticalRadarMode.PlayerRelative, outOfRange.RadarMode);
        Assert.False(outOfRange.ShowDropBrackets);
    }
}
