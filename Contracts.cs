using System.Text.Json.Serialization;

namespace Backend;

public sealed class MediaException(string message) : Exception(message);
public sealed record Selection(long? StartUs = null, long? EndUs = null);
public sealed record Interval(long StartUs, long EndUs)
{
    public long DurationUs => EndUs - StartUs;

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
public sealed record AnalysisRequest(Guid VideoId, Guid SourceId, Selection? VideoRange = null,
    Selection? SourceRange = null, string Algorithm = "combined");
public sealed record Mix(Guid VideoId, Guid SourceId, [property: JsonRequired] long VideoStartUs, Selection? SourceRange = null,
    double LiveGain = 1, double SourceGain = 1);
public sealed record PreviewRequest(Mix Mix, string Checkpoint = "early", long? StartUs = null, long DurationUs = 8_000_000);
public sealed record ExportRequest(Mix Mix, bool Confirmed);
public sealed record Candidate(Guid Id, long VideoStartUs, double Score, Interval[] SourceCoverage,
    long MatchedUs, long SourceDurationUs, bool TailMatched, string Status, long? EarlyLateDifferenceUs,
    string[] Algorithms, bool FitsVideo);
public sealed record AnalysisResult(AnalysisRequest Settings, Interval VideoRange, Interval SourceRange,
    Candidate[] Candidates, Guid? SelectedCandidateId, string? Diagnostic);
public sealed record JobTicket(Guid Id);
public sealed record JobView(Guid Id, string Kind, string Status, int Progress, string? Error,
    AnalysisResult? Analysis, string? DownloadUrl);

[JsonSerializable(typeof(MediaInfo))]
[JsonSerializable(typeof(AnalysisRequest))]
[JsonSerializable(typeof(PreviewRequest))]
[JsonSerializable(typeof(ExportRequest))]
[JsonSerializable(typeof(JobTicket))]
[JsonSerializable(typeof(JobView))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class ApiJson : JsonSerializerContext;
