using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Forms = System.Windows.Forms;
using Color = System.Windows.Media.Color;

namespace ouRoute.Installer;

public partial class InstallerWindow : Window
{
    private enum WizardPhase { Ready, Running, Done }

    private readonly bool _isUninstall;
    private readonly long _requiredBytes;
    private WizardPhase _phase = WizardPhase.Ready;

    [DllImport("dwmapi.dll", PreserveSig = false)]
    private static extern void DwmGetColorizationColor(out uint pcrColorization, [MarshalAs(UnmanagedType.Bool)] out bool pfOpaqueBlend);

    public InstallerWindow(bool isUninstall)
    {
        _isUninstall = isUninstall;
        _requiredBytes = SetupOperations.GetRequiredDiskSpaceBytes();
        InitializeComponent();
        ApplyAccent();

        string ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.7";
        VersionBadgeText.Text = $"v{ver}";

        InstallPathBox.Text = SetupOperations.DefaultInstallDir;
        UpdateDiskSpaceText();

        if (_isUninstall)
        {
            Title = "Удаление ouRoute";
            TitlebarCaption.Text = "ouForge Uninstaller";
            InstallWelcomePanel.Visibility = Visibility.Collapsed;
            UninstallOptionsPanel.Visibility = Visibility.Visible;
            ActionBtn.Content = "Удалить";
        }
    }

    private void ApplyAccent()
    {
        Color accent = Color.FromRgb(184, 156, 255); // Violet-silver fallback
        try
        {
            DwmGetColorizationColor(out uint argb, out _);
            byte r = (byte)((argb >> 16) & 0xFF);
            byte g = (byte)((argb >> 8) & 0xFF);
            byte b = (byte)(argb & 0xFF);
            var candidate = Color.FromRgb(r, g, b);
            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            if (max - min > 30 && max > 80)
                accent = Color.FromRgb((byte)Math.Min(255, r + 40), (byte)Math.Min(255, g + 40), (byte)Math.Min(255, b + 40));
        }
        catch { }

        double lum = (0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B) / 255.0;
        Color onAccent = lum > 0.52 ? Color.FromRgb(14, 14, 18) : Color.FromRgb(250, 250, 252);

        Resources["AccentBrush"] = new SolidColorBrush(accent);
        Resources["AccentOnBrush"] = new SolidColorBrush(onAccent);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Выберите папку для установки ouRoute",
            SelectedPath = InstallPathBox.Text,
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            InstallPathBox.Text = dlg.SelectedPath;
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase == WizardPhase.Done)
        {
            if (!_isUninstall && LaunchAfterInstallCheck.IsChecked == true)
                SetupOperations.LaunchInstalledApp(InstallPathBox.Text.Trim());
            if (!_isUninstall && DeleteInstallerAfterCheck.IsChecked == true)
                SetupOperations.ScheduleInstallerSelfDelete();
            Close();
            return;
        }

        if (_phase == WizardPhase.Running)
            return;

        _phase = WizardPhase.Running;
        ActionBtn.IsEnabled = false;
        InstallWelcomePanel.Visibility = Visibility.Collapsed;
        UninstallOptionsPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressHeadline.Text = _isUninstall ? "Удаление ouRoute..." : "Установка ouRoute...";

        var progress = new Progress<(double Percent, string Stage)>(p =>
        {
            var anim = new DoubleAnimation(p.Percent, TimeSpan.FromMilliseconds(180));
            SetupProgressBar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, anim);
            ProgressStageText.Text = p.Stage;
        });

        try
        {
            if (_isUninstall)
            {
                bool wipeData = RemoveUserDataCheck.IsChecked == true;
                await Task.Run(() => SetupOperations.Uninstall(wipeData, progress));
                FinishHeadline.Text = "ouRoute удалён";
                FinishSubText.Text = wipeData
                    ? "Программа и пользовательские данные полностью удалены."
                    : "Программа удалена. Данные подписки и списки сохранены в %AppData%\\ouForge\\ouRoute\\data.";
            }
            else
            {
                string target = InstallPathBox.Text.Trim();
                bool desk = DesktopShortcutCheck.IsChecked == true;
                bool startMenu = StartMenuShortcutCheck.IsChecked == true;
                await Task.Run(() => SetupOperations.InstallPayload(target, desk, startMenu, progress));
                FinishHeadline.Text = "ouRoute установлен";
                FinishSubText.Text = $"Папка программы: {target}\nДанные хранятся в %AppData%\\ouForge\\ouRoute\\data.";
            }

            ProgressPanel.Visibility = Visibility.Collapsed;
            FinishPanel.Visibility = Visibility.Visible;
            _phase = WizardPhase.Done;
            ActionBtn.Content = "Готово";
            ActionBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            if (_isUninstall)
                UninstallOptionsPanel.Visibility = Visibility.Visible;
            else
                InstallWelcomePanel.Visibility = Visibility.Visible;
            _phase = WizardPhase.Ready;
            ActionBtn.IsEnabled = true;
            System.Windows.MessageBox.Show($"Ошибка: {ex.Message}", "ouRoute Setup", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void InstallPathBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateDiskSpaceText();

    private void UpdateDiskSpaceText()
    {
        if (DiskSpaceText is null) return;
        double reqMb = Math.Ceiling(_requiredBytes / (1024.0 * 1024.0));
        long? avail = SetupOperations.GetAvailableDiskSpaceBytes(InstallPathBox.Text);
        if (avail.HasValue)
        {
            double availGb = avail.Value / (1024.0 * 1024.0 * 1024.0);
            DiskSpaceText.Text = $"Требуется места на диске: {reqMb:0} МБ (доступно {availGb:0.0} ГБ)";
        }
        else
        {
            DiskSpaceText.Text = $"Требуется места на диске: {reqMb:0} МБ";
        }
    }

    private void Titlebar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
