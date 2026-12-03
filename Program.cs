using Backend;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new RollingFileLoggerProvider(Path.Combine(builder.Environment.ContentRootPath, "logs"), TimeSpan.FromDays(3)));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJson.Default));
builder.Services.AddSingleton<MediaTools>();
builder.Services.AddSingleton<MediaStore>();
builder.Services.AddSingleton<AlignmentService>();
builder.Services.AddSingleton<Mixer>();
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

api.MapPost("/analyses", (AnalysisRequest request, AlignmentService service, JobQueue jobs, HttpContext http, ILoggerFactory loggerFactory) =>
{
    var input = service.Resolve(request);
    var operationId = OperationId(http);
    loggerFactory.CreateLogger("Alignment").LogInformation("Operation {OperationId}: matching started for video {VideoId}, source {SourceId}, algorithm {Algorithm}", operationId, request.VideoId, request.SourceId, request.Algorithm);
    return jobs.Submit("analysis", operationId, async (progress, token) => await service.Analyze(input, progress, token));
});

api.MapPost("/previews", async (PreviewRequest request, HttpContext http, Mixer mixer, MediaStore store, CancellationToken token) =>
{
    var placement = mixer.Resolve(request.Mix);
    var window = Mixer.PreviewWindow(placement, request);
    var path = store.Temp("wav");
    try
    {
        await mixer.Render(placement, window, true, path, _ => { }, token);
        http.Response.Headers["X-Video-Start-Us"] = window.StartUs.ToString();
        http.Response.Headers["X-Video-End-Us"] = window.EndUs.ToString();
        return Results.Stream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose), "audio/wav");
    }
    catch { File.Delete(path); throw; }
});

api.MapPost("/exports", (ExportRequest request, Mixer mixer, MediaStore store, JobQueue jobs, HttpContext http, ILoggerFactory loggerFactory) =>
{
    if (!request.Confirmed) throw new MediaException("Confirm the placement before exporting.");
    var placement = mixer.Resolve(request.Mix);
    var temp = store.Temp("mp4");
    var operationId = OperationId(http);
    loggerFactory.CreateLogger("Export").LogInformation("Operation {OperationId}: export started for video {VideoId}, source {SourceId}", operationId, request.Mix.VideoId, request.Mix.SourceId);
    return jobs.Submit("export", operationId, async (progress, token) =>
    {
        await mixer.Render(placement, new(0, placement.Video.DurationUs), false, temp, progress, token);
        return null;
    }, temp);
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
