using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace UnlockServer
{
    /// <summary>
    /// 远程解锁客户端
    /// </summary>
    internal class WanClient
    {
        private static readonly object ConfigLock = new object();
        private static (string Host, int Port, string Username, string Password) _config = ("127.0.0.1", -1, "", "");

        private static (string Host, int Port, string Username, string Password) GetConfig()
        {
            lock (ConfigLock) return _config;
        }

        #region Win32 API

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LockWorkStation();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, char[] pvInfo, int nLength, out int lpnLengthNeeded);

        [DllImport("Wtsapi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint SessionId, WTS_INFO_CLASS WTSInfoClass, ref IntPtr ppBuffer, ref uint pBytesReturned);

        [DllImport("Wtsapi32.dll", CharSet = CharSet.Unicode)]
        public static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("Kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern uint WTSGetActiveConsoleSessionId();

        #endregion

        #region 枚举和结构体

        public enum WTS_INFO_CLASS
        {
            WTSInitialProgram,
            WTSApplicationName,
            WTSWorkingDirectory,
            WTSOEMId,
            WTSSessionId,
            WTSUserName,
            WTSWinStationName,
            WTSDomainName,
            WTSConnectState,
            WTSClientBuildNumber,
            WTSClientName,
            WTSClientDirectory,
            WTSClientProductId,
            WTSClientHardwareId,
            WTSClientAddress,
            WTSClientDisplay,
            WTSClientProtocolType,
            WTSIdleTime,
            WTSLogonTime,
            WTSIncomingBytes,
            WTSOutgoingBytes,
            WTSIncomingFrames,
            WTSOutgoingFrames,
            WTSClientInfo,
            WTSSessionInfo,
            WTSSessionInfoEx,
            WTSConfigInfo,
            WTSValidationInfo,
            WTSSessionAddressV4,
            WTSIsRemoteSession
        }

        public enum WTS_CONNECTSTATE_CLASS
        {
            WTSActive,
            WTSConnected,
            WTSConnectQuery,
            WTSShadow,
            WTSDisconnected,
            WTSIdle,
            WTSListen,
            WTSReset,
            WTSDown,
            WTSInit,
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WTSINFOEXW
        {
            public int Level;
            public WTSINFOEX_LEVEL_W Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WTSINFOEX_LEVEL_W
        {
            public WTSINFOEX_LEVEL1_W WTSInfoExLevel1;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WTSINFOEX_LEVEL1_W
        {
            public int SessionId;
            public WTS_CONNECTSTATE_CLASS SessionState;
            public int SessionFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 33)]
            public string WinStationName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)]
            public string UserName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 18)]
            public string DomainName;
            public LARGE_INTEGER LogonTime;
            public LARGE_INTEGER ConnectTime;
            public LARGE_INTEGER DisconnectTime;
            public LARGE_INTEGER LastInputTime;
            public LARGE_INTEGER CurrentTime;
            public uint IncomingBytes;
            public uint OutgoingBytes;
            public uint IncomingFrames;
            public uint OutgoingFrames;
            public uint IncomingCompressedBytes;
            public uint OutgoingCompressedBytes;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct LARGE_INTEGER
        {
            [FieldOffset(0)]
            uint LowPart;
            [FieldOffset(4)]
            int HighPart;
            [FieldOffset(0)]
            long QuadPart;
        }

        #endregion

        /// <summary>
        /// 检查配置是否有效
        /// </summary>
        public static bool isConfigVal()
        {
            var config = GetConfig();
            return IsRemoteUnlockConfigured(config.Host, config.Port, config.Username, config.Password);
        }

        internal static bool IsRemoteUnlockConfigured(string host, int port, string username, string password) =>
            port > 0 && !string.IsNullOrEmpty(host) &&
            !string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password);

        /// <summary>
        /// 异步探测解锁服务端口是否可连，不阻塞 UI 线程，不发送凭据。
        /// </summary>
        public static async System.Threading.Tasks.Task<(bool Ok, string Message)> TestServerAsync()
        {
            return await System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    reloadConfig();
                    var (ip, port, _, _) = GetConfig();
                    if (string.IsNullOrEmpty(ip) || port <= 0)
                        return (false, "请先填写服务器地址和端口");

                    using (var client = new System.Net.Sockets.TcpClient())
                    {
                        var connectTask = client.ConnectAsync(ip, port);
                        var timeoutTask = System.Threading.Tasks.Task.Delay(2000);
                        var finished = await System.Threading.Tasks.Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false);
                        if (finished != connectTask)
                        {
                            // 关闭 socket 以中止正在进行的异步连接并吞掉后续异常
                            try { client.Close(); } catch { }
                            _ = connectTask.ContinueWith(t => { var _ = t.Exception; },
                                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                            return (false, $"无法连接 {ip}:{port}，请先启动远程解锁服务");
                        }
                        await connectTask.ConfigureAwait(false);
                    }

                    return (true, $"已连接到 {ip}:{port}");
                }
                catch (Exception ex)
                {
                    return (false, $"连接失败: {ex.Message}");
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// 仅探测解锁服务端口是否可连，不发送凭据。
        /// </summary>
        public static bool TestServer(out string message)
        {
            try
            {
                reloadConfig();
                var (ip, port, _, _) = GetConfig();
                if (string.IsNullOrEmpty(ip) || port <= 0)
                {
                    message = "请先填写服务器地址和端口";
                    return false;
                }

                using (var client = new System.Net.Sockets.TcpClient())
                {
                    var ar = client.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(2000))
                    {
                        message = $"无法连接 {ip}:{port}，请先启动远程解锁服务";
                        return false;
                    }
                    client.EndConnect(ar);
                }

                message = $"已连接到 {ip}:{port}";
                return true;
            }
            catch (Exception ex)
            {
                message = $"连接失败: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 重新加载配置
        /// </summary>
        public static void reloadConfig()
        {
            try
            {
                var previous = GetConfig();
                var ip = OperateIniFile.ReadSafeString("setting", "ip", previous.Host);
                var port = int.Parse(OperateIniFile.ReadSafeString("setting", "pt", "2084"));
                var username = OperateIniFile.ReadSafeString("setting", "us", "");
                var password = OperateIniFile.ReadSafeString("setting", "pd", "");
                lock (ConfigLock) _config = (ip, port, username, password);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"重新加载配置失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 解锁电脑
        /// </summary>
        public static bool UnlockPc(CancellationToken cancellation = default)
        {
            try
            {
                var config = GetConfig();
                if (string.IsNullOrEmpty(config.Host) || config.Port <= 0 ||
                    string.IsNullOrEmpty(config.Username) || string.IsNullOrEmpty(config.Password))
                {
                    return false;
                }
                return UnlockPc(config.Host, config.Port, config.Username, config.Password, cancellation);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"解锁电脑失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 解锁电脑（带参数）
        /// </summary>
        public static bool UnlockPc(string ip, int port, string username, string pwd, CancellationToken cancellation = default)
        {
            try
            {
                var data = RemoteUnlockPayload.Serialize(username, pwd);
                return SslTcpClient.RunClient(ip, port, data, cancellation);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"解锁电脑失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 锁定电脑
        /// </summary>
        public static bool LockPc()
        {
#if DEBUG
            LogHelper.WriteLine("调用锁定设备功能");
#endif
            if (LockWorkStation()) return true;
            LogHelper.WriteLine($"Windows 未接受锁屏请求，错误码: {Marshal.GetLastWin32Error()}");
            return false;
        }

        /// <summary>
        /// 检查会话是否已锁定
        /// </summary>
        public static uint CurrentSessionId => (uint)Process.GetCurrentProcess().SessionId;

        public static bool IsSessionLocked() => QueryCurrentSessionLocked() ?? false;

        internal static bool? QueryCurrentSessionLocked() => QuerySessionLocked(CurrentSessionId);

        internal static bool? QuerySessionLocked(uint sessionId)
        {
            if (sessionId == uint.MaxValue) return null;
            // 输入桌面属于当前进程，绝不能拿远程桌面的 Default 推断另一会话已解锁。
            if (sessionId == CurrentSessionId)
            {
                try
                {
                    if (TryGetInputDesktopName(out var name))
                    {
                        if (name.Equals("Winlogon", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Disconnect", StringComparison.OrdinalIgnoreCase)) return true;
                        if (name.Equals("Default", StringComparison.OrdinalIgnoreCase)) return false;
                    }
                }
                catch { }
            }

            IntPtr infoBuffer = IntPtr.Zero;
            uint bytes = 0;
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSSessionInfoEx,
                    ref infoBuffer, ref bytes) || infoBuffer == IntPtr.Zero || bytes < Marshal.SizeOf(typeof(WTSINFOEXW)))
                    return null;
                var info = Marshal.PtrToStructure<WTSINFOEXW>(infoBuffer);
                if (info.Level != 1) return null;
                var flags = info.Data.WTSInfoExLevel1.SessionFlags;
                if (flags == 0) return true;
                if (flags == 1) return false;
            }
            catch (Exception ex) { LogHelper.WriteLine($"检查会话 {sessionId} 锁定状态失败: {ex.Message}"); }
            finally { if (infoBuffer != IntPtr.Zero) WTSFreeMemory(infoBuffer); }
            return null;
        }

        private static bool TryGetInputDesktopName(out string name)
        {
            name = null;
            const uint DESKTOP_READOBJECTS = 0x0001;
            const int UOI_NAME = 2;
            var h = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (h == IntPtr.Zero) return false;
            try
            {
                var buffer = new char[256];
                if (!GetUserObjectInformation(h, UOI_NAME, buffer, buffer.Length * 2, out _))
                    return false;
                name = new string(buffer).TrimEnd('\0');
                return !string.IsNullOrEmpty(name);
            }
            finally
            {
                CloseDesktop(h);
            }
        }
    }
}

