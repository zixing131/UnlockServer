using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using UnlockServer.Models;
using UnlockServer.ViewModels;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace UnlockServer.Views
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private NotifyIcon _notifyIcon;
        private TrayMenuWindow _trayMenu;
        private bool _isExiting;
        private bool _readyToClose;
        private bool _trayTipShown;

        public MainWindow(AppSettings settings)
        {
            InitializeComponent();

            WanClient.reloadConfig();

            _viewModel = new MainViewModel(settings);
            DataContext = _viewModel;

            // 订阅 ViewModel 事件
            _viewModel.OnRequestSearchDevice += ViewModel_OnRequestSearchDevice;
            _viewModel.OnRequestConfigureDeviceRpa += ViewModel_OnRequestConfigureDeviceRpa;
            _viewModel.OnRequestShowWindow += ViewModel_OnRequestShowWindow;
            _viewModel.OnRequestExit += ViewModel_OnRequestExit;

            // 初始化系统托盘
            InitializeNotifyIcon();

            // 加载密码到 PasswordBox
            PasswordBox.Password = _viewModel.Settings.Password;

            Loaded += MainWindow_Loaded;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _viewModel.Initialize();

            // 如果是隐藏启动，直接最小化到托盘
            if (App.IsHideRun)
            {
                Hide();
            }
        }

        private void InitializeNotifyIcon()
        {
            _notifyIcon = new NotifyIcon
            {
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(
                    System.Reflection.Assembly.GetExecutingAssembly().Location),
                Text = "蓝牙解锁 " + _viewModel.AppVersion,
                Visible = true
            };

            _notifyIcon.DoubleClick += (s, e) => ShowMainWindow();
            _notifyIcon.MouseUp += NotifyIcon_MouseUp;
        }

        private void NotifyIcon_MouseUp(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            Dispatcher.BeginInvoke(new Action(ShowTrayMenu));
        }

        private void ShowTrayMenu()
        {
            if (_isExiting) return;
            CloseTrayMenu();
            _trayMenu = new TrayMenuWindow(
                _viewModel.IsMonitoring,
                _viewModel.Settings.AutoStart,
                onOpen: ShowMainWindow,
                onToggleMonitoring: () => _viewModel.ToggleMonitoringCommand.Execute(null),
                onToggleAutoStart: () => _viewModel.Settings.AutoStart = !_viewModel.Settings.AutoStart,
                onLock: () => _viewModel.LockScreenCommand.Execute(null),
                onExit: () =>
                {
                    if (MessageDialog.ShowConfirm("是否退出程序？"))
                        ExitApplication();
                });
            _trayMenu.Closed += (s, e) =>
            {
                if (ReferenceEquals(_trayMenu, s))
                    _trayMenu = null;
            };
            _trayMenu.ShowAtCursor();
        }

        private void CloseTrayMenu()
        {
            var menu = _trayMenu;
            _trayMenu = null;
            if (menu == null) return;
            try { menu.Close(); } catch { }
        }

        private void HideToTray()
        {
            Hide();
            if (_trayTipShown) return;
            _trayTipShown = true;
            ToastService.Show("已放到托盘，双击图标可打开");
        }

        private void ShowMainWindow()
        {
            if (_isExiting) return;
            CloseTrayMenu();
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_readyToClose) return;
            e.Cancel = true;
            if (!_isExiting) HideToTray();
        }

        private async void ExitApplication()
        {
            if (_isExiting) return;
            _isExiting = true;
            CloseTrayMenu();
            IsEnabled = false;
            _notifyIcon.Visible = false;
            try
            {
                await _viewModel.CleanupAsync();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"退出前清理解锁请求失败: {ex.Message}");
                _isExiting = false;
                IsEnabled = true;
                _notifyIcon.Visible = true;
                MessageDialog.ShowError("未能完成解锁请求清理，请重试退出。");
                return;
            }
            _readyToClose = true;
            _notifyIcon.Dispose();
            Application.Current.Shutdown();
        }

        #region 无边框窗口控制

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                // 双击标题栏不做任何事（无边框窗口不支持最大化）
            }
            else
            {
                DragMove();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            HideToTray();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        #endregion

        #region ViewModel 事件处理

        private void ViewModel_OnRequestSearchDevice(object sender, int bluetoothType)
        {
            var deviceListWindow = new DeviceListWindow(bluetoothType, _viewModel.Settings.DeviceAddress,
                _viewModel.Settings.PresenceTimeout)
            {
                Owner = this
            };

            if (deviceListWindow.ShowDialog() == true)
            {
                _viewModel.AddBoundDevice(deviceListWindow.SelectedAddress, deviceListWindow.SelectedBluetoothType);
            }
        }

        private void ViewModel_OnRequestConfigureDeviceRpa(object sender, BoundDevice device)
        {
            var dialog = new DeviceRpaDialog(device) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                _viewModel.UpdateDeviceRpa(device, dialog.ResultIrkHex, dialog.ResultEncKeyHex, dialog.ResultRequireLidOpen);
            }
        }

        private void ViewModel_OnRequestShowWindow(object sender, EventArgs e)
        {
            ShowMainWindow();
        }

        private void ViewModel_OnRequestExit(object sender, EventArgs e)
        {
            ExitApplication();
        }

        #endregion

        #region UI 事件处理

        private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_viewModel?.Settings != null)
            {
                _viewModel.Settings.Password = PasswordBox.Password;
            }
        }

        private void Hyperlink_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://www.52pojie.cn/thread-1678522-1-1.html")
                {
                    UseShellExecute = true
                });
            }
            catch { }
        }

        #endregion
    }
}
