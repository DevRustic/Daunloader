// A local review represents one exact set of files. Only an explicit reload reads the source again.
namespace Daunloader.Infrastructure;

internal sealed class LocalPluginReview
{
    internal LocalPluginReview(string path, bool isFolder, PluginPackage package)
    {
        var manifest = Manifest = PluginLoader.Validate(package);
        if (manifest.Access == null) throw new InvalidDataException("Choose an API 5 or newer provider or service.");
        if (manifest.Id.Length > 120 || !SignedChannel.Identifier().IsMatch(manifest.Id) ||
            manifest.Publisher.Length > 120 || manifest.Publisher.Any(char.IsControl))
            throw new InvalidDataException("Invalid local plugin ID or publisher.");
        Path = path;
        IsFolder = isFolder;
        Package = package;
        var history = manifest.Changelog is { Length: > 0 } changes
            ? string.Join("\n\n", changes.Where(c => c != null).Select(c => $"v{c.Version}\n{c.Changes}")) : null;
        Release = new(manifest.Id, manifest.Publisher, manifest.Version, manifest.ApiVersion,
            isFolder ? "Local folder" : "Local ZIP", "No changes were recorded for this version.", package.Fingerprint,
            Name: PluginRelease.FriendlyName(manifest.Id) + " (local)", Help: manifest.Help,
            Description: manifest.Description, Access: manifest.Access, Changelog: history);
    }

    internal string Path { get; }
    internal bool IsFolder { get; }
    internal PluginPackage Package { get; }
    internal PluginLoader.Manifest Manifest { get; }
    internal PluginRelease Release { get; }

    internal static LocalPluginReview Read(string path, bool isFolder)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        var package = isFolder ? PluginPackage.FromFolder(fullPath)
            : PluginPackage.FromArchive(SignedChannel.ReadLimited(fullPath, PluginPackage.Limit));
        return new(fullPath, isFolder, package);
    }
}
