// Plans plugin installation order and checks dependency versions for conflicts.
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

/// <summary>Build one consent list in dependency order. Optional services are never auto-installed.</summary>
public static class PluginGraph
{
    internal static PluginRelease[] PlanAutomatic(IReadOnlyList<PluginRelease> installed, IReadOnlyList<PluginRelease> catalog)
    {
        var previous = installed.ToDictionary(p => p.Id);
        var eligible = catalog.Where(p => CanAutoUpdate(previous.GetValueOrDefault(p.Id), p)).ToDictionary(p => p.Id);
        PluginRelease[] accepted = [];
        foreach (var candidate in eligible.Values)
        {
            if (accepted.Contains(candidate)) continue;
            try
            {
                var plan = Plan(installed, catalog, [.. accepted, candidate]);
                // Check the entire plan including dependencies pulled in by the planner.
                if (plan.All(p => eligible.ContainsKey(p.Id))) accepted = plan;
            }
            catch (InvalidDataException)
            {
                // Leave a conflicting update for review and continue with independent plugins.
            }
        }
        return accepted;
    }

    // An earlier receipt grants access only to the publisher, sites and services the user reviewed.
    internal static bool CanAutoUpdate(PluginRelease? installed, PluginRelease next)
    {
        if (installed?.Access is not { } previous || next.Access is not { } requested ||
            installed.Id != next.Id || installed.Publisher != next.Publisher ||
            Version.Parse(next.Version) <= Version.Parse(installed.Version)) return false;

        return previous.Service == requested.Service
            && (!requested.Browser || previous.Browser)
            && (!requested.Downloads || previous.Downloads)
            && (!requested.Credentials || previous.Credentials)
            && (!requested.GameMetadata || previous.GameMetadata)
            && requested.Domains.All(host => previous.Domains.Contains(host, StringComparer.OrdinalIgnoreCase))
            && requested.Requires.All(need => previous.Requires.Any(old =>
                old.Id == need.Id && (!old.Optional || need.Optional)));
    }

    public static PluginRelease[] Plan(IReadOnlyList<PluginRelease> installed, IReadOnlyList<PluginRelease> catalog,
        IReadOnlyList<PluginRelease> requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        var available = catalog.ToDictionary(p => p.Id);
        var active = installed.ToDictionary(p => p.Id);
        var changes = requested.ToDictionary(p => p.Id);
        foreach (var release in requested)
        {
            if (available.GetValueOrDefault(release.Id) != release)
                throw new InvalidDataException("The catalog changed. Refresh and try again.");
            active[release.Id] = release;
        }
        var plan = new List<PluginRelease>();
        var seen = new HashSet<string>();
        var visiting = new HashSet<string>();
        foreach (var item in requested) Visit(item);
        foreach (var item in active.Values.ToArray()) Visit(item);
        // A later consumer may have advanced an already visited service.
        foreach (var item in active.Values)
            foreach (var need in item.Access?.Requires ?? [])
                if (!need.Optional && (!active.TryGetValue(need.Id, out var match) || !need.Accepts(match.Version)))
                    throw new InvalidDataException($"The selected version would break {item.DisplayName}.");
        return [.. plan];

        void Visit(PluginRelease item)
        {
            if (seen.Contains(item.Id)) return;
            if (!visiting.Add(item.Id)) throw new InvalidDataException("Circular dependency involving " + item.DisplayName + ".");
            foreach (var need in item.Access?.Requires ?? [])
            {
                var match = active.GetValueOrDefault(need.Id);
                if (match == null && need.Optional) continue;
                if (match == null || !need.Accepts(match.Version))
                {
                    if (!need.Optional && !changes.ContainsKey(need.Id) && available.TryGetValue(need.Id, out var upgrade)
                        && need.Accepts(upgrade.Version) && (match == null || Version.Parse(upgrade.Version) > Version.Parse(match.Version)))
                    {
                        changes.Add(need.Id, upgrade);
                        active[need.Id] = match = upgrade;
                        seen.Remove(need.Id);
                    }
                    else if (need.Optional) continue;
                    else throw new InvalidDataException($"{item.DisplayName} needs a compatible version of {PluginRelease.FriendlyName(need.Id)}.");
                }
                if (match.Access?.Service != true) throw new InvalidDataException($"{match.DisplayName} is not a shared service.");
                Visit(match);
            }
            visiting.Remove(item.Id);
            seen.Add(item.Id);
            if (changes.ContainsKey(item.Id)) plan.Add(item);
        }
    }

    public static bool Needs(PluginRelease release, string id) =>
        release?.Access?.Requires.Any(d => d.Id == id && !d.Optional) == true;

    public static string Permissions(PluginRelease release)
    {
        var access = release?.Access;
        if (access == null) return "Older package";
        List<string> items = [];
        if (access.GameMetadata) items.Add("Game metadata");
        if (access.Browser) items.Add("Browser session");
        if (access.Downloads) items.Add("Suggest downloads");
        if (access.Credentials) items.Add("Own credentials");
        items.AddRange(access.Domains);
        return items.Count == 0 ? "Offline processing" : string.Join(" · ", items);
    }
}
