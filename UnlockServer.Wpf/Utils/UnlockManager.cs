using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using InTheHand.Net.Bluetooth;
using UnlockServer.Models;
using UnlockServer.Services;
using UnlockServer.Views;

namespace UnlockServer
{
    public class UnlockManager
    {
        private UnlockServer.Services.BluetoothService _bluetooth;
        public SessionSwitchClass sessionSwitchClass;

        public bool isautolock;
        public bool isautounlock;
        public bool manuallock = true;
        public bool manualunlock;
        public bool lockWhenSeen;
        public int bletype;
        public int rssiyuzhi = -70;
        public int hysteresisDb = 8;
        public int presenceTimeout = 8;
        public bool requireAllDevices;
        public bool useLocalUnlock = true;
        public bool enableClassicProbe = true;
        public bool usePhoneLinkBle;
        public int actionWarnSeconds = 10;
        public bool lockOnlyWhenIdle = true;
        public int idleLockSeconds = 30;

        public Action<string, bool> UpdategRssi;
        public Action<string, short, bool, string> UpdateDevicePresence;

        private readonly List<BoundDevice> _bound = new List<BoundDevice>();
        private readonly Dictionary<string, bool> _inRangeByAddress = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _deviceWarmupUntil = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private const int DeviceEnableWarmupSeconds = 10;
        private CancellationTokenSource _monitorCancellation;
        private CancellationTokenSource _unlockRequestCancellation;
        private Task _unlockWorker = Task.CompletedTask;
        private CancellationTokenSource _unlockTestCancellation;
        private Task _unlockTestWorker = Task.CompletedTask;
        private bool _ownsScan;

        private int locktimecount;
        private bool isunlockfail;
        private readonly object lockLock = new object();

        private TimeSpan LockDelayTime = TimeSpan.FromSeconds(15);
        private TimeSpan UnlockDelayTime = TimeSpan.FromSeconds(3);
        private TimeSpan LockCooldown = TimeSpan.FromSeconds(20);
        private TimeSpan UnlockCooldown = TimeSpan.FromSeconds(8);

        public int lockDelay
        {
            get => (int)LockDelayTime.TotalSeconds;
            set => LockDelayTime = TimeSpan.FromSeconds(value >= 0 ? value : 15);
        }

        public int unlockDelay
        {
            get => (int)UnlockDelayTime.TotalSeconds;
            set => UnlockDelayTime = TimeSpan.FromSeconds(value >= 0 ? value : 3);
        }

        private const long NoTimestamp = long.MinValue;
        private readonly Func<long> _getTimestamp;
        private long lastLockTime = NoTimestamp;
        private long lastUnLockTime = NoTimestamp;
        private long? _deviceLeftTime;
        private long? _deviceEnteredTime;
        private long _lastTickLog = NoTimestamp;
        private bool _combinedInRange;
        private volatile bool _unlockTestRunning;
        private volatile int _unlockTestVersion;
        private long _lastSoftwareLockTime = NoTimestamp;
        private long _suppressLockUntil = NoTimestamp;
        private enum PendingKind { None, Lock, Unlock }
        private PendingKind _pending = PendingKind.None;
        private long _pendingUntil = NoTimestamp;
        private bool _userCancelledLock;
        private bool _userCancelledUnlock;
        private bool _seenNearbyAfterManualUnlock;
        // Toast state belongs to the UI thread. UI callbacks only post a cancellation
        // token; only the monitor executes actions after checking current presence.
        private ActionToast _actionToast;
        private int _pendingVersion;
        private int _cancelVersion;
        private int _completedToastVersion;
        public Action<bool> UnlockTestFinished;

        public UnlockManager() : this(Stopwatch.GetTimestamp) { }

        internal UnlockManager(Func<long> getTimestamp)
        {
            _getTimestamp = getTimestamp;
        }

        private static double ElapsedSeconds(long previous, long now) => previous == NoTimestamp
            ? double.PositiveInfinity : (now - (double)previous) / Stopwatch.Frequency;

        public static bool IsValidBluetoothAddress(string address)
        {
            return !string.IsNullOrEmpty(address) &&
                   System.Text.RegularExpressions.Regex.IsMatch(address, @"^([0-9A-Fa-f]{2}[:-]?){5}[0-9A-Fa-f]{2}$");
        }

        public void SetBoundDevices(IEnumerable<BoundDevice> devices)
        {
            lock (lockLock)
            {
                CancelUnlockRequest();
                DismissPending();
                var previous = new Dictionary<string, bool>(_inRangeByAddress, StringComparer.OrdinalIgnoreCase);
                var previouslyEnabled = new HashSet<string>(
                    _bound.Where(x => x.Enabled).Select(x => x.Address),
                    StringComparer.OrdinalIgnoreCase);
                var now = _getTimestamp();
                _bound.Clear();
                _inRangeByAddress.Clear();
                var activeEnabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (devices != null)
                {
                    foreach (var d in devices)
                    {
                        if (d == null || string.IsNullOrWhiteSpace(d.Address)) continue;
                        d.Address = BluetoothDiscover.NormalizeAddress(d.Address) ?? d.Address;
                        _bound.Add(d);
                        if (d.Enabled)
                        {
                            activeEnabled.Add(d.Address);
                            if (previouslyEnabled.Contains(d.Address) && previous.TryGetValue(d.Address, out var wasInRange))
                                _inRangeByAddress[d.Address] = wasInRange;
                            else if (_bluetooth != null)
                                _deviceWarmupUntil[d.Address] = now + DeviceEnableWarmupSeconds * Stopwatch.Frequency;
                        }
                    }
                }
                foreach (var key in _deviceWarmupUntil.Keys.ToList())
                {
                    if (!activeEnabled.Contains(key))
                        _deviceWarmupUntil.Remove(key);
                }

                bletype = ResolveScanType();
                if (_bluetooth != null)
                {
                    _bluetooth.BluetoothType = bletype;
                    _bluetooth.ConfigureDeviceKeys(_bound);
                    _bluetooth.ConfigurePresenceOptions(enableClassicProbe, usePhoneLinkBle);
                    _bluetooth.PinAddresses(_bound.Where(x => x.Enabled).Select(x => x.Address));
                }
                LogHelper.WriteLine($"绑定设备 {_bound.Count} 台，扫描模式 {bletype}");
            }
        }

        public void setunlockaddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return;
            SetBoundDevices(new[]
            {
                new BoundDevice { Address = address, Enabled = true, BluetoothType = bletype == 1 ? 1 : 2 }
            });
        }

        public void Start()
        {
            if (_monitorCancellation != null) return;
            sessionSwitchClass = new SessionSwitchClass();
            try
            {
                bletype = ResolveScanType();
                _bluetooth = UnlockServer.Services.BluetoothService.Shared;
                _bluetooth.BluetoothType = bletype;
                _bluetooth.ConfigureDeviceKeys(_bound);
                _bluetooth.ConfigurePresenceOptions(enableClassicProbe, usePhoneLinkBle);
                _bluetooth.PinAddresses(_bound.Where(x => x.Enabled).Select(x => x.Address));
                sessionSwitchClass.SessionLockAction = () =>
                {
                    lock (lockLock)
                    {
                        _deviceEnteredTime = null;
                        _userCancelledUnlock = false;
                        DismissPending();
                    }
                    LocalUnlock.ClearUnlockHint();
                    _bluetooth?.NotifySessionLocked();
                };
                sessionSwitchClass.SessionUnlockAction = () =>
                {
                    lock (lockLock)
                    {
                        _seenNearbyAfterManualUnlock = false;
                        DismissPending();
                        HandleUserUnlockAfterSoftwareLock();
                    }
                    _bluetooth?.NotifySessionUnlocked();
                };

                sessionSwitchClass.SessionConnectionChangedAction = () =>
                {
                    // 连接切换后重建扫描，避免依赖某次遗漏的锁定/解锁事件。
                    Task.Run(() => _bluetooth?.RestartWatchers("session connection changed"));
                };

                var radio = BluetoothRadio.Default;
                if (radio == null)
                {
                    sessionSwitchClass.Close();
                    throw new InvalidOperationException("没有找到本机蓝牙设备！");
                }

                _bluetooth.AddScanUser();
                _ownsScan = true;
                var cancellation = new CancellationTokenSource();
                _monitorCancellation = cancellation;
                var token = cancellation.Token;
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                        while (!token.IsCancellationRequested)
                        {
                            lock (lockLock)
                            {
                                if (token.IsCancellationRequested) break;
                                try { Tick(); }
                                catch (Exception ex) { LogHelper.WriteLine($"监控循环错误: {ex.Message}"); }
                            }
                            await Task.Delay(1000, token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                    finally { cancellation.Dispose(); }
                });

                LogHelper.WriteLine("解锁监控已启动");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"启动蓝牙监控失败: {ex.Message}");
                Stop();
                throw;
            }
        }

        public void Stop()
        {
            lock (lockLock)
                StopCore();
        }

        public Task StopAndDrainAsync()
        {
            lock (lockLock)
            {
                StopCore();
                return Task.WhenAll(_unlockWorker, _unlockTestWorker);
            }
        }

        private void StopCore()
        {
            _monitorCancellation?.Cancel();
            _monitorCancellation = null;
            CancelUnlockRequest();
            _unlockTestVersion++;
            _unlockTestCancellation?.Cancel();
            DismissPending();
            _deviceWarmupUntil.Clear();
            sessionSwitchClass?.Close();
            if (_ownsScan)
            {
                _ownsScan = false;
                _bluetooth?.RemoveScanUser();
            }
            LogHelper.WriteLine("解锁监控已停止");
        }

        public void ApplyRuntimeSettings(int threshold, int hysteresis, int timeout, int lockSec, int unlockSec,
            int warnSec, bool autoLock, bool autoUnlock, bool manualLock, bool manualUnlock, bool requireAll, bool localUnlock,
            bool onlyIdle, int idleSec, bool relockWhenSeen, bool classicProbe = true, bool phoneLinkBle = false)
        {
            lock (lockLock)
            {
                CancelUnlockRequest();
                DismissPending();
                rssiyuzhi = threshold;
                hysteresisDb = hysteresis < 0 ? 0 : hysteresis;
                presenceTimeout = timeout;
                lockDelay = lockSec;
                unlockDelay = unlockSec;
                actionWarnSeconds = warnSec < 0 ? 0 : warnSec;
                isautolock = autoLock;
                isautounlock = autoUnlock;
                manuallock = manualLock;
                manualunlock = manualUnlock;
                lockWhenSeen = relockWhenSeen;
                requireAllDevices = requireAll;
                useLocalUnlock = localUnlock;
                lockOnlyWhenIdle = onlyIdle;
                idleLockSeconds = idleSec < 1 ? 1 : idleSec;
                enableClassicProbe = classicProbe;
                usePhoneLinkBle = phoneLinkBle;
                _bluetooth?.ConfigurePresenceOptions(enableClassicProbe, usePhoneLinkBle);
            }
        }

        private int ResolveScanType()
        {
            var enabled = _bound.Where(d => d.Enabled).ToList();
            if (enabled.Count == 0) return 0;
            bool hasClassic = enabled.Any(d => d.BluetoothType == 1);
            // 配置了 BLE RPA IRK 的经典设备或开启 Phone Link BLE 识别时，需要同时监听 BLE 与经典链路
            bool hasBle = usePhoneLinkBle || enabled.Any(d => d.BluetoothType != 1 || d.HasIrk);
            if (hasClassic && hasBle) return 0;
            return hasClassic ? 1 : 2;
        }

        private void OnRssiUpdatedHandler(string address, short rssi, bool isRealRssi)
        {
            var text = isRealRssi && rssi > -100 ? $"{rssi} dBm" : (rssi > -100 ? "在范围内" : "不在范围");
            UpdateDevicePresence?.Invoke(address, rssi, rssi > -100, text);
        }

        private void OnDeviceStatusChangedHandler(string address, bool isInRange)
        {
            LogHelper.WriteLine($"设备 {address} 观测状态: {(isInRange ? "在范围内" : "不在范围内")}");
        }

        private void Tick()
        {
            lock (lockLock)
            {
                var enabled = _bound.Where(d => d.Enabled).ToList();
                if (enabled.Count == 0)
                {
                    DismissPending();
                    UpdategRssi?.Invoke("暂无已启用设备", false);
                    if (LocalUnlock.ConsumeUnlockNow(out var emptySession, out var unboundClick))
                        LocalUnlock.WriteUnlockHint("away", emptySession, unboundClick);
                    return;
                }
                bool islocked = (sessionSwitchClass != null && sessionSwitchClass.IsLocked)
                    || WanClient.IsSessionLocked();
                if (!islocked) isunlockfail = false;
                if (_bluetooth == null) return;

                var snapshot = _bluetooth.GetDevices();
                var now = DateTime.Now;
                var timestamp = _getTimestamp();
                bool scanHealthy = !_bluetooth.LooksLikeScanStall();
                int scanSilence = _bluetooth.ScanSilenceSeconds;
                int inRangeCount = 0;
                int freshInRangeCount = 0;
                short bestRssi = -100;
                bool anyDeviceWarmingUp = false;

                foreach (var bound in enabled)
                {
                    var found = snapshot.FirstOrDefault(p =>
                        p.Address.Equals(bound.Address, StringComparison.OrdinalIgnoreCase));

                    bool inRange;
                    short rssi = -100;
                    string status;
                    bool connected = _bluetooth.IsAddressConnected(bound.Address);
                    bool transientProbeAcl = connected && _bluetooth.IsTransientProbeConnection(bound.Address);
                    bool phoneLinkConnected = !connected && usePhoneLinkBle && _bluetooth.IsPhoneLinkConnected(bound.Name);
                    bool hasRecentSignal = found != null && found.HasRecentSignal(now, presenceTimeout);
                    bool classicProbeHere = (!connected || transientProbeAcl) && !phoneLinkConnected && !hasRecentSignal &&
                        enableClassicProbe && bound.BluetoothType == 1 && !(bound.RequireLidOpen && bound.HasIrk) &&
                        _bluetooth.IsClassicProbeReachable(bound.Address, presenceTimeout);
                    bool freshHere = false;
                    bool deviceWarmingUp = false;
                    if (_deviceWarmupUntil.TryGetValue(bound.Address, out var warmupUntil))
                    {
                        if (timestamp < warmupUntil)
                            deviceWarmingUp = true;
                        else
                            _deviceWarmupUntil.Remove(bound.Address);
                    }

                    if (hasRecentSignal)
                        rssi = found.Rssi;

                    if ((connected && !transientProbeAcl) || phoneLinkConnected)
                    {
                        _deviceWarmupUntil.Remove(bound.Address);
                        inRange = true;
                        freshHere = true;
                        if (phoneLinkConnected)
                        {
                            status = "已连接 · 手机连接";
                        }
                        else
                        {
                            var hint = found != null && found.IsAirPodsAdvert && !string.IsNullOrEmpty(found.ProximityHint)
                                ? $" · {found.ProximityHint}"
                                : "";
                            status = rssi > -100 ? $"{rssi} dBm · 已连接{hint}" : $"已连接{hint}";
                        }
                    }
                    else if (hasRecentSignal)
                    {
                        _deviceWarmupUntil.Remove(bound.Address);
                        if (bound.RequireLidOpen && found.IsAirPodsAdvert &&
                            (found.InClosedCase || found.LidOpen == false))
                        {
                            inRange = false;
                            freshHere = false;
                            status = "盒盖已合";
                        }
                        else
                        {
                            _inRangeByAddress.TryGetValue(bound.Address, out var previous);
                            inRange = rssi > -100 && ApplyHysteresis(bound.Address, rssi, previous);
                            freshHere = inRange;
                            var hint = found.IsAirPodsAdvert && !string.IsNullOrEmpty(found.ProximityHint)
                                ? $" · {found.ProximityHint}"
                                : "";
                            status = $"{rssi} dBm{hint}";
                        }
                    }
                    else if (classicProbeHere || transientProbeAcl)
                    {
                        _deviceWarmupUntil.Remove(bound.Address);
                        inRange = true;
                        freshHere = true;
                        status = "在附近 · 主动探测";
                    }
                    else
                    {
                        if (deviceWarmingUp)
                            anyDeviceWarmingUp = true;
                        inRange = !islocked && !scanHealthy &&
                            _inRangeByAddress.TryGetValue(bound.Address, out var previous) && previous;
                        if (!scanHealthy || _bluetooth.IsScanWarmingUp || deviceWarmingUp)
                            status = "正在寻找";
                        else if (found != null && found.IsAirPodsAdvert && (found.InClosedCase || found.LidOpen == false))
                            status = "盒盖已合";
                        else
                            status = found == null || found.LastSeen == DateTime.MinValue ? "不在附近" : "已离开";
                    }

                    _inRangeByAddress[bound.Address] = inRange;
                    if (inRange) inRangeCount++;
                    if (freshHere)
                    {
                        freshInRangeCount++;
                        if (rssi > bestRssi) bestRssi = rssi;
                    }

                    UpdateDevicePresence?.Invoke(bound.Address, rssi, freshHere, status);
                }

                bool isInRange = requireAllDevices ? inRangeCount == enabled.Count : inRangeCount > 0;
                bool freshInRange = requireAllDevices ? freshInRangeCount == enabled.Count : freshInRangeCount > 0;
                _combinedInRange = isInRange;

                var title = BuildPresenceSummary(enabled, freshInRangeCount, bestRssi, freshInRange, scanHealthy,
                    _bluetooth.IsScanWarmingUp || anyDeviceWarmingUp);
                UpdategRssi?.Invoke(title, freshInRange);

                var shouldLog = ElapsedSeconds(_lastTickLog, timestamp) >= 15;
                if (shouldLog)
                {
                    _lastTickLog = timestamp;
                    LogHelper.WriteLine(scanHealthy
                        ? $"监控: {inRangeCount}/{enabled.Count} 在范围内"
                        : $"监控: 扫描暂无广播 {scanSilence}s，保持上次状态 {inRangeCount}/{enabled.Count}");
                }

                if (_unlockTestRunning)
                    return;

                if (LocalUnlock.ConsumeUnlockNow(out var targetSession, out var clickId))
                {
                    HandleClickUnlock(targetSession, clickId, freshInRange);
                    return;
                }

                if (_unlockRequestCancellation != null)
                {
                    if (!freshInRange)
                        CancelUnlockRequest();
                    return;
                }

                if (isunlockfail)
                {
                    locktimecount++;
                    if (locktimecount < 30) return;
                    isunlockfail = false;
                    locktimecount = 0;
                }

                if (_pending != PendingKind.None &&
                    Volatile.Read(ref _cancelVersion) == Volatile.Read(ref _pendingVersion))
                {
                    UserCancelPending();
                    return;
                }
                if (!isautolock && !isautounlock)
                {
                    DismissPending();
                    return;
                }

                if (LocalUnlock.ConsumeUnlockCancel())
                {
                    if (_pending == PendingKind.Unlock)
                    {
                        UserCancelPending();
                        return;
                    }
                }

                if (isInRange)
                {
                    if (!islocked && freshInRange && sessionSwitchClass != null && !sessionSwitchClass.isUnlockBySoft)
                        _seenNearbyAfterManualUnlock = true;
                    _deviceLeftTime = null;
                    _userCancelledLock = false;
                    if (_pending == PendingKind.Lock)
                        DismissPending();
                    if (_deviceEnteredTime == null)
                    {
                        _deviceEnteredTime = timestamp;
                        LogHelper.WriteLine("设备进入范围，开始解锁计时");
                    }

                    if (islocked && isautounlock && freshInRange)
                    {
                        if (manuallock && !sessionSwitchClass.isLockBySoft)
                        {
                            if (shouldLog) LogHelper.WriteLine("当前为人工锁定，已设置不干预");
                            return;
                        }

                        if (_userCancelledUnlock)
                        {
                            if (shouldLog) LogHelper.WriteLine("用户已取消本次解锁");
                            return;
                        }

                        var timeInRange = ElapsedSeconds(_deviceEnteredTime.Value, timestamp);
                        if (timeInRange >= UnlockDelayTime.TotalSeconds &&
                            ElapsedSeconds(lastUnLockTime, timestamp) >= UnlockCooldown.TotalSeconds)
                        {
                            RequestAction(PendingKind.Unlock);
                        }
                    }
                    else if (_pending == PendingKind.Unlock)
                    {
                        DismissPending();
                    }
                }
                else if (!scanHealthy || anyDeviceWarmingUp)
                {
                    DismissPending();
                    if (shouldLog)
                        LogHelper.WriteLine(anyDeviceWarmingUp
                            ? "新启用设备正在初次探测，暂不按离开处理"
                            : "蓝牙扫描中断，暂不按离开处理");
                }
                else
                {
                    _deviceEnteredTime = null;
                    _userCancelledUnlock = false;
                    if (_pending == PendingKind.Unlock)
                        DismissPending();
                    if (_deviceLeftTime == null)
                    {
                        _deviceLeftTime = timestamp;
                        LogHelper.WriteLine("设备离开范围，开始锁定计时");
                    }

                    if (!islocked && isautolock)
                    {
                        if (timestamp < _suppressLockUntil)
                        {
                            if (shouldLog) LogHelper.WriteLine("自动锁屏冷却中，暂不锁屏");
                            return;
                        }

                        if (!sessionSwitchClass.isUnlockBySoft && manualunlock &&
                            !(lockWhenSeen && _seenNearbyAfterManualUnlock))
                        {
                            if (shouldLog) LogHelper.WriteLine("当前为人工解锁，已设置不干预");
                            return;
                        }

                        if (_userCancelledLock)
                        {
                            if (shouldLog) LogHelper.WriteLine("用户已取消本次锁屏");
                            return;
                        }

                        if (lockOnlyWhenIdle && GetIdleSeconds() < idleLockSeconds)
                        {
                            if (_pending == PendingKind.Lock)
                                DismissPending();
                            if (shouldLog) LogHelper.WriteLine("电脑仍在使用，暂不锁屏");
                            return;
                        }

                        var timeOutOfRange = ElapsedSeconds(_deviceLeftTime.Value, timestamp);
                        if (timeOutOfRange >= LockDelayTime.TotalSeconds &&
                            ElapsedSeconds(lastLockTime, timestamp) >= LockCooldown.TotalSeconds)
                        {
                            RequestAction(PendingKind.Lock);
                        }
                    }
                    else if (_pending == PendingKind.Lock)
                    {
                        DismissPending();
                    }
                }
            }
        }

        private static string BuildPresenceSummary(List<BoundDevice> enabled, int inRangeCount, short bestRssi,
            bool isInRange, bool scanHealthy, bool isWarmingUp)
        {
            if (!scanHealthy && !isInRange)
                return "正在重新寻找设备";
            if (isWarmingUp && !isInRange)
            {
                if (enabled.Count == 1)
                {
                    var name = string.IsNullOrWhiteSpace(enabled[0].DisplayName) ? "设备" : enabled[0].DisplayName;
                    return $"正在寻找 {name}";
                }
                return "正在寻找设备";
            }

            if (enabled.Count == 1)
            {
                var name = string.IsNullOrWhiteSpace(enabled[0].DisplayName) ? "设备" : enabled[0].DisplayName;
                if (isInRange)
                    return bestRssi > -100 ? $"{name} 在附近  ·  {bestRssi} dBm" : $"{name} 在附近";
                return $"{name} 不在附近";
            }

            if (isInRange)
                return bestRssi > -100
                    ? $"{inRangeCount}/{enabled.Count} 台在附近  ·  {bestRssi} dBm"
                    : $"{inRangeCount}/{enabled.Count} 台在附近";
            return "设备不在附近";
        }

        private bool ApplyHysteresis(string address, short rssi, bool previous)
        {
            var half = Math.Max(0, hysteresisDb) / 2;
            if (!_inRangeByAddress.ContainsKey(address))
                return rssi >= rssiyuzhi;
            if (previous) return rssi >= rssiyuzhi - half;
            return rssi >= rssiyuzhi + half;
        }

        private void HandleClickUnlock(uint targetSession, Guid clickId, bool deviceHere)
        {
            // 点击来自物理控制台锁屏，与后台所在 RDP 会话是否锁定无关。
            if (!deviceHere)
            {
                CancelUnlockRequest();
                if (_pending == PendingKind.Unlock)
                    DismissPending();
                LogHelper.WriteLine("点击解锁：设备不在旁边");
                LocalUnlock.WriteUnlockHint("away", targetSession, clickId);
                return;
            }

            LogHelper.WriteLine($"点击解锁：目标会话 {targetSession}，设备在旁边");
            _userCancelledUnlock = false;
            DismissPending();
            StartUnlockRequest(targetSession, clickId);
        }

        private void HandleUserUnlockAfterSoftwareLock()
        {
            if (sessionSwitchClass == null || sessionSwitchClass.isUnlockBySoft)
                return;
            var now = _getTimestamp();
            if (ElapsedSeconds(_lastSoftwareLockTime, now) > 20)
                return;

            _suppressLockUntil = now + 180 * Stopwatch.Frequency;
            LogHelper.WriteLine("用户立即解锁，暂停自动锁屏 3 分钟");
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                ToastService.Show("已暂停自动锁屏 3 分钟")));
        }

        public void MarkSoftwareLock()
        {
            _lastSoftwareLockTime = lastLockTime = _getTimestamp();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint Size;
            public uint Time;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LastInputInfo plii);

        private static int GetIdleSeconds()
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf(typeof(LastInputInfo)) };
            if (!GetLastInputInfo(ref info))
                return 0;
            var idle = unchecked(Environment.TickCount - (int)info.Time);
            return idle < 0 ? 0 : idle / 1000;
        }

        private void RequestAction(PendingKind kind)
        {
            var now = _getTimestamp();
            if (_pending == kind)
            {
                var finished = _pendingUntil == NoTimestamp
                    ? Volatile.Read(ref _completedToastVersion) == Volatile.Read(ref _pendingVersion)
                    : now >= _pendingUntil;
                if (finished) ExecutePending(kind);
                return;
            }
            if (_pending != PendingKind.None)
                DismissPending();

            if (actionWarnSeconds <= 0)
            {
                ExecuteAction(kind);
                return;
            }

            _pending = kind;
            var version = Interlocked.Increment(ref _pendingVersion);
            var warningSeconds = actionWarnSeconds;
            var title = kind == PendingKind.Lock ? "即将锁屏" : "即将解锁";
            LogHelper.WriteLine($"{title}，{warningSeconds} 秒内可取消");

            bool locked = (sessionSwitchClass != null && sessionSwitchClass.IsLocked)
                || WanClient.IsSessionLocked();
            if (kind == PendingKind.Unlock)
                LocalUnlock.WriteUnlockWarn(warningSeconds);

            if (kind == PendingKind.Unlock && locked)
            {
                _pendingUntil = now + warningSeconds * Stopwatch.Frequency;
                return;
            }

            // A desktop warning can be queued or delayed by the dispatcher. Only the
            // toast can acknowledge that the user had the full cancellation window.
            _pendingUntil = NoTimestamp;
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (Volatile.Read(ref _pendingVersion) != version) return;
                void Cancel() => Interlocked.Exchange(ref _cancelVersion, version);
                try
                {
                    _actionToast?.Dismiss();
                    _actionToast = ToastService.ShowAction(
                        title, "点击这条提示可取消本次操作", warningSeconds, Cancel,
                        () => Interlocked.Exchange(ref _completedToastVersion, version));
                    if (_actionToast == ActionToast.Empty) Cancel();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"显示锁屏或解锁提示失败: {ex.Message}");
                    Cancel();
                }
            }));
        }

        private void ExecutePending(PendingKind kind)
        {
            if (_pending != kind) return;
            DismissPending();
            ExecuteAction(kind);
        }

        private void ExecuteAction(PendingKind kind)
        {
            if (kind == PendingKind.Lock)
            {
                LogHelper.WriteLine("执行锁屏");
                if (sessionSwitchClass != null)
                {
                    sessionSwitchClass.dolocking = true;
                    sessionSwitchClass.isLockBySoft = true;
                }
                DoLock();
            }
            else if (kind == PendingKind.Unlock)
            {
                LogHelper.WriteLine("执行解锁");
                StartUnlockRequest();
            }
        }

        private void UserCancelPending()
        {
            if (_pending == PendingKind.None) return;
            var kind = _pending;
            DismissPending();
            if (kind == PendingKind.Lock)
            {
                _userCancelledLock = true;
                lastLockTime = _getTimestamp();
                LogHelper.WriteLine("用户取消本次锁屏");
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                    ToastService.Show("已取消本次锁屏")));
            }
            else
            {
                _userCancelledUnlock = true;
                lastUnLockTime = _getTimestamp();
                LogHelper.WriteLine("用户取消本次解锁");
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                    ToastService.Show("已取消本次解锁")));
            }
        }

        private void DismissPending()
        {
            if (_pending == PendingKind.None) return;
            _pending = PendingKind.None;
            _pendingUntil = NoTimestamp;
            var version = Interlocked.Increment(ref _pendingVersion);
            LocalUnlock.ClearUnlockWarn();
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (Volatile.Read(ref _pendingVersion) != version) return;
                _actionToast?.Dismiss();
                _actionToast = null;
            }));
        }

        private bool DoLock()
        {
            if (WanClient.LockPc())
            {
                MarkSoftwareLock();
                LogHelper.WriteLine("已请求锁屏");
                return true;
            }
            lastLockTime = _getTimestamp();
            if (sessionSwitchClass != null)
                sessionSwitchClass.dolocking = false;
            return false;
        }

        private static bool Unlock(uint? targetSession, bool preferLocal, CancellationToken cancellation)
        {
            if (cancellation.IsCancellationRequested) return false;
            if (preferLocal && LocalUnlock.CanUnlock())
            {
                var local = LocalUnlock.RequestUnlock(targetSession, cancellation);
                LogHelper.WriteLine($"本机解锁结果: {local}");
                if (local) return true;
            }

            // 旧远程服务不支持会话寻址，显式本机点击不能回退并解开错误会话。
            if (targetSession.HasValue || cancellation.IsCancellationRequested) return false;
            if (!WanClient.isConfigVal())
            {
                LogHelper.WriteLine("无法解锁：请先启用本机解锁，或配置远程解锁服务");
                return false;
            }

            var remote = WanClient.UnlockPc(cancellation);
            LogHelper.WriteLine($"远程解锁结果: {remote}");
            return remote;
        }

        private void StartUnlockRequest(uint? targetSession = null, Guid clickId = default)
        {
            CancelUnlockRequest();
            lastUnLockTime = _getTimestamp();
            _deviceEnteredTime = null;
            if (sessionSwitchClass != null)
            {
                sessionSwitchClass.dounlocking = true;
            }

            var previous = _unlockWorker;
            var preferLocal = useLocalUnlock;
            var request = new CancellationTokenSource();
            _unlockRequestCancellation = request;
            _unlockWorker = Task.Run(async () =>
            {
                using (request)
                {
                    bool ok = false;
                    try
                    {
                        // A retry must let the previous worker withdraw its request and close the session file lock.
                        await previous.ConfigureAwait(false);
                        ok = Unlock(targetSession, preferLocal, request.Token);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLine($"解锁请求失败: {ex.Message}");
                    }
                    finally
                    {
                        lock (lockLock)
                        {
                            if (ReferenceEquals(_unlockRequestCancellation, request))
                            {
                                _unlockRequestCancellation = null;
                                if (!ok && sessionSwitchClass != null)
                                    sessionSwitchClass.dounlocking = false;
                                if (targetSession.HasValue)
                                    LocalUnlock.WriteUnlockHint(ok ? "" : "fail", targetSession.Value, clickId);
                                else
                                    isunlockfail = !ok;
                            }
                        }
                    }
                }
            });
        }

        private void CancelUnlockRequest()
        {
            var request = _unlockRequestCancellation;
            if (request == null) return;
            _unlockRequestCancellation = null;
            if (sessionSwitchClass != null)
                sessionSwitchClass.dounlocking = false;
            request.Cancel();
        }

        public bool BeginUnlockTest(int delaySeconds, out string error)
        {
            lock (lockLock)
            {
                error = null;
                if (_unlockTestRunning)
                {
                    error = "已有解锁测试在进行。";
                    return false;
                }

                if (!LocalUnlock.CanUnlock() && !WanClient.isConfigVal())
                {
                    error = "请先启用本机解锁，或配置远程解锁服务。";
                    return false;
                }

                if (WanClient.QueryCurrentSessionLocked() != false)
                {
                    error = "无法确认当前会话处于已解锁状态，请在桌面上重试。";
                    return false;
                }

                var session = sessionSwitchClass ?? (sessionSwitchClass = new SessionSwitchClass());
                CancelUnlockRequest();
                DismissPending();
                var previous = _unlockWorker;
                var request = new CancellationTokenSource();
                _unlockTestCancellation = request;
                _unlockTestRunning = true;
                var version = ++_unlockTestVersion;
                var wait = delaySeconds > 0 ? delaySeconds : 5;
                var completed = UnlockTestFinished;
                _unlockTestWorker = Task.Run(() => RunUnlockTestAsync(session, previous, wait, request, version, completed));
                return true;
            }
        }

        private async Task RunUnlockTestAsync(SessionSwitchClass session, Task previousUnlock,
            int delaySeconds, CancellationTokenSource request, int version, Action<bool> completed)
        {
            using (request)
            {
                var cancellation = request.Token;
                bool ok = false;
                try
                {
                    await previousUnlock.ConfigureAwait(false);
                    lock (lockLock)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (WanClient.QueryCurrentSessionLocked() != false)
                        {
                            LogHelper.WriteLine("解锁测试中止：开始前无法确认会话已解锁。");
                            return;
                        }
                        session.dolocking = true;
                        session.isLockBySoft = true;
                        if (!DoLock()) return;
                    }

                    if (!await WaitForSessionStateAsync(true, cancellation).ConfigureAwait(false))
                    {
                        LogHelper.WriteLine("解锁测试中止：Windows 未确认锁屏。");
                        return;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellation).ConfigureAwait(false);
                    lock (lockLock)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (WanClient.QueryCurrentSessionLocked() != true)
                        {
                            LogHelper.WriteLine("解锁测试中止：测试解锁前无法确认会话仍处于锁定状态。");
                            return;
                        }
                        session.dounlocking = true;
                        lastUnLockTime = _getTimestamp();
                        _deviceEnteredTime = null;
                    }
                    ok = Unlock(null, true, cancellation) &&
                        await WaitForSessionStateAsync(false, cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"解锁测试失败: {ex.Message}");
                }
                finally
                {
                    lock (lockLock)
                    {
                        if (!ok)
                        {
                            session.dolocking = false;
                            session.dounlocking = false;
                        }
                        _unlockTestCancellation = null;
                        _unlockTestRunning = false;
                    }

                    if (!cancellation.IsCancellationRequested && completed != null)
                    {
                        LogHelper.WriteLine($"解锁测试结果: {ok}");
                        void PublishResult()
                        {
                            if (version == _unlockTestVersion)
                                completed(ok);
                        }

                        var dispatcher = Application.Current?.Dispatcher;
                        if (dispatcher != null && !dispatcher.CheckAccess())
                            _ = dispatcher.BeginInvoke(new Action(PublishResult));
                        else
                            PublishResult();
                    }
                }
            }
        }

        private static async Task<bool> WaitForSessionStateAsync(bool locked, CancellationToken cancellation)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                cancellation.ThrowIfCancellationRequested();
                if (WanClient.QueryCurrentSessionLocked() == locked) return true;
                await Task.Delay(100, cancellation).ConfigureAwait(false);
            }
            return false;
        }
    }
}
