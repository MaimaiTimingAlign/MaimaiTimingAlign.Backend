using Backend;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new RollingFileLoggerProvider(Path.Combine(builder.Environment.ContentRootPath, "logs"), TimeSpan.FromDays(3)));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJson.Default));
builder.Services.AddSingleton(new MediaProcessor(builder.Configuration["Media:ffmpeg"] ?? "ffmpeg",
    builder.Configuration["Media:ffprobe"] ?? "ffprobe"));
builder.Services.AddSingleton<MediaStore>();
builder.Services.AddSingleton<JobQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobQueue>());

var app = builder.Build();
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (MediaException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        await context.Response.WriteAsync(ex.Message, context.RequestAborted);
    }
});

var api = app.MapGroup("/api");
api.MapPost("/media", async (HttpContext http, string? name, MediaStore store, IConfiguration config, ILoggerFactory loggerFactory, CancellationToken token) =>
{
    if (!string.Equals(http.Request.ContentType?.Split(';')[0].Trim(), "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = config.GetValue<long?>("Media:MaxUploadBytes") ?? 16L * 1024 * 1024 * 1024;
    var media = await store.Upload(http.Request.Body, name, token);
    loggerFactory.CreateLogger("MediaImport").LogInformation("Operation {OperationId}: imported media {MediaId} ({FileName}, {DurationUs} us)", OperationId(http), media.Id, media.Name, media.DurationUs);
    return (IResult)TypedResults.Created($"/api/media/{media.Id}", media);
});
api.MapGet("/media/{id:guid}", (Guid id, MediaStore store) => TypedResults.Ok(store.Get(id)));
api.MapGet("/media/{id:guid}/file", (Guid id, MediaStore store) =>
{
    var media = store.Get(id);
    var path = store.Input(id);
    return Results.File(path, media.ContentType, enableRangeProcessing: true);
});

api.MapPost("/analyses", (AnalysisRequest request, MediaProcessor processor, MediaStore store, JobQueue jobs, HttpContext http, ILoggerFactory loggerFactory) =>
{
    var input = new AnalysisSettings(store.Resolve(request.VideoId), store.Resolve(request.SourceId), request.VideoRange, request.SourceRange, request.Algorithm);
    processor.Validate(input);
    var operationId = OperationId(http);
    loggerFactory.CreateLogger("Alignment").LogInformation("Operation {OperationId}: matching started for video {VideoId}, source {SourceId}, algorithm {Algorithm}", operationId, request.VideoId, request.SourceId, request.Algorithm);
    return jobs.Submit("analysis", operationId, async (_, progress, token) =>
    {
        var result = await processor.AnalyzeAsync(input, progress, token);
        return new(request, result.VideoRange, result.SourceRange, result.Candidates, result.SelectedCandidateId, result.Diagnostic);
    });
});

api.MapPost("/previews", async (PreviewRequest request, HttpContext http, MediaProcessor processor, MediaStore store, CancellationToken token) =>
{
    var preview = await processor.CreatePreviewAsync(store.Resolve(request.Mix), request.Checkpoint, request.StartUs, request.DurationUs, token);
    http.Response.RegisterForDispose(preview);
    http.Response.Headers["X-Video-Start-Us"] = preview.Window.StartUs.ToString();
    http.Response.Headers["X-Video-End-Us"] = preview.Window.EndUs.ToString();
    return Results.File(preview.Path, "audio/wav");
});

api.MapPost("/exports", (ExportRequest request, MediaProcessor processor, MediaStore store, JobQueue jobs, HttpContext http, ILoggerFactory loggerFactory) =>
{
    if (!request.Confirmed) throw new MediaException("Confirm the placement before exporting.");
    var mix = store.Resolve(request.Mix);
    processor.Validate(mix);
    var operationId = OperationId(http);
    loggerFactory.CreateLogger("Export").LogInformation("Operation {OperationId}: export started for video {VideoId}, source {SourceId}", operationId, request.Mix.VideoId, request.Mix.SourceId);
    return jobs.Submit("export", operationId, async (id, progress, token) =>
    {
        await processor.ExportAsync(mix, store.Output(id), progress, token: token);
        return null;
    });
});
api.MapGet("/exports/{id:guid}/file", (Guid id, MediaStore store) =>
    File.Exists(store.Output(id)) ? Results.File(store.Output(id), "video/mp4", "aligned.mp4", enableRangeProcessing: true) : Results.NotFound());

api.MapGet("/jobs/{id:guid}", (Guid id, JobQueue jobs) => jobs.Find(id) is { } job ? Results.Ok(job.Snapshot()) : Results.NotFound());
api.MapDelete("/jobs/{id:guid}", (Guid id, JobQueue jobs) =>
{
    if (jobs.Find(id) is not { } job) return Results.NotFound();
    job.Cancel();
    return Results.Ok(job.Snapshot());
});

app.Run();

static string OperationId(HttpContext http) =>
    http.Request.Headers.TryGetValue("X-Operation-Id", out var value) && !string.IsNullOrWhiteSpace(value)
        ? value.ToString()
        : "untracked";
