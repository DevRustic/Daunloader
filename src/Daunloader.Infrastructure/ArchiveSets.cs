// Groups downloaded archive parts by filename and flags gaps or duplicates.
using System.Globalization;
using System.Text.RegularExpressions;
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public enum ArchiveKind { Zip, SevenZip, Rar, Tar, TarGZip, TarBZip2, TarXz }

public sealed record ArchiveSet(string Folder, ArchiveKind Kind, DownloadJob[] Files, string? Problem)
{
    public string Label => Kind switch
    {
        ArchiveKind.SevenZip => "7z",
        ArchiveKind.TarGZip => "TAR.GZ",
        ArchiveKind.TarBZip2 => "TAR.BZ2",
        ArchiveKind.TarXz => "TAR.XZ",
        _ => Kind.ToString().ToUpperInvariant()
    };
}

public static partial class ArchiveSets
{
    private sealed record Part(DownloadJob Job, string Stem, ArchiveKind Kind, string Style, int Number);

    [GeneratedRegex(@"^(?<stem>.+?)(?:[ ._-]?part(?<rar>[0-9]{1,5})(?: \([0-9]+\))?\.rar|" +
        @"\.(?<split>zip|7z)(?: \([0-9]+\))?\.(?<number>[0-9]{3,5})|\.r(?<old>[0-9]{2})|" +
        @"\.(?<single>tar\.gz|tgz|tar\.bz2|tbz2?|tar\.xz|txz|zip|7z|rar|tar))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilePattern();

    public static bool Recognizes(string name) => FilePattern().IsMatch(name);

    // Only look at jobs the user added. Never enumerate siblings or group by a remote URL.
    public static ArchiveSet[] Plan(IEnumerable<DownloadJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.Where(j => !j.ArchiveRemoved).Select(Parse).OfType<Part>()
            .GroupBy(p => (p.Job.PackageId, Path.GetDirectoryName(p.Job.FilePath), p.Kind, p.Style, p.Stem.ToUpperInvariant()))
            .Select(group =>
            {
                var parts = group.OrderBy(p => p.Number).ToArray();
                return new ArchiveSet(parts[0].Stem, parts[0].Kind, parts.Select(p => p.Job).ToArray(), Check(parts));
            }).ToArray();
    }

    private static Part? Parse(DownloadJob job)
    {
        var match = FilePattern().Match(job.Name);
        if (!match.Success)
        {
            return null;
        }

        var stem = match.Groups["stem"].Value;
        int Index(string key) => int.Parse(match.Groups[key].Value, CultureInfo.InvariantCulture);
        if (match.Groups["rar"].Success)
        {
            return new(job, stem, ArchiveKind.Rar, "part", Index("rar"));
        }

        if (match.Groups["old"].Success)
        {
            return new(job, stem, ArchiveKind.Rar, "rar", Index("old") + 2);
        }

        if (match.Groups["number"].Success)
        {
            var format = match.Groups["split"].Value.Equals("zip", StringComparison.OrdinalIgnoreCase)
                ? ArchiveKind.Zip : ArchiveKind.SevenZip;
            return new(job, stem, format, "split", Index("number"));
        }

        var kind = match.Groups["single"].Value.ToUpperInvariant() switch
        {
            "ZIP" => ArchiveKind.Zip,
            "RAR" => ArchiveKind.Rar,
            "7Z" => ArchiveKind.SevenZip,
            "TAR" => ArchiveKind.Tar,
            "TGZ" or "TAR.GZ" => ArchiveKind.TarGZip,
            "TBZ" or "TBZ2" or "TAR.BZ2" => ArchiveKind.TarBZip2,
            _ => ArchiveKind.TarXz
        };
        return new(job, stem, kind, kind == ArchiveKind.Rar ? "rar" : "single", 1);
    }

    private static string? Check(Part[] parts)
    {
        if (parts.Length > 100)
        {
            return "Too many parts";
        }

        if (!ArchiveExtractor.SafeSegment(parts[0].Stem))
        {
            return "Unsafe folder name";
        }

        var duplicate = parts.GroupBy(p => p.Number).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
        {
            return $"Duplicate part {duplicate.Key}";
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Number != i + 1)
            {
                return part.Number == 0 ? "Invalid part 0" : $"Missing part {i + 1}";
            }

            var file = part.Job;
            if (file.State != JobState.Completed || file.Condition != FileCondition.Original)
            {
                return parts.Length == 1 ? file.Status : $"Part {part.Number} · {file.Status}";
            }

            if ((parts.Length > 1 || part.Style is "split" or "part") && file.Sha256 == null)
            {
                return $"Unverified part {part.Number}";
            }
        }

        return parts.Length == 1 && parts[0].Style == "split" ? "Missing part 2" : null;
    }
}
