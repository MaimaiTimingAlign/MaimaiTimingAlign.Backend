namespace MaimaiTimingAlign.Core;

internal sealed record AnalysisInput(string Algorithm, LocalMedia Video, LocalMedia Source,
    Interval SearchRange, Interval SongRange);

internal sealed class AlignmentService(MediaTools tools)
{
    public static AnalysisInput Resolve(AnalysisSettings request)
    {
        if (request.Algorithm is not ("bands" or "fingerprint" or "combined"))
            throw new MediaException("Algorithm must be fingerprint, bands, or combined.");
        request.Video.RequireVideo();
        return new(request.Algorithm, request.Video, request.Source, Interval.Resolve(request.VideoRange, request.Video.Info.DurationUs),
            Interval.Resolve(request.SourceRange, request.Source.Info.DurationUs));
    }

    private async Task<List<Spectrum>> Decode(LocalMedia media, Interval range, Action<double> progress, CancellationToken token)
    {
        List<Spectrum> frames = [];
        await tools.Run(false, ["-nostdin", "-v", "error", "-xerror", "-copyts", "-start_at_zero", "-ss", MediaTools.Seconds(range.StartUs),
            .. MediaTools.Input(media.Path), "-map", $"0:{media.Info.AudioIndex}", "-af", Mixer.Clip(range, Spectrogram.Rate),
            "-ac", "1", "-f", "s16le", "pipe:1"], async stream =>
            frames = await new Spectrogram().Read(stream, range.DurationUs, progress, token), token);
        return frames;
    }

    public async Task<AnalysisResult> Analyze(AnalysisInput input, Action<int> progress, CancellationToken token)
    {
        var source = await Decode(input.Source, input.SongRange, p => progress((int)(10 * p)), token);
        var video = await Decode(input.Video, input.SearchRange, p => progress(10 + (int)(30 * p)), token);
        var windows = Matchers.Windows(source.Count);
        var algorithm = input.Algorithm;
        var runs = new List<Task<List<Evidence>>>();
        int[] percents = new int[2];
        void Report(int index, double value)
        {
            Volatile.Write(ref percents[index], (int)(value * 50));
            progress(40 + (Volatile.Read(ref percents[0]) + Volatile.Read(ref percents[1])) / (algorithm == "combined" ? 2 : 1));
        }
        if (algorithm != "bands") runs.Add(Task.Run(() => Matchers.Fingerprints(source, video, windows, p => Report(0, p), token), token));
        if (algorithm != "fingerprint") runs.Add(Task.Run(() => Matchers.Bands(source, video, windows, p => Report(1, p), token), token));
        var evidence = await Task.WhenAll(runs);
        progress(90);
        var candidates = Rank(input, source, video, evidence.SelectMany(batch => batch), token);
        if (candidates.Length == 0 && algorithm == "combined")
        {
            var (alternatives, onsetOnly) = RhythmMatcher.Match(source, video, p => progress(90 + (int)(5 * p)), token);
            var fallback = alternatives.Select(hits => Score(input, hits, ["rhythm"])).OfType<Candidate>().ToList();
            if (fallback.Count == 0 || onsetOnly)
            {
                var hits = SpectralContrastMatcher.Match(source, video, p => progress(95 + (int)(4 * p)), token);
                if (hits.Length > 0 && Score(input, hits, [SpectralContrastMatcher.Algorithm]) is { } music)
                {
                    // Keep distinct button and music placements for preview. Within local peak
                    // resolution prefer the actual music alignment if both placements fit.
                    fallback.RemoveAll(taps => (music.FitsVideo || !taps.FitsVideo) &&
                        Math.Abs(music.VideoStartUs - taps.VideoStartUs) <= 4 * Spectrogram.HopUs);
                    fallback.Add(music);
                }
            }
            if (fallback.Any(c => c.FitsVideo)) fallback.RemoveAll(c => !c.FitsVideo);
            candidates = fallback.OrderByDescending(c => c.Score).ToArray();
        }
        return new(input.SearchRange, input.SongRange, candidates, candidates.FirstOrDefault()?.Id,
            candidates.Length == 0 ? "No reliable match. Adjust the video search range or check the song version." : null);
    }

    private static Candidate[] Rank(AnalysisInput input, List<Spectrum> source, List<Spectrum> video,
        IEnumerable<Evidence> evidence, CancellationToken token)
    {
        // Refine each observation independently. A broad vote peak must not hide early/late drift.
        var bins = new Dictionary<int, List<Evidence>>();
        foreach (var hit in evidence)
        {
            token.ThrowIfCancellationRequested();
            var w = hit.Window;
            int low = Math.Max(-w.Start, hit.Offset - 6);
            int high = Math.Min(video.Count - w.Start - w.Length, hit.Offset + 6);
            float strength = -1;
            int best = hit.Offset;
            for (int offset = low; offset <= high; offset++)
            {
                var value = Matchers.Correlate(source, video, w, offset, 3);
                if (value > strength) { strength = value; best = offset; }
            }
            if (strength < (hit.Algorithm == "bands" ? 0.39f : 0.25f)) continue;
            var bin = (int)Math.Round(best / 10.0);
            if (!bins.TryGetValue(bin, out var list)) bins.Add(bin, list = []);
            list.Add(hit with { Offset = best, Strength = strength });
        }

        var candidates = new List<Candidate>();
        foreach (int bin in bins.Keys)
        {
            token.ThrowIfCancellationRequested();
            var local = new List<Evidence>();
            for (int near = bin - 2; near <= bin + 2; near++)
                if (bins.TryGetValue(near, out var hits)) local.AddRange(hits);
            var witnesses = local.GroupBy(hit => hit.Window).Select(group => group.MaxBy(hit => hit.Strength))
                .OrderBy(hit => hit.Window.Start).ToArray();
            if (witnesses.Length < 2 && (source.Count >= 60 || witnesses[0].Strength < 0.7f)) continue;
            var candidate = Score(input, witnesses, local.Select(h => h.Algorithm).Distinct().ToArray());
            if (candidate != null) candidates.Add(candidate);
        }

        var distinct = new List<Candidate>();
        foreach (var candidate in candidates.OrderByDescending(c => c.Score))
        {
            if (distinct.Any(c => Math.Abs(candidate.VideoStartUs - c.VideoStartUs) <= 500_000)) continue;
            distinct.Add(candidate);
            if (distinct.Count == 3) break;
        }
        return distinct.ToArray();
    }

    private static int Median(IEnumerable<int> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static Candidate? Score(AnalysisInput input, Evidence[] hits, string[] algorithms)
    {
        var source = input.SongRange;
        var search = input.SearchRange;
        var duration = source.DurationUs;
        int offset = Median(hits.Select(h => h.Offset));
        long position = search.StartUs + offset * Spectrogram.HopUs;
        var coverage = new List<Interval>();
        foreach (var hit in hits)
        {
            long start = Math.Max(hit.Window.Start * Spectrogram.HopUs, search.StartUs - position);
            long end = Math.Min((hit.Window.Start + hit.Window.Length - 1) * Spectrogram.HopUs + Spectrogram.FrameUs, duration);
            end = Math.Min(end, search.EndUs - position);
            if (end <= start) continue;
            var span = new Interval(source.StartUs + start, source.StartUs + end);
            if (coverage.Count > 0 && coverage[^1].EndUs >= span.StartUs)
                coverage[^1] = coverage[^1] with { EndUs = Math.Max(span.EndUs, coverage[^1].EndUs) };
            else coverage.Add(span);
        }
        long matched = coverage.Sum(c => c.DurationUs);
        if (matched < Math.Min(duration * 0.6, 4_000_000)) return null;
        // Scattered, unrelated best windows become frequent in long searches. Require
        // at least one sustained passage, unless much of the selection corroborates it.
        if (matched < duration * 0.35 && coverage.Max(c => c.DurationUs) < 3_000_000) return null;
        bool Overlaps(double from, double to) => coverage.Any(c => c.StartUs < source.StartUs + duration * to && c.EndUs > source.StartUs + duration * from);
        bool head = Overlaps(0, 0.12), middle = Overlaps(0.38, 0.62), tail = Overlaps(0.88, 1);
        double fraction = matched / (double)duration;
        bool full = position >= search.StartUs && position <= search.EndUs - duration && head && middle && tail && fraction >= 0.65;
        int[] early = hits.Where(h => h.Window.Start * Spectrogram.HopUs < duration / 3).Select(h => h.Offset).ToArray();
        int[] late = hits.Where(h => (h.Window.Start + h.Window.Length) * Spectrogram.HopUs > duration * 2 / 3).Select(h => h.Offset).ToArray();
        long? drift = early.Length > 0 && late.Length > 0 ? (Median(late) - Median(early)) * Spectrogram.HopUs : null;
        var reasons = new List<string>();
        if (algorithms.Contains("rhythm")) reasons.Add("rhythm");
        if (algorithms.Contains(SpectralContrastMatcher.Algorithm)) reasons.Add("spectralContrast");
        if (Math.Abs(drift ?? 0) >= 60_000) reasons.Add("earlyLateDrift");
        if (Median(hits.Select(h => Math.Abs(h.Offset - offset))) >= 5) reasons.Add("offsetSpread");
        bool review = reasons.Count > 0;
        string coverageStatus = full ? "complete" : "partial";
        int regions = (head ? 1 : 0) + (middle ? 1 : 0) + (tail ? 1 : 0);
        double score = (full ? 55 : 0) + 32 * fraction + 2 * regions + 7 * hits.Average(h => h.Strength) - (review ? 4 : 0);
        return new(Guid.NewGuid(), position, Math.Round(score, 2), coverage.ToArray(), matched, duration, tail,
            review ? "needsReview" : coverageStatus, drift, algorithms,
            source.CanPlaceAt(position, input.Video.Info.DurationUs))
        {
            CoverageStatus = coverageStatus,
            ReviewReasons = reasons.ToArray()
        };
    }
}
