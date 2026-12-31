using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using UnlockServer.Models;

namespace UnlockServer.Services
{
    /// <summary>
    /// 配置服务 - 管理应用设置的读写
    /// </summary>
    public class ConfigService
    {
        private static ConfigService _instance;
        public static ConfigService Instance => _instance ?? (_instance = new ConfigService());

        private ConfigService() { }

        /// <summary>
        /// 加载所有配置
        /// </summary>
        public AppSettings LoadSettings()
        {
            try
            {
                var settings = LoadConfiguration(DevicesPath);
                settings.AutoStart = AutoStartHelper.GetStatus() == AutoStartStatus.Current;
                return settings;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"加载配置失败: {ex.Message}");
                throw;
            }
        }

        private static AppSettings LoadConfiguration(string devicesPath)
        {
            var settings = new AppSettings();
            var files = new ConfigurationFiles(OperateIniFile.IniFileName, devicesPath);
            using (var lease = files.Open(readOnlyAllowed: true))
            {
                if (lease != null) files.Recover();
                using (OpenExistingFile(OperateIniFile.IniFileName))
                    ReadSettings(settings, devicesPath);
            }
            return settings;
        }

        private static void ReadSettings(AppSettings settings, string devicesPath)
        {
            settings.ServerIp = OperateIniFile.ReadSafeString("setting", "ip", "127.0.0.1");

            int.TryParse(OperateIniFile.ReadSafeString("setting", "pt", "2084"), out int port);
            settings.ServerPort = port > 0 ? port : 2084;

            settings.Username = OperateIniFile.ReadSafeString("setting", "us", "");
            settings.Password = OperateIniFile.ReadSafeString("setting", "pd", "");

            int.TryParse(OperateIniFile.ReadIni("setting", "rssi", "-70"), out int rssi);
            settings.RssiThreshold = rssi;

            settings.DeviceAddress = OperateIniFile.ReadSafeString("setting", "address", "");
            settings.BluetoothType = OperateIniFile.ReadIniInt("setting", "type", 1);

            settings.AutoLock = OperateIniFile.ReadIniInt("setting", "autolock", 1) == 1;
            settings.AutoUnlock = OperateIniFile.ReadIniInt("setting", "autounlock", 1) == 1;
            settings.ManualLock = OperateIniFile.ReadIniInt("setting", "manuallock", 1) == 1;
            settings.ManualUnlock = OperateIniFile.ReadIniInt("setting", "manualunlock", 0) == 1;
            settings.LockWhenSeen = OperateIniFile.ReadIniInt("setting", "lockwhenseen", 0) == 1;

            // 读取延迟设置
            settings.LockDelay = OperateIniFile.ReadIniInt("setting", "lockdelay", 15);
            settings.UnlockDelay = OperateIniFile.ReadIniInt("setting", "unlockdelay", 3);
            settings.ActionWarnSeconds = OperateIniFile.ReadIniInt("setting", "actionwarn", 10);
            settings.LockOnlyWhenIdle = OperateIniFile.ReadIniInt("setting", "lockonlyidle", 1) == 1;
            settings.IdleLockSeconds = OperateIniFile.ReadIniInt("setting", "idlelock", 30);
            settings.HysteresisDb = OperateIniFile.ReadIniInt("setting", "hysteresis", 8);
            settings.PresenceTimeout = OperateIniFile.ReadIniInt("setting", "presencetimeout", 8);
            settings.RequireAllDevices = OperateIniFile.ReadIniInt("setting", "requireall", 0) == 1;
            settings.UseLocalUnlock = OperateIniFile.ReadIniInt("setting", "localunlock", 1) == 1;
            settings.EnableClassicProbe = OperateIniFile.ReadIniInt("setting", "classicprobe", 1) == 1;
            settings.UsePhoneLinkBle = OperateIniFile.ReadIniInt("setting", "phonelink", 0) == 1;

            settings.Devices = LoadBindings(devicesPath, settings.DeviceAddress, settings.BluetoothType);
        }

        /// <summary>
        /// 保存所有配置
        /// </summary>
        public bool SaveSettings(AppSettings settings)
        {
            try
            {
                return SaveConfiguration(settings, OperateIniFile.IniFileName, DevicesPath);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"保存配置失败: {ex.Message}");
                return false;
            }
        }

        private static bool SaveConfiguration(AppSettings settings, string ini, string devices)
        {
            var first = settings.Devices != null && settings.Devices.Count > 0 ? settings.Devices[0] : null;
            var legacyAddress = first == null ? "" : string.IsNullOrEmpty(first.Name)
                ? first.Address : $"{first.Name}[{first.Address}]";
            var legacyType = first?.BluetoothType ?? settings.BluetoothType;
            var files = new ConfigurationFiles(ini, devices);
            using (files.Open())
            {
                if (!files.Save(stage => SaveIniSettings(settings, stage, legacyAddress, legacyType),
                    stage => SaveDevices(settings.Devices, stage)))
                    return false;
            }

            settings.DeviceAddress = legacyAddress;
            settings.BluetoothType = legacyType;
            return true;
        }

        private static bool SaveIniSettings(AppSettings settings, string path, string legacyAddress, int legacyType)
        {
            var encryptionKey = AESUtil.GetOrCreateKey(path);
            bool Write(string key, string value) => OperateIniFile.WriteIniData("setting", key, value, path);
            bool WriteSafe(string key, string value) => Write(key, AESUtil.AESEncrypt(value, encryptionKey));
            bool WriteNumber(string key, int value) => Write(key, value.ToString());

            return WriteSafe("ip", settings.ServerIp) &&
                WriteSafe("pt", settings.ServerPort.ToString()) &&
                WriteSafe("us", settings.Username) &&
                WriteSafe("pd", settings.Password) &&
                WriteNumber("rssi", settings.RssiThreshold) &&
                WriteSafe("address", legacyAddress) &&
                WriteNumber("type", legacyType) &&
                WriteNumber("autolock", settings.AutoLock ? 1 : 0) &&
                WriteNumber("autounlock", settings.AutoUnlock ? 1 : 0) &&
                WriteNumber("manuallock", settings.ManualLock ? 1 : 0) &&
                WriteNumber("manualunlock", settings.ManualUnlock ? 1 : 0) &&
                WriteNumber("lockwhenseen", settings.LockWhenSeen ? 1 : 0) &&
                WriteNumber("lockdelay", settings.LockDelay) &&
                WriteNumber("unlockdelay", settings.UnlockDelay) &&
                WriteNumber("actionwarn", settings.ActionWarnSeconds) &&
                WriteNumber("lockonlyidle", settings.LockOnlyWhenIdle ? 1 : 0) &&
                WriteNumber("idlelock", settings.IdleLockSeconds) &&
                WriteNumber("hysteresis", settings.HysteresisDb) &&
                WriteNumber("presencetimeout", settings.PresenceTimeout) &&
                WriteNumber("requireall", settings.RequireAllDevices ? 1 : 0) &&
                WriteNumber("localunlock", settings.UseLocalUnlock ? 1 : 0) &&
                WriteNumber("classicprobe", settings.EnableClassicProbe ? 1 : 0) &&
                WriteNumber("phonelink", settings.UsePhoneLinkBle ? 1 : 0);
        }

        /// <summary>
        /// 保存单个设置
        /// </summary>
        public void SaveSetting(string key, string value)
        {
            SaveLegacySetting(() => OperateIniFile.WriteSafeString("setting", key, value));
        }

        /// <summary>
        /// 保存设备地址
        /// </summary>
        public void SaveDeviceAddress(string address)
        {
            SaveSetting("address", address);
        }

        /// <summary>
        /// 保存蓝牙类型
        /// </summary>
        public void SaveBluetoothType(int type)
        {
            SaveLegacySetting(() => OperateIniFile.WriteIniInt("setting", "type", type));
        }

        private static void SaveLegacySetting(Func<bool> write)
        {
            var files = new ConfigurationFiles(OperateIniFile.IniFileName, DevicesPath);
            using (files.Open())
            {
                files.Recover();
                if (!write()) LogHelper.WriteLine("保存单项配置失败。");
            }
        }

        private static string DevicesPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "devices.json");

        private static List<BoundDevice> LoadBindings(string path, string legacyAddress, int legacyType)
        {
            var devices = LoadDevices(path);
            if (devices != null) return devices;

            devices = new List<BoundDevice>();
            if (!string.IsNullOrWhiteSpace(legacyAddress))
            {
                devices.Add(new BoundDevice
                {
                    Name = ExtractName(legacyAddress),
                    Address = ExtractAddress(legacyAddress),
                    BluetoothType = legacyType,
                    Enabled = true
                });
            }
            return devices;
        }

        private const string DpapiPrefix = "dpapi:";

        private static List<BoundDevice> LoadDevices(string path)
        {
            using (var stream = OpenExistingFile(path))
            {
                if (stream == null) return null;
                var serializer = new DataContractJsonSerializer(typeof(List<BoundDevice>));
                var list = serializer.ReadObject(stream) as List<BoundDevice> ??
                    throw new InvalidDataException("绑定设备文件格式无效。");
                foreach (var device in list)
                {
                    if (device == null) continue;
                    device.IrkHex = UnprotectDeviceSecret(device.IrkHex);
                    device.EncKeyHex = UnprotectDeviceSecret(device.EncKeyHex);
                }
                return list;
            }
        }

        private static FileStream OpenExistingFile(string path)
        {
            try { return File.OpenRead(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static void SaveDevices(List<BoundDevice> devices, string path)
        {
            var persisted = (devices ?? new List<BoundDevice>())
                .Where(d => d != null)
                .Select(d => new BoundDevice
                {
                    Name = d.Name,
                    Address = d.Address,
                    BluetoothType = d.BluetoothType,
                    Enabled = d.Enabled,
                    RequireLidOpen = d.RequireLidOpen,
                    IrkHex = ProtectDeviceSecret(d.IrkHex),
                    EncKeyHex = ProtectDeviceSecret(d.EncKeyHex)
                })
                .ToList();

            var serializer = new DataContractJsonSerializer(typeof(List<BoundDevice>));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                serializer.WriteObject(stream, persisted);
                stream.Flush(true);
            }
        }

        private static string ProtectDeviceSecret(string plain)
        {
            if (string.IsNullOrWhiteSpace(plain)) return "";
            if (plain.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return plain;
            var bytes = Encoding.UTF8.GetBytes(plain.Trim());
            var sealedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(sealedBytes);
        }

        private static string UnprotectDeviceSecret(string stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) return "";
            if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                return stored.Trim();
            try
            {
                var sealedBytes = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length));
                var plainBytes = ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
                try { return Encoding.UTF8.GetString(plainBytes).Trim(); }
                finally { Array.Clear(plainBytes, 0, plainBytes.Length); }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"解密设备密钥失败: {ex.Message}");
                return "";
            }
        }

        private static string ExtractName(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            var start = input.LastIndexOf('[');
            return start > 0 ? input.Substring(0, start) : "";
        }

        private static string ExtractAddress(string input)
        {
            return BluetoothDiscover.NormalizeAddress(input) ?? input;
        }
    }
}

