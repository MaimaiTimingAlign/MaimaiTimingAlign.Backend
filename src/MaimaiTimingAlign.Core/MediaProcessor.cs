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

    public async Task ExportAsync(MixSettings mix, string target, Action<int> progress,
        bool overwrite = false, CancellationToken token = default)
    {
        var placement = Mixer.Resolve(mix);
        target = Path.GetFullPath(target);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var destination = ResolveLinks(target);
        if (destination.Equals(ResolveLinks(mix.Video.Path), comparison) || destination.Equals(ResolveLinks(mix.Source.Path), comparison))
            throw new MediaException("Export cannot replace an input file.");
        if (!overwrite && File.Exists(target)) throw new MediaException("Export target already exists.");
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $"{Guid.NewGuid():N}.tmp.mp4");
        try
        {
            await mixer.Render(placement, new(0, mix.Video.Info.DurationUs), false, temp, progress, token);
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
