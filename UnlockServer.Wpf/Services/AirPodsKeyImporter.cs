using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace UnlockServer.Services
{
    internal sealed class ImportedBluetoothKeys
    {
        public string IrkHex { get; set; }
        public string EncKeyHex { get; set; }
        public string Source { get; set; }
    }

    /// <summary>
    /// 自动发现本机已保存的 BLE IRK / AirPods 邻近密钥：
    /// 1. 读取 wair-pods / WPods 的 DPAPI 加密 keys.bin（当前用户权限即可，含 IRK 与 ENC_KEY）；
    /// 2. 读取 Windows 蓝牙驱动注册表 BTHPORT\Parameters\Keys 中的 BLE IRK（需管理员权限）。
    /// </summary>
    internal static class AirPodsKeyImporter
    {
        private const int WairPodsKeyRecordSize = 8 + 16 + 16;

        public static ImportedBluetoothKeys TryImport(string address)
        {
            var normalized = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(normalized)) return null;

            var fromWairPods = TryImportFromWairPods(normalized);
            if (fromWairPods != null) return fromWairPods;

            var fromRegistry = TryImportFromWindowsRegistry(normalized);
            if (fromRegistry != null) return fromRegistry;

            return null;
        }

        public static ImportedBluetoothKeys TryImportFromWairPods(string normalizedAddress)
        {
            var tempDir = Path.GetTempPath();
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var candidates = new[]
            {
                new Tuple<string, string>(Path.Combine(tempDir, "wair-pods-profile", "keys.bin"), "wair-pods"),
                new Tuple<string, string>(Path.Combine(localAppData, "WPods", "keys.bin"), "wair-pods (WPods)"),
                new Tuple<string, string>(Path.Combine(localAppData, "wair-pods", "keys.bin"), "wair-pods"),
                new Tuple<string, string>(Path.Combine(appData, "WPods", "keys.bin"), "wair-pods (WPods)"),
                new Tuple<string, string>(Path.Combine(appData, "wair-pods", "keys.bin"), "wair-pods"),
            };

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate.Item1)) continue;
                try
                {
                    var sealedBytes = File.ReadAllBytes(candidate.Item1);
                    if (sealedBytes.Length == 0) continue;
                    var plain = ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
                    try
                    {
                        var records = ParseWairPodsKeysPlaintext(plain);
                        if (records.TryGetValue(normalizedAddress, out var keys))
                        {
                            keys.Source = candidate.Item2;
                            return keys;
                        }
                    }
                    finally
                    {
                        Array.Clear(plain, 0, plain.Length);
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"读取 {candidate.Item2} 密钥文件失败: {ex.Message}");
                }
            }

            return null;
        }

        internal static Dictionary<string, ImportedBluetoothKeys> ParseWairPodsKeysPlaintext(byte[] plain)
        {
            var result = new Dictionary<string, ImportedBluetoothKeys>(StringComparer.OrdinalIgnoreCase);
            if (plain == null || plain.Length < WairPodsKeyRecordSize) return result;

            int count = plain.Length / WairPodsKeyRecordSize;
            for (int i = 0; i < count; i++)
            {
                int offset = i * WairPodsKeyRecordSize;
                ulong rawAddress = BitConverter.ToUInt64(plain, offset);
                var address = BluetoothDiscover.FormatFromUlong(rawAddress);
                if (string.IsNullOrEmpty(address)) continue;

                var irk = new byte[16];
                var enc = new byte[16];
                Buffer.BlockCopy(plain, offset + 8, irk, 0, 16);
                Buffer.BlockCopy(plain, offset + 24, enc, 0, 16);

                // wair-pods 的 keys.bin 按 AAP 小端序存放 IRK；转为标准大端十六进制存储，解析器兼容双序
                result[address] = new ImportedBluetoothKeys
                {
                    IrkHex = AirPodsProximity.FormatKeyHex(AirPodsProximity.ReverseKey(irk)),
                    EncKeyHex = AirPodsProximity.FormatKeyHex(enc)
                };
            }
            return result;
        }

        public static ImportedBluetoothKeys TryImportFromWindowsRegistry(string normalizedAddress)
        {
            var compact = normalizedAddress.Replace(":", "").ToLowerInvariant();
            if (compact.Length != 12) return null;

            try
            {
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var keysRoot = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Keys"))
                {
                    if (keysRoot == null) return null;
                    foreach (var radioName in keysRoot.GetSubKeyNames())
                    {
                        using (var radioKey = keysRoot.OpenSubKey(radioName))
                        using (var deviceKey = radioKey?.OpenSubKey(compact))
                        {
                            var irkObj = deviceKey?.GetValue("IRK") as byte[];
                            if (irkObj != null && irkObj.Length == 16)
                            {
                                return new ImportedBluetoothKeys
                                {
                                    IrkHex = AirPodsProximity.FormatKeyHex(irkObj),
                                    EncKeyHex = "",
                                    Source = "Windows 蓝牙注册表"
                                };
                            }
                        }
                    }
                }
            }
            catch
            {
                // 非管理员权限读取 BTHPORT\Parameters\Keys 时返回无权限，静默忽略
            }

            return null;
        }
    }
}
