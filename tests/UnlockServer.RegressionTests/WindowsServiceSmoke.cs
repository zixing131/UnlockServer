// Compiled separately by scripts/test-windows-service.ps1 against the real WPF
// assembly. Does not invoke lock/unlock or install the Credential Provider.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Win32;
using UnlockServer.Models;
using UnlockServer.Services;
using UnlockServer.ViewModels;

class WindowsServiceSmoke
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    const string Address = "AA:BB:CC:DD:EE:FF";
    static void Set(object value, string name, object field) => value.GetType().GetField(name, Private).SetValue(value, field);
    static object Get(object value, string name) => value.GetType().GetField(name, Private).GetValue(value);
    static object Call(object value, string name, params object[] args) => value.GetType().GetMethod(name, Private).Invoke(value, args);
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }

    private sealed class ClosedConsole : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string value) => throw new IOException("Closed test console");
    }

    static void CheckLogging()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-LogTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directory = Path.Combine(root, "Logs");
            var write = typeof(UnlockServer.LogHelper).GetMethod("WriteToFile", BindingFlags.Static | BindingFlags.NonPublic);
            var writeConsole = typeof(UnlockServer.LogHelper).GetMethod("WriteToConsole", BindingFlags.Static | BindingFlags.NonPublic);
            var beforeMidnight = new DateTime(2026, 1, 2, 23, 59, 59);
            var afterMidnight = beforeMidnight.AddSeconds(1);

            File.WriteAllText(directory, "blocking file");
            var previousOutput = Console.Out;
            try
            {
                Console.SetOut(new ClosedConsole());
                writeConsole.Invoke(null, new object[] { "unwritable console" });
                write.Invoke(null, new object[] { directory, "unwritable", beforeMidnight });
                if (File.ReadAllText(directory) != "blocking file")
                    throw new Exception("log directory failure modified the existing file");
                File.Delete(directory);
                write.Invoke(null, new object[] { directory, "before midnight", beforeMidnight });
            }
            finally { Console.SetOut(previousOutput); }
            Check(File.Exists(Path.Combine(directory, $"log_{beforeMidnight:yyyyMMdd}.txt")),
                "closed console cannot interrupt file logging or break file error reporting");
            write.Invoke(null, new object[] { directory, "after midnight", afterMidnight });
            var previous = File.ReadAllText(Path.Combine(directory, $"log_{beforeMidnight:yyyyMMdd}.txt"));
            var current = File.ReadAllText(Path.Combine(directory, $"log_{afterMidnight:yyyyMMdd}.txt"));
            Check(previous.Trim() == "before midnight" && current.Trim() == "after midnight",
                "logging recovers from a directory failure and switches files after midnight");
        }
        finally { Directory.Delete(root, true); }
    }

    static void CheckClickFeedbackSharing()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-ClickTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var type = typeof(BluetoothService).Assembly.GetType("UnlockServer.SessionUnlockChannel", true);
            var channel = Activator.CreateInstance(type, root, 7u);
            var write = type.GetMethod("WriteClickHint");
            var consume = type.GetMethod("ConsumeClick");
            var pathFor = type.GetMethod("PathFor");
            var path = (string)pathFor.Invoke(channel, new object[] { "hint" });
            var clickPath = (string)pathFor.Invoke(channel, new object[] { "now" });
            var click = Guid.NewGuid();
            var waiting = $"waiting|1000|{click:B}";
            File.WriteAllText(path, waiting);

            using (var providerWriter = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                Check(!(bool)write.Invoke(channel, new object[] { click, "fail" }),
                    "native and managed feedback writers cannot overlap on Windows");
            }
            Check(File.ReadAllText(path) == waiting && (bool)write.Invoke(channel, new object[] { click, "away" }) &&
                File.ReadAllText(path) == "away", "current feedback can be published after write access is restored");

            File.WriteAllText(clickPath, $"{DateTime.UtcNow.Ticks}|{click:B}");
            var claim = new object[] { Guid.Empty, null };
            using (var providerWriter = new FileStream(clickPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                Check(!(bool)consume.Invoke(channel, claim) && File.Exists(clickPath),
                    "an open click writer keeps its request pending on Windows");
            }
            Check((bool)consume.Invoke(channel, claim) && (Guid)claim[0] == click && !File.Exists(clickPath),
                "a finished click request can be claimed once");
        }
        finally { Directory.Delete(root, true); }
    }

    static void CheckBluetoothCacheCleanup(BluetoothService service)
    {
        const string expired = "AA:11:22:33:44:51";
        const string fresh = "AA:11:22:33:44:52";
        const string paired = "AA:11:22:33:44:53";
        const string connected = "AA:11:22:33:44:54";
        const string expiredSignal = "AA:11:22:33:44:55";
        foreach (var address in new[] { expired, fresh, paired, connected })
            Call(service, "Upsert", address, "Metadata only", (short)-100, "BLE", address == paired, DateTime.MinValue, false);
        Call(service, "Upsert", expiredSignal, "Old signal", (short)-70, "BLE", null, DateTime.Now.AddMinutes(-1), false);
        Call(service, "SetWatcherConnection", connected, "BLE", true);

        var timestamp = typeof(BluetoothDeviceModel).GetProperty("MetadataTimestamp", Private);
        var old = Stopwatch.GetTimestamp() - 60 * Stopwatch.Frequency;
        foreach (var address in new[] { expired, paired, connected })
            timestamp.SetValue(service.GetDeviceByAddress(address), old);

        Call(service, "CleanupTimer_Elapsed", null, null);
        using (var dialog = new DeviceListViewModel(0))
        {
            Call(dialog, "RefreshDeviceList");
            Check(dialog.Devices.All(device => device.Address != expired && device.Address != expiredSignal),
                "expired metadata-only and signal entries both disappear from the device list");
            Check(dialog.Devices.Any(device => device.Address == fresh) &&
                dialog.Devices.Any(device => device.Address == paired) &&
                dialog.Devices.Any(device => device.Address == connected),
                "fresh metadata and paired or connected devices survive cleanup");
        }
        Check(!service.GetDeviceByAddress(fresh).HasRecentSignal(DateTime.Now, 8),
            "metadata age cannot make a Bluetooth device eligible for unlock");
    }

    static void CheckPairingChanges(BluetoothService service)
    {
        const string address = "AA:11:22:33:44:57";
        const string pairing = "System.Devices.Aep.IsPaired";
        var properties = new Dictionary<string, object> { [pairing] = true };
        Call(service, "RecordWatcherMetadata", address, "Paired test", "Classic", properties);
        Call(service, "RecordWatcherMetadata", address, "Paired test", "BLE", properties);
        using (var dialog = new DeviceListViewModel(0))
        {
            Call(dialog, "RefreshDeviceList");
            Check(dialog.Devices.Single(device => device.Address == address).IsPaired,
                "the device list initially shows the paired state");

            properties[pairing] = false;
            Call(service, "RecordWatcherMetadata", address, "Paired test", "BLE", properties);
            Check(service.GetDeviceByAddress(address).IsPaired, "BLE unpairing keeps the Classic pairing");
            Call(service, "RecordWatcherMetadata", address, "Paired test", "Classic", properties);
            Call(service, "RecordPairedDevice", (int)Get(service, "_scanGeneration"), address, "Stale result", "BLE");
            Call(dialog, "RefreshDeviceList");
            var device = service.GetDeviceByAddress(address);
            Check(!device.IsPaired && !dialog.Devices.Single(entry => entry.Address == address).IsPaired,
                "unpairing clears the cache and the device list despite an older paired enumeration");

            var timestamp = typeof(BluetoothDeviceModel).GetProperty("MetadataTimestamp", Private);
            timestamp.SetValue(device, Stopwatch.GetTimestamp() - 60 * Stopwatch.Frequency);
            Call(service, "CleanupTimer_Elapsed", null, null);
            Call(dialog, "RefreshDeviceList");
            Check(dialog.Devices.All(entry => entry.Address != address), "unpaired devices can expire normally");
        }
    }

    static void CheckProviderUpdateComparison()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-UpdateTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var packaged = Path.Combine(root, "packaged.bin");
            var installed = Path.Combine(root, "installed.bin");
            var compare = typeof(UnlockServer.LocalUnlock).GetMethod("ShouldUpdateProvider", BindingFlags.Static | BindingFlags.NonPublic);
            var paths = new object[] { packaged, installed };
            Check(!(bool)compare.Invoke(null, paths), "a missing package cannot replace a component");
            File.WriteAllText(packaged, "new bundle");
            Check((bool)compare.Invoke(null, paths), "a missing installed component needs a copy");
            File.WriteAllText(installed, "old bundle");
            var stamp = DateTime.UtcNow.AddHours(-2);
            File.SetLastWriteTimeUtc(packaged, stamp);
            File.SetLastWriteTimeUtc(installed, stamp);
            Check((bool)compare.Invoke(null, paths), "different component bytes require an update at the same timestamp");
            File.Copy(packaged, installed, true);
            File.SetLastWriteTimeUtc(installed, stamp.AddHours(1));
            Check(!(bool)compare.Invoke(null, paths), "identical components skip copying despite different timestamps");
        }
        finally { Directory.Delete(root, true); }
    }

    static void CheckProviderPublication()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-PublishTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var packaged = Path.Combine(root, "packaged.bin");
            var installed = Path.Combine(root, "installed.bin");
            File.WriteAllText(packaged, "new bundle");
            File.WriteAllText(installed, "old bundle");
            var publish = typeof(UnlockServer.LocalUnlock).GetMethod("PublishProviderDll", BindingFlags.Static | BindingFlags.NonPublic);
            Action fail = () => throw new UnauthorizedAccessException("Injected preparation failure");
            foreach (var failBeforeRegistration in new[] { true, false })
            {
                bool registered = false;
                bool reportedFailure = false;
                Action<string> secure = _ => { if (failBeforeRegistration) fail(); };
                Action register = () => { registered = true; fail(); };
                try { publish.Invoke(null, new object[] { packaged, installed, secure, register }); }
                catch (TargetInvocationException ex) when (ex.InnerException is UnauthorizedAccessException) { reportedFailure = true; }
                Check(reportedFailure && registered != failBeforeRegistration &&
                    File.ReadAllText(installed) == "old bundle" && Directory.GetFiles(root).Length == 2,
                    failBeforeRegistration ? "permission failure preserves the old component" : "registration failure preserves the old component");
            }

            Action checkExisting = () => Check(File.ReadAllText(installed) == "old bundle",
                "the old component remains available during registration");
            publish.Invoke(null, new object[] { packaged, installed, (Action<string>)(_ => { }), checkExisting });
            Check(File.ReadAllText(installed) == "new bundle" && Directory.GetFiles(root).Length == 2,
                "successful preparation publishes the complete new component");
            var orphan = installed + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(orphan, "interrupted bundle");
            var remove = typeof(UnlockServer.LocalUnlock).GetMethod("TryRemovePublishedFiles", BindingFlags.Static | BindingFlags.NonPublic);
            Check((bool)remove.Invoke(null, new object[] { installed }) && !File.Exists(installed) && !File.Exists(orphan),
                "uninstall also removes an interrupted component stage");
        }
        finally { Directory.Delete(root, true); }
    }

    static void CheckIniWriteFailure()
    {
        var path = Path.GetTempFileName();
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var iniPath = typeof(UnlockServer.OperateIniFile).GetField("_iniFileName", flags);
        var originalPath = iniPath.GetValue(null);
        try
        {
            iniPath.SetValue(null, path);
            var settings = new AppSettings { ServerIp = "127.0.0.1", Username = "test", Password = "", UseLocalUnlock = false };
            var save = typeof(ConfigService).GetMethod("SaveIniSettings", flags);
            Check((bool)save.Invoke(null, new object[] { settings }), "writable INI accepts settings");
            File.SetAttributes(path, FileAttributes.ReadOnly);
            settings.UseLocalUnlock = true;
            Check(!(bool)save.Invoke(null, new object[] { settings }) &&
                UnlockServer.OperateIniFile.ReadIniInt("setting", "localunlock", -1) == 0,
                "the Windows INI write failure is reported and the previous preference is retained");
        }
        finally
        {
            iniPath.SetValue(null, originalPath);
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    static void CheckCredentialPublication()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-CredentialFileTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "local.cred");
        var type = typeof(UnlockServer.LocalUnlock);
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var write = type.GetMethod("WriteCredentialAtomically", flags);
        var remove = type.GetMethod("TryRemovePublishedFiles", flags);
        var before = new byte[] { 1, 2, 3, 4 };
        var next = new byte[] { 5, 6 };
        try
        {
            write.Invoke(null, new object[] { path, before });
            Check(File.ReadAllBytes(path).SequenceEqual(before), "first save publishes the complete credential file");

            var blocked = false;
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { write.Invoke(null, new object[] { path, next }); }
                catch (TargetInvocationException ex) when (ex.InnerException is IOException) { blocked = true; }
            }
            Check(blocked && File.ReadAllBytes(path).SequenceEqual(before) && Directory.GetFiles(root).Length == 1,
                "a blocked credential replacement preserves the previous bytes and removes the stage");

            write.Invoke(null, new object[] { path, next });
            Check(File.ReadAllBytes(path).SequenceEqual(next) && Directory.GetFiles(root).Length == 1,
                "a retried replacement publishes the complete new credential file");

            var orphan = Path.Combine(root, "local.cred." + Guid.NewGuid().ToString("N") + ".tmp");
            var unrelated = Path.Combine(root, "local.cred.notes.tmp");
            File.WriteAllBytes(orphan, before);
            File.WriteAllText(unrelated, "test");
            Check((bool)remove.Invoke(null, new object[] { path }) && !File.Exists(path) &&
                !File.Exists(orphan) && File.Exists(unrelated),
                "uninstall removes the published credential and orphaned stages");
        }
        finally { Directory.Delete(root, true); }
    }

    static void CheckUninstallCleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-UninstallTest-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "synthetic.bin");
        var type = typeof(UnlockServer.LocalUnlock);
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var deleteFile = type.GetMethod("TryDeleteFile", flags);
        Check((bool)deleteFile.Invoke(null, new object[] { path }), "uninstall cleanup tolerates an absent directory");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(path, "test data");
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check(!(bool)deleteFile.Invoke(null, new object[] { path }) && File.Exists(path),
                    "a locked uninstall artifact reports failure instead of success");
            }
            Check((bool)deleteFile.Invoke(null, new object[] { path }) && !File.Exists(path),
                "uninstall cleanup can be retried after the file handle closes");
        }
        finally { Directory.Delete(root, true); }

        var subkey = @"Software\UnlockServer-UninstallTest-" + Guid.NewGuid().ToString("N");
        var deleteRegistryTree = type.GetMethod("TryDeleteRegistryTree", flags);
        var args = new object[] { RegistryHive.CurrentUser, subkey };
        using (var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        {
            try
            {
                using (currentUser.CreateSubKey(subkey + @"\child")) { }
                Check((bool)deleteRegistryTree.Invoke(null, args) && (bool)deleteRegistryTree.Invoke(null, args),
                    "uninstall registry cleanup removes the tree and succeeds on retry");
                using (var key = currentUser.OpenSubKey(subkey))
                    Check(key == null, "the temporary registration tree is absent after cleanup");
            }
            finally { currentUser.DeleteSubKeyTree(subkey, false); }
        }
    }

    static void CheckManualBinding(BluetoothService service, string classic)
    {
        const string unknown = "AA:11:22:33:44:56";
        using (var dialog = new DeviceListViewModel(0))
        {
            int selectedType = 0;
            dialog.OnDeviceSelected += (_, selection) => selectedType = selection.BluetoothType;
            dialog.SearchText = "Unrelated search";
            dialog.ManualAddress = classic;
            dialog.UseManualAddressCommand.Execute(null);
            Check(selectedType == 1 && service.GetDeviceByAddress(classic).Type == "Classic",
                "manual binding with All and an unrelated search keeps the known Classic type");
            Check(service.AddManualDevice(unknown, type: 0) == null && service.GetDeviceByAddress(unknown) == null,
                "manual binding with All leaves unrecognized device types unassigned");

            dialog.BluetoothType = 2;
            dialog.ManualAddress = unknown;
            dialog.UseManualAddressCommand.Execute(null);
            Check(selectedType == 2 && service.GetDeviceByAddress(unknown).Type == "BLE",
                "explicit BLE selection binds a previously unknown address");
        }
    }

    static bool RequestInTestSession(string directory, Action pulse, Action<int> delay)
    {
        var type = typeof(BluetoothService).Assembly.GetType("UnlockServer.SessionUnlockChannel", true);
        var channel = Activator.CreateInstance(type, directory, 7u);
        return (bool)type.GetMethod("Request").Invoke(channel, new object[] { pulse, delay, 1 });
    }

    static void CheckRequestProcessIsolation()
    {
        var root = Path.Combine(Path.GetTempPath(), "UnlockServer-RequestTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var request = Path.Combine(root, "unlock.7.req");
            var result = Path.Combine(root, "unlock.7.result");
            var completed = RequestInTestSession(root, () => { }, _ =>
            {
                var token = File.ReadAllText(request);
                var start = new ProcessStartInfo
                {
                    FileName = Assembly.GetExecutingAssembly().Location,
                    Arguments = $"--competing-test-request \"{root}\"",
                    UseShellExecute = false
                };
                using (var child = Process.Start(start))
                {
                    if (!child.WaitForExit(10000))
                    {
                        child.Kill();
                        child.WaitForExit(1000);
                        throw new Exception("competing request process did not exit");
                    }
                    Check(child.ExitCode == 0 && File.ReadAllText(request) == token,
                        "an independent Windows process cannot overwrite an active request");
                }
                File.WriteAllText(result, token + "|ok");
            });
            Check(completed && !File.Exists(request), "the original request receives its result and cleans up");
            File.Delete(result);
            bool started = false;
            RequestInTestSession(root, () => started = true, _ => { });
            Check(started && !File.Exists(request), "a new request can run after the original releases its lock");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--competing-test-request")
        {
            bool started = false;
            var completed = RequestInTestSession(args[1], () => started = true, _ => { });
            Environment.ExitCode = started || completed ? 1 : 0;
            return;
        }

        var service = BluetoothService.Shared;
        try
        {
            CheckLogging();
            CheckProviderUpdateComparison();
            CheckProviderPublication();
            CheckIniWriteFailure();
            CheckCredentialPublication();
            CheckUninstallCleanup();
            CheckClickFeedbackSharing();
            CheckRequestProcessIsolation();
            // 只读核验真实 Windows 会话查询，不修改会话或登录状态。
            var wan = typeof(BluetoothService).Assembly.GetType("UnlockServer.WanClient");
            var query = wan.GetMethod("QuerySessionLocked", BindingFlags.Static | BindingFlags.NonPublic);
            Check(query.Invoke(null, new object[] { uint.MaxValue }) == null,
                "invalid console session is unknown, never interpreted as unlocked");
            var session = (uint)wan.GetProperty("CurrentSessionId", BindingFlags.Static | BindingFlags.Public).GetValue(null);
            Check(session == (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId,
                "session query targets the running process rather than a different console");
            Console.WriteLine("Current session query: " + (query.Invoke(null, new object[] { session }) ?? "unknown"));

            // Seed a running all-types owner without starting real OS scans/timers.
            service.BluetoothType = 0;
            Set(service, "<IsScanning>k__BackingField", true);
            Set(service, "_scanUsers", 1);
            var vm = new DeviceListViewModel(0);
            vm.StartScanning(); vm.StartScanning();
            Check((int)Get(service, "_scanUsers") == 2, "one discovery reference per dialog");
            vm.StopScanning(); vm.Dispose(); vm.Dispose();
            Check((int)Get(service, "_scanUsers") == 1 && service.IsScanning, "closing dialog preserves monitor scan");

            const string signalKey = "System.Devices.Aep.SignalStrength";
            const string seenKey = "System.Devices.Aep.Bluetooth.LastSeenTime";
            var signal = new Dictionary<string, object> { [signalKey] = -50 };
            Call(service, "Upsert", Address, "Watch", (short)-100, "BLE", true, DateTime.MinValue, false);
            Call(service, "RecordWatcherSignal", Address, "BLE", signal, false);
            Check(service.GetDeviceByAddress(Address).LastSeen == DateTime.MinValue,
                "cached RSSI alone never makes a BLE device present");

            var oldObservation = DateTimeOffset.Now.AddMinutes(-2);
            signal[seenKey] = oldObservation;
            Call(service, "RecordWatcherSignal", Address, "BLE", signal, false);
            var cached = service.GetDeviceByAddress(Address);
            Check(cached.LastSeen == oldObservation.LocalDateTime && !cached.HasRecentSignal(DateTime.Now, 8),
                "replayed Bluetooth data retains its original age");

            var newObservation = DateTimeOffset.Now.AddSeconds(-2);
            signal[seenKey] = newObservation;
            Call(service, "RecordWatcherSignal", Address, "BLE", signal, false);
            var before = service.GetDeviceByAddress(Address);
            Check(before.LastSeen == newObservation.LocalDateTime && before.HasRecentSignal(DateTime.Now, 8),
                "a new BLE observation refreshes presence even when RSSI stays unchanged");
            Call(service, "Upsert", Address, null, (short)-75, "BLE", null, DateTime.Now, false);
            Check(before.Rssi == -50 && service.GetDeviceByAddress(Address).Rssi == -75, "published cache snapshots are immutable");
            var seen = service.GetDeviceByAddress(Address).LastSeen;
            Call(service, "Upsert", Address, "Cached metadata", (short)-100, "BLE", true, DateTime.MinValue, false);
            Call(service, "RecordWatcherSignal", Address, "BLE", signal, false);
            Check(service.GetDeviceByAddress(Address).LastSeen == seen && service.GetDeviceByAddress(Address).Rssi == -75,
                "metadata and older watcher signals cannot overwrite a newer advertisement");

            signal[seenKey] = DateTimeOffset.Now.AddMinutes(1);
            Call(service, "RecordWatcherSignal", Address, "BLE", signal, false);
            Check(service.GetDeviceByAddress(Address).LastSeen == seen, "future watcher timestamp is ignored");

            const string phone = "11:22:33:44:55:66";
            signal[seenKey] = newObservation;
            Call(service, "RecordWatcherSignal", phone, "Classic", signal, false);
            Check(service.GetDeviceByAddress(phone).LastSeen == newObservation.LocalDateTime,
                "Classic observations use the same Windows timestamp");
            signal.Remove(seenKey);
            signal[signalKey] = -101;
            Call(service, "RecordWatcherSignal", phone, "Classic", signal, true);
            Check(service.GetDeviceByAddress(phone).LastSeen > newObservation.LocalDateTime &&
                service.GetDeviceByAddress(phone).Rssi == -101,
                "Classic RSSI updates work without a timestamp and replace older stronger readings");
            service.AddManualDevice(Address, type: 1);
            Check(service.GetDeviceByAddress(Address).Type == "Classic", "manual type agrees with cached type");
            CheckManualBinding(service, phone);
            CheckBluetoothCacheCleanup(service);
            CheckPairingChanges(service);

            Set(service, "_lastAdvertisement", DateTime.Now.AddMinutes(-2));
            Set(service, "_startedAt", DateTime.Now.AddMinutes(-3));
            Set(service, "_stallSince", DateTime.MinValue);
            Check(service.LooksLikeScanStall(), "silent scan initially has recovery grace");
            Set(service, "_stallSince", DateTime.Now.AddSeconds(-13));
            Check(!service.LooksLikeScanStall(), "silence cannot keep absent devices present indefinitely");

            // Actual WinRT watcher creation on Windows; no paired connections or
            // credentials. A VM without Bluetooth may reject Start, which is caught.
            Set(service, "_lastAdvRestart", DateTime.Now.AddMinutes(-2));
            Call(service, "RestartAdvertisementWatcher", "regression smoke");
            var attempted = (DateTime)Get(service, "_lastAdvRestart");
            Check((DateTime.Now - attempted).TotalSeconds < 5, "recovery still attempted after grace expired");
            Call(service, "RestartAdvertisementWatcher", "cooldown smoke");
            Check((DateTime)Get(service, "_lastAdvRestart") == attempted, "recovery is rate limited");
            Set(service, "_lastAdvRestart", DateTime.Now.AddMinutes(-2));
            Call(service, "RestartAdvertisementWatcher", "retry smoke");
            Check((DateTime.Now - (DateTime)Get(service, "_lastAdvRestart")).TotalSeconds < 5, "recovery retries instead of permanently giving up");
            Call(service, "SetWatcherConnection", Address, "BLE", true);
            Call(service, "SetWatcherConnection", Address, "Classic", true);
            Call(service, "SetWatcherConnection", Address, "BLE", false);
            Check(service.IsAddressConnected(Address), "removing BLE endpoint preserves a live Classic connection");
            Call(service, "ClearWatcherConnections", "Classic");
            Check(!service.IsAddressConnected(Address) && !service.GetDeviceByAddress(Address).IsConnected,
                "clearing the last watcher drops the cached connection");
            Check(service.GetDeviceByAddress(Address).LastSeen == seen, "connection changes do not refresh RSSI age");

            var generation = (int)Get(service, "_scanGeneration");
            Set(service, "_pinnedAttachGeneration", generation);
            service.PinAddress(Address);
            Check((bool)Get(service, "_attachPinnedAgain"), "binding during an in-flight attach schedules another pass");

            Call(service, "SetWatcherConnection", Address, "BLE", true);
            Set(service, "_holdUntil", DateTime.Now.AddSeconds(4));
            service.StopScan();
            Check(!service.GetDeviceByAddress(Address).IsConnected && !service.IsAddressConnected(Address), "stop clears cached connection state");
            Check(!service.IsRefreshing, "stop clears scan recovery grace");

            // Simulate a stop/start while paired-device discovery from the old scan is in flight.
            var nextGeneration = (int)Get(service, "_scanGeneration");
            Set(service, "<IsScanning>k__BackingField", true);
            Set(service, "_pinnedAttachGeneration", nextGeneration);
            Call(service, "RecordPairedDevice", generation, phone, "Stale enumeration", "Classic");
            Call(service, "CompletePinnedAttach", generation);
            Check(service.GetDeviceByAddress(phone).Name != "Stale enumeration",
                "a stopped scan cannot publish paired devices into a newer scan");
            Check((int)Get(service, "_pinnedAttachGeneration") == nextGeneration,
                "an old attach cannot clear the new scan's in-flight attach");
            Console.WriteLine("Windows service smoke passed; real Bluetooth reception still needs hardware testing.");
        }
        finally { service.Dispose(); }
    }
}
