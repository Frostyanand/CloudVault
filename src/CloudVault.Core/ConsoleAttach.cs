using System.Runtime.InteropServices;

namespace CloudVault.Core;

/// <summary>
/// Core is a windowless (GUI-subsystem) program so that the logon task, the installer and the tray can start it without a
/// console window appearing. When someone runs it from a terminal for a command such as <c>--rpc status</c>, this connects
/// its output to that terminal. If the output is already redirected (a pipe or file), nothing is changed.
/// </summary>
internal static class ConsoleAttach
{
    private const int StdOut = -11, StdErr = -12, AttachParent = -1;
    private static readonly IntPtr Invalid = new(-1);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern bool SetStdHandle(int which, IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    public static void ForCommandLine()
    {
        var needOut = Missing(StdOut); var needErr = Missing(StdErr);
        if (!needOut && !needErr) return;
        if (!AttachConsole(AttachParent)) return; // no parent console: stay silent
        if (needOut) Reopen(StdOut);
        if (needErr) Reopen(StdErr);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }

    private static bool Missing(int which) { var h = GetStdHandle(which); return h == IntPtr.Zero || h == Invalid; }

    private static void Reopen(int which)
    {
        const uint GenericWrite = 0x40000000, ShareReadWrite = 3, OpenExisting = 3;
        var h = CreateFile("CONOUT$", GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (h != Invalid) SetStdHandle(which, h);
    }
}
