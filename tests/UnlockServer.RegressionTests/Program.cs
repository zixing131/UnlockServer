using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnlockServer;
using UnlockServer.Models;
using UnlockServer.Services;
using UnlockServer.ViewModels;
using UnlockServer.Views;
using System.Windows;

class Program
{
    const string Address = "AA:BB:CC:DD:EE:FF";
    static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Set(object obj, string name, object value) => obj.GetType().GetField(name, Private).SetValue(obj, value);
    static object Get(object obj, string name) => obj.GetType().GetField(name, Private).GetValue(obj);
    static void Call(object obj, string name) => obj.GetType().GetMethod(name, Private).Invoke(obj, null);
    static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Tick(UnlockManager manager) => Call(manager, "Tick");
    static void FinishUnlock(UnlockManager manager) =>
        Assert(((Task)Get(manager, "_unlockWorker")).Wait(3000), "unlock worker did not finish");
    static long SecondsAgo(int seconds) => Stopwatch.GetTimestamp() - seconds * Stopwatch.Frequency;
    static void Reset()
    {
        Application.Current.Dispatcher.Drain();
        Application.Current.Dispatcher.HasAccess = true;
        BluetoothService.Shared.Devices.Clear();
        BluetoothService.Shared.Stall = false;
        BluetoothService.Shared.ClassicProbeReachable = false;
        BluetoothService.Shared.PhoneLinkConnected = false;
        BluetoothService.Shared.Users = 0;
        BluetoothService.Shared.BluetoothType = 2;
        WanClient.Locks = WanClient.Unlocks = 0;
        WanClient.RemoteUnlock = null;
        WanClient.LockRequest = null;
        WanClient.SessionLocked = false;
        ToastService.Last = null;
        LocalUnlock.ClickUnlock = LocalUnlock.Available = false;
        LocalUnlock.UnlockResult = true;
        LocalUnlock.Requests = 0;
        LocalUnlock.LocalRequest = null;
        LocalUnlock.Hint = null;
        LocalUnlock.ClickId = Guid.NewGuid();
        LocalUnlock.HintClickId = null;
        LocalUnlock.RequestedSession = LocalUnlock.HintSession = null;
    }
    static UnlockManager Manager(Func<long> clock = null)
    {
        clock = clock ?? Stopwatch.GetTimestamp;
        var manager = new UnlockManager(clock) { isautolock = true, lockOnlyWhenIdle = false, actionWarnSeconds = 10,
            sessionSwitchClass = new SessionSwitchClass(), manuallock = false };
        manager.SetBoundDevices(new[] { new BoundDevice { Address = Address } });
        Set(manager, "_bluetooth", BluetoothService.Shared);
        Set(manager, "_deviceLeftTime", clock() - 240 * Stopwatch.Frequency);
        return manager;
    }
    static void Nearby()
    {
        BluetoothService.Shared.Devices.Add(new BluetoothDeviceModel { Address = Address, Name = "Watch",
            Type = "BLE", Rssi = -50, LastSeen = DateTime.Now });
    }
    static void Test(string name, Action test)
    {
        Reset(); test(); Console.WriteLine("PASS " + name);
    }
    static void WithChannels(Action<SessionUnlockChannel, SessionUnlockChannel> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), "unlock-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { test(new SessionUnlockChannel(dir, 7), new SessionUnlockChannel(dir, 3)); }
        finally { Directory.Delete(dir, true); }
    }

    static void Main()
    {
        Test("automatic lock waits for the desktop warning through a UI stall", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "Lock" && WanClient.Locks == 0,
                "automatic lock did not start a countdown");
            now += 60 * Stopwatch.Frequency;
            Tick(manager);
            Assert(WanClient.Locks == 0 && ToastService.Last == null, "a queued warning was skipped");
            Application.Current.Dispatcher.Drain();
            Assert(ToastService.Last != null, "the queued warning was not shown after the UI resumed");
            now += 60 * Stopwatch.Frequency;
            Tick(manager);
            Assert(WanClient.Locks == 0, "a visible warning was skipped while its timer was stalled");
            ToastService.Last.Timeout();
            Assert(WanClient.Locks == 0, "warning completion must not lock on the UI thread");
            Tick(manager);
            Assert(WanClient.Locks == 1, "automatic lock did not execute after the warning completed");
        });
        Test("lock-screen unlock keeps its monotonic deadline without a desktop warning", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.isautounlock = true;
            manager.sessionSwitchClass.IsLocked = true;
            LocalUnlock.Available = true;
            Nearby();
            Set(manager, "_deviceEnteredTime", now - 30 * Stopwatch.Frequency);
            Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "Unlock" && ToastService.Last == null,
                "lock-screen countdown must not rely on a desktop warning");
            now += 10 * Stopwatch.Frequency - 1;
            Tick(manager);
            Assert(LocalUnlock.Requests == 0, "unlock started before the lock-screen countdown finished");
            now++;
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1, "unlock did not run when the lock-screen countdown finished");
        });
        Test("a stalled remote unlock leaves monitoring and Stop responsive", () =>
        {
            var manager = Manager();
            manager.isautounlock = true;
            manager.useLocalUnlock = false;
            manager.actionWarnSeconds = 0;
            manager.sessionSwitchClass.IsLocked = true;
            Nearby();
            Set(manager, "_deviceEnteredTime", SecondsAgo(60));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var finished = new ManualResetEventSlim();
            CancellationToken observed = default;
            WanClient.RemoteUnlock = token =>
            {
                observed = token;
                entered.Set();
                release.Wait();
                finished.Set();
                return false;
            };

            var firstPoll = Task.Run(() => Tick(manager));
            try
            {
                Assert(entered.Wait(2000) && firstPoll.Wait(1000), "monitor held its lock during remote I/O");
                int statusUpdates = 0;
                manager.UpdategRssi = (_, _) => statusUpdates++;
                Tick(manager);
                Assert(statusUpdates == 1 && WanClient.Unlocks == 1, "monitor did not report status or issued a duplicate request");
                Assert(Task.Run(manager.Stop).Wait(1000), "Stop waited for the remote service");
                Assert(observed.IsCancellationRequested &&
                    Get(manager, "_unlockRequestCancellation") == null, "Stop did not detach and cancel the remote request");
            }
            finally
            {
                release.Set();
                firstPoll.GetAwaiter().GetResult();
            }
            Assert(finished.Wait(1000), "synthetic remote call did not finish");
            FinishUnlock(manager);
        });
        Test("a stalled local request leaves monitoring and Stop responsive", () =>
        {
            var manager = Manager();
            Nearby();
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalUnlock.LocalRequest = (_, token) =>
            {
                entered.TrySetResult(token);
                release.Task.GetAwaiter().GetResult();
                return false;
            };
            var firstPoll = Task.Run(() => Tick(manager));
            try
            {
                Assert(entered.Task.Wait(2000) && firstPoll.Wait(1000), "monitor held its lock during local I/O");
                int updates = 0;
                manager.UpdategRssi = (_, _) => updates++;
                Tick(manager);
                Assert(updates == 1, "monitor did not keep updating presence");
                Assert(Task.Run(manager.Stop).Wait(1000), "Stop waited for the lock-screen component");
                Assert(entered.Task.Result.IsCancellationRequested, "Stop did not cancel the local request");
            }
            finally
            {
                release.TrySetResult(true);
                firstPoll.GetAwaiter().GetResult();
            }
            FinishUnlock(manager);
            Assert(LocalUnlock.Hint == null, "a cancelled local result changed lock-screen feedback");
        });
        Test("exit waits for the cancelled worker to withdraw its local request", () =>
        {
            WithChannels((console, _) =>
            {
                var manager = Manager();
                Nearby();
                LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var request = console.PathFor("req");
                LocalUnlock.LocalRequest = (_, token) => console.Request(() => entered.TrySetResult(true),
                    _ => release.Task.GetAwaiter().GetResult(), cancellation: token);

                Tick(manager);
                Task shutdown = null;
                try
                {
                    Assert(entered.Task.Wait(2000) && File.Exists(request), "the temporary request was not published");
                    shutdown = manager.StopAndDrainAsync();
                    Assert(!shutdown.IsCompleted, "exit finished before the worker could withdraw its request");
                }
                finally { release.TrySetResult(true); }
                Assert(shutdown.Wait(3000) && !File.Exists(request), "exit finished with a live temporary request");
            });
        });
        Test("unlock test fails when Windows accepts the lock request but never locks", () =>
        {
            var manager = Manager();
            LocalUnlock.Available = true;
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.UnlockTestFinished = ok => result.TrySetResult(ok);
            Assert(manager.BeginUnlockTest(1, out _), "unlock test failed to start");
            Assert(result.Task.Wait(7000) && !result.Task.Result && WanClient.Locks == 1 && LocalUnlock.Requests == 0,
                "unlock test proceeded without a confirmed lock");
        });
        Test("unlock test verifies the transition from locked to unlocked", () =>
        {
            var manager = Manager();
            LocalUnlock.Available = true;
            WanClient.LockRequest = () => { WanClient.SessionLocked = true; return true; };
            LocalUnlock.LocalRequest = (_, _) => { WanClient.SessionLocked = false; return true; };
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.UnlockTestFinished = ok => result.TrySetResult(ok);
            Assert(manager.BeginUnlockTest(1, out _), "unlock test failed to start");
            Assert(result.Task.Wait(4000) && result.Task.Result && LocalUnlock.Requests == 1,
                "unlock test did not confirm a real state transition in the simulated session");
        });
        Test("a remote-only unlock test dismisses any previous automatic countdown", () =>
        {
            var manager = Manager();
            Tick(manager);
            Application.Current.Dispatcher.Drain();
            var warning = ToastService.Last;
            Assert(warning != null && !warning.Dismissed, "no pending automatic countdown to dismiss");

            WanClient.LockRequest = () => { WanClient.SessionLocked = true; return true; };
            WanClient.RemoteUnlock = _ => { WanClient.SessionLocked = false; return true; };
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.UnlockTestFinished = ok => result.TrySetResult(ok);
            Assert(manager.BeginUnlockTest(1, out _), "remote-only test failed to start");
            Application.Current.Dispatcher.Drain();
            Assert(warning.Dismissed, "the previous automatic countdown survived the test");
            Assert(result.Task.Wait(4000) && result.Task.Result && LocalUnlock.Requests == 0 && WanClient.Unlocks == 1,
                "the remote-only test did not verify the simulated session transition");
        });
        Test("exit cancels an unlock test before it can send a request", () =>
        {
            var manager = Manager();
            LocalUnlock.Available = true;
            var locked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            WanClient.LockRequest = () => { WanClient.SessionLocked = true; locked.TrySetResult(true); return true; };
            bool completed = false;
            manager.UnlockTestFinished = _ => completed = true;
            Assert(manager.BeginUnlockTest(5, out _) && locked.Task.Wait(2000), "the simulated lock did not complete");
            Assert(manager.StopAndDrainAsync().Wait(2000) && LocalUnlock.Requests == 0 && !completed,
                "an unlock test kept running after exit");
        });
        Test("a queued unlock test result cannot outlive a stop or a newer test", () =>
        {
            var manager = Manager();
            var dispatcher = Application.Current.Dispatcher;
            dispatcher.HasAccess = false;
            WanClient.LockRequest = () => false;
            int staleResults = 0;
            manager.UnlockTestFinished = _ => staleResults++;
            Assert(manager.BeginUnlockTest(1, out _), "test did not start before stop");
            Assert(((Task)Get(manager, "_unlockTestWorker")).Wait(2000), "test did not queue its result before stop");
            manager.Stop();
            dispatcher.Drain();
            Assert(staleResults == 0, "a queued test result was delivered after stop");

            Assert(manager.BeginUnlockTest(1, out _), "first test did not start");
            Assert(((Task)Get(manager, "_unlockTestWorker")).Wait(2000), "first test did not queue its result");
            int currentResults = 0;
            manager.UnlockTestFinished = _ => currentResults++;
            Assert(manager.BeginUnlockTest(1, out _), "second test did not start");
            Assert(((Task)Get(manager, "_unlockTestWorker")).Wait(2000), "second test did not queue its result");
            dispatcher.Drain();
            Assert(staleResults == 0 && currentResults == 1, "the dispatcher did not keep only the current test result");
        });
        Test("a new console click waits for cancellation of its predecessor", () =>
        {
            var manager = Manager();
            Nearby();
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            LocalUnlock.LocalRequest = (_, token) =>
            {
                if (LocalUnlock.Requests > 1) return false;
                entered.TrySetResult(token);
                release.Task.GetAwaiter().GetResult();
                return true;
            };
            Tick(manager);
            var current = Guid.NewGuid();
            try
            {
                Assert(entered.Task.Wait(2000), "first console request did not start");
                LocalUnlock.ClickId = current;
                LocalUnlock.ClickUnlock = true;
                Tick(manager);
                Assert(entered.Task.Result.IsCancellationRequested && LocalUnlock.Requests == 1,
                    "the newer click started before the cancelled request released its session channel");
            }
            finally { release.TrySetResult(true); }
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 2 && LocalUnlock.Hint == "fail" && LocalUnlock.HintClickId == current,
                "the newer click did not receive its own result");
        });
        Test("manual unlock grace expires with no Bluetooth return", () =>
        {
            var manager = Manager();
            Set(manager, "_lastSoftwareLockTime", Stopwatch.GetTimestamp());
            Call(manager, "HandleUserUnlockAfterSoftwareLock");
            Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "None", "must suppress lock during grace");
            Set(manager, "_suppressLockUntil", SecondsAgo(1));
            Tick(manager); Application.Current.Dispatcher.Drain();
            Assert(ToastService.Last != null, "must show countdown after grace");
            ToastService.Last.Timeout();
            Assert(WanClient.Locks == 0, "UI timeout must not execute OS actions");
            var uiThread = Environment.CurrentManagedThreadId;
            Task.Run(() => Tick(manager)).GetAwaiter().GetResult();
            Assert(WanClient.Locks == 1 && WanClient.LockThread != uiThread, "monitor must lock exactly once off UI thread");
            Application.Current.Dispatcher.Drain();
            Assert(ToastService.Last.Dismissed, "countdown must be dismissed after execution");
        });
        Test("device returns at deadline cancels locking", () =>
        {
            var manager = Manager(); Tick(manager); Application.Current.Dispatcher.Drain();
            ToastService.Last.Timeout(); Nearby(); Tick(manager);
            Assert(WanClient.Locks == 0 && Get(manager, "_pending").ToString() == "None", "revalidate presence before locking");
        });
        Test("cancel countdown needs no manager lock on UI", () =>
        {
            var manager = Manager(); Tick(manager); Application.Current.Dispatcher.Drain();
            var gate = Get(manager, "lockLock");
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var worker = Task.Run(() => { lock (gate) { held.Set(); release.Wait(); } });
                held.Wait();
                var cancel = Task.Run(() => ToastService.Last.Cancel());
                bool completed = cancel.Wait(1000);
                release.Set(); worker.Wait(); cancel.Wait();
                Assert(completed, "cancel callback blocked on monitor lock");
            }
            ToastService.Last.Timeout(); Tick(manager);
            Assert(WanClient.Locks == 0, "cancel must win over expired countdown");
        });
        Test("stale countdown cannot cancel a newer countdown", () =>
        {
            var manager = Manager(); Tick(manager); Application.Current.Dispatcher.Drain();
            var old = ToastService.Last; Nearby(); Tick(manager);
            BluetoothService.Shared.Devices.Clear();
            Set(manager, "_deviceLeftTime", SecondsAgo(60));
            Tick(manager); Application.Current.Dispatcher.Drain(); old.Cancel(); old.Timeout(); Tick(manager);
            Assert(WanClient.Locks == 0, "stale completion executed the new warning");
            ToastService.Last.Timeout(); Tick(manager);
            Assert(WanClient.Locks == 1, "old cancellation affected new request");
        });
        Test("silence grace ends and departure can lock", () =>
        {
            var manager = Manager(); BluetoothService.Shared.Stall = true; Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "None", "must hold during bounded recovery");
            BluetoothService.Shared.Stall = false;
        BluetoothService.Shared.ClassicProbeReachable = false;
        BluetoothService.Shared.PhoneLinkConnected = false; Tick(manager); Application.Current.Dispatcher.Drain();
            ToastService.Last.Timeout(); Tick(manager);
            Assert(WanClient.Locks == 1, "silence must not suppress lock forever");
        });
        Test("locked session cannot unlock from stale RSSI", () =>
        {
            var manager = Manager(); manager.isautounlock = true; manager.sessionSwitchClass.IsLocked = true;
            Nearby(); Tick(manager);
            BluetoothService.Shared.Devices[0].LastSeen = DateTime.Now.AddMinutes(-1);
            Set(manager, "_deviceEnteredTime", SecondsAgo(60));
            BluetoothService.Shared.Stall = true; LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(WanClient.Unlocks == 0, "stale RSSI authorized click unlock");
        });
        Test("rapid stop/start cannot resurrect delayed monitor", () =>
        {
            var manager = Manager(); manager.Start(); manager.Stop(); manager.Start(); manager.Stop();
            Thread.Sleep(2100);
            Assert(BluetoothService.Shared.Users == 0 && WanClient.Locks == 0, "stopped monitor resurrected");
        });
        Test("device dialog owns one scan reference and isolated models", () =>
        {
            BluetoothService.Shared.Users = 1; Nearby();
            BluetoothService.Shared.Devices.Add(new BluetoothDeviceModel { Address = "11:22:33:44:55:66", Name = "Headset", Type = "Classic", Rssi = -65 });
            var vm = new DeviceListViewModel(0); vm.StartScanning(); vm.StartScanning();
            Call(vm, "RefreshDeviceList");
            Assert(BluetoothService.Shared.Users == 2 && vm.Devices.Count == 2, "unbalanced acquire or missing list");
            Assert(!ReferenceEquals(vm.Devices[0], BluetoothService.Shared.Devices[0]), "UI shares scanner model");
            vm.BluetoothType = 1;
            Assert(vm.Devices.Count == 1 && vm.Devices[0].Type == "Classic", "classic filter failed");
            vm.BluetoothType = 2; vm.SearchText = "watch";
            Assert(vm.Devices.Count == 1 && vm.Devices[0].Type == "BLE", "BLE/name filters failed");
            Assert(BluetoothService.Shared.BluetoothType == 2, "dialog overwrote monitor scan type");
            BluetoothService.Shared.Devices[0].Rssi = -75;
            Assert(vm.Devices[0].Rssi == -50, "scanner directly mutated UI");
            Call(vm, "RefreshDeviceList"); Assert(vm.Devices[0].Rssi == -75, "snapshot not refreshed");
            vm.StopScanning(); vm.Dispose(); vm.Dispose();
            Assert(BluetoothService.Shared.Users == 1, "closing dialog stopped main monitor");
        });
        Test("device dialog uses the configured signal timeout", () =>
        {
            Nearby();
            var device = BluetoothService.Shared.Devices[0];
            device.LastSeen = DateTime.Now.AddSeconds(-12);
            using var vm = new DeviceListViewModel(2, presenceTimeout: 20);
            Call(vm, "RefreshDeviceList");
            Assert(vm.Devices.Single().RssiDisplay == "-50 dBm", "configured timeout ignored");
            device.LastSeen = DateTime.Now.AddSeconds(-25);
            Call(vm, "RefreshDeviceList");
            Assert(vm.Devices.Single().RssiDisplay == "—" && device.Rssi == -50,
                "dialog displayed an expired signal or modified the scanner cache");
        });
        Test("monitor and console click agree during BLE scan recovery", () =>
        {
            var manager = Manager();
            bool summaryNearby = false;
            bool deviceNearby = false;
            string summary = null;
            manager.UpdategRssi = (text, nearby) => { summary = text; summaryNearby = nearby; };
            manager.UpdateDevicePresence = (_, _, nearby, _) => deviceNearby = nearby;
            Nearby();
            BluetoothService.Shared.Stall = true;
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            Tick(manager);
            FinishUnlock(manager);
            Assert(summaryNearby && deviceNearby && summary.Contains("在附近") && LocalUnlock.Requests == 1,
                "scan recovery masked a fresh observation");

            BluetoothService.Shared.Devices[0].LastSeen = DateTime.Now.AddMinutes(-1);
            LocalUnlock.ClickUnlock = true;
            Tick(manager);
            Assert(!summaryNearby && !deviceNearby && LocalUnlock.Requests == 1 && LocalUnlock.Hint == "away",
                "scan recovery displayed or authorized an expired observation");
        });
        Test("RDP remains unlocked but console click targets the local lock screen", () =>
        {
            var manager = Manager(); Nearby();
            manager.sessionSwitchClass.IsLocked = false;
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1 && LocalUnlock.RequestedSession == LocalUnlock.ClickSession,
                "remote unlocked state swallowed console click or wrong target");
            Assert(WanClient.Unlocks == 0, "console request used session-unaware remote service");
        });
        Test("console click still requires fresh Bluetooth", () =>
        {
            var manager = Manager(); Nearby();
            BluetoothService.Shared.Devices[0].LastSeen = DateTime.Now.AddMinutes(-1);
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(LocalUnlock.Requests == 0 && WanClient.Unlocks == 0 && LocalUnlock.Hint == "away" &&
                LocalUnlock.HintSession == LocalUnlock.ClickSession, "stale Bluetooth authorized console unlock");
        });
        Test("unsuccessful console click dismisses the automatic unlock countdown immediately", () =>
        {
            var manager = Manager();
            manager.isautounlock = true;
            manager.sessionSwitchClass.IsLocked = true;
            Nearby();
            Set(manager, "_deviceEnteredTime", SecondsAgo(60));
            Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "Unlock", "setup did not start an automatic unlock countdown");

            BluetoothService.Shared.Devices.Clear();
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "None" && LocalUnlock.Hint == "away" &&
                LocalUnlock.Requests == 0, "a failed click left the countdown active or submitted a request");
        });
        Test("console failure is returned to its session without remote fallback", () =>
        {
            var manager = Manager(); Nearby();
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true; LocalUnlock.UnlockResult = false;
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Hint == "fail" && LocalUnlock.HintSession == LocalUnlock.ClickSession &&
                LocalUnlock.HintClickId == LocalUnlock.ClickId && WanClient.Unlocks == 0,
                "failed console request was hidden or sent to remote service");
            Tick(manager);
            Assert(LocalUnlock.Hint == "fail", "fresh RSSI erased failure feedback");
        });
        Test("manual console click bypasses automatic retry cooldown", () =>
        {
            var manager = Manager(); Nearby(); manager.sessionSwitchClass.IsLocked = true;
            Set(manager, "isunlockfail", true);
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true; Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1, "automatic retry cooldown swallowed user click");
        });
        Test("no bound device returns feedback rather than waiting forever", () =>
        {
            var manager = Manager(); manager.SetBoundDevices(Array.Empty<BoundDevice>());
            LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(LocalUnlock.Hint == "away" && LocalUnlock.Requests == 0, "empty configuration swallowed click");
        });
        Test("session protocol isolates requests and consumes only fresh clicks", () =>
        {
            WithChannels((console, remote) =>
            {
                var now = DateTime.UtcNow;
                File.WriteAllText(remote.PathFor("now"), now.Ticks.ToString());
                Assert(!console.ConsumeClick(out _, now) && File.Exists(remote.PathFor("now")), "stole remote session click");
                File.WriteAllText(console.PathFor("now"), now.Ticks.ToString());
                Assert(console.ConsumeClick(out var legacy, now) && legacy == Guid.Empty, "legacy click was not accepted");
                var current = Guid.NewGuid();
                File.WriteAllText(console.PathFor("now"), $"{now.Ticks}|{current:B}");
                Assert(console.ConsumeClick(out var click, now) && click == current &&
                    !console.ConsumeClick(out _, now), "tagged click not consumed once");
                foreach (var value in new[] { "garbage", "-1", long.MaxValue.ToString(), now.AddSeconds(-21).Ticks.ToString() })
                {
                    File.WriteAllText(console.PathFor("now"), value);
                    Assert(!console.ConsumeClick(out _, now), "accepted expired/future/invalid click");
                }
                File.WriteAllText(console.PathFor("now"), $"{now.Ticks}|bad-id");
                Assert(!console.ConsumeClick(out _, now), "accepted an invalid click identifier");
            });
        });
        Test("only the active click can publish lock-screen feedback", () =>
        {
            WithChannels((console, remote) =>
            {
                var previous = Guid.NewGuid();
                var current = Guid.NewGuid();
                var hint = console.PathFor("hint");
                var pending = $"waiting|5000|{current:B}";
                File.WriteAllText(hint, pending);
                Assert(!console.WriteClickHint(previous, "fail") && !console.WriteClickHint(Guid.Empty, "away") &&
                    File.ReadAllText(hint) == pending, "old click overwrote the retry");
                Assert(!console.ClearFinishedClickHint() && File.ReadAllText(hint) == pending,
                    "automatic countdown or delayed session lock erased a pending click");
                Assert(!remote.WriteClickHint(current, "fail"), "feedback escaped its session");
                Assert(console.WriteClickHint(current, "away") && File.ReadAllText(hint) == "away",
                    "active click could not publish feedback");
                Assert(!console.WriteClickHint(current, "fail"), "a second completion rewrote the active click");
                Assert(console.ClearFinishedClickHint() && File.ReadAllText(hint) == "",
                    "completed feedback could not be cleared");
                File.WriteAllText(hint, "waiting|1000");
                Assert(console.WriteClickHint(Guid.Empty, "fail") && File.ReadAllText(hint) == "fail",
                    "legacy waiting state did not accept legacy feedback");
            });
        });
        Test("request waits for target authentication result, not remote unlocked state", () =>
        {
            WithChannels((console, remote) =>
            {
                int poll = 0;
                bool ok = console.Request(() => { }, _ =>
                {
                    poll++;
                    var token = File.ReadAllText(console.PathFor("req"));
                    if (poll == 1) File.WriteAllText(remote.PathFor("result"), token + "|ok");
                    if (poll == 2) File.WriteAllText(console.PathFor("result"), "old-token|ok");
                    if (poll == 3) File.WriteAllText(console.PathFor("result"), token + "|submitted");
                    if (poll == 4) File.WriteAllText(console.PathFor("result"), token + "|ok");
                }, 5);
                Assert(ok && poll == 4 && !File.Exists(console.PathFor("req")), "accepted unrelated or submitted-only result");
            });
        });
        Test("concurrent requests cannot overwrite the same session token", () =>
        {
            WithChannels((console, remote) =>
            {
                bool ok = console.Request(() => { }, _ =>
                {
                    var token = File.ReadAllText(console.PathFor("req"));
                    bool competing = Task.Run(() => console.Request(() => { }, __ => { }, 1)).GetAwaiter().GetResult();
                    Assert(!competing && File.ReadAllText(console.PathFor("req")) == token,
                        "concurrent request replaced in-flight token");
                    bool remoteStarted = false;
                    remote.Request(() => remoteStarted = true, __ => { }, 1);
                    Assert(remoteStarted, "an in-flight request blocked a separate session");
                    File.WriteAllText(console.PathFor("result"), token + "|ok");
                }, 1);
                Assert(ok, "original request lost its response");
            });
        });
        Test("a cancelled session request is withdrawn and releases its lease", () =>
        {
            WithChannels((console, _) =>
            {
                using var cancellation = new CancellationTokenSource();
                var path = console.PathFor("req");
                bool ok = console.Request(() =>
                {
                    Assert(File.Exists(path), "the temporary request was not published");
                    cancellation.Cancel();
                }, cancellation: cancellation.Token);
                Assert(!ok && !File.Exists(path), "cancellation left a live request");

                Assert(console.Request(() => { }, _ =>
                    File.WriteAllText(console.PathFor("result"), File.ReadAllText(path) + "|ok"), 1),
                    "cancellation left the session locked against a retry");
            });
        });
        Test("remote unlock JSON preserves domain names and quoted passwords", () =>
        {
            const string username = @"WORKGROUP\示例";
            const string password = "test\"value\\sample";
            using var request = JsonDocument.Parse(RemoteUnlockPayload.Serialize(username, password));
            var fields = request.RootElement;
            Assert(fields.GetProperty("oriMac").GetString() == "" &&
                fields.GetProperty("username").GetString() == username &&
                fields.GetProperty("passwd").GetString() == password, "remote request fields did not round trip");
        });
        Test("missing response, request deletion and authentication failure are not success", () =>
        {
            WithChannels((console, remote) =>
            {
                Assert(!console.Request(() => { }, _ => File.Delete(console.PathFor("req")), 2), "deletion incorrectly confirmed authentication");
                Assert(!console.Request(() => { }, _ => { }, 2) && !File.Exists(console.PathFor("req")), "timeout left live request");
                Assert(!console.Request(() => { }, _ =>
                    File.WriteAllText(console.PathFor("result"), File.ReadAllText(console.PathFor("req")) + "|fail"), 2),
                    "authentication failure reported success");
            });
        });
        Test("zero lock and unlock delays execute immediately instead of falling back to defaults", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.lockDelay = 0;
            manager.unlockDelay = 0;
            manager.actionWarnSeconds = 0;
            manager.isautounlock = true;
            Set(manager, "_deviceLeftTime", null);
            Tick(manager);
            Assert(WanClient.Locks == 1, "zero lockDelay did not lock immediately");

            manager.sessionSwitchClass.IsLocked = true;
            LocalUnlock.Available = true;
            Nearby();
            Set(manager, "_deviceEnteredTime", null);
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1, "zero unlockDelay did not unlock immediately");
        });
        Test("failed software unlock keeps isLockBySoft so automatic retries are not blocked by manuallock", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.isautounlock = true;
            manager.manuallock = true;
            manager.actionWarnSeconds = 0;
            manager.unlockDelay = 0;
            manager.sessionSwitchClass.IsLocked = true;
            manager.sessionSwitchClass.isLockBySoft = true;
            LocalUnlock.Available = true;
            LocalUnlock.UnlockResult = false;
            Nearby();
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1 && manager.sessionSwitchClass.isLockBySoft,
                "failed unlock cleared isLockBySoft before session actually unlocked");

            Set(manager, "isunlockfail", false);
            LocalUnlock.UnlockResult = true;
            now += 10 * Stopwatch.Frequency;
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 2, "retry after failed unlock was blocked by manuallock");
        });
        Test("session lock resets pre-lock presence timer so unlock delay starts fresh", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.isautounlock = true;
            manager.unlockDelay = 5;
            manager.actionWarnSeconds = 0;
            LocalUnlock.Available = true;
            manager.Start();
            try
            {
                Nearby();
                Tick(manager);
                now += 60 * Stopwatch.Frequency;
                manager.sessionSwitchClass.IsLocked = true;
                manager.sessionSwitchClass.SessionLockAction();
                Tick(manager);
                Assert(LocalUnlock.Requests == 0, "stale pre-lock presence triggered instant unlock after lock");
                now += 5 * Stopwatch.Frequency;
                Tick(manager);
                FinishUnlock(manager);
                Assert(LocalUnlock.Requests == 1, "unlock did not run after fresh unlockDelay elapsed");
            }
            finally { manager.Stop(); }
        });
        Test("AirPods RPA resolver matches Bluetooth spec vector in both byte orders and verifies encrypted adverts", () =>
        {
            const string specIrkBigEndian = "EC0234A357C8AD05341010A60A397D9B";
            const string specIrkAapLittleEndian = "9B7D390AA610103405ADC857A33402EC";
            const ulong rpa = 0x7081940DFBAAL;

            Assert(AirPodsProximity.TryParseKeyHex(specIrkBigEndian, out var irkBe) &&
                AirPodsProximity.ResolvesRpa(irkBe, rpa), "big-endian spec IRK failed to resolve RPA");
            Assert(AirPodsProximity.TryParseKeyHex(specIrkAapLittleEndian, out var irkLe) &&
                AirPodsProximity.ResolvesRpa(irkLe, rpa), "little-endian AAP IRK failed to resolve RPA");
            Assert(!AirPodsProximity.ResolvesRpa(irkBe, rpa ^ 1), "non-matching RPA resolved falsely");

            var encKey = Enumerable.Repeat((byte)0x3C, 16).ToArray();
            var plain = new byte[16];
            plain[1] = 83;
            plain[2] = 0x80 | 91;
            plain[3] = 64;
            var encrypted = AirPodsProximity.AesEcbTransform(encKey, plain, encrypt: true);

            // AirPods Pro 3 (0x2027), left-first (0x20), clear nibbles L=8 R=9 case=6, lid open (byte[8]=0x00)
            var payload = new byte[27];
            payload[0] = 0x07; payload[1] = 0x19; payload[2] = 0x01;
            payload[3] = 0x27; payload[4] = 0x20;
            payload[5] = 0x20; payload[6] = 0x98; payload[7] = 0x26; payload[8] = 0x00;
            Buffer.BlockCopy(encrypted, 0, payload, 11, 16);

            Assert(AirPodsProximity.TryParseAdvert(payload, encKey, out var info) &&
                info.ModelName == "AirPods Pro 3" && info.IsLidOpen && !info.InClosedCase &&
                info.VerifiedByEncKey && info.LeftPercent == 83 && info.RightPercent == 91 && info.CasePercent == 64,
                "valid encrypted AirPods advert did not parse");

            var wrongKey = Enumerable.Repeat((byte)0x3D, 16).ToArray();
            Assert(!AirPodsProximity.TryParseAdvert(payload, wrongKey, out _),
                "wrong ENC_KEY did not reject mismatched encrypted payload");
        });
        Test("AirPods lid tracker debounces transient close while taking buds out and closes immediately when both buds are inside", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var resolver = new BluetoothRpaResolver(() => now);
            const string irk = "EC0234A357C8AD05341010A60A397D9B";
            const ulong rpa = 0x7081940DFBAAL;
            resolver.Configure(new[] { Tuple.Create(Address, irk, "") });

            byte[] MakePayload(byte status, byte lid)
            {
                var p = new byte[27];
                p[0] = 0x07; p[1] = 0x19; p[2] = 0x01;
                p[3] = 0x24; p[4] = 0x20; // AirPods Pro 2
                p[5] = status; p[6] = 0x88; p[7] = 0x07; p[8] = lid;
                return p;
            }

            // Lid opens -> EffectiveLidOpen = true
            Assert(resolver.TryResolve(rpa, true, MakePayload(0x30, 0x00), out var opened) &&
                opened.CanonicalAddress == Address && opened.EffectiveLidOpen && !opened.EffectiveInClosedCase,
                "open-lid advert did not resolve as open");

            // Transient lid=closed while only one bud is in case (status 0x30, not both-in-case) stays open for 1s
            now += (long)(0.4 * Stopwatch.Frequency);
            Assert(resolver.TryResolve(rpa, true, MakePayload(0x30, 0x08), out var transientClose) &&
                transientClose.EffectiveLidOpen, "transient lid-closed glitch closed before 1s debounce");

            now += (long)(1.1 * Stopwatch.Frequency);
            Assert(resolver.TryResolve(rpa, true, MakePayload(0x30, 0x08), out var debouncedClose) &&
                !debouncedClose.EffectiveLidOpen, "sustained lid-closed did not transition to closed");

            // Open again, then both buds placed back in closed case (status bit 0x04 + lid 0x08) -> closes immediately
            Assert(resolver.TryResolve(rpa, true, MakePayload(0x20, 0x00), out var reopened) && reopened.EffectiveLidOpen,
                "re-opening lid did not restore open state");
            Assert(resolver.TryResolve(rpa, true, MakePayload(0x24, 0x08), out var closedCase) &&
                !closedCase.EffectiveLidOpen && closedCase.EffectiveInClosedCase,
                "closing case with both buds inside did not immediately mark closed");
        });
        Test("UnlockManager enables dual scan for Classic AirPods with IRK and enforces RequireLidOpen", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.isautounlock = true;
            manager.unlockDelay = 0;
            manager.actionWarnSeconds = 0;
            manager.sessionSwitchClass.IsLocked = true;
            LocalUnlock.Available = true;

            manager.SetBoundDevices(new[]
            {
                new BoundDevice
                {
                    Name = "AirPods Pro",
                    Address = Address,
                    BluetoothType = 1,
                    Enabled = true,
                    IrkHex = "EC0234A357C8AD05341010A60A397D9B",
                    RequireLidOpen = true
                }
            });
            Assert(manager.bletype == 0, "Classic AirPods with IRK did not enable dual Classic+BLE scan");

            var airPods = new BluetoothDeviceModel
            {
                Address = Address, Name = "AirPods Pro", Type = "BLE", Rssi = -48,
                LastSeen = DateTime.Now, IsAirPodsAdvert = true, LidOpen = false, InClosedCase = true,
                ProximityHint = "盒盖已合"
            };
            BluetoothService.Shared.Devices.Add(airPods);
            Tick(manager);
            Assert(LocalUnlock.Requests == 0, "closed AirPods case unlocked while RequireLidOpen was enabled");

            airPods.LidOpen = true;
            airPods.InClosedCase = false;
            airPods.ProximityHint = "已开盒";
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1, "opening AirPods lid did not unlock");
        });
        Test("Classic SDP probe and Phone Link BLE options detect paired phones and respect toggles", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.isautounlock = true;
            manager.unlockDelay = 0;
            manager.actionWarnSeconds = 0;
            manager.enableClassicProbe = true;
            manager.usePhoneLinkBle = false;
            manager.sessionSwitchClass.IsLocked = true;
            LocalUnlock.Available = true;

            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Name = "iPhone 17 Pro", Address = Address, BluetoothType = 1, Enabled = true }
            });
            string lastStatus = null;
            manager.UpdateDevicePresence = (_, _, _, s) => lastStatus = s;

            BluetoothService.Shared.ClassicProbeReachable = true;
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 1 && lastStatus == "在附近 · 主动探测",
                "Classic SDP probe did not authorize unlock for paired Classic phone");

            // Turning off Classic probe and enabling Phone Link BLE enables dual scan and uses Phone Link connection
            BluetoothService.Shared.ClassicProbeReachable = false;
            BluetoothService.Shared.PhoneLinkConnected = true;
            manager.enableClassicProbe = false;
            manager.usePhoneLinkBle = true;
            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Name = "iPhone 17 Pro", Address = Address, BluetoothType = 1, Enabled = true }
            });
            Assert(manager.bletype == 0, "Phone Link BLE option did not enable dual scan for Classic phone");
            now += 15 * Stopwatch.Frequency;
            Tick(manager);
            FinishUnlock(manager);
            Assert(LocalUnlock.Requests == 2 && lastStatus == "已连接 · 手机连接",
                "Phone Link BLE connection did not authorize unlock");
        });
        Test("re-enabling a device keeps searching state during initial probe instead of flashing away", () =>
        {
            long now = Stopwatch.GetTimestamp();
            var manager = Manager(() => now);
            manager.isautolock = true;
            manager.lockDelay = 0;
            manager.actionWarnSeconds = 0;
            manager.enableClassicProbe = true;
            string deviceStatus = null;
            string summary = null;
            manager.UpdateDevicePresence = (_, _, _, s) => deviceStatus = s;
            manager.UpdategRssi = (t, _) => summary = t;

            // Disable then re-enable the device while monitoring is active
            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Name = "一加 13T", Address = Address, BluetoothType = 1, Enabled = false }
            });
            Tick(manager);
            Assert(summary == "暂无已启用设备", "disabling all devices did not update summary");

            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Name = "一加 13T", Address = Address, BluetoothType = 1, Enabled = true }
            });
            Tick(manager);
            Assert(deviceStatus == "正在寻找" && summary == "正在寻找 一加 13T" && WanClient.Locks == 0,
                $"re-enabled device flashed away before probe completed: device='{deviceStatus}', summary='{summary}'");

            // Probe succeeds within warmup -> immediately transitions to nearby
            BluetoothService.Shared.ClassicProbeReachable = true;
            now += 2 * Stopwatch.Frequency;
            Tick(manager);
            Assert(deviceStatus == "在附近 · 主动探测" && summary == "一加 13T 在附近",
                $"probe hit did not exit warmup immediately: device='{deviceStatus}', summary='{summary}'");

            // Disable and re-enable when truly away -> stays searching during warmup, then reports away after warmup expires
            BluetoothService.Shared.ClassicProbeReachable = false;
            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Name = "一加 13T", Address = Address, BluetoothType = 1, Enabled = false }
            });
            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Name = "一加 13T", Address = Address, BluetoothType = 1, Enabled = true }
            });
            Tick(manager);
            Assert(deviceStatus == "正在寻找" && WanClient.Locks == 0,
                "newly re-enabled away device skipped initial searching window");

            now += 11 * Stopwatch.Frequency;
            Tick(manager);
            Assert(deviceStatus == "不在附近" && summary == "一加 13T 不在附近",
                $"device did not settle to away after warmup expired: device='{deviceStatus}', summary='{summary}'");
        });
        Console.WriteLine("All regression scenarios passed (OS/Bluetooth side effects simulated).");
    }
}
