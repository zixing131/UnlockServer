using System;
using System.Runtime.Serialization;
using UnlockServer.ViewModels;

namespace UnlockServer.Models
{
    [DataContract]
    public class BoundDevice : ViewModelBase
    {
        private string _name;
        private string _address;
        private int _bluetoothType = 2;
        private bool _enabled = true;
        private string _irkHex = "";
        private string _encKeyHex = "";
        private bool _requireLidOpen;
        private short _rssi = -100;
        private bool _isInRange;
        private string _statusText = "等待中";

        [DataMember]
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                    OnPropertyChanged(nameof(DisplayName));
            }
        }

        [DataMember]
        public string Address
        {
            get => _address;
            set => SetProperty(ref _address, value);
        }

        [DataMember]
        public int BluetoothType
        {
            get => _bluetoothType;
            set
            {
                if (SetProperty(ref _bluetoothType, value))
                    OnPropertyChanged(nameof(TypeLabel));
            }
        }

        [DataMember]
        public bool Enabled
        {
            get => _enabled;
            set => SetProperty(ref _enabled, value);
        }

        /// <summary>16 字节十六进制 BLE IRK（32 位），用于解析 AirPods / iPhone 随机 MAC（RPA）。</summary>
        [DataMember(EmitDefaultValue = false)]
        public string IrkHex
        {
            get => _irkHex;
            set
            {
                var normalized = (value ?? "").Trim();
                if (SetProperty(ref _irkHex, normalized))
                {
                    OnPropertyChanged(nameof(HasIrk));
                    OnPropertyChanged(nameof(RpaTag));
                    OnPropertyChanged(nameof(HasRpaTag));
                }
            }
        }

        /// <summary>可选 16 字节十六进制 AirPods ENC_KEY，用于校验加密广播电量与真实性。</summary>
        [DataMember(EmitDefaultValue = false)]
        public string EncKeyHex
        {
            get => _encKeyHex;
            set => SetProperty(ref _encKeyHex, (value ?? "").Trim());
        }

        /// <summary>AirPods 开盒检测：启用后仅在盒盖打开或耳机取出（或已连接）时视为在附近。</summary>
        [DataMember(EmitDefaultValue = false)]
        public bool RequireLidOpen
        {
            get => _requireLidOpen;
            set
            {
                if (SetProperty(ref _requireLidOpen, value))
                {
                    OnPropertyChanged(nameof(RpaTag));
                    OnPropertyChanged(nameof(HasRpaTag));
                }
            }
        }

        public short Rssi
        {
            get => _rssi;
            set
            {
                if (SetProperty(ref _rssi, value))
                    OnPropertyChanged(nameof(RssiDisplay));
            }
        }

        public bool IsInRange
        {
            get => _isInRange;
            set => SetProperty(ref _isInRange, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? (Address ?? "未命名") : Name;

        public string TypeLabel => BluetoothType == 1 ? "经典" : "BLE";

        public bool HasIrk => AirPodsProximity.TryParseKeyHex(IrkHex, out _);

        public string RpaTag => HasIrk ? (RequireLidOpen ? "RPA · 开盒" : "RPA") : "";

        public bool HasRpaTag => !string.IsNullOrEmpty(RpaTag);

        public string RssiDisplay => Rssi > -100 ? $"{Rssi} dBm" : "--";

        public string NormalizedAddress => BluetoothDiscover.NormalizeAddress(Address) ?? Address;
    }
}
