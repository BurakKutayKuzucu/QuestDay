namespace QuestDay.Models;

public enum TaskPriority
{
    Low = 0,
    Medium = 1,
    High = 2
}

public enum WidgetPinMode
{
    DesktopPinned = 0,
    Normal = 1,
    AlwaysOnTop = 2
}

public enum CheckStatus
{
    Pending = 0,
    Done = 1,
    NotDone = 2
}

public enum MailSourceType
{
    GmailImap = 0,
    PowerAutomateJson = 1
}

public enum EntryKind
{
    Task = 0,       // Görev (To-Do): CheckBox + XP + counts in daily denominator
    Reminder = 1,   // Anımsatıcı (Event): No CheckBox, no XP, never affects % or streak
    BonusEvent = 2  // Opsiyonel Bonus (+50 XP): Optional side quest, excluded from denominator if incomplete
}

public enum HabitRecurrenceType
{
    Daily = 0,        // Her gün
    EveryNDays = 1,   // Her X günde bir
    SpecificDays = 2  // Haftanın belirli günleri
}

public class ScheduledTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DateKey { get; set; } = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd");
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string ColorHex { get; set; } = string.Empty;
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public int Points { get; set; } = 50;
    public bool IsCompleted { get; set; }
    public EntryKind Kind { get; set; } = EntryKind.Task;
    public bool IsOptionalBonus { get; set; }
    public string Source { get; set; } = "Manual"; // "Manual" | "OutlookAI"
    public string? ExternalMessageId { get; set; }
    public string? Summary { get; set; }
    public string? StartTime { get; set; }    // "HH:mm"
    public string? EndTime { get; set; }      // "HH:mm"
    public string? Location { get; set; }     // e.g. "A116", "Online"
    public string? Description { get; set; }  // Optional detailed notes
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }
}

public class DailyHabit
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public int Points { get; set; } = 40;
    public string CreatedDateKey { get; set; } = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd");
    public bool IsArchived { get; set; }

    // Flexible recurrence fields (backward-compatible defaults -> Daily)
    public HabitRecurrenceType RecurrenceType { get; set; } = HabitRecurrenceType.Daily;
    public int IntervalDays { get; set; } = 1;
    public List<DayOfWeek> DaysOfWeek { get; set; } = [];
    public string? StartDateKey { get; set; }

    public DateOnly GetEffectiveStartDate()
    {
        if (!string.IsNullOrWhiteSpace(StartDateKey) &&
            DateOnly.TryParseExact(StartDateKey.Trim(), "yyyy-MM-dd", out var start))
            return start;

        if (DateOnly.TryParseExact(CreatedDateKey, "yyyy-MM-dd", out var created))
            return created;

        return DateOnly.FromDateTime(DateTime.Today);
    }

    public bool IsDueOn(DateOnly date)
    {
        DateOnly start = GetEffectiveStartDate();
        if (date < start) return false;

        return RecurrenceType switch
        {
            HabitRecurrenceType.EveryNDays => (date.DayNumber - start.DayNumber) % Math.Max(1, IntervalDays) == 0,
            HabitRecurrenceType.SpecificDays => DaysOfWeek != null && DaysOfWeek.Count > 0 && DaysOfWeek.Contains(date.DayOfWeek),
            _ => true
        };
    }

    public string GetRecurrenceLabel()
    {
        return RecurrenceType switch
        {
            HabitRecurrenceType.EveryNDays => Math.Max(1, IntervalDays) <= 1
                ? "Her gün"
                : $"Her {Math.Max(1, IntervalDays)} günde bir",
            HabitRecurrenceType.SpecificDays => FormatDaysOfWeek(DaysOfWeek),
            _ => "Her gün"
        };
    }

    private static string FormatDaysOfWeek(List<DayOfWeek>? days)
    {
        if (days == null || days.Count == 0) return "Belirli günler";
        var ordered = new[]
        {
            (DayOfWeek.Monday, "Pzt"),
            (DayOfWeek.Tuesday, "Sal"),
            (DayOfWeek.Wednesday, "Çar"),
            (DayOfWeek.Thursday, "Per"),
            (DayOfWeek.Friday, "Cum"),
            (DayOfWeek.Saturday, "Cmt"),
            (DayOfWeek.Sunday, "Paz")
        };
        var labels = ordered.Where(x => days.Contains(x.Item1)).Select(x => x.Item2).ToList();
        return labels.Count == 7 ? "Her gün" : string.Join(" · ", labels);
    }
}

public class RoadmapItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#8B5CF6";
    public int Points { get; set; } = 50;
    public CheckStatus Status { get; set; } = CheckStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }
}

public class RoadmapTab
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "EE Yol Haritası";
    public string Icon { get; set; } = "⚡";
    public List<RoadmapItem> Items { get; set; } = [];
}

public class PendingMailItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ExternalMessageId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string DateKey { get; set; } = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd");
    public string Classification { get; set; } = "Genel"; // Sınav | Ödev | Lab | Event | Genel
    public EntryKind Kind { get; set; } = EntryKind.Task; // Task (To Do) | Reminder (Event) | BonusEvent (Event +50 XP)
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public int SuggestedXp { get; set; } = 50;
    public string ColorHex { get; set; } = "#3B82F6";
    public bool IsOptionalBonus { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public string? Location { get; set; }
    public string? Description { get; set; }
    public string Sender { get; set; } = string.Empty;
    public DateTime ReceivedAt { get; set; } = DateTime.Now;
}

public class MailAutomationSettings
{
    public MailSourceType SourceType { get; set; } = MailSourceType.GmailImap;
    public string GmailAddress { get; set; } = string.Empty;
    public string ImapLabel { get; set; } = "Okul";
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string PowerAutomateFeedPath { get; set; } = string.Empty;
    public string NotifyToEmail { get; set; } = string.Empty;
    public string DailySummaryTime { get; set; } = "08:30";
    public bool AutoAddToCalendar { get; set; } = false;
    public bool EnableDailySummaryEmail { get; set; } = false;
    public string? LastSummarySentDateKey { get; set; }
    public DateTime? LastSyncAt { get; set; }
    public HashSet<string> ProcessedMessageIds { get; set; } = [];
}

public class UserSettings
{
    public WidgetPinMode PinMode { get; set; } = WidgetPinMode.DesktopPinned;
    public bool IsCompactMode { get; set; } = false;
    public bool UseDarkTheme { get; set; } = true;
    public double BackgroundOpacity { get; set; } = 1.0;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double ExpandedWidth { get; set; } = 960;
    public double ExpandedHeight { get; set; } = 660;
    public double CompactWidth { get; set; } = 385;
    public double CompactHeight { get; set; } = 540;
    public bool StartWithWindows { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = false;

    // Optional profile customization & setup wizard state (backward-compatible defaults)
    public string DisplayName { get; set; } = string.Empty;
    public string ProfileSubtitle { get; set; } = string.Empty;
    public string StatusNote { get; set; } = string.Empty;
    public string CustomAvatarPath { get; set; } = string.Empty;
    public bool HasDismissedSetupWizard { get; set; } = false;
}

public class AppData
{
    public List<ScheduledTask> Tasks { get; set; } = [];
    public List<DailyHabit> Habits { get; set; } = [];

    /// <summary>
    /// Maps DateKey ("yyyy-MM-dd") -> (HabitId -> EarnedPoints snapshot) for habits marked 'Yaptım'.
    /// </summary>
    public Dictionary<string, Dictionary<string, int>> HabitCompletionsByDate { get; set; } = [];

    /// <summary>
    /// Maps DateKey ("yyyy-MM-dd") -> Set of HabitIds explicitly marked 'Yapmadım'.
    /// </summary>
    public Dictionary<string, HashSet<string>> HabitMissedByDate { get; set; } = [];

    /// <summary>
    /// Top-level custom checklist/roadmap tabs (e.g. EE Yol Haritası).
    /// </summary>
    public List<RoadmapTab> RoadmapTabs { get; set; } = [];

    /// <summary>
    /// AI-captured upcoming academic tasks & optional bonus events awaiting user approval.
    /// </summary>
    public List<PendingMailItem> PendingMailItems { get; set; } = [];

    public MailAutomationSettings MailSettings { get; set; } = new();
    public UserSettings Settings { get; set; } = new();
}

public record RawEmailMessage(
    string MessageId,
    string Subject,
    string From,
    DateTime ReceivedAt,
    string BodyText
);

public record RpgProfile(
    int TotalXp,
    int Level,
    string RankTitle,
    string RankBadge,
    int XpIntoCurrentLevel,
    int XpRequiredForNextLevel,
    double LevelProgressPercent,
    int CurrentOverallStreak,
    int BestOverallStreak
);

public record DaySummary(
    DateOnly Date,
    int EarnedPoints,
    int PlannedPoints,
    int CompletedCount,
    int TotalCount,
    int CompletionPercent,
    int HeatLevel
);

public record HeatmapCell(
    DateOnly Date,
    int CompletionPercent,
    int EarnedPoints,
    int CompletedCount,
    int TotalCount,
    int HeatLevel
);

public record CategoryStat(
    string Label,
    string ColorHex,
    int TotalCount,
    int CompletedCount
);

public record HabitConsistencyStat(
    string HabitId,
    string Title,
    string RecurrenceLabel,
    int CurrentStreak,
    int BestStreak,
    int Last30DoneDays,
    int Last30DueDays,
    int ConsistencyPercent
);

public record AchievementBadge(
    string Icon,
    string Title,
    string Description,
    bool Unlocked
);

public record ProfileAnalytics(
    int WeekCompletedCount,
    int MonthCompletedCount,
    int TotalCompletedTasks,
    int TotalBonusCompleted,
    int TotalRoadmapDone,
    int TotalRoadmapItems,
    int AverageLast30DaysPercent,
    List<CategoryStat> CategoryBreakdown,
    List<HabitConsistencyStat> HabitReports,
    List<HeatmapCell> HeatmapCells,
    List<AchievementBadge> Badges
);
