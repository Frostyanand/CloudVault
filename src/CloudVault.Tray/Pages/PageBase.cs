using System.Windows;
using System.Windows.Controls;
using CloudVault.Contracts;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Pages;

/// <summary>Base for dashboard pages: Core access, error reporting and a reload hook. Pages never block the UI thread (spec 20.2).</summary>
public abstract class PageBase : UserControl
{
    protected static App A => App.Current;
    protected static CoreConnection Conn => App.Current.Conn;
    protected static AppState State => App.Current.State;

    public abstract Task ReloadAsync();

    /// <summary>Whether the dashboard may reload this page on every status change. Pages with editable fields turn it off so typing is never overwritten.</summary>
    public virtual bool AutoRefresh => true;

    /// <summary>Runs a Core call; shows its message instead of crashing when it fails.</summary>
    protected static async Task<bool> Do(Func<ICoreApi, Task> call, string? failTitle = null, TimeSpan? timeout = null)
    {
        try { await Conn.CallAsync(call, timeout); return true; }
        catch (Exception e) { MessageBox.Show(e.Message, failTitle ?? "CloudVault", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
    }

    protected static async Task<T?> Get<T>(Func<ICoreApi, Task<T>> call)
    {
        try { return await Conn.QueryAsync(call); } catch { return default; }
    }

    protected static bool Confirm(string text, string title = "CloudVault") => MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
}
