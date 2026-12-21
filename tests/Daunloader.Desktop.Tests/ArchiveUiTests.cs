using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private static DownloadJob ArchiveJob(string name, byte[] data)
    {
        File.WriteAllBytes(name, data);
        return new DownloadJob(Guid.NewGuid().ToString("N"), "group", name, JobState.Completed,
            data.Length, data.Length, Sha256: Convert.ToHexString(SHA256.HashData(data)), PackageName: "Archive review");
    }

    [AvaloniaFact]
    public async Task ReviewSkipsIncompleteSetsAndConfirmsUsingTheKeyboard()
    {
        var model = CreateModel();
        var window = new MainWindow(model);
        window.Show();
        string[] names = ["Handbook.part02.rar", "Handbook.part01.rar", "Artwork.7z",
            "Extras.part01.rar", "Extras.part03.rar", "Source.tar.xz"];
        var plan = ArchiveSets.Plan(names.Select(name =>
            new DownloadJob(name, "group", name, JobState.Completed, 4587992, 4587992, Sha256: "test")));
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Dark, Avalonia.Styling.ThemeVariant.Light })
        {
            var dialog = new ArchiveDialog(plan, "Downloads", false) { RequestedThemeVariant = theme };
            var task = dialog.ShowDialog<ExtractionRequest?>(window);
            Dispatcher.UIThread.RunJobs();
            var rows = dialog.FindControl<StackPanel>("Sets")!.Children.OfType<CheckBox>().ToArray();
            Assert.Equal(4, rows.Length);
            Assert.False(rows[2].IsEnabled);
            Assert.False(rows[2].IsChecked);
            SaveArchiveFrame(dialog, "archives-" + theme.Key);
            rows[1].IsChecked = false;
            dialog.FindControl<CheckBox>("Large")!.IsChecked = true;
            Press(dialog, PhysicalKey.Enter);
            var choice = await task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.NotNull(choice);
            Assert.Equal(["Handbook", "Source"], choice.Sets.Select(s => s.Folder));
            Assert.True(choice.Large);
            Assert.False(choice.Cleanup);
        }

        window.Close();
    }

    [AvaloniaFact]
    public async Task PasswordPromptIsMaskedAndSupportsSkipAndRetry()
    {
        var window = new MainWindow(CreateModel());
        window.Show();
        var prompt = new PasswordDialog("Documents.7z", false);
        var task = prompt.ShowDialog<string?>(window);
        Dispatcher.UIThread.RunJobs();
        var field = prompt.FindControl<TextBox>("Secret")!;
        Assert.True(field.IsFocused);
        Assert.Equal('●', field.PasswordChar);
        Assert.False(prompt.FindControl<Button>("Unlock")!.IsEnabled);
        Press(prompt, PhysicalKey.Escape);
        Assert.Null(await task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        prompt = new PasswordDialog("Documents.7z", true);
        task = prompt.ShowDialog<string?>(window);
        Dispatcher.UIThread.RunJobs();
        field = prompt.FindControl<TextBox>("Secret")!;
        field.Text = "fixture";
        Dispatcher.UIThread.RunJobs();
        SaveArchiveFrame(prompt, "archive-password");
        Press(prompt, PhysicalKey.Enter);
        Assert.Equal("fixture", await task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.True(string.IsNullOrEmpty(field.Text));
        window.Close();
    }

    [AvaloniaFact]
    public async Task LockedArchiveWaitsForManualRetryAndOnlyCleansUpOnSuccess()
    {
        var store = new SqliteStateStore(Paths);
        var job = ArchiveJob(Path.Combine(Paths.Root, "Documents.7z"),
            Convert.FromBase64String("N3q8ryccAASQCZCBgAAAAAAAAAAuAAAAAAAAAIw+UeeMZlLjT/kquvTRSC0AUfr0tADiTEHa03jF4iSgXNp1nHvTeYX8OZ/IiuDFi3gWuSr8d/Zub45mOv+PkgSNlwSRA1IhAcMC83fC468rn8J/D3emcm/0BEDkjOU5hCRmg2HPMIU9SsCfF+M6J9EAYN7ajCHRTtZzZ9svMg+3EDSXZxcGEAEJcAAHCwEAASQG8QcBElMPr3i5lvPP/KBjPlMgXBwI1AxqCgE0dbTGAAA="));
        store.Save(job);
        using var model = new ShellViewModel(store, new JsonPreferences(Paths), paths: Paths, enableTransfers: true);
        model.CleanArchives = true;
        var token = TestContext.Current.CancellationToken;
        await model.ExtractAsync([job], Paths.Root, cancellationToken: token);
        Assert.Equal(ArchiveExtractor.Locked, Assert.Single(model.Jobs).ExtractionError);
        Assert.Equal("Locked", Assert.Single(model.Rows).Status);
        Assert.True(Assert.Single(model.Rows).Paused);
        Assert.True(File.Exists(job.FilePath));
        var prompts = new List<bool>();
        await model.ExtractAsync([job], Paths.Root, requestPassword: retry =>
        {
            prompts.Add(retry);
            return Task.FromResult<string?>(retry ? "review" : "wrong-password");
        }, cancellationToken: token);
        Assert.Equal([false, true], prompts);
        var extracted = Assert.Single(store.Jobs());
        Assert.True(extracted.ArchiveRemoved);
        Assert.Null(extracted.ExtractionError);
        Assert.False(File.Exists(job.FilePath));
        Assert.Equal("hello!", File.ReadAllText(Path.Combine(extracted.ExtractedTo!, "note.txt")));
        Assert.DoesNotContain("wrong-password", File.ReadAllText(Path.Combine(Paths.Logs, "events.log")));
    }

    [AvaloniaFact]
    public async Task SelectedPartIncludesItsSiblingsAndInterruptedExtractionCanRetry()
    {
        var store = new SqliteStateStore(Paths);
        var a = ArchiveJob(Path.Combine(Paths.Root, "book.part01.rar"), Convert.FromBase64String("UmFyIRoHAQBTKjRFAwEAAXnHqaQVAhIDBAYgG/EL5QAACG5vdGUudHh0aGVsi0dRJgMFBAE="));
        var b = ArchiveJob(Path.Combine(Paths.Root, "book.part02.rar"), Convert.FromBase64String("UmFyIRoHAQDtVTTXBAEAAwHSxwsoFQIKAwQGIGDJhpoAAAhub3RlLnR4dGxvIR13VlEDBQQA"));
        var other = ArchiveJob(Path.Combine(Paths.Root, "other.zip"), [1, 2]);
        store.SaveJobs([b, other, a]);
        using (var scheduler = new DownloadScheduler(store, 1))
        {
            scheduler.BeginExtraction([a, b]);
        }

        using var model = new ShellViewModel(store, new JsonPreferences(Paths), enableTransfers: true);
        var set = Assert.Single(model.SelectedArchives([b]));
        Assert.Equal([a.Id, b.Id], set.Files.Select(f => f.Id));
        Assert.All(set.Files, f => Assert.Equal("Interrupted · retry", f.ExtractionError));
        Assert.All(set.Files, f => Assert.Equal("Not extracted", f.Status));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await model.ExtractAsync(set.Files, Paths.Root, cleanup: true, cancellationToken: stop.Token);
        Assert.True(File.Exists(a.FilePath) && File.Exists(b.FilePath));
        Assert.All(model.SelectedArchives([b])[0].Files, f => Assert.Equal("Canceled · retry", f.ExtractionError));
        await model.ExtractAsync(set.Files, Paths.Root, cancellationToken: TestContext.Current.CancellationToken);
        Assert.All(model.SelectedArchives([a])[0].Files, f => Assert.Equal("Extracted", f.Status));
        Assert.Null(model.Jobs.Single(j => j.Id == other.Id).ExtractedTo);
    }

    private static void SaveArchiveFrame(Window dialog, string label)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = dialog.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_FRAMES") is { Length: > 0 } path)
        {
            frame.Save(Path.Combine(path, label + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
    }
}
