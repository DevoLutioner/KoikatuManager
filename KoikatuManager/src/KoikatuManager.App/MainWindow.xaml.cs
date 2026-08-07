using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using KoikatuManager.App.Services;
using KoikatuManager.App.ViewModels;
using KoikatuManager.Core;

namespace KoikatuManager.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly TrayService _tray;
    private bool _allowClose;

    public MainWindow(MainViewModel viewModel, ManagerSettings settings)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        ApplyWindowSettings(settings);

        _tray = new TrayService(
            ShowFromTray,
            () => _viewModel.Dashboard.OpenReportCommand.Execute(null),
            ExitApplication);
        _viewModel.Dashboard.RequestRestoreFromTray += (_, _) => ShowFromTray();
        _viewModel.Dashboard.RequestNotification += (_, message) => _tray.Notify(message);
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                MinimizeToTray();
            }
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            MinimizeToTray();
            _tray.Notify(_viewModel.Dashboard.IsGameRunning
                ? "游戏仍在运行，启动器继续在后台等待并负责恢复注册表。"
                : "管理器已最小化到托盘。");
            return;
        }

        _tray.Dispose();
        base.OnClosing(e);
    }

    private void ApplyWindowSettings(ManagerSettings settings)
    {
        Width = Math.Max(1080, settings.WindowWidth);
        Height = Math.Max(700, settings.WindowHeight);
        if (double.IsFinite(settings.WindowLeft) &&
            double.IsFinite(settings.WindowTop))
        {
            Left = settings.WindowLeft;
            Top = settings.WindowTop;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
    }

    private void MinimizeToTray()
    {
        Hide();
        WindowState = WindowState.Minimized;
    }

    private void ShowFromTray()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!IsVisible)
            {
                Show();
            }
            ShowInTaskbar = true;
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        });
    }

    public void ShowFromExternalActivation() => ShowFromTray();

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }
}
