using System.Text.Json.Nodes;

namespace OpenRevelare.Core;

/// <summary>Reusable finishing settings with the same semantics as the project scene fields.</summary>
public sealed record ScenePreset(string Name, DateTimeOffset CreatedAt, FrameParams Params)
{
    public void Save(string path)
    {
        var data = new JsonObject { ["version"] = 1, ["name"] = Name, ["date"] = CreatedAt };
        ProjectCodec.WriteScene(data, Params);
        AtomicFile.WriteAllText(path, data.ToJsonString());
    }

    public static ScenePreset Load(string path)
    {
        var data = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        if (data?["version"]?.GetValue<int>() != 1 ||
            data["name"]?.GetValue<string>() is not { } name || string.IsNullOrWhiteSpace(name) ||
            data["date"]?.GetValue<DateTimeOffset>() is not { } date)
            throw new InvalidDataException(CoreText.T("无法读取成片预设。"));
        var parameters = new FrameParams();
        ProjectCodec.ReadScene(data, parameters);
        return new ScenePreset(name, date, parameters);
    }
}
