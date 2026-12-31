using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace UnlockServer
{
    public sealed class AirPodsAdvertInfo
    {
        public ushort ModelId { get; set; }
        public string ModelName { get; set; }
        public bool IsSingleBattery { get; set; }
        public bool IsLidOpen { get; set; }
        public bool IsBudInCase { get; set; }
        public bool AreBothInCase { get; set; }
        public bool InClosedCase { get; set; }
        public int? LeftPercent { get; set; }
        public int? RightPercent { get; set; }
        public int? CasePercent { get; set; }
        public int? HeadphonePercent { get; set; }
        public bool VerifiedByEncKey { get; set; }
    }

    public sealed class AirPodsResolvedAdvert
    {
        public string CanonicalAddress { get; set; }
        public AirPodsAdvertInfo AirPods { get; set; }
        public bool EffectiveLidOpen { get; set; }
        public bool EffectiveInClosedCase { get; set; }
        public string ProximityHint { get; set; }
    }

    /// <summary>
    /// 蓝牙 BLE 随机地址（RPA, Resolvable Private Address）解析与 Apple AirPods Continuity 邻近广播（开盒/合盖）解析。
    /// 算法依据 Bluetooth Core Vol 3 Part H 2.2.2 (ah 函数) 与 Apple Continuity 0x004C / 0x07 广播格式。
    /// </summary>
    public static class AirPodsProximity
    {
        public const ushort AppleCompanyId = 0x004C;
        private const byte ProximityPairingType = 0x07;
        private const int MinPayloadLength = 27;
        private const byte MaxNibble = 10;
        private const byte MaxBatteryLevel = 100;
        private const byte AbsentBattery = 0xFF;

        private struct ModelDescriptor
        {
            public string Name;
            public bool SingleBattery;

            public ModelDescriptor(string name, bool singleBattery)
            {
                Name = name;
                SingleBattery = singleBattery;
            }
        }

        private static readonly Dictionary<ushort, ModelDescriptor> Models = new Dictionary<ushort, ModelDescriptor>
        {
            [0x2002] = new ModelDescriptor("AirPods 1", false),
            [0x200F] = new ModelDescriptor("AirPods 2", false),
            [0x2013] = new ModelDescriptor("AirPods 3", false),
            [0x2019] = new ModelDescriptor("AirPods 4", false),
            [0x201B] = new ModelDescriptor("AirPods 4 (ANC)", false),
            [0x2030] = new ModelDescriptor("AirPods 5", false),
            [0x2036] = new ModelDescriptor("AirPods 5", false),
            [0x200E] = new ModelDescriptor("AirPods Pro 1", false),
            [0x2014] = new ModelDescriptor("AirPods Pro 2", false),
            [0x2024] = new ModelDescriptor("AirPods Pro 2", false),
            [0x2027] = new ModelDescriptor("AirPods Pro 3", false),
            [0x200A] = new ModelDescriptor("AirPods Max 1", true),
            [0x201F] = new ModelDescriptor("AirPods Max 1", true),
        };

        public static bool IsResolvablePrivateAddress(ulong address, bool isRandomAddress)
        {
            // RPA 要求随机地址且 48 位地址的最高两位为 01 (bits 47..46 == 0b01)
            return isRandomAddress && ((address >> 46) & 0x3) == 0x1;
        }

        public static bool TryParseKeyHex(string hex, out byte[] key)
        {
            key = null;
            if (string.IsNullOrWhiteSpace(hex)) return false;

            var cleaned = hex.Replace(":", "").Replace("-", "").Replace(" ", "").Trim();
            if (cleaned.Length != 32) return false;

            var bytes = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                if (!byte.TryParse(cleaned.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    return false;
            }
            key = bytes;
            return true;
        }

        public static string FormatKeyHex(byte[] key)
        {
            if (key == null || key.Length != 16) return "";
            var chars = new char[32];
            const string hex = "0123456789ABCDEF";
            for (int i = 0; i < 16; i++)
            {
                chars[i * 2] = hex[key[i] >> 4];
                chars[i * 2 + 1] = hex[key[i] & 0x0F];
            }
            return new string(chars);
        }

        public static byte[] ReverseKey(byte[] key)
        {
            var reversed = new byte[key.Length];
            for (int i = 0; i < key.Length; i++)
                reversed[i] = key[key.Length - 1 - i];
            return reversed;
        }

        /// <summary>
        /// 校验 48 位随机 MAC 地址是否由给定 16 字节大端 IRK 生成：
        /// hash(低 24 位) == ah(IRK, prand(高 24 位))。
        /// </summary>
        public static bool ResolvesRpaWithKey(byte[] bigEndianIrk, ulong address)
        {
            if (bigEndianIrk == null || bigEndianIrk.Length != 16) return false;
            if (((address >> 46) & 0x3) != 0x1) return false;

            var block = new byte[16];
            block[13] = (byte)(address >> 40);
            block[14] = (byte)(address >> 32);
            block[15] = (byte)(address >> 24);

            var encrypted = AesEcbTransform(bigEndianIrk, block, encrypt: true);
            uint hash = ((uint)encrypted[13] << 16) | ((uint)encrypted[14] << 8) | encrypted[15];
            return hash == (uint)(address & 0xFFFFFF);
        }

        /// <summary>
        /// 兼容标准大端 IRK（蓝牙规范/macOS/注册表）与 AAP 小端逆序 IRK（wair-pods）。
        /// </summary>
        public static bool ResolvesRpa(byte[] irk, ulong address)
        {
            if (irk == null || irk.Length != 16) return false;
            return ResolvesRpaWithKey(irk, address) || ResolvesRpaWithKey(ReverseKey(irk), address);
        }

        public static bool IsValidAirPodsPayload(byte[] data)
        {
            return data != null &&
                   data.Length >= MinPayloadLength &&
                   data[0] == ProximityPairingType &&
                   data[1] == (byte)(MinPayloadLength - 2) &&
                   data[2] == 0x01;
        }

        public static string GetModelName(ushort modelId, out bool isSingleBattery)
        {
            if (Models.TryGetValue(modelId, out var desc))
            {
                isSingleBattery = desc.SingleBattery;
                return desc.Name;
            }
            isSingleBattery = false;
            return "AirPods";
        }

        /// <summary>
        /// 解析 Apple Continuity 0x07 邻近配对广播（不含 2 字节公司 ID 0x004C）。
        /// 若提供 encKey，则同时解密校验 16 字节密文与明文电量档位是否一致，过滤伪造/错配包。
        /// </summary>
        public static bool TryParseAdvert(byte[] data, byte[] encKey, out AirPodsAdvertInfo info)
        {
            info = null;
            if (!IsValidAirPodsPayload(data)) return false;

            ushort modelId = (ushort)(data[3] | (data[4] << 8));
            string modelName = GetModelName(modelId, out bool singleBattery);
            byte status = data[5];
            bool leftFirst = (status & 0x20) != 0;
            bool budInCase = (status & 0x54) != 0;
            bool bothInCase = (status & 0x04) != 0;
            bool lidOpen = (data[8] & 0x08) == 0;

            int? clearLeft = null, clearRight = null, clearCase = null, clearHeadphone = null;
            byte low = (byte)(data[6] & 0x0F);
            byte high = (byte)(data[6] >> 4);
            if (singleBattery)
            {
                clearHeadphone = FromNibble(low);
            }
            else
            {
                clearLeft = FromNibble(leftFirst ? low : high);
                clearRight = FromNibble(leftFirst ? high : low);
                clearCase = FromNibble((byte)(data[7] & 0x0F));
            }

            int? left = clearLeft, right = clearRight, caseBat = clearCase, headphone = clearHeadphone;
            bool verified = false;

            if (encKey != null && encKey.Length == 16)
            {
                var sealedBlock = new byte[16];
                Buffer.BlockCopy(data, 11, sealedBlock, 0, 16);
                var plain = AesEcbTransform(encKey, sealedBlock, encrypt: false);

                if (singleBattery)
                {
                    int? decHeadphone = null;
                    for (int i = 1; i <= 3; i++)
                    {
                        if ((plain[i] & 0x7F) <= MaxBatteryLevel)
                        {
                            decHeadphone = plain[i] & 0x7F;
                            break;
                        }
                    }
                    if (Agree(clearHeadphone, decHeadphone) != true)
                        return false;
                    headphone = decHeadphone;
                    verified = true;
                }
                else
                {
                    int? decLeft = FromLevel(plain[leftFirst ? 1 : 2]);
                    int? decRight = FromLevel(plain[leftFirst ? 2 : 1]);
                    int? decCase = FromLevel(plain[3]);

                    var c1 = Agree(clearLeft, decLeft);
                    var c2 = Agree(clearRight, decRight);
                    var c3 = Agree(clearCase, decCase);
                    if (c1 == false || c2 == false || c3 == false)
                        return false;
                    if (c1 != true && c2 != true && c3 != true)
                        return false;

                    left = decLeft ?? left;
                    right = decRight ?? right;
                    caseBat = decCase ?? caseBat;
                    verified = true;
                }
            }

            info = new AirPodsAdvertInfo
            {
                ModelId = modelId,
                ModelName = modelName,
                IsSingleBattery = singleBattery,
                IsLidOpen = lidOpen,
                IsBudInCase = budInCase,
                AreBothInCase = bothInCase,
                InClosedCase = !singleBattery && !lidOpen && bothInCase,
                LeftPercent = left,
                RightPercent = right,
                CasePercent = caseBat,
                HeadphonePercent = headphone,
                VerifiedByEncKey = verified
            };
            return true;
        }

        private static int? FromNibble(byte nibble) => nibble <= MaxNibble ? (int?)(nibble * 10) : null;

        private static int? FromLevel(byte value)
        {
            if (value == AbsentBattery) return null;
            int level = value & 0x7F;
            return level <= MaxBatteryLevel ? (int?)level : null;
        }

        private static bool? Agree(int? clear, int? decrypted)
        {
            if (!clear.HasValue || !decrypted.HasValue) return null;
            return Math.Abs(clear.Value - decrypted.Value) <= 10;
        }

        internal static byte[] AesEcbTransform(byte[] key, byte[] block, bool encrypt)
        {
            using (var aes = Aes.Create())
            {
                aes.KeySize = 128;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.Key = key;
                using (var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor())
                {
                    return transform.TransformFinalBlock(block, 0, 16);
                }
            }
        }
    }

    /// <summary>
    /// 维护已绑定设备的 RPA IRK/ENC_KEY 缓存及 AirPods 盒盖防抖状态机（线程安全，由调用方持锁或内部加锁）。
    /// </summary>
    public sealed class BluetoothRpaResolver
    {
        private const int MaxResolvedCache = 256;
        private const double LidCloseDebounceSeconds = 1.0;

        private sealed class DeviceEntry
        {
            public string CanonicalAddress;
            public byte[] IrkForward;
            public byte[] IrkReversed;
            public byte[] EncKey;
            public bool HasSeenAdvert;
            public bool EffectiveLidOpen;
            public bool EffectiveInClosedCase;
            public long? ClosedSinceTimestamp;
        }

        private readonly object _lock = new object();
        private readonly List<DeviceEntry> _entries = new List<DeviceEntry>();
        private readonly Dictionary<ulong, string> _rpaCache = new Dictionary<ulong, string>();
        private readonly Func<long> _getTimestamp;

        public BluetoothRpaResolver() : this(Stopwatch.GetTimestamp) { }

        internal BluetoothRpaResolver(Func<long> getTimestamp)
        {
            _getTimestamp = getTimestamp;
        }

        public bool HasAnyKeys
        {
            get
            {
                lock (_lock)
                    return _entries.Count > 0;
            }
        }

        public void Configure(IEnumerable<Tuple<string, string, string>> bindings)
        {
            lock (_lock)
            {
                var previousByAddress = new Dictionary<string, DeviceEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var existing in _entries)
                    previousByAddress[existing.CanonicalAddress] = existing;

                _entries.Clear();
                _rpaCache.Clear();

                if (bindings == null) return;
                foreach (var item in bindings)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Item1)) continue;
                    if (!AirPodsProximity.TryParseKeyHex(item.Item2, out var irk)) continue;
                    AirPodsProximity.TryParseKeyHex(item.Item3, out var encKey);

                    var entry = new DeviceEntry
                    {
                        CanonicalAddress = item.Item1,
                        IrkForward = irk,
                        IrkReversed = AirPodsProximity.ReverseKey(irk),
                        EncKey = encKey
                    };
                    if (previousByAddress.TryGetValue(item.Item1, out var old))
                    {
                        entry.HasSeenAdvert = old.HasSeenAdvert;
                        entry.EffectiveLidOpen = old.EffectiveLidOpen;
                        entry.EffectiveInClosedCase = old.EffectiveInClosedCase;
                        entry.ClosedSinceTimestamp = old.ClosedSinceTimestamp;
                    }
                    _entries.Add(entry);
                }
            }
        }

        /// <summary>
        /// 尝试用已配置 IRK 解析随机 MAC，并在存在 Apple 0x07 广播时解析 AirPods 开盒/合盖状态。
        /// 若地址匹配已绑定 IRK，返回 true（即使不是 AirPods 广播，也可解析 iPhone/手表随机 MAC）。
        /// </summary>
        public bool TryResolve(ulong address, bool isRandomAddress, byte[] applePayload, out AirPodsResolvedAdvert resolved)
        {
            resolved = null;
            lock (_lock)
            {
                if (_entries.Count == 0 || !AirPodsProximity.IsResolvablePrivateAddress(address, isRandomAddress))
                    return false;

                string matchedAddress;
                if (!_rpaCache.TryGetValue(address, out matchedAddress))
                {
                    matchedAddress = null;
                    foreach (var candidate in _entries)
                    {
                        if (AirPodsProximity.ResolvesRpaWithKey(candidate.IrkForward, address) ||
                            AirPodsProximity.ResolvesRpaWithKey(candidate.IrkReversed, address))
                        {
                            matchedAddress = candidate.CanonicalAddress;
                            break;
                        }
                    }

                    if (_rpaCache.Count >= MaxResolvedCache)
                        _rpaCache.Clear();
                    _rpaCache[address] = matchedAddress;
                }

                if (string.IsNullOrEmpty(matchedAddress))
                    return false;

                DeviceEntry entry = null;
                foreach (var candidate in _entries)
                {
                    if (candidate.CanonicalAddress.Equals(matchedAddress, StringComparison.OrdinalIgnoreCase))
                    {
                        entry = candidate;
                        break;
                    }
                }
                if (entry == null) return false;

                AirPodsAdvertInfo airPods = null;
                if (applePayload != null && AirPodsProximity.IsValidAirPodsPayload(applePayload))
                {
                    // 配置了 ENC_KEY 时校验密文；不通过则丢弃此条广播
                    if (!AirPodsProximity.TryParseAdvert(applePayload, entry.EncKey, out airPods))
                        return false;

                    UpdateLidState(entry, airPods, _getTimestamp());
                }

                resolved = new AirPodsResolvedAdvert
                {
                    CanonicalAddress = entry.CanonicalAddress,
                    AirPods = airPods,
                    EffectiveLidOpen = airPods != null ? entry.EffectiveLidOpen : true,
                    EffectiveInClosedCase = airPods != null && entry.EffectiveInClosedCase,
                    ProximityHint = BuildProximityHint(airPods, entry.EffectiveLidOpen, entry.EffectiveInClosedCase)
                };
                return true;
            }
        }

        private static void UpdateLidState(DeviceEntry entry, AirPodsAdvertInfo advert, long now)
        {
            if (advert.IsSingleBattery)
            {
                entry.HasSeenAdvert = true;
                entry.EffectiveLidOpen = true;
                entry.EffectiveInClosedCase = false;
                entry.ClosedSinceTimestamp = null;
                return;
            }

            if (advert.IsLidOpen)
            {
                entry.EffectiveLidOpen = true;
                entry.EffectiveInClosedCase = false;
                entry.ClosedSinceTimestamp = null;
            }
            else if (advert.AreBothInCase)
            {
                // 双耳都在盒内且盒盖合上，立即判定为合盖（无需等待 1 秒防抖）
                entry.EffectiveLidOpen = false;
                entry.EffectiveInClosedCase = true;
                entry.ClosedSinceTimestamp = null;
            }
            else
            {
                // 取出耳机瞬间广播会在开/合之间抖动，持续 1 秒均为合盖才判定合盖
                if (!entry.HasSeenAdvert)
                {
                    entry.EffectiveLidOpen = false;
                    entry.EffectiveInClosedCase = false;
                    entry.ClosedSinceTimestamp = null;
                }
                else if (entry.EffectiveLidOpen)
                {
                    if (!entry.ClosedSinceTimestamp.HasValue)
                    {
                        entry.ClosedSinceTimestamp = now;
                    }
                    else
                    {
                        var elapsed = (now - (double)entry.ClosedSinceTimestamp.Value) / Stopwatch.Frequency;
                        if (elapsed >= LidCloseDebounceSeconds)
                        {
                            entry.EffectiveLidOpen = false;
                            entry.EffectiveInClosedCase = false;
                            entry.ClosedSinceTimestamp = null;
                        }
                    }
                }
            }

            entry.HasSeenAdvert = true;
        }

        private static string BuildProximityHint(AirPodsAdvertInfo advert, bool lidOpen, bool inClosedCase)
        {
            if (advert == null) return "RPA";
            if (advert.IsSingleBattery)
            {
                return advert.HeadphonePercent.HasValue
                    ? $"{advert.ModelName} · {advert.HeadphonePercent.Value}%"
                    : advert.ModelName;
            }

            if (inClosedCase) return "盒盖已合";
            if (lidOpen) return "已开盒";
            if (!advert.IsBudInCase) return "耳机已取出";
            return "盒盖已合";
        }
    }
}
