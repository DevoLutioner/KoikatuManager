using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class SettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;

    public SettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            ManagerPaths.ProfileRoot,
            "Config",
            "settings.json");
    }

    public async Task<ManagerSettings> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return Defaults();
        }

        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = document.RootElement;
            var schemaVersion = root.TryGetProperty("schemaVersion", out var versionElement)
                ? versionElement.GetInt32()
                : 0;

            if (schemaVersion > ManagerApi.SettingsSchemaVersion)
            {
                return Defaults();
            }

            var loaded = root.Deserialize<ManagerSettings>(JsonOptions);
            return loaded is null ? Defaults() : Migrate(loaded);
        }
        catch (JsonException)
        {
            return Defaults();
        }
        catch (IOException)
        {
            return Defaults();
        }
        catch (UnauthorizedAccessException)
        {
            return Defaults();
        }
    }

    public async Task SaveAsync(ManagerSettings settings, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path)
                        ?? throw new InvalidOperationException("Settings path has no parent directory.");
        Directory.CreateDirectory(directory);
        var normalized = Migrate(settings);
        var temporaryPath = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None))
            {
                await JsonSerializer.SerializeAsync(
                        stream,
                        normalized,
                        JsonOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static ManagerSettings Migrate(ManagerSettings settings) =>
        settings with
        {
            SchemaVersion = ManagerApi.SettingsSchemaVersion,
            Resolution = string.IsNullOrWhiteSpace(settings.Resolution) ? "Profile" : settings.Resolution,
            WindowMode = string.IsNullOrWhiteSpace(settings.WindowMode) ? "Profile" : settings.WindowMode,
            WindowLeft = double.IsFinite(settings.WindowLeft) ? settings.WindowLeft : 100,
            WindowTop = double.IsFinite(settings.WindowTop) ? settings.WindowTop : 100,
            WindowWidth = double.IsFinite(settings.WindowWidth) &&
                          settings.WindowWidth >= 900
                ? settings.WindowWidth
                : 1380,
            WindowHeight = double.IsFinite(settings.WindowHeight) &&
                           settings.WindowHeight >= 620
                ? settings.WindowHeight
                : 860
        };

    private static ManagerSettings Defaults() => new(
        ManagerApi.SettingsSchemaVersion,
        GameInstanceId.Legacy,
        GameApplication.Studio,
        "Profile",
        "Profile",
        2,
        0,
        100,
        100,
        1380,
        860);
}
