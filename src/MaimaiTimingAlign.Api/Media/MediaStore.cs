using System.Text.Json;

namespace Backend;

internal sealed class MediaStore(IConfiguration config, MediaProcessor processor)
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
            var info = (await processor.OpenMediaAsync(path, token, id, Path.GetFileName(name) ?? "media")).Info;
            await File.WriteAllBytesAsync(metadata, JsonSerializer.SerializeToUtf8Bytes(info, ApiJson.Default.MediaInfo), token);
            File.Move(metadata, Metadata(id));
            return info;
        }
        catch { File.Delete(path); throw; }
        finally { File.Delete(metadata); }
    }

    public LocalMedia Resolve(Guid id) => new(Input(id), Get(id));

    public MixSettings Resolve(Mix? mix)
    {
        if (mix is null) throw new MediaException("Mix parameters are required.");
        return new(Resolve(mix.VideoId), Resolve(mix.SourceId), mix.VideoStartUs, mix.SourceRange, mix.LiveGain, mix.SourceGain);
    }
}
