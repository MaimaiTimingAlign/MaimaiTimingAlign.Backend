namespace MaimaiTimingAlign.Core;

public sealed class MediaProcessor
{
    private readonly MediaTools tools;
    private readonly Mixer mixer;
    private readonly AlignmentService alignment;

    public MediaProcessor(string ffmpeg = "ffmpeg", string ffprobe = "ffprobe")
    {
        tools = new(ffmpeg, ffprobe);
        mixer = new(tools);
        alignment = new(tools);
    }

    public async Task<LocalMedia> OpenMediaAsync(string path, CancellationToken token = default,
        Guid? id = null, string? displayName = null)
    {
        path = Path.GetFullPath(path);
        var info = await tools.Probe(id ?? Guid.NewGuid(), displayName ?? Path.GetFileName(path), path, token);
        return new(path, info);
    }

    public void Validate(AnalysisSettings settings) => AlignmentService.Resolve(settings);
    public void Validate(MixSettings settings) => Mixer.Resolve(settings);

    public Task<AnalysisResult> AnalyzeAsync(AnalysisSettings settings, Action<int> progress, CancellationToken token = default) =>
        alignment.Analyze(AlignmentService.Resolve(settings), progress, token);

    public async Task<PreviewFile> CreatePreviewAsync(MixSettings mix, string checkpoint = "early", long? startUs = null,
        long durationUs = 8_000_000, CancellationToken token = default)
    {
        var placement = Mixer.Resolve(mix);
        var window = Mixer.PreviewWindow(placement, checkpoint, startUs, durationUs);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.tmp.wav");
        try
        {
            await mixer.Render(placement, window, true, path, _ => { }, token);
            token.ThrowIfCancellationRequested();
            return new(path, window);
        }
        catch { File.Delete(path); throw; }
    }

    public Task ExportEditAsync(LocalMedia product, MixSettings original, IReadOnlyList<Interval> cuts,
        IReadOnlyList<Interval> mutes, string target, bool overwrite, CancellationToken token)
    {
        product.RequireVideo();
        var duration = product.Info.DurationUs;
        var removed = Merge(cuts, duration);
        var muted = Merge(mutes, duration);
        if (removed.Sum(r => r.DurationUs) == duration) throw new MediaException("请至少保留一段画面。");
        return WriteOutputAsync(target, overwrite, [product.Path, original.Video.Path, original.Source.Path], async temp =>
        {
            var args = new List<string> { "-nostdin", "-v", "error", "-xerror", "-y", "-copyts", "-start_at_zero" };
            args.AddRange(MediaTools.Input(product.Path));
            args.AddRange(["-map", $"0:{product.Info.VideoIndex}", "-map", $"0:{product.Info.AudioIndex}"]);
            static string Inside(Interval r) => $"gte(t,{MediaTools.Seconds(r.StartUs)})*lt(t,{MediaTools.Seconds(r.EndUs)})";
            var audio = new List<string>();
            if (muted.Count > 0) audio.Add($"aeval='if({string.Join('+', muted.Select(Inside))},0,val(ch))':c=same");
            if (removed.Count > 0)
            {
                // Keep the original spacing of the surviving frames, including variable frame rates.
                var shift = string.Join('+', removed.Select(r => $"gte(PTS*TB,{MediaTools.Seconds(r.EndUs)})*{MediaTools.Seconds(r.DurationUs)}"));
                args.AddRange(["-vf", $"select='not({string.Join('+', removed.Select(Inside))})',setpts='PTS-({shift})/TB'",
                    "-c:v", "libx264", "-preset", "veryfast", "-fps_mode", "vfr"]);
                // Trim in samples before joining so that cuts inside an AAC frame stay in sync.
                var kept = new List<Interval>();
                long start = 0;
                foreach (var cut in removed)
                {
                    if (start < cut.StartUs) kept.Add(new(start, cut.StartUs));
                    start = cut.EndUs;
                }
                if (start < duration) kept.Add(new(start, duration));
                var labels = Enumerable.Range(0, kept.Count).Select(i => $"[part{i}]").ToArray();
                audio.Add($"asplit={kept.Count}{string.Concat(labels)}");
                var graph = string.Join(',', audio);
                for (int i = 0; i < kept.Count; i++)
                    graph += $";{labels[i]}atrim=start={MediaTools.Seconds(kept[i].StartUs)}:end={MediaTools.Seconds(kept[i].EndUs)},asetpts=PTS-STARTPTS[a{i}]";
                graph += ";" + string.Concat(Enumerable.Range(0, kept.Count).Select(i => $"[a{i}]")) + $"concat=n={kept.Count}:v=0:a=1";
                args.AddRange(["-af", graph]);
            }
            else
            {
                args.AddRange(["-c:v", "copy"]);
                if (audio.Count > 0) args.AddRange(["-af", audio[0]]);
            }
            args.AddRange(audio.Count > 0 ? ["-c:a", "aac", "-b:a", "256k"] : new[] { "-c:a", "copy" });
            args.AddRange(["-movflags", "+faststart", temp]);
            await tools.Run(false, args, stream => stream.CopyToAsync(Stream.Null, token), token);
        }, token);
    }

    private static List<Interval> Merge(IReadOnlyList<Interval> ranges, long duration)
    {
        var result = new List<Interval>();
        foreach (var range in ranges.OrderBy(r => r.StartUs))
        {
            if (range.StartUs < 0 || range.EndUs > duration || range.StartUs >= range.EndUs)
                throw new MediaException("选区超出成品范围。");
            if (result.Count > 0 && result[^1].EndUs >= range.StartUs)
                result[^1] = new(result[^1].StartUs, Math.Max(result[^1].EndUs, range.EndUs));
            else result.Add(range);
        }
        return result;
    }

    public async Task ExportAsync(MixSettings mix, string target, Action<int> progress,
        bool overwrite = false, CancellationToken token = default)
    {
        var placement = Mixer.Resolve(mix);
        await WriteOutputAsync(target, overwrite, [mix.Video.Path, mix.Source.Path],
            temp => mixer.Render(placement, new(0, mix.Video.Info.DurationUs), false, temp, progress, token), token);
    }

    private static async Task WriteOutputAsync(string target, bool overwrite, string[] inputs, Func<string, Task> render, CancellationToken token)
    {
        target = Path.GetFullPath(target);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var destination = ResolveLinks(target);
        if (inputs.Any(input => destination.Equals(ResolveLinks(input), comparison)))
            throw new MediaException("Export cannot replace an input file.");
        if (!overwrite && File.Exists(target)) throw new MediaException("Export target already exists.");
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $"{Guid.NewGuid():N}.tmp.mp4");
        try
        {
            await render(temp);
            token.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite);
        }
        finally { File.Delete(temp); }
    }

    private static string ResolveLinks(string path)
    {
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        if (parent == null) return full;
        var resolved = Path.Combine(ResolveLinks(parent), Path.GetFileName(full));
        FileSystemInfo entry = Directory.Exists(resolved) ? new DirectoryInfo(resolved) : new FileInfo(resolved);
        return entry.LinkTarget == null ? resolved : ResolveLinks(entry.ResolveLinkTarget(true)!.FullName);
    }
}
