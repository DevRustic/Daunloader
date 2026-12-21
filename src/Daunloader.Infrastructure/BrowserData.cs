// Only the embedded views own these two directories. Updates share the cache root.
namespace Daunloader.Infrastructure;

public static class BrowserData
{
    public static bool Clear(UserPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            var cache = new DirectoryInfo(paths.Cache);
            if (cache.LinkTarget != null) return false;
            if (!cache.Exists) return true;
            foreach (var name in new[] { "Browser", "SiteVerification" })
            {
                var directory = new DirectoryInfo(Path.Combine(cache.FullName, name));
                if (directory.LinkTarget != null) return false;
                if (directory.Exists) directory.Delete(true);
            }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static async Task<bool> ClearAfterCloseAsync(UserPaths paths)
    {
        // WebView can release file locks shortly after the controller has closed.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (Clear(paths)) return true;
            await Task.Delay(100 << attempt).ConfigureAwait(false);
        }
        return Clear(paths);
    }
}
