using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Domain;

public static class WhatsNewNotificationAction
{
    /// <summary>Разрешает метку только по постоянному журналу, без сети и объектов интерфейса.</summary>
    public static AppChangelogEntry? Resolve(string? actionTag, IEnumerable<AppChangelogEntry> history)
    {
        if (actionTag is null) return null;
        var match = Regex.Match(actionTag, @"\Awhatsnew:(?<version>[0-9]+(?:\.[0-9]+){1,3})\z");
        if (!match.Success) return null;
        return history.FirstOrDefault(e => e.Version == match.Groups["version"].Value
            && !string.IsNullOrWhiteSpace(e.Notes));
    }
}
