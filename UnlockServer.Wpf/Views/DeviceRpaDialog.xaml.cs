using System.Windows;
using System.Windows.Input;
using UnlockServer.Models;
using UnlockServer.Services;

namespace UnlockServer.Views
{
    public partial class DeviceRpaDialog : Window
    {
        private readonly BoundDevice _device;

        public string ResultIrkHex { get; private set; }
        public string ResultEncKeyHex { get; private set; }
        public bool ResultRequireLidOpen { get; private set; }

        public DeviceRpaDialog(BoundDevice device)
        {
            InitializeComponent();
            _device = device;
            DeviceSubtitle.Text = $"{device.DisplayName}  ·  {device.Address}";
            IrkTextBox.Text = device.IrkHex ?? "";
            EncKeyTextBox.Text = device.EncKeyHex ?? "";
            RequireLidOpenCheckBox.IsChecked = device.RequireLidOpen;
            ImportStatusText.Text = "支持从 wair-pods / WPods 或管理员模式蓝牙注册表读取";
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        }

        private void AutoImportButton_Click(object sender, RoutedEventArgs e)
        {
            var imported = AirPodsKeyImporter.TryImport(_device.Address);
            if (imported == null)
            {
                ImportStatusText.Text = "未找到该设备的本机 IRK，请手动输入或先在 wair-pods 中连接一次。";
                return;
            }

            IrkTextBox.Text = imported.IrkHex ?? "";
            if (!string.IsNullOrEmpty(imported.EncKeyHex))
                EncKeyTextBox.Text = imported.EncKeyHex;
            if (!string.IsNullOrEmpty(imported.EncKeyHex) ||
                (_device.DisplayName?.IndexOf("AirPods", System.StringComparison.OrdinalIgnoreCase) >= 0))
            {
                RequireLidOpenCheckBox.IsChecked = true;
            }
            ImportStatusText.Text = string.IsNullOrEmpty(imported.EncKeyHex)
                ? $"已从 {imported.Source} 导入 IRK"
                : $"已从 {imported.Source} 导入 IRK 和 ENC_KEY";
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            IrkTextBox.Text = "";
            EncKeyTextBox.Text = "";
            RequireLidOpenCheckBox.IsChecked = false;
            ImportStatusText.Text = "已清空，点保存生效";
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            var irk = (IrkTextBox.Text ?? "").Trim();
            var enc = (EncKeyTextBox.Text ?? "").Trim();

            if (!string.IsNullOrEmpty(irk))
            {
                if (!AirPodsProximity.TryParseKeyHex(irk, out var irkBytes))
                {
                    MessageDialog.ShowWarning("IRK 格式无效，请输入 32 位十六进制字符（16 字节）。");
                    return;
                }
                irk = AirPodsProximity.FormatKeyHex(irkBytes);
            }

            if (!string.IsNullOrEmpty(enc))
            {
                if (!AirPodsProximity.TryParseKeyHex(enc, out var encBytes))
                {
                    MessageDialog.ShowWarning("ENC_KEY 格式无效，请输入 32 位十六进制字符（16 字节）。");
                    return;
                }
                enc = AirPodsProximity.FormatKeyHex(encBytes);
            }

            if (RequireLidOpenCheckBox.IsChecked == true && string.IsNullOrEmpty(irk))
            {
                MessageDialog.ShowWarning("启用 AirPods 开盒检测前，请先填写或导入 IRK。");
                return;
            }

            ResultIrkHex = irk;
            ResultEncKeyHex = enc;
            ResultRequireLidOpen = RequireLidOpenCheckBox.IsChecked == true;
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
