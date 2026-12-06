using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using QuestDay.Models;
using QuestDay.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace QuestDay;

public partial class MainWindow : Window
{
    private static readonly CultureInfo TrCulture = new("tr-TR");

    private readonly StorageService _storage = new();
    private readonly SecretStoreService _secretStore = new();
    private readonly MailSyncService _mailSync = new();
    private readonly MailAnalyzerService _mailAnalyzer = new();
    private readonly EmailNotifierService _emailNotifier = new();
    private readonly WindowHelper _windowHelper;
    private readonly TrayService _trayService;
    private readonly DispatcherTimer _midnightTimer;
    private readonly DispatcherTimer _geometrySaveTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _startupMailTimer;
    private readonly DispatcherTimer _periodicMailTimer;

    private AppData _data = new();
    private DateOnly _today = DateOnly.FromDateTime(DateTime.Today);
    private DateOnly _selectedDate = DateOnly.FromDateTime(DateTime.Today);
    private DateOnly _displayedMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    private int _lastKnownLevel = 1;
    private bool _isInitializing = true;
    private bool _isUpdatingSettingsUi;
    private bool _isExplicitExit;
    private bool _isMailBusy;
    private bool _isDailySummarySending;
    private bool _startupRetryScheduled;
    private bool _showAllHabits;

    // Active top view: "__calendar__", "__mail__", or RoadmapTab.Id
    private const string TabCalendarId = "__calendar__";
    private const string TabMailId = "__mail__";
    private string _activeTopTabId = TabCalendarId;
    private string _selectedNewTaskColor = "#EF4444";
    private string _selectedNewRoadmapColor = "#8B5CF6";
    private string _selectedEditColor = "#8B5CF6";

    // Fullscreen state
    private bool _isFullscreen;
    private Rect _restoreBounds;
    private bool _wasCompactBeforeFullscreen;

    // Edit modal state
    private ScheduledTask? _editingTask;
    private DailyHabit? _editingHabit;
    private RoadmapItem? _editingRoadmapItem;
    private bool _isSuppressingEditPriorityDefault;

    public MainWindow()
    {
        InitializeComponent();

        _windowHelper = new WindowHelper(this);
        _trayService = new TrayService();

        _trayService.ToggleVisibilityRequested += () => Dispatcher.Invoke(ToggleWindowVisibility);
        _trayService.ShowWindowRequested += () => Dispatcher.Invoke(BringToUserAttention);
        _trayService.ToggleCompactRequested += () => Dispatcher.Invoke(ToggleCompactMode);
        _trayService.PinModeRequested += mode => Dispatcher.Invoke(() => SetPinMode(mode));
        _trayService.ExitRequested += () => Dispatcher.Invoke(PerformExit);

        _midnightTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _midnightTimer.Tick += async (_, _) =>
        {
            var nowToday = DateOnly.FromDateTime(DateTime.Today);
            if (nowToday != _today)
            {
                bool wasOnToday = _selectedDate == _today;
                _today = nowToday;
                if (wasOnToday)
                {
                    _selectedDate = _today;
                    _displayedMonth = new DateOnly(_today.Year, _today.Month, 1);
                }
                RefreshAll();
            }

            await TrySendScheduledDailySummaryAsync();
        };

        _geometrySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _geometrySaveTimer.Tick += (_, _) =>
        {
            _geometrySaveTimer.Stop();
            SaveGeometryToSettings();
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            HideLevelUpToast();
        };

        // 15-second startup delay for first automatic mail scan so Wi-Fi/Ethernet can settle after Windows boot
        _startupMailTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _startupMailTimer.Tick += async (_, _) =>
        {
            _startupMailTimer.Stop();
            await RunSilentBackgroundMailScanAsync(isStartupScan: true);
        };

        // Periodic silent background scan every 30 minutes
        _periodicMailTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _periodicMailTimer.Tick += async (_, _) =>
        {
            await RunSilentBackgroundMailScanAsync(isStartupScan: false);
        };

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        LocationChanged += (_, _) => ScheduleGeometrySave();
        SizeChanged += (_, _) =>
        {
            ScheduleGeometrySave();
            UpdateProgressBars(animate: false);
        };
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _windowHelper.Attach();
        _trayService.Attach(this);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _data = _storage.Load();
        _data.Settings.StartWithWindows = StartupService.IsAutoStartEnabled();

        // Ensure default EE Yol Haritası tab exists
        if (_data.RoadmapTabs.Count == 0)
        {
            _data.RoadmapTabs.Add(new RoadmapTab
            {
                Name = "EE Yol Haritası",
                Icon = "⚡"
            });
            _storage.Save(_data);
        }

        var initialProfile = RpgEngine.CalculateProfile(_data, _today);
        _lastKnownLevel = initialProfile.Level;

        BuildQuickCategoryChips();
        RenderColorSwatches(NewTaskColorSwatches, _selectedNewTaskColor, hex => _selectedNewTaskColor = hex);
        RenderColorSwatches(NewRoadmapColorSwatches, _selectedNewRoadmapColor, hex => _selectedNewRoadmapColor = hex);

        ApplyTheme(_data.Settings.UseDarkTheme);
        ApplyOpacity(_data.Settings.BackgroundOpacity);
        ApplyCompactMode(_data.Settings.IsCompactMode, saveBeforeSwitch: false);
        RestoreWindowPosition();
        ApplyPinModeUi(_data.Settings.PinMode);
        _windowHelper.ApplyPinMode(_data.Settings.PinMode);

        DataPathText.Text = _storage.DataFilePath;

        _isInitializing = false;
        ApplyHeaderProfileIdentity();
        RefreshAll();
        CheckSecretsHealthOnStartup();
        MaybeShowFirstRunWizard();
        _midnightTimer.Start();
        _startupMailTimer.Start();
        _periodicMailTimer.Start();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateProgressBars(animate: false)));
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }));
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExplicitExit && _data.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _midnightTimer.Stop();
        _geometrySaveTimer.Stop();
        _toastTimer.Stop();
        _startupMailTimer.Stop();
        _periodicMailTimer.Stop();
        if (!_isFullscreen)
            SaveGeometryToSettings();
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _windowHelper.Dispose();
        _trayService.Dispose();
        try { System.Windows.Application.Current.Shutdown(0); } catch { }
        Environment.Exit(0);
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (EditOverlay.Visibility == Visibility.Visible)
            {
                CancelEdit_Click(sender, e);
                e.Handled = true;
            }
            else if (QuickMailPasteOverlay.Visibility == Visibility.Visible)
            {
                QuickMailPasteOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (SetupWizardOverlay.Visibility == Visibility.Visible)
            {
                SkipSetupWizard_Click(sender, e);
                e.Handled = true;
            }
            else if (ProfileOverlay.Visibility == Visibility.Visible)
            {
                ProfileOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (KeepImportOverlay.Visibility == Visibility.Visible)
            {
                KeepImportOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (NewTabOverlay.Visibility == Visibility.Visible)
            {
                NewTabOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (_isFullscreen)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
        }
    }

    // ==================== THEME ENGINE ====================

    private void ApplyTheme(bool useDark)
    {
        var res = System.Windows.Application.Current.Resources;

        void SetBrush(string key, string hex)
        {
            res[key] = new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        }

        if (!useDark)
        {
            SetBrush("AppBgBrush", "#ECEEF3");
            SetBrush("HeaderBgBrush", "#F2F3F7");
            SetBrush("PanelBgBrush", "#F6F7FA");
            SetBrush("SubtleSurfaceBrush", "#ECEEF3");
            SetBrush("SurfaceHoverBrush", "#E3E6EE");
            SetBrush("InputBgBrush", "#EFF1F5");
            SetBrush("BorderBrushMain", "#DCDFE8");
            SetBrush("BorderBrushSoft", "#E4E7EF");

            SetBrush("TextPrimaryBrush", "#242834");
            SetBrush("TextSecondaryBrush", "#5E6678");
            SetBrush("TextMutedBrush", "#8C94A6");

            SetBrush("AccentBrush", "#7C3AED");
            SetBrush("AccentSoftBgBrush", "#ECE6FF");
            SetBrush("AccentSoftBorderBrush", "#D4C8FA");
            SetBrush("AccentTextBrush", "#6D28D9");

            SetBrush("SuccessBrush", "#10B981");
            SetBrush("SuccessSoftBgBrush", "#E4F7EE");
            SetBrush("SuccessSoftBorderBrush", "#A7E6CB");
            SetBrush("SuccessTextBrush", "#059669");

            SetBrush("DangerBrush", "#DC2626");
            SetBrush("DangerSoftBgBrush", "#FEE2E2");
            SetBrush("DangerSoftBorderBrush", "#FECACA");
            SetBrush("DangerTextBrush", "#DC2626");

            SetBrush("StreakSoftBgBrush", "#FBF3DE");
            SetBrush("StreakSoftBorderBrush", "#F2D99A");
            SetBrush("StreakTextBrush", "#A16207");

            SetBrush("TrackBgBrush", "#DFE3EC");
            SetBrush("OverlayScrimBrush", "#59111827");
            SetBrush("ScrollThumbBrush", "#C5CBD9");

            RootBackgroundBrush.Color = Color.FromRgb(233, 236, 242);
            ThemeToggleButton.Content = "🌙";
            ThemeToggleButton.ToolTip = "Discord Grisi (Gece Modu)'na geç";
        }
        else
        {
            SetBrush("AppBgBrush", "#1E1F22");
            SetBrush("HeaderBgBrush", "#2B2D31");
            SetBrush("PanelBgBrush", "#313338");
            SetBrush("SubtleSurfaceBrush", "#2B2D31");
            SetBrush("SurfaceHoverBrush", "#3A3D44");
            SetBrush("InputBgBrush", "#1E1F22");
            SetBrush("BorderBrushMain", "#3F4147");
            SetBrush("BorderBrushSoft", "#383A40");

            SetBrush("TextPrimaryBrush", "#DBDEE1");
            SetBrush("TextSecondaryBrush", "#949BA4");
            SetBrush("TextMutedBrush", "#6D737C");

            SetBrush("AccentBrush", "#7C6EF6");
            SetBrush("AccentSoftBgBrush", "#36344A");
            SetBrush("AccentSoftBorderBrush", "#514D75");
            SetBrush("AccentTextBrush", "#C4BFFA");

            SetBrush("SuccessBrush", "#23A55A");
            SetBrush("SuccessSoftBgBrush", "#24382E");
            SetBrush("SuccessSoftBorderBrush", "#2D5A40");
            SetBrush("SuccessTextBrush", "#5CE08E");

            SetBrush("DangerBrush", "#DA373C");
            SetBrush("DangerSoftBgBrush", "#3E2428");
            SetBrush("DangerSoftBorderBrush", "#6E3339");
            SetBrush("DangerTextBrush", "#F87171");

            SetBrush("StreakSoftBgBrush", "#3A3222");
            SetBrush("StreakSoftBorderBrush", "#61512F");
            SetBrush("StreakTextBrush", "#F0B232");

            SetBrush("TrackBgBrush", "#1E1F22");
            SetBrush("OverlayScrimBrush", "#99111214");
            SetBrush("ScrollThumbBrush", "#4E5058");

            RootBackgroundBrush.Color = Color.FromRgb(30, 31, 34);
            ThemeToggleButton.Content = "☀";
            ThemeToggleButton.ToolTip = "Yumuşak Açık (Gündüz Modu)'na geç";
        }

        if (!_isInitializing)
            RefreshAll();
    }

    private Brush ResBrush(string key) => (Brush)FindResource(key);

    // ==================== COLOR SWATCHES & CATEGORY CHIPS ====================

    private void BuildQuickCategoryChips()
    {
        QuickCategoryChipsPanel.Children.Clear();

        var presets = new (string Label, string ColorHex, int? ForceXp)[]
        {
            ("Sınav", "#EF4444", null),
            ("Ödev", "#F97316", null),
            ("Lab", "#8B5CF6", null),
            ("Proje", "#EC4899", null),
            ("Event", RpgEngine.BonusEventColorHex, RpgEngine.BonusEventPoints),
            ("Genel", "#3B82F6", null)
        };

        foreach (var (label, colorHex, forceXp) in presets)
        {
            var c = ParseHexColor(colorHex);
            string display = forceXp.HasValue ? $"{label} (+{forceXp} Bonus)" : label;
            var chip = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("GhostButtonStyle"),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 4, 2),
                ToolTip = forceXp.HasValue
                    ? "Opsiyonel Bonus Event (Side Quest): Turkuaz, +50 Bonus XP, katılmazsan günlük yüzden düşmez"
                    : $"Sınıflandırma: {label}",
                Content = new StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal,
                    Children =
                    {
                        new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(c), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = display, FontSize = 10.5, Foreground = ResBrush("TextSecondaryBrush") }
                    }
                }
            };
            chip.Click += (_, _) =>
            {
                NewTaskCategoryBox.Text = label;
                _selectedNewTaskColor = colorHex;
                if (forceXp.HasValue)
                {
                    NewKindBonus.IsChecked = true;
                    NewTaskPointsBox.Text = forceXp.Value.ToString();
                }
                RenderColorSwatches(NewTaskColorSwatches, _selectedNewTaskColor, hex => _selectedNewTaskColor = hex);
            };
            QuickCategoryChipsPanel.Children.Add(chip);
        }
    }

    private void RenderColorSwatches(System.Windows.Controls.Panel container, string activeHex, Action<string> onSelect)
    {
        container.Children.Clear();
        foreach (string hex in RpgEngine.EventPalette)
        {
            bool isSelected = string.Equals(hex, activeHex, StringComparison.OrdinalIgnoreCase);
            var swatchColor = ParseHexColor(hex);

            var outer = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(2),
                Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = new Thickness(isSelected ? 1.8 : 0),
                BorderBrush = isSelected ? ResBrush("TextPrimaryBrush") : Brushes.Transparent,
                Background = Brushes.Transparent,
                Child = new Ellipse
                {
                    Fill = new SolidColorBrush(swatchColor),
                    Width = 13,
                    Height = 13
                }
            };

            string capturedHex = hex;
            outer.MouseLeftButtonDown += (_, _) =>
            {
                onSelect(capturedHex);
                RenderColorSwatches(container, capturedHex, onSelect);
            };
            container.Children.Add(outer);
        }
    }

    private static Color ParseHexColor(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
                return (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        }
        catch { }
        return Color.FromRgb(139, 92, 246);
    }

    private static Border CreateCategoryBadge(string category, string colorHex)
    {
        var c = ParseHexColor(colorHex);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(42, c.R, c.G, c.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, c.R, c.G, c.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = category.ToUpper(TrCulture),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(c)
            }
        };
    }

    // ==================== TOP NAVIGATION TABS ====================

    private void RenderTopTabs()
    {
        TopTabsPanel.Children.Clear();

        // Tab 0: Calendar & Daily Tasks
        TopTabsPanel.Children.Add(CreateTopTabButton(
            label: "Takvim & Görevler",
            badgeText: null,
            isActive: _activeTopTabId == TabCalendarId,
            onClick: () =>
            {
                _activeTopTabId = TabCalendarId;
                RefreshAll();
            }));

        // Tab 1: Mailden Yakalananlar (AI Okul Maili)
        int pendingMailCount = _data.PendingMailItems.Count;
        TopTabsPanel.Children.Add(CreateTopTabButton(
            label: "📥 Mailden Yakalananlar",
            badgeText: pendingMailCount > 0 ? pendingMailCount.ToString() : null,
            isActive: _activeTopTabId == TabMailId,
            onClick: () =>
            {
                _activeTopTabId = TabMailId;
                RefreshAll();
            }));

        // Roadmap Tabs (e.g. ⚡ EE Yol Haritası + any user-created tabs)
        foreach (var tab in _data.RoadmapTabs)
        {
            int done = tab.Items.Count(i => i.Status == CheckStatus.Done);
            int total = tab.Items.Count;
            string badge = total > 0 ? $"{done}/{total}" : "";

            string tabId = tab.Id;
            TopTabsPanel.Children.Add(CreateTopTabButton(
                label: $"{tab.Icon} {tab.Name}",
                badgeText: badge,
                isActive: _activeTopTabId == tabId,
                onClick: () =>
                {
                    _activeTopTabId = tabId;
                    RefreshAll();
                }));
        }

        // "+ Sekme" Button
        var addTabBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "+ Sekme",
            FontSize = 11.5,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(4, 0, 0, 0),
            Foreground = ResBrush("AccentTextBrush"),
            ToolTip = "Yeni gelişim / kontrol listesi sekmesi ekle"
        };
        addTabBtn.Click += (_, _) =>
        {
            NewTabNameBox.Text = string.Empty;
            NewTabOverlay.Visibility = Visibility.Visible;
            NewTabNameBox.Focus();
        };
        TopTabsPanel.Children.Add(addTabBtn);
    }

    private UIElement CreateTopTabButton(string label, string? badgeText, bool isActive, Action onClick)
    {
        var content = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = isActive ? ResBrush("AccentTextBrush") : ResBrush("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            content.Children.Add(new Border
            {
                Background = isActive ? ResBrush("AccentBrush") : ResBrush("SubtleSurfaceBrush"),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(5.5, 1, 5.5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isActive ? Brushes.White : ResBrush("TextMutedBrush")
                }
            });
        }

        var border = new Border
        {
            Background = isActive ? ResBrush("AccentSoftBgBrush") : Brushes.Transparent,
            BorderBrush = isActive ? ResBrush("AccentSoftBorderBrush") : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = content
        };

        border.MouseEnter += (_, _) =>
        {
            if (!isActive)
                border.Background = ResBrush("SurfaceHoverBrush");
        };
        border.MouseLeave += (_, _) =>
        {
            if (!isActive)
                border.Background = Brushes.Transparent;
        };
        border.MouseLeftButtonDown += (_, _) => onClick();

        return border;
    }

    private RoadmapTab? GetActiveRoadmapTab() =>
        _activeTopTabId == TabCalendarId || _activeTopTabId == TabMailId
            ? null
            : _data.RoadmapTabs.FirstOrDefault(t => t.Id == _activeTopTabId);

    // ==================== GEOMETRY & FULLSCREEN ====================

    private void RestoreWindowPosition()
    {
        var workArea = SystemParameters.WorkArea;

        if (_data.Settings.WindowLeft.HasValue && _data.Settings.WindowTop.HasValue)
        {
            double left = _data.Settings.WindowLeft.Value;
            double top = _data.Settings.WindowTop.Value;

            double minLeft = SystemParameters.VirtualScreenLeft - Width + 80;
            double maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80;
            double minTop = SystemParameters.VirtualScreenTop;
            double maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80;

            Left = Math.Clamp(left, minLeft, maxLeft);
            Top = Math.Clamp(top, minTop, maxTop);
        }
        else
        {
            Left = Math.Max(workArea.Left + 16, workArea.Right - Width - 24);
            Top = workArea.Top + 24;
        }
    }

    private void ScheduleGeometrySave()
    {
        if (_isInitializing || _isFullscreen || WindowState != WindowState.Normal) return;
        _geometrySaveTimer.Stop();
        _geometrySaveTimer.Start();
    }

    private void SaveGeometryToSettings()
    {
        if (_isInitializing || _isFullscreen) return;

        _data.Settings.WindowLeft = Left;
        _data.Settings.WindowTop = Top;

        if (_data.Settings.IsCompactMode)
        {
            _data.Settings.CompactWidth = Width;
            _data.Settings.CompactHeight = Height;
        }
        else
        {
            _data.Settings.ExpandedWidth = Width;
            _data.Settings.ExpandedHeight = Height;
        }

        _storage.Save(_data);
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _restoreBounds = new Rect(Left, Top, Width, Height);
            _wasCompactBeforeFullscreen = _data.Settings.IsCompactMode;

            if (_data.Settings.IsCompactMode)
                ApplyCompactMode(false, saveBeforeSwitch: false);

            _isFullscreen = true;

            var area = SystemParameters.WorkArea;
            OuterGrid.Margin = new Thickness(0);
            RootCard.CornerRadius = new CornerRadius(0);
            CalendarColumn.Width = new GridLength(Math.Clamp(area.Width * 0.32, 350, 460));

            Left = area.Left;
            Top = area.Top;
            Width = area.Width;
            Height = area.Height;

            FullscreenButton.Content = "❐";
            FullscreenButton.ToolTip = "Eski boyuta dön (Esc / F11)";
            RootCard.Opacity = 1.0;
        }
        else
        {
            _isFullscreen = false;

            OuterGrid.Margin = new Thickness(6);
            RootCard.CornerRadius = new CornerRadius(16);

            if (_wasCompactBeforeFullscreen)
            {
                ApplyCompactMode(true, saveBeforeSwitch: false);
            }
            else
            {
                CalendarColumn.Width = new GridLength(320);
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
            }

            Left = _restoreBounds.Left;
            Top = _restoreBounds.Top;

            FullscreenButton.Content = "▢";
            FullscreenButton.ToolTip = "Tam ekran yap (F11)";
            ApplyOpacity(_data.Settings.BackgroundOpacity);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateProgressBars(animate: false)));
    }

    // ==================== REFRESH & RENDERING ====================

    private void RefreshAll(bool checkLevelUp = false)
    {
        var profile = RpgEngine.CalculateProfile(_data, _today);
        var selectedSummary = RpgEngine.CalculateDaySummary(_data, _selectedDate, _today);
        var todaySummary = _selectedDate == _today
            ? selectedSummary
            : RpgEngine.CalculateDaySummary(_data, _today, _today);

        if (checkLevelUp && profile.Level > _lastKnownLevel)
            ShowLevelUpToast(profile);
        _lastKnownLevel = profile.Level;

        LevelBadgeText.Text = $"Lv. {profile.Level} · {profile.RankTitle}";
        StreakText.Text = $"{profile.CurrentOverallStreak} gün seri";
        BestStreakText.Text = $"{profile.BestOverallStreak} gün";

        int remainingToNext = Math.Max(0, profile.XpRequiredForNextLevel - profile.XpIntoCurrentLevel);
        XpSummaryText.Text = $"{profile.TotalXp} XP  ·  Sonraki seviyeye {remainingToNext} XP";
        XpNextText.Text = $"{profile.XpIntoCurrentLevel} / {profile.XpRequiredForNextLevel} XP";

        RenderTopTabs();

        var activeTab = GetActiveRoadmapTab();
        if (_activeTopTabId == TabCalendarId)
        {
            CalendarMainView.Visibility = Visibility.Visible;
            RoadmapMainView.Visibility = Visibility.Collapsed;
            MailInboxView.Visibility = Visibility.Collapsed;

            DayScoreLabelText.Text = _selectedDate == _today
                ? "Bugünün Puanı"
                : _selectedDate.ToString("d MMM", TrCulture);
            DayPercentText.Text = $"%{selectedSummary.CompletionPercent}";
            DayPointsText.Text = $"{selectedSummary.EarnedPoints} / {selectedSummary.PlannedPoints} XP";
            DayPercentText.Foreground = selectedSummary.CompletionPercent >= 100
                ? ResBrush("SuccessTextBrush")
                : ResBrush("AccentTextBrush");

            string rawDateTitle = _selectedDate.ToString("d MMMM yyyy, dddd", TrCulture);
            SelectedDateTitleText.Text = CapitalizeWords(rawDateTitle);
            TodayBadge.Visibility = _selectedDate == _today ? Visibility.Visible : Visibility.Collapsed;

            RenderCalendar();
            RenderTasks();
            RenderHabits();
        }
        else if (_activeTopTabId == TabMailId)
        {
            CalendarMainView.Visibility = Visibility.Collapsed;
            RoadmapMainView.Visibility = Visibility.Collapsed;
            MailInboxView.Visibility = Visibility.Visible;

            DayScoreLabelText.Text = "Okul Maili";
            DayPercentText.Text = $"{_data.PendingMailItems.Count} bekliyor";
            DayPointsText.Text = _data.MailSettings.LastSyncAt.HasValue
                ? $"Son: {_data.MailSettings.LastSyncAt.Value:HH:mm}"
                : "Henüz taranmadı";
            DayPercentText.Foreground = ResBrush("AccentTextBrush");

            RenderMailInboxView();
        }
        else if (activeTab != null)
        {
            CalendarMainView.Visibility = Visibility.Collapsed;
            MailInboxView.Visibility = Visibility.Collapsed;
            RoadmapMainView.Visibility = Visibility.Visible;

            int done = activeTab.Items.Count(i => i.Status == CheckStatus.Done);
            int total = activeTab.Items.Count;
            int pct = total > 0 ? (int)Math.Round(done * 100.0 / total) : 0;

            DayScoreLabelText.Text = activeTab.Name;
            DayPercentText.Text = $"%{pct}";
            DayPointsText.Text = $"{done} / {total} adım";
            DayPercentText.Foreground = pct >= 100
                ? ResBrush("SuccessTextBrush")
                : ResBrush("AccentTextBrush");

            RenderRoadmapTab(activeTab);
        }

        _trayService.UpdateTooltip(profile.Level, profile.RankTitle, todaySummary.CompletionPercent);
        UpdateProgressBars(animate: true);
        if (ProfileOverlay.Visibility == Visibility.Visible)
            RenderProfileView();
    }

    private void UpdateProgressBars(bool animate)
    {
        var profile = RpgEngine.CalculateProfile(_data, _today);
        if (XpBarFill.Parent is FrameworkElement xpParent && xpParent.ActualWidth > 0)
        {
            double targetW = xpParent.ActualWidth * (profile.LevelProgressPercent / 100.0);
            SetBarWidth(XpBarFill, targetW, animate);
        }

        var activeTab = GetActiveRoadmapTab();
        int contextPct;
        if (activeTab == null)
        {
            contextPct = RpgEngine.CalculateDaySummary(_data, _selectedDate, _today).CompletionPercent;
        }
        else
        {
            int done = activeTab.Items.Count(i => i.Status == CheckStatus.Done);
            int total = activeTab.Items.Count;
            contextPct = total > 0 ? (int)Math.Round(done * 100.0 / total) : 0;

            if (RoadmapProgressBarFill.Parent is FrameworkElement rmParent && rmParent.ActualWidth > 0)
            {
                SetBarWidth(RoadmapProgressBarFill, rmParent.ActualWidth * (contextPct / 100.0), animate);
            }
        }

        if (DayBarFill.Parent is FrameworkElement dayParent && dayParent.ActualWidth > 0)
        {
            SetBarWidth(DayBarFill, dayParent.ActualWidth * (contextPct / 100.0), animate);
            DayBarFill.Background = contextPct >= 100
                ? ResBrush("SuccessBrush")
                : ResBrush("AccentBrush");
        }
    }

    private static void SetBarWidth(Border bar, double targetWidth, bool animate)
    {
        targetWidth = Math.Max(0, targetWidth);
        if (!animate)
        {
            bar.BeginAnimation(WidthProperty, null);
            bar.Width = targetWidth;
            return;
        }

        var anim = new DoubleAnimation
        {
            To = targetWidth,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        bar.BeginAnimation(WidthProperty, anim);
    }

    // ==================== CALENDAR RENDERING (CLEAR COLOR-CODED EVENTS!) ====================

    private void RenderCalendar()
    {
        PrevMonthTextButton.Content = CapitalizeFirst(_displayedMonth.AddMonths(-1).ToString("MMMM yyyy", TrCulture));
        MonthTitleText.Text = CapitalizeFirst(_displayedMonth.ToString("MMMM yyyy", TrCulture));
        NextMonthTextButton.Content = CapitalizeFirst(_displayedMonth.AddMonths(1).ToString("MMMM yyyy", TrCulture));

        var (monthXp, monthDone) = RpgEngine.CalculateMonthStats(_data, _displayedMonth.Year, _displayedMonth.Month);
        MonthXpText.Text = $"+{monthXp}";
        MonthCompletedText.Text = monthDone.ToString();

        CalendarDaysGrid.Children.Clear();

        var firstOfMonth = new DateOnly(_displayedMonth.Year, _displayedMonth.Month, 1);
        int mondayOffset = ((int)firstOfMonth.DayOfWeek + 6) % 7;
        DateOnly gridStart = firstOfMonth.AddDays(-mondayOffset);

        for (int i = 0; i < 42; i++)
        {
            DateOnly cellDate = gridStart.AddDays(i);
            bool isCurrentMonth = cellDate.Month == _displayedMonth.Month && cellDate.Year == _displayedMonth.Year;
            bool isToday = cellDate == _today;
            bool isSelected = cellDate == _selectedDate;

            var summary = RpgEngine.CalculateDaySummary(_data, cellDate, _today);
            string key = RpgEngine.ToDateKey(cellDate);
            var dayEvents = _data.Tasks.Where(t => t.DateKey == key).ToList();

            CalendarDaysGrid.Children.Add(CreateCalendarCell(cellDate, isCurrentMonth, isToday, isSelected, summary, dayEvents));
        }
    }

    private UIElement CreateCalendarCell(
        DateOnly date,
        bool isCurrentMonth,
        bool isToday,
        bool isSelected,
        DaySummary summary,
        List<ScheduledTask> dayEvents)
    {
        bool hasEvents = dayEvents.Count > 0;
        Color primaryEventColor = hasEvents
            ? ParseHexColor(RpgEngine.ResolveTaskColorHex(dayEvents[0]))
            : Colors.Transparent;

        var container = new Grid
        {
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = Brushes.Transparent,
            Margin = new Thickness(1)
        };

        var stack = new StackPanel
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var circle = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        Brush defaultCircleBg = Brushes.Transparent;

        if (isSelected)
        {
            circle.Background = new LinearGradientBrush(
                Color.FromRgb(139, 92, 246),
                Color.FromRgb(124, 58, 237),
                45);
            circle.BorderThickness = new Thickness(0);
            defaultCircleBg = circle.Background;
        }
        else if (hasEvents)
        {
            // Clearly highlight days that have scheduled events using the event's own color!
            defaultCircleBg = new SolidColorBrush(Color.FromArgb(46, primaryEventColor.R, primaryEventColor.G, primaryEventColor.B));
            circle.Background = defaultCircleBg;
            circle.BorderBrush = new SolidColorBrush(Color.FromArgb(200, primaryEventColor.R, primaryEventColor.G, primaryEventColor.B));
            circle.BorderThickness = new Thickness(1.5);
        }
        else if (isToday)
        {
            circle.Background = Brushes.Transparent;
            circle.BorderBrush = ResBrush("AccentBrush");
            circle.BorderThickness = new Thickness(1.5);
        }
        else
        {
            circle.Background = Brushes.Transparent;
            circle.BorderThickness = new Thickness(0);
        }

        var dayText = new TextBlock
        {
            Text = date.Day.ToString(),
            FontSize = 13,
            FontWeight = isSelected || isToday || hasEvents ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isSelected
                ? Brushes.White
                : !isCurrentMonth
                    ? ResBrush("TextMutedBrush")
                    : isToday
                        ? ResBrush("AccentTextBrush")
                        : ResBrush("TextPrimaryBrush"),
            Opacity = isCurrentMonth || isSelected || hasEvents ? 1.0 : 0.50,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        circle.Child = dayText;
        stack.Children.Add(circle);

        // Dots row underneath: ONLY for real scheduled events (each in its own color) or completed habit days!
        var dotsPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Height = 8,
            Margin = new Thickness(0, 2, 0, 0)
        };

        if (hasEvents)
        {
            foreach (var ev in dayEvents.Take(4))
            {
                var c = ParseHexColor(RpgEngine.ResolveTaskColorHex(ev));
                dotsPanel.Children.Add(new Ellipse
                {
                    Width = 5.5,
                    Height = 5.5,
                    Fill = new SolidColorBrush(c),
                    Opacity = ev.IsCompleted ? 0.55 : 1.0,
                    Margin = new Thickness(1, 0, 1, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }
        else if (summary.EarnedPoints > 0)
        {
            // Subtle green dot only when user actually earned XP on that day
            dotsPanel.Children.Add(new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = ResBrush("SuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        stack.Children.Add(dotsPanel);
        container.Children.Add(stack);

        // Rich tooltip showing exact events on that date
        string dateTooltipHeader = CapitalizeWords(date.ToString("d MMMM yyyy, dddd", TrCulture));
        if (hasEvents)
        {
            var lines = dayEvents
                .OrderBy(ev => RpgEngine.GetStartTimeSortKey(ev.StartTime))
                .Select(ev =>
                {
                    string sched = RpgEngine.FormatEmailSchedulePrefix(ev.StartTime, ev.Location);
                    string cat = string.IsNullOrWhiteSpace(ev.Category) ? "" : $"[{ev.Category}] ";
                    if (ev.Kind == EntryKind.Reminder)
                        return $"📅 {sched}{cat}{ev.Title} (Anımsatıcı)";
                    if (RpgEngine.IsBonusTask(ev))
                        return $"{(ev.IsCompleted ? "✓ " : "✦ ")}{sched}{cat}{ev.Title} (+{ev.Points} Bonus XP)";
                    return $"{(ev.IsCompleted ? "✓ " : "• ")}{sched}{cat}{ev.Title} (+{ev.Points} XP)";
                });
            container.ToolTip = $"{dateTooltipHeader}\n" + string.Join("\n", lines);
        }
        else if (summary.EarnedPoints > 0)
        {
            container.ToolTip = $"{dateTooltipHeader}\nKazanılan: {summary.EarnedPoints} XP (%{summary.CompletionPercent})";
        }
        else
        {
            container.ToolTip = $"{dateTooltipHeader}\nPlanlı event yok";
        }

        container.MouseEnter += (_, _) =>
        {
            if (!isSelected)
                circle.Background = ResBrush("SurfaceHoverBrush");
        };
        container.MouseLeave += (_, _) =>
        {
            if (!isSelected)
                circle.Background = defaultCircleBg;
        };
        container.MouseLeftButtonDown += (_, _) =>
        {
            _selectedDate = date;
            _displayedMonth = new DateOnly(date.Year, date.Month, 1);
            RefreshAll();
        };

        return container;
    }

    // ==================== SCHEDULED EVENTS RENDERING ====================

    private void RenderTasks()
    {
        TasksListPanel.Children.Clear();
        string dateKey = RpgEngine.ToDateKey(_selectedDate);

        // Chronological sort: timed entries first (earliest -> latest), untimed entries below
        var tasks = _data.Tasks
            .Where(t => t.DateKey == dateKey)
            .OrderBy(t => (t.Kind != EntryKind.Reminder && t.IsCompleted) ? 1 : 0)
            .ThenBy(t => RpgEngine.GetStartTimeSortKey(t.StartTime))
            .ThenBy(t => t.Kind == EntryKind.Reminder ? 0 : 1)
            .ThenByDescending(t => t.Priority)
            .ThenByDescending(t => t.Points)
            .ThenBy(t => t.CreatedAt)
            .ToList();

        int reminderCount = tasks.Count(t => t.Kind == EntryKind.Reminder);
        var checkable = tasks.Where(t => t.Kind != EntryKind.Reminder).ToList();
        int doneCount = checkable.Count(t => t.IsCompleted);

        if (tasks.Count == 0)
            DayTasksCountText.Text = "0 kayıt";
        else if (reminderCount > 0 && checkable.Count > 0)
            DayTasksCountText.Text = $"{reminderCount} anımsatıcı · {doneCount}/{checkable.Count} görev";
        else if (reminderCount > 0)
            DayTasksCountText.Text = $"{reminderCount} anımsatıcı";
        else
            DayTasksCountText.Text = $"{doneCount}/{checkable.Count} tamamlandı";

        TasksEmptyText.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var task in tasks)
            TasksListPanel.Children.Add(CreateTaskRow(task));
    }

    private UIElement CreateTaskRow(ScheduledTask task)
    {
        bool isReminder = task.Kind == EntryKind.Reminder;
        bool isBonus = RpgEngine.IsBonusTask(task);
        bool canComplete = RpgEngine.CanCompleteOnDate(task.DateKey, _today);
        string colorHex = RpgEngine.ResolveTaskColorHex(task);
        Color accentColor = ParseHexColor(colorHex);

        var card = new Border
        {
            Background = (!isReminder && task.IsCompleted) ? ResBrush("SubtleSurfaceBrush") : ResBrush("PanelBgBrush"),
            BorderBrush = ResBrush("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 6),
            ClipToBounds = true
        };

        var outerGrid = new Grid();
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4.5) });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left colored event accent bar
        var colorBar = new Border
        {
            Background = new SolidColorBrush(accentColor),
            Opacity = (!isReminder && task.IsCompleted) ? 0.45 : 1.0
        };
        Grid.SetColumn(colorBar, 0);
        outerGrid.Children.Add(colorBar);

        var grid = new Grid { Margin = new Thickness(10, 9, 8, 9) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // CheckBox OR static Reminder icon
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Category badge
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Title
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // XP badge (hidden for Reminder)
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Actions

        if (isReminder)
        {
            // Non-clickable static calendar/reminder icon — NO checkbox!
            var reminderIcon = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromArgb(35, accentColor.R, accentColor.G, accentColor.B)),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Anımsatıcı (XP ve günlük tamamlama yüzdesine dahil edilmez)",
                Child = new TextBlock
                {
                    Text = "📅",
                    FontSize = 11.5,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(reminderIcon, 0);
            grid.Children.Add(reminderIcon);
        }
        else
        {
            var checkBox = new System.Windows.Controls.CheckBox
            {
                Style = (Style)FindResource("QuestCheckBoxStyle"),
                IsChecked = task.IsCompleted,
                IsEnabled = canComplete || task.IsCompleted,
                Opacity = canComplete ? 1.0 : 0.38,
                Margin = new Thickness(0, 0, 10, 0)
            };

            if (!canComplete)
            {
                checkBox.ToolTip = "Gelecek tarihteki görevler günü gelmeden tamamlanamaz";
                ToolTipService.SetShowOnDisabled(checkBox, true);
            }

            checkBox.Click += (_, _) =>
            {
                bool desired = checkBox.IsChecked == true;
                if (!RpgEngine.TryToggleTaskCompletion(task, desired, _today))
                {
                    checkBox.IsChecked = task.IsCompleted;
                    return;
                }
                _storage.Save(_data);
                RefreshAll(checkLevelUp: task.IsCompleted);
            };
            Grid.SetColumn(checkBox, 0);
            grid.Children.Add(checkBox);
        }

        if (!string.IsNullOrWhiteSpace(task.Category))
        {
            var badge = CreateCategoryBadge(task.Category, colorHex);
            Grid.SetColumn(badge, 1);
            grid.Children.Add(badge);
        }

        var titleStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var titleText = new TextBlock
        {
            Text = task.Title,
            FontSize = 13,
            FontWeight = (!isReminder && task.IsCompleted) ? FontWeights.Normal : FontWeights.Medium,
            Foreground = (!isReminder && task.IsCompleted) ? ResBrush("TextMutedBrush") : ResBrush("TextPrimaryBrush"),
            TextDecorations = (!isReminder && task.IsCompleted) ? TextDecorations.Strikethrough : null,
            TextWrapping = TextWrapping.Wrap
        };
        titleStack.Children.Add(titleText);

        // Compact metadata sub-row: only rendered when time, location, or description exists
        string timeRange = RpgEngine.FormatTimeRange(task.StartTime, task.EndTime);
        string? locText = string.IsNullOrWhiteSpace(task.Location) ? null : task.Location.Trim();
        string? noteText = !string.IsNullOrWhiteSpace(task.Description)
            ? task.Description.Trim()
            : (!string.IsNullOrWhiteSpace(task.Summary) ? task.Summary.Trim() : null);

        Border? expandableDescPanel = null;
        TextBlock? descToggleLabel = null;

        if (!string.IsNullOrEmpty(timeRange) || locText != null || noteText != null)
        {
            var metaRow = new WrapPanel
            {
                Margin = new Thickness(0, 3, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            if (!string.IsNullOrEmpty(timeRange))
            {
                metaRow.Children.Add(new TextBlock
                {
                    Text = $"🕒 {timeRange}",
                    FontSize = 11,
                    Foreground = ResBrush("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, locText != null || noteText != null ? 8 : 0, 0)
                });
            }

            if (locText != null)
            {
                if (!string.IsNullOrEmpty(timeRange))
                {
                    metaRow.Children.Add(new TextBlock
                    {
                        Text = "•",
                        FontSize = 11,
                        Foreground = ResBrush("TextMutedBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(-4, 0, 6, 0)
                    });
                }

                metaRow.Children.Add(new TextBlock
                {
                    Text = $"📍 {locText}",
                    FontSize = 11,
                    Foreground = ResBrush("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, noteText != null ? 8 : 0, 0)
                });
            }

            if (noteText != null)
            {
                descToggleLabel = new TextBlock
                {
                    Text = "📝 Detay ▾",
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = ResBrush("AccentTextBrush")
                };

                var notePill = new Border
                {
                    Background = ResBrush("AccentSoftBgBrush"),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 1, 6, 1),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = noteText.Length > 140 ? noteText[..140] + "..." : noteText,
                    Child = descToggleLabel
                };

                expandableDescPanel = new Border
                {
                    Background = ResBrush("SubtleSurfaceBrush"),
                    BorderBrush = ResBrush("BorderBrushSoft"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 6, 0, 0),
                    Visibility = Visibility.Collapsed,
                    Child = new TextBlock
                    {
                        Text = noteText,
                        FontSize = 11.8,
                        Foreground = ResBrush("TextSecondaryBrush"),
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 17
                    }
                };

                void ToggleDescription()
                {
                    bool expand = expandableDescPanel.Visibility != Visibility.Visible;
                    expandableDescPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                    descToggleLabel.Text = expand ? "📝 Detay ▴" : "📝 Detay ▾";
                }

                notePill.MouseLeftButtonDown += (_, e) =>
                {
                    ToggleDescription();
                    e.Handled = true;
                };

                titleText.Cursor = System.Windows.Input.Cursors.Hand;
                titleText.MouseLeftButtonDown += (_, _) => ToggleDescription();

                metaRow.Children.Add(notePill);
            }

            titleStack.Children.Add(metaRow);
            if (expandableDescPanel != null)
                titleStack.Children.Add(expandableDescPanel);
        }

        Grid.SetColumn(titleStack, 2);
        grid.Children.Add(titleStack);

        if (!isReminder)
        {
            var xpBadge = isBonus
                ? CreateBonusXpPill(task.Points, task.IsCompleted)
                : CreateXpPill(task.Points, task.IsCompleted);
            Grid.SetColumn(xpBadge, 3);
            grid.Children.Add(xpBadge);
        }

        if (isReminder)
        {
            card.ToolTip = string.IsNullOrWhiteSpace(task.Summary)
                ? "Anımsatıcı (Event): Sadece hatırlatıcı olarak görünür, XP ve günlük yüzdeyi etkilemez."
                : $"Anımsatıcı: {task.Summary}";
        }
        else if (isBonus)
        {
            card.ToolTip = "Opsiyonel Bonus Event (Side Quest): Katılmazsan günlük yüzden ve serin düşmez; katılıp işaretlersen +50 Bonus XP kazanırsın.";
        }
        else if (!string.IsNullOrWhiteSpace(task.Summary))
        {
            card.ToolTip = $"Kaynak: {task.Source}\n{task.Summary}";
        }

        var actions = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };

        var editBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✎",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11.5,
            ToolTip = "Düzenle (Renk, Etiket, XP)"
        };
        editBtn.Click += (_, _) => OpenEditTaskModal(task);
        actions.Children.Add(editBtn);

        var deleteBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✕",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11,
            ToolTip = "Sil"
        };
        deleteBtn.Click += (_, _) =>
        {
            _data.Tasks.Remove(task);
            _storage.Save(_data);
            RefreshAll();
        };
        actions.Children.Add(deleteBtn);

        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);

        Grid.SetColumn(grid, 1);
        outerGrid.Children.Add(grid);
        card.Child = outerGrid;
        return card;
    }

    // ==================== DAILY HABITS WITH YAPTIM / YAPMADIM ====================

    private void ToggleAllHabitsButton_Click(object sender, RoutedEventArgs e)
    {
        _showAllHabits = !_showAllHabits;
        ToggleAllHabitsButton.Content = _showAllHabits ? "Sadece Bu Gün" : "Tümünü Yönet";
        ToggleAllHabitsButton.Foreground = _showAllHabits ? ResBrush("AccentTextBrush") : ResBrush("TextSecondaryBrush");
        RenderHabits();
    }

    private void RenderHabits()
    {
        HabitsListPanel.Children.Clear();
        string dateKey = RpgEngine.ToDateKey(_selectedDate);
        _data.HabitCompletionsByDate.TryGetValue(dateKey, out var completedMap);
        completedMap ??= [];

        _data.HabitMissedByDate.TryGetValue(dateKey, out var missedSet);
        missedSet ??= [];

        var allActive = _data.Habits.Where(h => !h.IsArchived).ToList();
        var dueHabits = allActive
            .Where(h => h.IsDueOn(_selectedDate) || completedMap.ContainsKey(h.Id))
            .OrderBy(h => completedMap.ContainsKey(h.Id) || missedSet.Contains(h.Id))
            .ThenByDescending(h => h.Priority)
            .ThenByDescending(h => h.Points)
            .ToList();

        var restingHabits = allActive
            .Where(h => !h.IsDueOn(_selectedDate) && !completedMap.ContainsKey(h.Id))
            .OrderByDescending(h => h.Priority)
            .ThenByDescending(h => h.Points)
            .ToList();

        int doneCount = dueHabits.Count(h => completedMap.ContainsKey(h.Id));
        HabitsCountText.Text = dueHabits.Count == 0
            ? "(0)"
            : $"({doneCount}/{dueHabits.Count})";

        HabitsRestHintText.Text = restingHabits.Count > 0 && !_showAllHabits
            ? $"· {restingHabits.Count} dinlenmede"
            : string.Empty;

        ToggleAllHabitsButton.Visibility = allActive.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool hasAnythingToShow = dueHabits.Count > 0 || (_showAllHabits && restingHabits.Count > 0);
        HabitsEmptyText.Visibility = hasAnythingToShow ? Visibility.Collapsed : Visibility.Visible;
        if (!hasAnythingToShow)
        {
            HabitsEmptyText.Text = allActive.Count == 0
                ? "Henüz alışkanlık yok. '+ Alışkanlık Ekle' ile günlük, X günde bir veya belirli günler için ekleyebilirsin."
                : "Bu gün için aktif alışkanlık yok (hepsi dinlenme gününde). Düzenlemek için 'Tümünü Yönet'e tıklayabilirsin.";
        }

        foreach (var habit in dueHabits)
        {
            CheckStatus status = completedMap.TryGetValue(habit.Id, out int earnedSnap)
                ? CheckStatus.Done
                : missedSet.Contains(habit.Id)
                    ? CheckStatus.NotDone
                    : CheckStatus.Pending;

            int displayPoints = status == CheckStatus.Done ? earnedSnap : RpgEngine.ClampPoints(habit.Points);
            int streak = RpgEngine.GetHabitStreak(_data, habit.Id, _today);
            HabitsListPanel.Children.Add(CreateHabitRow(habit, status, displayPoints, streak, isDueOnSelected: true));
        }

        if (_showAllHabits)
        {
            foreach (var habit in restingHabits)
            {
                int streak = RpgEngine.GetHabitStreak(_data, habit.Id, _today);
                HabitsListPanel.Children.Add(CreateHabitRow(habit, CheckStatus.Pending, RpgEngine.ClampPoints(habit.Points), streak, isDueOnSelected: false));
            }
        }
    }

    private UIElement CreateHabitRow(DailyHabit habit, CheckStatus status, int displayPoints, int streak, bool isDueOnSelected)
    {
        bool isDone = status == CheckStatus.Done;
        bool isMissed = status == CheckStatus.NotDone;

        var card = new Border
        {
            Background = (!isDueOnSelected || isDone || isMissed) ? ResBrush("SubtleSurfaceBrush") : ResBrush("PanelBgBrush"),
            BorderBrush = isDone
                ? ResBrush("SuccessSoftBorderBrush")
                : isMissed
                    ? ResBrush("DangerSoftBorderBrush")
                    : ResBrush("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11, 8, 8, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Opacity = isDueOnSelected ? 1.0 : 0.72
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Priority dot
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Title + recurrence tag
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Streak pill
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // XP badge
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Yaptım/Yapmadım OR Rest badge
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Edit/Delete

        var prioDot = new Ellipse
        {
            Width = 7.5,
            Height = 7.5,
            Fill = GetPriorityBrush(habit.Priority),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0),
            ToolTip = $"Öncelik: {RpgEngine.GetPriorityLabel(habit.Priority)}"
        };
        Grid.SetColumn(prioDot, 0);
        grid.Children.Add(prioDot);

        var titleStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };

        var titleText = new TextBlock
        {
            Text = habit.Title,
            FontSize = 13,
            FontWeight = (!isDueOnSelected || isDone || isMissed) ? FontWeights.Normal : FontWeights.Medium,
            Foreground = (!isDueOnSelected || isDone || isMissed) ? ResBrush("TextMutedBrush") : ResBrush("TextPrimaryBrush"),
            TextDecorations = isDone ? TextDecorations.Strikethrough : null,
            TextWrapping = TextWrapping.Wrap
        };
        titleStack.Children.Add(titleText);

        // Show subtle recurrence tag (always for non-daily habits, and also in Manage All view)
        if (habit.RecurrenceType != HabitRecurrenceType.Daily || _showAllHabits)
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = $"↻ {habit.GetRecurrenceLabel()}",
                FontSize = 10.5,
                Foreground = ResBrush("TextMutedBrush"),
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        if (streak > 0)
        {
            var streakBadge = new Border
            {
                Background = ResBrush("StreakSoftBgBrush"),
                BorderBrush = ResBrush("StreakSoftBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6.5, 2, 6.5, 2),
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Üst üste {streak} aktif gün serisi (dinlenme günleri seriyi bozmaz)"
            };
            streakBadge.Child = new TextBlock
            {
                Text = $"{streak}g",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResBrush("StreakTextBrush")
            };
            Grid.SetColumn(streakBadge, 2);
            grid.Children.Add(streakBadge);
        }

        var xpBadge = CreateXpPill(displayPoints, isDone);
        xpBadge.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(xpBadge, 3);
        grid.Children.Add(xpBadge);

        if (isDueOnSelected)
        {
            // Yaptım / Yapmadım toggle buttons (locked on future dates!)
            bool canMarkHabit = RpgEngine.CanCompleteOnDate(_selectedDate, _today);
            var statusPanel = CreateDoneNotDoneButtons(
                currentStatus: status,
                isEnabled: canMarkHabit,
                disabledTooltip: "Gelecek tarihteki alışkanlıklar günü gelmeden işaretlenemez",
                onSetStatus: newStatus =>
                {
                    if (!RpgEngine.CanCompleteOnDate(_selectedDate, _today)) return;
                    string key = RpgEngine.ToDateKey(_selectedDate);
                    if (_data.HabitCompletionsByDate.TryGetValue(key, out var cMap))
                    {
                        cMap.Remove(habit.Id);
                        if (cMap.Count == 0) _data.HabitCompletionsByDate.Remove(key);
                    }
                    if (_data.HabitMissedByDate.TryGetValue(key, out var mSet))
                    {
                        mSet.Remove(habit.Id);
                        if (mSet.Count == 0) _data.HabitMissedByDate.Remove(key);
                    }

                    if (newStatus == CheckStatus.Done)
                    {
                        if (!_data.HabitCompletionsByDate.TryGetValue(key, out var map))
                        {
                            map = [];
                            _data.HabitCompletionsByDate[key] = map;
                        }
                        map[habit.Id] = RpgEngine.ClampPoints(habit.Points);
                    }
                    else if (newStatus == CheckStatus.NotDone)
                    {
                        if (!_data.HabitMissedByDate.TryGetValue(key, out var set))
                        {
                            set = [];
                            _data.HabitMissedByDate[key] = set;
                        }
                        set.Add(habit.Id);
                    }

                    _storage.Save(_data);
                    RefreshAll(checkLevelUp: newStatus == CheckStatus.Done);
                });
            Grid.SetColumn(statusPanel, 4);
            grid.Children.Add(statusPanel);
        }
        else
        {
            var restBadge = new Border
            {
                Background = ResBrush("PanelBgBrush"),
                BorderBrush = ResBrush("BorderBrushMain"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Bu alışkanlık seçili günde aktif değil ({habit.GetRecurrenceLabel()}). Dinlenme günleri seriyi bozmaz.",
                Child = new TextBlock
                {
                    Text = "Dinlenme günü",
                    FontSize = 10.5,
                    Foreground = ResBrush("TextMutedBrush")
                }
            };
            Grid.SetColumn(restBadge, 4);
            grid.Children.Add(restBadge);
        }

        var actions = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };

        var editBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✎",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11.5,
            ToolTip = "Alışkanlığı düzenle"
        };
        editBtn.Click += (_, _) => OpenEditHabitModal(habit);
        actions.Children.Add(editBtn);

        var deleteBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✕",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11,
            ToolTip = "Alışkanlığı kaldır (geçmiş XP korunur)"
        };
        deleteBtn.Click += (_, _) =>
        {
            habit.IsArchived = true;
            _storage.Save(_data);
            RefreshAll();
        };
        actions.Children.Add(deleteBtn);

        Grid.SetColumn(actions, 5);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private StackPanel CreateDoneNotDoneButtons(
        CheckStatus currentStatus,
        Action<CheckStatus> onSetStatus,
        bool isEnabled = true,
        string? disabledTooltip = null)
    {
        bool isDone = currentStatus == CheckStatus.Done;
        bool isNotDone = currentStatus == CheckStatus.NotDone;

        var panel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = isEnabled ? 1.0 : 0.42
        };

        var doneBtn = new Border
        {
            Background = isDone ? ResBrush("SuccessBrush") : ResBrush("SubtleSurfaceBrush"),
            BorderBrush = isDone ? ResBrush("SuccessBrush") : ResBrush("BorderBrushMain"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3.5, 8, 3.5),
            Margin = new Thickness(0, 0, 4, 0),
            IsEnabled = isEnabled,
            Cursor = isEnabled ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
            ToolTip = isEnabled
                ? "Yaptım olarak işaretle (tekrar tıklarsan geri alır)"
                : (disabledTooltip ?? "Gelecek tarihteki görevler günü gelmeden tamamlanamaz"),
            Child = new TextBlock
            {
                Text = "✓ Yaptım",
                FontSize = 11,
                FontWeight = isDone ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = isDone ? Brushes.White : ResBrush("TextSecondaryBrush")
            }
        };
        if (!isEnabled) ToolTipService.SetShowOnDisabled(doneBtn, true);
        doneBtn.MouseLeftButtonDown += (_, _) =>
        {
            if (isEnabled) onSetStatus(isDone ? CheckStatus.Pending : CheckStatus.Done);
        };

        var notDoneBtn = new Border
        {
            Background = isNotDone ? ResBrush("DangerBrush") : ResBrush("SubtleSurfaceBrush"),
            BorderBrush = isNotDone ? ResBrush("DangerBrush") : ResBrush("BorderBrushMain"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3.5, 8, 3.5),
            IsEnabled = isEnabled,
            Cursor = isEnabled ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
            ToolTip = isEnabled
                ? "Yapmadım olarak işaretle (tekrar tıklarsan geri alır)"
                : (disabledTooltip ?? "Gelecek tarihteki görevler günü gelmeden işaretlenemez"),
            Child = new TextBlock
            {
                Text = "✕ Yapmadım",
                FontSize = 11,
                FontWeight = isNotDone ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = isNotDone ? Brushes.White : ResBrush("TextSecondaryBrush")
            }
        };
        if (!isEnabled) ToolTipService.SetShowOnDisabled(notDoneBtn, true);
        notDoneBtn.MouseLeftButtonDown += (_, _) =>
        {
            if (isEnabled) onSetStatus(isNotDone ? CheckStatus.Pending : CheckStatus.NotDone);
        };

        panel.Children.Add(doneBtn);
        panel.Children.Add(notDoneBtn);
        return panel;
    }

    // ==================== ROADMAP / EE CHECKLIST TAB RENDERING ====================

    private void RenderRoadmapTab(RoadmapTab tab)
    {
        RoadmapTitleText.Text = $"{tab.Icon} {tab.Name}";

        int doneCount = tab.Items.Count(i => i.Status == CheckStatus.Done);
        int notDoneCount = tab.Items.Count(i => i.Status == CheckStatus.NotDone);
        int totalCount = tab.Items.Count;
        int pct = totalCount > 0 ? (int)Math.Round(doneCount * 100.0 / totalCount) : 0;
        int earnedXp = tab.Items.Where(i => i.Status == CheckStatus.Done).Sum(i => RpgEngine.ClampPoints(i.Points));

        RoadmapStatsText.Text = $"{doneCount}/{totalCount} yapıldı · {notDoneCount} yapılmadı · %{pct} · +{earnedXp} XP";
        DeleteRoadmapTabButton.Visibility = _data.RoadmapTabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        RoadmapItemsPanel.Children.Clear();

        IEnumerable<RoadmapItem> filtered = tab.Items;
        if (FilterPending.IsChecked == true) filtered = filtered.Where(i => i.Status == CheckStatus.Pending);
        else if (FilterDone.IsChecked == true) filtered = filtered.Where(i => i.Status == CheckStatus.Done);
        else if (FilterNotDone.IsChecked == true) filtered = filtered.Where(i => i.Status == CheckStatus.NotDone);

        var items = filtered.ToList();
        RoadmapEmptyBox.Visibility = tab.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in items)
            RoadmapItemsPanel.Children.Add(CreateRoadmapItemRow(tab, item));
    }

    private UIElement CreateRoadmapItemRow(RoadmapTab tab, RoadmapItem item)
    {
        bool isDone = item.Status == CheckStatus.Done;
        bool isMissed = item.Status == CheckStatus.NotDone;
        string colorHex = string.IsNullOrWhiteSpace(item.ColorHex) ? "#8B5CF6" : item.ColorHex;
        Color accentColor = ParseHexColor(colorHex);

        var card = new Border
        {
            Background = (isDone || isMissed) ? ResBrush("SubtleSurfaceBrush") : ResBrush("PanelBgBrush"),
            BorderBrush = isDone
                ? ResBrush("SuccessSoftBorderBrush")
                : isMissed
                    ? ResBrush("DangerSoftBorderBrush")
                    : ResBrush("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 6),
            ClipToBounds = true
        };

        var outerGrid = new Grid();
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4.5) });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var colorBar = new Border
        {
            Background = new SolidColorBrush(accentColor),
            Opacity = isDone ? 0.5 : 1.0
        };
        Grid.SetColumn(colorBar, 0);
        outerGrid.Children.Add(colorBar);

        var grid = new Grid { Margin = new Thickness(11, 8, 8, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Category
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Title
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // XP
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Yaptım / Yapmadım
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Edit/Delete

        if (!string.IsNullOrWhiteSpace(item.Category))
        {
            var badge = CreateCategoryBadge(item.Category, colorHex);
            Grid.SetColumn(badge, 0);
            grid.Children.Add(badge);
        }

        var titleText = new TextBlock
        {
            Text = item.Title,
            FontSize = 13,
            FontWeight = (isDone || isMissed) ? FontWeights.Normal : FontWeights.Medium,
            Foreground = (isDone || isMissed) ? ResBrush("TextMutedBrush") : ResBrush("TextPrimaryBrush"),
            TextDecorations = isDone ? TextDecorations.Strikethrough : null,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(titleText, 1);
        grid.Children.Add(titleText);

        var xpBadge = CreateXpPill(item.Points, isDone);
        xpBadge.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(xpBadge, 2);
        grid.Children.Add(xpBadge);

        var statusButtons = CreateDoneNotDoneButtons(item.Status, newStatus =>
        {
            item.Status = newStatus;
            item.CompletedAt = newStatus == CheckStatus.Done ? DateTime.Now : null;
            _storage.Save(_data);
            RefreshAll(checkLevelUp: newStatus == CheckStatus.Done);
        });
        Grid.SetColumn(statusButtons, 3);
        grid.Children.Add(statusButtons);

        var actions = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };

        var editBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✎",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11.5,
            ToolTip = "Düzenle"
        };
        editBtn.Click += (_, _) => OpenEditRoadmapItemModal(item);
        actions.Children.Add(editBtn);

        var deleteBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✕",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11,
            ToolTip = "Sil"
        };
        deleteBtn.Click += (_, _) =>
        {
            tab.Items.Remove(item);
            _storage.Save(_data);
            RefreshAll();
        };
        actions.Children.Add(deleteBtn);

        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);

        Grid.SetColumn(grid, 1);
        outerGrid.Children.Add(grid);
        card.Child = outerGrid;
        return card;
    }

    private static Border CreateBonusXpPill(int points, bool isCompleted)
    {
        var cyan = Color.FromRgb(6, 182, 212);
        return new Border
        {
            Background = new SolidColorBrush(isCompleted ? Color.FromArgb(85, cyan.R, cyan.G, cyan.B) : Color.FromArgb(40, cyan.R, cyan.G, cyan.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(165, cyan.R, cyan.G, cyan.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"+{RpgEngine.ClampPoints(points)} Bonus XP",
                FontSize = 10.6,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(34, 211, 238))
            }
        };
    }

    private Border CreateXpPill(int points, bool isCompleted)
    {
        return new Border
        {
            Background = isCompleted ? ResBrush("SuccessSoftBgBrush") : ResBrush("AccentSoftBgBrush"),
            BorderBrush = isCompleted ? ResBrush("SuccessSoftBorderBrush") : ResBrush("AccentSoftBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"+{RpgEngine.ClampPoints(points)} XP",
                FontSize = 10.8,
                FontWeight = FontWeights.SemiBold,
                Foreground = isCompleted ? ResBrush("SuccessTextBrush") : ResBrush("AccentTextBrush")
            }
        };
    }

    private Brush GetPriorityBrush(TaskPriority priority) => priority switch
    {
        TaskPriority.High => ResBrush("PriorityHighBrush"),
        TaskPriority.Medium => ResBrush("PriorityMediumBrush"),
        TaskPriority.Low => ResBrush("PriorityLowBrush"),
        _ => ResBrush("PriorityMediumBrush")
    };

    // ==================== ADDING EVENTS, HABITS, ROADMAP ITEMS & KEEP IMPORT ====================

    private void QuickFocusAddTask_Click(object sender, RoutedEventArgs e)
    {
        NewTaskTitleBox.Focus();
    }

    private TaskPriority GetSelectedTaskPriority()
    {
        if (TaskPrioHigh.IsChecked == true) return TaskPriority.High;
        if (TaskPrioLow.IsChecked == true) return TaskPriority.Low;
        return TaskPriority.Medium;
    }

    private TaskPriority GetSelectedHabitPriority()
    {
        if (HabitPrioHigh.IsChecked == true) return TaskPriority.High;
        if (HabitPrioLow.IsChecked == true) return TaskPriority.Low;
        return TaskPriority.Medium;
    }

    private void TaskPriority_Changed(object sender, RoutedEventArgs e)
    {
        if (NewTaskPointsBox == null) return;
        var prio = GetSelectedTaskPriority();
        NewTaskPointsBox.Text = RpgEngine.GetDefaultPoints(prio).ToString();
    }

    private void HabitPriority_Changed(object sender, RoutedEventArgs e)
    {
        if (NewHabitPointsBox == null) return;
        NewHabitPointsBox.Text = RpgEngine.GetDefaultPoints(GetSelectedHabitPriority()).ToString();
    }

    private void NewTaskTitleBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddNewTask();
            e.Handled = true;
        }
    }

    private void AddTaskButton_Click(object sender, RoutedEventArgs e) => AddNewTask();

    private EntryKind GetSelectedNewEntryKind()
    {
        if (NewKindReminder?.IsChecked == true) return EntryKind.Reminder;
        if (NewKindBonus?.IsChecked == true) return EntryKind.BonusEvent;
        return EntryKind.Task;
    }

    private void NewEntryKind_Changed(object sender, RoutedEventArgs e)
    {
        if (NewTaskPriorityGroup == null || NewTaskXpGroup == null) return;
        var kind = GetSelectedNewEntryKind();

        if (kind == EntryKind.Reminder)
        {
            NewTaskPriorityGroup.Visibility = Visibility.Collapsed;
            NewTaskXpGroup.Visibility = Visibility.Collapsed;
            NewTaskColorGroup.Visibility = Visibility.Visible;
        }
        else if (kind == EntryKind.BonusEvent)
        {
            NewTaskPriorityGroup.Visibility = Visibility.Collapsed;
            NewTaskXpGroup.Visibility = Visibility.Collapsed;
            NewTaskColorGroup.Visibility = Visibility.Collapsed;
            _selectedNewTaskColor = RpgEngine.BonusEventColorHex;
            if (string.IsNullOrWhiteSpace(NewTaskCategoryBox.Text))
                NewTaskCategoryBox.Text = RpgEngine.BonusEventCategory;
        }
        else
        {
            NewTaskPriorityGroup.Visibility = Visibility.Visible;
            NewTaskXpGroup.Visibility = Visibility.Visible;
            NewTaskColorGroup.Visibility = Visibility.Visible;
        }
    }

    private void ToggleNewTaskDesc_Click(object sender, RoutedEventArgs e)
    {
        bool show = NewTaskDescContainer.Visibility != Visibility.Visible;
        NewTaskDescContainer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleNewTaskDescBtn.Content = show ? "Notu Gizle" : "+ Not";
        if (show) NewTaskDescriptionBox.Focus();
    }

    private void AddNewTask()
    {
        NewTaskValidationText.Visibility = Visibility.Collapsed;
        string title = NewTaskTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            NewTaskTitleBox.Focus();
            return;
        }

        if (!RpgEngine.TryValidateTimeInput(NewTaskStartTimeBox.Text, out string? startTime))
        {
            NewTaskValidationText.Text = "Başlangıç saati HH:mm formatında olmalı (ör. 14:30).";
            NewTaskValidationText.Visibility = Visibility.Visible;
            NewTaskStartTimeBox.Focus();
            return;
        }

        if (!RpgEngine.TryValidateTimeInput(NewTaskEndTimeBox.Text, out string? endTime))
        {
            NewTaskValidationText.Text = "Bitiş saati HH:mm formatında olmalı (ör. 16:00).";
            NewTaskValidationText.Visibility = Visibility.Visible;
            NewTaskEndTimeBox.Focus();
            return;
        }

        var kind = GetSelectedNewEntryKind();
        var priority = GetSelectedTaskPriority();
        int points = int.TryParse(NewTaskPointsBox.Text.Trim(), out int parsed)
            ? RpgEngine.ClampPoints(parsed)
            : RpgEngine.GetDefaultPoints(priority);

        string? location = string.IsNullOrWhiteSpace(NewTaskLocationBox.Text) ? null : NewTaskLocationBox.Text.Trim();
        string? description = string.IsNullOrWhiteSpace(NewTaskDescriptionBox.Text) ? null : NewTaskDescriptionBox.Text.Trim();

        var newTask = new ScheduledTask
        {
            DateKey = RpgEngine.ToDateKey(_selectedDate),
            Title = title,
            Category = NewTaskCategoryBox.Text.Trim(),
            ColorHex = _selectedNewTaskColor,
            Priority = priority,
            Points = points,
            Kind = kind,
            IsOptionalBonus = kind == EntryKind.BonusEvent,
            IsCompleted = false,
            StartTime = startTime,
            EndTime = endTime,
            Location = location,
            Description = description,
            Source = "Manual"
        };
        RpgEngine.ApplyEntryKindRule(newTask);
        _data.Tasks.Add(newTask);

        NewTaskTitleBox.Text = string.Empty;
        NewTaskStartTimeBox.Text = string.Empty;
        NewTaskEndTimeBox.Text = string.Empty;
        NewTaskLocationBox.Text = string.Empty;
        NewTaskDescriptionBox.Text = string.Empty;
        NewTaskDescContainer.Visibility = Visibility.Collapsed;
        ToggleNewTaskDescBtn.Content = "+ Not";

        _storage.Save(_data);
        RefreshAll();
        NewTaskTitleBox.Focus();
    }

    private void ToggleAddHabitButton_Click(object sender, RoutedEventArgs e)
    {
        bool show = AddHabitPanel.Visibility != Visibility.Visible;
        AddHabitPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleAddHabitButton.Content = show ? "Vazgeç" : "+ Alışkanlık Ekle";
        NewHabitValidationText.Visibility = Visibility.Collapsed;
        if (show)
        {
            NewHabitStartDateBox.Text = RpgEngine.ToDateKey(_selectedDate);
            NewHabitTitleBox.Focus();
        }
    }

    private void NewHabitRecurrence_Changed(object sender, RoutedEventArgs e)
    {
        if (NewHabitIntervalOptions == null || NewHabitDaysOptions == null) return;
        NewHabitIntervalOptions.Visibility = NewHabitRecInterval.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NewHabitDaysOptions.Visibility = NewHabitRecDays.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<DayOfWeek> CollectNewHabitDays()
    {
        var days = new List<DayOfWeek>();
        if (NewHabitDayMon.IsChecked == true) days.Add(DayOfWeek.Monday);
        if (NewHabitDayTue.IsChecked == true) days.Add(DayOfWeek.Tuesday);
        if (NewHabitDayWed.IsChecked == true) days.Add(DayOfWeek.Wednesday);
        if (NewHabitDayThu.IsChecked == true) days.Add(DayOfWeek.Thursday);
        if (NewHabitDayFri.IsChecked == true) days.Add(DayOfWeek.Friday);
        if (NewHabitDaySat.IsChecked == true) days.Add(DayOfWeek.Saturday);
        if (NewHabitDaySun.IsChecked == true) days.Add(DayOfWeek.Sunday);
        return days;
    }

    private void NewHabitTitleBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddNewHabit();
            e.Handled = true;
        }
    }

    private void AddHabitButton_Click(object sender, RoutedEventArgs e) => AddNewHabit();

    private void AddNewHabit()
    {
        NewHabitValidationText.Visibility = Visibility.Collapsed;
        string title = NewHabitTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            NewHabitTitleBox.Focus();
            return;
        }

        HabitRecurrenceType recType = NewHabitRecInterval.IsChecked == true
            ? HabitRecurrenceType.EveryNDays
            : NewHabitRecDays.IsChecked == true
                ? HabitRecurrenceType.SpecificDays
                : HabitRecurrenceType.Daily;

        int intervalDays = 1;
        string startDateKey = RpgEngine.ToDateKey(_selectedDate < _today ? _selectedDate : _today);
        List<DayOfWeek> daysOfWeek = [];

        if (recType == HabitRecurrenceType.EveryNDays)
        {
            if (!int.TryParse(NewHabitIntervalBox.Text.Trim(), out intervalDays) || intervalDays < 1 || intervalDays > 365)
            {
                NewHabitValidationText.Text = "Tekrar aralığı 1 ile 365 arasında bir gün sayısı olmalı.";
                NewHabitValidationText.Visibility = Visibility.Visible;
                NewHabitIntervalBox.Focus();
                return;
            }

            string rawStart = NewHabitStartDateBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(rawStart))
            {
                if (!DateOnly.TryParseExact(rawStart, RpgEngine.DateFormat, out var parsedStart))
                {
                    NewHabitValidationText.Text = "Başlangıç tarihi YYYY-AA-GG formatında olmalı (ör. 2026-12-06).";
                    NewHabitValidationText.Visibility = Visibility.Visible;
                    NewHabitStartDateBox.Focus();
                    return;
                }
                startDateKey = RpgEngine.ToDateKey(parsedStart);
            }
            else
            {
                startDateKey = RpgEngine.ToDateKey(_selectedDate);
            }
        }
        else if (recType == HabitRecurrenceType.SpecificDays)
        {
            daysOfWeek = CollectNewHabitDays();
            if (daysOfWeek.Count == 0)
            {
                NewHabitValidationText.Text = "Belirli günler için en az bir gün seçmelisin.";
                NewHabitValidationText.Visibility = Visibility.Visible;
                return;
            }
        }

        var priority = GetSelectedHabitPriority();
        int points = int.TryParse(NewHabitPointsBox.Text.Trim(), out int parsed)
            ? RpgEngine.ClampPoints(parsed)
            : RpgEngine.GetDefaultPoints(priority);

        _data.Habits.Add(new DailyHabit
        {
            Title = title,
            Priority = priority,
            Points = points,
            CreatedDateKey = startDateKey,
            StartDateKey = startDateKey,
            RecurrenceType = recType,
            IntervalDays = intervalDays,
            DaysOfWeek = daysOfWeek
        });

        NewHabitTitleBox.Text = string.Empty;
        NewHabitPointsBox.Text = RpgEngine.GetDefaultPoints(priority).ToString();
        NewHabitRecDaily.IsChecked = true;
        AddHabitPanel.Visibility = Visibility.Collapsed;
        ToggleAddHabitButton.Content = "+ Alışkanlık Ekle";

        _storage.Save(_data);
        RefreshAll();
    }

    private void NewRoadmapTitleBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddNewRoadmapItem();
            e.Handled = true;
        }
    }

    private void AddRoadmapItem_Click(object sender, RoutedEventArgs e) => AddNewRoadmapItem();

    private void AddNewRoadmapItem()
    {
        var tab = GetActiveRoadmapTab();
        if (tab == null) return;

        string title = NewRoadmapTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            NewRoadmapTitleBox.Focus();
            return;
        }

        int points = int.TryParse(NewRoadmapPointsBox.Text.Trim(), out int parsed)
            ? RpgEngine.ClampPoints(parsed)
            : 100;

        tab.Items.Add(new RoadmapItem
        {
            Title = title,
            Category = NewRoadmapCategoryBox.Text.Trim(),
            ColorHex = _selectedNewRoadmapColor,
            Points = points,
            Status = CheckStatus.Pending
        });

        NewRoadmapTitleBox.Text = string.Empty;
        _storage.Save(_data);
        RefreshAll();
        NewRoadmapTitleBox.Focus();
    }

    private void RoadmapFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        var tab = GetActiveRoadmapTab();
        if (tab != null) RenderRoadmapTab(tab);
    }

    private void OpenKeepImport_Click(object sender, RoutedEventArgs e)
    {
        KeepImportTextBox.Text = string.Empty;
        KeepImportOverlay.Visibility = Visibility.Visible;
        KeepImportTextBox.Focus();
    }

    private void CancelKeepImport_Click(object sender, RoutedEventArgs e)
    {
        KeepImportOverlay.Visibility = Visibility.Collapsed;
    }

    private void ConfirmKeepImport_Click(object sender, RoutedEventArgs e)
    {
        var tab = GetActiveRoadmapTab();
        if (tab == null) return;

        int pts = int.TryParse(KeepImportPointsBox.Text.Trim(), out int parsed)
            ? RpgEngine.ClampPoints(parsed)
            : 100;

        var parsedItems = RpgEngine.ParseKeepLines(
            KeepImportTextBox.Text,
            KeepImportCategoryBox.Text.Trim(),
            _selectedNewRoadmapColor,
            pts);

        if (parsedItems.Count > 0)
        {
            tab.Items.AddRange(parsedItems);
            _storage.Save(_data);
        }

        KeepImportOverlay.Visibility = Visibility.Collapsed;
        RefreshAll(checkLevelUp: parsedItems.Any(i => i.Status == CheckStatus.Done));
    }

    private void NewTabNameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ConfirmNewTab_Click(sender, e);
            e.Handled = true;
        }
    }

    private void CancelNewTab_Click(object sender, RoutedEventArgs e)
    {
        NewTabOverlay.Visibility = Visibility.Collapsed;
    }

    private void ConfirmNewTab_Click(object sender, RoutedEventArgs e)
    {
        string name = NewTabNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var newTab = new RoadmapTab
        {
            Name = name,
            Icon = "📌"
        };
        _data.RoadmapTabs.Add(newTab);
        _activeTopTabId = newTab.Id;
        NewTabOverlay.Visibility = Visibility.Collapsed;

        _storage.Save(_data);
        RefreshAll();
    }

    private void DeleteCurrentRoadmapTab_Click(object sender, RoutedEventArgs e)
    {
        var tab = GetActiveRoadmapTab();
        if (tab == null || _data.RoadmapTabs.Count <= 1) return;

        _data.RoadmapTabs.Remove(tab);
        _activeTopTabId = TabCalendarId;
        _storage.Save(_data);
        RefreshAll();
    }

    // ==================== EDIT MODAL ====================

    private void OpenEditTaskModal(ScheduledTask task)
    {
        _editingTask = task;
        _editingHabit = null;
        _editingRoadmapItem = null;
        EditModalTitleText.Text = "Kaydı Düzenle";
        EditKindSection.Visibility = Visibility.Visible;
        EditCategorySection.Visibility = Visibility.Visible;
        EditScheduleSection.Visibility = Visibility.Visible;
        EditHabitRecurrenceSection.Visibility = Visibility.Collapsed;
        EditValidationText.Visibility = Visibility.Collapsed;

        EditStartTimeBox.Text = task.StartTime ?? string.Empty;
        EditEndTimeBox.Text = task.EndTime ?? string.Empty;
        EditLocationBox.Text = task.Location ?? string.Empty;
        EditDescriptionBox.Text = task.Description ?? task.Summary ?? string.Empty;

        _isSuppressingEditPriorityDefault = true;
        EntryKind effectiveKind = task.Kind == EntryKind.Reminder
            ? EntryKind.Reminder
            : RpgEngine.IsBonusTask(task) ? EntryKind.BonusEvent : EntryKind.Task;
        EditKindTask.IsChecked = effectiveKind == EntryKind.Task;
        EditKindReminder.IsChecked = effectiveKind == EntryKind.Reminder;
        EditKindBonus.IsChecked = effectiveKind == EntryKind.BonusEvent;
        _isSuppressingEditPriorityDefault = false;

        _selectedEditColor = RpgEngine.ResolveTaskColorHex(task);
        RenderColorSwatches(EditColorSwatches, _selectedEditColor, hex => _selectedEditColor = hex);
        int displayPts = task.Points > 0 ? task.Points : RpgEngine.GetDefaultPoints(task.Priority);
        PopulateEditModal(task.Title, task.Category, task.Priority, displayPts);
        UpdateEditModalKindVisibility();
    }

    private void OpenEditHabitModal(DailyHabit habit)
    {
        _editingHabit = habit;
        _editingTask = null;
        _editingRoadmapItem = null;
        EditModalTitleText.Text = "Alışkanlığı Düzenle";
        EditKindSection.Visibility = Visibility.Collapsed;
        EditCategorySection.Visibility = Visibility.Collapsed;
        EditScheduleSection.Visibility = Visibility.Collapsed;
        EditHabitRecurrenceSection.Visibility = Visibility.Visible;
        EditValidationText.Visibility = Visibility.Collapsed;
        EditPrioritySection.Visibility = Visibility.Visible;
        EditColorSection.Visibility = Visibility.Collapsed;
        EditXpSection.Visibility = Visibility.Visible;

        EditHabitRecDaily.IsChecked = habit.RecurrenceType == HabitRecurrenceType.Daily;
        EditHabitRecInterval.IsChecked = habit.RecurrenceType == HabitRecurrenceType.EveryNDays;
        EditHabitRecDays.IsChecked = habit.RecurrenceType == HabitRecurrenceType.SpecificDays;
        EditHabitIntervalBox.Text = Math.Max(1, habit.IntervalDays).ToString();
        EditHabitStartDateBox.Text = RpgEngine.ToDateKey(habit.GetEffectiveStartDate());

        var days = habit.DaysOfWeek ?? [];
        EditHabitDayMon.IsChecked = days.Contains(DayOfWeek.Monday);
        EditHabitDayTue.IsChecked = days.Contains(DayOfWeek.Tuesday);
        EditHabitDayWed.IsChecked = days.Contains(DayOfWeek.Wednesday);
        EditHabitDayThu.IsChecked = days.Contains(DayOfWeek.Thursday);
        EditHabitDayFri.IsChecked = days.Contains(DayOfWeek.Friday);
        EditHabitDaySat.IsChecked = days.Contains(DayOfWeek.Saturday);
        EditHabitDaySun.IsChecked = days.Contains(DayOfWeek.Sunday);
        UpdateEditHabitRecurrenceVisibility();

        PopulateEditModal(habit.Title, "", habit.Priority, habit.Points);
    }

    private void EditHabitRecurrence_Changed(object sender, RoutedEventArgs e)
    {
        UpdateEditHabitRecurrenceVisibility();
    }

    private void UpdateEditHabitRecurrenceVisibility()
    {
        if (EditHabitIntervalOptions == null || EditHabitDaysOptions == null) return;
        EditHabitIntervalOptions.Visibility = EditHabitRecInterval.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        EditHabitDaysOptions.Visibility = EditHabitRecDays.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<DayOfWeek> CollectEditHabitDays()
    {
        var days = new List<DayOfWeek>();
        if (EditHabitDayMon.IsChecked == true) days.Add(DayOfWeek.Monday);
        if (EditHabitDayTue.IsChecked == true) days.Add(DayOfWeek.Tuesday);
        if (EditHabitDayWed.IsChecked == true) days.Add(DayOfWeek.Wednesday);
        if (EditHabitDayThu.IsChecked == true) days.Add(DayOfWeek.Thursday);
        if (EditHabitDayFri.IsChecked == true) days.Add(DayOfWeek.Friday);
        if (EditHabitDaySat.IsChecked == true) days.Add(DayOfWeek.Saturday);
        if (EditHabitDaySun.IsChecked == true) days.Add(DayOfWeek.Sunday);
        return days;
    }

    private void OpenEditRoadmapItemModal(RoadmapItem item)
    {
        _editingRoadmapItem = item;
        _editingTask = null;
        _editingHabit = null;
        EditModalTitleText.Text = "Gelişim Adımını Düzenle";
        EditKindSection.Visibility = Visibility.Collapsed;
        EditCategorySection.Visibility = Visibility.Visible;
        EditScheduleSection.Visibility = Visibility.Collapsed;
        EditHabitRecurrenceSection.Visibility = Visibility.Collapsed;
        EditValidationText.Visibility = Visibility.Collapsed;
        EditPrioritySection.Visibility = Visibility.Collapsed;
        EditColorSection.Visibility = Visibility.Visible;
        EditXpSection.Visibility = Visibility.Visible;

        _selectedEditColor = string.IsNullOrWhiteSpace(item.ColorHex) ? "#8B5CF6" : item.ColorHex;
        RenderColorSwatches(EditColorSwatches, _selectedEditColor, hex => _selectedEditColor = hex);
        PopulateEditModal(item.Title, item.Category, TaskPriority.Medium, item.Points);
    }

    private void EditEntryKind_Changed(object sender, RoutedEventArgs e)
    {
        UpdateEditModalKindVisibility();
    }

    private void UpdateEditModalKindVisibility()
    {
        if (_editingTask == null || EditPrioritySection == null || EditXpSection == null) return;

        if (EditKindReminder.IsChecked == true)
        {
            EditPrioritySection.Visibility = Visibility.Collapsed;
            EditXpSection.Visibility = Visibility.Collapsed;
            EditColorSection.Visibility = Visibility.Visible;
        }
        else if (EditKindBonus.IsChecked == true)
        {
            EditPrioritySection.Visibility = Visibility.Collapsed;
            EditXpSection.Visibility = Visibility.Collapsed;
            EditColorSection.Visibility = Visibility.Collapsed;
            _selectedEditColor = RpgEngine.BonusEventColorHex;
        }
        else
        {
            EditPrioritySection.Visibility = Visibility.Visible;
            EditXpSection.Visibility = Visibility.Visible;
            EditColorSection.Visibility = Visibility.Visible;
        }
    }

    private void PopulateEditModal(string title, string category, TaskPriority priority, int points)
    {
        _isSuppressingEditPriorityDefault = true;
        EditTitleBox.Text = title;
        EditCategoryBox.Text = category;
        EditPrioHigh.IsChecked = priority == TaskPriority.High;
        EditPrioMed.IsChecked = priority == TaskPriority.Medium;
        EditPrioLow.IsChecked = priority == TaskPriority.Low;
        EditPointsBox.Text = RpgEngine.ClampPoints(points).ToString();
        _isSuppressingEditPriorityDefault = false;

        EditOverlay.Visibility = Visibility.Visible;
        EditTitleBox.Focus();
        EditTitleBox.SelectAll();
    }

    private void EditPriority_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSuppressingEditPriorityDefault || EditPointsBox == null) return;
        var prio = EditPrioHigh.IsChecked == true
            ? TaskPriority.High
            : EditPrioLow.IsChecked == true
                ? TaskPriority.Low
                : TaskPriority.Medium;
        EditPointsBox.Text = RpgEngine.GetDefaultPoints(prio).ToString();
    }

    private void SaveEdit_Click(object sender, RoutedEventArgs e)
    {
        string title = EditTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title)) return;

        var priority = EditPrioHigh.IsChecked == true
            ? TaskPriority.High
            : EditPrioLow.IsChecked == true
                ? TaskPriority.Low
                : TaskPriority.Medium;

        int points = int.TryParse(EditPointsBox.Text.Trim(), out int parsed)
            ? RpgEngine.ClampPoints(parsed)
            : RpgEngine.GetDefaultPoints(priority);

        if (_editingTask != null)
        {
            EditValidationText.Visibility = Visibility.Collapsed;
            if (!RpgEngine.TryValidateTimeInput(EditStartTimeBox.Text, out string? startTime))
            {
                EditValidationText.Text = "Başlangıç saati HH:mm formatında olmalı (ör. 14:30).";
                EditValidationText.Visibility = Visibility.Visible;
                EditStartTimeBox.Focus();
                return;
            }
            if (!RpgEngine.TryValidateTimeInput(EditEndTimeBox.Text, out string? endTime))
            {
                EditValidationText.Text = "Bitiş saati HH:mm formatında olmalı (ör. 16:00).";
                EditValidationText.Visibility = Visibility.Visible;
                EditEndTimeBox.Focus();
                return;
            }

            EntryKind selectedKind = EditKindReminder.IsChecked == true
                ? EntryKind.Reminder
                : EditKindBonus.IsChecked == true
                    ? EntryKind.BonusEvent
                    : EntryKind.Task;

            _editingTask.Title = title;
            _editingTask.Category = EditCategoryBox.Text.Trim();
            _editingTask.ColorHex = _selectedEditColor;
            _editingTask.Priority = priority;
            _editingTask.Points = points;
            _editingTask.Kind = selectedKind;
            _editingTask.IsOptionalBonus = selectedKind == EntryKind.BonusEvent;
            _editingTask.StartTime = startTime;
            _editingTask.EndTime = endTime;
            _editingTask.Location = string.IsNullOrWhiteSpace(EditLocationBox.Text) ? null : EditLocationBox.Text.Trim();
            _editingTask.Description = string.IsNullOrWhiteSpace(EditDescriptionBox.Text) ? null : EditDescriptionBox.Text.Trim();
            RpgEngine.ApplyEntryKindRule(_editingTask);
        }
        else if (_editingHabit != null)
        {
            EditValidationText.Visibility = Visibility.Collapsed;

            HabitRecurrenceType recType = EditHabitRecInterval.IsChecked == true
                ? HabitRecurrenceType.EveryNDays
                : EditHabitRecDays.IsChecked == true
                    ? HabitRecurrenceType.SpecificDays
                    : HabitRecurrenceType.Daily;

            int intervalDays = 1;
            string startDateKey = RpgEngine.ToDateKey(_editingHabit.GetEffectiveStartDate());
            List<DayOfWeek> daysOfWeek = [];

            if (recType == HabitRecurrenceType.EveryNDays)
            {
                if (!int.TryParse(EditHabitIntervalBox.Text.Trim(), out intervalDays) || intervalDays < 1 || intervalDays > 365)
                {
                    EditValidationText.Text = "Tekrar aralığı 1 ile 365 arasında bir sayı olmalı.";
                    EditValidationText.Visibility = Visibility.Visible;
                    EditHabitIntervalBox.Focus();
                    return;
                }

                string rawStart = EditHabitStartDateBox.Text.Trim();
                if (!DateOnly.TryParseExact(rawStart, RpgEngine.DateFormat, out var parsedStart))
                {
                    EditValidationText.Text = "Başlangıç tarihi YYYY-AA-GG formatında olmalı (ör. 2026-12-06).";
                    EditValidationText.Visibility = Visibility.Visible;
                    EditHabitStartDateBox.Focus();
                    return;
                }
                startDateKey = RpgEngine.ToDateKey(parsedStart);
            }
            else if (recType == HabitRecurrenceType.SpecificDays)
            {
                daysOfWeek = CollectEditHabitDays();
                if (daysOfWeek.Count == 0)
                {
                    EditValidationText.Text = "Belirli günler için en az bir gün seçmelisin.";
                    EditValidationText.Visibility = Visibility.Visible;
                    return;
                }
            }

            _editingHabit.Title = title;
            _editingHabit.Priority = priority;
            _editingHabit.Points = points;
            _editingHabit.RecurrenceType = recType;
            _editingHabit.IntervalDays = intervalDays;
            _editingHabit.StartDateKey = startDateKey;
            _editingHabit.DaysOfWeek = daysOfWeek;
        }
        else if (_editingRoadmapItem != null)
        {
            _editingRoadmapItem.Title = title;
            _editingRoadmapItem.Category = EditCategoryBox.Text.Trim();
            _editingRoadmapItem.ColorHex = _selectedEditColor;
            _editingRoadmapItem.Points = points;
        }

        _editingTask = null;
        _editingHabit = null;
        _editingRoadmapItem = null;
        EditOverlay.Visibility = Visibility.Collapsed;

        _storage.Save(_data);
        RefreshAll();
    }

    private void CancelEdit_Click(object sender, RoutedEventArgs e)
    {
        _editingTask = null;
        _editingHabit = null;
        _editingRoadmapItem = null;
        EditOverlay.Visibility = Visibility.Collapsed;
    }

    // ==================== NAVIGATION ====================

    private void PrevMonth_Click(object sender, RoutedEventArgs e)
    {
        _displayedMonth = _displayedMonth.AddMonths(-1);
        RenderCalendar();
    }

    private void NextMonth_Click(object sender, RoutedEventArgs e)
    {
        _displayedMonth = _displayedMonth.AddMonths(1);
        RenderCalendar();
    }

    private void JumpToday_Click(object sender, RoutedEventArgs e)
    {
        _today = DateOnly.FromDateTime(DateTime.Today);
        _selectedDate = _today;
        _displayedMonth = new DateOnly(_today.Year, _today.Month, 1);
        RefreshAll();
    }

    private void PrevDay_Click(object sender, RoutedEventArgs e)
    {
        _selectedDate = _selectedDate.AddDays(-1);
        _displayedMonth = new DateOnly(_selectedDate.Year, _selectedDate.Month, 1);
        RefreshAll();
    }

    private void NextDay_Click(object sender, RoutedEventArgs e)
    {
        _selectedDate = _selectedDate.AddDays(1);
        _displayedMonth = new DateOnly(_selectedDate.Year, _selectedDate.Month, 1);
        RefreshAll();
    }

    // ==================== WIDGET MODES & SETTINGS ====================

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            return;
        }

        if (_isFullscreen) return;

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                _windowHelper.SendToBottomIfPinned();
            }
            catch { }
        }
    }

    private void PinModeButton_Click(object sender, RoutedEventArgs e)
    {
        WidgetPinMode nextMode = _data.Settings.PinMode switch
        {
            WidgetPinMode.DesktopPinned => WidgetPinMode.AlwaysOnTop,
            WidgetPinMode.AlwaysOnTop => WidgetPinMode.Normal,
            _ => WidgetPinMode.DesktopPinned
        };
        SetPinMode(nextMode);
    }

    private void SetPinMode(WidgetPinMode mode)
    {
        _data.Settings.PinMode = mode;
        ApplyPinModeUi(mode);
        _windowHelper.ApplyPinMode(mode);
        _storage.Save(_data);
    }

    private void ApplyPinModeUi(WidgetPinMode mode)
    {
        bool compact = _data.Settings.IsCompactMode;
        PinModeButton.Content = mode switch
        {
            WidgetPinMode.DesktopPinned => compact ? "Sabit" : "Masaüstü",
            WidgetPinMode.AlwaysOnTop => "Üstte",
            WidgetPinMode.Normal => "Normal",
            _ => "Masaüstü"
        };
    }

    private void CompactToggleButton_Click(object sender, RoutedEventArgs e) => ToggleCompactMode();

    private void ToggleCompactMode()
    {
        if (_isFullscreen)
            ToggleFullscreen();

        ApplyCompactMode(!_data.Settings.IsCompactMode, saveBeforeSwitch: true);
        _storage.Save(_data);
    }

    private void ApplyCompactMode(bool isCompact, bool saveBeforeSwitch)
    {
        if (saveBeforeSwitch && !_isFullscreen)
        {
            if (_data.Settings.IsCompactMode)
            {
                _data.Settings.CompactWidth = Width;
                _data.Settings.CompactHeight = Height;
            }
            else
            {
                _data.Settings.ExpandedWidth = Width;
                _data.Settings.ExpandedHeight = Height;
            }
        }

        _data.Settings.IsCompactMode = isCompact;

        if (isCompact)
        {
            CalendarPanel.Visibility = Visibility.Collapsed;
            CalendarColumn.Width = new GridLength(0);
            ColumnSpacer.Width = new GridLength(0);
            StreakPill.Visibility = Visibility.Collapsed;

            MinWidth = 360;
            Width = Math.Clamp(_data.Settings.CompactWidth, 360, 580);
            Height = Math.Clamp(_data.Settings.CompactHeight, 450, 900);
            CompactToggleButton.Content = "Takvim";
            CompactToggleButton.ToolTip = "Takvimi aç (Geniş mod)";
        }
        else
        {
            CalendarPanel.Visibility = Visibility.Visible;
            CalendarColumn.Width = new GridLength(320);
            ColumnSpacer.Width = new GridLength(16);
            StreakPill.Visibility = Visibility.Visible;

            MinWidth = 800;
            Width = Math.Clamp(_data.Settings.ExpandedWidth, 820, 1480);
            Height = Math.Clamp(_data.Settings.ExpandedHeight, 540, 1020);
            CompactToggleButton.Content = "Kompakt";
            CompactToggleButton.ToolTip = "Kompakt widget moduna geç";
        }

        ApplyPinModeUi(_data.Settings.PinMode);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateProgressBars(animate: false)));
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool nextDark = !_data.Settings.UseDarkTheme;
        _data.Settings.UseDarkTheme = nextDark;
        ApplyTheme(nextDark);
        _storage.Save(_data);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsModal(openMailTab: false);
    }

    private void OpenMailSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsModal(openMailTab: true);
    }

    private void OpenSettingsModal(bool openMailTab)
    {
        _isUpdatingSettingsUi = true;

        // General tab state
        SettingThemeLight.IsChecked = !_data.Settings.UseDarkTheme;
        SettingThemeDark.IsChecked = _data.Settings.UseDarkTheme;
        SettingPinDesktop.IsChecked = _data.Settings.PinMode == WidgetPinMode.DesktopPinned;
        SettingPinTop.IsChecked = _data.Settings.PinMode == WidgetPinMode.AlwaysOnTop;
        SettingPinNormal.IsChecked = _data.Settings.PinMode == WidgetPinMode.Normal;
        OpacitySlider.Value = Math.Clamp(_data.Settings.BackgroundOpacity, 0.80, 1.0);
        OpacityPercentText.Text = $"%{(int)Math.Round(OpacitySlider.Value * 100)}";
        AutoStartCheckBox.IsChecked = StartupService.IsAutoStartEnabled();
        MinimizeOnCloseCheckBox.IsChecked = _data.Settings.MinimizeToTrayOnClose;

        // Mail & AI tab state
        var ms = _data.MailSettings;
        MailSourceImapRadio.IsChecked = ms.SourceType == MailSourceType.GmailImap;
        MailSourcePowerAutomateRadio.IsChecked = ms.SourceType == MailSourceType.PowerAutomateJson;
        UpdateMailSourceUiVisibility();

        GmailAddressBox.Text = ms.GmailAddress;
        ImapLabelBox.Text = string.IsNullOrWhiteSpace(ms.ImapLabel) ? "Okul" : ms.ImapLabel;
        PowerAutomatePathBox.Text = ms.PowerAutomateFeedPath;
        NotifyToEmailBox.Text = ms.NotifyToEmail;
        DailySummaryTimeBox.Text = string.IsNullOrWhiteSpace(ms.DailySummaryTime) ? "08:30" : ms.DailySummaryTime;
        AutoAddMailCheckBox.IsChecked = ms.AutoAddToCalendar;
        EnableDailySummaryCheckBox.IsChecked = ms.EnableDailySummaryEmail;

        var secretStatus = _secretStore.LoadWithStatus();
        GmailAppPasswordBox.Password = secretStatus.Secrets.GmailAppPassword;
        GeminiApiKeyBox.Password = secretStatus.Secrets.GeminiApiKey;

        if (secretStatus.CorruptedOrUnreadable)
        {
            MailSettingsFeedbackText.Text = secretStatus.ErrorMessage ?? "DPAPI şifre dosyası okunamadı; lütfen anahtarları yeniden gir.";
            MailSettingsFeedbackText.Foreground = ResBrush("DangerTextBrush");
        }
        else
        {
            MailSettingsFeedbackText.Text = "Şifre ve API anahtarı Windows DPAPI ile korunur, data.json'a yazılmaz.";
            MailSettingsFeedbackText.Foreground = ResBrush("TextMutedBrush");
        }

        SettingsTabGeneralBtn.IsChecked = !openMailTab;
        SettingsTabMailBtn.IsChecked = openMailTab;
        SettingsGeneralPanel.Visibility = openMailTab ? Visibility.Collapsed : Visibility.Visible;
        SettingsMailPanel.Visibility = openMailTab ? Visibility.Visible : Visibility.Collapsed;

        _isUpdatingSettingsUi = false;
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void SettingsSubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (SettingsGeneralPanel == null || SettingsMailPanel == null) return;
        bool isMail = SettingsTabMailBtn.IsChecked == true;
        SettingsGeneralPanel.Visibility = isMail ? Visibility.Collapsed : Visibility.Visible;
        SettingsMailPanel.Visibility = isMail ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MailSourceType_Changed(object sender, RoutedEventArgs e)
    {
        UpdateMailSourceUiVisibility();
    }

    private void UpdateMailSourceUiVisibility()
    {
        if (PowerAutomatePathSection == null || ImapLabelSection == null) return;
        bool isPowerAutomate = MailSourcePowerAutomateRadio.IsChecked == true;
        PowerAutomatePathSection.Visibility = isPowerAutomate ? Visibility.Visible : Visibility.Collapsed;
        ImapLabelSection.Visibility = isPowerAutomate ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BrowseFeedJson_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Power Automate inbox_feed.json Dosyasını Seç",
            Filter = "JSON Dosyaları (*.json)|*.json|Tüm Dosyalar (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            PowerAutomatePathBox.Text = dlg.FileName;
        }
    }

    private void SaveMailSettingsFromInputs()
    {
        var ms = _data.MailSettings;
        ms.SourceType = MailSourcePowerAutomateRadio.IsChecked == true
            ? MailSourceType.PowerAutomateJson
            : MailSourceType.GmailImap;
        ms.GmailAddress = GmailAddressBox.Text.Trim();
        ms.ImapLabel = string.IsNullOrWhiteSpace(ImapLabelBox.Text) ? "Okul" : ImapLabelBox.Text.Trim();
        ms.PowerAutomateFeedPath = PowerAutomatePathBox.Text.Trim();
        ms.NotifyToEmail = NotifyToEmailBox.Text.Trim();
        ms.DailySummaryTime = TimeSpan.TryParse(DailySummaryTimeBox.Text.Trim(), out _)
            ? DailySummaryTimeBox.Text.Trim()
            : "08:30";
        ms.AutoAddToCalendar = AutoAddMailCheckBox.IsChecked == true;
        ms.EnableDailySummaryEmail = EnableDailySummaryCheckBox.IsChecked == true;

        _secretStore.Save(new SecretBundle(
            GeminiApiKey: GeminiApiKeyBox.Password.Trim(),
            GmailAppPassword: GmailAppPasswordBox.Password.Trim()));

        _storage.Save(_data);
    }

    private void SaveMailSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveMailSettingsFromInputs();
            MailSettingsFeedbackText.Text = "Mail & AI ayarları kaydedildi (anahtarlar DPAPI ile şifrelendi).";
            MailSettingsFeedbackText.Foreground = ResBrush("SuccessTextBrush");
            if (_activeTopTabId == TabMailId) RenderMailInboxView();
        }
        catch (Exception ex)
        {
            MailSettingsFeedbackText.Text = "Kayıt hatası: " + ex.Message;
            MailSettingsFeedbackText.Foreground = ResBrush("DangerTextBrush");
        }
    }

    // ==================== MAIL INBOX RENDERING, AI SCAN & SMTP ====================

    private void RenderMailInboxView()
    {
        var ms = _data.MailSettings;
        string sourceDesc = ms.SourceType == MailSourceType.PowerAutomateJson
            ? "Power Automate (inbox_feed.json)"
            : $"Gmail IMAP ({(string.IsNullOrWhiteSpace(ms.ImapLabel) ? "Okul" : ms.ImapLabel)})";
        string lastSyncDesc = ms.LastSyncAt.HasValue
            ? ms.LastSyncAt.Value.ToString("d MMM HH:mm", TrCulture)
            : "Henüz taranmadı";
        MailSyncMetaText.Text = $"Son tarama: {lastSyncDesc} · Kaynak: {sourceDesc} · Otomatik ekleme: {(ms.AutoAddToCalendar ? "Açık" : "Onaylı")}";

        PendingMailListPanel.Children.Clear();
        var items = _data.PendingMailItems.OrderBy(i => i.DateKey).ToList();
        ApproveAllMailButton.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingMailEmptyBox.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in items)
            PendingMailListPanel.Children.Add(CreatePendingMailRow(item));
    }

    private UIElement CreatePendingMailRow(PendingMailItem item)
    {
        var resolvedKind = RpgEngine.ResolvePendingMailKind(item);
        bool isEvent = resolvedKind == EntryKind.Reminder || resolvedKind == EntryKind.BonusEvent;
        bool isBonus = resolvedKind == EntryKind.BonusEvent;

        string colorHex = isBonus ? RpgEngine.BonusEventColorHex : item.ColorHex;
        var accent = ParseHexColor(colorHex);

        var card = new Border
        {
            Background = ResBrush("PanelBgBrush"),
            BorderBrush = isBonus ? new SolidColorBrush(Color.FromArgb(120, 6, 182, 212)) : ResBrush("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 8),
            ClipToBounds = true
        };

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftBar = new Border { Background = new SolidColorBrush(accent) };
        Grid.SetColumn(leftBar, 0);
        outer.Children.Add(leftBar);

        var body = new Grid { Margin = new Thickness(12, 10, 10, 10) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };

        // Top badges row: EVENT / TO DO badge + optional classification + combined Date · Time · Location pill + XP
        var badges = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };

        string typeLabel = isEvent ? "EVENT" : "TO DO";
        string typeColorHex = isBonus ? RpgEngine.BonusEventColorHex : (isEvent ? "#EF4444" : "#8B5CF6");
        badges.Children.Add(CreateCategoryBadge(typeLabel, typeColorHex));

        if (!string.IsNullOrWhiteSpace(item.Classification) &&
            !item.Classification.Equals("Event", StringComparison.OrdinalIgnoreCase) &&
            !item.Classification.Equals("Genel", StringComparison.OrdinalIgnoreCase))
        {
            badges.Children.Add(CreateCategoryBadge(item.Classification, colorHex));
        }

        var parsedDate = RpgEngine.ParseDateKey(item.DateKey);
        string mailTimeRange = RpgEngine.FormatTimeRange(item.StartTime, item.EndTime);
        string? mailLoc = string.IsNullOrWhiteSpace(item.Location) ? null : item.Location.Trim();

        var scheduleParts = new List<string> { parsedDate.ToString("d MMMM yyyy", TrCulture) };
        if (!string.IsNullOrEmpty(mailTimeRange)) scheduleParts.Add(mailTimeRange);
        if (!string.IsNullOrEmpty(mailLoc)) scheduleParts.Add(mailLoc);

        badges.Children.Add(new Border
        {
            Background = ResBrush("SubtleSurfaceBrush"),
            BorderBrush = ResBrush("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 1.5, 7, 1.5),
            Margin = new Thickness(0, 0, 6, 0),
            Child = new TextBlock
            {
                Text = string.Join(" · ", scheduleParts),
                FontSize = 10.8,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResBrush("TextPrimaryBrush")
            }
        });

        if (isBonus)
            badges.Children.Add(CreateBonusXpPill(item.SuggestedXp, false));
        else if (resolvedKind == EntryKind.Task)
            badges.Children.Add(CreateXpPill(item.SuggestedXp, false));

        infoStack.Children.Add(badges);

        infoStack.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResBrush("TextPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        string mailDetail = !string.IsNullOrWhiteSpace(item.Description) ? item.Description : item.Summary;
        if (!string.IsNullOrWhiteSpace(mailDetail))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = mailDetail,
                FontSize = 11.8,
                Foreground = ResBrush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }

        infoStack.Children.Add(new TextBlock
        {
            Text = $"Gönderen: {item.Sender} · {item.ReceivedAt:d MMM HH:mm}",
            FontSize = 10.5,
            Foreground = ResBrush("TextMutedBrush"),
            Margin = new Thickness(0, 4, 0, 0)
        });

        Grid.SetColumn(infoStack, 0);
        body.Children.Add(infoStack);

        // Approve / Reject Buttons
        var btnStack = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center
        };

        var approveBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("PrimaryButtonStyle"),
            Content = isEvent ? "✓ Event Ekle" : "✓ To Do Ekle",
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(0, 0, 0, 5)
        };
        approveBtn.Click += (_, _) => ApprovePendingMailItem(item);
        btnStack.Children.Add(approveBtn);

        var rejectBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "✕ Reddet",
            Foreground = ResBrush("DangerTextBrush"),
            Padding = new Thickness(11, 4, 11, 4)
        };
        rejectBtn.Click += (_, _) => RejectPendingMailItem(item);
        btnStack.Children.Add(rejectBtn);

        Grid.SetColumn(btnStack, 1);
        body.Children.Add(btnStack);

        Grid.SetColumn(body, 1);
        outer.Children.Add(body);
        card.Child = outer;
        return card;
    }

    private void ApprovePendingMailItem(PendingMailItem item)
    {
        if (!_data.Tasks.Any(t => !string.IsNullOrWhiteSpace(t.ExternalMessageId) &&
                                  t.ExternalMessageId == item.ExternalMessageId &&
                                  t.Title == item.Title))
        {
            _data.Tasks.Add(RpgEngine.CreateTaskFromPendingMail(item));
        }

        _data.MailSettings.ProcessedMessageIds.Add(item.ExternalMessageId);
        _data.PendingMailItems.Remove(item);
        _storage.Save(_data);
        RefreshAll();
    }

    private void RejectPendingMailItem(PendingMailItem item)
    {
        _data.MailSettings.ProcessedMessageIds.Add(item.ExternalMessageId);
        _data.PendingMailItems.Remove(item);
        _storage.Save(_data);
        RefreshAll();
    }

    private void ApproveAllMail_Click(object sender, RoutedEventArgs e)
    {
        var copy = _data.PendingMailItems.ToList();
        foreach (var item in copy)
        {
            if (!_data.Tasks.Any(t => !string.IsNullOrWhiteSpace(t.ExternalMessageId) &&
                                      t.ExternalMessageId == item.ExternalMessageId &&
                                      t.Title == item.Title))
            {
                _data.Tasks.Add(RpgEngine.CreateTaskFromPendingMail(item));
            }
            _data.MailSettings.ProcessedMessageIds.Add(item.ExternalMessageId);
            _data.PendingMailItems.Remove(item);
        }

        _storage.Save(_data);
        ShowMailStatus($"{copy.Count} görev/etkinlik takvime eklendi.", isError: false);
        RefreshAll();
    }

    private async void ScanMailNow_Click(object sender, RoutedEventArgs e)
    {
        if (_isMailBusy) return;

        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            try { SaveMailSettingsFromInputs(); }
            catch (Exception ex)
            {
                MailSettingsFeedbackText.Text = ex.Message;
                MailSettingsFeedbackText.Foreground = ResBrush("DangerTextBrush");
                return;
            }
        }

        _isMailBusy = true;
        SetMailButtonsEnabled(false);
        ShowMailStatus("Son 7 günün okul mailleri çekiliyor ve Gemini 3.5 Flash Lite ile analiz ediliyor...", isError: false);

        try
        {
            var secrets = _secretStore.Load();

            // Build complete deduplication set
            var knownIds = new HashSet<string>(_data.MailSettings.ProcessedMessageIds, StringComparer.OrdinalIgnoreCase);
            foreach (var t in _data.Tasks)
                if (!string.IsNullOrWhiteSpace(t.ExternalMessageId)) knownIds.Add(t.ExternalMessageId);
            foreach (var p in _data.PendingMailItems)
                if (!string.IsNullOrWhiteSpace(p.ExternalMessageId)) knownIds.Add(p.ExternalMessageId);

            var unseenEmails = await _mailSync.FetchUnseenEmailsAsync(_data.MailSettings, secrets, knownIds);
            if (unseenEmails.Count == 0)
            {
                _data.MailSettings.LastSyncAt = DateTime.Now;
                _storage.Save(_data);
                ShowMailStatus("Son 7 günde yeni / taranmamış okul maili bulunamadı.", isError: false);
                RefreshAll();
                return;
            }

            var captured = await _mailAnalyzer.AnalyzeEmailsAsync(unseenEmails, secrets.GeminiApiKey, _today, modelOverride: _data.MailSettings.GeminiModel);

            // Mark all scanned raw email IDs as processed so filtered spam/ads aren't re-analyzed
            foreach (var m in unseenEmails)
                _data.MailSettings.ProcessedMessageIds.Add(m.MessageId);

            int addedDirect = 0;
            int addedPending = 0;

            foreach (var item in captured)
            {
                if (_data.MailSettings.AutoAddToCalendar)
                {
                    _data.Tasks.Add(RpgEngine.CreateTaskFromPendingMail(item));
                    addedDirect++;
                }
                else
                {
                    _data.PendingMailItems.Add(item);
                    addedPending++;
                }
            }

            _data.MailSettings.LastSyncAt = DateTime.Now;
            _storage.Save(_data);

            string resultMsg = captured.Count == 0
                ? $"{unseenEmails.Count} yeni mail tarandı; aksiyon gerektiren görev/etkinlik çıkmadı (reklam/duyurular elendi)."
                : _data.MailSettings.AutoAddToCalendar
                    ? $"{unseenEmails.Count} mail tarandı → {addedDirect} görev/event otomatik takvime eklendi!"
                    : $"{unseenEmails.Count} mail tarandı → {addedPending} görev/event onay için 'Mailden Yakalananlar' listesine düştü!";

            ShowMailStatus(resultMsg, isError: false);
            RefreshAll();
        }
        catch (Exception ex)
        {
            ShowMailStatus("Tarama hatası: " + ex.Message, isError: true);
        }
        finally
        {
            _isMailBusy = false;
            SetMailButtonsEnabled(true);
        }
    }

    private async void SendTestEmail_Click(object sender, RoutedEventArgs e)
    {
        if (_isMailBusy) return;

        try { SaveMailSettingsFromInputs(); }
        catch (Exception ex)
        {
            MailSettingsFeedbackText.Text = ex.Message;
            MailSettingsFeedbackText.Foreground = ResBrush("DangerTextBrush");
            return;
        }

        _isMailBusy = true;
        SetMailButtonsEnabled(false);
        MailSettingsFeedbackText.Text = "Test maili gönderiliyor (smtp.gmail.com:587)...";
        MailSettingsFeedbackText.Foreground = ResBrush("TextSecondaryBrush");

        try
        {
            var secrets = _secretStore.Load();
            await _emailNotifier.SendTestEmailAsync(_data.MailSettings, secrets);
            MailSettingsFeedbackText.Text = "Test maili başarıyla gönderildi! Gelen kutunu kontrol et.";
            MailSettingsFeedbackText.Foreground = ResBrush("SuccessTextBrush");
        }
        catch (Exception ex)
        {
            MailSettingsFeedbackText.Text = "SMTP hatası: " + ex.Message;
            MailSettingsFeedbackText.Foreground = ResBrush("DangerTextBrush");
        }
        finally
        {
            _isMailBusy = false;
            SetMailButtonsEnabled(true);
        }
    }

    private bool IsMailAutomationConfigured(SecretBundle secrets)
    {
        if (string.IsNullOrWhiteSpace(secrets.GeminiApiKey))
            return false;

        var ms = _data.MailSettings;
        if (ms.SourceType == MailSourceType.PowerAutomateJson)
            return !string.IsNullOrWhiteSpace(ms.PowerAutomateFeedPath) && System.IO.File.Exists(ms.PowerAutomateFeedPath);

        return !string.IsNullOrWhiteSpace(ms.GmailAddress) && !string.IsNullOrWhiteSpace(secrets.GmailAppPassword);
    }

    /// <summary>
    /// Runs a silent background mail scan (called 15s after startup and every 30 min).
    /// Never shows error dialogs; logs silently to %AppData%\QuestDay\mail_sync.log and retries once in 2 minutes if offline.
    /// </summary>
    private async Task RunSilentBackgroundMailScanAsync(bool isStartupScan)
    {
        if (_isMailBusy || _isExplicitExit) return;

        var secrets = _secretStore.Load();
        if (!IsMailAutomationConfigured(secrets))
            return;

        if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
        {
            LogMailSync("Ağ henüz hazır değil; arka plan taraması ertelendi.");
            ScheduleStartupRetryIfNeeded(isStartupScan);
            return;
        }

        _isMailBusy = true;
        try
        {
            var knownIds = new HashSet<string>(_data.MailSettings.ProcessedMessageIds, StringComparer.OrdinalIgnoreCase);
            foreach (var t in _data.Tasks)
                if (!string.IsNullOrWhiteSpace(t.ExternalMessageId)) knownIds.Add(t.ExternalMessageId);
            foreach (var p in _data.PendingMailItems)
                if (!string.IsNullOrWhiteSpace(p.ExternalMessageId)) knownIds.Add(p.ExternalMessageId);

            var unseenEmails = await _mailSync.FetchUnseenEmailsAsync(_data.MailSettings, secrets, knownIds);
            if (unseenEmails.Count == 0)
            {
                _data.MailSettings.LastSyncAt = DateTime.Now;
                _storage.Save(_data);
                LogMailSync("Otomatik tarama tamamlandı: yeni okul maili yok.");
                if (_activeTopTabId == TabMailId) RenderMailInboxView();
                return;
            }

            var captured = await _mailAnalyzer.AnalyzeEmailsAsync(unseenEmails, secrets.GeminiApiKey, _today, modelOverride: _data.MailSettings.GeminiModel);
            foreach (var m in unseenEmails)
                _data.MailSettings.ProcessedMessageIds.Add(m.MessageId);

            foreach (var item in captured)
            {
                if (_data.MailSettings.AutoAddToCalendar)
                    _data.Tasks.Add(RpgEngine.CreateTaskFromPendingMail(item));
                else
                    _data.PendingMailItems.Add(item);
            }

            _data.MailSettings.LastSyncAt = DateTime.Now;
            _storage.Save(_data);
            LogMailSync($"Otomatik tarama: {unseenEmails.Count} mail incelendi, {captured.Count} görev/etkinlik yakalandı.");
            RefreshAll();
        }
        catch (Exception ex)
        {
            LogMailSync($"Sessiz arka plan tarama hatası ({ex.GetType().Name}): {ex.Message}");
            ScheduleStartupRetryIfNeeded(isStartupScan);
        }
        finally
        {
            _isMailBusy = false;
        }
    }

    private void ScheduleStartupRetryIfNeeded(bool isStartupScan)
    {
        if (!isStartupScan || _startupRetryScheduled) return;
        _startupRetryScheduled = true;
        _startupMailTimer.Interval = TimeSpan.FromMinutes(2);
        _startupMailTimer.Start();
    }

    private void LogMailSync(string message)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_storage.DataDirectory);
            string logPath = System.IO.Path.Combine(_storage.DataDirectory, "mail_sync.log");
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
            var lines = System.IO.File.Exists(logPath)
                ? System.IO.File.ReadAllLines(logPath).TakeLast(199).ToList()
                : [];
            lines.Add(line);
            System.IO.File.WriteAllLines(logPath, lines);
        }
        catch { }
    }

    private async Task TrySendScheduledDailySummaryAsync()
    {
        if (_isDailySummarySending || !_data.MailSettings.EnableDailySummaryEmail) return;

        string todayKey = RpgEngine.ToDateKey(_today);
        if (_data.MailSettings.LastSummarySentDateKey == todayKey) return;

        if (!TimeSpan.TryParse(_data.MailSettings.DailySummaryTime, out var targetTime))
            targetTime = new TimeSpan(8, 30, 0);

        if (DateTime.Now.TimeOfDay < targetTime) return;
        if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) return;

        _isDailySummarySending = true;
        try
        {
            var secrets = _secretStore.Load();
            if (string.IsNullOrWhiteSpace(_data.MailSettings.GmailAddress) || string.IsNullOrWhiteSpace(secrets.GmailAppPassword))
                return;

            await _emailNotifier.SendDailySummaryAsync(_data, secrets, _today);
            _data.MailSettings.LastSummarySentDateKey = todayKey;
            _storage.Save(_data);
            LogMailSync("Günlük özet maili başarıyla gönderildi.");
        }
        catch (Exception ex)
        {
            LogMailSync($"Günlük özet maili ertelendi ({ex.GetType().Name}): {ex.Message}");
        }
        finally
        {
            _isDailySummarySending = false;
        }
    }

    private void ShowMailStatus(string message, bool isError)
    {
        MailStatusBanner.Visibility = Visibility.Visible;
        MailStatusBannerText.Text = message;
        MailStatusBannerText.Foreground = isError ? ResBrush("DangerTextBrush") : ResBrush("TextPrimaryBrush");

        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            MailSettingsFeedbackText.Text = message;
            MailSettingsFeedbackText.Foreground = isError ? ResBrush("DangerTextBrush") : ResBrush("SuccessTextBrush");
        }

        if (ProfileOverlay.Visibility == Visibility.Visible)
        {
            ProfileScanFeedbackText.Visibility = Visibility.Visible;
            ProfileScanFeedbackText.Text = message;
            ProfileScanFeedbackText.Foreground = isError ? ResBrush("DangerTextBrush") : ResBrush("SuccessTextBrush");
        }
    }

    private void SetMailButtonsEnabled(bool enabled)
    {
        ScanMailNowButton.IsEnabled = enabled;
        ScanMailNowButton.Content = enabled ? "Şimdi Mailleri Tara" : "Taranıyor...";

        SettingsScanMailBtn.IsEnabled = enabled;
        SettingsScanMailBtn.Content = enabled ? "Şimdi Mailleri Tara" : "Taranıyor...";

        SettingsTestMailBtn.IsEnabled = enabled;

        if (ProfileScanMailBtn != null)
        {
            ProfileScanMailBtn.IsEnabled = enabled;
            ProfileScanMailBtn.Content = enabled ? "Şimdi Tara" : "Taranıyor...";
        }
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void SettingTheme_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSettingsUi || _isInitializing) return;

        bool dark = SettingThemeDark.IsChecked == true;
        _data.Settings.UseDarkTheme = dark;
        ApplyTheme(dark);
        _storage.Save(_data);
    }

    private void SettingPinMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSettingsUi || _isInitializing) return;

        if (SettingPinDesktop.IsChecked == true) SetPinMode(WidgetPinMode.DesktopPinned);
        else if (SettingPinTop.IsChecked == true) SetPinMode(WidgetPinMode.AlwaysOnTop);
        else if (SettingPinNormal.IsChecked == true) SetPinMode(WidgetPinMode.Normal);
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || RootBackgroundBrush == null) return;

        ApplyOpacity(e.NewValue);
        if (OpacityPercentText != null)
            OpacityPercentText.Text = $"%{(int)Math.Round(e.NewValue * 100)}";

        if (!_isUpdatingSettingsUi)
        {
            _data.Settings.BackgroundOpacity = e.NewValue;
            _storage.Save(_data);
        }
    }

    private void ApplyOpacity(double opacity)
    {
        RootBackgroundBrush.Opacity = 1.0;
        RootCard.Opacity = _isFullscreen ? 1.0 : Math.Clamp(opacity, 0.80, 1.0);
    }

    private void AutoStartCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSettingsUi || _isInitializing) return;

        bool enable = AutoStartCheckBox.IsChecked == true;
        if (StartupService.SetAutoStart(enable))
        {
            _data.Settings.StartWithWindows = enable;
            _storage.Save(_data);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_storage.DataDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_storage.DataDirectory}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void MinimizeOnCloseCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSettingsUi || _isInitializing) return;
        _data.Settings.MinimizeToTrayOnClose = MinimizeOnCloseCheckBox.IsChecked == true;
        _storage.Save(_data);
    }

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_data.Settings.MinimizeToTrayOnClose)
            Hide();
        else
            PerformExit();
    }

    private void HideToTrayButton_Click(object sender, RoutedEventArgs e) => Hide();

    private void ToggleWindowVisibility()
    {
        if (IsVisible)
            Hide();
        else
            BringToUserAttention();
    }

    public void BringToUserAttention()
    {
        if (_data.Settings.PinMode == WidgetPinMode.DesktopPinned)
            SetPinMode(WidgetPinMode.Normal);

        Show();
        WindowState = WindowState.Normal;

        // Pulse Topmost briefly + Win32 SetForegroundWindow so Windows always brings it visibly to the front
        bool wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Focus();
        _windowHelper.ForceBringToFront();
        if (!wasTopmost && _data.Settings.PinMode != WidgetPinMode.AlwaysOnTop)
            Topmost = false;
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e) => PerformExit();

    private void PerformExit()
    {
        _isExplicitExit = true;
        Close();
    }

    // ==================== LEVEL-UP TOAST ====================

    private void ShowLevelUpToast(RpgProfile profile)
    {
        LevelUpToastText.Text = $"Seviye {profile.Level} · {profile.RankTitle}";
        LevelUpToast.Visibility = Visibility.Visible;
        LevelUpToast.Opacity = 0;

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220));
        LevelUpToast.BeginAnimation(OpacityProperty, fadeIn);

        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideLevelUpToast()
    {
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        fadeOut.Completed += (_, _) => LevelUpToast.Visibility = Visibility.Collapsed;
        LevelUpToast.BeginAnimation(OpacityProperty, fadeOut);
    }

    // ==================== HELPERS ====================

    private static string CapitalizeFirst(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return char.ToUpper(input[0], TrCulture) + input[1..];
    }

    private static string CapitalizeWords(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var parts = input.Split(' ');
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
                parts[i] = char.ToUpper(parts[i][0], TrCulture) + parts[i][1..];
        }
        return string.Join(' ', parts);
    }
}
