using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuestDay.Models;
using QuestDay.Services;

namespace QuestDay;

public partial class MainWindow
{
    private const string OutlookForwardingUrl = "https://outlook.cloud.microsoft/mail/options/mail/forwarding";
    private const string GoogleAppPasswordsUrl = "https://myaccount.google.com/apppasswords";
    private const string GoogleAiStudioKeyUrl = "https://aistudio.google.com/apikey";

    private int _wizardStep = 1;
    private List<PendingMailItem> _quickPasteCaptured = [];

    private static SolidColorBrush HexBrush(string hex)
    {
        try
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
        catch
        {
            var fallback = new SolidColorBrush(Color.FromRgb(139, 92, 246));
            fallback.Freeze();
            return fallback;
        }
    }

    // ==================== STARTUP HEALTH & FIRST-RUN WIZARD ====================

    private void CheckSecretsHealthOnStartup()
    {
        var res = _secretStore.LoadWithStatus();
        if (res.CorruptedOrUnreadable)
        {
            string msg = res.ErrorMessage ?? "DPAPI şifre dosyası çözülemedi; Mail & AI Ayarları'ndan yeniden gir.";
            LogMailSync($"DPAPI uyarısı: {msg}");
            MailStatusBanner.Visibility = Visibility.Visible;
            MailStatusBannerText.Text = msg;
            MailStatusBannerText.Foreground = ResBrush("DangerTextBrush");
        }
    }

    private void MaybeShowFirstRunWizard()
    {
        if (_data.Settings.HasDismissedSetupWizard) return;

        // Only auto-open for brand-new empty profiles (never interrupt existing users)
        bool hasAnyUserContent = _data.Tasks.Count > 0 || _data.Habits.Count > 0;
        if (hasAnyUserContent)
        {
            _data.Settings.HasDismissedSetupWizard = true;
            _storage.Save(_data);
            return;
        }

        var secrets = _secretStore.Load();
        if (!IsMailAutomationConfigured(secrets))
        {
            OpenSetupWizard();
        }
    }

    // ==================== PROFILE OVERLAY ====================

    private void OpenProfile_Click(object sender, RoutedEventArgs e)
    {
        ProfileEditPanel.Visibility = Visibility.Collapsed;
        ProfileBackupStatusText.Visibility = Visibility.Collapsed;
        ProfileScanFeedbackText.Visibility = Visibility.Collapsed;
        RenderProfileView();
        ProfileOverlay.Visibility = Visibility.Visible;
    }

    private void CloseProfile_Click(object sender, RoutedEventArgs e)
    {
        ProfileOverlay.Visibility = Visibility.Collapsed;
    }

    private void OpenSettingsFromProfile_Click(object sender, RoutedEventArgs e)
    {
        ProfileOverlay.Visibility = Visibility.Collapsed;
        OpenSettingsModal(openMailTab: true);
    }

    private void ApplyHeaderProfileIdentity()
    {
        ImageSource avatarSource = LoadAvatarImageSource();
        if (HeaderAvatarImage != null) HeaderAvatarImage.Source = avatarSource;
        if (ProfileAvatarImage != null) ProfileAvatarImage.Source = avatarSource;
        try { Icon = avatarSource; } catch { }
    }

    private ImageSource LoadAvatarImageSource()
    {
        // Priority: 1) User-chosen profile avatar -> 2) Local custom_logo.png in AppData -> 3) Embedded QuestDay logo
        string localCustomLogo = Path.Combine(_storage.DataDirectory, "custom_logo.png");
        string[] candidates = [_data.Settings.CustomAvatarPath, localCustomLogo];

        foreach (string path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 128;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { }
        }

        return new BitmapImage(new Uri("pack://application:,,,/Assets/questday_logo.png", UriKind.Absolute));
    }

    private void RenderProfileView()
    {
        var profile = RpgEngine.CalculateProfile(_data, _today);
        var stats = RpgEngine.CalculateProfileAnalytics(_data, _today);

        // Identity header
        ProfileHeaderRankText.Text = $"Lv. {profile.Level} · {profile.RankTitle}";
        ProfileAvatarImage.Source = LoadAvatarImageSource();

        string displayName = string.IsNullOrWhiteSpace(_data.Settings.DisplayName)
            ? "QuestDay Kullanıcısı"
            : _data.Settings.DisplayName.Trim();
        string subtitle = string.IsNullOrWhiteSpace(_data.Settings.ProfileSubtitle)
            ? $"{profile.RankTitle} · Seviye {profile.Level}"
            : _data.Settings.ProfileSubtitle.Trim();
        string statusNote = _data.Settings.StatusNote?.Trim() ?? string.Empty;

        ProfileDisplayNameText.Text = displayName;
        ProfileSubtitleText.Text = subtitle;
        ProfileStatusNoteText.Text = statusNote;
        ProfileStatusNoteText.Visibility = string.IsNullOrWhiteSpace(statusNote) ? Visibility.Collapsed : Visibility.Visible;

        int remainingToNext = Math.Max(0, profile.XpRequiredForNextLevel - profile.XpIntoCurrentLevel);
        ProfileXpDetailText.Text = $"{profile.TotalXp} Toplam XP · Sonraki seviyeye {remainingToNext} XP";
        ProfileXpRatioText.Text = $"{profile.XpIntoCurrentLevel} / {profile.XpRequiredForNextLevel} XP";

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (ProfileXpBarFill.Parent is FrameworkElement parent && parent.ActualWidth > 0)
                ProfileXpBarFill.Width = Math.Clamp(parent.ActualWidth * (profile.LevelProgressPercent / 100.0), 0, parent.ActualWidth);
        }));

        // KPI cards
        ProfileWeekCountText.Text = stats.WeekCompletedCount.ToString();
        ProfileMonthCountText.Text = stats.MonthCompletedCount.ToString();
        ProfileTotalDoneSubText.Text = $"Toplam {stats.TotalCompletedTasks} görev · {stats.TotalBonusCompleted} bonus";
        ProfileStreakSummaryText.Text = $"{profile.CurrentOverallStreak}g / {profile.BestOverallStreak}g";
        ProfileAvg30Text.Text = $"%{stats.AverageLast30DaysPercent}";
        ProfileRoadmapSummaryText.Text = $"Yol Haritası: {stats.TotalRoadmapDone}/{stats.TotalRoadmapItems}";

        // Heatmap, Category breakdown, Habit report, Badges
        RenderProfileHeatmap(stats.HeatmapCells);
        RenderProfileCategories(stats.CategoryBreakdown, stats.TotalRoadmapDone, stats.TotalRoadmapItems);
        RenderProfileHabitReports(stats.HabitReports);
        RenderProfileBadges(stats.Badges);

        // Automation & System status
        var ms = _data.MailSettings;
        string sourceLabel = ms.SourceType == MailSourceType.PowerAutomateJson ? "Power Automate JSON" : "Gmail IMAP";
        string imapLabel = string.IsNullOrWhiteSpace(ms.ImapLabel) ? "Okul" : ms.ImapLabel;
        ProfileLastScanText.Text = ms.LastSyncAt.HasValue
            ? $"Son mail taraması: {ms.LastSyncAt.Value:dd.MM.yyyy HH:mm}"
            : "Son mail taraması: Henüz taranmadı";
        ProfileLabelStatusText.Text = ms.SourceType == MailSourceType.PowerAutomateJson
            ? $"Kaynak: {sourceLabel} · Onay bekleyen: {_data.PendingMailItems.Count}"
            : $"Aktif etiket: {imapLabel} · Kaynak: {sourceLabel} · Bekleyen: {_data.PendingMailItems.Count}";
        bool autoStart = StartupService.IsAutoStartEnabled();
        ProfileStartupStatusText.Text = $"Windows Başlangıç: {(autoStart ? "Açık (Otomatik)" : "Kapalı")}";
    }

    private void RenderProfileHeatmap(List<HeatmapCell> cells)
    {
        ProfileHeatmapGrid.Children.Clear();
        ProfileHeatmapGrid.ColumnDefinitions.Clear();
        ProfileHeatmapGrid.RowDefinitions.Clear();

        const int weeks = 16;
        for (int c = 0; c < weeks; c++)
            ProfileHeatmapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 7; r++)
            ProfileHeatmapGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });

        for (int i = 0; i < cells.Count && i < weeks * 7; i++)
        {
            var cell = cells[i];
            int col = i / 7;
            int row = i % 7;

            Brush fill = cell.HeatLevel switch
            {
                >= 4 => HexBrush("#22C55E"),
                3 => HexBrush("#8B5CF6"),
                2 => HexBrush("#6D28D9"),
                1 => HexBrush("#4C1D95"),
                _ => ResBrush("TrackBgBrush")
            };

            bool isFuture = cell.Date > _today;
            string dateLabel = cell.Date.ToString("d MMM yyyy (ddd)", TrCulture);
            string tip = isFuture
                ? $"{dateLabel} · Gelecek"
                : cell.TotalCount == 0 && cell.CompletedCount == 0
                    ? $"{dateLabel} · Kayıt yok"
                    : $"{dateLabel} · %{cell.CompletionPercent} ({cell.CompletedCount}/{cell.TotalCount} tamamlandı, +{cell.EarnedPoints} XP)";

            var box = new Border
            {
                Background = fill,
                Opacity = isFuture ? 0.30 : 1.0,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(1.5),
                BorderBrush = cell.Date == _today ? ResBrush("TextPrimaryBrush") : Brushes.Transparent,
                BorderThickness = cell.Date == _today ? new Thickness(1.2) : new Thickness(0),
                ToolTip = tip
            };

            Grid.SetColumn(box, col);
            Grid.SetRow(box, row);
            ProfileHeatmapGrid.Children.Add(box);
        }
    }

    private void RenderProfileCategories(List<CategoryStat> categories, int roadmapDone, int roadmapTotal)
    {
        ProfileCategoryPanel.Children.Clear();

        if (categories.Count == 0 && roadmapTotal == 0)
        {
            ProfileCategoryPanel.Children.Add(new TextBlock
            {
                Text = "Henüz kayıtlı görev veya etkinlik yok.",
                FontSize = 11.5,
                Foreground = ResBrush("TextMutedBrush")
            });
            return;
        }

        int maxCount = Math.Max(1, categories.Count > 0 ? categories.Max(c => c.TotalCount) : 1);

        foreach (var cat in categories.Take(6))
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
            var header = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            header.Children.Add(new TextBlock
            {
                Text = cat.Label,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = ResBrush("TextPrimaryBrush")
            });
            header.Children.Add(new TextBlock
            {
                Text = $"{cat.CompletedCount}/{cat.TotalCount}",
                FontSize = 11,
                Foreground = ResBrush("TextSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            row.Children.Add(header);

            double ratio = Math.Clamp(cat.TotalCount * 1.0 / maxCount, 0.08, 1.0);
            var track = new Grid { Height = 6 };
            track.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = ResBrush("TrackBgBrush") });
            var barGrid = new Grid();
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1.0 - ratio), GridUnitType.Star) });
            var fill = new Border { CornerRadius = new CornerRadius(3), Background = HexBrush(cat.ColorHex) };
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(fill);
            track.Children.Add(barGrid);
            row.Children.Add(track);

            ProfileCategoryPanel.Children.Add(row);
        }

        if (roadmapTotal > 0)
        {
            int pct = (int)Math.Round(roadmapDone * 100.0 / roadmapTotal);
            var sep = new Border { Height = 1, Background = ResBrush("BorderBrushSoft"), Margin = new Thickness(0, 4, 0, 6) };
            ProfileCategoryPanel.Children.Add(sep);
            ProfileCategoryPanel.Children.Add(new TextBlock
            {
                Text = $"Yol Haritası Sekmeleri: {roadmapDone}/{roadmapTotal} adım tamamlandı (%{pct})",
                FontSize = 11,
                Foreground = ResBrush("AccentTextBrush")
            });
        }
    }

    private void RenderProfileHabitReports(List<HabitConsistencyStat> reports)
    {
        ProfileHabitsPanel.Children.Clear();

        if (reports.Count == 0)
        {
            ProfileHabitsPanel.Children.Add(new TextBlock
            {
                Text = "Henüz aktif alışkanlık tanımlanmadı.",
                FontSize = 11.5,
                Foreground = ResBrush("TextMutedBrush")
            });
            return;
        }

        foreach (var h in reports.Take(6))
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var header = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            header.Children.Add(new TextBlock
            {
                Text = h.Title,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = ResBrush("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 175
            });
            header.Children.Add(new TextBlock
            {
                Text = $"%{h.ConsistencyPercent} · {h.CurrentStreak}g (en iyi {h.BestStreak}g)",
                FontSize = 10.5,
                Foreground = h.ConsistencyPercent >= 70 ? ResBrush("SuccessTextBrush") : ResBrush("TextSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            row.Children.Add(header);

            double ratio = Math.Clamp(h.ConsistencyPercent / 100.0, 0.0, 1.0);
            var track = new Grid { Height = 5 };
            track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = ResBrush("TrackBgBrush") });
            if (ratio > 0)
            {
                var barGrid = new Grid();
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1.0 - ratio), GridUnitType.Star) });
                var fill = new Border
                {
                    CornerRadius = new CornerRadius(2.5),
                    Background = h.ConsistencyPercent >= 70 ? HexBrush("#22C55E") : ResBrush("AccentBrush")
                };
                Grid.SetColumn(fill, 0);
                barGrid.Children.Add(fill);
                track.Children.Add(barGrid);
            }
            row.Children.Add(track);

            row.Children.Add(new TextBlock
            {
                Text = $"{h.RecurrenceLabel} · Son 30 günde {h.Last30DoneDays}/{h.Last30DueDays}",
                FontSize = 9.8,
                Foreground = ResBrush("TextMutedBrush"),
                Margin = new Thickness(0, 2, 0, 0)
            });

            ProfileHabitsPanel.Children.Add(row);
        }
    }

    private void RenderProfileBadges(List<AchievementBadge> badges)
    {
        ProfileBadgesPanel.Children.Clear();

        foreach (var b in badges)
        {
            var card = new Border
            {
                Background = b.Unlocked ? ResBrush("AccentSoftBgBrush") : ResBrush("PanelBgBrush"),
                BorderBrush = b.Unlocked ? ResBrush("AccentSoftBorderBrush") : ResBrush("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 7, 7),
                Opacity = b.Unlocked ? 1.0 : 0.48,
                ToolTip = $"{b.Title}: {b.Description} ({(b.Unlocked ? "Açıldı" : "Kilitli")})"
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = b.Icon,
                FontSize = 13,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(new TextBlock
            {
                Text = b.Title,
                FontSize = 11,
                FontWeight = b.Unlocked ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = b.Unlocked ? ResBrush("TextPrimaryBrush") : ResBrush("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });

            card.Child = sp;
            ProfileBadgesPanel.Children.Add(card);
        }
    }

    private void ToggleProfileEdit_Click(object sender, RoutedEventArgs e)
    {
        bool opening = ProfileEditPanel.Visibility != Visibility.Visible;
        if (opening)
        {
            ProfileNameEditBox.Text = _data.Settings.DisplayName;
            ProfileSubtitleEditBox.Text = _data.Settings.ProfileSubtitle;
            ProfileStatusEditBox.Text = _data.Settings.StatusNote;
            ProfileEditPanel.Visibility = Visibility.Visible;
        }
        else
        {
            ProfileEditPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void SaveProfileIdentity_Click(object sender, RoutedEventArgs e)
    {
        _data.Settings.DisplayName = ProfileNameEditBox.Text.Trim();
        _data.Settings.ProfileSubtitle = ProfileSubtitleEditBox.Text.Trim();
        _data.Settings.StatusNote = ProfileStatusEditBox.Text.Trim();
        _storage.Save(_data);

        ProfileEditPanel.Visibility = Visibility.Collapsed;
        ApplyHeaderProfileIdentity();
        RenderProfileView();
    }

    private void ChangeProfileAvatar_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Profil Avatarı Seç",
            Filter = "Görsel Dosyaları (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            Directory.CreateDirectory(_storage.DataDirectory);
            string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
            string target = Path.Combine(_storage.DataDirectory, "avatar" + ext);
            File.Copy(dlg.FileName, target, overwrite: true);

            _data.Settings.CustomAvatarPath = target;
            _storage.Save(_data);
            ApplyHeaderProfileIdentity();
            RenderProfileView();
        }
        catch (Exception ex)
        {
            ProfileBackupStatusText.Visibility = Visibility.Visible;
            ProfileBackupStatusText.Text = "Avatar yüklenemedi: " + ex.Message;
            ProfileBackupStatusText.Foreground = ResBrush("DangerTextBrush");
        }
    }

    private void ResetProfileAvatar_Click(object sender, RoutedEventArgs e)
    {
        _data.Settings.CustomAvatarPath = string.Empty;
        _storage.Save(_data);
        ApplyHeaderProfileIdentity();
        RenderProfileView();
    }

    // ==================== DATA EXPORT & VERIFIED IMPORT ====================

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "QuestDay Yedeğini Dışa Aktar",
            Filter = "JSON Yedeği (*.json)|*.json",
            FileName = $"questday_backup_{DateTime.Now:yyyy-MM-dd}.json"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            _storage.ExportBackupTo(dlg.FileName, _data);
            ProfileBackupStatusText.Visibility = Visibility.Visible;
            ProfileBackupStatusText.Text = $"Yedek başarıyla kaydedildi: {Path.GetFileName(dlg.FileName)}";
            ProfileBackupStatusText.Foreground = ResBrush("SuccessTextBrush");
        }
        catch (Exception ex)
        {
            ProfileBackupStatusText.Visibility = Visibility.Visible;
            ProfileBackupStatusText.Text = "Dışa aktarma hatası: " + ex.Message;
            ProfileBackupStatusText.Foreground = ResBrush("DangerTextBrush");
        }
    }

    private void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "QuestDay Yedeğinden Geri Yükle",
            Filter = "JSON Yedeği (*.json)|*.json|Tüm Dosyalar (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true) return;

        var confirm = MessageBox.Show(
            "Seçilen yedek dosyası doğrulanıp mevcut QuestDay verilerinin yerine yüklenecek.\n\nMevcut verinin otomatik bir kopyası backups klasörüne saklanacaktır. Devam edilsin mi?",
            "Yedekten Geri Yükle",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _data = _storage.ImportBackupFrom(dlg.FileName);
            _data.Settings.StartWithWindows = StartupService.IsAutoStartEnabled();
            ApplyTheme(_data.Settings.UseDarkTheme);
            ApplyOpacity(_data.Settings.BackgroundOpacity);
            ApplyHeaderProfileIdentity();
            RefreshAll();

            ProfileBackupStatusText.Visibility = Visibility.Visible;
            ProfileBackupStatusText.Text = "Yedek doğrulandı ve başarıyla geri yüklendi!";
            ProfileBackupStatusText.Foreground = ResBrush("SuccessTextBrush");
        }
        catch (Exception ex)
        {
            ProfileBackupStatusText.Visibility = Visibility.Visible;
            ProfileBackupStatusText.Text = "Geri yükleme reddedildi: " + ex.Message;
            ProfileBackupStatusText.Foreground = ResBrush("DangerTextBrush");
        }
    }

    // ==================== 4-STEP SETUP WIZARD ====================

    private void OpenSetupWizard_Click(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        ProfileOverlay.Visibility = Visibility.Collapsed;
        OpenSetupWizard();
    }

    private void OpenSetupWizard()
    {
        var secrets = _secretStore.Load();
        WizardGmailBox.Text = _data.MailSettings.GmailAddress;
        WizardAppPassBox.Password = secrets.GmailAppPassword;
        WizardLabelBox.Text = string.IsNullOrWhiteSpace(_data.MailSettings.ImapLabel) ? "Okul" : _data.MailSettings.ImapLabel;
        WizardGeminiKeyBox.Password = secrets.GeminiApiKey;
        WizardFilterPreviewBox.Text = RpgEngine.BuildGmailFilterQuery(WizardSchoolEmailBox.Text);

        WizardStep2StatusText.Text = string.Empty;
        WizardStep3StatusText.Text = string.Empty;
        WizardStep4StatusText.Text = string.Empty;

        SetWizardStep(1);
        SetupWizardOverlay.Visibility = Visibility.Visible;
    }

    private void SetWizardStep(int step)
    {
        _wizardStep = Math.Clamp(step, 1, 4);

        WizardStep1Panel.Visibility = _wizardStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        WizardStep2Panel.Visibility = _wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        WizardStep3Panel.Visibility = _wizardStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        WizardStep4Panel.Visibility = _wizardStep == 4 ? Visibility.Visible : Visibility.Collapsed;

        WizardStepSubtitleText.Text = _wizardStep switch
        {
            1 => "Adım 1 / 4 · Outlook Web İletme",
            2 => "Adım 2 / 4 · Google Uygulama Şifresi & Bağlantı Testi",
            3 => "Adım 3 / 4 · Gmail Etiket & Filtre",
            _ => "Adım 4 / 4 · Ücretsiz Gemini API Anahtarı"
        };

        Brush accent = ResBrush("AccentBrush");
        Brush track = ResBrush("TrackBgBrush");
        WizardDot1.Background = _wizardStep >= 1 ? accent : track;
        WizardDot2.Background = _wizardStep >= 2 ? accent : track;
        WizardDot3.Background = _wizardStep >= 3 ? accent : track;
        WizardDot4.Background = _wizardStep >= 4 ? accent : track;

        WizardBackBtn.Visibility = _wizardStep > 1 ? Visibility.Visible : Visibility.Collapsed;
        WizardNextBtn.Content = _wizardStep == 4 ? "Kaydet ve Bitir" : "İleri ›";
    }

    private void WizardBack_Click(object sender, RoutedEventArgs e)
    {
        SetWizardStep(_wizardStep - 1);
    }

    private void WizardNext_Click(object sender, RoutedEventArgs e)
    {
        if (_wizardStep < 4)
        {
            SetWizardStep(_wizardStep + 1);
            return;
        }

        // Save all entered credentials & settings cleanly
        string gmail = WizardGmailBox.Text.Trim();
        string cleanAppPass = WizardAppPassBox.Password.Replace(" ", "").Trim();
        string label = string.IsNullOrWhiteSpace(WizardLabelBox.Text) ? "Okul" : WizardLabelBox.Text.Trim();
        string geminiKey = WizardGeminiKeyBox.Password.Trim();

        var existingSecrets = _secretStore.Load();
        if (!string.IsNullOrWhiteSpace(gmail)) _data.MailSettings.GmailAddress = gmail;
        _data.MailSettings.ImapLabel = label;
        _data.MailSettings.SourceType = MailSourceType.GmailImap;
        _data.Settings.HasDismissedSetupWizard = true;

        _secretStore.Save(new SecretBundle(
            GeminiApiKey: string.IsNullOrWhiteSpace(geminiKey) ? existingSecrets.GeminiApiKey : geminiKey,
            GmailAppPassword: string.IsNullOrWhiteSpace(cleanAppPass) ? existingSecrets.GmailAppPassword : cleanAppPass));

        _storage.Save(_data);
        SetupWizardOverlay.Visibility = Visibility.Collapsed;
        RefreshAll();
    }

    private void SkipSetupWizard_Click(object sender, RoutedEventArgs e)
    {
        _data.Settings.HasDismissedSetupWizard = true;
        _storage.Save(_data);
        SetupWizardOverlay.Visibility = Visibility.Collapsed;
    }

    private static void OpenUrlInDefaultBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void WizardOpenOutlookForwarding_Click(object sender, RoutedEventArgs e) => OpenUrlInDefaultBrowser(OutlookForwardingUrl);
    private void WizardOpenGoogleAppPasswords_Click(object sender, RoutedEventArgs e) => OpenUrlInDefaultBrowser(GoogleAppPasswordsUrl);
    private void WizardOpenAiStudio_Click(object sender, RoutedEventArgs e) => OpenUrlInDefaultBrowser(GoogleAiStudioKeyUrl);

    private void WizardSchoolEmailBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (WizardFilterPreviewBox != null)
            WizardFilterPreviewBox.Text = RpgEngine.BuildGmailFilterQuery(WizardSchoolEmailBox.Text);
    }

    private void WizardCopyFilter_Click(object sender, RoutedEventArgs e)
    {
        string query = RpgEngine.BuildGmailFilterQuery(WizardSchoolEmailBox.Text);
        WizardFilterPreviewBox.Text = query;
        try
        {
            Clipboard.SetText(query);
            WizardStep3StatusText.Text = $"Filtre panoya kopyalandı: {query}";
            WizardStep3StatusText.Foreground = ResBrush("SuccessTextBrush");
        }
        catch (Exception ex)
        {
            WizardStep3StatusText.Text = "Panoya kopyalanamadı: " + ex.Message;
            WizardStep3StatusText.Foreground = ResBrush("DangerTextBrush");
        }
    }

    private async void WizardTestImapSmtp_Click(object sender, RoutedEventArgs e)
    {
        string gmail = WizardGmailBox.Text.Trim();
        string cleanedPass = WizardAppPassBox.Password.Replace(" ", "").Trim();
        string label = string.IsNullOrWhiteSpace(WizardLabelBox.Text) ? "Okul" : WizardLabelBox.Text.Trim();

        if (cleanedPass != WizardAppPassBox.Password)
            WizardAppPassBox.Password = cleanedPass;

        WizardTestMailBtn.IsEnabled = false;
        WizardTestMailBtn.Content = "Test ediliyor...";
        WizardStep2StatusText.Text = "Gmail IMAP (993) ve SMTP (587) bağlantıları doğrulanıyor...";
        WizardStep2StatusText.Foreground = ResBrush("TextSecondaryBrush");

        try
        {
            var imapTask = MailSyncService.TestImapConnectionAsync(gmail, cleanedPass, label);
            var smtpTask = EmailNotifierService.TestSmtpConnectionAsync(gmail, cleanedPass);
            await Task.WhenAll(imapTask, smtpTask);

            var imap = imapTask.Result;
            var smtp = smtpTask.Result;

            WizardStep2StatusText.Text = $"IMAP: {imap.Message}\nSMTP: {smtp.Message}";
            WizardStep2StatusText.Foreground = (imap.Success && smtp.Success)
                ? ResBrush("SuccessTextBrush")
                : ResBrush("DangerTextBrush");
        }
        finally
        {
            WizardTestMailBtn.IsEnabled = true;
            WizardTestMailBtn.Content = "IMAP & SMTP Bağlantısını Test Et";
        }
    }

    private async void WizardTestAi_Click(object sender, RoutedEventArgs e)
    {
        string key = WizardGeminiKeyBox.Password.Trim();
        WizardTestAiBtn.IsEnabled = false;
        WizardTestAiBtn.Content = "Test ediliyor...";
        WizardStep4StatusText.Text = "Gemini API bağlantısı kontrol ediliyor...";
        WizardStep4StatusText.Foreground = ResBrush("TextSecondaryBrush");

        try
        {
            var result = await _mailAnalyzer.TestApiKeyAsync(key, modelOverride: _data.MailSettings.GeminiModel);
            WizardStep4StatusText.Text = result.Message;
            WizardStep4StatusText.Foreground = result.Success
                ? ResBrush("SuccessTextBrush")
                : ResBrush("DangerTextBrush");
        }
        finally
        {
            WizardTestAiBtn.IsEnabled = true;
            WizardTestAiBtn.Content = "AI Bağlantısını Test Et";
        }
    }

    // ==================== QUICK MAIL PASTE (MAİLDEN HIZLI EKLE) ====================

    private void OpenQuickMailPaste_Click(object sender, RoutedEventArgs e)
    {
        _quickPasteCaptured = [];
        QuickPasteInputBox.Text = string.Empty;
        QuickPasteResultsPanel.Children.Clear();
        QuickPasteAddAllBtn.Visibility = Visibility.Collapsed;
        QuickPasteStatusText.Text = "Bir duyuru veya e-posta metni yapıştırıp 'AI ile Çözümle' butonuna bas.";
        QuickPasteStatusText.Foreground = ResBrush("TextSecondaryBrush");
        QuickMailPasteOverlay.Visibility = Visibility.Visible;
        QuickPasteInputBox.Focus();
    }

    private void CloseQuickMailPaste_Click(object sender, RoutedEventArgs e)
    {
        QuickMailPasteOverlay.Visibility = Visibility.Collapsed;
    }

    private void OpenMailSettingsFromQuickPaste_Click(object sender, RoutedEventArgs e)
    {
        QuickMailPasteOverlay.Visibility = Visibility.Collapsed;
        OpenSettingsModal(openMailTab: true);
    }

    private async void QuickPasteAnalyze_Click(object sender, RoutedEventArgs e)
    {
        string rawText = QuickPasteInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            QuickPasteStatusText.Text = "Önce çözümlenecek duyuru veya mail metnini yapıştır.";
            QuickPasteStatusText.Foreground = ResBrush("DangerTextBrush");
            return;
        }

        var secrets = _secretStore.Load();
        if (string.IsNullOrWhiteSpace(secrets.GeminiApiKey))
        {
            QuickPasteStatusText.Text = "Bu özellik için ücretsiz bir Gemini API anahtarı gerekli. Sol alttaki 'API Anahtarı Ayarla' butonundan girebilirsin.";
            QuickPasteStatusText.Foreground = ResBrush("DangerTextBrush");
            return;
        }

        QuickPasteAnalyzeBtn.IsEnabled = false;
        QuickPasteAnalyzeBtn.Content = "Çözümleniyor...";
        QuickPasteAddAllBtn.Visibility = Visibility.Collapsed;
        QuickPasteResultsPanel.Children.Clear();
        QuickPasteStatusText.Text = "Metin Gemini AI ile inceleniyor (başlık, tarih, saat, yer ve tür çıkarılıyor)...";
        QuickPasteStatusText.Foreground = ResBrush("TextSecondaryBrush");

        try
        {
            _quickPasteCaptured = await _mailAnalyzer.AnalyzePastedTextAsync(rawText, secrets.GeminiApiKey, _today, modelOverride: _data.MailSettings.GeminiModel);
            if (_quickPasteCaptured.Count == 0)
            {
                QuickPasteStatusText.Text = "Yapıştırılan metinde aksiyon gerektiren bir görev veya etkinlik bulunamadı.";
                QuickPasteStatusText.Foreground = ResBrush("TextSecondaryBrush");
                return;
            }

            QuickPasteStatusText.Text = $"{_quickPasteCaptured.Count} kayıt çıkarıldı! İstediğini tek tıkla takvime ekleyebilirsin:";
            QuickPasteStatusText.Foreground = ResBrush("SuccessTextBrush");
            RenderQuickPasteResults();
        }
        catch (Exception ex)
        {
            QuickPasteStatusText.Text = "Çözümleme hatası: " + ex.Message;
            QuickPasteStatusText.Foreground = ResBrush("DangerTextBrush");
        }
        finally
        {
            QuickPasteAnalyzeBtn.IsEnabled = true;
            QuickPasteAnalyzeBtn.Content = "AI ile Çözümle";
        }
    }

    private void RenderQuickPasteResults()
    {
        QuickPasteResultsPanel.Children.Clear();
        QuickPasteAddAllBtn.Visibility = _quickPasteCaptured.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in _quickPasteCaptured.ToList())
        {
            var card = new Border
            {
                Background = ResBrush("SubtleSurfaceBrush"),
                BorderBrush = ResBrush("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            var resolvedKind = RpgEngine.ResolvePendingMailKind(item);
            bool isEvent = resolvedKind == EntryKind.Reminder || resolvedKind == EntryKind.BonusEvent;
            string typeTag = isEvent ? "EVENT" : "TO DO";
            string badge = resolvedKind == EntryKind.BonusEvent
                ? $"{typeTag} · Bonus +50 XP"
                : resolvedKind == EntryKind.Reminder
                    ? $"{typeTag} · {item.Classification}"
                    : $"{typeTag} · {item.Classification} · +{item.SuggestedXp} XP";
            string timeRange = RpgEngine.FormatTimeRange(item.StartTime, item.EndTime);
            var parsedDate = RpgEngine.ParseDateKey(item.DateKey);
            var metaParts = new List<string> { parsedDate.ToString("d MMMM yyyy", TrCulture) };
            if (!string.IsNullOrWhiteSpace(timeRange)) metaParts.Add(timeRange);
            if (!string.IsNullOrWhiteSpace(item.Location)) metaParts.Add(item.Location.Trim());
            string meta = string.Join(" · ", metaParts);

            info.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResBrush("TextPrimaryBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            info.Children.Add(new TextBlock
            {
                Text = $"[{badge}]  {meta}",
                FontSize = 10.8,
                Foreground = HexBrush(item.ColorHex),
                Margin = new Thickness(0, 2, 0, 0)
            });

            string desc = !string.IsNullOrWhiteSpace(item.Description) ? item.Description : item.Summary;
            if (!string.IsNullOrWhiteSpace(desc))
            {
                info.Children.Add(new TextBlock
                {
                    Text = desc,
                    FontSize = 11,
                    Foreground = ResBrush("TextSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }

            Grid.SetColumn(info, 0);
            grid.Children.Add(info);

            var addBtn = new Button
            {
                Style = (Style)FindResource("PrimaryButtonStyle"),
                Content = "Takvime Ekle",
                FontSize = 11,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            addBtn.Click += (_, _) =>
            {
                var task = RpgEngine.CreateTaskFromPendingMail(item);
                _data.Tasks.Add(task);
                _storage.Save(_data);

                _quickPasteCaptured.Remove(item);
                RenderQuickPasteResults();
                RefreshAll();

                QuickPasteStatusText.Text = $"'{task.Title}' ({task.DateKey}) takvime eklendi!";
                QuickPasteStatusText.Foreground = ResBrush("SuccessTextBrush");
            };
            Grid.SetColumn(addBtn, 1);
            grid.Children.Add(addBtn);

            card.Child = grid;
            QuickPasteResultsPanel.Children.Add(card);
        }
    }

    private void QuickPasteAddAll_Click(object sender, RoutedEventArgs e)
    {
        if (_quickPasteCaptured.Count == 0) return;

        int added = 0;
        foreach (var item in _quickPasteCaptured)
        {
            _data.Tasks.Add(RpgEngine.CreateTaskFromPendingMail(item));
            added++;
        }

        _quickPasteCaptured.Clear();
        _storage.Save(_data);
        RenderQuickPasteResults();
        RefreshAll();

        QuickPasteStatusText.Text = $"{added} kayıt takvime eklendi!";
        QuickPasteStatusText.Foreground = ResBrush("SuccessTextBrush");
    }
}
