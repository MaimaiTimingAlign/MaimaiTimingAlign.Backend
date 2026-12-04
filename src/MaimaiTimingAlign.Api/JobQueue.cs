using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Backend;

internal sealed class MediaJob(string kind, string operationId, Func<Guid, Action<int>, CancellationToken, Task<AnalysisResult?>> work)
{
    public Guid Id { get; } = Guid.NewGuid();
    private readonly object gate = new();
    private readonly CancellationTokenSource cancellation = new();
    private string status = "queued";
    private string? error;
    private AnalysisResult? analysis;
    private int progress;

    public JobView Snapshot()
    {
        lock (gate) return new(Id, kind, status, progress, error, analysis,
            kind == "export" && status == "succeeded" ? $"/api/exports/{Id}/file" : null);
    }

    public void Cancel()
    {
        lock (gate)
        {
            if (status is not ("running" or "queued")) return;
            status = status == "queued" ? "cancelled" : "cancelling";
            cancellation.Cancel();
        }
    }

    public async Task Run(CancellationToken stopping, ILogger logger)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancellation.Token);
        try
        {
            lock (gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                status = "running";
            }
            var result = await work(Id, value => { lock (gate) progress = Math.Clamp(value, progress, 99); }, linked.Token);
            lock (gate)
            {
                // A successful export has already committed its file in Core.
                if (kind != "export") linked.Token.ThrowIfCancellationRequested();
                analysis = result;
                progress = 100;
                status = "succeeded";
            }
            logger.LogInformation("Operation {OperationId}: {Kind} job {JobId} succeeded", operationId, kind, Id);
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                status = linked.IsCancellationRequested ? "cancelled" : "failed";
                if (status == "failed") error = ex is MediaException ? ex.Message : "Media processing failed. See the server log.";
            }
            if (!linked.IsCancellationRequested) logger.LogWarning(ex, "Operation {OperationId}: {Kind} job {JobId} failed", operationId, kind, Id);
            else logger.LogInformation("Operation {OperationId}: {Kind} job {JobId} was cancelled", operationId, kind, Id);
        }
        finally
        {
            cancellation.Dispose();
        }
    }
}

internal sealed class JobQueue(ILogger<JobQueue> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, MediaJob> jobs = new();
    private readonly Channel<MediaJob> queue = Channel.CreateBounded<MediaJob>(new BoundedChannelOptions(16) { SingleReader = true });

    public MediaJob? Find(Guid id) => jobs.GetValueOrDefault(id);

    public IResult Submit(string kind, string operationId, Func<Guid, Action<int>, CancellationToken, Task<AnalysisResult?>> work)
    {
        var job = new MediaJob(kind, operationId, work);
        jobs.TryAdd(job.Id, job);
        if (!queue.Writer.TryWrite(job))
        {
            jobs.TryRemove(job.Id, out _);
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        return TypedResults.Accepted($"/api/jobs/{job.Id}", new JobTicket(job.Id));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken)) await job.Run(stoppingToken, logger);
    }
}
