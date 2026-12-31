using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using UnlockServer.Models;
using UnlockServer;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Foundation.Metadata;
using Windows.Storage.Streams;
using InTheHand.Net.Sockets;

namespace UnlockServer.Services
{
    /// <summary>
    /// 设备发现：DeviceWatcher + BLE 广播扫描 + 已配对枚举。
    /// 蓝牙类型 0=全部, 1=经典, 2=BLE。
    /// </summary>
    public class BluetoothService : IBluetoothService, IDisposable
    {
        private static readonly string[] RequestedProperties =
        {
            "System.Devices.Aep.DeviceAddress",
            "System.Devices.Aep.IsConnected",
            "System.Devices.Aep.IsPaired",
            SignalStrengthProperty,
            "System.ItemNameDisplay"
        };

        private const string SignalStrengthProperty = "System.Devices.Aep.SignalStrength";
        private const string LastSeenProperty = "System.Devices.Aep.Bluetooth.LastSeenTime";
        private const string DeviceAddressProperty = "System.Devices.Aep.DeviceAddress";
        private const string IsPairedProperty = "System.Devices.Aep.IsPaired";
        private const string IsConnectedProperty = "System.Devices.Aep.IsConnected";
        private const string BluetoothClassicId = "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\")";
        private const string BluetoothLEId = "(System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\")";

        private const int DeviceTimeoutSeconds = 45;

        private static readonly BluetoothService _shared = new BluetoothService();
        public static BluetoothService Shared => _shared;

        private DeviceWatcher _classicWatcher;
        private DeviceWatcher _leWatcher;
        private BluetoothLEAdvertisementWatcher _advWatcher;
        private readonly ConcurrentDictionary<string, BluetoothDeviceModel> _devices;
        // Replace the whole set when bindings change so scans never see a half-updated list.
        private volatile HashSet<string> _pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private volatile HashSet<string> _pinnedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private volatile HashSet<string> _classicProbeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private volatile bool _enableClassicProbe = true;
        private volatile bool _usePhoneLinkBle;
        private readonly ConcurrentDictionary<string, BluetoothLEDevice> _heldLe =
            new ConcurrentDictionary<string, BluetoothLEDevice>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, BluetoothDevice> _heldClassic =
            new ConcurrentDictionary<string, BluetoothDevice>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _leConnections =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _classicConnections =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> _hciAclState =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> _hciLeState =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _classicProbeSeen =
            new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _classicProbeMisses =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _lastClassicProbeAttempt =
            new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _classicProbeAclUntil =
            new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private int _classicProbeLoopRunning;
        private int _classicProbePending;
        private readonly BluetoothRpaResolver _rpaResolver = new BluetoothRpaResolver();
        private BluetoothLinkMonitor _linkMonitor;
        private bool _powerSubscribed;
        private readonly object _scanLock = new object();
        private readonly System.Timers.Timer _cleanupTimer;
        private readonly System.Timers.Timer _keepAliveTimer;
        private int _bluetoothType = 2;
        private bool _isDisposed;
        private int _scanUsers;
        private int _discoveryUsers;
        private volatile int _scanGeneration;
        private int EffectiveBluetoothType => _discoveryUsers > 0 ? 0 : _bluetoothType;
        private long _lastAdvertisement = NoTimestamp;
        private long _lastWatcherActivity = NoTimestamp;
        private long _lastLinkActivity = NoTimestamp;
        private long _startedAt = NoTimestamp;
        private long _lastAdvRestart = NoTimestamp;
        private long _lastWatcherRestart = NoTimestamp;
        private long _lastPinnedAttach = NoTimestamp;
        private long _holdUntil = NoTimestamp;
        private long _stallSince = NoTimestamp;
        private int? _pinnedAttachGeneration;
        private bool _attachPinnedAgain;
        private const long NoTimestamp = long.MinValue;
        private const int StallHoldSeconds = 12;
        private const int RecoveryIntervalSeconds = 30;
        private const int ScanSilenceThresholdSeconds = 20;
        private const int ClassicProbeIntervalSeconds = 8;
        private const int ClassicProbeRetrySeconds = 3;
        private const int ClassicProbeTimeoutMs = 6500;
        private const int ClassicProbeGraceSeconds = 28;
        private const int ClassicProbeMissThreshold = 2;

        public bool IsScanning { get; private set; }

        /// <summary>0=全部 1=经典 2=BLE</summary>
        public int BluetoothType
        {
            get => _bluetoothType;
            set
            {
                lock (_scanLock)
                {
                    var oldType = EffectiveBluetoothType;
                    _bluetoothType = value;
                    if (IsScanning && oldType != EffectiveBluetoothType)
                        SyncWatchers();
                }
            }
        }

        public event EventHandler<BluetoothDeviceModel> DeviceDiscovered;
        public event EventHandler<BluetoothDeviceModel> DeviceUpdated;
        public event EventHandler<string> DeviceLost;

        public BluetoothService()
        {
            _devices = new ConcurrentDictionary<string, BluetoothDeviceModel>(StringComparer.OrdinalIgnoreCase);
            _cleanupTimer = new System.Timers.Timer(5000);
            _cleanupTimer.Elapsed += CleanupTimer_Elapsed;
            _keepAliveTimer = new System.Timers.Timer(3000);
            _keepAliveTimer.Elapsed += KeepAliveTimer_Elapsed;
        }

        public bool IsAdvertisementAlive
        {
            get
            {
                if (HasConnectedPinned()) return true;
                if (EffectiveBluetoothType == 1 &&
                    ((_linkMonitor != null && _linkMonitor.HasActiveRadio) || !WatcherStopped(_classicWatcher)))
                    return true;
                if (ElapsedSeconds(_lastLinkActivity) <= ScanSilenceThresholdSeconds)
                    return true;
                // Device enumeration metadata is not proof that BLE advertisements are arriving.
                var newest = EffectiveBluetoothType == 1 ? _lastWatcherActivity : _lastAdvertisement;
                if (newest == NoTimestamp)
                    newest = _startedAt;
                return ElapsedSeconds(newest) <= ScanSilenceThresholdSeconds;
            }
        }

        public bool IsRefreshing => Stopwatch.GetTimestamp() < _holdUntil;

        public int ScanSilenceSeconds
        {
            get
            {
                var from = _lastAdvertisement != NoTimestamp ? _lastAdvertisement : _startedAt;
                return (int)Math.Min(int.MaxValue, ElapsedSeconds(from));
            }
        }

        /// <summary>绑定设备不会被超时清理</summary>
        public void PinAddress(string address)
        {
            var n = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(n)) return;
            lock (_scanLock)
                PinAddresses(_pinned.Append(n));
        }

        public void PinAddresses(IEnumerable<string> addresses)
        {
            lock (_scanLock)
            {
                _pinned = new HashSet<string>(
                    (addresses ?? Enumerable.Empty<string>()).Select(BluetoothDiscover.NormalizeAddress)
                        .Where(n => !string.IsNullOrEmpty(n)),
                    StringComparer.OrdinalIgnoreCase);
                ReleaseUnpinnedHolds();
                SyncKernelClassicConnections();
                AttachPinnedDevices();
            }
        }

        public void ConfigureDeviceKeys(IEnumerable<BoundDevice> devices)
        {
            var bindings = new List<Tuple<string, string, string>>();
            var probeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (devices != null)
            {
                foreach (var d in devices)
                {
                    if (d == null || !d.Enabled) continue;
                    var normalized = BluetoothDiscover.NormalizeAddress(d.Address);
                    if (string.IsNullOrEmpty(normalized)) continue;
                    if (!string.IsNullOrWhiteSpace(d.Name))
                        names.Add(d.Name.Trim());
                    if (d.BluetoothType == 1 && !(d.RequireLidOpen && d.HasIrk))
                        probeTargets.Add(normalized);
                    if (!string.IsNullOrWhiteSpace(d.IrkHex))
                        bindings.Add(Tuple.Create(normalized, d.IrkHex, d.EncKeyHex));
                }
            }
            lock (_scanLock)
            {
                _pinnedNames = names;
                _classicProbeTargets = probeTargets;
                foreach (var key in _classicProbeSeen.Keys.ToArray())
                {
                    if (!probeTargets.Contains(key))
                        _classicProbeSeen.TryRemove(key, out _);
                }
                foreach (var key in _classicProbeMisses.Keys.ToArray())
                {
                    if (!probeTargets.Contains(key))
                        _classicProbeMisses.TryRemove(key, out _);
                }
                foreach (var key in _lastClassicProbeAttempt.Keys.ToArray())
                {
                    if (!probeTargets.Contains(key))
                        _lastClassicProbeAttempt.TryRemove(key, out _);
                }
                if (IsScanning && _enableClassicProbe && probeTargets.Count > 0)
                    TriggerClassicSdpProbes();
            }
            _rpaResolver.Configure(bindings);
        }

        public void ConfigurePresenceOptions(bool enableClassicProbe, bool usePhoneLinkBle)
        {
            bool needsAttach = false;
            lock (_scanLock)
            {
                var phoneLinkChanged = _usePhoneLinkBle != usePhoneLinkBle;
                _enableClassicProbe = enableClassicProbe;
                _usePhoneLinkBle = usePhoneLinkBle;
                if (!enableClassicProbe)
                {
                    _classicProbeSeen.Clear();
                    _classicProbeMisses.Clear();
                }
                if (phoneLinkChanged && IsScanning)
                {
                    ReleaseUnpinnedHolds();
                    if (usePhoneLinkBle)
                        needsAttach = true;
                }
            }
            if (needsAttach)
            {
                lock (_scanLock)
                    AttachPinnedDevices();
            }
        }

        public bool IsClassicProbeReachable(string address, int timeoutSeconds)
        {
            if (!IsScanning || !_enableClassicProbe) return false;
            var n = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(n)) return false;
            if (!_classicProbeSeen.TryGetValue(n, out var seenAt)) return false;
            var ttl = Math.Max(timeoutSeconds, ClassicProbeGraceSeconds);
            return ElapsedSeconds(seenAt) <= ttl;
        }

        public bool IsTransientProbeConnection(string address)
        {
            var n = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(n)) return false;
            return _classicProbeAclUntil.TryGetValue(n, out var until) && Stopwatch.GetTimestamp() <= until;
        }

        public bool IsScanWarmingUp => !IsScanning || ElapsedSeconds(_startedAt) < 10;

        public bool IsPhoneLinkConnected(string deviceName)
        {
            if (!IsScanning || !_usePhoneLinkBle || string.IsNullOrWhiteSpace(deviceName))
                return false;
            var target = deviceName.Trim();
            foreach (var d in _devices.Values)
            {
                if (d == null || d.Type != "BLE" || !d.IsPaired) continue;
                if (string.IsNullOrWhiteSpace(d.Name)) continue;
                if (string.Equals(d.Name.Trim(), target, StringComparison.OrdinalIgnoreCase) &&
                    IsConnected(d.Address))
                {
                    return true;
                }
            }
            return false;
        }

        public bool IsAddressConnected(string address)
        {
            var n = BluetoothDiscover.NormalizeAddress(address);
            return !string.IsNullOrEmpty(n) && IsConnected(n);
        }

        private bool IsConnected(string n)
        {
            if (!IsScanning) return false;
            if (_hciAclState.TryGetValue(n, out var aclConnected))
            {
                if (aclConnected) return true;
            }
            else if (_heldClassic.TryGetValue(n, out var classic))
            {
                try
                {
                    if (classic.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        return true;
                }
                catch { }
            }
            else if (_classicConnections.ContainsKey(n)) return true;

            if (_hciLeState.TryGetValue(n, out var leHciConnected))
            {
                if (leHciConnected) return true;
            }
            else if (_heldLe.TryGetValue(n, out var le))
            {
                try
                {
                    if (le.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        return true;
                }
                catch { }
            }
            else if (_leConnections.ContainsKey(n)) return true;
            return false;
        }

        // A bounded presence grace, not the watchdog's retry condition. Silence
        // may mean the last device really left; recovery continues after grace ends.
        public bool LooksLikeScanStall()
        {
            lock (_scanLock)
            {
                if (HasConnectedPinned())
                {
                    ClearStall();
                    return false;
                }

                if (IsAdvertisementAlive)
                {
                    ClearStall();
                    return IsRefreshing;
                }

                if (_stallSince == NoTimestamp)
                    _stallSince = Stopwatch.GetTimestamp();

                return ElapsedSeconds(_stallSince) < StallHoldSeconds;
            }
        }

        private void ClearStall()
        {
            _stallSince = NoTimestamp;
        }

        private void NoteWatcherActivity()
        {
            _lastWatcherActivity = Stopwatch.GetTimestamp();
        }

        private void NoteLinkActivity()
        {
            var now = Stopwatch.GetTimestamp();
            _lastLinkActivity = now;
            _lastWatcherActivity = now;
            ClearStall();
        }

        public void AddScanUser(bool discovery = false)
        {
            lock (_scanLock)
            {
                if (_isDisposed) throw new ObjectDisposedException(nameof(BluetoothService));
                var oldType = EffectiveBluetoothType;
                _scanUsers++;
                if (discovery) _discoveryUsers++;
                if (!IsScanning) StartScan();
                else if (oldType != EffectiveBluetoothType)
                    SyncWatchers();
            }
        }

        public void RemoveScanUser(bool discovery = false)
        {
            lock (_scanLock)
            {
                if (_scanUsers == 0 || (discovery && _discoveryUsers == 0)) return;
                var oldType = EffectiveBluetoothType;
                _scanUsers--;
                if (discovery) _discoveryUsers--;
                if (_scanUsers == 0) StopScan();
                else if (oldType != EffectiveBluetoothType)
                    SyncWatchers();
            }
        }

        public void NotifySessionLocked()
        {
            if (!IsAdvertisementAlive)
                RestartAdvertisementWatcher("session lock");
        }

        public void NotifySessionUnlocked()
        {
            RestartWatchers("session unlock");
        }

        public void StartScan()
        {
            BluetoothLinkMonitor monitorToStart = null;
            lock (_scanLock)
            {
                if (IsScanning || _isDisposed) return;
                StopWatchers();
                RetainPinnedAndPaired();
                _startedAt = Stopwatch.GetTimestamp();
                _lastAdvertisement = NoTimestamp;
                _lastWatcherActivity = NoTimestamp;
                _lastLinkActivity = NoTimestamp;
                _lastAdvRestart = NoTimestamp;
                _lastWatcherRestart = NoTimestamp;
                _lastPinnedAttach = NoTimestamp;
                _holdUntil = NoTimestamp;
                ClearStall();
                IsScanning = true;
                if (!_powerSubscribed)
                {
                    try
                    {
                        SystemEvents.PowerModeChanged += OnPowerModeChanged;
                        _powerSubscribed = true;
                    }
                    catch { }
                }
                if (_linkMonitor == null)
                {
                    monitorToStart = new BluetoothLinkMonitor(OnHciLinkChanged, OnRadioChanged);
                    _linkMonitor = monitorToStart;
                }
                SyncWatchers();
                SyncKernelClassicConnections();
                LoadPairedDevices(_scanGeneration, EffectiveBluetoothType);
                AttachPinnedDevices();
                _cleanupTimer.Start();
                _keepAliveTimer.Start();
                LogHelper.WriteLine($"设备扫描已启动，类型: {TypeLabel(EffectiveBluetoothType)}");
            }
            monitorToStart?.Start();
        }

        public void StopScan()
        {
            BluetoothLinkMonitor monitorToDispose;
            lock (_scanLock)
            {
                IsScanning = false;
                _scanGeneration++;
                _attachPinnedAgain = false;
                _holdUntil = NoTimestamp;
                _lastLinkActivity = NoTimestamp;
                _cleanupTimer.Stop();
                _keepAliveTimer.Stop();
                if (_powerSubscribed)
                {
                    try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
                    _powerSubscribed = false;
                }
                monitorToDispose = _linkMonitor;
                _linkMonitor = null;
                StopWatchers();
                ClearHciStates();
                _classicProbeSeen.Clear();
                _classicProbeMisses.Clear();
                _lastClassicProbeAttempt.Clear();
                _classicProbeAclUntil.Clear();
                ReleaseHeldDevices();
                LogHelper.WriteLine("蓝牙扫描已停止");
            }
            monitorToDispose?.Dispose();
        }

        public void RestartWatchers(string reason = "refresh", bool force = false)
        {
            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed) return;
                if (!force && ElapsedSeconds(_lastWatcherRestart) < 8) return;
                _lastWatcherRestart = _lastAdvRestart = Stopwatch.GetTimestamp();
                // Repeated recovery must not indefinitely extend presence of an absent device.
                if (_stallSince == NoTimestamp) _holdUntil = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency;
                LogHelper.WriteLine($"重启蓝牙扫描: {reason}");
                StopWatchers();
                SyncWatchers();
            }
        }

        public List<BluetoothDeviceModel> GetDevices()
        {
            return _devices.Values
                .OrderByDescending(d => d.IsPaired)
                .ThenByDescending(d => d.Rssi)
                .ToList();
        }

        public BluetoothDeviceModel GetDeviceByAddress(string address)
        {
            if (string.IsNullOrEmpty(address)) return null;
            var normalizedAddress = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(normalizedAddress)) return null;
            _devices.TryGetValue(normalizedAddress, out var device);
            return device;
        }

        public BluetoothDeviceModel AddManualDevice(string address, string name = "", int? type = null)
        {
            var normalized = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(normalized)) return null;

            var selectedType = type ?? _bluetoothType;
            if (selectedType == 0)
                return GetDeviceByAddress(normalized);

            var deviceType = selectedType == 1 ? "Classic" : "BLE";
            var timestamp = Stopwatch.GetTimestamp();
            var device = new BluetoothDeviceModel
            {
                Name = string.IsNullOrEmpty(name) ? "手动添加" : name,
                Address = normalized,
                Rssi = -100,
                Type = deviceType,
                IsPaired = false,
                LastSeen = DateTime.MinValue,
                MetadataTimestamp = timestamp
            };

            device = _devices.AddOrUpdate(normalized, device, (_, existing) =>
            {
                var copy = existing.Copy();
                if (!string.IsNullOrEmpty(name)) copy.Name = name;
                if (type.HasValue) copy.Type = deviceType;
                copy.MetadataTimestamp = timestamp;
                return copy;
            });

            DeviceDiscovered?.Invoke(this, device);
            return device;
        }

        #region 扫描实现

        private DeviceWatcher CreateWatcher(string selector, string type)
        {
            var properties = ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 5)
                ? RequestedProperties.Concat(new[] { LastSeenProperty })
                : RequestedProperties;
            var watcher = DeviceInformation.CreateWatcher(
                selector, properties, DeviceInformationKind.AssociationEndpoint);
            var endpoints = new Dictionary<string, DeviceInformation>(StringComparer.OrdinalIgnoreCase);

            watcher.Added += (s, info) =>
            {
                lock (_scanLock)
                {
                    if (!IsCurrentWatcher(watcher, type)) return;
                    endpoints[info.Id] = info;
                    OnWatcherAdded(info, type);
                }
            };
            watcher.Updated += (s, update) =>
            {
                lock (_scanLock)
                {
                    if (!IsCurrentWatcher(watcher, type) ||
                        !endpoints.TryGetValue(update.Id, out var info)) return;
                    OnWatcherUpdated(info, update, type);
                }
            };
            watcher.Removed += (s, update) =>
            {
                lock (_scanLock)
                {
                    if (!IsCurrentWatcher(watcher, type) ||
                        !endpoints.TryGetValue(update.Id, out var info)) return;
                    endpoints.Remove(update.Id);
                    SetWatcherConnection(GetAddressFromDeviceInfo(info), type, false);
                }
            };
            watcher.EnumerationCompleted += (s, e) =>
                LogHelper.WriteLine($"{type} 枚举完成，当前 {_devices.Count} 个设备");
            watcher.Stopped += (s, e) =>
            {
                lock (_scanLock)
                {
                    if (IsCurrentWatcher(watcher, type))
                        ClearWatcherConnections(type);
                }
            };
            return watcher;
        }

        private bool IsCurrentWatcher(DeviceWatcher watcher, string type)
        {
            return IsScanning && ReferenceEquals(watcher, type == "BLE" ? _leWatcher : _classicWatcher);
        }

        private void SyncWatchers()
        {
            var type = EffectiveBluetoothType;
            SyncDeviceWatcher(ref _classicWatcher, BluetoothClassicId, "Classic", type != 2);
            SyncDeviceWatcher(ref _leWatcher, BluetoothLEId, "BLE", type != 1);
            if (type == 1)
                StopAdvertisementWatcher();
            else if (_advWatcher == null)
                StartAdvertisementWatcher();
        }

        private void SyncDeviceWatcher(ref DeviceWatcher watcher, string selector, string type, bool enabled)
        {
            if (!enabled)
            {
                StopDeviceWatcher(ref watcher, type);
                return;
            }
            if (!WatcherStopped(watcher)) return;

            StopDeviceWatcher(ref watcher, type);
            try
            {
                watcher = CreateWatcher(selector, type);
                watcher.Start();
            }
            catch (Exception ex)
            {
                StopDeviceWatcher(ref watcher, type);
                LogHelper.WriteLine($"启动 {type} 枚举失败: {ex.Message}");
            }
        }

        private void StartAdvertisementWatcher()
        {
            try
            {
                _advWatcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };

                try
                {
                    _advWatcher.SignalStrengthFilter.InRangeThresholdInDBm = -90;
                    _advWatcher.SignalStrengthFilter.OutOfRangeThresholdInDBm = -100;
                    _advWatcher.SignalStrengthFilter.OutOfRangeTimeout = TimeSpan.FromSeconds(5);
                    _advWatcher.SignalStrengthFilter.SamplingInterval = TimeSpan.FromSeconds(1);
                }
                catch { }

                TryApplyLowLatency(_advWatcher);
                _advWatcher.Received += AdvWatcher_Received;
                _advWatcher.Stopped += AdvWatcher_Stopped;
                _advWatcher.Start();
                LogHelper.WriteLine("BLE 广播扫描（Active + RSSI 滤波）已启动");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"启动广播扫描失败: {ex.Message}");
            }
        }

        private static void TryApplyLowLatency(BluetoothLEAdvertisementWatcher watcher)
        {
            try
            {
                var prop = watcher.GetType().GetProperty("ScanParameters");
                if (prop == null) return;
                var method = prop.PropertyType.GetMethod("LowLatency",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (method == null) return;
                prop.SetValue(watcher, method.Invoke(null, null));
                LogHelper.WriteLine("BLE 扫描参数: LowLatency");
            }
            catch { }
        }

        private void RestartAdvertisementWatcher(string reason)
        {
            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed || EffectiveBluetoothType == 1) return;
                if (ElapsedSeconds(_lastAdvRestart) < RecoveryIntervalSeconds) return;
                _lastAdvRestart = Stopwatch.GetTimestamp();
                LogHelper.WriteLine($"恢复 BLE 广播扫描: {reason}");
                StopAdvertisementWatcher();
                StartAdvertisementWatcher();
            }
        }

        private void AdvWatcher_Stopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            bool shouldRecover;
            lock (_scanLock)
            {
                shouldRecover = IsScanning && !_isDisposed && ReferenceEquals(sender, _advWatcher);
            }
            if (!shouldRecover) return;
            LogHelper.WriteLine($"BLE 广播扫描停止: {args.Error}");
            Task.Run(() => RestartAdvertisementWatcher($"watcher stopped ({args.Error})"));
        }

        private static readonly System.Reflection.PropertyInfo AdvAddressTypeProperty =
            typeof(BluetoothLEAdvertisementReceivedEventArgs).GetProperty("BluetoothAddressType");

        private static bool IsRandomAdvertisementAddress(BluetoothLEAdvertisementReceivedEventArgs args)
        {
            try
            {
                if (AdvAddressTypeProperty != null)
                    return Convert.ToInt32(AdvAddressTypeProperty.GetValue(args)) == 1;
            }
            catch { }
            // 旧版 Windows WinMD 不暴露 BluetoothAddressType 时，回退到 RPA 最高两位 01 检查（后续再由 IRK AES-128 哈希验证）。
            return ((args.BluetoothAddress >> 46) & 0x3) == 0x1;
        }

        private void AdvWatcher_Received(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            // WinRT reports 127 / -127 for out-of-range devices.
            if (!IsValidRssi(args.RawSignalStrengthInDBm)) return;

            var name = args.Advertisement?.LocalName;
            var observedAt = args.Timestamp.UtcDateTime;
            var isRandom = IsRandomAdvertisementAddress(args);
            var applePayload = TryReadAppleManufacturerData(args.Advertisement);

            lock (_scanLock)
            {
                if (!IsScanning || !ReferenceEquals(sender, _advWatcher)) return;
                HandleAdvertisementCore(args.BluetoothAddress, isRandom, args.RawSignalStrengthInDBm, name, applePayload, observedAt);
            }
        }

        internal void HandleAdvertisement(ulong rawAddress, bool isRandomAddress, short rssi, string localName,
            byte[] applePayload, DateTime observedAt)
        {
            if (!IsValidRssi(rssi)) return;
            lock (_scanLock)
            {
                if (!IsScanning) return;
                HandleAdvertisementCore(rawAddress, isRandomAddress, rssi, localName, applePayload, observedAt);
            }
        }

        private void HandleAdvertisementCore(ulong rawAddress, bool isRandomAddress, short rssi, string localName,
            byte[] applePayload, DateTime observedAt)
        {
            var address = BluetoothDiscover.FormatFromUlong(rawAddress);
            if (string.IsNullOrEmpty(address)) return;

            var signalTime = GetSignalTimestamp(observedAt, DateTime.UtcNow, Stopwatch.GetTimestamp());
            if (!signalTime.HasValue) return;
            if (signalTime.Value > _lastAdvertisement)
            {
                _lastAdvertisement = signalTime.Value;
                if (ElapsedSeconds(_lastAdvertisement) <= ScanSilenceThresholdSeconds)
                    ClearStall();
            }

            if (_rpaResolver.TryResolve(rawAddress, isRandomAddress, applePayload, out var resolved))
            {
                var displayName = !string.IsNullOrEmpty(localName)
                    ? localName
                    : resolved.AirPods?.ModelName;
                if (resolved.AirPods != null)
                {
                    var previous = _devices.TryGetValue(resolved.CanonicalAddress, out var prevModel) ? prevModel : null;
                    if (previous == null || previous.LidOpen != resolved.EffectiveLidOpen ||
                        previous.InClosedCase != resolved.EffectiveInClosedCase)
                    {
                        LogHelper.WriteLine(
                            $"AirPods RPA 解析: {resolved.CanonicalAddress} ({resolved.AirPods.ModelName}) -> {resolved.ProximityHint}, {rssi} dBm");
                    }
                }
                UpsertCore(resolved.CanonicalAddress, displayName, rssi, "BLE", null, observedAt,
                    false, signalTime, resolved);
                return;
            }

            if (string.IsNullOrEmpty(localName) && applePayload != null &&
                AirPodsProximity.TryParseAdvert(applePayload, null, out var unkeyedAirPods))
            {
                localName = unkeyedAirPods.ModelName;
            }

            Upsert(address, localName, rssi, "BLE", null, observedAt, signalTime: signalTime);
        }

        private static byte[] TryReadAppleManufacturerData(BluetoothLEAdvertisement advertisement)
        {
            try
            {
                var list = advertisement?.ManufacturerData;
                if (list == null || list.Count == 0) return null;
                foreach (var section in list)
                {
                    if (section.CompanyId != AirPodsProximity.AppleCompanyId || section.Data == null)
                        continue;
                    var length = section.Data.Length;
                    if (length == 0) continue;
                    var bytes = new byte[length];
                    using (var reader = DataReader.FromBuffer(section.Data))
                    {
                        reader.ReadBytes(bytes);
                    }
                    if (AirPodsProximity.IsValidAirPodsPayload(bytes))
                        return bytes;
                }
            }
            catch { }
            return null;
        }

        private void OnWatcherAdded(DeviceInformation deviceInfo, string type)
        {
            var address = GetAddressFromDeviceInfo(deviceInfo);
            if (string.IsNullOrEmpty(address)) return;
            NoteWatcherActivity();

            if (deviceInfo.Properties.ContainsKey(IsConnectedProperty))
                SetWatcherConnection(address, type, GetIsConnected(deviceInfo.Properties));
            RecordWatcherMetadata(address, deviceInfo.Name, type, deviceInfo.Properties);
            RecordWatcherSignal(address, type, deviceInfo.Properties, classicRssiUpdated: false);
        }

        private void OnWatcherUpdated(DeviceInformation info, DeviceInformationUpdate update, string type)
        {
            bool addressUpdated = update.Properties.ContainsKey(DeviceAddressProperty);
            var previousAddress = addressUpdated ? GetAddressFromDeviceInfo(info) : null;
            info.Update(update);
            var address = GetAddressFromDeviceInfo(info);
            if (addressUpdated && !string.Equals(previousAddress, address, StringComparison.OrdinalIgnoreCase))
                SetWatcherConnection(previousAddress, type, false);
            if (string.IsNullOrEmpty(address)) return;
            NoteWatcherActivity();

            if (addressUpdated || update.Properties.ContainsKey(IsConnectedProperty))
                SetWatcherConnection(address, type, GetIsConnected(info.Properties));
            if (addressUpdated || update.Properties.ContainsKey(IsPairedProperty))
                RecordWatcherMetadata(address, info.Name, type, info.Properties);

            // Windows may send the observation time and RSSI in separate updates.
            if (update.Properties.ContainsKey(LastSeenProperty) || update.Properties.ContainsKey(SignalStrengthProperty))
                RecordWatcherSignal(address, type, info.Properties,
                    classicRssiUpdated: type == "Classic" && update.Properties.ContainsKey(SignalStrengthProperty));
        }

        private void RecordWatcherMetadata(string address, string name, string type, IReadOnlyDictionary<string, object> properties)
        {
            bool? paired = properties.TryGetValue(IsPairedProperty, out var value) && value is bool state
                ? (bool?)state : null;
            Upsert(address, name, -100, type, paired, fromWatcher: true);
        }

        private void RecordWatcherSignal(string address, string type, IReadOnlyDictionary<string, object> properties,
            bool classicRssiUpdated)
        {
            if (!TryGetRssi(properties, out var rssi) || !IsValidRssi(rssi)) return;

            var now = DateTime.UtcNow;
            if (properties.TryGetValue(LastSeenProperty, out var value) && value is DateTimeOffset lastSeen &&
                lastSeen != DateTimeOffset.MinValue)
            {
                // Added can replay a cached observation. Keep its original age.
                var observedAt = lastSeen.UtcDateTime;
                if (!classicRssiUpdated && _devices.TryGetValue(address, out var previous) &&
                    observedAt <= previous.LastSeen)
                    return;
                if (observedAt <= now)
                    Upsert(address, null, rssi, type, null, observedAt);
            }
            else if (classicRssiUpdated)
            {
                // Retain support for Classic drivers that only report RSSI updates.
                Upsert(address, null, rssi, type, null, now);
            }
        }

        private static double ElapsedSeconds(long timestamp) => timestamp == NoTimestamp
            ? double.PositiveInfinity : (Stopwatch.GetTimestamp() - (double)timestamp) / Stopwatch.Frequency;

        private static long? GetSignalTimestamp(DateTime observedUtc, DateTime nowUtc, long received)
        {
            if (observedUtc == DateTime.MinValue || observedUtc > nowUtc) return null;
            // Preserve the sample's original age at receipt, then use only the monotonic clock.
            var elapsedTicks = (nowUtc - observedUtc).TotalSeconds * Stopwatch.Frequency;
            return received - (long)Math.Min(elapsedTicks, long.MaxValue / 2.0);
        }

        private static bool IsValidRssi(short rssi) => rssi > -127 && rssi < 0;

        private bool IsPinned(string address)
        {
            return !string.IsNullOrEmpty(address) && _pinned.Contains(address);
        }

        private ConcurrentDictionary<string, byte> WatcherConnections(string type)
        {
            return type == "BLE" ? _leConnections : _classicConnections;
        }

        private void SetWatcherConnection(string address, string type, bool connected)
        {
            if (string.IsNullOrEmpty(address)) return;
            var connections = WatcherConnections(type);
            var had = connections.ContainsKey(address);
            if (connected)
                connections[address] = 1;
            else
                connections.TryRemove(address, out _);
            if (had != connected && IsPinned(address))
                NoteLinkActivity();
            RefreshConnectionState(address);
        }

        private void RefreshConnectionState(string address)
        {
            var connected = IsConnected(address);
            if (_devices.TryGetValue(address, out var device))
            {
                if (device.IsConnected != connected)
                {
                    _devices.AddOrUpdate(address, device, (_, current) =>
                    {
                        var copy = current.Copy();
                        copy.IsConnected = connected;
                        return copy;
                    });
                    LogHelper.WriteLine($"蓝牙连接变化: {address} {(connected ? "已连接" : "已断开")}");
                }
            }
            else if (IsPinned(address) && connected)
            {
                LogHelper.WriteLine($"蓝牙连接变化: {address} 已连接");
            }
        }

        private void OnHciLinkChanged(string address, byte connectionType, bool connected)
        {
            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed) return;
                if (connectionType == BluetoothLinkMonitor.HciConnectionTypeAcl)
                {
                    var changed = !_hciAclState.TryGetValue(address, out var previous) || previous != connected;
                    _hciAclState[address] = connected;
                    if (!connected)
                        _classicConnections.TryRemove(address, out _);
                    if (changed && IsPinned(address))
                    {
                        NoteLinkActivity();
                        LogHelper.WriteLine($"HCI 经典链路变化: {address} {(connected ? "已连接" : "已断开")}");
                    }
                    RefreshConnectionState(address);
                }
                else if (connectionType == BluetoothLinkMonitor.HciConnectionTypeLe)
                {
                    var changed = !_hciLeState.TryGetValue(address, out var previous) || previous != connected;
                    _hciLeState[address] = connected;
                    if (!connected)
                        _leConnections.TryRemove(address, out _);
                    if (changed && IsPinned(address))
                    {
                        NoteLinkActivity();
                        LogHelper.WriteLine($"HCI BLE 链路变化: {address} {(connected ? "已连接" : "已断开")}");
                    }
                    RefreshConnectionState(address);
                }
            }
        }

        private void OnRadioChanged(bool arrived)
        {
            if (arrived)
            {
                RecoverAfterRadioOrPower("bluetooth radio arrived");
                return;
            }

            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed) return;
                ClearHciStates();
                SyncKernelClassicConnections();
                ReleaseHeldDevices();
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
                Task.Run(() => RecoverAfterRadioOrPower("system resume"));
        }

        private void RecoverAfterRadioOrPower(string reason)
        {
            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed) return;
                LogHelper.WriteLine($"恢复蓝牙链路与扫描: {reason}");
                ReleaseHeldDevices();
                SyncKernelClassicConnections();
                AttachPinnedDevices();
                RestartWatchers(reason, force: true);
            }
        }

        private void SyncKernelClassicConnections()
        {
            if (!IsScanning || _isDisposed) return;
            foreach (var address in _pinned)
            {
                if (!BluetoothLinkMonitor.TryQueryClassicConnected(address, out var connected))
                    continue;

                var changed = !_hciAclState.TryGetValue(address, out var previous) || previous != connected;
                _hciAclState[address] = connected;
                if (!connected)
                    _classicConnections.TryRemove(address, out _);
                if (changed)
                    NoteLinkActivity();
                RefreshConnectionState(address);
            }
        }

        private void ClearHciStates()
        {
            var affected = _hciAclState.Keys.Concat(_hciLeState.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _hciAclState.Clear();
            _hciLeState.Clear();
            foreach (var address in affected)
                RefreshConnectionState(address);
        }

        private bool HasConnectedPinned()
        {
            foreach (var addr in _pinned)
            {
                if (IsConnected(addr))
                    return true;
            }
            return false;
        }

        private void KeepAliveTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            // Avoid overlapping timer callbacks when a driver is slow.
            if (!Monitor.TryEnter(_scanLock)) return;
            try
            {
                if (!IsScanning || _isDisposed) return;
                SyncKernelClassicConnections();
                PollHeldConnections();
                TriggerClassicSdpProbes();
                bool enumerationStopped =
                    (EffectiveBluetoothType != 2 && WatcherStopped(_classicWatcher)) ||
                    (EffectiveBluetoothType != 1 && WatcherStopped(_leWatcher));
                if (enumerationStopped && ElapsedSeconds(_lastWatcherRestart) >= RecoveryIntervalSeconds)
                {
                    _lastWatcherRestart = Stopwatch.GetTimestamp();
                    LogHelper.WriteLine("恢复已停止的蓝牙设备枚举");
                    SyncWatchers();
                }
                if (EffectiveBluetoothType != 1 &&
                    (_advWatcher == null || _advWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Aborted ||
                     _advWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Stopped ||
                     ScanSilenceSeconds >= ScanSilenceThresholdSeconds))
                    RestartAdvertisementWatcher("stopped or no advertisements");
                if (_pinnedAttachGeneration != _scanGeneration &&
                    ElapsedSeconds(_lastPinnedAttach) >= RecoveryIntervalSeconds &&
                    _pinned.Any(address => !_heldLe.ContainsKey(address) && !_heldClassic.ContainsKey(address)))
                    AttachPinnedDevices();
            }
            catch (Exception ex) { LogHelper.WriteLine($"蓝牙扫描恢复失败: {ex.Message}"); }
            finally { Monitor.Exit(_scanLock); }
        }

        private static bool WatcherStopped(DeviceWatcher watcher)
        {
            return watcher == null || watcher.Status == DeviceWatcherStatus.Aborted ||
                   watcher.Status == DeviceWatcherStatus.Stopped;
        }

        private void PollHeldConnections()
        {
            foreach (var address in _heldLe.Keys.Concat(_heldClassic.Keys))
                RefreshConnectionState(address);
        }

        private void TriggerClassicSdpProbes()
        {
            if (!_enableClassicProbe || !IsScanning || _isDisposed) return;
            var now = Stopwatch.GetTimestamp();
            var generation = _scanGeneration;
            var due = new List<Tuple<string, BluetoothDevice>>();

            foreach (var address in _classicProbeTargets)
            {
                // 真实长连接（非本次 SDP 临时拉起的 ACL）无需再做主动探测；注意不要清除已有的 _classicProbeSeen，
                // 否则 SDP 临时 ACL 1~3 秒后断开时会把刚命中的在场状态误清成离线。
                if (IsConnected(address))
                {
                    if (!IsTransientProbeConnection(address))
                        _classicProbeMisses[address] = 0;
                    continue;
                }

                // 已有新鲜 BLE/RPA 信号时无需主动探测
                if (_devices.TryGetValue(address, out var cached) &&
                    cached.HasRecentSignal(DateTime.Now, BluetoothDeviceModel.MinimumPresenceTimeoutSeconds))
                    continue;

                var hasSingleMiss = _classicProbeMisses.TryGetValue(address, out var misses) && misses > 0 &&
                    _classicProbeSeen.ContainsKey(address);
                var interval = hasSingleMiss ? ClassicProbeRetrySeconds : ClassicProbeIntervalSeconds;
                if (_lastClassicProbeAttempt.TryGetValue(address, out var lastAttempt) &&
                    ElapsedSeconds(lastAttempt) < interval)
                    continue;

                if (!_heldClassic.TryGetValue(address, out var classicDevice) || classicDevice == null)
                    continue;

                due.Add(Tuple.Create(address, classicDevice));
            }

            if (due.Count == 0) return;
            // 经典蓝牙适配器同一时刻只能寻呼一台设备，必须串行探测，避免多台手机同时查询互相超时抖动。
            if (Interlocked.CompareExchange(ref _classicProbeLoopRunning, 1, 0) != 0)
            {
                Interlocked.Exchange(ref _classicProbePending, 1);
                return;
            }
            Interlocked.Exchange(ref _classicProbePending, 0);

            Task.Run(async () =>
            {
                try
                {
                    for (int i = 0; i < due.Count; i++)
                    {
                        if (!IsScanning || _isDisposed || generation != _scanGeneration || !_enableClassicProbe)
                            break;

                        var target = due[i].Item1;
                        var dev = due[i].Item2;
                        if (IsConnected(target) && !IsTransientProbeConnection(target)) continue;

                        _lastClassicProbeAttempt[target] = Stopwatch.GetTimestamp();
                        // SDP 探测期间 Windows 会短暂拉起 ACL 并在 1~4 秒后断开，标记窗口避免 UI 闪烁「已连接」
                        _classicProbeAclUntil[target] = Stopwatch.GetTimestamp() + 12 * Stopwatch.Frequency;
                        var reachable = await ProbeClassicSdpAsync(dev).ConfigureAwait(false);
                        _classicProbeAclUntil[target] = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
                        RecordClassicProbeResult(target, reachable, generation);

                        if (i + 1 < due.Count)
                            await Task.Delay(300).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"经典蓝牙主动探测异常: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _classicProbeLoopRunning, 0);
                    if (Interlocked.Exchange(ref _classicProbePending, 0) != 0)
                    {
                        lock (_scanLock)
                        {
                            if (IsScanning && !_isDisposed && generation == _scanGeneration && _enableClassicProbe)
                                TriggerClassicSdpProbes();
                        }
                    }
                }
            });
        }

        internal void RecordClassicProbeResult(string target, bool reachable, int generation)
        {
            lock (_scanLock)
            {
                if (!IsScanning || generation != _scanGeneration || !_enableClassicProbe ||
                    !_classicProbeTargets.Contains(target))
                    return;

                var wasReachable = _classicProbeSeen.ContainsKey(target);
                if (reachable)
                {
                    _classicProbeMisses[target] = 0;
                    _classicProbeSeen[target] = Stopwatch.GetTimestamp();
                    NoteLinkActivity();
                    if (!wasReachable)
                        LogHelper.WriteLine($"经典蓝牙主动探测命中: {target} 在范围内");
                }
                else
                {
                    var misses = _classicProbeMisses.AddOrUpdate(target, 1, (_, count) => count + 1);
                    NoteLinkActivity();
                    // 单次寻呼超时/休眠未应答先保留在场并快速重试，连续失败达到阈值才判定离开
                    if (misses >= ClassicProbeMissThreshold)
                    {
                        _classicProbeSeen.TryRemove(target, out _);
                        if (wasReachable)
                            LogHelper.WriteLine($"经典蓝牙主动探测连续 {misses} 次无响应: {target} 已离开");
                    }
                }
            }
        }

        private static async Task<bool> ProbeClassicSdpAsync(BluetoothDevice device)
        {
            try
            {
                var query = device.GetRfcommServicesAsync(BluetoothCacheMode.Uncached).AsTask();
                var finished = await Task.WhenAny(query, Task.Delay(ClassicProbeTimeoutMs)).ConfigureAwait(false);
                if (finished != query) return false;
                var result = await query.ConfigureAwait(false);
                if (result == null) return false;
                var ok = result.Error == BluetoothError.Success && result.Services != null && result.Services.Count > 0;
                if (result.Services != null)
                {
                    foreach (var svc in result.Services)
                    {
                        try { svc.Dispose(); } catch { }
                    }
                }
                return ok;
            }
            catch
            {
                return false;
            }
        }

        private bool IsPhoneLinkWatchTarget(string name)
        {
            return _usePhoneLinkBle && !string.IsNullOrWhiteSpace(name) && _pinnedNames.Contains(name.Trim());
        }

        private void AttachPinnedDevices()
        {
            if (!IsScanning || _isDisposed || _pinned.Count == 0) return;
            var generation = _scanGeneration;
            if (_pinnedAttachGeneration == generation)
            {
                _attachPinnedAgain = true;
                return;
            }

            _pinnedAttachGeneration = generation;
            _lastPinnedAttach = Stopwatch.GetTimestamp();
            Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(AttachPairedLeAsync(generation), AttachPairedClassicAsync(generation))
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"绑定设备连接监听失败: {ex.Message}");
                }
                finally
                {
                    CompletePinnedAttach(generation);
                }
            });
        }

        private void CompletePinnedAttach(int generation)
        {
            lock (_scanLock)
            {
                if (_pinnedAttachGeneration != generation) return;
                _pinnedAttachGeneration = null;
                if (IsScanning && !_isDisposed && _enableClassicProbe && _classicProbeTargets.Count > 0)
                    TriggerClassicSdpProbes();
                if (!_attachPinnedAgain) return;
                _attachPinnedAgain = false;
                AttachPinnedDevices();
            }
        }

        private async Task AttachPairedLeAsync(int generation)
        {
            var found = await DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), new[] { DeviceAddressProperty })
                .AsTask().ConfigureAwait(false);
            foreach (var info in found)
            {
                if (generation != _scanGeneration) return;
                var address = GetAddressFromDeviceInfo(info);
                var wantHold = IsPinned(address) || IsPhoneLinkWatchTarget(info.Name);
                if (!wantHold || _heldLe.ContainsKey(address)) continue;

                var dev = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask().ConfigureAwait(false);
                if (dev == null) continue;
                lock (_scanLock)
                {
                    if (!IsScanning || generation != _scanGeneration ||
                        !(IsPinned(address) || IsPhoneLinkWatchTarget(info.Name)) ||
                        !_heldLe.TryAdd(address, dev))
                    {
                        dev.Dispose();
                        continue;
                    }
                    try
                    {
                        dev.ConnectionStatusChanged += OnHeldLeConnectionChanged;
                        Upsert(address, info.Name, -100, "BLE", true);
                    }
                    catch
                    {
                        ReleaseHeldLe(address);
                        throw;
                    }
                }
            }
        }

        private async Task AttachPairedClassicAsync(int generation)
        {
            var found = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true), new[] { DeviceAddressProperty })
                .AsTask().ConfigureAwait(false);
            foreach (var info in found)
            {
                if (generation != _scanGeneration) return;
                var address = GetAddressFromDeviceInfo(info);
                if (!IsPinned(address) || _heldClassic.ContainsKey(address)) continue;

                var dev = await BluetoothDevice.FromIdAsync(info.Id).AsTask().ConfigureAwait(false);
                if (dev == null) continue;
                lock (_scanLock)
                {
                    if (!IsScanning || generation != _scanGeneration || !IsPinned(address) || !_heldClassic.TryAdd(address, dev))
                    {
                        dev.Dispose();
                        continue;
                    }
                    try
                    {
                        dev.ConnectionStatusChanged += OnHeldClassicConnectionChanged;
                        Upsert(address, info.Name, -100, "Classic", true);
                    }
                    catch
                    {
                        ReleaseHeldClassic(address);
                        throw;
                    }
                }
            }
        }

        private void OnHeldLeConnectionChanged(BluetoothLEDevice sender, object args)
        {
            lock (_scanLock)
            {
                if (!IsScanning || sender == null) return;
                try
                {
                    var address = BluetoothDiscover.FormatFromUlong(sender.BluetoothAddress);
                    if (!_heldLe.TryGetValue(address, out var current) || !ReferenceEquals(sender, current)) return;
                    var connected = sender.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    _hciLeState[address] = connected;
                    if (!connected)
                        _leConnections.TryRemove(address, out _);
                    NoteLinkActivity();
                    RefreshConnectionState(address);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"BLE 连接状态读取失败: {ex.Message}");
                }
            }
        }

        private void OnHeldClassicConnectionChanged(BluetoothDevice sender, object args)
        {
            lock (_scanLock)
            {
                if (!IsScanning || sender == null) return;
                try
                {
                    var address = BluetoothDiscover.FormatFromUlong(sender.BluetoothAddress);
                    if (!_heldClassic.TryGetValue(address, out var current) || !ReferenceEquals(sender, current)) return;
                    var connected = BluetoothLinkMonitor.TryQueryClassicConnected(address, out var kernelConnected)
                        ? kernelConnected
                        : sender.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    _hciAclState[address] = connected;
                    if (!connected)
                        _classicConnections.TryRemove(address, out _);
                    NoteLinkActivity();
                    RefreshConnectionState(address);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"经典蓝牙连接状态读取失败: {ex.Message}");
                }
            }
        }

        private void ReleaseUnpinnedHolds()
        {
            foreach (var key in _heldLe.Keys.ToArray())
            {
                var keepForPhoneLink = _usePhoneLinkBle &&
                    _devices.TryGetValue(key, out var d) &&
                    IsPhoneLinkWatchTarget(d.Name);
                if (!IsPinned(key) && !keepForPhoneLink)
                    ReleaseHeldLe(key);
            }
            foreach (var key in _heldClassic.Keys.ToArray())
            {
                if (!IsPinned(key))
                    ReleaseHeldClassic(key);
            }
        }

        private void ReleaseHeldDevices()
        {
            foreach (var key in _heldLe.Keys.ToArray())
                ReleaseHeldLe(key);
            foreach (var key in _heldClassic.Keys.ToArray())
                ReleaseHeldClassic(key);
        }

        private void ReleaseHeldLe(string address)
        {
            if (!_heldLe.TryRemove(address, out var dev) || dev == null) return;
            try { dev.ConnectionStatusChanged -= OnHeldLeConnectionChanged; } catch { }
            try { dev.Dispose(); } catch { }
            RefreshConnectionState(address);
        }

        private void ReleaseHeldClassic(string address)
        {
            if (!_heldClassic.TryRemove(address, out var dev) || dev == null) return;
            try { dev.ConnectionStatusChanged -= OnHeldClassicConnectionChanged; } catch { }
            try { dev.Dispose(); } catch { }
            RefreshConnectionState(address);
        }

        private static void UpdatePairing(BluetoothDeviceModel device, string type, bool? paired, bool fromWatcher)
        {
            // An asynchronous paired-device enumeration may return after a newer watcher update.
            if (!paired.HasValue) return;
            if (type == "Classic")
            {
                if (fromWatcher || !device.ClassicPairing.HasValue)
                    device.ClassicPairing = paired;
            }
            else if (fromWatcher || !device.BlePairing.HasValue)
            {
                device.BlePairing = paired;
            }
            device.IsPaired = device.ClassicPairing == true || device.BlePairing == true;
        }

        private void Upsert(string address, string name, short rssi, string type, bool? paired,
            DateTime observedAt = default, bool fromWatcher = false, long? signalTime = null)
        {
            UpsertCore(address, name, rssi, type, paired, observedAt, fromWatcher, signalTime, null);
        }

        private void UpsertCore(string address, string name, short rssi, string type, bool? paired,
            DateTime observedAt, bool fromWatcher, long? signalTime, AirPodsResolvedAdvert airPodsResolved)
        {
            var isNew = !_devices.ContainsKey(address);
            var isConnected = IsConnected(address);
            var timestamp = Stopwatch.GetTimestamp();
            signalTime = signalTime ?? GetSignalTimestamp(observedAt, DateTime.UtcNow, timestamp);
            var discovered = new BluetoothDeviceModel
            {
                Name = name ?? "",
                Address = address,
                Rssi = rssi,
                Type = type,
                IsConnected = isConnected,
                LastSeen = signalTime.HasValue ? observedAt : DateTime.MinValue,
                SignalTimestamp = signalTime,
                MetadataTimestamp = timestamp
            };
            ApplyAirPodsState(discovered, airPodsResolved);
            UpdatePairing(discovered, type, paired, fromWatcher);
            var device = _devices.AddOrUpdate(address, discovered,
                (_, previous) =>
                {
                    var existing = previous.Copy();
                    if (!string.IsNullOrEmpty(name) && (airPodsResolved == null || string.IsNullOrEmpty(existing.Name)))
                        existing.Name = name;
                    UpdatePairing(existing, type, paired, fromWatcher);
                    if (signalTime.HasValue && observedAt != existing.LastSeen &&
                        (!existing.SignalTimestamp.HasValue || signalTime.Value > existing.SignalTimestamp.Value))
                    {
                        existing.Rssi = rssi;
                        existing.LastSeen = observedAt;
                        existing.SignalTimestamp = signalTime;
                        existing.Type = type;
                        ApplyAirPodsState(existing, airPodsResolved);
                    }
                    else if (existing.LastSeen == DateTime.MinValue)
                    {
                        existing.Type = type;
                    }
                    existing.IsConnected = isConnected;
                    existing.MetadataTimestamp = timestamp;
                    return existing;
                });

            if (isNew)
            {
                DeviceDiscovered?.Invoke(this, device);
                LogHelper.WriteLine($"发现设备: {device.DisplayName} [{address}] {rssi}dBm {(device.IsPaired ? "(已配对)" : "")}");
            }
            else if (signalTime.HasValue && device.SignalTimestamp == signalTime)
            {
                DeviceUpdated?.Invoke(this, device);
            }
        }

        private static void ApplyAirPodsState(BluetoothDeviceModel target, AirPodsResolvedAdvert resolved)
        {
            if (resolved?.AirPods == null) return;
            target.IsAirPodsAdvert = true;
            target.LidOpen = resolved.EffectiveLidOpen;
            target.InClosedCase = resolved.EffectiveInClosedCase;
            target.AirPodsModel = resolved.AirPods.ModelName;
            target.ProximityHint = resolved.ProximityHint;
        }

        private void LoadPairedDevices(int generation, int type)
        {
            Task.Run(() =>
            {
                try
                {
                    if (type != 2)
                        LoadClassicPaired(generation);
                    if (type != 1)
                        LoadBlePaired(generation);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"加载已配对设备失败: {ex.Message}");
                }
            });
        }

        private void LoadClassicPaired(int generation)
        {
            try
            {
                using (var client = new BluetoothClient())
                {
                    foreach (var device in client.PairedDevices)
                    {
                        var address = BluetoothDiscover.FormatMacAddress(device.DeviceAddress.ToString());
                        if (string.IsNullOrEmpty(address)) continue;
                        RecordPairedDevice(generation, address, device.DeviceName, "Classic");
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"加载经典已配对失败: {ex.Message}");
            }
        }

        private void LoadBlePaired(int generation)
        {
            try
            {
                var selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                var found = DeviceInformation.FindAllAsync(selector).AsTask().GetAwaiter().GetResult();
                foreach (var info in found)
                {
                    var address = GetAddressFromDeviceInfo(info) ?? BluetoothDiscover.NormalizeAddress(info.Id);
                    if (string.IsNullOrEmpty(address)) continue;
                    RecordPairedDevice(generation, address, info.Name, "BLE");
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"加载 BLE 已配对失败: {ex.Message}");
            }
        }

        private void RecordPairedDevice(int generation, string address, string name, string type)
        {
            lock (_scanLock)
            {
                if (IsScanning && generation == _scanGeneration)
                    Upsert(address, name, -100, type, true);
            }
        }

        private void RetainPinnedAndPaired()
        {
            var keep = _devices
                .Where(kv => kv.Value.IsPaired || IsPinned(kv.Key))
                .ToList();

            _devices.Clear();
            foreach (var kv in keep)
                _devices[kv.Key] = kv.Value;
        }

        private void CleanupTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            if (!IsScanning) return;
            var cutoff = Stopwatch.GetTimestamp() - DeviceTimeoutSeconds * Stopwatch.Frequency;
            var timeoutDevices = _devices
                .Where(kv =>
                    !kv.Value.IsPaired &&
                    !kv.Value.IsConnected &&
                    !IsPinned(kv.Key) &&
                    (kv.Value.SignalTimestamp ?? kv.Value.MetadataTimestamp) < cutoff)
                .ToList();

            foreach (var entry in timeoutDevices)
            {
                // Remove only the snapshot that expired. A packet may have replaced it.
                if (((ICollection<KeyValuePair<string, BluetoothDeviceModel>>)_devices).Remove(entry))
                {
                    DeviceLost?.Invoke(this, entry.Key);
                    LogHelper.WriteLine($"设备超时移除: {entry.Value.DisplayName} [{entry.Key}]");
                }
            }
        }

        #endregion

        #region 辅助

        private void StopWatchers()
        {
            StopDeviceWatcher(ref _classicWatcher, "Classic");
            StopDeviceWatcher(ref _leWatcher, "BLE");
            StopAdvertisementWatcher();
        }

        private void StopAdvertisementWatcher()
        {
            var watcher = _advWatcher;
            _advWatcher = null;
            if (watcher == null) return;
            try
            {
                watcher.Received -= AdvWatcher_Received;
                watcher.Stopped -= AdvWatcher_Stopped;
                if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
            }
            catch { }
        }

        private void StopDeviceWatcher(ref DeviceWatcher watcher, string type)
        {
            var oldWatcher = watcher;
            watcher = null;
            ClearWatcherConnections(type);

            if (oldWatcher == null) return;
            try
            {
                if (oldWatcher.Status == DeviceWatcherStatus.Started ||
                    oldWatcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                {
                    oldWatcher.Stop();
                }
            }
            catch { }
        }

        private void ClearWatcherConnections(string type)
        {
            var connections = WatcherConnections(type);
            foreach (var address in connections.Keys)
                SetWatcherConnection(address, type, false);
        }

        private static string TypeLabel(int type)
        {
            switch (type)
            {
                case 0: return "全部";
                case 2: return "BLE";
                default: return "经典蓝牙";
            }
        }

        private static string GetAddressFromDeviceInfo(DeviceInformation deviceInfo)
        {
            string raw = null;
            if (deviceInfo.Properties != null &&
                deviceInfo.Properties.TryGetValue(DeviceAddressProperty, out var addrObj))
            {
                raw = addrObj?.ToString();
            }

            var norm = BluetoothDiscover.NormalizeAddress(raw);
            if (!string.IsNullOrEmpty(norm)) return norm;
            return BluetoothDiscover.NormalizeAddress(deviceInfo.Id);
        }

        private static bool TryGetRssi(IReadOnlyDictionary<string, object> props, out short rssi)
        {
            rssi = 0;
            if (props == null) return false;
            if (!props.TryGetValue(SignalStrengthProperty, out var val) || val == null) return false;
            try
            {
                var n = Convert.ToInt32(val);
                rssi = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, n));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool GetIsConnected(IReadOnlyDictionary<string, object> props)
        {
            return GetBool(props, IsConnectedProperty);
        }

        private static bool GetBool(IReadOnlyDictionary<string, object> props, string key)
        {
            if (props == null) return false;
            if (!props.TryGetValue(key, out var val) || val == null) return false;
            try { return Convert.ToBoolean(val); }
            catch { return false; }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            StopScan();
            _cleanupTimer?.Dispose();
            _keepAliveTimer?.Dispose();
            _devices.Clear();
        }

        #endregion
    }
}
