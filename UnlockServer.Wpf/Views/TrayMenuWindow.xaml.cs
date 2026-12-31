using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace UnlockServer.Views
{
    public partial class TrayMenuWindow : Window
    {
        private readonly Action _onOpen;
        private readonly Action _onToggleMonitoring;
        private readonly Action _onToggleAutoStart;
        private readonly Action _onLock;
        private readonly Action _onExit;
        private bool _closing;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public TrayMenuWindow(
            bool isMonitoring,
            bool isAutoStart,
            Action onOpen,
            Action onToggleMonitoring,
            Action onToggleAutoStart,
            Action onLock,
            Action onExit)
        {
            InitializeComponent();
            _onOpen = onOpen;
            _onToggleMonitoring = onToggleMonitoring;
            _onToggleAutoStart = onToggleAutoStart;
            _onLock = onLock;
            _onExit = onExit;

            MonitoringCheck.Visibility = isMonitoring ? Visibility.Visible : Visibility.Collapsed;
            MonitoringText.Text = isMonitoring ? "蓝牙监控中" : "开始蓝牙监控";
            AutoStartCheck.Visibility = isAutoStart ? Visibility.Visible : Visibility.Collapsed;
        }

        public void ShowAtCursor()
        {
            var cursorPx = System.Windows.Forms.Control.MousePosition;
            var screen = Screen.FromPoint(cursorPx);

            // 先移至屏外显示以获取真实布局尺寸和 DPI 变换矩阵
            Left = -10000;
            Top = -10000;
            Show();
            UpdateLayout();

            double scaleX = 1.0, scaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                scaleX = source.CompositionTarget.TransformToDevice.M11;
                scaleY = source.CompositionTarget.TransformToDevice.M22;
            }

            double cursorX = cursorPx.X / scaleX;
            double cursorY = cursorPx.Y / scaleY;
            double workLeft = screen.WorkingArea.Left / scaleX;
            double workTop = screen.WorkingArea.Top / scaleY;
            double workRight = screen.WorkingArea.Right / scaleX;
            double workBottom = screen.WorkingArea.Bottom / scaleY;

            // 外层 Border 有 10px 阴影留白，定位时扣除留白让菜单卡片紧贴任务栏上方
            const double shadowMargin = 10.0;
            double visibleBottomOffset = ActualHeight - shadowMargin;

            double targetLeft = cursorX - ActualWidth / 2.0;
            double targetTop = cursorY >= workBottom
                ? workBottom - visibleBottomOffset - 2
                : cursorY - visibleBottomOffset - 4;

            if (targetLeft + ActualWidth - shadowMargin > workRight - 6)
                targetLeft = workRight - ActualWidth + shadowMargin - 6;
            if (targetLeft + shadowMargin < workLeft + 6)
                targetLeft = workLeft - shadowMargin + 6;
            if (targetTop + shadowMargin < workTop + 6)
                targetTop = cursorY - shadowMargin + 6;
            if (targetTop + visibleBottomOffset > workBottom - 2)
                targetTop = workBottom - visibleBottomOffset - 2;

            Left = targetLeft;
            Top = targetTop;

            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
                SetForegroundWindow(handle);
            Activate();
        }

        private void CloseSafely()
        {
            if (_closing) return;
            _closing = true;
            try { Close(); } catch { }
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            CloseSafely();
        }

        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseSafely();
            }
        }

        private void OpenButton_Click(object sender, RoutedEventArgs e)
        {
            CloseSafely();
            _onOpen?.Invoke();
        }

        private void ToggleMonitoringButton_Click(object sender, RoutedEventArgs e)
        {
            CloseSafely();
            _onToggleMonitoring?.Invoke();
        }

        private void AutoStartButton_Click(object sender, RoutedEventArgs e)
        {
            CloseSafely();
            _onToggleAutoStart?.Invoke();
        }

        private void LockButton_Click(object sender, RoutedEventArgs e)
        {
            CloseSafely();
            _onLock?.Invoke();
        }

        private void ExitButton_Click(object sender, RoutedEventArgs e)
        {
            CloseSafely();
            _onExit?.Invoke();
        }
    }
}
