namespace MaimaiTimingAlign.Core;

public sealed class MediaException(string message) : Exception(message);
public sealed record Selection(long? StartUs = null, long? EndUs = null);
public sealed record Interval(long StartUs, long EndUs)
{
    public long DurationUs => EndUs - StartUs;

    public bool CanPlaceAt(long videoStartUs, long videoDurationUs) =>
        videoStartUs > -DurationUs && videoStartUs <= videoDurationUs - DurationUs;

    public Interval TrimBeforeRecording(long videoStartUs) => videoStartUs >= 0 ? this
        : new(videoStartUs <= -DurationUs ? EndUs : StartUs - videoStartUs, EndUs);

    public static Interval Resolve(Selection? selection, long durationUs)
    {
        var range = new Interval(selection?.StartUs ?? 0, selection?.EndUs ?? durationUs);
        if (range.StartUs < 0 || range.EndUs > durationUs || range.EndUs <= range.StartUs)
            throw new MediaException("Selection must be a non-empty interval inside the media timeline.");
        return range;
    }
}

public sealed record MediaStream(int Index, string Type, string Codec, long? StartUs, long? DurationUs,
    int? SampleRate, int? Channels, int? Width, int? Height, bool AttachedPicture, bool Default);
public sealed record MediaInfo(Guid Id, string Name, long DurationUs, long TimestampOriginUs,
    int AudioIndex, int? VideoIndex, MediaStream[] Streams, string ContentType = "application/octet-stream");
public sealed record Candidate(Guid Id, long VideoStartUs, double Score, Interval[] SourceCoverage,
    long MatchedUs, long SourceDurationUs, bool TailMatched, string Status, long? EarlyLateDifferenceUs,
    string[] Algorithms, bool FitsVideo)
{
    public string? CoverageStatus { get; init; }
    public string[] ReviewReasons { get; init; } = [];
}
public sealed record AnalysisResult(Interval VideoRange, Interval SourceRange,
    Candidate[] Candidates, Guid? SelectedCandidateId, string? Diagnostic);

public sealed record LocalMedia(string Path, MediaInfo Info)
{
    internal void RequireVideo()
    {
        if (Info.VideoIndex == null) throw new MediaException("Recording has no video track.");
    }
}

public sealed record AnalysisSettings(LocalMedia Video, LocalMedia Source, Selection? VideoRange = null,
    Selection? SourceRange = null, string Algorithm = "combined");
public sealed record MixSettings(LocalMedia Video, LocalMedia Source, long VideoStartUs, Selection? SourceRange = null,
    double LiveGain = 1, double SourceGain = 1);

public sealed class PreviewFile : IDisposable
{
    internal PreviewFile(string path, Interval window) => (Path, Window) = (path, window);
    public string Path { get; }
    public Interval Window { get; }
    public void Dispose() => File.Delete(Path);
}
