namespace Eslee.OneKey.Core;

public static class LaunchChoices
{
    public static AutomationSettings Resolve(
        AutomationSettings rule,
        IReadOnlyList<LaunchChoice> choices,
        string? selectedId)
    {
        if (!rule.UseLaunchChoices || selectedId is null ||
            choices.FirstOrDefault(choice => choice?.Id == selectedId) is not { } selected)
        {
            return rule;
        }

        return rule with
        {
            LaunchArguments = selected.Arguments ?? string.Empty,
            WatchProcessName = string.IsNullOrEmpty(selected.WatchProcessName)
                ? rule.WatchProcessName
                : selected.WatchProcessName,
        };
    }
}
