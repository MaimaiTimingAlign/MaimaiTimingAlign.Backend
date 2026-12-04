global using MaimaiTimingAlign.Core;
using System.Text.Json.Serialization;

namespace Backend;

public sealed record AnalysisRequest(Guid VideoId, Guid SourceId, Selection? VideoRange = null,
    Selection? SourceRange = null, string Algorithm = "combined");
public sealed record Mix(Guid VideoId, Guid SourceId, [property: JsonRequired] long VideoStartUs, Selection? SourceRange = null,
    double LiveGain = 1, double SourceGain = 1);
public sealed record PreviewRequest(Mix Mix, string Checkpoint = "early", long? StartUs = null, long DurationUs = 8_000_000);
public sealed record ExportRequest(Mix Mix, bool Confirmed);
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
