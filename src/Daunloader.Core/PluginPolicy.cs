// Checks package approvals and controls when Developer Mode allows manual plugins.
namespace Daunloader.Core;

public interface IDeveloperModeStore
{
    bool DeveloperMode { get; }
    void SaveDeveloperMode(bool enabled);
}

/// <summary>Host policy. Each manual approval applies to one exact, immutable package.</summary>
public sealed class PluginPolicy
{
    private readonly IStateStore state;
    private readonly HashSet<string> approved;

    public PluginPolicy(IStateStore state, IEnumerable<string> reviewedFingerprints)
    {
        ArgumentNullException.ThrowIfNull(state);
        this.state = state;
        approved = new HashSet<string>(reviewedFingerprints, StringComparer.Ordinal);
        DeveloperMode = state is IDeveloperModeStore { DeveloperMode: true };
        if (!DeveloperMode) state.DisableManualPlugins();
    }

    public bool DeveloperMode { get; private set; }

    public void SetDeveloperMode(bool enabled, bool consent)
    {
        if (enabled && !consent)
        {
            throw new UnauthorizedAccessException("Developer Mode requires consent.");
        }

        if (state is IDeveloperModeStore store) store.SaveDeveloperMode(enabled);
        else if (!enabled) state.DisableManualPlugins();
        DeveloperMode = enabled;
    }

    public bool IsApproved(string fingerprint) => approved.Contains(fingerprint);

    public void RequirePermission(string fingerprint, string? confirmedFingerprint)
    {
        if (!IsApproved(fingerprint) && !(DeveloperMode && fingerprint == confirmedFingerprint))
        {
            throw new UnauthorizedAccessException("Package lacks approval.");
        }
    }
}
