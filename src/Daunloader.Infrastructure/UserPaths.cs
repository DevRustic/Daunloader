// Locates the current profile’s settings, database, plugins, cache and logs.
namespace Daunloader.Infrastructure;

public sealed class UserPaths
{
    public UserPaths(string root) : this(root, false) { }

    private UserPaths(string root, bool review)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        CredentialScope = review ? "Daunloader-Review" : "Daunloader";
    }

    public string Root { get; }
    internal string CredentialScope { get; }
    public string Preferences => Path.Combine(Root, "settings.json");
    public string Database => Path.Combine(Root, "state.db");
    public string Plugins => Path.Combine(Root, "plugins");
    public string Cache => Path.Combine(Root, "cache");
    public string Logs => Path.Combine(Root, "logs");

    public static UserPaths Current(bool review = false)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create);
        if (string.IsNullOrWhiteSpace(local))
        {
            throw new IOException("The local application data folder is unavailable.");
        }

        return new UserPaths(Path.Combine(local, review ? "Daunloader-Review" : "Daunloader"), review);
    }
}
