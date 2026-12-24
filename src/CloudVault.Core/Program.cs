using CloudVault.Core;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Config;
using CloudVault.Core.FileSystem;
using Fsp;

if (!args.Contains("--run") && !args.Contains("--background")) CloudVault.Core.ConsoleAttach.ForCommandLine();

// Phase 0/1 spike host: mounts a demo index so the WinFsp pipeline can be verified end to end.
// usage: CloudVault.Core --demo [dbPath]
if (args.Contains("--demo"))
{
    var dbPath = args.SkipWhile(a => a != "--demo").Skip(1).FirstOrDefault() ?? Path.Combine(Path.GetTempPath(), "cv-demo.db");
    if (File.Exists(dbPath)) File.Delete(dbPath);
    using (var c = Database.Open(dbPath))
    {
        Database.Migrate(c);
        new Microsoft.Data.Sqlite.SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,root_file_id,state,created_at,updated_at) VALUES('a','demo@x','demo','u','ROOT','ACTIVE',0,0)", c).ExecuteNonQuery();
        var repo = new ItemRepository(c, "a");
        var root = repo.InsertRoot("ROOT", "demo");
        var rows = new List<(ItemRow, string)>
        {
            (ItemRow.New("a", "d1", null, "Docs", true, "application/vnd.google-apps.folder"), "ROOT"),
            (ItemRow.New("a", "f1", null, "hello: world?.txt", false, "text/plain", size: 1_000_000), "ROOT"),
            (ItemRow.New("a", "f2", null, "hello: world?.txt", false, "text/plain", size: 10, created: DateTimeOffset.UtcNow), "ROOT"),
            (ItemRow.New("a", "f3", null, "CON.txt", false, "text/plain", size: 5), "ROOT"),
            (ItemRow.New("a", "g1", null, "Budget", false, "application/vnd.google-apps.spreadsheet", webViewLink: "https://docs.google.com/spreadsheets/d/xyz"), "d1"),
        };
        for (var i = 0; i < 2000; i++) rows.Add((ItemRow.New("a", $"m{i}", null, $"many{i:0000}.bin", false, "application/octet-stream", size: 4096), "d1"));
        repo.InsertTree(rows, "ROOT", root);
    }
    var letter = DriveLetterPicker.Choose(["Z:", "Y:", "X:", "W:"], DriveLetters.InUse()) ?? throw new InvalidOperationException("No free drive letter");
    var fs = new CloudVaultFileSystem(new ReadPool(dbPath), new PatternData(), new FixedSpace());
    var host = new FileSystemHost(fs);
    var st = host.Mount(letter, null, false, 0);
    if (st < 0) { Console.Error.WriteLine($"Mount failed: 0x{st:X8}"); return 1; }
    Console.WriteLine($"MOUNTED {letter}");
    var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
    File.WriteAllText(Path.Combine(Path.GetTempPath(), "cv-demo.letter"), letter);
    stop.Wait();
    host.Unmount();
    return 0;
}
if (args.Contains("--add-account"))
{
    var json = args.SkipWhile(a => a != "--add-account").Skip(1).FirstOrDefault() ?? throw new ArgumentException("path to oauth client json required");
    var data = args.SkipWhile(a => a != "--data").Skip(1).FirstOrDefault() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault");
    return await CloudVault.Core.AddAccountCommand.RunAsync(json, data);
}
if (args.Contains("--register-task")) { CloudVault.Core.StartupRegistrar.Register(Environment.ProcessPath!); Console.WriteLine("Startup task registered."); return 0; }
if (args.Contains("--unregister-task")) { CloudVault.Core.StartupRegistrar.Unregister(); Console.WriteLine("Startup task removed."); return 0; }
if (args.Contains("--stop"))
{
    // used by the installer: ask a running Core to unmount and exit, then wait for it. Nothing to do when it is not running.
    try
    {
        using var cl = await CloudVault.Core.Ipc.IpcClient.ConnectAsync(CloudVault.Core.Ipc.IpcServer.CurrentUserPipeName(), null, 3000);
        await cl.Api.ExitCoreAsync();
    }
    catch (Exception) { /* not running */ }
    var me = Environment.ProcessId; var until = DateTime.UtcNow.AddSeconds(15);
    while (DateTime.UtcNow < until && System.Diagnostics.Process.GetProcessesByName("CloudVault.Core").Any(p => p.Id != me)) await Task.Delay(300);
    // still there after 15 s: end it (state is crash-safe) so an installer is never blocked by a locked file
    foreach (var p in System.Diagnostics.Process.GetProcessesByName("CloudVault.Core").Where(p => p.Id != me)) { try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { } }
    foreach (var t in System.Diagnostics.Process.GetProcessesByName("CloudVault.Tray")) { try { t.CloseMainWindow(); t.WaitForExit(3000); if (!t.HasExited) t.Kill(); } catch (Exception) { } }
    return 0;
}
if (args.Contains("--rpc"))
{
    // developer tool: talk to a running Core over the pipe. usage: --rpc status|accounts|pause|resume|queue|pins|cache|conflicts|history
    var what = args.SkipWhile(a => a != "--rpc").Skip(1).FirstOrDefault() ?? "status";
    using var cl = await CloudVault.Core.Ipc.IpcClient.ConnectAsync(CloudVault.Core.Ipc.IpcServer.CurrentUserPipeName(), null);
    object? res = what switch
    {
        "status" => await cl.Api.GetStatusAsync(), "accounts" => await cl.Api.GetAccountsAsync(),
        "pause" => Do(cl.Api.PauseAllAsync()), "resume" => Do(cl.Api.ResumeAllAsync()),
        "queue" => await cl.Api.GetQueueAsync(null, "all", 0, 20), "pins" => await cl.Api.GetPinsAsync(),
        "limits" => await SetLimits(cl, args), "free" => Do(cl.Api.FreeUpSpaceAsync(args.SkipWhile(a => a != "free").Skip(1).First())),
        "move" => await cl.Api.MoveToAccountAsync(args.Skip(Array.IndexOf(args, "move") + 3).ToList(), args[Array.IndexOf(args, "move") + 1], args[Array.IndexOf(args, "move") + 2]),   // move <targetAccountId> <targetFolder> <path>...
        "cancel" => Do(cl.Api.CancelOperationAsync(long.Parse(args[Array.IndexOf(args, "cancel") + 1]))),
        "cache" => await cl.Api.GetCacheStatsAsync(), "conflicts" => await cl.Api.GetConflictsAsync(), "history" => await cl.Api.GetHistoryAsync(null, 0, 20),
        _ => throw new ArgumentException("unknown rpc " + what),
    };
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(res, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return 0;
    static object Do(Task t) { t.GetAwaiter().GetResult(); return "ok"; }
    static async Task<object> SetLimits(CloudVault.Core.Ipc.IpcClient cl, string[] a)
    {
        var i = Array.IndexOf(a, "limits"); var s = await cl.Api.GetSettingsAsync();
        s.Bandwidth.UploadKBps = int.Parse(a[i + 1]); s.Bandwidth.DownloadKBps = int.Parse(a[i + 2]);
        return await cl.Api.UpdateSettingsAsync(s);
    }
}
if (args.Contains("--poke"))
{
    var rest = args.SkipWhile(a => a != "--poke").Skip(1).ToArray();
    return await CloudVault.Core.PokeCommand.RunAsync(rest[0], rest.Skip(1).ToArray());
}
if (args.Contains("--run") || args.Contains("--background"))
{
    var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault");
    string? Opt(string n) => args.SkipWhile(a => a != n).Skip(1).FirstOrDefault() is { } v && !v.StartsWith("--") ? v : null;
    return await CloudVault.Core.CoreHost.RunAsync(local, Opt("--run"), Opt("--cache"), dev: args.Contains("--dev"), noTray: args.Contains("--no-tray"));
}
Console.WriteLine("CloudVault.Core: not implemented yet (use --demo or --add-account).");
return 0;

sealed class PatternData : IFileDataProvider
{
    public int Read(ItemRow item, long offset, Span<byte> buffer)
    {
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)((offset + i) % 251);
        return buffer.Length;
    }
}

sealed class FixedSpace : IVolumeSpace { public (long, long) Get() => (20L << 40, 15L << 40); }
