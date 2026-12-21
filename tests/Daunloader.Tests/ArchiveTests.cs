using System.Formats.Tar;
using System.Security.Cryptography;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class ArchiveTests : IDisposable
{
    private readonly TestDirectory temp = new();
    private string Root => temp.Paths.Root;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Tiny, independently generated archives containing just note.txt ("hello!").
    // ZIP/7z from 7-Zip, stored RAR5 blocks, and Python's USTAR writer.
    private static byte[] Fixture(string name) => Convert.FromBase64String(name switch
    {
        "aes.zip" => "UEsDBDMAAQBjAO+1k10AAAAAIgAAAAYAAAAIAAsAbm90ZS50eHQBmQcAAgBBRQMAAAwltWrktDvuBsqat+Nvw97l1ELmAcfWUdyAP0bZvnaT8xhQSwECPwAzAAEAYwDvtZNdAAAAACIAAAAGAAAACAAvAAAAAAAAACAAAAAAAAAAbm90ZS50eHQKACAAAAAAAAEAGADyhMk3PZDdAQAAAAAAAAAAAAAAAAAAAAABmQcAAgBBRQMAAFBLBQYAAAAAAQABAGUAAABTAAAAAAA=",
        "book.part01.rar" => "UmFyIRoHAQBTKjRFAwEAAXnHqaQVAhIDBAYgG/EL5QAACG5vdGUudHh0aGVsi0dRJgMFBAE=",
        "book.part02.rar" => "UmFyIRoHAQDtVTTXBAEAAwHSxwsoFQIKAwQGIGDJhpoAAAhub3RlLnR4dGxvIR13VlEDBQQA",
        "classic.zip" => "UEsDBBQAAQAAAO+1k11gyYaaEgAAAAYAAAAIAAAAbm90ZS50eHT2mebGxKoDPSRa2hAUwXIuARtQSwECPwAUAAEAAADvtZNdYMmGmhIAAAAGAAAACAAkAAAAAAAAACAAAAAAAAAAbm90ZS50eHQKACAAAAAAAAEAGADyhMk3PZDdAQAAAAAAAAAAAAAAAAAAAABQSwUGAAAAAAEAAQBaAAAAOAAAAAAA",
        "hidden.7z" => "N3q8ryccAASQCZCBgAAAAAAAAAAuAAAAAAAAAIw+UeeMZlLjT/kquvTRSC0AUfr0tADiTEHa03jF4iSgXNp1nHvTeYX8OZ/IiuDFi3gWuSr8d/Zub45mOv+PkgSNlwSRA1IhAcMC83fC468rn8J/D3emcm/0BEDkjOU5hCRmg2HPMIU9SsCfF+M6J9EAYN7ajCHRTtZzZ9svMg+3EDSXZxcGEAEJcAAHCwEAASQG8QcBElMPr3i5lvPP/KBjPlMgXBwI1AxqCgE0dbTGAAA=",
        "one.rar" => "UmFyIRoHAQDFGjMyAwEAANqcWosVAgIGBAYgYMmGmgAACG5vdGUudHh0aGVsbG8hHXdWUQMFBAA=",
        "plain.tar.bz2" => "QlpoOTFBWSZTWRfJgYMAAFv7gMmAAARgAcWAAQBiRZ5ACAggAFQ0gJphBptA1BJKNPUNMmgGgfd5FiEGMEIRKrXmccHQIYGKy4pRxOwiqyHLBJflXOUPQaTwas52iHZKdERAfi7kinChIC+TAwY=",
        "plain.tar.gz" => "H4sICOFdJ2sC/3BsYWluLnRhcgDtzTEKg0AQBdA5SnIBs8WynsdCSCEKZgMe3zVVSJ+A5L3mD/8X093mpY5d3Wp8TWpKzq9sPvNY3+6j70vKcUnxA89HHdb2Mv7TfZym5RoAAAAAAAAAAACczA4znJ0gACgAAA==",
        "plain.tar.xz" => "/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4Cf/AGNdABcLykeCHKxbjTf1oZXvrjXT+4GmN24wY0IZdyITyqYfAkNTi7NT6HFdm7Zn7vtbqze0a9K5Qy8NdBwhK5kPG8vZekJ2nNTRz4BSqw36nOZaGhRKtNPA1QfuQtugwKF0dHoOAAAAvR5r89u1RvwAAX+AUAAAAPnUykOxxGf7AgAAAAAEWVo=",
        "private.7z" => "N3q8ryccAASls4nKEAAAAAAAAABqAAAAAAAAAA3/LuDKRgOQ1kbgrScLkYk7qzFRAQQGAAEJEAAHCwEAAiQG8QcBElMPILOTDvaK+yEcfAT5KwubXyEhAQABAAwKBgAICgFgyYaaAAAFARkBABETAG4AbwB0AGUALgB0AHgAdAAAABkAFAoBAPKEyTc9kN0BFQYBACAAAAAAAA==",
        "single.7z" => "N3q8ryccAATgQGGSCgAAAAAAAABaAAAAAAAAADBzoYoBAAVoZWxsbyEAAQQGAAEJCgAHCwEAASEhAQAMBgAICgFgyYaaAAAFARkMAAAAAAAAAAAAAAAAERMAbgBvAHQAZQAuAHQAeAB0AAAAGQAUCgEA8oTJNz2Q3QEVBgEAIAAAAAAA",
        _ => throw new ArgumentException("Unknown fixture.", nameof(name))
    });

    private DownloadJob Save(string name, byte[]? bytes = null)
    {
        bytes ??= Fixture(name);
        var path = Path.Combine(Root, name);
        File.WriteAllBytes(path, bytes);
        return new(Guid.NewGuid().ToString("N"), "package", path, JobState.Completed, bytes.Length,
            bytes.Length, Sha256: Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [Theory]
    [InlineData("one.rar")]
    [InlineData("single.7z")]
    [InlineData("plain.tar.gz")]
    [InlineData("plain.tar.bz2")]
    [InlineData("plain.tar.xz")]
    public void ReadsCommonFormats(string name)
    {
        var folder = ArchiveExtractor.Extract([Save(name)], Root, Token);
        Assert.Equal("hello!", File.ReadAllText(Path.Combine(folder, "note.txt")));
        Assert.Equal(name.Split('.')[0], Path.GetFileName(folder));
    }

    [Theory]
    [InlineData("hidden.7z")]
    [InlineData("private.7z")]
    [InlineData("aes.zip")]
    [InlineData("classic.zip")]
    public void ProtectedFilesNeedAValidPassword(string name)
    {
        var job = Save(name);
        var missing = Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([job], Root, Token));
        Assert.Equal(ArchiveExtractor.Locked, missing.Message);
        var wrong = Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([job], Root, Token, "wrong"));
        Assert.Equal(ArchiveExtractor.Rejected, wrong.Message);
        Assert.Single(Directory.GetFileSystemEntries(Root));
        var folder = ArchiveExtractor.Extract([job], Root, Token, "review");
        Assert.Equal("hello!", File.ReadAllText(Path.Combine(folder, "note.txt")));
    }

    [Fact]
    public void EncryptedSolidSevenZipCanRetryWithAllVolumesIntact()
    {
        // Two tiny text files, solid compression and encrypted headers from 7-Zip.
        var data = Convert.FromBase64String("N3q8ryccAATsyH1zkAAAAAAAAAA7AAAAAAAAANLoAlpeT5M8BDimrvBXwMMx2m2blYK/PhItC057aJJKq6zr7o3l5+YGlqKU1l8R5YmuxGgpEe17O/whb007J/P5GGh3N4BXP39PBtEmbRntcNnflEf7IEFqC4R2vLT+BLBFcjELHIaIKyMwIV0yCbsGgQyGVN0V5mu9WNjtfRApMuItpa4XLx9WPqxmSVIIJBkIGuEXBiABCXAABwsBAAIkBvEHARJTD4BsrPgkImRg2vvW6imC4NUjAwEBBV0AEAAAAQAMaX4KAfHnbzgAAA==");
        var files = new[] { Save("example.7z.001", data[..80]), Save("example.7z.002", data[80..]) };
        var error = Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract(files, Root, Token, "wrong"));
        Assert.Equal(ArchiveExtractor.Rejected, error.Message);
        Assert.Equal(2, Directory.GetFileSystemEntries(Root).Length);
        var output = ArchiveExtractor.Extract(files, Root, Token, "fixture");
        Assert.Equal("test alpha", File.ReadAllText(Path.Combine(output, "one.txt")));
        Assert.Equal("test beta", File.ReadAllText(Path.Combine(output, "two.txt")));
    }

    [Fact]
    public void MultipleSetsAreOrderedAndValidatedIndependently()
    {
        var a = Save("book.part01.rar");
        var b = Save("book.part02.rar");
        var bytes = Fixture("single.7z");
        var c = Save("disc.7z.001", bytes[..21]);
        var d = Save("disc.7z.002", bytes[21..]);
        var missing = Save("other.part03.rar", Fixture("book.part02.rar"));
        var plan = ArchiveSets.Plan([b, d, a, missing, c, Save("extra.txt", [1])]);
        Assert.Equal(3, plan.Length);
        Assert.Equal([a, b], plan[0].Files);
        Assert.Equal([c, d], plan[1].Files);
        Assert.Equal("Missing part 1", plan[2].Problem);
        foreach (var set in plan.Take(2))
        {
            Assert.Null(ArchiveExtractor.Inspect(set, Token).Problem);
            var folder = ArchiveExtractor.Extract(set.Files, Root, Token);
            Assert.Equal("hello!", File.ReadAllText(Path.Combine(folder, "note.txt")));
        }
    }

    [Fact]
    public void RejectsMissingDuplicateUnrelatedAndUnverifiedParts()
    {
        var a = Save("book.part01.rar");
        var b = Save("book.part02.rar");
        ArchiveSet Check(params DownloadJob[] jobs) => ArchiveExtractor.Inspect(ArchiveSets.Plan(jobs)[0], Token);
        Assert.NotNull(Check(a).Problem);
        Assert.NotNull(Check(b).Problem);
        Assert.Equal("Missing part 2", Check(a, b with { FilePath = Path.Combine(Root, "book.part03.rar") }).Problem);
        Assert.Equal("Duplicate part 1", Check(a, Save("book.part1.rar", Fixture("book.part01.rar"))).Problem);
        Assert.NotNull(Check(a, b with { Sha256 = null }).Problem);
        Assert.False(ArchiveExtractor.CanExtract([a, b with { PackageId = "other" }]));
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([a, Save("book.part02.rar", Fixture("one.rar"))], Root, Token));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("folder/../outside")]
    [InlineData("bad:stream")]
    [InlineData("aux.txt")]
    [InlineData("/absolute")]
    public void RejectsUnsafeTarPaths(string name)
    {
        using var bytes = new MemoryStream();
        using (var writer = new TarWriter(bytes, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name));
        }

        var file = Save("escape.tar", bytes.ToArray());
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([file], Root, Token));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Fact]
    public void TarLinksAreNeverMaterialized()
    {
        using var bytes = new MemoryStream();
        using (var writer = new TarWriter(bytes, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "../elsewhere" });
        }

        var file = Save("link.tar", bytes.ToArray());
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([file], Root, Token));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Theory]
    [InlineData("one.rar")]
    [InlineData("single.7z")]
    [InlineData("plain.tar.gz")]
    public void DamagedDataCannotPublishPartialOutput(string name)
    {
        var data = Fixture(name);
        var index = name switch { "one.rar" => data.Length - 10, "single.7z" => 35, _ => data.Length - 5 };
        data[index] ^= 1;
        var job = Save(name, data);
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract([job], Root, Token));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Fact]
    public void CancelDuringWriteRemovesStagingAndAllowsRetry()
    {
        using var bytes = new MemoryStream();
        using (var writer = new TarWriter(bytes, leaveOpen: true))
        {
            using var content = new MemoryStream(new byte[524288]);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "file") { DataStream = content });
        }

        var file = Save("example.tar", bytes.ToArray());
        using var stop = new CancellationTokenSource();
        var phases = new List<string>();
        var progress = new ProgressSink(value =>
        {
            phases.Add(value.Phase);
            if (value.Phase == "Extracting")
            {
                Assert.InRange(value.Bytes, 1, 524287);
                stop.Cancel();
            }
        });
        Assert.Throws<OperationCanceledException>(() => ArchiveExtractor.Extract([file], Root, stop.Token, progress: progress));
        Assert.Contains("Verifying", phases);
        Assert.Contains("Extracting", phases);
        Assert.Single(Directory.GetFileSystemEntries(Root));
        var target = ArchiveExtractor.Extract([file], Root, Token);
        Assert.Equal(524288, new FileInfo(Path.Combine(target, "file")).Length);
    }

    [Theory]
    [InlineData("bookpart1.rar", "bookpart2.rar")]
    [InlineData("book.part01.rar", "book.part02.rar")]
    [InlineData("book.rar", "book.r00")]
    public void DetectsVolumeNumberInHeaderAndOrdersMatchingNames(string first, string second)
    {
        var a = Save(first, Fixture("book.part01.rar"));
        var b = Save(second, Fixture("book.part02.rar"));
        var plan = Assert.Single(ArchiveSets.Plan([b, a]));
        Assert.Equal("book", plan.Folder);
        Assert.Equal([a, b], plan.Files);
        var target = ArchiveExtractor.Extract(plan.Files, Root, Token);
        Assert.Equal("hello!", File.ReadAllText(Path.Combine(target, "note.txt")));
        var wrong = Fixture("book.part02.rar");
        wrong[16] = 2;
        Assert.NotNull(ArchiveExtractor.Inspect(plan with { Files = [a, Save(second, wrong)] }, Token).Problem);
    }

    [Fact]
    public void MixedPartNamesDoNotMergeByNumberOrSource()
    {
        var parts = new[] { Save("red.part01.rar", Fixture("book.part01.rar")), Save("blue.part02.rar", Fixture("book.part02.rar")) };
        var sets = ArchiveSets.Plan(parts);
        Assert.Equal(2, sets.Length);
        Assert.All(sets, s => Assert.NotNull(ArchiveExtractor.Inspect(s, Token).Problem));
    }

    private sealed class ProgressSink(Action<ArchiveProgress> report) : IProgress<ArchiveProgress>
    {
        public void Report(ArchiveProgress value) => report(value);
    }

    public void Dispose() => temp.Dispose();
}
