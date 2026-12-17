using CloudVault.Core.Domain.Naming;
using Xunit;

namespace CloudVault.Domain.Tests;

public class NameMapperTests
{
    [Theory]
    [InlineData("a<b", "a\uFF1Cb")]
    [InlineData("a>b", "a\uFF1Eb")]
    [InlineData("a:b", "a\uFF1Ab")]
    [InlineData("a\"b", "a\uFF02b")]
    [InlineData("a/b", "a\uFF0Fb")]
    [InlineData("a\\b", "a\uFF3Cb")]
    [InlineData("a|b", "a\uFF5Cb")]
    [InlineData("a?b", "a\uFF1Fb")]
    [InlineData("a*b", "a\uFF0Ab")]
    [InlineData("a\u0001b", "a\u2401b")]
    [InlineData("a\u001Fb", "a\u241Fb")]
    [InlineData("name ", "name\u2420")]
    [InlineData("name.", "name\uFF0E")]
    [InlineData(".", "\uFF0E")]
    [InlineData("..", "\uFF0E\uFF0E")]
    [InlineData("a b.txt", "a b.txt")]
    [InlineData("a\uFF1Cb", "a\u201B\uFF1Cb")]
    [InlineData("a\u201Bb", "a\u201B\u201Bb")]
    public void Encode_matches_table(string drive, string win)
    {
        Assert.Equal(win, NameMapper.Encode(drive));
        Assert.Equal(drive, NameMapper.Decode(win));
    }

    [Theory]
    [InlineData("CON.txt", "CON\uFF3F.txt")]
    [InlineData("con", "con\uFF3F")]
    [InlineData("Lpt9.tar.gz", "Lpt9\uFF3F.tar.gz")]
    [InlineData("COM0", "COM0\uFF3F")]
    [InlineData("CONSOLE.txt", "CONSOLE.txt")]
    [InlineData("COM10", "COM10")]
    public void Reserved_device_names(string drive, string win)
    {
        Assert.Equal(win, NameMapper.ToWindowsName(drive, "id"));
        Assert.Equal(drive, NameMapper.Decode(win));
    }

    [Fact]
    public void Literal_marker_in_drive_name_survives_round_trip()
    {
        var drive = "CON\uFF3F.txt";
        var win = NameMapper.ToWindowsName(drive, "id");
        Assert.Equal(drive, NameMapper.Decode(win));
    }

    [Fact]
    public void Long_names_are_shortened_deterministically_and_keep_extension()
    {
        var drive = new string('x', 400) + ".mp4";
        var a = NameMapper.ToWindowsName(drive, "id1");
        var b = NameMapper.ToWindowsName(drive, "id1");
        var c = NameMapper.ToWindowsName(drive, "id2");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.True(a.Length <= 255);
        Assert.EndsWith(".mp4", a);
        Assert.Matches("~[0-9a-f]{6}\\.mp4$", a);
    }

    [Fact]
    public void Round_trip_100000_random_strings()
    {
        var rng = new Random(12345);
        var pool = "<>:\"/\\|?*. \u2420\uFF0E\uFF3F\u201B\uFF1C\u2401abXY0".ToCharArray();
        for (var i = 0; i < 100_000; i++)
        {
            var len = rng.Next(1, 24);
            var sb = new System.Text.StringBuilder();
            for (var j = 0; j < len; j++)
            {
                var r = rng.Next(10);
                if (r < 6) sb.Append(pool[rng.Next(pool.Length)]);
                else if (r < 7) sb.Append((char)rng.Next(1, 0x20));
                else if (r < 9) sb.Append((char)rng.Next(0x20, 0xD800));
                else sb.Append(char.ConvertFromUtf32(rng.Next(0x10000, 0x10FFFF)));
            }
            var s = sb.ToString();
            Assert.Equal(s, NameMapper.Decode(NameMapper.Encode(s)));
        }
    }

    [Fact]
    public void Duplicates_oldest_keeps_plain_name()
    {
        var map = NameMapper.AssignNames(
        [
            new("b", "photo.jpg", "image/jpeg", false, 200, null),
            new("a", "photo.jpg", "image/jpeg", false, 100, null),
            new("c", "PHOTO.JPG", "image/jpeg", false, 300, null),
        ]);
        Assert.Equal("photo.jpg", map["a"]);
        Assert.Equal("photo (2).jpg", map["b"]);
        Assert.Equal("PHOTO (3).JPG", map["c"]);
    }

    [Fact]
    public void Suffix_is_stable_when_original_is_deleted()
    {
        var map = NameMapper.AssignNames(
        [
            new("b", "photo.jpg", "image/jpeg", false, 200, "photo (2).jpg"),
        ]);
        Assert.Equal("photo (2).jpg", map["b"]);
    }

    [Fact]
    public void New_arrival_gets_next_unused_number_not_a_reused_one()
    {
        var map = NameMapper.AssignNames(
        [
            new("a", "x.txt", null, false, 100, "x.txt"),
            new("c", "x.txt", null, false, 300, "x (3).txt"),
            new("d", "x.txt", null, false, 400, null),
        ]);
        Assert.Equal("x (2).txt", map["d"]);
    }

    [Fact]
    public void Suffix_colliding_with_real_file_keeps_counting()
    {
        var map = NameMapper.AssignNames(
        [
            new("a", "p.txt", null, false, 1, null),
            new("b", "p.txt", null, false, 2, null),
            new("c", "p (2).txt", null, false, 3, null),
        ]);
        Assert.Equal("p.txt", map["a"]);
        Assert.Equal("p (2).txt", map["b"]);
        Assert.Equal("p (2) (2).txt", map["c"]);
    }

    [Fact]
    public void Google_docs_get_url_suffix_and_dedupe_before_double_extension()
    {
        var map = NameMapper.AssignNames(
        [
            new("a", "Budget", "application/vnd.google-apps.spreadsheet", false, 1, null),
            new("b", "Budget", "application/vnd.google-apps.spreadsheet", false, 2, null),
            new("c", "Notes", "application/vnd.google-apps.document", false, 1, null),
            new("d", "Link", "application/vnd.google-apps.shortcut", false, 1, null),
        ]);
        Assert.Equal("Budget.gsheet.url", map["a"]);
        Assert.Equal("Budget (2).gsheet.url", map["b"]);
        Assert.Equal("Notes.gdoc.url", map["c"]);
        Assert.Equal("Link.url", map["d"]);
    }

    [Fact]
    public void Folders_do_not_treat_dots_as_extensions()
    {
        var map = NameMapper.AssignNames(
        [
            new("a", "v1.2", null, true, 1, null),
            new("b", "v1.2", null, true, 2, null),
        ]);
        Assert.Equal("v1.2 (2)", map["b"]);
    }
}
