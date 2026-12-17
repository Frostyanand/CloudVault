using System.Xml.Linq;
using CloudVault.Core.Domain.Startup;
using Xunit;
namespace CloudVault.Domain.Tests;

public class StartupTaskTests
{
    [Fact] public void Task_xml_is_valid_and_follows_the_spec()
    {
        var xml = StartupTask.Xml(@"PC\anura", @"C:\Users\anura\AppData\Local\Programs\CloudVault\CloudVault.Core.exe");
        var doc = XDocument.Parse(xml); XNamespace n = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("PT10S", doc.Descendants(n + "Delay").Single().Value);
        Assert.Equal("LeastPrivilege", doc.Descendants(n + "RunLevel").Single().Value);
        Assert.Equal("IgnoreNew", doc.Descendants(n + "MultipleInstancesPolicy").Single().Value);
        Assert.Equal("false", doc.Descendants(n + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(n + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal("PT0S", doc.Descendants(n + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("PT1M", doc.Descendants(n + "Interval").Single().Value);
        Assert.Equal("999", doc.Descendants(n + "Count").Single().Value);
        Assert.Equal("--background", doc.Descendants(n + "Arguments").Single().Value);
        Assert.EndsWith("CloudVault.Core.exe", doc.Descendants(n + "Command").Single().Value);
        Assert.DoesNotContain("HighestAvailable", xml);
    }

    [Fact] public void Special_characters_in_names_and_paths_are_escaped()
    {
        var xml = StartupTask.Xml(@"PC\o'brien & co", @"C:\a&b\<x>\CloudVault.Core.exe");
        Assert.Equal(@"C:\a&b\<x>\CloudVault.Core.exe", XDocument.Parse(xml).Descendants().First(e => e.Name.LocalName == "Command").Value);
    }

    [Fact] public void Task_name_includes_the_user() => Assert.Equal(@"CloudVault\Core (anura)", StartupTask.TaskName("anura"));
}

public class TrayWatchdogTests
{
    [Fact] public void A_normal_exit_is_never_restarted() => Assert.False(new TrayWatchdog(() => DateTimeOffset.UtcNow).ShouldRestart(0));

    [Fact] public void Crashes_restart_at_most_three_times_per_hour()
    {
        var t = DateTimeOffset.UtcNow; var w = new TrayWatchdog(() => t);
        Assert.True(w.ShouldRestart(1)); Assert.True(w.ShouldRestart(-1)); Assert.True(w.ShouldRestart(1));
        Assert.False(w.ShouldRestart(1));
        t = t.AddMinutes(61);
        Assert.True(w.ShouldRestart(1));
    }
}

public class UpdateInfoTests
{
    private const string Release = """
    {"tag_name":"v1.2.3","name":"CloudVault 1.2.3","draft":false,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/v1.2.3","body":"notes",
     "assets":[{"name":"CloudVault-Setup-1.2.3.exe","browser_download_url":"https://github.com/o/r/releases/download/v1.2.3/CloudVault-Setup-1.2.3.exe"},
               {"name":"SHA256SUMS.txt","browser_download_url":"https://github.com/o/r/releases/download/v1.2.3/SHA256SUMS.txt"}]}
    """;

    [Theory]
    [InlineData("v1.2.3", "1.2.2", true)] [InlineData("1.10.0", "1.9.9", true)] [InlineData("v1.2.3", "1.2.3", false)]
    [InlineData("v1.2.3", "2.0.0", false)] [InlineData("v1.3.0-beta.1", "1.2.0", true)] [InlineData("garbage", "1.0.0", false)] [InlineData(null, "1.0.0", false)]
    public void Version_comparison(string? latest, string current, bool newer) => Assert.Equal(newer, UpdateInfo.IsNewer(latest, current));

    [Fact] public void A_good_release_is_parsed()
    {
        var r = UpdateInfo.ParseRelease(Release)!;
        Assert.Equal("1.2.3", r.Version); Assert.EndsWith("Setup-1.2.3.exe", r.InstallerUrl); Assert.EndsWith("SHA256SUMS.txt", r.ChecksumUrl);
    }

    [Theory]
    [InlineData("""{"tag_name":"v1.0.0","draft":true,"assets":[]}""")]
    [InlineData("""{"tag_name":"v1.0.0","prerelease":true,"assets":[]}""")]
    [InlineData("""{"tag_name":"v1.0.0","assets":[{"name":"notes.txt","browser_download_url":"https://x/y"}]}""")]
    [InlineData("""{"tag_name":"v1.0.0","assets":[{"name":"X-Setup.exe","browser_download_url":"http://insecure/x.exe"}]}""")]
    [InlineData("not json")]
    public void Unusable_releases_are_ignored(string json) => Assert.Null(UpdateInfo.ParseRelease(json));

    [Fact] public void Checksum_lookup_handles_sha256sum_format()
    {
        var h = new string('a', 64); var h2 = new string('B', 64);
        var text = $"{h}  other.zip\r\n{h2} *CloudVault-Setup-1.2.3.exe\r\n";
        Assert.Equal(h2.ToLowerInvariant(), UpdateInfo.FindChecksum(text, "CloudVault-Setup-1.2.3.exe"));
        Assert.Null(UpdateInfo.FindChecksum(text, "missing.exe"));
    }
}

public class ShellVerbTests
{
    [Fact] public void Applies_to_only_the_mounted_drive() => Assert.Equal("System.ItemPathDisplay:~<\"Y:\\\"", ShellVerbs.AppliesTo("Y:"));
    [Theory] [InlineData("Y:")] [InlineData("Y")] [InlineData("Y:\\")] public void Letter_formats_are_normalised(string l) => Assert.Equal("System.ItemPathDisplay:~<\"Y:\\\"", ShellVerbs.AppliesTo(l));
    [Fact] public void Command_quotes_both_the_program_and_the_selected_path() =>
        Assert.Equal("\"C:\\Program Files\\x\\CloudVault.Tray.exe\" --pin \"%1\"", ShellVerbs.Command(@"C:\Program Files\x\CloudVault.Tray.exe", ShellVerbs.All[0]));
    [Fact] public void Verbs_have_unique_keys_and_switches() { Assert.Equal(ShellVerbs.All.Count, ShellVerbs.All.Select(v => v.KeyName).Distinct().Count()); Assert.Equal(ShellVerbs.All.Count, ShellVerbs.All.Select(v => v.CommandSwitch).Distinct().Count()); }
}
