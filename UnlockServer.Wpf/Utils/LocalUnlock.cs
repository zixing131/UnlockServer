using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace UnlockServer
{
    /// <summary>
    /// 本机解锁：把 Windows 账号交给已注册的凭据提供程序，锁屏界面自动提交。
    /// </summary>
    public static class LocalUnlock
    {
        public const string ProviderGuid = "{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}";
        public const string EventName = "Global\\UnlockServer.UnlockPulse";
        public const string InstallArg = "--install-local-unlock";
        public const string UninstallArg = "--uninstall-local-unlock";
        private const string ProviderRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\";
        private const string ProviderComKey = @"CLSID\" + ProviderGuid;
        private const string StageSuffix = ".tmp";

        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "UnlockServer");

        private static EventWaitHandle _pulse;

        public static string CredPath => Path.Combine(DataDir, "local.cred");
        public static string RequestPath => Channel(WanClient.CurrentSessionId).PathFor("req");
        public static string WarnPath => Channel(WanClient.CurrentSessionId).PathFor("warn");
        public static string CancelPath => Channel(WanClient.CurrentSessionId).PathFor("cancel");
        public static string NowPath => Channel(WanClient.CurrentSessionId).PathFor("now");
        public static string HintPath => Channel(WanClient.CurrentSessionId).PathFor("hint");
        private static SessionUnlockChannel Channel(uint sessionId) => new SessionUnlockChannel(DataDir, sessionId);

        public static string ProviderDllName = "UnlockServer.Provider.dll";

        public static bool AutoUpdatedOnStartup { get; private set; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        private const uint MoveFileDelayUntilReboot = 0x4;

        public static bool IsAdministrator()
        {
            try
            {
                var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsProviderRegistered()
        {
            try
            {
                return RegistryKeyExists(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid);
            }
            catch
            {
                return false;
            }
        }

        public static bool HasSavedCredential()
        {
            return File.Exists(CredPath);
        }

        internal static bool HasLocalUnlockArtifacts()
        {
            var installed = GetSecureDllPath();
            if (HasSavedCredential() || File.Exists(installed)) return true;
            try
            {
                return FindFileStages(CredPath).Any() || FindFileStages(installed).Any() ||
                    RegistryKeyExists(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid) ||
                    RegistryKeyExists(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid.Trim('{', '}')) ||
                    RegistryKeyExists(RegistryHive.ClassesRoot, ProviderComKey);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"检查本机解锁卸载状态失败: {ex.Message}");
                return true;
            }
        }

        private static bool RegistryKeyExists(RegistryHive hive, string path)
        {
            using (var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var key = root.OpenSubKey(path))
                return key != null;
        }

        public static bool CanUnlock()
        {
            return IsProviderRegistered() && HasSavedCredential();
        }

        public static string GetInstalledProviderVersion() => ReadProviderVersion(GetSecureDllPath());

        public static string GetPackagedProviderVersion() => ReadProviderVersion(FindProviderDll());

        internal static string ReadProviderVersion(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0)
                    return "";
                return $"v{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
            }
            catch
            {
                return "";
            }
        }

        public static string StatusText()
        {
            if (CanUnlock())
            {
                if (IsProviderUpdateAvailable())
                {
                    var next = GetPackagedProviderVersion();
                    return string.IsNullOrEmpty(next)
                        ? "本机解锁已启用（检测到新版组件，请更新）"
                        : $"本机解锁已启用（发现新版组件 {next}，请更新）";
                }
                var current = GetInstalledProviderVersion();
                return string.IsNullOrEmpty(current)
                    ? "本机解锁已启用"
                    : $"本机解锁已启用（组件 {current}）";
            }
            if (IsProviderRegistered() && !HasSavedCredential())
                return "组件已安装，请填写 Windows 密码";
            if (HasLocalUnlockArtifacts())
                return "本机解锁仍有残留，请重试卸载";
            return "尚未安装本机解锁组件";
        }

        public static void ResolveIdentity(string usernameOverride, out string domain, out string username, out string sid)
        {
            domain = ".";
            username = usernameOverride ?? "";
            sid = "";
            try
            {
                var id = WindowsIdentity.GetCurrent();
                sid = id.User?.Value ?? "";
                var name = id.Name ?? "";

                if (!string.IsNullOrWhiteSpace(usernameOverride) && usernameOverride.IndexOf('\\') > 0)
                {
                    var i = usernameOverride.IndexOf('\\');
                    domain = usernameOverride.Substring(0, i);
                    username = usernameOverride.Substring(i + 1);
                    return;
                }

                var slash = name.IndexOf('\\');
                if (slash > 0)
                {
                    domain = name.Substring(0, slash);
                    if (string.IsNullOrWhiteSpace(username))
                        username = name.Substring(slash + 1);
                }
                else if (string.IsNullOrWhiteSpace(username))
                {
                    username = Environment.UserName;
                }

                if (string.IsNullOrEmpty(domain))
                    domain = ".";
            }
            catch
            {
                if (string.IsNullOrEmpty(username))
                    username = Environment.UserName;
            }
        }

        public static bool SaveCredential(string username, string password)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                ResolveIdentity(username, out var domain, out var user, out var sid);
                var payload = domain + "\n" + user + "\n" + (password ?? "") + "\n" + sid;
                var bytes = Encoding.UTF8.GetBytes(payload);
                var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.LocalMachine);
                WriteCredentialAtomically(CredPath, protectedBytes);
                LogHelper.WriteLine($"已保存本机解锁凭据: {domain}\\{user}");
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"保存本机解锁凭据失败: {ex.Message}");
                return false;
            }
        }

        private static void WriteCredentialAtomically(string path, byte[] protectedBytes)
        {
            var stage = CreateStagePath(path);
            bool ownsStage = false;
            try
            {
                using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsStage = true;
                    file.Write(protectedBytes, 0, protectedBytes.Length);
                    file.Flush(true);
                }

                if (File.Exists(path))
                    File.Replace(stage, path, null);
                else
                    File.Move(stage, path);
                ownsStage = false;
            }
            finally
            {
                if (ownsStage)
                    TryDeleteFile(stage);
            }
        }

        private static string CreateStagePath(string path) => path + "." + Guid.NewGuid().ToString("N") + StageSuffix;

        private static IEnumerable<string> FindFileStages(string destination)
        {
            var prefix = Path.GetFileName(destination) + ".";
            try
            {
                return Directory.GetFiles(Path.GetDirectoryName(destination), prefix + "*" + StageSuffix)
                    .Where(path =>
                    {
                        var name = Path.GetFileNameWithoutExtension(path);
                        return string.Equals(Path.GetExtension(path), StageSuffix, StringComparison.OrdinalIgnoreCase) &&
                            name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                            Guid.TryParseExact(name.Substring(prefix.Length), "N", out _);
                    });
            }
            catch (DirectoryNotFoundException) { return Array.Empty<string>(); }
        }

        private static bool TryRemovePublishedFiles(string path)
        {
            var removed = TryDeleteFile(path);
            foreach (var stage in FindFileStages(path))
                removed &= TryDeleteFile(stage);
            return removed;
        }

        public static EventWaitHandle EnsurePulseEvent()
        {
            if (_pulse != null) return _pulse;
            try
            {
                var sec = new EventWaitHandleSecurity();
                sec.AddAccessRule(new EventWaitHandleAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    EventWaitHandleRights.FullControl,
                    AccessControlType.Allow));
                bool created;
                _pulse = new EventWaitHandle(false, EventResetMode.AutoReset, EventName, out created, sec);
                LogHelper.WriteLine(created ? "已创建解锁事件" : "已打开解锁事件");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"创建解锁事件失败: {ex.Message}");
            }
            return _pulse;
        }

        private static void Pulse()
        {
            try { EnsurePulseEvent()?.Set(); }
            catch { }
        }

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        public static void WriteUnlockWarn(int seconds)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var duration = Math.Max(1, seconds);
                var started = GetTickCount64();
                var expiry = DateTime.UtcNow.AddSeconds(duration).Ticks;
                var deadline = started + (ulong)duration * 1000;
                TryDeleteFile(CancelPath);
                Channel(WanClient.CurrentSessionId).ClearFinishedClickHint();
                // The first field is the deadline understood by older providers.
                File.WriteAllText(WarnPath, string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}", expiry, started, deadline), Encoding.ASCII);
                Pulse();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"写入解锁提示失败: {ex.Message}");
            }
        }

        public static void ClearUnlockWarn()
        {
            TryDeleteFile(WarnPath);
            Pulse();
        }

        public static bool ConsumeUnlockCancel()
        {
            if (!File.Exists(CancelPath))
                return false;
            TryDeleteFile(CancelPath);
            TryDeleteFile(WarnPath);
            Pulse();
            return true;
        }

        public static bool ConsumeUnlockNow(out uint sessionId, out Guid clickId)
        {
            // 只接收当前物理控制台上的点击；远程会话不能借本机蓝牙发起登录。
            sessionId = WanClient.WTSGetActiveConsoleSessionId();
            clickId = Guid.Empty;
            return sessionId != uint.MaxValue && Channel(sessionId).ConsumeClick(out clickId);
        }

        public static void WriteUnlockHint(string code, uint sessionId, Guid clickId)
        {
            try
            {
                if (Channel(sessionId).WriteClickHint(clickId, code))
                    Pulse();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"写入解锁提示失败: {ex.Message}");
            }
        }

        public static void ClearUnlockHint()
        {
            if (Channel(WanClient.CurrentSessionId).ClearFinishedClickHint())
                Pulse();
        }

        public static bool RequestUnlock(uint? targetSessionId = null, CancellationToken cancellation = default)
        {
            var sessionId = targetSessionId ?? WanClient.CurrentSessionId;
            try
            {
                if (cancellation.IsCancellationRequested || !CanUnlock() || sessionId == uint.MaxValue) return false;
                if (targetSessionId.HasValue && sessionId != WanClient.WTSGetActiveConsoleSessionId())
                    return false;

                LogHelper.WriteLine($"请求本机解锁：进程会话 {WanClient.CurrentSessionId}，目标会话 {sessionId}");
                var ok = Channel(sessionId).Request(Pulse, cancellation: cancellation);
                if (cancellation.IsCancellationRequested) return false;
                LogHelper.WriteLine(ok ? $"会话 {sessionId} 已确认解锁" :
                    $"会话 {sessionId} 未确认解锁：认证失败或等待超时；请确认主程序与锁屏组件均已更新并重新加载");
                return ok;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"请求会话 {sessionId} 解锁失败: {ex.Message}");
                return false;
            }
        }

        public static bool RelaunchElevatedToInstall()
        {
            if (IsAdministrator())
                return RunElevatedInstall() == 0 && IsProviderRegistered();

            try
            {
                var exe = Process.GetCurrentProcess().MainModule.FileName;
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = InstallArg,
                    UseShellExecute = true,
                    Verb = "runas"
                };
                var p = Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit(60000);
                return p.ExitCode == 0 && IsProviderRegistered();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"提权安装本机解锁失败: {ex.Message}");
                return false;
            }
        }

        public static void EnsureInstalled()
        {
            try
            {
                EnsurePulseEvent();
                if (!IsAdministrator()) return;
                if (!IsProviderRegistered()) return;

                if (IsProviderUpdateAvailable())
                {
                    if (RunElevatedInstall() == 0)
                    {
                        AutoUpdatedOnStartup = true;
                        LogHelper.WriteLine($"启动时已自动更新本机解锁组件: {GetInstalledProviderVersion()}");
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"检查本机解锁组件失败: {ex.Message}");
            }
        }

        internal static bool IsProviderUpdateAvailable()
            => ShouldUpdateProvider(FindProviderDll(), GetSecureDllPath());

        private static bool ShouldUpdateProvider(string packaged, string installed)
        {
            if (!File.Exists(packaged)) return false;
            if (!File.Exists(installed)) return true;
            using (var sha = SHA256.Create())
            using (var source = File.OpenRead(packaged))
            using (var target = File.OpenRead(installed))
            {
                return source.Length != target.Length ||
                    !sha.ComputeHash(source).SequenceEqual(sha.ComputeHash(target));
            }
        }

        public static bool RelaunchElevatedToUninstall()
        {
            if (IsAdministrator())
                return RunElevatedUninstall() == 0 && !HasLocalUnlockArtifacts();

            try
            {
                var exe = Process.GetCurrentProcess().MainModule.FileName;
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = UninstallArg,
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using (var p = Process.Start(psi))
                    return p != null && p.WaitForExit(60000) && p.ExitCode == 0 && !HasLocalUnlockArtifacts();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"提权卸载本机解锁失败: {ex.Message}");
                return false;
            }
        }

        public static int RunElevatedUninstall()
        {
            try
            {
                var removed = UnregisterProvider();
                removed &= RemoveLegacyProviderKey();
                removed &= TryRemovePublishedFiles(CredPath);
                TryDeleteFile(RequestPath);
                TryDeleteFile(WarnPath);
                TryDeleteFile(CancelPath);
                TryDeleteFile(NowPath);
                TryDeleteFile(HintPath);
                if (Directory.Exists(DataDir))
                {
                    foreach (var file in Directory.GetFiles(DataDir, "unlock.*"))
                    {
                        var parts = Path.GetFileName(file).Split('.');
                        var kind = parts[parts.Length - 1];
                        bool claimedClick = kind.StartsWith("now-", StringComparison.Ordinal) &&
                            Guid.TryParseExact(kind.Substring(4), "N", out _);
                        uint session;
                        if ((parts.Length == 2 || (parts.Length == 3 && uint.TryParse(parts[1], out session))) &&
                            (claimedClick || kind == "req" || kind == "req-lock" || kind == "result" || kind == "now" ||
                                kind == "warn" || kind == "cancel" || kind == "hint"))
                            TryDeleteFile(file);
                    }
                }
                TryDeleteFile(Path.Combine(DataDir, "provider.log"));

                var dest = GetSecureDllPath();
                CleanupRetiredFiles(dest);
                removed &= TryRemovePublishedFiles(dest);
                try
                {
                    var dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                        Directory.GetFileSystemEntries(dir).Length == 0)
                    {
                        Directory.Delete(dir);
                    }
                }
                catch { }

                if (removed && !HasLocalUnlockArtifacts())
                {
                    LogHelper.WriteLine("本机解锁组件已卸载");
                    return 0;
                }

                LogHelper.WriteLine("本机解锁卸载未完成，仍需清理组件或已保存的密码。");
                return 1;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"卸载本机解锁失败: {ex.Message}");
                return 1;
            }
        }

        private static bool TryDeleteFile(string path)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"删除失败 {path}: {ex.Message}");
                return false;
            }
        }

        private static bool UnregisterProvider()
        {
            var providerRemoved = TryDeleteRegistryTree(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid);
            var comRemoved = TryDeleteRegistryTree(RegistryHive.ClassesRoot, ProviderComKey);
            return providerRemoved && comRemoved;
        }

        public static int RunElevatedInstall()
        {
            bool hadProviderKey = false, hadComKey = false, registrationAttempted = false;
            try
            {
                var dll = FindProviderDll();
                if (string.IsNullOrEmpty(dll) || !File.Exists(dll))
                {
                    LogHelper.WriteLine("未找到 UnlockServer.Provider.dll，请先编译凭据提供程序。");
                    return 2;
                }

                Directory.CreateDirectory(DataDir);
                GrantUsersModify(DataDir);

                var dest = GetSecureDllPath();
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                hadProviderKey = RegistryKeyExists(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid);
                hadComKey = RegistryKeyExists(RegistryHive.ClassesRoot, ProviderComKey);
                EnsurePulseEvent();
                PublishProviderDll(dll, dest, ProtectDllAcl, () =>
                {
                    registrationAttempted = true;
                    RegisterProvider(dest);
                });

                RemoveLegacyProviderKey();
                LogHelper.WriteLine("本机解锁组件已注册: " + dest);
                return 0;
            }
            catch (Exception ex)
            {
                if (registrationAttempted)
                {
                    if (!hadProviderKey)
                        TryDeleteRegistryTree(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid);
                    if (!hadComKey)
                        TryDeleteRegistryTree(RegistryHive.ClassesRoot, ProviderComKey);
                }
                LogHelper.WriteLine($"安装本机解锁失败: {ex.Message}");
                return 1;
            }
        }

        private static void PublishProviderDll(string packaged, string installed, Action<string> secureStage, Action register)
        {
            var stage = CreateStagePath(installed);
            try
            {
                File.Copy(packaged, stage, false);
                secureStage(stage);
                // Keep the installed file available until permissions and registration are ready.
                register();
                if (File.Exists(installed))
                {
                    try
                    {
                        File.Replace(stage, installed, null);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // 若其他会话的 LogonUI 正占用旧 DLL，Windows 允许将已加载 DLL 重命名后放入新文件，旧文件待重启清理。
                        var retired = installed + "." + Guid.NewGuid().ToString("N") + ".old";
                        File.Move(installed, retired);
                        File.Move(stage, installed);
                        MoveFileExW(retired, null, MoveFileDelayUntilReboot);
                    }
                }
                else
                {
                    File.Move(stage, installed);
                }
                CleanupRetiredFiles(installed);
            }
            finally
            {
                TryDeleteFile(stage);
            }
        }

        private static void CleanupRetiredFiles(string destination)
        {
            try
            {
                var dir = Path.GetDirectoryName(destination);
                var prefix = Path.GetFileName(destination) + ".";
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                foreach (var old in Directory.GetFiles(dir, prefix + "*.old"))
                    TryDeleteFile(old);
            }
            catch { }
        }

        private static string FindProviderDll()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new[]
            {
                Path.Combine(dir, ProviderDllName),
                Path.Combine(dir, "x64", ProviderDllName),
#if DEBUG
                Path.Combine(dir, "..", "..", "..", "UnlockServer.Provider", "bin", "Debug", ProviderDllName)
#else
                Path.Combine(dir, "..", "..", "..", "UnlockServer.Provider", "bin", "Release", ProviderDllName)
#endif
            };
            foreach (var path in candidates)
            {
                var full = Path.GetFullPath(path);
                if (File.Exists(full)) return full;
            }
            return candidates[0];
        }

        private static void GrantUsersModify(string path)
        {
            var dir = new DirectoryInfo(path);
            var acl = dir.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dir.SetAccessControl(acl);
        }

        private static string GetSecureDllPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "UnlockServer",
                ProviderDllName);
        }

        private static void ProtectDllAcl(string filePath)
        {
            var file = new FileInfo(filePath);
            var acl = file.GetAccessControl();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            file.SetAccessControl(acl);

            var dir = file.Directory;
            if (dir != null)
            {
                var dirAcl = dir.GetAccessControl();
                dirAcl.SetAccessRuleProtection(true, false);
                dirAcl.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                dirAcl.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                dirAcl.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                dir.SetAccessControl(dirAcl);
            }
        }

        private static bool RemoveLegacyProviderKey()
            => TryDeleteRegistryTree(RegistryHive.LocalMachine, ProviderRegistryPath + ProviderGuid.Trim('{', '}'));

        private static bool TryDeleteRegistryTree(RegistryHive hive, string path)
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                    root.DeleteSubKeyTree(path, false);
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"删除注册项失败 {path}: {ex.Message}");
                return false;
            }
        }

        private static void RegisterProvider(string dllPath)
        {
            using (var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64))
            using (var clsid = classes.CreateSubKey(ProviderComKey))
            {
                clsid.SetValue(null, "UnlockServer Credential Provider");
                using (var inproc = clsid.CreateSubKey("InprocServer32"))
                {
                    inproc.SetValue(null, dllPath);
                    inproc.SetValue("ThreadingModel", "Apartment");
                }
            }

            using (var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var cp = lm.CreateSubKey(ProviderRegistryPath + ProviderGuid))
            {
                cp.SetValue(null, "UnlockServer");
            }
        }
    }
}
