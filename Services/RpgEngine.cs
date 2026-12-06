using QuestDay.Models;

namespace QuestDay.Services;

public static class RpgEngine
{
    public const string DateFormat = "yyyy-MM-dd";
    public const string BonusEventCategory = "Event";
    public const string BonusEventColorHex = "#06B6D4";
    public const int BonusEventPoints = 50;

    public static readonly string[] EventPalette =
    [
        "#EF4444", // Kırmızı
        "#F97316", // Turuncu
        "#EAB308", // Sarı
        "#22C55E", // Yeşil
        "#06B6D4", // Turkuaz (Event)
        "#3B82F6", // Mavi
        "#8B5CF6", // Mor
        "#EC4899"  // Pembe
    ];

    public static string ToDateKey(DateOnly date) => date.ToString(DateFormat);

    public static DateOnly ParseDateKey(string key) =>
        DateOnly.TryParseExact(key, DateFormat, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(DateTime.Today);

    public static int ClampPoints(int points) => Math.Clamp(points, 1, 100000);

    /// <summary>
    /// Validates and normalizes a time string to strict "HH:mm" format.
    /// Empty/whitespace input is valid and yields normalized = null.
    /// </summary>
    public static bool TryValidateTimeInput(string? raw, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            return true;
        }

        string trimmed = raw.Trim();
        if (TimeOnly.TryParseExact(trimmed, ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
        {
            normalized = parsed.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        normalized = null;
        return false;
    }

    public static string? NormalizeTimeString(string? raw) =>
        TryValidateTimeInput(raw, out var normalized) ? normalized : null;

    /// <summary>
    /// Returns minutes since midnight (0..1439) for chronological sorting, or int.MaxValue when untimed.
    /// </summary>
    public static int GetStartTimeSortKey(string? startTime)
    {
        if (string.IsNullOrWhiteSpace(startTime)) return int.MaxValue;
        return TimeOnly.TryParseExact(startTime.Trim(), ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
            ? t.Hour * 60 + t.Minute
            : int.MaxValue;
    }

    public static string FormatTimeRange(string? startTime, string? endTime)
    {
        string? s = NormalizeTimeString(startTime);
        string? e = NormalizeTimeString(endTime);
        if (s != null && e != null) return $"{s} - {e}";
        if (s != null) return s;
        if (e != null) return e;
        return string.Empty;
    }

    public static string FormatEmailSchedulePrefix(string? startTime, string? location)
    {
        string? s = NormalizeTimeString(startTime);
        string? loc = string.IsNullOrWhiteSpace(location) ? null : location.Trim();

        if (s != null && loc != null) return $"[{s} | {loc}] ";
        if (s != null) return $"[{s}] ";
        if (loc != null) return $"[{loc}] ";
        return string.Empty;
    }

    public static bool IsBonusEventCategory(string? category) =>
        string.Equals(category?.Trim(), BonusEventCategory, StringComparison.OrdinalIgnoreCase);

    public static bool IsReminder(ScheduledTask task) => task.Kind == EntryKind.Reminder;

    public static bool IsBonusTask(ScheduledTask task) =>
        task.Kind == EntryKind.BonusEvent || (task.Kind == EntryKind.Task && task.IsOptionalBonus);

    /// <summary>
    /// Future dates cannot be checked off before their day arrives.
    /// </summary>
    public static bool CanCompleteOnDate(string dateKey, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        return ParseDateKey(dateKey) <= today;
    }

    public static bool CanCompleteOnDate(DateOnly date, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        return date <= today;
    }

    /// <summary>
    /// Enforces business rules before toggling task completion:
    /// 1) Reminder entries can never be completed.
    /// 2) Future-dated tasks/bonus events cannot be marked completed before their date arrives.
    /// </summary>
    public static bool TryToggleTaskCompletion(ScheduledTask task, bool desiredCompleted, DateOnly? todayOverride = null)
    {
        if (task.Kind == EntryKind.Reminder)
        {
            task.IsCompleted = false;
            task.CompletedAt = null;
            return false;
        }

        if (desiredCompleted && !CanCompleteOnDate(task.DateKey, todayOverride))
            return false;

        task.IsCompleted = desiredCompleted;
        task.CompletedAt = desiredCompleted ? DateTime.Now : null;
        return true;
    }

    /// <summary>
    /// Normalizes ScheduledTask properties based on its EntryKind (Task, Reminder, BonusEvent).
    /// </summary>
    public static void ApplyEntryKindRule(ScheduledTask task)
    {
        if (task.Kind == EntryKind.Reminder)
        {
            task.IsCompleted = false;
            task.CompletedAt = null;
            task.IsOptionalBonus = false;
            task.Points = 0;
            if (string.IsNullOrWhiteSpace(task.ColorHex))
                task.ColorHex = GetColorForClassification(task.Category, task.Priority);
            return;
        }

        if (task.Kind == EntryKind.BonusEvent || task.IsOptionalBonus)
        {
            task.Kind = EntryKind.BonusEvent;
            task.IsOptionalBonus = true;
            if (string.IsNullOrWhiteSpace(task.Category))
                task.Category = BonusEventCategory;
            task.ColorHex = BonusEventColorHex;
            task.Points = BonusEventPoints;
            return;
        }

        // Standard Task (To-Do)
        task.Kind = EntryKind.Task;
        task.IsOptionalBonus = false;
        task.Points = ClampPoints(task.Points);
    }

    /// <summary>
    /// Backwards-compatible helper used when creating or updating tasks.
    /// </summary>
    public static void ApplyBonusEventRule(ScheduledTask task)
    {
        if (task.Kind != EntryKind.Reminder && (task.Kind == EntryKind.BonusEvent || task.IsOptionalBonus || IsBonusEventCategory(task.Category)))
        {
            task.Kind = EntryKind.BonusEvent;
            task.IsOptionalBonus = true;
        }
        ApplyEntryKindRule(task);
    }

    public static string GetColorForClassification(string? classification, TaskPriority priority)
    {
        string c = classification?.Trim() ?? string.Empty;
        if (c.Equals("Event", StringComparison.OrdinalIgnoreCase)) return BonusEventColorHex;
        if (c.Equals("Sınav", StringComparison.OrdinalIgnoreCase) || c.Equals("Sinav", StringComparison.OrdinalIgnoreCase)) return "#EF4444";
        if (c.Equals("Ödev", StringComparison.OrdinalIgnoreCase) || c.Equals("Odev", StringComparison.OrdinalIgnoreCase)) return "#F97316";
        if (c.Equals("Lab", StringComparison.OrdinalIgnoreCase)) return "#8B5CF6";
        if (c.Equals("Proje", StringComparison.OrdinalIgnoreCase)) return "#EC4899";
        if (c.Equals("Ders", StringComparison.OrdinalIgnoreCase)) return "#3B82F6";
        return GetDefaultColorHex(priority);
    }

    public static int GetDefaultPoints(TaskPriority priority) => priority switch
    {
        TaskPriority.High => 85,
        TaskPriority.Medium => 50,
        TaskPriority.Low => 20,
        _ => 50
    };

    public static string GetDefaultColorHex(TaskPriority priority) => priority switch
    {
        TaskPriority.High => "#EF4444",
        TaskPriority.Medium => "#F59E0B",
        TaskPriority.Low => "#3B82F6",
        _ => "#8B5CF6"
    };

    public static string ResolveTaskColorHex(ScheduledTask task)
    {
        if (task.Kind == EntryKind.Reminder)
        {
            return !string.IsNullOrWhiteSpace(task.ColorHex)
                ? task.ColorHex
                : GetColorForClassification(task.Category, task.Priority);
        }

        if (IsBonusTask(task))
            return BonusEventColorHex;

        return !string.IsNullOrWhiteSpace(task.ColorHex)
            ? task.ColorHex
            : GetDefaultColorHex(task.Priority);
    }

    public static string GetPriorityLabel(TaskPriority priority) => priority switch
    {
        TaskPriority.High => "Yüksek",
        TaskPriority.Medium => "Orta",
        TaskPriority.Low => "Düşük",
        _ => "Orta"
    };

    public static int XpForNextLevel(int currentLevel)
    {
        int lvl = Math.Max(1, currentLevel);
        return 150 + (lvl - 1) * 50;
    }

    public static (string Title, string Badge) GetRankForLevel(int level) => level switch
    {
        <= 2 => ("Çaylak", "🌱"),
        <= 5 => ("Gezgin", "🧭"),
        <= 9 => ("Savaşçı", "⚔️"),
        <= 14 => ("Şövalye", "🛡️"),
        <= 19 => ("Usta", "🔥"),
        <= 29 => ("Kahraman", "👑"),
        <= 44 => ("Efsane", "⚡"),
        _ => ("Ölümsüz", "✨")
    };

    public static RpgProfile CalculateProfile(AppData data, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);

        int taskXp = data.Tasks
            .Where(t => t.Kind != EntryKind.Reminder && t.IsCompleted)
            .Sum(t => ClampPoints(t.Points));

        int habitXp = data.HabitCompletionsByDate
            .Values
            .SelectMany(dict => dict.Values)
            .Sum(p => Math.Max(0, p));

        int roadmapXp = data.RoadmapTabs
            .SelectMany(tab => tab.Items)
            .Where(item => item.Status == CheckStatus.Done)
            .Sum(item => ClampPoints(item.Points));

        int totalXp = taskXp + habitXp + roadmapXp;

        int level = 1;
        int remaining = totalXp;
        while (remaining >= XpForNextLevel(level))
        {
            remaining -= XpForNextLevel(level);
            level++;
        }

        int xpRequired = XpForNextLevel(level);
        double progressPct = xpRequired > 0 ? Math.Round(remaining * 100.0 / xpRequired, 1) : 0;
        var (title, badge) = GetRankForLevel(level);

        var (currentStreak, bestStreak) = CalculateOverallStreaks(data, today);

        return new RpgProfile(
            TotalXp: totalXp,
            Level: level,
            RankTitle: title,
            RankBadge: badge,
            XpIntoCurrentLevel: remaining,
            XpRequiredForNextLevel: xpRequired,
            LevelProgressPercent: progressPct,
            CurrentOverallStreak: currentStreak,
            BestOverallStreak: bestStreak
        );
    }

    public static DaySummary CalculateDaySummary(AppData data, DateOnly date, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        string dateKey = ToDateKey(date);

        var dayTasks = data.Tasks
            .Where(t => t.DateKey == dateKey && t.Kind != EntryKind.Reminder)
            .ToList();

        // Mandatory tasks always enter denominator.
        // Reminders (Kind == Reminder) are completely excluded from XP, PlannedPoints, and TotalCount.
        // Optional Bonus Events (Kind == BonusEvent / IsOptionalBonus):
        //   - When NOT completed: excluded from PlannedPoints & TotalCount
        //   - When completed: adds Bonus XP to EarnedPoints
        int earnedTaskPts = dayTasks.Where(t => t.IsCompleted).Sum(t => ClampPoints(t.Points));
        var mandatoryTasks = dayTasks.Where(t => !IsBonusTask(t)).ToList();
        int plannedTaskPts = mandatoryTasks.Sum(t => ClampPoints(t.Points));
        int completedMandatoryCount = mandatoryTasks.Count(t => t.IsCompleted);
        int completedBonusCount = dayTasks.Count(t => IsBonusTask(t) && t.IsCompleted);

        data.HabitCompletionsByDate.TryGetValue(dateKey, out var completedHabits);
        completedHabits ??= [];

        int earnedHabitPts = completedHabits.Values.Sum(p => Math.Max(0, p));
        int completedHabitCount = completedHabits.Count;

        // Only habits that are actually due on `date` enter that day's planned denominator
        var applicableHabits = data.Habits.Where(h =>
            !h.IsArchived && h.IsDueOn(date)
        ).ToList();

        int plannedHabitPts = 0;
        int totalHabitCount = 0;
        var countedIds = new HashSet<string>();

        foreach (var habit in applicableHabits)
        {
            countedIds.Add(habit.Id);
            totalHabitCount++;
            plannedHabitPts += completedHabits.TryGetValue(habit.Id, out int snapPts)
                ? snapPts
                : ClampPoints(habit.Points);
        }

        foreach (var kvp in completedHabits)
        {
            if (countedIds.Add(kvp.Key))
            {
                totalHabitCount++;
                plannedHabitPts += kvp.Value;
            }
        }

        int earned = earnedTaskPts + earnedHabitPts;
        int planned = plannedTaskPts + plannedHabitPts;
        int completedCount = completedMandatoryCount + completedBonusCount + completedHabitCount;
        int totalCount = mandatoryTasks.Count + totalHabitCount;

        int percent = planned > 0
            ? Math.Clamp((int)Math.Round(earned * 100.0 / planned), 0, 100)
            : earned > 0 ? 100 : 0;

        int heatLevel = earned <= 0
            ? 0
            : percent switch
            {
                >= 100 => 4,
                >= 70 => 3,
                >= 40 => 2,
                _ => 1
            };

        return new DaySummary(
            Date: date,
            EarnedPoints: earned,
            PlannedPoints: planned,
            CompletedCount: completedCount,
            TotalCount: totalCount,
            CompletionPercent: percent,
            HeatLevel: heatLevel
        );
    }

    public static (int CurrentStreak, int BestStreak) CalculateOverallStreaks(AppData data, DateOnly today)
    {
        var activeDates = new HashSet<DateOnly>();

        foreach (var task in data.Tasks.Where(t => t.Kind != EntryKind.Reminder && t.IsCompleted && t.Points > 0))
            activeDates.Add(ParseDateKey(task.DateKey));

        foreach (var (dateKey, habitMap) in data.HabitCompletionsByDate)
            if (habitMap.Values.Any(v => v > 0))
                activeDates.Add(ParseDateKey(dateKey));

        if (activeDates.Count == 0)
            return (0, 0);

        int current = 0;
        DateOnly cursor = activeDates.Contains(today) ? today : today.AddDays(-1);
        while (activeDates.Contains(cursor))
        {
            current++;
            cursor = cursor.AddDays(-1);
        }

        var sorted = activeDates.OrderBy(d => d).ToList();
        int best = 1;
        int run = 1;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == sorted[i - 1].AddDays(1))
            {
                run++;
                if (run > best) best = run;
            }
            else
            {
                run = 1;
            }
        }

        return (current, Math.Max(best, current));
    }

    /// <summary>
    /// Recurrence-aware habit streak:
    /// - Rest days (IsDueOn == false) are skipped and NEVER break the streak.
    /// - If today is due and not yet completed, the streak up through the previous due day stays alive.
    /// - Streak resets only when a past due day (date &lt; today) was missed.
    /// </summary>
    public static int GetHabitStreak(AppData data, string habitId, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var habit = data.Habits.FirstOrDefault(h => h.Id == habitId);

        bool IsDoneOn(DateOnly d)
        {
            string key = ToDateKey(d);
            return data.HabitCompletionsByDate.TryGetValue(key, out var map) && map.ContainsKey(habitId);
        }

        // Legacy fallback if habit record was removed
        if (habit == null)
        {
            DateOnly fallbackCursor = IsDoneOn(today) ? today : today.AddDays(-1);
            int fallbackStreak = 0;
            while (IsDoneOn(fallbackCursor))
            {
                fallbackStreak++;
                fallbackCursor = fallbackCursor.AddDays(-1);
            }
            return fallbackStreak;
        }

        DateOnly startDate = habit.GetEffectiveStartDate();
        DateOnly earliestScan = today.AddDays(-3650);
        DateOnly floorDate = startDate > earliestScan ? startDate : earliestScan;

        int streak = 0;
        for (DateOnly cursor = today; cursor >= floorDate; cursor = cursor.AddDays(-1))
        {
            if (!habit.IsDueOn(cursor))
            {
                // Rest day — skip without breaking streak!
                // (If user somehow completed on a non-due day, still don't break.)
                continue;
            }

            if (IsDoneOn(cursor))
            {
                streak++;
            }
            else if (cursor == today)
            {
                // Today is still in progress; keep previous consecutive due days intact
                continue;
            }
            else
            {
                // A past due day was missed -> streak breaks here
                break;
            }
        }

        return streak;
    }

    public static (int MonthXp, int MonthCompletedTasks) CalculateMonthStats(AppData data, int year, int month)
    {
        string prefix = $"{year:D4}-{month:D2}-";

        int taskXp = 0;
        int completedCount = 0;

        foreach (var t in data.Tasks)
        {
            if (t.Kind != EntryKind.Reminder && t.IsCompleted && t.DateKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                taskXp += ClampPoints(t.Points);
                completedCount++;
            }
        }

        int habitXp = 0;
        foreach (var (dateKey, map) in data.HabitCompletionsByDate)
        {
            if (dateKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                habitXp += map.Values.Sum(v => Math.Max(0, v));
                completedCount += map.Count;
            }
        }

        return (taskXp + habitXp, completedCount);
    }

    public static EntryKind ResolvePendingMailKind(PendingMailItem item)
    {
        if (item.Kind == EntryKind.Reminder) return EntryKind.Reminder;
        if (item.Kind == EntryKind.BonusEvent || item.IsOptionalBonus || IsBonusEventCategory(item.Classification))
            return EntryKind.BonusEvent;

        string cls = item.Classification?.Trim() ?? string.Empty;
        if (cls.Equals("Sınav", StringComparison.OrdinalIgnoreCase) || cls.Equals("Sinav", StringComparison.OrdinalIgnoreCase))
            return EntryKind.Reminder;

        return EntryKind.Task;
    }

    public static bool IsPendingMailEvent(PendingMailItem item)
    {
        var kind = ResolvePendingMailKind(item);
        return kind == EntryKind.Reminder || kind == EntryKind.BonusEvent;
    }

    public static ScheduledTask CreateTaskFromPendingMail(PendingMailItem item)
    {
        EntryKind resolvedKind = ResolvePendingMailKind(item);
        string? startTime = NormalizeTimeString(item.StartTime);
        string? endTime = NormalizeTimeString(item.EndTime);
        string? location = string.IsNullOrWhiteSpace(item.Location) ? null : item.Location.Trim();

        string baseDesc = !string.IsNullOrWhiteSpace(item.Description)
            ? item.Description.Trim()
            : (string.IsNullOrWhiteSpace(item.Summary) ? string.Empty : item.Summary.Trim());

        // Ensure time & location are also preserved in Description details when present
        string timeRange = FormatTimeRange(startTime, endTime);
        var scheduleBits = new List<string>();
        if (!string.IsNullOrEmpty(timeRange) && !baseDesc.Contains(timeRange, StringComparison.OrdinalIgnoreCase))
            scheduleBits.Add($"Saat: {timeRange}");
        if (!string.IsNullOrEmpty(location) && !baseDesc.Contains(location, StringComparison.OrdinalIgnoreCase))
            scheduleBits.Add($"Yer: {location}");

        string? finalDesc = scheduleBits.Count > 0
            ? (string.IsNullOrEmpty(baseDesc)
                ? string.Join(" · ", scheduleBits)
                : $"{string.Join(" · ", scheduleBits)}\n{baseDesc}")
            : (string.IsNullOrEmpty(baseDesc) ? null : baseDesc);

        var task = new ScheduledTask
        {
            DateKey = item.DateKey,
            Title = item.Title,
            Category = item.Classification,
            ColorHex = item.ColorHex,
            Priority = item.Priority,
            Points = resolvedKind == EntryKind.Reminder ? 0 : ClampPoints(item.SuggestedXp),
            IsCompleted = false,
            Kind = resolvedKind,
            IsOptionalBonus = resolvedKind == EntryKind.BonusEvent,
            Source = "OutlookAI",
            ExternalMessageId = item.ExternalMessageId,
            Summary = item.Summary,
            StartTime = startTime,
            EndTime = endTime,
            Location = location,
            Description = finalDesc
        };
        ApplyEntryKindRule(task);
        return task;
    }

    public static List<RoadmapItem> ParseKeepLines(string rawText, string defaultCategory, string colorHex, int defaultPoints)
    {
        var result = new List<RoadmapItem>();
        if (string.IsNullOrWhiteSpace(rawText)) return result;

        int pts = ClampPoints(defaultPoints);
        string[] lines = rawText.Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries);

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;

            var status = CheckStatus.Pending;

            string[] donePrefixes = ["- [x]", "- [X]", "[x]", "[X]", "☑", "✓", "✅"];
            string[] todoPrefixes = ["- [ ]", "[ ]", "☐"];

            string? matchedDone = donePrefixes.FirstOrDefault(p => line.StartsWith(p, StringComparison.Ordinal));
            string? matchedTodo = matchedDone == null
                ? todoPrefixes.FirstOrDefault(p => line.StartsWith(p, StringComparison.Ordinal))
                : null;

            if (matchedDone != null)
            {
                status = CheckStatus.Done;
                line = line[matchedDone.Length..].Trim();
            }
            else if (matchedTodo != null)
            {
                line = line[matchedTodo.Length..].Trim();
            }
            else
            {
                line = line.TrimStart('-', '*', '•', '◦', '▪', '–', '—').Trim();
                int dotIdx = line.IndexOf('.');
                if (dotIdx > 0 && dotIdx <= 3 && int.TryParse(line[..dotIdx], out _))
                    line = line[(dotIdx + 1)..].Trim();
                else
                {
                    int parenIdx = line.IndexOf(')');
                    if (parenIdx > 0 && parenIdx <= 3 && int.TryParse(line[..parenIdx], out _))
                        line = line[(parenIdx + 1)..].Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            string cat = defaultCategory.Trim();
            if (line.StartsWith('[') && line.IndexOf(']') is int closeIdx && closeIdx > 1 && closeIdx < 24)
            {
                cat = line[1..closeIdx].Trim();
                line = line[(closeIdx + 1)..].Trim();
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            result.Add(new RoadmapItem
            {
                Title = line,
                Category = cat,
                ColorHex = string.IsNullOrWhiteSpace(colorHex) ? "#8B5CF6" : colorHex,
                Points = pts,
                Status = status,
                CompletedAt = status == CheckStatus.Done ? DateTime.Now : null
            });
        }

        return result;
    }

    /// <summary>
    /// Generates a clean Gmail filter expression ("to:EMAIL OR from:DOMAIN") for Setup Wizard Step 3.
    /// </summary>
    public static string BuildGmailFilterQuery(string? schoolEmail)
    {
        string trimmed = schoolEmail?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
            return "from:edu.tr";

        int at = trimmed.IndexOf('@');
        if (at > 0 && at < trimmed.Length - 1)
        {
            string domain = trimmed[(at + 1)..].Trim();
            return $"to:{trimmed} OR from:{domain}";
        }

        return $"from:{trimmed}";
    }

    /// <summary>
    /// Computes Profile analytics: weekly/monthly completions, 16-week GitHub-style heatmap,
    /// category distribution, habit consistency report, and unlocked achievements.
    /// </summary>
    public static ProfileAnalytics CalculateProfileAnalytics(AppData data, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var profile = CalculateProfile(data, today);

        // Monday-based current week window
        int daysFromMonday = ((int)today.DayOfWeek + 6) % 7;
        DateOnly weekStart = today.AddDays(-daysFromMonday);
        DateOnly monthStart = new(today.Year, today.Month, 1);

        int weekCompleted = 0;
        int monthCompleted = 0;

        foreach (var t in data.Tasks)
        {
            if (t.Kind == EntryKind.Reminder || !t.IsCompleted) continue;
            DateOnly d = ParseDateKey(t.DateKey);
            if (d >= weekStart && d <= today) weekCompleted++;
            if (d >= monthStart && d <= today) monthCompleted++;
        }

        foreach (var (dateKey, doneMap) in data.HabitCompletionsByDate)
        {
            if (doneMap.Count == 0) continue;
            DateOnly d = ParseDateKey(dateKey);
            if (d >= weekStart && d <= today) weekCompleted += doneMap.Count;
            if (d >= monthStart && d <= today) monthCompleted += doneMap.Count;
        }

        int totalCompletedTasks = data.Tasks.Count(t => t.Kind != EntryKind.Reminder && t.IsCompleted);
        int totalBonusCompleted = data.Tasks.Count(t => IsBonusTask(t) && t.IsCompleted);
        int totalRoadmapItems = data.RoadmapTabs.Sum(tab => tab.Items.Count);
        int totalRoadmapDone = data.RoadmapTabs.Sum(tab => tab.Items.Count(i => i.Status == CheckStatus.Done));

        // 16-week (112 days) Monday-aligned heatmap ending on the Sunday of the current week
        DateOnly gridEnd = weekStart.AddDays(6);
        DateOnly gridStart = gridEnd.AddDays(-(16 * 7 - 1));
        var heatmapCells = new List<HeatmapCell>(16 * 7);

        int last30SumPct = 0;
        int last30ActiveDays = 0;
        DateOnly last30Start = today.AddDays(-29);

        for (DateOnly d = gridStart; d <= gridEnd; d = d.AddDays(1))
        {
            if (d > today)
            {
                heatmapCells.Add(new HeatmapCell(d, 0, 0, 0, 0, 0));
                continue;
            }

            var summary = CalculateDaySummary(data, d, today);
            heatmapCells.Add(new HeatmapCell(
                Date: d,
                CompletionPercent: summary.CompletionPercent,
                EarnedPoints: summary.EarnedPoints,
                CompletedCount: summary.CompletedCount,
                TotalCount: summary.TotalCount,
                HeatLevel: summary.HeatLevel));

            if (d >= last30Start && summary.TotalCount > 0)
            {
                last30SumPct += summary.CompletionPercent;
                last30ActiveDays++;
            }
        }

        int avg30Pct = last30ActiveDays > 0
            ? (int)Math.Round(last30SumPct * 1.0 / last30ActiveDays)
            : 0;

        // Category / Event distribution
        static string NormalizeBucket(ScheduledTask t)
        {
            if (IsBonusTask(t)) return "Etkinlik (Bonus)";
            string c = t.Category?.Trim() ?? string.Empty;
            if (c.Equals("Sınav", StringComparison.OrdinalIgnoreCase) || c.Equals("Sinav", StringComparison.OrdinalIgnoreCase)) return "Sınav";
            if (c.Equals("Ödev", StringComparison.OrdinalIgnoreCase) || c.Equals("Odev", StringComparison.OrdinalIgnoreCase)) return "Ödev";
            if (c.Equals("Lab", StringComparison.OrdinalIgnoreCase)) return "Lab";
            if (c.Equals("Proje", StringComparison.OrdinalIgnoreCase)) return "Proje";
            if (c.Equals("Ders", StringComparison.OrdinalIgnoreCase)) return "Ders";
            return string.IsNullOrWhiteSpace(c) ? "Genel" : c;
        }

        string[] bucketOrder = ["Sınav", "Ödev", "Lab", "Proje", "Etkinlik (Bonus)", "Ders", "Genel"];
        var grouped = data.Tasks
            .GroupBy(NormalizeBucket, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                string label = g.Key;
                string color = label switch
                {
                    "Sınav" => "#EF4444",
                    "Ödev" => "#F97316",
                    "Lab" => "#8B5CF6",
                    "Proje" => "#EC4899",
                    "Etkinlik (Bonus)" => BonusEventColorHex,
                    "Ders" => "#3B82F6",
                    _ => "#64748B"
                };
                int completed = g.Count(t => t.Kind == EntryKind.Reminder ? ParseDateKey(t.DateKey) <= today : t.IsCompleted);
                return new CategoryStat(label, color, g.Count(), completed);
            })
            .OrderBy(s =>
            {
                int idx = Array.FindIndex(bucketOrder, b => b.Equals(s.Label, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : 99;
            })
            .ThenByDescending(s => s.TotalCount)
            .ToList();

        // Habit consistency report (last 30 days on due dates)
        var habitReports = new List<HabitConsistencyStat>();
        foreach (var h in data.Habits.Where(x => !x.IsArchived))
        {
            int curStreak = GetHabitStreak(data, h.Id, today);
            int bestStreak = CalculateHabitBestStreak(data, h, today);

            int dueCount = 0;
            int doneCount = 0;
            for (DateOnly d = last30Start; d <= today; d = d.AddDays(1))
            {
                if (!h.IsDueOn(d)) continue;
                dueCount++;
                string key = ToDateKey(d);
                if (data.HabitCompletionsByDate.TryGetValue(key, out var map) && map.ContainsKey(h.Id))
                    doneCount++;
            }

            int pct = dueCount > 0 ? (int)Math.Round(doneCount * 100.0 / dueCount) : 0;
            habitReports.Add(new HabitConsistencyStat(
                HabitId: h.Id,
                Title: h.Title,
                RecurrenceLabel: h.GetRecurrenceLabel(),
                CurrentStreak: curStreak,
                BestStreak: bestStreak,
                Last30DoneDays: doneCount,
                Last30DueDays: dueCount,
                ConsistencyPercent: pct));
        }

        // Achievements / Badges
        int maxHabitBest = habitReports.Count > 0 ? habitReports.Max(h => h.BestStreak) : 0;
        double roadmapPct = totalRoadmapItems > 0 ? (totalRoadmapDone * 100.0 / totalRoadmapItems) : 0;

        var badges = new List<AchievementBadge>
        {
            new("🔥", "7 Gün Seri", "Üst üste 7 gün puan kazan", profile.BestOverallStreak >= 7),
            new("⚡", "30 Gün Seri", "Üst üste 30 gün disiplin", profile.BestOverallStreak >= 30),
            new("✓", "İlk 10 Görev", "10 görev tamamla", totalCompletedTasks >= 10),
            new("★", "50 Görev Ustası", "50 görev tamamla", totalCompletedTasks >= 50),
            new("🎯", "İlk Side Quest", "Opsiyonel bonus etkinlik tamamla", totalBonusCompleted >= 1),
            new("🔁", "Alışkanlık Makinesi", "Bir alışkanlıkta 7+ seri yap", maxHabitBest >= 7),
            new("🗺", "Yol Haritası %50", "Yol haritasının yarısını bitir", totalRoadmapItems > 0 && roadmapPct >= 50),
            new("👑", "Seviye 5+", "Lv. 5 ve üstüne ulaş", profile.Level >= 5)
        };

        return new ProfileAnalytics(
            WeekCompletedCount: weekCompleted,
            MonthCompletedCount: monthCompleted,
            TotalCompletedTasks: totalCompletedTasks,
            TotalBonusCompleted: totalBonusCompleted,
            TotalRoadmapDone: totalRoadmapDone,
            TotalRoadmapItems: totalRoadmapItems,
            AverageLast30DaysPercent: avg30Pct,
            CategoryBreakdown: grouped,
            HabitReports: habitReports,
            HeatmapCells: heatmapCells,
            Badges: badges);
    }

    private static int CalculateHabitBestStreak(AppData data, DailyHabit habit, DateOnly today)
    {
        DateOnly start = habit.GetEffectiveStartDate();
        if (start > today) return 0;

        int best = 0;
        int current = 0;
        for (DateOnly d = start; d <= today; d = d.AddDays(1))
        {
            if (!habit.IsDueOn(d)) continue;
            string key = ToDateKey(d);
            bool done = data.HabitCompletionsByDate.TryGetValue(key, out var map) && map.ContainsKey(habit.Id);
            if (done)
            {
                current++;
                if (current > best) best = current;
            }
            else if (d < today)
            {
                current = 0;
            }
        }
        return best;
    }
}
