// Reads and saves the current profile’s settings in JSON.
using System.Text.Json;
using System.Text.Json.Serialization;
using Daunloader.Core;

namespace Daunloader.Infrastructure;

public sealed partial class JsonPreferences(UserPaths paths) : IPreferencesStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        IgnoreReadOnlyProperties = true,
        Converters = { new JsonStringEnumConverter<BaseTheme>(allowIntegerValues: false),
            new JsonStringEnumConverter<DashboardSection>(allowIntegerValues: false),
            new JsonStringEnumConverter<SearchOrder>(allowIntegerValues: false),
            new JsonStringEnumConverter<StartupInstallMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<Accent>(allowIntegerValues: false) }
    };

    public Preferences Read()
    {
        try
        {
            var value = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(paths.Preferences), Options)
                ?? throw new InvalidDataException("Settings are empty.");
            Validate(value);
            return value;
        }
        catch (FileNotFoundException)
        {
            return new Preferences();
        }
        catch (DirectoryNotFoundException)
        {
            return new Preferences();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Settings could not be read.", ex);
        }
    }

    public void Save(Preferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Directory.CreateDirectory(paths.Root);
        var temporary = Path.Combine(paths.Root, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences, Options));
            File.Move(temporary, paths.Preferences, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
