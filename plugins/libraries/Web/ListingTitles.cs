using System.Net;
using Daunloader.PluginContracts;

namespace Daunloader.Plugins;

public static class ListingTitles
{
    public static string Clean(string title)
    {
        if (title is not { Length: <= 1024 }) throw new PluginFailureException(PluginFailure.InvalidResponse);
        return string.Join(' ', WebUtility.HtmlDecode(title).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
