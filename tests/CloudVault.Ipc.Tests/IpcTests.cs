using CloudVault.Contracts;
using CloudVault.Core.Domain.Config;
using CloudVault.Core.Ipc;
using NSubstitute;
using Xunit;
namespace CloudVault.Ipc.Tests;

public sealed class IpcTests
{
    private static string Pipe() => "CloudVault.Test." + Guid.NewGuid().ToString("N");
    private static CoreStatus Status(bool paused = false) => new("Y", paused, "1.0", ["w"], @"Z:\c", 1, 2, 3, 4, false, 0, 0);

    private sealed class Events : ICoreEvents
    {
        public TaskCompletionSource<string> Account = new(); public TaskCompletionSource<NotificationInfo> Note = new();
        public void StatusChanged() { } public void AccountChanged(string id) => Account.TrySetResult(id);
        public void TransferProgress(long a, long b, long c, double d) { } public void QueueChanged(string id) { }
        public void ConflictDetected() { } public void Notification(NotificationInfo i) => Note.TrySetResult(i);
    }

    [Fact] public async Task Calls_flow_both_ways_and_complex_types_roundtrip()
    {
        var api = Substitute.For<ICoreApi>(); var name = Pipe();
        api.GetStatusAsync().Returns(Status());
        api.GetAccountsAsync().Returns([new AccountInfo("a", "L", "e@x", "ACTIVE", false, 5, 4, 3, 2, 1, 740, 60, 1, 2, 3, null)]);
        api.GetSettingsAsync().Returns(new CloudVaultConfig());
        using var server = new IpcServer(name, api, _ => true); server.Start();
        using var client = await IpcClient.ConnectAsync(name, null);
        var st = await client.Api.GetStatusAsync(); Assert.Equal("Y", st.MountLetter); Assert.Equal(4, st.Conflicts); Assert.Equal("w", st.Warnings[0]);
        var acc = (await client.Api.GetAccountsAsync()).Single(); Assert.Equal("e@x", acc.Email); Assert.Null(acc.LastError);
        Assert.Equal(@"Z:\CloudVaultCache".Length > 0, (await client.Api.GetSettingsAsync()).Cache.Directory.Length > 0);
        await client.Api.PauseAccountAsync("a"); await api.Received().PauseAccountAsync("a");
        var cfg = new CloudVaultConfig(); cfg.Cache.MaxSizeGb = 77;
        await client.Api.UpdateSettingsAsync(cfg);
        await api.Received().UpdateSettingsAsync(Arg.Is<CloudVaultConfig>(c => c.Cache.MaxSizeGb == 77));
    }

    [Fact] public async Task Server_notifications_reach_the_client()
    {
        var api = Substitute.For<ICoreApi>(); api.GetStatusAsync().Returns(Status()); var name = Pipe(); var ev = new Events();
        using var server = new IpcServer(name, api, _ => true); server.Start();
        using var client = await IpcClient.ConnectAsync(name, ev);
        server.Broadcast("AccountChanged", "acct-1"); server.Broadcast("Notification", new NotificationInfo("warn", "T", "B", null));
        Assert.Equal("acct-1", await ev.Account.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("T", (await ev.Note.Task.WaitAsync(TimeSpan.FromSeconds(5))).Title);
    }

    [Fact] public async Task A_client_whose_exe_is_not_allowed_is_rejected()
    {
        var api = Substitute.For<ICoreApi>(); api.GetStatusAsync().Returns(Status()); var name = Pipe(); string? seen = null;
        using var server = new IpcServer(name, api, p => { seen = p; return false; }); server.Start();
        await Assert.ThrowsAnyAsync<Exception>(() => IpcClient.ConnectAsync(name, null));
        Assert.False(string.IsNullOrEmpty(seen));                      // the server did look up the client's exe path
        await api.DidNotReceive().GetStatusAsync();
    }

    [Fact] public async Task At_most_eight_clients_are_served()
    {
        var api = Substitute.For<ICoreApi>(); api.GetStatusAsync().Returns(Status()); var name = Pipe();
        using var server = new IpcServer(name, api, _ => true); server.Start();
        var clients = new List<IpcClient>();
        for (var i = 0; i < IpcServer.MaxClients; i++) clients.Add(await IpcClient.ConnectAsync(name, null));
        await Assert.ThrowsAnyAsync<Exception>(() => IpcClient.ConnectAsync(name, null, timeoutMs: 1500));
        clients.ForEach(c => c.Dispose());
        await Task.Delay(300);
        using var again = await IpcClient.ConnectAsync(name, null);                   // a slot is free again
        Assert.NotNull(await again.Api.GetStatusAsync());
    }

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Local\Programs\CloudVault\CloudVault.Tray.exe", false, true)]
    [InlineData(@"C:\Users\u\AppData\Local\Programs\CloudVault\sub\..\CloudVault.Tray.exe", false, true)]
    [InlineData(@"C:\Temp\CloudVault.Tray.exe", false, false)]
    [InlineData(@"C:\Users\u\AppData\Local\Programs\CloudVault\evil.exe", false, false)]
    [InlineData(@"C:\Users\u\AppData\Local\Programs\CloudVault2\CloudVault.Tray.exe", false, false)]
    [InlineData(@"C:\dev\bin\CloudVault.Tray.exe", true, true)]
    [InlineData(@"C:\dev\bin\powershell.exe", true, false)]
    public void Client_policy_checks_install_folder_and_name(string path, bool dev, bool expected) =>
        Assert.Equal(expected, ClientPolicy.For(@"C:\Users\u\AppData\Local\Programs\CloudVault", dev)(path));

    [Fact] public void Client_policy_rejects_unknown_paths() => Assert.False(ClientPolicy.For(@"C:\x", true)(null));
}
