using System.Text.Json;

namespace Backend;

internal sealed class MediaStore(IConfiguration config, MediaTools tools)
{
    private readonly string root = Directory.CreateDirectory(config["Media:Directory"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MaimaiTimingAlign", "media")).FullName;

    public string Input(Guid id) => Path.Combine(root, $"{id:N}.media");
    public string Output(Guid id) => Path.Combine(root, $"{id:N}.mp4");
    public string Temp(string extension) => Path.Combine(root, $"{Guid.NewGuid():N}.tmp.{extension}");
    private string Metadata(Guid id) => Path.Combine(root, $"{id:N}.json");

    public MediaInfo Get(Guid id)
    {
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(Metadata(id)), ApiJson.Default.MediaInfo)!; }
        catch (FileNotFoundException) { throw new MediaException("Unknown media ID. Upload the file first."); }
    }

    public async Task<MediaInfo> Upload(Stream body, string? name, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var path = Input(id);
        var metadata = Temp("json");
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await body.CopyToAsync(file, token);
            var info = await tools.Probe(id, Path.GetFileName(name) ?? "media", path, token);
            await File.WriteAllBytesAsync(metadata, JsonSerializer.SerializeToUtf8Bytes(info, ApiJson.Default.MediaInfo), token);
            File.Move(metadata, Metadata(id));
            return info;
        }
        catch { File.Delete(path); throw; }
        finally { File.Delete(metadata); }
    }

    public MediaInfo Video(Guid id)
    {
        var info = Get(id);
        if (info.VideoIndex == null) throw new MediaException("Recording has no video track.");
        return info;
    }
}
