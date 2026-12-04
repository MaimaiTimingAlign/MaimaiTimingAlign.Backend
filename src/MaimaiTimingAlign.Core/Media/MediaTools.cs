using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace MaimaiTimingAlign.Core;

internal sealed class MediaTools(string ffmpeg, string ffprobe)
{
    // Only accept standalone media containers; uploaded playlists must not open other files.
    public static string[] Input(string path) => ["-protocol_whitelist", "file", "-format_whitelist",
        "mov,matroska,webm,avi,mpeg,mpegts,flv,asf,mp3,wav,flac,ogg,aac,aiff,ac3,eac3,caf,ape,wv", "-i", path];

    public static string Seconds(long us) => (us / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);

    public async Task Run(bool probe, IEnumerable<string> arguments, Func<Stream, Task> consume,
        CancellationToken token)
    {
        var tool = probe ? "ffprobe" : "ffmpeg";
        var start = new ProcessStartInfo(probe ? ffprobe : ffmpeg)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        token.ThrowIfCancellationRequested();
        try { process.Start(); }
        catch (Win32Exception) { throw new MediaException($"Cannot start {tool}. Install it or configure Media:{tool}."); }

        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        using var cancellation = token.Register(Stop);
        var errors = ReadErrorTail(process.StandardError);
        try
        {
            await consume(process.StandardOutput.BaseStream);
            await process.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            var error = await errors;
            if (process.ExitCode != 0) throw new MediaException($"{tool} failed: {error.Trim()}");
        }
        finally
        {
            Stop();
            await process.WaitForExitAsync();
            await errors;
        }
    }

    private static async Task<string> ReadErrorTail(StreamReader reader)
    {
        var tail = new System.Text.StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            tail.Append(buffer, 0, count);
            if (tail.Length > 4096) tail.Remove(0, tail.Length - 4096);
        }
        return tail.ToString();
    }

    public async Task<MediaInfo> Probe(Guid id, string name, string path, CancellationToken token)
    {
        using var output = new MemoryStream();
        await Run(true, ["-v", "error", "-show_streams", "-show_format", "-of", "json", .. Input(path)],
            stream => stream.CopyToAsync(output, token), token);
        using var json = JsonDocument.Parse(output.ToArray());
        var format = json.RootElement.GetProperty("format");
        var streams = json.RootElement.GetProperty("streams").EnumerateArray().Select(s =>
        {
            var flags = s.GetProperty("disposition");
            return new MediaStream(s.GetProperty("index").GetInt32(), Text(s, "codec_type"), Text(s, "codec_name"),
                Time(s, "start_time"), Time(s, "duration"), Number(s, "sample_rate"), Number(s, "channels"),
                Number(s, "width"), Number(s, "height"), Number(flags, "attached_pic") == 1, Number(flags, "default") == 1);
        }).ToArray();
        var tracks = streams.Where(s => !s.AttachedPicture).OrderByDescending(s => s.Default).ToArray();
        var audio = tracks.FirstOrDefault(s => s.Type == "audio") ?? throw new MediaException("Media has no audio track to analyze.");
        var video = tracks.FirstOrDefault(s => s.Type == "video");
        var origin = Time(format, "start_time") ?? 0;
        var duration = Time(format, "duration") ?? tracks.Where(s => s.DurationUs.HasValue)
            .Select(s => (s.StartUs ?? origin) - origin + s.DurationUs!.Value).DefaultIfEmpty().Max();
        if (duration <= 0) throw new MediaException("Cannot determine a positive media duration.");
        // Metadata alone does not establish that the selected track can be decoded.
        using var sample = new MemoryStream();
        await Run(false, ["-v", "error", "-nostdin", "-xerror", .. Input(path), "-map", $"0:{audio.Index}",
            "-frames:a", "1", "-ac", "1", "-f", "s16le", "pipe:1"], s => s.CopyToAsync(sample, token), token);
        if (sample.Length == 0) throw new MediaException("Audio track contains no decodable samples.");
        var contentType = Text(format, "format_name").Split(',')[0] switch
        {
            "mov" => video == null ? "audio/mp4" : "video/mp4",
            "matroska" when Path.GetExtension(name).Equals(".webm", StringComparison.OrdinalIgnoreCase) => video == null ? "audio/webm" : "video/webm",
            "matroska" => video == null ? "audio/x-matroska" : "video/x-matroska",
            "mpegts" => "video/mp2t", "mpeg" => "video/mpeg", "avi" => "video/x-msvideo",
            "mp3" => "audio/mpeg", "wav" => "audio/wav", "flac" => "audio/flac", "aac" => "audio/aac",
            "ogg" => video == null ? "audio/ogg" : "video/ogg", _ => "application/octet-stream"
        };
        return new(id, name, duration, origin, audio.Index, video?.Index, streams, contentType);
    }

    private static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.ToString() : "";
    private static int? Number(JsonElement e, string key) => int.TryParse(Text(e, key), out var n) ? n : null;
    private static long? Time(JsonElement e, string key) => decimal.TryParse(Text(e, key), NumberStyles.Float,
        CultureInfo.InvariantCulture, out var n) ? (long)decimal.Round(n * 1_000_000) : null;
}
