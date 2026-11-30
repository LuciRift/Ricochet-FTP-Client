using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ricochet.Ftp.Core.Storage;

/// <summary>
/// Reading and writing the app's small JSON files.
/// </summary>
/// <remarks>
/// Writes go to a temporary file and are then moved into place, so a crash
/// or power cut mid-save leaves the previous file intact rather than half of
/// a new one. A file that can't be read is treated as missing, and a copy is
/// kept beside it so nothing the user had is silently lost.
/// </remarks>
public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Read<T>(string path, Func<T> fallback)
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Options) ?? fallback();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Copy(path, path + ".unreadable", overwrite: true);
            }
            catch (Exception)
            {
                // Keeping a copy is a courtesy; failing to is not a reason to stop.
            }
            return fallback();
        }
    }

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, value, Options);
        }
        File.Move(temp, path, overwrite: true);
    }
}
