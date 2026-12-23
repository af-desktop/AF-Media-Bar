// 跨系统/驱动升级的音频端点迁移纯策略；不访问 Core Audio、Dispatcher 或设置存储。
using AFMediaBar.Classes.Models;
using AFMediaBar.Classes.Settings;

namespace AFMediaBar.Classes.Services.Audio;

/// <summary>系统完整枚举（DeviceState.All）中的单个端点摘要。</summary>
internal readonly record struct AudioDeviceSnapshot(string EndpointId, string SystemName);

/// <summary>
/// 音频端点 GUID 变化时的保守自动迁移策略：仅当旧 GUID 已从系统端点列表中彻底消失，
/// 且同方向存在唯一的同名新端点时，才原位迁移黑名单、排序与自定义别名并清理失效重复条目。
/// </summary>
internal static class AudioDeviceMigrationPolicy
{
    public static (AudioDeviceSettings Settings, bool Changed) Reconcile(
        AudioDeviceSettings current,
        AudioDeviceDirection direction,
        IReadOnlyList<AudioDeviceSnapshot> allOsDevices)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(allOsDevices);

        var normalized = current.Normalize();
        var allOsIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, List<AudioDeviceSnapshot>>(StringComparer.OrdinalIgnoreCase);

        foreach (var device in allOsDevices)
        {
            var id = device.EndpointId?.Trim();
            if (string.IsNullOrWhiteSpace(id)) continue;
            allOsIds.Add(id);

            var name = (device.SystemName ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            if (!byName.TryGetValue(name, out var list))
                byName[name] = list = [];
            list.Add(new AudioDeviceSnapshot(id, name));
        }

        // 仅在同方向中系统名唯一的当前端点才具备安全迁移条件，避免误匹配同名双设备。
        var uniqueDevices = byName
            .Where(pair => pair.Value.Count == 1)
            .Select(pair => pair.Value[0])
            .ToArray();

        if (uniqueDevices.Length == 0)
            return (normalized, false);

        var preferences = normalized.Preferences.ToList();
        var blacklist = (direction == AudioDeviceDirection.Output
            ? normalized.OutputBlacklist
            : normalized.InputBlacklist).ToList();
        var changed = false;

        foreach (var target in uniqueDevices)
        {
            var newId = target.EndpointId;
            var name = target.SystemName;

            var hasNewPref = preferences.Any(entry =>
                entry.Direction == direction &&
                string.Equals(entry.EndpointId, newId, StringComparison.OrdinalIgnoreCase));
            var hasNewBlacklist = blacklist.Any(entry =>
                string.Equals(entry.EndpointId, newId, StringComparison.OrdinalIgnoreCase));

            var defunctPrefIndices = new List<int>();
            for (var i = 0; i < preferences.Count; i++)
            {
                var entry = preferences[i];
                if (entry.Direction == direction &&
                    !allOsIds.Contains(entry.EndpointId) &&
                    string.Equals((entry.LastKnownName ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    defunctPrefIndices.Add(i);
                }
            }

            var defunctBlacklistIndices = new List<int>();
            for (var i = 0; i < blacklist.Count; i++)
            {
                var entry = blacklist[i];
                if (!allOsIds.Contains(entry.EndpointId) &&
                    string.Equals((entry.DisplayName ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    defunctBlacklistIndices.Add(i);
                }
            }

            if (defunctPrefIndices.Count == 0 && defunctBlacklistIndices.Count == 0)
                continue;

            var inheritedAlias = defunctPrefIndices
                .Select(index => (preferences[index].Alias ?? string.Empty).Trim())
                .LastOrDefault(alias => alias.Length > 0) ?? string.Empty;

            if (!hasNewPref && !hasNewBlacklist)
            {
                // 场景 A：全新 GUID（刚完成系统升级或驱动重装），原位迁移黑名单、排序与别名。
                if (defunctBlacklistIndices.Count > 0)
                {
                    blacklist[defunctBlacklistIndices[0]] = new AudioDeviceExclusion(newId, name);
                    for (var i = defunctBlacklistIndices.Count - 1; i >= 1; i--)
                        blacklist.RemoveAt(defunctBlacklistIndices[i]);
                    changed = true;
                }

                if (defunctPrefIndices.Count > 0)
                {
                    preferences[defunctPrefIndices[0]] = new AudioDevicePreference(direction, newId, name) { Alias = inheritedAlias };
                    for (var i = defunctPrefIndices.Count - 1; i >= 1; i--)
                        preferences.RemoveAt(defunctPrefIndices[i]);
                    changed = true;
                }
            }
            else if (hasNewBlacklist)
            {
                // 场景 B：新 GUID 已在黑名单中（例如用户升级后已手动重新禁用），清理同源失效旧条目并按需补齐别名。
                if (defunctBlacklistIndices.Count > 0)
                {
                    for (var i = defunctBlacklistIndices.Count - 1; i >= 0; i--)
                        blacklist.RemoveAt(defunctBlacklistIndices[i]);
                    changed = true;
                }

                if (defunctPrefIndices.Count > 0)
                {
                    changed |= MergePreferencesIntoExisting(preferences, direction, newId, name, defunctPrefIndices, inheritedAlias);
                }
            }
            else
            {
                // 场景 C：新 GUID 已在 Preferences 中但不在黑名单中，不自动拉黑以免覆盖用户的显式放行，也不删除失效黑名单记录。
                if (defunctPrefIndices.Count > 0)
                {
                    changed |= MergePreferencesIntoExisting(preferences, direction, newId, name, defunctPrefIndices, inheritedAlias);
                }
            }
        }

        if (!changed)
            return (normalized, false);

        var updated = direction == AudioDeviceDirection.Output
            ? normalized with { Preferences = preferences.ToArray(), OutputBlacklist = blacklist.ToArray() }
            : normalized with { Preferences = preferences.ToArray(), InputBlacklist = blacklist.ToArray() };

        return (updated.Normalize(), true);
    }

    private static bool MergePreferencesIntoExisting(
        List<AudioDevicePreference> preferences,
        AudioDeviceDirection direction,
        string newId,
        string name,
        List<int> defunctPrefIndices,
        string inheritedAlias)
    {
        var changed = false;
        var existingIndex = preferences.FindIndex(entry =>
            entry.Direction == direction &&
            string.Equals(entry.EndpointId, newId, StringComparison.OrdinalIgnoreCase));

        if (existingIndex >= 0 &&
            string.IsNullOrWhiteSpace(preferences[existingIndex].Alias) &&
            inheritedAlias.Length > 0)
        {
            preferences[existingIndex] = preferences[existingIndex] with
            {
                LastKnownName = name,
                Alias = inheritedAlias
            };
            changed = true;
        }
        else if (existingIndex < 0)
        {
            preferences[defunctPrefIndices[0]] = new AudioDevicePreference(direction, newId, name) { Alias = inheritedAlias };
            for (var i = defunctPrefIndices.Count - 1; i >= 1; i--)
                preferences.RemoveAt(defunctPrefIndices[i]);
            return true;
        }

        for (var i = defunctPrefIndices.Count - 1; i >= 0; i--)
        {
            preferences.RemoveAt(defunctPrefIndices[i]);
            changed = true;
        }

        return changed;
    }
}
