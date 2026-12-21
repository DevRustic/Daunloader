// Builds native input controls shared by plugin settings and temporary forms.
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop;

internal sealed class PluginFields(Window owner, StackPanel content)
{
    private readonly Dictionary<string, Func<string>> fields = new(StringComparer.Ordinal);

    public Dictionary<string, string> Values() => fields.ToDictionary(pair => pair.Key, pair => pair.Value());

    public void Add(PluginSetting field, string saved)
    {
        if (field.Kind != SettingKind.Toggle)
            content.Children.Add(new TextBlock { Text = field.Label, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        Control input;
        if (field.Kind == SettingKind.Toggle)
        {
            var toggle = new ToggleSwitch
            {
                IsChecked = bool.TryParse(saved, out var value) && value,
                OnContent = field.Label,
                OffContent = field.Label
            };
            fields[field.Key] = () => (toggle.IsChecked == true).ToString();
            input = toggle;
        }
        else if (field.Kind == SettingKind.Choice)
        {
            var choices = new ComboBox
            {
                ItemsSource = field.Choices,
                SelectedItem = saved,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Classes = { "review" }
            };
            fields[field.Key] = () => choices.SelectedItem as string ?? "";
            input = choices;
        }
        else
        {
            var secret = field.Kind == SettingKind.Secret;
            var text = new TextBox { Text = secret ? "" : saved, MaxLength = 1024, Classes = { "review" } };
            if (secret)
            {
                text.PasswordChar = '●';
                text.IsUndoEnabled = false;
                if (saved.Length != 0) text.PlaceholderText = "Saved · leave blank to keep";
            }
            if (field.Kind == SettingKind.Number) text.PlaceholderText = $"{field.Minimum} - {field.Maximum}";
            fields[field.Key] = () => secret && string.IsNullOrEmpty(text.Text) ? saved : text.Text?.Trim() ?? "";
            input = text;
            if (field.Kind == SettingKind.Directory)
            {
                var browse = new Button { Content = "Browse…" };
                browse.Click += async (_, _) =>
                {
                    var selected = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = field.Label });
                    if (selected.Count != 0 && selected[0].TryGetLocalPath() is string path) text.Text = path;
                };
                content.Children.Add(browse);
            }
        }
        AutomationProperties.SetName(input, field.Label);
        content.Children.Add(input);
    }
}
