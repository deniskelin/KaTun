using System.Text.Json;

namespace AppTun.WinUI.Services;

internal sealed record SavedWindowPlacement(
    int X,
    int Y,
    double LogicalWidth,
    double LogicalHeight,
    double Scale);

internal sealed class WindowPlacementStore(string dataDirectory)
{
    private readonly string _path = Path.Combine(dataDirectory, "window-placement.json");

    public SavedWindowPlacement? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var placement = JsonSerializer.Deserialize<SavedWindowPlacement>(File.ReadAllText(_path));
            return placement is
            {
                LogicalWidth: >= 400 and <= 4_000,
                LogicalHeight: >= 300 and <= 3_000,
                Scale: >= 0.5 and <= 5
            }
                ? placement
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void Save(SavedWindowPlacement placement)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(placement));
        File.Move(temporaryPath, _path, true);
    }
}
