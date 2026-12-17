using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Xunit;
namespace CloudVault.FsCompat.Tests;

/// <summary>
/// Real-filesystem behaviour against a MOUNTED CloudVault drive (spec phase 3 / 22). Opt in with
/// CV_FSCOMPAT=&lt;a folder on the mounted drive, e.g. Y:\account\cv-fscompat&gt;. Each test works in its own sub-folder; deletes go to Drive Trash only.
/// Tests are skipped (pass trivially) when the variable is not set, so the normal suite never touches a drive.
/// </summary>
public sealed class FsCompatTests : IDisposable
{
    private static readonly string? Root = Environment.GetEnvironmentVariable("CV_FSCOMPAT");
    private readonly string _dir;
    public FsCompatTests() { if (Root is null) { _dir = ""; return; } _dir = Path.Combine(Root, "t-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(_dir); }
    public void Dispose() { if (Root is not null) try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static bool Skip => Root is null;
    private string P(string name) => Path.Combine(_dir, name);
    private static byte[] Bytes(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    private static string Md5(byte[] b) => Convert.ToHexString(MD5.HashData(b));
    private static string Md5File(string p) { using var f = File.OpenRead(p); return Convert.ToHexString(MD5.HashData(f)); }

    [Fact] public void Create_write_read_back_small_file()
    {
        if (Skip) return;
        File.WriteAllText(P("a.txt"), "hello CloudVault");
        Assert.Equal("hello CloudVault", File.ReadAllText(P("a.txt")));
        Assert.Equal(16, new FileInfo(P("a.txt")).Length);
    }

    [Fact] public void Large_file_round_trips_with_matching_md5()
    {
        if (Skip) return;
        var data = Bytes(30 * 1024 * 1024); File.WriteAllBytes(P("big.bin"), data);
        Assert.Equal(Md5(data), Md5File(P("big.bin")));
    }

    [Fact] public void Random_access_reads_return_the_right_bytes()
    {
        if (Skip) return;
        var data = Bytes(12 * 1024 * 1024); File.WriteAllBytes(P("r.bin"), data);
        using var f = new FileStream(P("r.bin"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var rnd = new Random(4);
        for (var i = 0; i < 25; i++)
        {
            var off = rnd.Next(0, data.Length - 5000); var n = rnd.Next(1, 5000); var buf = new byte[n];
            f.Position = off; f.ReadExactly(buf);
            Assert.Equal(data.AsSpan(off, n).ToArray(), buf);
        }
    }

    [Fact] public void Overwrite_in_the_middle_keeps_the_rest()
    {
        if (Skip) return;
        var data = Bytes(2 * 1024 * 1024); File.WriteAllBytes(P("o.bin"), data);
        using (var f = new FileStream(P("o.bin"), FileMode.Open, FileAccess.ReadWrite)) { f.Position = 1000; f.Write(new byte[] { 9, 9, 9, 9 }); }
        var back = File.ReadAllBytes(P("o.bin")); Assert.Equal(data.Length, back.Length);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, back[1000..1004]); Assert.Equal(data[..1000], back[..1000]); Assert.Equal(data[1004..], back[1004..]);
    }

    [Fact] public void Truncate_and_extend()
    {
        if (Skip) return;
        File.WriteAllBytes(P("t.bin"), Bytes(10_000));
        using (var f = new FileStream(P("t.bin"), FileMode.Open, FileAccess.ReadWrite)) { f.SetLength(4000); }
        Assert.Equal(4000, new FileInfo(P("t.bin")).Length);
        using (var f = new FileStream(P("t.bin"), FileMode.Open, FileAccess.ReadWrite)) { f.SetLength(9000); }
        var b = File.ReadAllBytes(P("t.bin")); Assert.Equal(9000, b.Length); Assert.All(b[4000..], x => Assert.Equal(0, x));
    }

    [Fact] public void Append_works()
    {
        if (Skip) return;
        File.WriteAllText(P("ap.txt"), "one"); File.AppendAllText(P("ap.txt"), "two"); File.AppendAllText(P("ap.txt"), "three");
        Assert.Equal("onetwothree", File.ReadAllText(P("ap.txt")));
    }

    [Fact] public void Rename_file_and_move_between_folders()
    {
        if (Skip) return;
        File.WriteAllText(P("x.txt"), "x"); Directory.CreateDirectory(P("sub"));
        File.Move(P("x.txt"), P("y.txt")); Assert.False(File.Exists(P("x.txt"))); Assert.Equal("x", File.ReadAllText(P("y.txt")));
        File.Move(P("y.txt"), P("sub\\z.txt")); Assert.Equal("x", File.ReadAllText(P("sub\\z.txt")));
    }

    [Fact] public void Rename_a_folder_with_contents()
    {
        if (Skip) return;
        Directory.CreateDirectory(P("d1")); File.WriteAllText(P("d1\\a.txt"), "a"); Directory.CreateDirectory(P("d1\\inner")); File.WriteAllText(P("d1\\inner\\b.txt"), "b");
        Directory.Move(P("d1"), P("d2"));
        Assert.False(Directory.Exists(P("d1"))); Assert.Equal("a", File.ReadAllText(P("d2\\a.txt"))); Assert.Equal("b", File.ReadAllText(P("d2\\inner\\b.txt")));
    }

    [Fact] public void Delete_file_and_recursive_folder()
    {
        if (Skip) return;
        File.WriteAllText(P("del.txt"), "d"); File.Delete(P("del.txt")); Assert.False(File.Exists(P("del.txt")));
        Directory.CreateDirectory(P("tree\\a\\b")); File.WriteAllText(P("tree\\a\\b\\f.txt"), "f"); File.WriteAllText(P("tree\\g.txt"), "g");
        Directory.Delete(P("tree"), true); Assert.False(Directory.Exists(P("tree")));
    }

    [Fact] public void Word_style_safe_save_replaces_the_original_atomically()
    {
        if (Skip) return;
        File.WriteAllText(P("doc.docx"), "version 1");
        // Word: write ~tmp, rename original to backup, rename temp to original, delete backup
        File.WriteAllText(P("~WRD0001.tmp"), "version 2");
        File.Move(P("doc.docx"), P("doc.bak")); File.Move(P("~WRD0001.tmp"), P("doc.docx")); File.Delete(P("doc.bak"));
        Assert.Equal("version 2", File.ReadAllText(P("doc.docx")));
        Assert.False(File.Exists(P("doc.bak"))); Assert.False(File.Exists(P("~WRD0001.tmp")));
    }

    [Fact] public void Replace_by_move_with_overwrite_flag()
    {
        if (Skip) return;
        File.WriteAllText(P("target.txt"), "old"); File.WriteAllText(P("new.tmp"), "new");
        File.Move(P("new.tmp"), P("target.txt"), overwrite: true);
        Assert.Equal("new", File.ReadAllText(P("target.txt"))); Assert.False(File.Exists(P("new.tmp")));
    }

    [Fact] public void File_Replace_with_backup_like_Excel()
    {
        if (Skip) return;
        File.WriteAllText(P("book.xlsx"), "v1"); File.WriteAllText(P("book.tmp"), "v2");
        File.Replace(P("book.tmp"), P("book.xlsx"), P("book.xlsx.bak"));
        Assert.Equal("v2", File.ReadAllText(P("book.xlsx")));
    }

    [Fact] public void Listing_returns_every_file_in_a_large_folder()
    {
        if (Skip) return;
        Directory.CreateDirectory(P("many"));
        for (var i = 0; i < 300; i++) File.WriteAllText(P($"many\\f{i:000}.txt"), i.ToString());
        var names = Directory.GetFiles(P("many")).Select(Path.GetFileName).OrderBy(x => x).ToList();
        Assert.Equal(300, names.Count); Assert.Equal("f000.txt", names[0]); Assert.Equal("f299.txt", names[^1]);
    }

    [Fact] public void Names_are_case_insensitive_but_case_preserving()
    {
        if (Skip) return;
        File.WriteAllText(P("MixedCase.TXT"), "m");
        Assert.True(File.Exists(P("mixedcase.txt")));
        Assert.Equal("MixedCase.TXT", Directory.GetFiles(_dir, "mixedcase.txt").Select(Path.GetFileName).Single());
        Assert.Throws<IOException>(() => new FileStream(P("MIXEDCASE.txt"), FileMode.CreateNew));
    }

    [Fact] public void Unicode_and_spaces_in_names()
    {
        if (Skip) return;
        foreach (var n in new[] { "日本語 ファイル.txt", "émoji 😀 test.txt", "with  double  spaces.txt", "ünïcödé.txt" })
        { File.WriteAllText(P(n), n); Assert.Equal(n, File.ReadAllText(P(n))); Assert.Contains(n, Directory.GetFiles(_dir).Select(Path.GetFileName)); }
    }

    [Fact] public void Characters_Windows_forbids_in_Drive_names_never_appear_here_but_long_names_work()
    {
        if (Skip) return;
        var longName = new string('n', 200) + ".txt"; File.WriteAllText(P(longName), "long"); Assert.Equal("long", File.ReadAllText(P(longName)));
    }

    [Fact] public void Opening_a_missing_file_gives_FileNotFound_and_a_directory_as_file_gives_access_denied()
    {
        if (Skip) return;
        Assert.Throws<FileNotFoundException>(() => File.ReadAllText(P("nope.txt")));
        Directory.CreateDirectory(P("adir"));
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(P("adir")));
        Assert.Throws<DirectoryNotFoundException>(() => File.ReadAllText(P("missing\\x.txt")));
    }

    [Fact] public void Sharing_violation_when_another_handle_blocks_it()
    {
        if (Skip) return;
        File.WriteAllText(P("lock.txt"), "x");
        using var h = new FileStream(P("lock.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => File.ReadAllText(P("lock.txt")));
    }

    [Fact] public void Delete_on_close_removes_the_file()
    {
        if (Skip) return;
        using (new FileStream(P("doc.tmp"), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose)) { }
        Assert.False(File.Exists(P("doc.tmp")));
    }

    [Fact] public void Timestamps_can_be_set_and_read_back()
    {
        if (Skip) return;
        File.WriteAllText(P("ts.txt"), "t"); var when = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(P("ts.txt"), when);
        Assert.Equal(when, File.GetLastWriteTimeUtc(P("ts.txt")));
    }

    [Fact] public void Attributes_hidden_and_readonly_are_accepted()
    {
        if (Skip) return;
        // Drive has no attribute storage: the calls must succeed (Office does this) even though only the read-only state of Google items is reported.
        File.WriteAllText(P("attr.txt"), "t"); File.SetAttributes(P("attr.txt"), FileAttributes.Hidden | FileAttributes.ReadOnly);
        File.SetAttributes(P("attr.txt"), FileAttributes.Normal); File.Delete(P("attr.txt"));
        Assert.False(File.Exists(P("attr.txt")));
    }

    [Fact] public void Many_small_files_copied_in_parallel_are_all_intact()
    {
        if (Skip) return;
        Directory.CreateDirectory(P("par"));
        var set = Enumerable.Range(0, 120).ToDictionary(i => $"p{i:000}.bin", i => Bytes(1000 + i * 37, i));
        Parallel.ForEach(set, new ParallelOptions { MaxDegreeOfParallelism = 8 }, kv => File.WriteAllBytes(P("par\\" + kv.Key), kv.Value));
        foreach (var (name, data) in set) Assert.Equal(Md5(data), Md5File(P("par\\" + name)));
    }

    [Fact] public void Concurrent_readers_of_one_large_file_all_get_correct_data()
    {
        if (Skip) return;
        var data = Bytes(20 * 1024 * 1024); File.WriteAllBytes(P("shared.bin"), data); var want = Md5(data);
        var results = Enumerable.Range(0, 6).AsParallel().WithDegreeOfParallelism(6).Select(_ => Md5File(P("shared.bin"))).ToList();
        Assert.All(results, r => Assert.Equal(want, r));
    }

    [Fact] public async Task Reading_while_writing_another_file_does_not_interfere()
    {
        if (Skip) return;
        var a = Bytes(8 * 1024 * 1024, 1); File.WriteAllBytes(P("a.bin"), a);
        var write = Task.Run(() => File.WriteAllBytes(P("b.bin"), Bytes(8 * 1024 * 1024, 2)));
        for (var i = 0; i < 3; i++) Assert.Equal(Md5(a), Md5File(P("a.bin")));
        await write; Assert.Equal(Md5(Bytes(8 * 1024 * 1024, 2)), Md5File(P("b.bin")));
    }

    [Fact] public void Empty_files_and_empty_folders()
    {
        if (Skip) return;
        File.Create(P("empty.txt")).Dispose(); Assert.Equal(0, new FileInfo(P("empty.txt")).Length);
        Directory.CreateDirectory(P("emptydir")); Assert.Empty(Directory.GetFileSystemEntries(P("emptydir")));
    }

    [Fact] public void Recreating_a_deleted_name_works()
    {
        if (Skip) return;
        File.WriteAllText(P("again.txt"), "1"); File.Delete(P("again.txt")); File.WriteAllText(P("again.txt"), "2");
        Assert.Equal("2", File.ReadAllText(P("again.txt")));
    }

    [Fact] public void Copy_within_the_drive_preserves_content()
    {
        if (Skip) return;
        var data = Bytes(3 * 1024 * 1024); File.WriteAllBytes(P("src.bin"), data); File.Copy(P("src.bin"), P("dst.bin"));
        Assert.Equal(Md5(data), Md5File(P("dst.bin"))); Assert.Equal(Md5(data), Md5File(P("src.bin")));
    }

    [Fact] public void Volume_info_reports_space()
    {
        if (Skip) return;
        var di = new DriveInfo(Path.GetPathRoot(_dir)!);
        Assert.True(di.TotalSize > 0 && di.AvailableFreeSpace >= 0 && di.AvailableFreeSpace <= di.TotalSize);
        Assert.Equal("CloudVault", di.DriveFormat);                              // spec 12.1: shown in drive properties
    }
}
