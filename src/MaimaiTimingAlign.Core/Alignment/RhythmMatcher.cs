using System.Numerics;

namespace MaimaiTimingAlign.Core;

internal static class RhythmMatcher
{
    public static (Evidence[][] Matches, bool OnsetOnly) Match(List<Spectrum> source, List<Spectrum> video,
        Action<double> progress, CancellationToken token)
    {
        // Independent 3–8 second passages distinguish a chart pattern from a single burst of taps.
        int width = Math.Min(800, Math.Min(source.Count, video.Count) / 3);
        width -= width % Vector<float>.Count;
        if (width < 300) return ([], false);
        int count = Math.Min(16, source.Count / width);
        var windows = new Window[count];
        var live = video.Select(frame => frame.Onset).ToArray();
        var inverseNorm = new float[live.Length - width + 1];
        double sum = 0, squared = 0;
        for (int i = 0; i < live.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            sum += live[i];
            squared += (double)live[i] * live[i];
            if (i >= width)
            {
                sum -= live[i - width];
                squared -= (double)live[i - width] * live[i - width];
            }
            if (i < width - 1) continue;
            double varianceSum = squared - sum * sum / width;
            if (varianceSum > 0.001 * width) inverseNorm[i - width + 1] = (float)(1 / Math.Sqrt(varianceSum));
        }

        // Index by signed offset + origin so a recording starting mid-song is searchable.
        int origin = source.Count - width;
        var totals = new float[origin + inverseNorm.Length];
        var correlations = new float[count][];
        for (int n = 0; n < count; n++)
        {
            // Center each passage in its share of the song. An incomplete count-in
            // can then drop out without moving much of the evidence onto a boundary.
            int start = (int)((2L * n + 1) * source.Count / (2 * count)) - width / 2;
            windows[n] = new(start, width);
            var template = new float[width];
            for (int j = 0; j < width; j++) template[j] = source[start + j].Onset;
            float mean = template.Average();
            for (int j = 0; j < width; j++) template[j] -= mean;
            var scores = correlations[n] = new float[inverseNorm.Length];
            float norm = MathF.Sqrt(Dot(template, template, 0));
            if (norm * norm > 0.001f * width)
            {
                for (int j = 0; j < width; j++) template[j] /= norm;
                for (int i = 0; i < scores.Length; i++)
                {
                    if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                    scores[i] = Dot(template, live, i) * inverseNorm[i];
                    totals[origin + i - start] += scores[i];
                }
            }
            progress((n + 1.0) / count);
        }

        // Repeated beats produce several plausible lags. Use the residual band agreement
        // to resolve them, and abstain if another beat position explains the audio as well.
        var peaks = new List<(float Strength, Evidence[] Hits)>();
        int strongestOnsetOffset = 0;
        for (int peak = 0; peak < 32; peak++)
        {
            token.ThrowIfCancellationRequested();
            float total = totals.Max();
            if (total < count * 0.10f) break;
            int index = Array.IndexOf(totals, total);
            int offset = index - origin;
            if (peak == 0) strongestOnsetOffset = offset;
            var hits = new List<Evidence>();
            float score = 0;
            int compared = 0;
            for (int n = 0; n < count; n++)
            {
                var w = windows[n];
                int at = w.Start + offset;
                if ((uint)at >= (uint)inverseNorm.Length) continue;
                float rhythm = correlations[n][at];
                // Played taps may lead or lag the recorded music by a few frames.
                float bands = float.MinValue;
                for (int delta = Math.Max(-4, -at); delta <= Math.Min(4, inverseNorm.Length - 1 - at); delta++)
                    bands = Math.Max(bands, Matchers.Correlate(source, video, w, offset + delta, 2));
                float strength = rhythm + bands;
                score += strength;
                compared++;
                if (rhythm < 0.10f || strength < 0.16f) continue;
                // Measure each passage's own peak for placement and drift reporting.
                int local = LocalPeak(correlations[n], at);
                hits.Add(new(w, local - w.Start, Math.Clamp(strength, 0, 1), "rhythm"));
            }
            // A repeated pattern must not win solely because a selection boundary
            // gives it one more window than the same pattern a beat later.
            score /= Math.Max(compared, count * 0.7f);
            peaks.Add((score, hits.ToArray()));
            int low = Math.Max(0, index - 10), high = Math.Min(totals.Length - 1, index + 10);
            Array.Fill(totals, 0f, low, high - low + 1);
        }
        // A nearby cabinet or a repeated passage can supply a second distinct match.
        // Keep both for review if the group stands out from ordinary beat aliases.
        var ranked = peaks.OrderByDescending(p => p.Strength).ToArray();
        if (ranked.Length == 0) return ([], false);
        float margin = Math.Max(0.02f, 0.08f * ranked[0].Strength);
        for (int i = 0; i < Math.Min(3, ranked.Length); i++)
        {
            if (ranked[i].Strength < 0.16f || ranked[i].Hits.Length < 3 || ranked[0].Strength - ranked[i].Strength >= margin) break;
            if (i + 1 == ranked.Length || ranked[i].Strength - ranked[i + 1].Strength >= margin)
                return (ranked.Take(i + 1).Select(p => p.Hits).ToArray(), false);
        }
        var onsets = MatchOnsets(windows, correlations, strongestOnsetOffset, token);
        return onsets.Length > 0 ? ([onsets], true) : ([], false);
    }

    private static Evidence[] MatchOnsets(Window[] windows, float[][] correlations, int offset, CancellationToken token)
    {
        // Chart hits and cabinet buttons can share their timing even when their spectra differ.
        // Use the strongest accumulated onset correlation, then challenge it at every other lag.
        var hits = new List<Evidence>();
        int length = correlations[0].Length, compared = 0;
        float total = 0;
        for (int n = 0; n < windows.Length; n++)
        {
            var w = windows[n];
            int at = w.Start + offset;
            if ((uint)at >= (uint)length) continue;
            float rhythm = correlations[n][at];
            total += rhythm;
            compared++;
            if (rhythm < 0.16f) continue;
            int local = LocalPeak(correlations[n], at);
            hits.Add(new(w, local - w.Start, rhythm, "rhythm"));
        }
        if (hits.Count < Math.Max(3, (compared + 1) / 2) || total < 0.20f * compared) return [];

        for (int other = -windows[^1].Start; other < length - windows[0].Start; other++)
        {
            if ((other & 1023) == 0) token.ThrowIfCancellationRequested();
            if (Math.Abs(other - offset) <= 10) continue;
            float otherTotal = 0, difference = 0;
            int shared = 0;
            for (int n = 0; n < windows.Length; n++)
            {
                int start = windows[n].Start;
                if ((uint)(start + other) >= (uint)length) continue;
                float rival = correlations[n][start + other];
                otherTotal += rival;
                if ((uint)(start + offset) >= (uint)length) continue;
                difference += correlations[n][start + offset] - rival;
                shared++;
            }
            // On comparable overlaps, an extra window at the selection edge must not
            // break a tie between identical beats. Distant repeats compete by total support.
            bool comparable = shared >= 3 && shared >= 0.7f * compared;
            float gap = comparable ? difference : total - otherTotal;
            if (gap < 0.06f * MathF.Sqrt(comparable ? shared : compared)) return [];
        }
        return hits.ToArray();
    }

    private static int LocalPeak(float[] scores, int at)
    {
        int local = at;
        for (int i = Math.Max(0, at - 4); i <= Math.Min(scores.Length - 1, at + 4); i++)
            if (scores[i] > scores[local]) local = i;
        return local;
    }

    private static float Dot(float[] template, float[] values, int start)
    {
        var sum = Vector<float>.Zero;
        for (int i = 0; i < template.Length; i += Vector<float>.Count)
            sum += new Vector<float>(template, i) * new Vector<float>(values, start + i);
        return Vector.Sum(sum);
    }
}
