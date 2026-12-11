using System.Text.Json;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

public partial class ConfigService
{
    public const string NotificationShowPrefix = "notification_event_show_";
    public const string NotificationUnreadPrefix = "notification_event_unread_";
    public const string EmailEventPrefix = "email_event_";
    public const string PersonalEmailEventPrefix = "my_email_event_";

    public static bool IsLocalNotificationSetting(string key) =>
        key.StartsWith(NotificationShowPrefix, StringComparison.Ordinal) ||
        key.StartsWith(NotificationUnreadPrefix, StringComparison.Ordinal) ||
        key.StartsWith(PersonalEmailEventPrefix, StringComparison.Ordinal);

    private HashSet<NotificationCategory> LegacyNotificationSet(string key)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(Get(key)) ?? [])
                .Select(s => Enum.TryParse<NotificationCategory>(s, true, out var c) ? (NotificationCategory?)c : null)
                .Where(c => c.HasValue).Select(c => c!.Value).ToHashSet();
        }
        catch (JsonException) { return []; }
    }

    // Per-key migration, no global marker: interrupted runs and newly introduced events are safe.
    // Both true and false are real records; sync never has to propagate a deleted setting.
    private bool EventPreference(string prefix, NotificationCategory category, Func<bool> legacyDefault)
    {
        var key = prefix + category;
        if (bool.TryParse(Get(key), out var enabled)) return enabled;
        enabled = legacyDefault();
        Set(key, enabled ? "true" : "false");
        return enabled;
    }

    private void SetEventPreference(string prefix, NotificationCategory category, bool enabled)
    {
        var events = NotificationCategoryInfo.Expand(category).Append(category).Distinct();
        foreach (var item in events)
            Set(prefix + item, enabled ? "true" : "false");
    }

    private bool LegacyEmailAllows(IEnumerable<string> allowed, NotificationCategory category)
    {
        var values = allowed.ToArray();
        return values.Length == 0 || values.Any(c => NotificationCategoryInfo.Matches(c, category.ToString()));
    }

    public bool IsEmailEventEnabled(NotificationCategory category) =>
        EventPreference(EmailEventPrefix, category, () => LegacyEmailAllows(EmailCategories(), category));

    public void SetEmailEventEnabled(NotificationCategory category, bool enabled) =>
        SetEventPreference(EmailEventPrefix, category, enabled);

    public bool IsPersonalEmailEventEnabled(NotificationCategory category) =>
        EventPreference(PersonalEmailEventPrefix, category, () => LegacyEmailAllows(MyEmailCategories(), category));

    public void SetPersonalEmailEventEnabled(NotificationCategory category, bool enabled) =>
        SetEventPreference(PersonalEmailEventPrefix, category, enabled);

    public bool PersonalEmailAllows(string recipient, string category)
    {
        if (!string.Equals(MyEmail(), recipient, StringComparison.OrdinalIgnoreCase)) return true;
        return Enum.TryParse<NotificationCategory>(category, true, out var parsed)
            ? IsPersonalEmailEventEnabled(parsed)
            : LegacyEmailAllows(MyEmailCategories(), NotificationCategory.General);
    }

    public void MigrateNotificationEventPreferences()
    {
        foreach (var (category, _) in NotificationCategoryInfo.All)
        {
            _ = IsNotificationCategoryEnabled(category);
            _ = IsNotificationCategoryCountedUnread(category);
            _ = IsEmailEventEnabled(category);
            _ = IsPersonalEmailEventEnabled(category);
        }
    }
}
