// Exercises a game-specific source from its first menu through native file review.
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop.Tests;

public sealed partial class ShellTests
{
    private sealed class InteractiveSource() : FixtureSource("fixture.releases"), IGameSourceSearch, ISourceWorkflow
    {
        public List<GameQuery> Lookups { get; } = [];
        public List<WorkflowRequest> Requests { get; } = [];
        public Func<WorkflowRequest, CancellationToken, Task<WorkflowStep>>? Override { get; init; }

        public Task<IReadOnlyList<SourceResult>> FindAsync(GameQuery game, CancellationToken cancellationToken)
        {
            Lookups.Add(game);
            return Task.FromResult<IReadOnlyList<SourceResult>>([new(game.Title, WebChoice.Target, SourceAction.Workflow)
                { ActionId = "choose" }]);
        }

        public Task<WorkflowStep> ContinueAsync(WorkflowRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Override != null) return Override(request, cancellationToken);
            WorkflowStep step = request.Action switch
            {
                "choose" => new()
                {
                    Title = "Choose a build",
                    Instructions = "Choose your platform and the number of sample packs.",
                    State = "selected-edition",
                    Fields = [
                        new("platform", "Platform", SettingKind.Choice, "Windows", Choices: ["Windows", "Linux"]),
                        new("packs", "Sample packs", SettingKind.Number, "1", Minimum: 1, Maximum: 5),
                        new("notes", "Include release notes", SettingKind.Toggle, "false")
                    ],
                    Actions = [SourceOption.Continue("Next", request.Page, "details")]
                },
                "details" => new()
                {
                    Title = "Build details",
                    State = "step-2",
                    Fields = [new("edition", "Edition", SettingKind.Text, "Standard")],
                    Actions = [SourceOption.Continue("Review files", request.Page, "files")]
                },
                _ => new()
                {
                    Title = "Orbit demo",
                    Files = [new("Orbit.zip", new Uri("https://example.invalid/files/Orbit.zip")),
                        new("Guide.pdf", new Uri("https://example.invalid/files/Guide.pdf"), "Documentation")]
                }
            };
            return Task.FromResult(step);
        }
    }

    private MainWindow OpenWorkflow(InteractiveSource source, BaseTheme theme)
    {
        var model = new ShellViewModel(new SqliteStateStore(Paths), new JsonPreferences(Paths),
            provider: new CatalogWithStores(), sources: [source]);
        var owner = new MainWindow(model);
        owner.Show();
        model.ThemeIndex = (int)theme;
        Assert.Empty(source.Lookups);
        model.OpenGame(model.PopularGames[0]);
        Dispatcher.UIThread.RunJobs();
        var choice = Assert.Single(owner.GetVisualDescendants().OfType<Button>(), b => b.DataContext is SourceButton);
        choice.Focus();
        Press(owner, PhysicalKey.Enter);
        Dispatcher.UIThread.RunJobs();
        return owner;
    }

    [AvaloniaTheory]
    [InlineData(BaseTheme.Dark)]
    [InlineData(BaseTheme.Light)]
    [InlineData(BaseTheme.PastelPink)]
    public void WorkflowPreservesAnswersUntilBackAndRequiresFinalReview(BaseTheme theme)
    {
        var source = new InteractiveSource();
        var owner = OpenWorkflow(source, theme);
        var query = Assert.Single(source.Lookups);
        Assert.Equal("fixture", query.ProviderId);
        Assert.NotNull(query.Year);
        Assert.NotNull(query.GameId);
        Assert.Equal(new StoreIdentity("Steam", "1234"), Assert.Single(query.Stores));
        Assert.Empty(source.Queries);
        var popup = Assert.IsType<WorkflowDialog>(Assert.Single(owner.OwnedWindows));
        var initial = Assert.Single(source.Requests);
        Assert.Equal("choose", initial.Action);
        Assert.Null(initial.Values);
        Assert.Null(initial.State);
        CaptureMenu(popup, $"workflow-{theme}");
        var box = Assert.Single(popup.FindControl<StackPanel>("Inputs")!.Children.OfType<TextBox>());
        box.Text = "10";
        Choose("Next");
        Assert.Single(source.Requests);
        Assert.Contains("Sample packs", popup.FindControl<TextBlock>("Issue")!.Text);
        box.Text = "4";
        Assert.Single(popup.GetVisualDescendants().OfType<ComboBox>()).SelectedIndex = 1;
        Assert.Single(popup.GetVisualDescendants().OfType<ToggleSwitch>()).IsChecked = true;
        Choose("Next");
        var second = source.Requests[1];
        Assert.Equal("selected-edition", second.State);
        Assert.Equal("Linux", second.Values!["platform"]);
        Assert.Equal("4", second.Values["packs"]);
        Assert.Equal("True", second.Values["notes"]);
        Choose("Back");
        Assert.Equal("4", Assert.Single(popup.FindControl<StackPanel>("Inputs")!.Children.OfType<TextBox>()).Text);
        Assert.Equal("Linux", Assert.Single(popup.GetVisualDescendants().OfType<ComboBox>()).SelectedItem);
        Choose("Next");
        Choose("Review files");
        Assert.Equal("step-2", source.Requests[^1].State);
        Assert.Equal("Standard", Assert.Single(source.Requests[^1].Values!).Value);
        var files = Assert.IsType<SourceFilesDialog>(Assert.Single(owner.OwnedWindows));
        Assert.Empty(source.FileLists);
        Assert.Equal("Download 1 file", files.FindControl<Button>("Start")!.Content);
        Assert.False(Assert.Single(files.GetVisualDescendants().OfType<CheckBox>()).IsChecked);
        Press(files, PhysicalKey.Escape);
        Assert.Empty(Assert.IsType<ShellViewModel>(owner.DataContext).Jobs);
        owner.Close();

        void Choose(string label)
        {
            var button = popup.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == label);
            button.Focus();
            Press(popup, PhysicalKey.Enter);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void WorkflowRejectsPrivateInputsUnsafeTargetsAndExcessiveState()
    {
        var step = new WorkflowStep { Title = "Choices", Actions = [SourceOption.Continue("Next", WebChoice.Target, "review")] };
        foreach (var bad in new[]
        {
            step with { Fields = [new("x", "Secret", SettingKind.Secret)] },
            step with { Fields = [new("x", "Folder", SettingKind.Directory)] },
            step with { Fields = [new("x", "Name", SettingKind.Text), new("x", "Name", SettingKind.Text)] },
            step with { Actions = [new("Open", new Uri("file:///test"), SourceAction.Page)] },
            step with { Actions = [SourceOption.Continue("Next", WebChoice.Target, "")] },
            step with { State = new string('s', 8193) },
            step with { Files = [new("demo.zip", WebChoice.Target)] }
        })
        {
            var source = new InteractiveSource { Override = (_, _) => Task.FromResult(bad) };
            var owner = OpenWorkflow(source, BaseTheme.Dark);
            var dialog = Assert.IsType<WorkflowDialog>(Assert.Single(owner.OwnedWindows));
            Assert.True(dialog.FindControl<TextBlock>("Issue")!.IsVisible);
            Assert.Empty(dialog.GetVisualDescendants().OfType<TextBox>());
            Press(dialog, PhysicalKey.Escape);
            Assert.Empty(owner.OwnedWindows);
            owner.Close();
        }
    }

    [AvaloniaFact]
    public void ClosingWorkflowCancelsTheInFlightRequest()
    {
        var pending = new TaskCompletionSource<WorkflowStep>();
        var received = CancellationToken.None;
        var source = new InteractiveSource { Override = (_, token) => { received = token; return pending.Task; } };
        var owner = OpenWorkflow(source, BaseTheme.Dark);
        var dialog = Assert.IsType<WorkflowDialog>(Assert.Single(owner.OwnedWindows));
        Assert.True(dialog.FindControl<ProgressBar>("Loading")!.IsVisible);
        Press(dialog, PhysicalKey.Escape);
        Assert.True(received.IsCancellationRequested);
        pending.SetResult(new WorkflowStep { Title = "Stale result", Files = [new("demo.zip", WebChoice.Target)] });
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(owner.OwnedWindows);
        owner.Close();
    }
}
