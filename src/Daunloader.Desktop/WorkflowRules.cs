// Checks the shape of a plugin step before building any controls or offering actions.
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

internal static class WorkflowRules
{
    internal const int MaxSteps = 12;

    internal static bool Key(string? key) => key is { Length: > 0 and <= 80 } &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal static bool Accepts(WorkflowStep? step, IDownloadSource source)
    {
        if (step == null || !Label(step.Title, 120) || step.State is { Length: > 8192 } ||
            step.Instructions is { Length: > 2000 } || step.Instructions?.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) == true ||
            step.Actions is not { Count: <= 20 } || step.Fields is not { Count: <= 32 } || step.Files is not { Count: <= 1000 })
            return false;

        if (step.Files.Count > 0)
            return source is IPackageSource && step.Actions.Count == 0 && step.Fields.Count == 0;
        if (step.Actions.Count == 0 && string.IsNullOrWhiteSpace(step.Instructions)) return false;
        if (step.Fields.Count != 0 && !step.Actions.Any(o => o?.Action == SourceAction.Workflow)) return false;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in step.Fields)
        {
            if (field == null || !Key(field.Key) || !keys.Add(field.Key) || !Label(field.Label, 120) ||
                field.Default is not { Length: <= 1024 } || field.Default.Any(char.IsControl) ||
                field.Kind is not (SettingKind.Text or SettingKind.Number or SettingKind.Toggle or SettingKind.Choice) ||
                field.Kind == SettingKind.Number && field.Minimum > field.Maximum) return false;
            if (field.Kind == SettingKind.Choice && (field.Choices is not { Count: > 0 and <= 100 } ||
                field.Choices.Any(v => !Label(v, 120)) || field.Choices.Distinct().Count() != field.Choices.Count)) return false;
            if (field.Default.Length > 0 && !field.Accepts(field.Default)) return false;
        }

        return step.Actions.All(o => SourceListing.ValidOption(o, source) && o.Action != SourceAction.ImportListing &&
            (step.Fields.Count == 0 || o.Action is SourceAction.Workflow or SourceAction.Page));
    }

    private static bool Label(string? text, int max) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Any(char.IsControl);
}
