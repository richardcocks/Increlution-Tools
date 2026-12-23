using System.Text.Json;
using IncrelutionAutomationEditor.Api.Configuration;
using IncrelutionAutomationEditor.Api.DTOs;
using IncrelutionAutomationEditor.Api.Models;

namespace IncrelutionAutomationEditor.Api.Services;

public class LoadoutService
{
    /// <summary>
    /// Validates loadout data from a client. Returns an error message, or null if valid.
    /// IDs missing from our game data are allowed, so exports from a newer game version survive.
    /// </summary>
    public string? ValidateData(LoadoutData data, AppLimits limits)
    {
        foreach (var (actionType, actions) in data)
        {
            if (actionType < 0 || actionType > 2)
                return "Action type must be 0, 1, or 2";

            if (actions == null)
                return $"Action type {actionType} must contain an object";

            foreach (var (actionId, level) in actions)
            {
                if (actionId < 0 || actionId > limits.MaxActionId)
                    return $"Action ID must be between 0 and {limits.MaxActionId}";

                if (level < limits.MinAutomationLevel || level > limits.MaxAutomationLevel)
                    return $"Automation level must be between {limits.MinAutomationLevel} and {limits.MaxAutomationLevel}";
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(data).Length > limits.MaxLoadoutDataSizeBytes
            ? "Loadout data is too large"
            : null;
    }

    /// <summary>
    /// Builds default loadout data based on user's default skill priorities and unlocked chapters.
    /// </summary>
    public Dictionary<string, Dictionary<string, int>> BuildDefaultLoadoutData(
        UserSettings settings,
        IEnumerable<IncrelutionAction> allActions)
    {
        var data = new Dictionary<string, Dictionary<string, int>>();

        if (settings.DefaultSkillPriorities.Count == 0)
            return data;

        // Get unlocked chapters (default to just chapter 0)
        var unlockedChapters = new HashSet<int>(settings.UnlockedChapters.Count > 0
            ? settings.UnlockedChapters
            : new List<int> { 0 });

        // Apply default priorities based on skill and action type, but only for unlocked chapters
        foreach (var action in allActions)
        {
            // Skip actions from locked chapters
            if (!unlockedChapters.Contains(action.Chapter))
                continue;

            var key = $"{action.SkillId}-{action.Type}";
            if (settings.DefaultSkillPriorities.TryGetValue(key, out var priority))
            {
                var typeKey = action.Type.ToString();
                if (!data.ContainsKey(typeKey))
                    data[typeKey] = new Dictionary<string, int>();
                data[typeKey][action.OriginalId.ToString()] = priority;
            }
        }

        return data;
    }
}
