using System.Text.Json;

namespace ProcPilot.Desktop.Notifications;

public sealed class NotificationSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ProcPilot",
        "notification-settings.json");

    public NotificationSettings Load()
    {
        try
        {
            if (!System.IO.File.Exists(_filePath))
            {
                return new NotificationSettings();
            }

            return JsonSerializer.Deserialize<NotificationSettings>(System.IO.File.ReadAllText(_filePath), SerializerOptions)
                ?? new NotificationSettings();
        }
        catch
        {
            return new NotificationSettings();
        }
    }

    public void Save(NotificationSettings settings)
    {
        var directory = System.IO.Path.GetDirectoryName(_filePath)!;
        System.IO.Directory.CreateDirectory(directory);
        var temporaryPath = _filePath + ".tmp";
        System.IO.File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, SerializerOptions));
        System.IO.File.Move(temporaryPath, _filePath, overwrite: true);
    }
}

public sealed class NotificationSettings
{
    public bool IsEnabled { get; set; } = true;

    public List<NotificationRule> Rules { get; set; } = new();
}
