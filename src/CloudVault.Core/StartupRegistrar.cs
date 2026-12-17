using System.Diagnostics;
using CloudVault.Core.Domain.Startup;

namespace CloudVault.Core;

/// <summary>Registers or removes the per-user logon task (spec 21.1) with schtasks.exe. Needs no administrator rights.</summary>
public static class StartupRegistrar
{
    private static string User => $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static (int Code, string Output) Schtasks(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd(); p.WaitForExit();
        return (p.ExitCode, text.Trim());
    }

    public static bool IsRegistered() => Schtasks("/Query", "/TN", StartupTask.TaskName(Environment.UserName)).Code == 0;

    public static void Register(string coreExe)
    {
        var xml = Path.Combine(Path.GetTempPath(), "cloudvault-task-" + Guid.NewGuid().ToString("N") + ".xml");
        File.WriteAllText(xml, StartupTask.Xml(User, coreExe), System.Text.Encoding.Unicode);
        try
        {
            var (code, output) = Schtasks("/Create", "/TN", StartupTask.TaskName(Environment.UserName), "/XML", xml, "/F");
            if (code != 0) throw new InvalidOperationException("Could not register the startup task: " + output);
        }
        finally { try { File.Delete(xml); } catch (IOException) { } }
    }

    public static void Unregister()
    {
        if (!IsRegistered()) return;
        var (code, output) = Schtasks("/Delete", "/TN", StartupTask.TaskName(Environment.UserName), "/F");
        if (code != 0) throw new InvalidOperationException("Could not remove the startup task: " + output);
    }
}
