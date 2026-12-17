using System.Runtime.InteropServices;
using System.Windows;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Views;

public partial class FlyoutWindow : Window
{
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    private readonly AppState _s = App.Current.State;

    public FlyoutWindow()
    {
        InitializeComponent();
        AccountList.ItemsSource = _s.Accounts;
        _s.Updated += Refresh; Closed += (_, _) => _s.Updated -= Refresh;
        Refresh();
    }

    private void Refresh()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(Refresh); return; }
        StateIcon.Source = IconFactory.For(_s.State);
        var st = _s.Status;
        StateText.Text = !_s.Connected ? "Not running" : $"{st?.MountLetter}  ·  {_s.Tooltip.Replace("CloudVault — ", "")}";
        PauseButton.Content = st?.GlobalPaused == true ? "Resume sync" : "Pause sync";
        PauseButton.Visibility = _s.Connected ? Visibility.Visible : Visibility.Collapsed;
        NotRunning.Visibility = _s.Connected ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ShowNearTray()
    {
        Show(); UpdateLayout();
        GetCursorPos(out var p);
        var src = PresentationSource.FromVisual(this); var m = src?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        var pt = m.Transform(new Point(p.X, p.Y)); var wa = SystemParameters.WorkArea;
        // the 14 px margin around the card is the shadow; keep the card itself about 8 px from the screen edge and the taskbar
        Left = Math.Clamp(pt.X - Width / 2, wa.Left - 6, wa.Right - Width + 6);
        Top = wa.Bottom - ActualHeight + 6; if (Top < wa.Top) Top = wa.Top;
        Activate();
    }

    private void OnDeactivated(object? sender, EventArgs e) { if (IsVisible) Close(); }
    private async void OnPause(object sender, RoutedEventArgs e)
    {
        var paused = _s.Status?.GlobalPaused == true;
        try { await App.Current.Conn.CallAsync(a => paused ? a.ResumeAllAsync() : a.PauseAllAsync()); await _s.RefreshAsync(true); } catch { }
    }
    private async void OnStartCore(object sender, RoutedEventArgs e) => await App.Current.StartCoreAsync();
    private void OnOpenDrive(object sender, RoutedEventArgs e) { Close(); App.Current.OpenDrive(); }
    private void OnDashboard(object sender, RoutedEventArgs e) { Close(); App.Current.ShowDashboard(); }
    private void OnSettings(object sender, RoutedEventArgs e) { Close(); App.Current.ShowDashboard("Settings"); }
    private async void OnExit(object sender, RoutedEventArgs e) { Close(); await App.Current.ExitAsync(); }
}
