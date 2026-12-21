// Checks which archives are ready and collects the extraction choices.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Daunloader.Infrastructure;

namespace Daunloader.Desktop;

public sealed record ExtractionRequest(ArchiveSet[] Sets, string Directory, bool Large, bool Cleanup);

public sealed partial class ArchiveDialog : Window
{
    private readonly List<(CheckBox Box, ArchiveSet Set)> rows = [];

    public ArchiveDialog() => InitializeComponent();

    public ArchiveDialog(ArchiveSet[] sets, string directory, bool cleanup) : this()
    {
        ArgumentNullException.ThrowIfNull(sets);
        Cleanup.IsChecked = cleanup;
        foreach (var set in sets)
        {
            var box = new CheckBox
            {
                IsChecked = set.Problem == null,
                IsEnabled = set.Problem == null,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
            };
            var name = new TextBlock
            {
                Text = set.Folder,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var count = set.Files.Length;
            var size = TransferRow.Size(set.Files.Sum(f => f.BytesReceived));
            var description = count > 1 ? $"{set.Label}   ·   {count} parts   ·   {size}" : $"{set.Label}   ·   {size}";
            var detail = new TextBlock { Text = description, FontSize = 13, Classes = { "muted" } };
            var label = new StackPanel { Children = { name, detail }, Spacing = 3 };
            var state = new TextBlock
            {
                Text = set.Problem ?? "Ready",
                FontSize = 13,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new(10, 0, 0, 0)
            };
            state[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                set.Problem == null ? "CompleteBrush" : "PausedBrush");
            DockPanel.SetDock(state, Dock.Right);
            box.Content = new DockPanel { Children = { state, label } };
            Avalonia.Automation.AutomationProperties.SetName(box, $"{set.Folder} · {description} · {state.Text}");
            ToolTip.SetTip(box, string.Join("\n", set.Files.Select(f => f.Name)));
            rows.Add((box, set));
            Sets.Children.Add(box);
            box.IsCheckedChanged += (_, _) => UpdateSummary();
        }

        SetDirectory(directory);
    }

    private ArchiveSet[] Selected => rows.Where(r => r.Box.IsChecked == true).Select(r => r.Set).ToArray();

    private void UpdateSummary()
    {
        var selected = Selected;
        CountLabel.Text = $"{selected.Length} of {rows.Count} selected";
        var conflict = selected.DistinctBy(s => s.Folder, StringComparer.OrdinalIgnoreCase).Count() != selected.Length;
        var existing = selected.Any(s => Path.Exists(Path.Combine(Destination.Text!, s.Folder)));
        Summary.Text = conflict ? "Select one archive per folder name."
            : existing ? "Folder exists. Choose another location."
            : selected.Length == 0 ? "Select a ready archive."
            : "Existing folders won’t be overwritten.";
        Start.IsEnabled = selected.Length > 0 && !conflict && !existing;
    }

    private void SetDirectory(string path)
    {
        Destination.Text = path;
        ToolTip.SetTip(Destination, path);
        UpdateSummary();
    }

    private async void Browse(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose where to extract the archives"
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            SetDirectory(path);
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
    private void Submit(object? sender, RoutedEventArgs e) =>
        Close(new ExtractionRequest(Selected, Destination.Text!, Large.IsChecked == true, Cleanup.IsChecked == true));
}
