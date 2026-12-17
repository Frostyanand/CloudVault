using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CloudVault.Contracts;
using StreamJsonRpc;

namespace CloudVault.Core.Ipc;

/// <summary>Named-pipe JSON-RPC server (spec 19.1): current user only, max 8 clients, client exe must be allowed.</summary>
public sealed class IpcServer : IDisposable
{
    public const int MaxClients = 8;
    private readonly string _pipeName;
    private readonly ICoreApi _api;
    private readonly Func<string?, bool> _clientExeAllowed;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<JsonRpc> _clients = new();
    private readonly object _gate = new();
    private Task? _loop;

    public Action<string>? Log { get; set; }
    public int ClientCount { get { lock (_gate) return _clients.Count; } }

    public IpcServer(string pipeName, ICoreApi api, Func<string?, bool> clientExeAllowed)
    { _pipeName = pipeName; _api = api; _clientExeAllowed = clientExeAllowed; }

    public static string CurrentUserPipeName() => PipeNames.For(WindowsIdentity.GetCurrent().User!.Value);

    public void Start() => _loop = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, MaxClients + 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Log?.Invoke("ipc accept failed: " + e.Message); await Task.Delay(500).ConfigureAwait(false); continue; }

            if (ClientCount >= MaxClients) { Log?.Invoke("ipc: too many clients; rejected"); pipe.Dispose(); continue; }
            var exe = ClientExePath(pipe);
            if (!_clientExeAllowed(exe)) { Log?.Invoke("ipc: rejected client " + (exe ?? "(unknown)")); pipe.Dispose(); continue; }
            _ = Task.Run(() => ServeAsync(pipe));
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(pipe, new SystemTextJsonFormatter()));
        rpc.AddLocalRpcTarget(_api, new JsonRpcTargetOptions { AllowNonPublicInvocation = false });
        lock (_gate) _clients.Add(rpc);
        rpc.StartListening();
        try { await rpc.Completion.ConfigureAwait(false); } catch { /* client went away */ }
        finally { lock (_gate) _clients.Remove(rpc); rpc.Dispose(); pipe.Dispose(); }
    }

    /// <summary>Send a notification (spec 19.3) to every connected client.</summary>
    public void Broadcast(string method, params object?[] args)
    {
        JsonRpc[] snapshot; lock (_gate) snapshot = _clients.ToArray();
        foreach (var c in snapshot) _ = c.NotifyAsync(method, args).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, char[] name, ref int size);

    public static string? ClientExePath(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return null;
        var h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h == IntPtr.Zero) return null;
        try { var buf = new char[1024]; var n = buf.Length; return QueryFullProcessImageNameW(h, 0, buf, ref n) ? new string(buf, 0, n) : null; }
        finally { CloseHandle(h); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        JsonRpc[] snapshot; lock (_gate) snapshot = _clients.ToArray();
        foreach (var c in snapshot) c.Dispose();
        try { _loop?.Wait(1000); } catch { }
    }
}

/// <summary>Decides which executables may use the pipe (spec 19.1).</summary>
public static class ClientPolicy
{
    /// <summary>Installed: only CloudVault executables inside the install folder. Dev mode: any CloudVault.*.exe.</summary>
    public static Func<string?, bool> For(string installDir, bool dev) => path =>
    {
        if (path is null) return false;
        var name = Path.GetFileName(path);
        if (!name.StartsWith("CloudVault.", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (dev) return true;
        var full = Path.GetFullPath(path); var root = Path.GetFullPath(installDir).TrimEnd('\\') + "\\";
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    };
}
