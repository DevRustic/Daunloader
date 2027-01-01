using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop.Tests;

public sealed class UpdateDialogTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("daunloader-update-");
    private readonly ControlledUpdates updates = new();
    private UserPaths Paths => new(temp.FullName);

    private MainWindow Open(bool keepLog = false)
    {
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths), paths: keepLog ? Paths : null, updates: updates);
        var window = new MainWindow(model);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void StartupPickerOffersOnlySupportedModesAndWorksFromKeyboard()
    {
        updates.Current = true;
        var window = Open();
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        var picker = window.FindControl<ComboBox>("AutoInstall")!;
        model.Navigate(Page.Settings);
        window.Width = 830;
        window.Height = 580;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, picker.SelectedIndex);
        Assert.Equal(3, picker.ItemCount);
        foreach (var theme in new[] { BaseTheme.Dark, BaseTheme.Light })
        {
            model.ThemeIndex = (int)theme;
            picker.BringIntoView();
            picker.Focus();
            Press(PhysicalKey.Enter);
            Press(PhysicalKey.ArrowDown);
            Press(PhysicalKey.Enter);
            var expected = theme == BaseTheme.Dark ? StartupInstallMode.App : StartupInstallMode.AppAndPlugins;
            Assert.Equal(expected, new JsonPreferences(Paths).Read().AutoInstall);
            window.FindControl<Button>("ManualCheck")!.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_FRAMES") is { Length: > 0 } path)
                frame.Save(Path.Combine(path, $"startup-updates-{theme}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        model.AutoInstallIndex = 3;
        Assert.Equal(2, picker.SelectedIndex);
        window.Close();

        void Press(PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTheory]
    [InlineData(StartupInstallMode.App)]
    [InlineData(StartupInstallMode.AppAndPlugins)]
    public async Task AutomaticAppInstallIsLimitedToStartup(StartupInstallMode mode)
    {
        new JsonPreferences(Paths).Save(new Preferences(ShowUpdatePrompts: false, AutoInstall: mode));
        var window = Open();
        Assert.False(window.IsVisible);
        Assert.Equal(1, updates.Stages);
        Assert.Equal(1, updates.Schedules);
        updates.Current = true;
        window = Open();
        updates.Current = false;
        Assert.IsType<ShellViewModel>(window.DataContext).Navigate(Page.Settings);
        await CheckAsync(window);
        Choose(window, "Later");
        Assert.Equal(1, updates.Schedules);
        window.Close();
    }

    [AvaloniaFact]
    public void FailedRestartDoesNotAutomaticallyStageAgain()
    {
        new JsonPreferences(Paths).Save(new Preferences(AutoInstall: StartupInstallMode.App));
        new RecoveryLog(Paths).Stage(new Version(999, 0, 0));
        var window = Open(keepLog: true);
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        Assert.Contains("previous update", model.Feedback);
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(0, updates.Stages);
        window.Close();
    }

    [AvaloniaFact]
    public void AutomaticInstallLeavesActiveTransfersAlone()
    {
        var state = new SqliteStateStore(Paths);
        var active = new DownloadJob("busy", "1", "sample.bin", JobState.Active, 15, 60);
        state.Save(active);
        new JsonPreferences(Paths).Save(new Preferences(AutoInstall: StartupInstallMode.AppAndPlugins));
        var window = Open();
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        Assert.False(model.IsChecking);
        Assert.Equal(0, updates.Stages);
        Assert.Equal(active, Assert.Single(state.Jobs()));
        Assert.Contains("postponed", model.Feedback);
        Assert.True(model.RequestExit(true));
        window.Close();
    }

    [AvaloniaFact]
    public async Task NewDialogDuringVerificationPostponesInstallation()
    {
        new JsonPreferences(Paths).Save(new Preferences(AutoInstall: StartupInstallMode.App));
        var ready = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        updates.Delay = ready.Task;
        var window = Open();
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        Assert.True(model.IsChecking);
        var dialog = new ReleaseDialog("Offline", "Review");
        var result = dialog.ShowDialog(window);
        var launched = false;
        ready.SetResult(() => launched = true);
        await WaitForUpdateAsync(model);
        Assert.False(launched);
        Assert.True(dialog.IsVisible);
        Assert.Contains("postponed", model.Feedback);
        dialog.Close();
        await result;
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(StartupInstallMode.App)]
    [InlineData(StartupInstallMode.AppAndPlugins)]
    public async Task AppRestartsBeforeEligiblePluginsUpdateAndExpandedAccessWaitsForReview(StartupInstallMode mode)
    {
        if (Environment.GetEnvironmentVariable("DAUNLOADER_TEST_PACKAGES") is not { Length: > 0 } path) return;
        var source = new SignedChannel(path, File.ReadAllBytes(Path.Combine(path, "public.bin")));
        var available = source.Catalog();
        var upgrade = available.Single(r => r.Id == "org.daunloader.tpb");
        var review = available.Single(r => r.Id == "org.daunloader.igdb");
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var feed = new SignedChannel(Paths.Root, signer.ExportSubjectPublicKeyInfo());
        var state = new SqliteStateStore(Paths);
        var settings = new JsonPreferences(Paths);
        settings.Save(new Preferences(ShowUpdatePrompts: false, AutoInstall: mode));
        Directory.CreateDirectory(Paths.Plugins);
        File.Copy(Path.Combine(path, upgrade.FileName), Path.Combine(Paths.Root, upgrade.FileName));
        var data = JsonSerializer.SerializeToUtf8Bytes(new[] { upgrade, review }, JsonSerializerOptions.Web);
        var index = Path.Combine(Paths.Root, "plugins.json");
        File.WriteAllBytes(index, data);
        File.WriteAllBytes(index + ".sig", signer.SignData(data, HashAlgorithmName.SHA256));
        var previous = SaveReceipt(upgrade);
        var restricted = SaveReceipt(review with { Access = review.Access! with { Credentials = false, Domains = [] } });

        var first = new MainWindow(new ShellViewModel(state, settings, feed, Paths, updates));
        first.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.False(first.IsVisible);
        Assert.Equal(1, updates.Schedules);
        Assert.Contains(previous, state.Plugins());
        updates.Current = true;
        var model = new ShellViewModel(state, settings, feed, Paths, updates);
        var second = new MainWindow(model);
        second.Show();
        await WaitForUpdateAsync(model);
        Assert.True(second.IsVisible);
        Assert.Empty(second.OwnedWindows);
        Assert.Contains(restricted, state.Plugins());
        var automatic = mode == StartupInstallMode.AppAndPlugins;
        Assert.Contains(automatic ? previous with { Version = upgrade.Version } : previous, state.Plugins());
        Assert.Equal(automatic ? 1 : 2, model.PluginUpdates.Count);
        if (automatic) Assert.Contains("approval", model.Feedback);
        second.Close();

        InstalledPlugin SaveReceipt(PluginRelease release)
        {
            var old = release with { Version = "0.9.0" };
            // A disabled installation still needs the archive matching its signed receipt.
            File.Copy(Path.Combine(path, release.FileName), Path.Combine(Paths.Plugins, old.Sha256 + ".zip"));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { old }, JsonSerializerOptions.Web);
            var proof = JsonSerializer.SerializeToUtf8Bytes(new { Data = bytes, Signature = signer.SignData(bytes, HashAlgorithmName.SHA256) });
            var name = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(old.Id + ":" + old.Version)));
            File.WriteAllBytes(Path.Combine(Paths.Plugins, name + ".receipt"), proof);
            var row = new InstalledPlugin(old.Id, old.Version, false, false);
            state.Save(row);
            return row;
        }
    }

    private static async Task WaitForUpdateAsync(ShellViewModel model)
    {
        for (var i = 0; model.IsChecking && i < 250; i++) await Task.Delay(20);
        Assert.False(model.IsChecking);
    }

    [AvaloniaFact]
    public async Task DeferAndSuppressNeverStageAndManualChecksRemainAvailable()
    {
        var window = Open();
        Choose(window, "Later");
        Assert.Empty(window.OwnedWindows);
        window.Close();
        window = Open();
        Choose(window, "Suppress");
        window.Close();
        window = Open();
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(3, updates.Checks);
        Assert.False(new JsonPreferences(Paths).Read().ShowUpdatePrompts);
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        model.Navigate(Page.Settings);
        await CheckAsync(window);
        Choose(window, "Later");
        Assert.Equal(4, updates.Checks);
        Assert.Equal(0, updates.Stages);
        Assert.Equal(0, updates.Schedules);
        model.ShowUpdatePrompts = true;
        window.Close();
        window = Open();
        Choose(window, "Later");
        window.Close();
    }

    [AvaloniaFact]
    public void IndependentPluginUpdateCanBeReviewedWhenAppFeedIsMissing()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var channel = new SignedChannel(Paths.Root, signer.ExportSubjectPublicKeyInfo());
        var release = new PluginRelease("org.daunloader.example", "Daunloader contributors",
            "1.0.0", 1, "plugins/examples/Example", "Offline example with a single test collection.", new string('0', 64));
        var json = JsonSerializer.SerializeToUtf8Bytes(new[] { release }, JsonSerializerOptions.Web);
        var path = Path.Combine(Paths.Root, "plugins.json");
        File.WriteAllBytes(path, json);
        File.WriteAllBytes(path + ".sig", signer.SignData(json, HashAlgorithmName.SHA256));
        var store = new SqliteStateStore(Paths);
        var installed = new InstalledPlugin(release.Id, "0.9.0", true, false);
        store.Save(installed);
        updates.Failure = "missing";
        var model = new ShellViewModel(store, new JsonPreferences(Paths), channel, Paths, updates);
        var window = new MainWindow(model);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Assert.Contains(release.Notes, prompt.FindControl<TextBlock>("Notes")!.Text);
        Choose(window, "Approve");
        Assert.True(model.PluginsPage);
        Assert.Equal(installed, Assert.Single(store.Plugins()));
        Assert.Equal(0, updates.Stages);
        Assert.True(Assert.Single(model.Catalog).CanInstall);
        Assert.True(window.FindControl<Button>("UpdateAll")!.IsEffectivelyEnabled);
        Activate(window, "UpdateAll");
        Choose(window, "Later");
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(installed, Assert.Single(store.Plugins()));
        window.Close();
    }

    [AvaloniaFact]
    public void ApprovedUpdatePausesActiveJobBeforeSchedulingAndExits()
    {
        var state = new SqliteStateStore(Paths);
        var job = new DownloadJob("local", "1", "file", JobState.Active, 15, 60);
        state.Save(job);
        updates.BeforeSchedule = () => Assert.Equal(job with { State = JobState.Paused }, Assert.Single(state.Jobs()));
        var window = Open();
        var prompt = Assert.IsType<ReleaseDialog>(Assert.Single(window.OwnedWindows));
        Assert.Contains("Active downloads", prompt.FindControl<TextBlock>("Notice")!.Text);
        Assert.Equal("Local test notes", prompt.FindControl<TextBlock>("Notes")!.Text);
        Assert.Equal(0, updates.Stages);
        Choose(window, "Approve");
        Assert.False(window.IsVisible);
        Assert.Equal(1, updates.Stages);
        Assert.Equal(1, updates.Schedules);
    }

    [AvaloniaTheory]
    [InlineData("stage")]
    [InlineData("schedule")]
    public async Task FailureKeepsShellOpenAndAllowsRetry(string failure)
    {
        updates.Failure = failure;
        var window = Open();
        Choose(window, "Approve");
        Assert.True(window.IsVisible);
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        Assert.Contains("unavailable", model.UpdateStatus);
        Assert.False(model.IsChecking);
        Assert.False(model.WorkToken.IsCancellationRequested);
        updates.Failure = null;
        await CheckAsync(window);
        Choose(window, "Approve");
        Assert.False(window.IsVisible);
        Assert.Equal(1, updates.Schedules);
    }

    [AvaloniaFact]
    public async Task ManualCheckShowsProgressAndResultForThisVisitOnly()
    {
        updates.Current = true;
        var window = Open();
        var model = Assert.IsType<ShellViewModel>(window.DataContext);
        var check = window.FindControl<Button>("ManualCheck")!;
        model.Navigate(Page.Settings);
        Assert.Equal("Check for updates", check.Content);
        await CheckAsync(window);
        Assert.Equal("Up to date", check.Content);
        Assert.True(check.IsEnabled);
        model.Navigate(Page.Dashboard);
        model.Navigate(Page.Settings);
        Assert.Equal("Check for updates", check.Content);
        window.Close();
    }

    private static async Task CheckAsync(Window window)
    {
        Activate(window, "ManualCheck");
        var check = window.FindControl<Button>("ManualCheck")!;
        Assert.Equal("Checking…", check.Content);
        Assert.False(check.IsEnabled);
        for (var i = 0; !check.IsEnabled && window.OwnedWindows.Count == 0 && i < 100; i++)
        {
            await Task.Delay(20);
        }
    }

    private static void Choose(Window parent, string name)
    {
        var dialog = Assert.IsType<ReleaseDialog>(Assert.Single(parent.OwnedWindows));
        Activate(dialog, name);
    }

    private static void Activate(Window window, string name)
    {
        window.FindControl<Button>(name)!.Focus();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        if (window.IsVisible)
        {
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        }

        Dispatcher.UIThread.RunJobs();
    }

    public void Dispose() => temp.Delete(recursive: true);

    private sealed class ControlledUpdates : IAppUpdates
    {
        public int Checks { get; private set; }
        public int Stages { get; private set; }
        public int Schedules { get; private set; }
        public Action? BeforeSchedule { get; set; }
        public string? Failure { get; set; }
        public Task<Action>? Delay { get; set; }

        public bool Current { get; set; }

        public Task<AppRelease?> CheckAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Checks++;
            if (Failure == "missing")
            {
                throw new FileNotFoundException();
            }

            return Task.FromResult(Current ? null : new AppRelease("Daunloader", "0.3.1", "Local test notes", "", 3));
        }

        public Task<Action> PrepareAsync(AppRelease release, bool approved, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(approved);
            Stages++;
            if (Delay != null) return Delay;
            if (Failure == "stage")
            {
                throw new InvalidDataException();
            }

            return Task.FromResult<Action>(() =>
            {
                if (Failure == "schedule")
                {
                    throw new IOException();
                }

                BeforeSchedule?.Invoke();
                Schedules++;
            });
        }
    }
}
