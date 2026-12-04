using System.Globalization;

namespace MaimaiTimingAlign.Core;

internal sealed record Placement(LocalMedia Video, LocalMedia Source, Interval SourceRange, Interval Insert,
    double LiveGain, double SourceGain);

internal sealed class Mixer(MediaTools tools)
{
    public static Placement Resolve(MixSettings mix)
    {
        var video = mix.Video;
        var source = mix.Source;
        video.RequireVideo();
        var range = Interval.Resolve(mix.SourceRange, source.Info.DurationUs);
        if (!range.CanPlaceAt(mix.VideoStartUs, video.Info.DurationUs))
            throw new MediaException("The source must overlap the recording and end within it. Adjust the position or selection.");
        range = range.TrimBeforeRecording(mix.VideoStartUs);
        long start = Math.Max(0, mix.VideoStartUs);
        if (!double.IsFinite(mix.LiveGain) || !double.IsFinite(mix.SourceGain) ||
            mix.LiveGain is < 0 or > 16 || mix.SourceGain is < 0 or > 16)
            throw new MediaException("Gains must be linear factors between 0 (mute) and 16.");
        return new(video, source, range, new(start, start + range.DurationUs), mix.LiveGain, mix.SourceGain);
    }

    public static Interval PreviewWindow(Placement p, string checkpoint, long? startUs, long durationUs)
    {
        if (durationUs is <= 0 or > 30_000_000) throw new MediaException("Preview duration must be positive and at most 30 seconds.");
        var start = startUs ?? (checkpoint switch
        {
            "early" => p.Insert.StartUs,
            "late" => Math.Max(p.Insert.StartUs, p.Insert.EndUs - durationUs),
            _ => throw new MediaException("Checkpoint must be early or late.")
        });
        if (start < 0 || start >= p.Video.Info.DurationUs) throw new MediaException("Preview starts outside the recording.");
        return new(start, start + Math.Min(durationUs, p.Video.Info.DurationUs - start));
    }

    // The input PTS is relative to container start, not the first decoded audio frame.
    // first_pts fills a late stream start and apad covers a stream which ends before the picture.
    public static string Clip(Interval range, int rate) =>
        $"atrim=start={MediaTools.Seconds(range.StartUs)}:end={MediaTools.Seconds(range.EndUs)}," +
        $"asetpts=PTS-{MediaTools.Seconds(range.StartUs)}/TB,aresample={rate}:async=1:first_pts=0," +
        $"apad=whole_len={Samples(range.DurationUs, rate)},atrim=end_sample={Samples(range.DurationUs, rate)}";

    private static long Samples(long us, int rate) => (long)decimal.Round(us * (decimal)rate / 1_000_000, 0, MidpointRounding.AwayFromZero);

    public async Task Render(Placement p, Interval window, bool preview, string path, Action<int> progress, CancellationToken token)
    {
        var track = p.Video.Info.Streams.Single(s => s.Index == p.Video.Info.AudioIndex);
        int[] rates = [7350, 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000];
        int rate = rates.MinBy(r => Math.Abs(r - (track.SampleRate ?? 48000)));
        var format = $"aformat=sample_fmts=fltp:channel_layouts={Math.Clamp(track.Channels ?? 2, 1, 8)}c";
        var start = Math.Max(p.Insert.StartUs, window.StartUs);
        var end = Math.Min(p.Insert.EndUs, window.EndUs);
        var args = new List<string> { "-nostdin", "-v", "error", "-xerror", "-copyts", "-start_at_zero", "-y" };
        if (preview) args.AddRange(["-ss", MediaTools.Seconds(window.StartUs)]);
        args.AddRange(MediaTools.Input(p.Video.Path));
        var graph = $"[0:{p.Video.Info.AudioIndex}]{Clip(window, rate)},{format}";
        if (end > start)
        {
            long first = Samples(start - window.StartUs, rate);
            long last = Samples(end - window.StartUs, rate) - 1;
            var selected = new Interval(p.SourceRange.StartUs + start - p.Insert.StartUs, p.SourceRange.StartUs + end - p.Insert.StartUs);
            args.AddRange(["-ss", MediaTools.Seconds(selected.StartUs), .. MediaTools.Input(p.Source.Path)]);
            // A memoryless soft knee prevents overload without changing gain outside the insertion
            // or requiring limiter preroll when previewing from the middle of the song.
            var inside = $"between(n,{first},{last})";
            var peak = "sgn(val(ch))*(0.9+0.1*tanh((abs(val(ch))-0.9)/0.1))";
            graph += $",aeval='val(ch)*if({inside},{p.LiveGain.ToString("R", CultureInfo.InvariantCulture)},1)':c=same[live];" +
                $"[1:{p.Source.Info.AudioIndex}]{Clip(selected, rate)},{format},volume={p.SourceGain.ToString("R", CultureInfo.InvariantCulture)}," +
                $"adelay={first}S:all=1[song];[live][song]amix=inputs=2:duration=first:normalize=0," +
                $"aeval='if({inside}*gt(abs(val(ch)),0.9),{peak},val(ch))':c=same";
        }
        args.AddRange(["-filter_complex", graph + "[out]", "-map", "[out]"]);
        if (!preview) args.AddRange(["-map", $"0:{p.Video.Info.VideoIndex}"]);
        args.AddRange(preview ? ["-c:a", "pcm_s24le"] : new[] { "-c:a", "aac", "-b:a", "256k", "-movflags", "+faststart" });
        args.AddRange(["-t", MediaTools.Seconds(window.DurationUs), "-progress", "pipe:1", "-nostats"]);

        async Task Encode(string[] videoOptions)
        {
            await tools.Run(false, [.. args, .. videoOptions, path], async stream =>
            {
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(token) is { } line)
                    if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out long us))
                        progress((int)Math.Clamp(100.0 * us / window.DurationUs, 0, 99));
            }, token);
        }

        if (preview) { await Encode([]); return; }
        try { await Encode(["-c:v", "copy"]); }
        catch (MediaException e) when (e.Message.Contains("tag", StringComparison.OrdinalIgnoreCase) ||
                                        e.Message.Contains("not currently supported", StringComparison.OrdinalIgnoreCase))
        {
            await Encode(["-c:v", "libx264", "-preset", "veryfast", "-fps_mode", "passthrough"]);
        }
    }
}
