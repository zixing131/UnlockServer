using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using UnlockServer.Models;
using UnlockServer.Services;
using UnlockServer.Views;

namespace UnlockServer.ViewModels
{
    public class MainViewModel : ViewModelBase
    {
        private readonly ConfigService _configService;
        private UnlockManager _unlockManager;
        private AppSettings _settings;
        private string _statusText = "就绪";
        private string _currentRssi = "--";
        private bool _isDeviceInRange;
        private bool _isConnected;
        private bool _isMonitoring;
        private bool _isTestingServer;
        private int _selectedTab;
        private string _localUnlockStatus = "尚未安装本机解锁组件";
        private readonly DispatcherTimer _autoSaveTimer;
        private volatile int _monitorVersion;
        private bool _suspendAutoSave;
        private bool _confirmedAutoStart;

        public ObservableCollection<BoundDevice> BoundDevices { get; } = new ObservableCollection<BoundDevice>();

        public string AppVersion { get; } = FormatAppVersion();

        public string WindowTitle => "蓝牙解锁 " + AppVersion;

        private static string FormatAppVersion()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? "" : "v" + version.ToString(3);
        }

        public AppSettings Settings
        {
            get => _settings;
            set => SetProperty(ref _settings, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public string CurrentRssi
        {
            get => _currentRssi;
            set => SetProperty(ref _currentRssi, value);
        }

        public bool IsDeviceInRange
        {
            get => _isDeviceInRange;
            set => SetProperty(ref _isDeviceInRange, value);
        }

        public bool IsConnected
        {
            get => _isConnected;
            set => SetProperty(ref _isConnected, value);
        }

        public bool IsMonitoring
        {
            get => _isMonitoring;
            set => SetProperty(ref _isMonitoring, value);
        }

        public bool IsTestingServer
        {
            get => _isTestingServer;
            set
            {
                if (SetProperty(ref _isTestingServer, value))
                {
                    (TestServerCommand as RelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        public int SelectedTab
        {
            get => _selectedTab;
            set
            {
                if (SetProperty(ref _selectedTab, value))
                {
                    OnPropertyChanged(nameof(IsTabDevices));
                    OnPropertyChanged(nameof(IsTabUnlock));
                    OnPropertyChanged(nameof(IsTabRules));
                }
            }
        }

        public bool IsTabDevices => SelectedTab == 0;
        public bool IsTabUnlock => SelectedTab == 1;
        public bool IsTabRules => SelectedTab == 2;

        public bool HasNoDevices => BoundDevices.Count == 0;

        public bool HasMultipleDevices => BoundDevices.Count > 1;

        public string InstallButtonText => LocalUnlock.IsProviderRegistered() ? "更新本机解锁" : "启用本机解锁";

        public string SetupHint
        {
            get
            {
                if (BoundDevices.Count == 0)
                    return "下一步：添加手机、手表或鼠标，靠近时解锁，离开时锁屏。";
                if (!LocalUnlock.CanUnlock())
                    return "下一步：到「解锁」页填写 Windows 登录密码（不是 PIN），再点启用。";
                if (LocalUnlock.IsProviderUpdateAvailable())
                {
                    var next = LocalUnlock.GetPackagedProviderVersion();
                    return string.IsNullOrEmpty(next)
                        ? "提示：检测到新版锁屏解锁组件，请到「解锁」页点「更新本机解锁」。"
                        : $"提示：检测到新版锁屏解锁组件（{next}），请到「解锁」页点「更新本机解锁」。";
                }
                if (!Settings.AutoLock && !Settings.AutoUnlock)
                    return "下一步：到「规则」页打开自动锁屏或自动解锁。";
                if (!Settings.AutoLock && Settings.AutoUnlock && Settings.ManualLock)
                    return "提示：已关闭自动锁屏但开启了「不干预手动锁定」，手动 Win+L 锁屏后不会自动解锁；请到「规则」页关闭「不干预手动锁定」。";
                return "";
            }
        }

        public bool HasSetupHint => !string.IsNullOrEmpty(SetupHint);

        public string LocalUnlockStatus
        {
            get => _localUnlockStatus;
            set => SetProperty(ref _localUnlockStatus, value);
        }

        public bool IsLocalUnlockReady => LocalUnlock.CanUnlock();

        public bool CanUninstallLocalUnlock => LocalUnlock.HasLocalUnlockArtifacts();

        public bool CanTestUnlock => LocalUnlock.IsProviderRegistered() ||
            WanClient.IsRemoteUnlockConfigured(Settings.ServerIp, Settings.ServerPort, Settings.Username, Settings.Password);

        public ICommand SearchDeviceCommand { get; }
        public ICommand LockScreenCommand { get; }
        public ICommand ToggleMonitoringCommand { get; }
        public ICommand ShowWindowCommand { get; }
        public ICommand ExitCommand { get; }
        public ICommand TestServerCommand { get; }
        public ICommand SelectTabCommand { get; }
        public ICommand RemoveDeviceCommand { get; }
        public ICommand ConfigureDeviceRpaCommand { get; }
        public ICommand InstallLocalUnlockCommand { get; }
        public ICommand UninstallLocalUnlockCommand { get; }
        public ICommand TestUnlockCommand { get; }
        public ICommand OpenPhoneLinkCommand { get; }

        public MainViewModel(AppSettings settings)
        {
            _configService = ConfigService.Instance;
            _settings = settings;
            _confirmedAutoStart = _settings.AutoStart;

            if (string.IsNullOrEmpty(_settings.Username))
                _settings.Username = Environment.UserName;

            foreach (var d in _settings.Devices ?? Enumerable.Empty<BoundDevice>())
            {
                AttachDevice(d);
                BoundDevices.Add(d);
            }

            BoundDevices.CollectionChanged += OnBoundDevicesChanged;

            _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _autoSaveTimer.Tick += (s, e) =>
            {
                _autoSaveTimer.Stop();
                if (!PersistSettings())
                    ToastService.Show("配置未完整保存，请检查写入权限后重试。");
            };
            Settings.PropertyChanged += SettingsOnPropertyChanged;

            SearchDeviceCommand = new RelayCommand(SearchDevice);
            LockScreenCommand = new RelayCommand(LockScreen);
            ToggleMonitoringCommand = new RelayCommand(ToggleMonitoring);
            ShowWindowCommand = new RelayCommand(ShowWindow);
            ExitCommand = new RelayCommand(ExitApplication);
            TestServerCommand = new RelayCommand(TestServer, _ => !IsTestingServer);
            SelectTabCommand = new RelayCommand(p =>
            {
                if (p != null && int.TryParse(p.ToString(), out var tab))
                    SelectedTab = tab;
            });
            RemoveDeviceCommand = new RelayCommand(RemoveDevice);
            ConfigureDeviceRpaCommand = new RelayCommand(ConfigureDeviceRpa);
            InstallLocalUnlockCommand = new RelayCommand(InstallLocalUnlock);
            UninstallLocalUnlockCommand = new RelayCommand(UninstallLocalUnlock);
            TestUnlockCommand = new RelayCommand(TestUnlock, _ => CanTestUnlock);
            OpenPhoneLinkCommand = new RelayCommand(OpenPhoneLink);

            RefreshLocalUnlockStatus();
            InitializeUnlockManager();
        }

        private void SettingsOnPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_suspendAutoSave) return;
            if (e.PropertyName == nameof(AppSettings.Devices)) return;
            if (e.PropertyName == nameof(AppSettings.ServerIp) || e.PropertyName == nameof(AppSettings.ServerPort) ||
                e.PropertyName == nameof(AppSettings.Username) || e.PropertyName == nameof(AppSettings.Password))
            {
                OnPropertyChanged(nameof(CanTestUnlock));
                CommandManager.InvalidateRequerySuggested();
            }
            if (e.PropertyName == nameof(AppSettings.AutoStart))
            {
                var enabled = Settings.AutoStart;
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() => ApplyAutoStart(enabled)));
                return;
            }
            if (e.PropertyName == nameof(AppSettings.AutoLock) && !Settings.AutoLock &&
                Settings.AutoUnlock && Settings.ManualLock)
            {
                _suspendAutoSave = true;
                try { Settings.ManualLock = false; }
                finally { _suspendAutoSave = false; }
                ToastService.Show("已关闭自动锁屏，同步关闭「不干预手动锁定」，手动锁屏后仍可自动解锁。");
            }
            if (e.PropertyName == nameof(AppSettings.AutoLock) ||
                e.PropertyName == nameof(AppSettings.AutoUnlock) ||
                e.PropertyName == nameof(AppSettings.ManualLock))
            {
                RefreshSetupHint();
            }
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
        }

        private void ApplyAutoStart(bool enabled)
        {
            if (Settings.AutoStart != enabled) return;
            var status = AutoStartHelper.GetStatus();
            if (status != AutoStartStatus.Unknown)
            {
                _confirmedAutoStart = status == AutoStartStatus.Current;
                if (enabled ? _confirmedAutoStart : status == AutoStartStatus.Missing) return;
            }
            if (enabled ? AutoStartHelper.AddStart() : AutoStartHelper.RemoveStart())
            {
                _confirmedAutoStart = enabled;
                return;
            }

            status = AutoStartHelper.GetStatus();
            if (status != AutoStartStatus.Unknown)
                _confirmedAutoStart = status == AutoStartStatus.Current;
            ShowAutoStartState();
            ToastService.Show("开机自启设置失败，请检查 Windows 任务计划程序权限。");
        }

        private void ShowAutoStartState()
        {
            _suspendAutoSave = true;
            try { Settings.AutoStart = _confirmedAutoStart; }
            finally { _suspendAutoSave = false; }
        }

        private bool PersistSettings(bool saveLocalCredential = true)
        {
            try
            {
                _suspendAutoSave = true;
                Settings.Devices = BoundDevices.ToList();
                if (!_configService.SaveSettings(Settings)) return false;

                WanClient.reloadConfig();
                bool credentialsSaved = true;
                if (saveLocalCredential && Settings.UseLocalUnlock && LocalUnlock.IsProviderRegistered() &&
                    !string.IsNullOrEmpty(Settings.Username) &&
                    !string.IsNullOrEmpty(Settings.Password))
                {
                    credentialsSaved = LocalUnlock.SaveCredential(Settings.Username, Settings.Password);
                }

                ApplySettingsToManager();
                RefreshLocalUnlockStatus();
                if (!credentialsSaved)
                    LocalUnlockStatus = "Windows 密码保存失败，请重试更新本机解锁。";
                RefreshSetupHint();
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"保存设置失败: {ex.Message}");
                return false;
            }
            finally
            {
                _suspendAutoSave = false;
            }
        }

        private void OpenPhoneLink(object parameter)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-phone:")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                ToastService.Show("无法打开 Windows「手机连接」，可在 Microsoft Store 中安装。");
            }
        }

        private async void TestServer(object parameter)
        {
            if (IsTestingServer) return;
            IsTestingServer = true;
            try
            {
                if (!_configService.SaveSettings(Settings))
                {
                    MessageDialog.ShowWarning("配置未完整保存，无法用新设置测试连接。");
                    return;
                }
                var result = await WanClient.TestServerAsync();
                if (result.Ok)
                    MessageDialog.ShowSuccess(result.Message);
                else
                    MessageDialog.ShowWarning(result.Message);
            }
            catch (Exception ex)
            {
                MessageDialog.ShowError("测试连接失败: " + ex.Message);
            }
            finally
            {
                IsTestingServer = false;
            }
        }

        private void InstallLocalUnlock(object parameter)
        {
            try
            {
                if (string.IsNullOrEmpty(Settings.Username) || string.IsNullOrEmpty(Settings.Password))
                {
                    MessageDialog.ShowWarning("请先填写 Windows 用户名和密码，再安装本机解锁。");
                    return;
                }

                var alreadyInstalled = LocalUnlock.IsProviderRegistered();
                var needsInstall = !alreadyInstalled || LocalUnlock.IsProviderUpdateAvailable();
                var enableLocalUnlock = !alreadyInstalled || !LocalUnlock.HasSavedCredential();
                if (needsInstall)
                {
                    var nextVer = LocalUnlock.GetPackagedProviderVersion();
                    var verText = string.IsNullOrEmpty(nextVer) ? "" : $"（{nextVer}）";
                    var confirmation = alreadyInstalled
                        ? $"发现新版锁屏组件{verText}，需要管理员权限更新，更新后下次锁屏即生效。是否继续？"
                        : "将安装本机解锁组件，锁屏后可由本机直接解锁。是否继续？";
                    if (!MessageDialog.ShowConfirm(confirmation))
                        return;

                    if (!LocalUnlock.RelaunchElevatedToInstall())
                    {
                        RefreshLocalUnlockStatus();
                        MessageDialog.ShowWarning("组件安装或更新未完成。请检查管理员授权和锁屏组件是否被占用。");
                        return;
                    }
                }

                if (!SaveLocalCredential())
                    return;

                if (enableLocalUnlock)
                    Settings.UseLocalUnlock = true;
                _autoSaveTimer.Stop();
                if (!PersistSettings(saveLocalCredential: false))
                {
                    RefreshLocalUnlockStatus();
                    MessageDialog.ShowWarning("本机解锁凭据已保存，但应用配置未完整保存。请检查写入权限后重试。");
                    return;
                }
                RefreshLocalUnlockStatus();
                if (needsInstall && alreadyInstalled)
                    MessageDialog.ShowSuccess("本机解锁组件和密码已更新，下次锁屏即生效（如仍为旧界面，重启 Windows 即可）。");
                else if (enableLocalUnlock)
                    MessageDialog.ShowSuccess("本机解锁已启用。之后靠近绑定设备即可自动解锁，无需远程服务。");
                else
                    MessageDialog.ShowSuccess("本机解锁凭据已更新。");
            }
            catch (Exception ex)
            {
                MessageDialog.ShowError("安装失败: " + ex.Message);
            }
        }

        private bool SaveLocalCredential()
        {
            if (LocalUnlock.SaveCredential(Settings.Username, Settings.Password))
                return true;

            RefreshLocalUnlockStatus();
            LocalUnlockStatus = "Windows 密码保存失败，请重试更新本机解锁。";
            MessageDialog.ShowError(LocalUnlockStatus);
            return false;
        }

        private void UninstallLocalUnlock(object parameter)
        {
            try
            {
                if (!CanUninstallLocalUnlock)
                {
                    MessageDialog.ShowWarning("尚未安装本机解锁组件。");
                    return;
                }

                if (!MessageDialog.ShowConfirm("将卸载锁屏解锁组件，并删除本机锁屏组件保存的凭据。锁屏后需用密码或 PIN 登录。是否继续？"))
                    return;

                if (!LocalUnlock.RelaunchElevatedToUninstall())
                {
                    RefreshLocalUnlockStatus();
                    MessageDialog.ShowWarning("卸载未完成。请检查管理员授权，或重启 Windows 后再试。");
                    return;
                }

                Settings.UseLocalUnlock = false;
                _autoSaveTimer.Stop();
                if (!PersistSettings(saveLocalCredential: false))
                {
                    RefreshLocalUnlockStatus();
                    MessageDialog.ShowWarning("组件已卸载，但应用配置未完整保存。请检查写入权限。");
                    return;
                }
                RefreshLocalUnlockStatus();
                MessageDialog.ShowSuccess("本机解锁已卸载。锁屏图标会在下次锁屏后消失。");
            }
            catch (Exception ex)
            {
                MessageDialog.ShowError("卸载失败: " + ex.Message);
            }
        }

        private void TestUnlock(object parameter)
        {
            try
            {
                if (!MessageDialog.ShowConfirm("将会锁屏，然后约 5 秒后自动解锁。若解锁失败，请用密码或 PIN 手动登录。是否继续？"))
                    return;

                if (!string.IsNullOrEmpty(Settings.Username) && !string.IsNullOrEmpty(Settings.Password))
                {
                    if (LocalUnlock.IsProviderRegistered() && !SaveLocalCredential())
                        return;
                    if (!PersistSettings(saveLocalCredential: false))
                    {
                        MessageDialog.ShowWarning("配置未完整保存，已停止解锁测试。");
                        return;
                    }
                }

                if (_unlockManager == null)
                    InitializeUnlockManager();

                _unlockManager.UnlockTestFinished = OnUnlockTestFinished;
                if (!_unlockManager.BeginUnlockTest(5, out var error))
                {
                    MessageDialog.ShowWarning(error);
                    return;
                }

                StatusText = "解锁测试中";
            }
            catch (Exception ex)
            {
                MessageDialog.ShowError("无法开始解锁测试: " + ex.Message);
            }
        }

        private void OnUnlockTestFinished(bool ok)
        {
            if (IsMonitoring)
                StatusText = "监控中";
            else
                StatusText = WanClient.QueryCurrentSessionLocked() == true ? "已锁定" : "就绪";
            if (!ok)
                ToastService.Show("解锁测试未通过，请检查 Windows 锁屏和解锁组件状态。");
        }

        private void SearchDevice(object parameter)
        {
            OnRequestSearchDevice?.Invoke(this, 0);
        }

        private void OnBoundDevicesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (BoundDevice d in e.NewItems)
                    AttachDevice(d);
            }
            if (e.OldItems != null)
            {
                foreach (BoundDevice d in e.OldItems)
                    DetachDevice(d);
            }
            OnPropertyChanged(nameof(HasNoDevices));
            RefreshSetupHint();
        }

        private void AttachDevice(BoundDevice device)
        {
            if (device == null) return;
            if (!device.Enabled)
            {
                device.IsInRange = false;
                device.Rssi = -100;
                device.StatusText = "已停用";
            }
            device.PropertyChanged -= BoundDeviceOnPropertyChanged;
            device.PropertyChanged += BoundDeviceOnPropertyChanged;
        }

        private void DetachDevice(BoundDevice device)
        {
            if (device == null) return;
            device.PropertyChanged -= BoundDeviceOnPropertyChanged;
        }

        private void BoundDeviceOnPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(BoundDevice.Enabled)) return;
            if (sender is BoundDevice device)
            {
                if (!device.Enabled)
                {
                    device.IsInRange = false;
                    device.Rssi = -100;
                    device.StatusText = "已停用";
                }
                else
                {
                    device.StatusText = IsMonitoring ? "正在寻找" : "等待中";
                }
            }
            SaveBoundDevices(false);
        }

        private void RemoveDevice(object parameter)
        {
            var device = parameter as BoundDevice;
            if (device == null) return;
            BoundDevices.Remove(device);
            SaveBoundDevices(false);
        }

        private void ConfigureDeviceRpa(object parameter)
        {
            var device = parameter as BoundDevice;
            if (device == null) return;
            OnRequestConfigureDeviceRpa?.Invoke(this, device);
        }

        public void UpdateDeviceRpa(BoundDevice device, string irkHex, string encKeyHex, bool requireLidOpen)
        {
            if (device == null) return;
            device.IrkHex = irkHex;
            device.EncKeyHex = encKeyHex;
            device.RequireLidOpen = requireLidOpen;
            if (SaveBoundDevices(false))
                ToastService.Show(device.HasIrk ? "已保存随机 MAC (IRK) 与 AirPods 设置。" : "已清除随机 MAC 密钥设置。");
        }

        private bool SaveBoundDevices(bool refreshBluetooth)
        {
            Settings.Devices = BoundDevices.ToList();
            var saved = _configService.SaveSettings(Settings);
            SyncBoundDevicesToManager(refreshBluetooth);
            if (!saved)
                ToastService.Show("设备设置未完整保存，请检查写入权限后重试。");
            return saved;
        }

        public void AddBoundDevice(string address, int bluetoothType)
        {
            var mac = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(mac)) return;

            var name = address ?? "";
            var start = name.LastIndexOf('[');
            if (start > 0) name = name.Substring(0, start);

            var existing = BoundDevices.FirstOrDefault(d =>
                mac.Equals(d.NormalizedAddress, StringComparison.OrdinalIgnoreCase));
            BoundDevice target;
            if (existing != null)
            {
                existing.Name = name;
                existing.BluetoothType = bluetoothType;
                existing.Enabled = true;
                target = existing;
            }
            else
            {
                target = new BoundDevice
                {
                    Name = name,
                    Address = mac,
                    BluetoothType = bluetoothType,
                    Enabled = true
                };
                BoundDevices.Add(target);
            }

            bool autoImportedKeys = false;
            if (!target.HasIrk)
            {
                var imported = AirPodsKeyImporter.TryImport(mac);
                if (imported != null && !string.IsNullOrEmpty(imported.IrkHex))
                {
                    target.IrkHex = imported.IrkHex;
                    target.EncKeyHex = imported.EncKeyHex ?? "";
                    if (!string.IsNullOrEmpty(imported.EncKeyHex) ||
                        target.DisplayName.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        target.RequireLidOpen = true;
                    }
                    autoImportedKeys = true;
                }
            }

            var saved = SaveBoundDevices(true);
            if (!IsMonitoring)
                StartMonitoring();
            RefreshSetupHint();
            if (!saved) return;

            if (!LocalUnlock.CanUnlock())
                ToastService.Show("已添加设备。请到「解锁」页填写 Windows 密码并启用本机解锁。");
            else if (!Settings.AutoLock && !Settings.AutoUnlock)
                ToastService.Show("已添加设备。可到「规则」页打开自动锁屏/解锁。");
            else if (autoImportedKeys)
                ToastService.Show("已添加设备，并自动导入随机 MAC 密钥与开盒检测。");
            else
                ToastService.Show("已添加设备，正在监控。");
        }

        private void LockScreen(object parameter)
        {
            try
            {
                if (_unlockManager?.sessionSwitchClass != null)
                {
                    _unlockManager.sessionSwitchClass.dolocking = true;
                    _unlockManager.sessionSwitchClass.isLockBySoft = true;
                }
                if (!WanClient.LockPc())
                {
                    if (_unlockManager?.sessionSwitchClass != null)
                        _unlockManager.sessionSwitchClass.dolocking = false;
                    MessageDialog.ShowWarning("Windows 未接受锁屏请求，请重试。");
                    return;
                }
                _unlockManager?.MarkSoftwareLock();
                StatusText = "已锁定";
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"锁屏失败: {ex.Message}");
            }
        }

        private void ToggleMonitoring(object parameter)
        {
            if (IsMonitoring)
            {
                StopMonitoring();
                return;
            }

            if (BoundDevices.Count == 0)
            {
                SelectedTab = 0;
                MessageDialog.ShowWarning("请先添加一台蓝牙设备，再开始监控。");
                return;
            }

            StartMonitoring();
        }

        private void ShowWindow(object parameter) => OnRequestShowWindow?.Invoke(this, EventArgs.Empty);

        private void ExitApplication(object parameter)
        {
            if (MessageDialog.ShowConfirm("是否退出程序？"))
                OnRequestExit?.Invoke(this, EventArgs.Empty);
        }

        public void Initialize()
        {
            if (AutoStartHelper.GetStatus() == AutoStartStatus.Outdated)
            {
                _confirmedAutoStart = AutoStartHelper.AddStart();
                ShowAutoStartState();
                if (!_confirmedAutoStart)
                    ToastService.Show("开机自启仍指向旧位置。请以管理员身份重新开启开机自启。");
            }

            if (BoundDevices.Count > 0)
                StartMonitoring();
            else
            {
                StatusText = "待设置";
                CurrentRssi = "请先添加设备";
                IsDeviceInRange = false;
            }
            RefreshLocalUnlockStatus();
            CheckProviderUpdateOnStartup();
        }

        private void CheckProviderUpdateOnStartup()
        {
            if (LocalUnlock.AutoUpdatedOnStartup)
            {
                var ver = LocalUnlock.GetInstalledProviderVersion();
                ToastService.Show(string.IsNullOrEmpty(ver)
                    ? "已自动更新本机解锁组件，下次锁屏即生效。"
                    : $"已自动更新本机解锁组件至 {ver}，下次锁屏即生效。");
                return;
            }

            if (App.IsHideRun || !LocalUnlock.IsProviderRegistered() || !LocalUnlock.IsProviderUpdateAvailable())
                return;

            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (!LocalUnlock.IsProviderUpdateAvailable()) return;
                var current = LocalUnlock.GetInstalledProviderVersion();
                var next = LocalUnlock.GetPackagedProviderVersion();
                var range = !string.IsNullOrEmpty(next)
                    ? (string.IsNullOrEmpty(current) ? $"（{next}）" : $"（{current} -> {next}）")
                    : "";
                if (!MessageDialog.ShowConfirm($"检测到新版锁屏解锁组件{range}，需要管理员权限自动覆盖更新，更新后下次锁屏即生效。是否立即更新？"))
                    return;

                if (LocalUnlock.RelaunchElevatedToInstall())
                {
                    RefreshLocalUnlockStatus();
                    ToastService.Show("本机解锁组件已更新，下次锁屏即生效。");
                }
                else
                {
                    RefreshLocalUnlockStatus();
                    ToastService.Show("锁屏组件未更新，可稍后到「解锁」页手动点击更新。");
                }
            }), DispatcherPriority.ApplicationIdle);
        }

        public Task CleanupAsync()
        {
            _autoSaveTimer.Stop();
            _monitorVersion++;
            IsMonitoring = false;
            IsConnected = false;
            StatusText = "正在退出";
            return _unlockManager?.StopAndDrainAsync() ?? Task.CompletedTask;
        }

        private void InitializeUnlockManager()
        {
            try
            {
                _unlockManager = new UnlockManager
                {
                    rssiyuzhi = Settings.RssiThreshold,
                    hysteresisDb = Settings.HysteresisDb,
                    presenceTimeout = Settings.PresenceTimeout,
                    isautolock = Settings.AutoLock,
                    isautounlock = Settings.AutoUnlock,
                    manuallock = Settings.ManualLock,
                    manualunlock = Settings.ManualUnlock,
                    lockWhenSeen = Settings.LockWhenSeen,
                    lockDelay = Settings.LockDelay,
                    unlockDelay = Settings.UnlockDelay,
                    actionWarnSeconds = Settings.ActionWarnSeconds,
                    lockOnlyWhenIdle = Settings.LockOnlyWhenIdle,
                    idleLockSeconds = Settings.IdleLockSeconds,
                    requireAllDevices = Settings.RequireAllDevices,
                    useLocalUnlock = Settings.UseLocalUnlock,
                    enableClassicProbe = Settings.EnableClassicProbe,
                    usePhoneLinkBle = Settings.UsePhoneLinkBle
                };
                _unlockManager.SetBoundDevices(BoundDevices);
                _unlockManager.UpdategRssi = UpdateRssiDisplay;
                _unlockManager.UpdateDevicePresence = UpdateDevicePresence;
                _unlockManager.UnlockTestFinished = OnUnlockTestFinished;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"初始化解锁管理器失败: {ex.Message}");
            }
        }

        private void StartMonitoring()
        {
            _monitorVersion++;
            try
            {
                if (_unlockManager == null)
                    InitializeUnlockManager();
                SyncBoundDevicesToManager(false);
                _unlockManager?.Start();
                IsMonitoring = true;
                StatusText = "监控中";
                IsConnected = true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"启动监控失败: {ex.Message}");
                MessageDialog.ShowError("启动蓝牙监控失败，可能没有蓝牙硬件或者不兼容！");
            }
        }

        private void StopMonitoring()
        {
            _monitorVersion++;
            try
            {
                _unlockManager?.Stop();
                IsMonitoring = false;
                StatusText = "已停止";
                IsConnected = false;
                CurrentRssi = "--";
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"停止监控失败: {ex.Message}");
            }
        }

        private void SyncBoundDevicesToManager(bool restartIfNeeded)
        {
            if (_unlockManager == null) return;
            // SetBoundDevices 内部已热切换 BluetoothType (SyncWatchers)、密钥、探测目标与连接监听，
            // 不再整套 Stop/Start 重启监控，避免把其他未改动设备的在场状态清回「正在寻找」。
            _unlockManager.SetBoundDevices(BoundDevices);
        }

        private void UpdateRssiDisplay(string displayText, bool inRange)
        {
            var version = _monitorVersion;
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (!IsMonitoring || version != _monitorVersion) return;
                CurrentRssi = displayText;
                IsDeviceInRange = inRange;
            }));
        }

        private void UpdateDevicePresence(string address, short rssi, bool inRange, string status)
        {
            var version = _monitorVersion;
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (!IsMonitoring || version != _monitorVersion) return;
                var device = BoundDevices.FirstOrDefault(d =>
                    address.Equals(d.NormalizedAddress, StringComparison.OrdinalIgnoreCase));
                if (device == null || !device.Enabled) return;
                device.Rssi = rssi;
                device.IsInRange = inRange;
                device.StatusText = status;
            }));
        }

        private void ApplySettingsToManager()
        {
            if (_unlockManager == null) return;
            _unlockManager.ApplyRuntimeSettings(
                Settings.RssiThreshold,
                Settings.HysteresisDb,
                Settings.PresenceTimeout,
                Settings.LockDelay,
                Settings.UnlockDelay,
                Settings.ActionWarnSeconds,
                Settings.AutoLock,
                Settings.AutoUnlock,
                Settings.ManualLock,
                Settings.ManualUnlock,
                Settings.RequireAllDevices,
                Settings.UseLocalUnlock,
                Settings.LockOnlyWhenIdle,
                Settings.IdleLockSeconds,
                Settings.LockWhenSeen,
                Settings.EnableClassicProbe,
                Settings.UsePhoneLinkBle);
            SyncBoundDevicesToManager(false);
        }

        private void RefreshLocalUnlockStatus()
        {
            LocalUnlockStatus = LocalUnlock.StatusText();
            OnPropertyChanged(nameof(IsLocalUnlockReady));
            OnPropertyChanged(nameof(CanUninstallLocalUnlock));
            OnPropertyChanged(nameof(CanTestUnlock));
            OnPropertyChanged(nameof(InstallButtonText));
            (TestUnlockCommand as RelayCommand)?.RaiseCanExecuteChanged();
            RefreshSetupHint();
        }

        private void RefreshSetupHint()
        {
            OnPropertyChanged(nameof(SetupHint));
            OnPropertyChanged(nameof(HasSetupHint));
            OnPropertyChanged(nameof(HasMultipleDevices));
        }

        public event EventHandler<int> OnRequestSearchDevice;
        public event EventHandler<BoundDevice> OnRequestConfigureDeviceRpa;
        public event EventHandler OnRequestShowWindow;
        public event EventHandler OnRequestExit;
    }
}
