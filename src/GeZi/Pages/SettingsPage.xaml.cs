// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace GeZi
{
    public partial class SettingsPage : UserControl
    {
        public SettingsPage()
        {
            InitializeComponent();
            PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            PreviewKeyDown += OnPreviewKeyDown;
        }

        private MainWindow Host
        {
            get { return Window.GetWindow(this) as MainWindow; }
        }

        private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var h = Host;
            if (h == null || !h.IsSettingsBusy()) return;
            var control = FindSettingsControl(e.OriginalSource as DependencyObject);
            if (control == null || IsAllowedWhileBusy(control)) return;
            if (h.BlockSettingsInteraction()) e.Handled = true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab || e.Key == Key.Escape) return;
            var h = Host;
            if (h == null || !h.IsSettingsBusy()) return;
            var control = FindSettingsControl(Keyboard.FocusedElement as DependencyObject);
            if (control == null || IsAllowedWhileBusy(control)) return;
            if (h.BlockSettingsInteraction()) e.Handled = true;
        }

        private Control FindSettingsControl(DependencyObject source)
        {
            Control candidate = null;
            DependencyObject d = source;
            while (d != null && !ReferenceEquals(d, this))
            {
                if (d is ScrollBar) return null;
                if (candidate == null)
                {
                    var c = d as Control;
                    if (c is ButtonBase || c is ComboBox) candidate = c;
                }
                d = ParentOf(d);
            }
            return candidate;
        }

        private static DependencyObject ParentOf(DependencyObject d)
        {
            if (d == null) return null;
            if (d is Visual || d is Visual3D)
            {
                var v = VisualTreeHelper.GetParent(d);
                if (v != null) return v;
            }
            return LogicalTreeHelper.GetParent(d);
        }

        private bool IsAllowedWhileBusy(Control control)
        {
            return ReferenceEquals(control, RecheckPlayerBtn)
                || ReferenceEquals(control, GetVlcBtn)
                || ReferenceEquals(control, OpenOutDirBtn);
        }

        private void OnClipboardAutoParseChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnClipboardAutoParseChanged(sender, e);
        }

        private void OnDiskMediaClick(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnDiskMediaClick(sender, e);
        }

        private void OnGetVlc(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnGetVlc(sender, e);
        }

        private void OnGuardedProxyChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnGuardedProxyChanged(sender, e);
        }

        private void OnGuardedSettingChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnGuardedSettingChanged(sender, e);
        }

        private void OnGuardedSettingClick(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnGuardedSettingClick(sender, e);
        }

        private void OnLinkPoolChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnLinkPoolChanged(sender, e);
        }

        private void OnMaxTotalSpeedChanged(object sender, SelectionChangedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnMaxTotalSpeedChanged(sender, e);
        }

        private void OnMemoryBufferChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnMemoryBufferChanged(sender, e);
        }

        private void OnOpenOutDir(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnOpenOutDir(sender, e);
        }

        private void OnGuardedBrowseOutDir(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnGuardedBrowseOutDir(sender, e);
        }

        private void OnPerPanSegmentChecked(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnPerPanSegmentChecked(sender, e);
        }

        private void OnRecheckPlayer(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnRecheckPlayer(sender, e);
        }

        private void OnSettingChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnSettingChanged(sender, e);
        }

        private void OnSpeedTierChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnSpeedTierChanged(sender, e);
        }

        private void OnThemeChanged(object sender, RoutedEventArgs e)
        {
            var h = Host;
            if (h != null) h.OnThemeChanged(sender, e);
        }
    }
}
