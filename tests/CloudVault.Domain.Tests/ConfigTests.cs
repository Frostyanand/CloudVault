using CloudVault.Core.Domain.Config;
using Xunit;
namespace CloudVault.Domain.Tests;

public class ConfigTests
{
    private static CloudVaultConfig P(string? json, out List<string> w) => CloudVaultConfig.Parse(json, out w, s => s.Replace("%LOCALAPPDATA%", @"C:\Users\x\AppData\Local"));

    [Fact] public void Finished_uploads_are_kept_in_the_cache_unless_switched_off()
    {
        Assert.True(P(null, out _).Cache.KeepFinishedUploads);
        var off = P("{\"cache\":{\"keepFinishedUploads\":false}}", out var w);
        Assert.Empty(w); Assert.False(off.Cache.KeepFinishedUploads);
        Assert.False(P(off.ToJson(), out _).Cache.KeepFinishedUploads);   // survives being saved and read back
    }

    [Fact] public void Empty_input_gives_the_spec_defaults_without_warnings()
    {
        var c = P(null, out var w);
        Assert.Empty(w);
        Assert.Equal(45, c.Sync.PollSeconds); Assert.Equal(8, c.Api.RequestsPerSecond); Assert.Equal(10, c.Api.Burst);
        Assert.Equal(100, c.Cache.MaxSizeGb); Assert.Equal(30, c.Cache.MinFreeDiskGb); Assert.Equal(1024, c.Cache.BlockSizeKb);
        Assert.Equal(64, c.Upload.ChunkMb); Assert.Equal(740, c.Upload.DailyBudgetGb); Assert.Equal(10, c.SafeSave.HoldWindowSeconds);
        Assert.Equal(120, c.MoveGuard.WindowSeconds); Assert.Equal("openFlyout", c.Tray.LeftClick);          // owner chose the panel (D-001)
        Assert.Equal(@"C:\Users\x\AppData\Local\CloudVault\cache", c.Cache.Directory);
        Assert.Contains("~$*", c.Upload.TempPatterns);
    }

    [Fact] public void Partial_file_keeps_other_defaults_and_valid_values_are_used()
    {
        var c = P("{\"sync\":{\"pollSeconds\":60},\"cache\":{\"directory\":\"Z:\\\\CloudVaultCache\",\"maxSizeGb\":250}}", out var w);
        Assert.Empty(w); Assert.Equal(60, c.Sync.PollSeconds); Assert.Equal(250, c.Cache.MaxSizeGb); Assert.Equal(@"Z:\CloudVaultCache", c.Cache.Directory); Assert.Equal(8, c.Api.RequestsPerSecond);
    }

    [Fact] public void Out_of_range_values_fall_back_with_a_warning_each()
    {
        var c = P("{\"sync\":{\"pollSeconds\":1},\"api\":{\"requestsPerSecond\":9999},\"upload\":{\"dailyBudgetGb\":900,\"chunkMb\":2},\"tray\":{\"leftClick\":\"explode\"},\"mount\":{\"driveLetter\":\"ZZ\"},\"logging\":{\"level\":\"Loud\"}}", out var w);
        Assert.Equal(45, c.Sync.PollSeconds); Assert.Equal(8, c.Api.RequestsPerSecond); Assert.Equal(740, c.Upload.DailyBudgetGb); Assert.Equal(64, c.Upload.ChunkMb);
        Assert.Equal("openFlyout", c.Tray.LeftClick); Assert.Equal("Z:", c.Mount.DriveLetter); Assert.Equal("Information", c.Logging.Level);
        Assert.Equal(7, w.Count);
    }

    [Fact] public void Broken_json_yields_defaults_and_a_warning()
    {
        var c = P("{ not json", out var w);
        Assert.Single(w); Assert.Equal(45, c.Sync.PollSeconds);
    }

    [Fact] public void Block_size_is_fixed_at_one_mebibyte()
    {
        var c = P("{\"cache\":{\"blockSizeKb\":64}}", out var w);
        Assert.Equal(1024, c.Cache.BlockSizeKb); Assert.Single(w);
    }

    [Fact] public void Round_trip_through_json_is_stable()
    {
        var a = P(null, out _); var b = P(a.ToJson(), out var w);
        Assert.Empty(w); Assert.Equal(a.ToJson(), b.ToJson());
    }

    [Fact] public void Comments_and_trailing_commas_are_tolerated() =>
        Assert.Equal(90, P("{ // note\n \"sync\": { \"pollSeconds\": 90, }, }", out _).Sync.PollSeconds);
}
