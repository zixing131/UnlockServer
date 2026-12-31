using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace UnlockServer.Services
{
    /// <summary>
    /// 基于 Windows CfgMgr32 (GUID_BLUETOOTH_HCI_EVENT) 与 bthprops (BluetoothGetDeviceInfo)
    /// 的内核级蓝牙链路监听与状态查询：
    /// 1. 毫秒级接收蓝牙 ACL/LE 连接与断开事件，避免 WinRT 缓存延迟或丢事件；
    /// 2. 监听蓝牙适配器插拔/开关，适配器恢复时立即重建扫描；
    /// 3. 直接向本机蓝牙驱动查询配对设备的真实连接状态，不发起主动寻呼（不耗电）。
    /// </summary>
    internal sealed class BluetoothLinkMonitor : IDisposable
    {
        private static readonly Guid GuidBthportDeviceInterface = new Guid("0850302A-B344-4FDA-9BE9-90576B8D46F0");
        private static readonly Guid GuidBluetoothHciEvent = new Guid("FC240062-1541-49BE-B463-84C4DCD7BF7F");

        private const uint CrSuccess = 0;
        private const uint CrBufferSmall = 0x0000001A;
        private const uint ErrorSuccess = 0;

        private const uint CmNotifyFilterTypeDeviceInterface = 0;
        private const uint CmNotifyFilterTypeDeviceHandle = 1;

        private const uint CmNotifyActionDeviceInterfaceArrival = 0;
        private const uint CmNotifyActionDeviceRemoveComplete = 5;
        private const uint CmNotifyActionDeviceCustomEvent = 6;

        private const uint FileReadAttributes = 0x00000080;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        private const int EventGuidOffset = 8;
        private const int SymbolicLinkOffset = 24;
        private const int DataSizeOffset = 28;
        private const int DataOffset = 32;
        private const int HciEventMinBytes = 10;

        internal const byte HciConnectionTypeAcl = 1;
        internal const byte HciConnectionTypeLe = 3;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint CmNotifyCallback(
            IntPtr hNotify,
            IntPtr context,
            uint action,
            IntPtr eventData,
            uint eventDataSize);

        [StructLayout(LayoutKind.Explicit, Size = 416)]
        private struct CmNotifyFilter
        {
            [FieldOffset(0)] public uint cbSize;
            [FieldOffset(4)] public uint Flags;
            [FieldOffset(8)] public uint FilterType;
            [FieldOffset(12)] public uint Reserved;
            [FieldOffset(16)] public Guid ClassGuid;
            [FieldOffset(16)] public IntPtr hTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BluetoothFindRadioParams
        {
            public uint dwSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemTime
        {
            public ushort wYear, wMonth, wDayOfWeek, wDay;
            public ushort wHour, wMinute, wSecond, wMilliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BluetoothDeviceInfo
        {
            public uint dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
            public SystemTime stLastSeen;
            public SystemTime stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            public string szName;
        }

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Register_Notification(
            ref CmNotifyFilter pFilter,
            IntPtr pContext,
            CmNotifyCallback pCallback,
            out IntPtr pNotifyContext);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Unregister_Notification(IntPtr notifyContext);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_List_SizeW(
            out uint pulLen,
            ref Guid interfaceClassGuid,
            string pDeviceId,
            uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_ListW(
            ref Guid interfaceClassGuid,
            string pDeviceId,
            char[] buffer,
            uint bufferLen,
            uint ulFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstRadio(
            ref BluetoothFindRadioParams pbtfrp,
            out IntPtr phRadio);

        [DllImport("bthprops.cpl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

        [DllImport("bthprops.cpl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BluetoothFindRadioClose(IntPtr hFind);

        [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)]
        private static extern uint BluetoothGetDeviceInfo(IntPtr hRadio, ref BluetoothDeviceInfo pbtdi);

        private enum WorkKind
        {
            AddRadio,
            RemoveRadio
        }

        private struct WorkItem
        {
            public WorkKind Kind;
            public string Path;
            public IntPtr Notify;
        }

        private readonly object _stateLock = new object();
        private readonly Dictionary<string, IntPtr> _radios = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        private readonly BlockingCollection<WorkItem> _work = new BlockingCollection<WorkItem>();
        private readonly CmNotifyCallback _callback;
        private readonly Action<string, byte, bool> _onHciLinkChanged;
        private readonly Action<bool> _onRadioChanged;
        private IntPtr _interfaceNotify;
        private Thread _worker;
        private bool _disposed;

        public bool HasActiveRadio
        {
            get
            {
                lock (_stateLock)
                    return !_disposed && _radios.Count > 0;
            }
        }

        public BluetoothLinkMonitor(Action<string, byte, bool> onHciLinkChanged, Action<bool> onRadioChanged)
        {
            _onHciLinkChanged = onHciLinkChanged;
            _onRadioChanged = onRadioChanged;
            _callback = OnNotify;
        }

        public void Start()
        {
            lock (_stateLock)
            {
                if (_disposed || _worker != null) return;
                _worker = new Thread(RunWorker)
                {
                    IsBackground = true,
                    Name = "bt-hci-link"
                };
                _worker.Start();
            }

            try
            {
                var filter = new CmNotifyFilter
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(CmNotifyFilter)),
                    FilterType = CmNotifyFilterTypeDeviceInterface,
                    ClassGuid = GuidBthportDeviceInterface
                };
                if (CM_Register_Notification(ref filter, IntPtr.Zero, _callback, out var notify) == CrSuccess)
                    _interfaceNotify = notify;

                foreach (var path in GetRadioInterfaces())
                    AddRadio(path, emitArrival: false);

                LogHelper.WriteLine($"蓝牙内核链路监听已启动，适配器数量: {RadioCount}");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"启动蓝牙内核链路监听失败: {ex.Message}");
            }
        }

        private int RadioCount
        {
            get
            {
                lock (_stateLock)
                    return _radios.Count;
            }
        }

        /// <summary>
        /// 在所有已启用蓝牙适配器上查询经典配对设备的实时连接状态（不发起主动连接/寻呼）。
        /// 返回 true 表示在某适配器上找到了该设备。
        /// </summary>
        public static bool TryQueryClassicConnected(string address, out bool connected)
        {
            connected = false;
            var raw = BluetoothDiscover.ParseBluetoothAddress(address);
            if (raw == 0) return false;

            try
            {
                var findParams = new BluetoothFindRadioParams
                {
                    dwSize = (uint)Marshal.SizeOf(typeof(BluetoothFindRadioParams))
                };
                var findHandle = BluetoothFindFirstRadio(ref findParams, out var radioHandle);
                if (findHandle == IntPtr.Zero) return false;

                bool foundAny = false;
                try
                {
                    while (true)
                    {
                        if (radioHandle != IntPtr.Zero)
                        {
                            try
                            {
                                var info = new BluetoothDeviceInfo
                                {
                                    dwSize = (uint)Marshal.SizeOf(typeof(BluetoothDeviceInfo)),
                                    Address = raw
                                };
                                if (BluetoothGetDeviceInfo(radioHandle, ref info) == ErrorSuccess)
                                {
                                    foundAny = true;
                                    if (info.fConnected)
                                    {
                                        connected = true;
                                        return true;
                                    }
                                }
                            }
                            finally
                            {
                                CloseHandle(radioHandle);
                            }
                        }

                        if (!BluetoothFindNextRadio(findHandle, out radioHandle))
                            break;
                    }
                }
                finally
                {
                    BluetoothFindRadioClose(findHandle);
                }

                return foundAny;
            }
            catch
            {
                return false;
            }
        }

        private void RunWorker()
        {
            try
            {
                foreach (var item in _work.GetConsumingEnumerable())
                {
                    if (item.Kind == WorkKind.AddRadio)
                        AddRadio(item.Path, emitArrival: true);
                    else if (item.Kind == WorkKind.RemoveRadio)
                        RemoveRadio(item.Notify);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"蓝牙链路工作线程异常: {ex.Message}");
            }
        }

        private uint OnNotify(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize)
        {
            try
            {
                if (eventData == IntPtr.Zero) return 0;

                if (action == CmNotifyActionDeviceCustomEvent)
                {
                    if (eventDataSize < DataOffset + HciEventMinBytes) return 0;
                    if (!ReadGuid(eventData, EventGuidOffset).Equals(GuidBluetoothHciEvent)) return 0;

                    var dataSize = unchecked((uint)Marshal.ReadInt32(eventData, DataSizeOffset));
                    if (dataSize < HciEventMinBytes) return 0;

                    var rawAddress = unchecked((ulong)Marshal.ReadInt64(eventData, DataOffset));
                    var connectionType = Marshal.ReadByte(eventData, DataOffset + 8);
                    var connected = Marshal.ReadByte(eventData, DataOffset + 9) != 0;
                    if (connectionType == HciConnectionTypeAcl || connectionType == HciConnectionTypeLe)
                    {
                        var address = BluetoothDiscover.FormatFromUlong(rawAddress);
                        if (!string.IsNullOrEmpty(address))
                            _onHciLinkChanged?.Invoke(address, connectionType, connected);
                    }
                }
                else if (action == CmNotifyActionDeviceInterfaceArrival)
                {
                    if (eventDataSize < SymbolicLinkOffset + 2) return 0;
                    if (!ReadGuid(eventData, EventGuidOffset).Equals(GuidBthportDeviceInterface)) return 0;

                    var path = ReadWideString(eventData, SymbolicLinkOffset, (int)eventDataSize - SymbolicLinkOffset);
                    if (!string.IsNullOrEmpty(path))
                        TryQueue(new WorkItem { Kind = WorkKind.AddRadio, Path = path });
                }
                else if (action == CmNotifyActionDeviceRemoveComplete)
                {
                    TryQueue(new WorkItem { Kind = WorkKind.RemoveRadio, Notify = hNotify });
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"处理蓝牙内核通知失败: {ex.Message}");
            }
            return 0;
        }

        private void TryQueue(WorkItem item)
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                try { _work.Add(item); }
                catch (InvalidOperationException) { }
            }
        }

        private void AddRadio(string path, bool emitArrival)
        {
            if (string.IsNullOrEmpty(path)) return;
            IntPtr handleNotify;
            lock (_stateLock)
            {
                if (_disposed || _radios.ContainsKey(path)) return;
                handleNotify = RegisterRadioHandle(path);
                if (handleNotify != IntPtr.Zero)
                    _radios[path] = handleNotify;
            }

            if (emitArrival)
            {
                LogHelper.WriteLine($"检测到蓝牙适配器就绪，HCI 监听注册={(handleNotify != IntPtr.Zero)}");
                _onRadioChanged?.Invoke(true);
            }
        }

        private void RemoveRadio(IntPtr notify)
        {
            string removedPath = null;
            lock (_stateLock)
            {
                if (_disposed) return;
                foreach (var kv in _radios)
                {
                    if (kv.Value == notify)
                    {
                        removedPath = kv.Key;
                        break;
                    }
                }
                if (removedPath != null)
                    _radios.Remove(removedPath);
            }

            if (removedPath == null) return;
            try { CM_Unregister_Notification(notify); } catch { }
            LogHelper.WriteLine("检测到蓝牙适配器移除或关闭");
            _onRadioChanged?.Invoke(false);
        }

        private IntPtr RegisterRadioHandle(string path)
        {
            var radioHandle = CreateFileW(
                path,
                FileReadAttributes,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (radioHandle == IntPtr.Zero || radioHandle == InvalidHandleValue)
                return IntPtr.Zero;

            try
            {
                var filter = new CmNotifyFilter
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(CmNotifyFilter)),
                    FilterType = CmNotifyFilterTypeDeviceHandle,
                    hTarget = radioHandle
                };
                return CM_Register_Notification(ref filter, IntPtr.Zero, _callback, out var notify) == CrSuccess
                    ? notify
                    : IntPtr.Zero;
            }
            finally
            {
                // 注册完成后即可关闭句柄，通知仍持续有效。
                CloseHandle(radioHandle);
            }
        }

        private static List<string> GetRadioInterfaces()
        {
            var result = new List<string>();
            var classGuid = GuidBthportDeviceInterface;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (CM_Get_Device_Interface_List_SizeW(out var len, ref classGuid, null, 0) != CrSuccess || len <= 1)
                    return result;

                var buffer = new char[len];
                var status = CM_Get_Device_Interface_ListW(ref classGuid, null, buffer, len, 0);
                if (status == CrBufferSmall) continue;
                if (status != CrSuccess) return result;

                int start = 0;
                for (int i = 0; i < buffer.Length; i++)
                {
                    if (buffer[i] != '\0') continue;
                    if (i == start) break;
                    result.Add(new string(buffer, start, i - start));
                    start = i + 1;
                }
                return result;
            }
            return result;
        }

        private static Guid ReadGuid(IntPtr ptr, int offset)
        {
            var bytes = new byte[16];
            Marshal.Copy(IntPtr.Add(ptr, offset), bytes, 0, 16);
            return new Guid(bytes);
        }

        private static string ReadWideString(IntPtr ptr, int offset, int maxBytes)
        {
            if (maxBytes < 2) return "";
            var maxChars = maxBytes / 2;
            var raw = Marshal.PtrToStringUni(IntPtr.Add(ptr, offset), maxChars);
            if (string.IsNullOrEmpty(raw)) return "";
            var nul = raw.IndexOf('\0');
            return nul >= 0 ? raw.Substring(0, nul) : raw;
        }

        public void Dispose()
        {
            List<IntPtr> toUnregister;
            IntPtr ifaceNotify;
            Thread worker;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                toUnregister = new List<IntPtr>(_radios.Values);
                _radios.Clear();
                ifaceNotify = _interfaceNotify;
                _interfaceNotify = IntPtr.Zero;
                worker = _worker;
                _worker = null;
                _work.CompleteAdding();
            }

            // 先注销所有通知，CM_Unregister_Notification 会等待正在执行的回调退出。
            if (ifaceNotify != IntPtr.Zero)
            {
                try { CM_Unregister_Notification(ifaceNotify); } catch { }
            }
            foreach (var notify in toUnregister)
            {
                try { CM_Unregister_Notification(notify); } catch { }
            }

            if (worker != null && worker != Thread.CurrentThread)
            {
                try { worker.Join(3000); } catch { }
            }
            _work.Dispose();
        }
    }
}
