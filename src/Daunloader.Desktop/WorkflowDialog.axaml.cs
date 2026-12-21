// Keeps temporary answers in this window and returns the user’s choice to the host.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

internal sealed record WorkflowChoice(SourceOption Option, IReadOnlyList<SourceFile>? Files = null);

public sealed partial class WorkflowDialog : Window
{
    private readonly Stack<(WorkflowStep Step, Dictionary<string, string> Values)> history = [];

    public WorkflowDialog() => InitializeComponent();

    internal WorkflowDialog(IDownloadSource provider, ISourceWorkflow workflow, SourceInfo source, SourceOption initial,
        string title, Action<Uri> openPage) : this()
    {
        var lifetime = new CancellationTokenSource();
        SourceName.Text = $"{source.Label} · {title}";
        Heading.Text = initial.Label;
        Back.Click += (_, _) =>
        {
            if (history.TryPop(out var previous)) Render(previous.Step, previous.Values);
        };
        Opened += async (_, _) => await RequestAsync(initial, null, null);
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            history.Clear();
        };

        async Task RequestAsync(SourceOption action, string? state, Dictionary<string, string>? values)
        {
            Loading.IsVisible = true;
            Scroll.IsVisible = Back.IsVisible = Issue.IsVisible = Submit.IsVisible = false;
            Dismiss.Focus();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            try
            {
                var request = new WorkflowRequest(action.ActionId!, action.Target, title, source.Key, state, values);
                var step = await workflow.ContinueAsync(request, token).WaitAsync(token);
                if (!IsVisible) return;
                token.ThrowIfCancellationRequested();
                if (!WorkflowRules.Accepts(step, provider)) throw new PluginFailureException(PluginFailure.InvalidResponse);
                if (step.Files.Count > 0)
                {
                    Close(new WorkflowChoice(action with { Label = step.Title }, step.Files));
                    return;
                }
                Render(step, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!IsVisible) return;
                Heading.Text = action.Label;
                ShowIssue(ex switch
                {
                    PluginFailureException failure => failure.Message,
                    OperationCanceledException => "The source took too long to respond.",
                    HttpRequestException { StatusCode: { } code } => $"The site returned HTTP {(int)code}.",
                    _ => "Could not load the source options."
                });
                Dismiss.Content = "Close";
                Back.IsVisible = history.Count > 0;
            }
            finally { Loading.IsVisible = false; }
        }

        void Render(WorkflowStep step, Dictionary<string, string>? saved)
        {
            Heading.Text = step.Title;
            Issue.IsVisible = false;
            Instructions.Text = step.Instructions;
            Instructions.IsVisible = !string.IsNullOrWhiteSpace(step.Instructions);
            Inputs.Children.Clear();
            Inputs.IsVisible = step.Fields.Count > 0;
            var fields = new PluginFields(this, Inputs);
            foreach (var field in step.Fields) fields.Add(field, saved?[field.Key] ?? field.Default);
            Choices.Children.Clear();
            Submit.Children.Clear();
            var single = step.Actions.Count == 1 && step.Actions[0].Action == SourceAction.Workflow;
            Submit.IsVisible = single;
            Choices.IsVisible = !single && step.Actions.Count > 0;
            foreach (var option in step.Actions)
            {
                var button = new Button { Content = option.Label, Margin = new Thickness(0, 0, 8, 6), MaxWidth = 440 };
                if (option.Action == SourceAction.Page)
                {
                    button.Classes.Add("link");
                    ToolTip.SetTip(button, option.Target.IdnHost);
                }
                button.Click += async (_, _) =>
                {
                    if (Loading.IsVisible) return;
                    if (option.Action == SourceAction.Page) { openPage(option.Target); return; }
                    if (option.Action != SourceAction.Workflow) { Close(new WorkflowChoice(option)); return; }
                    var answers = fields.Values();
                    var invalid = step.Fields.FirstOrDefault(f => !f.Accepts(answers[f.Key]));
                    if (invalid != null) { ShowIssue($"Check {invalid.Label}."); return; }
                    if (history.Count >= WorkflowRules.MaxSteps - 1)
                    {
                        ShowIssue("Too many steps. Go back or close this menu.");
                        return;
                    }
                    history.Push((step, answers));
                    await RequestAsync(option, step.State, answers);
                };
                if (single)
                {
                    button.Margin = default;
                    button.MaxWidth = 275;
                    button.IsDefault = true;
                    button.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
                    button.MinWidth = 90;
                    Submit.Children.Add(button);
                }
                else Choices.Children.Add(button);
            }
            Scroll.IsVisible = true;
            Scroll.ScrollToHome();
            Dismiss.Content = step.Actions.Count == 0 ? "Close" : "Cancel";
            Back.IsVisible = history.Count > 0;
            var first = Inputs.Children.FirstOrDefault(c => c.Focusable) ?? Choices.Children.FirstOrDefault() ?? Submit.Children.FirstOrDefault();
            first?.Focus();
        }
    }

    private void ShowIssue(string text)
    {
        Issue.Text = text;
        Issue.IsVisible = true;
    }

    private void DismissClick(object? sender, RoutedEventArgs e) => Close();
}
