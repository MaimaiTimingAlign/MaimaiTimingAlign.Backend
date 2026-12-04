using System.Numerics;

namespace MaimaiTimingAlign.Core;

internal static class SpectralContrastMatcher
{
    public const string Algorithm = "spectralContrast";

    public static Evidence[] Match(List<Spectrum> source, List<Spectrum> video, Action<double> progress, CancellationToken token)
    {
        int width = Math.Min(800, Math.Min(source.Count, video.Count) / 3);
        if (width < 300) return [];
        int count = Math.Min(16, source.Count / width);
        var live = video.Select(frame => frame.Contrast).ToArray();
        int origin = source.Count - width;
        var totals = new float[origin + live.Length - width + 1];
        var passages = new (Window Window, float[] Scores)[count];
        for (int n = 0; n < count; n++)
        {
            int start = (int)((2L * n + 1) * source.Count / (2 * count)) - width / 2;
            var window = new Window(start, width);
            var scores = Compare(source, window, live, token);
            passages[n] = (window, scores);
            for (int i = 0; i < scores.Length; i++)
                totals[origin - start + i] += Math.Clamp(scores[i], -5, 8);
            progress((n + 1.0) / count);
        }

        // Strong taps can hide different notes in each passage. Accumulate weak
        // agreement at a common offset, capping any one passage's contribution.
        float best = totals.Max();
        float scale = MathF.Sqrt(count);
        if (best < 6 * scale) return [];
        int index = Array.IndexOf(totals, best);
        int low = Math.Max(0, index - 10), high = Math.Min(totals.Length - 1, index + 10);
        Array.Fill(totals, float.NegativeInfinity, low, high - low + 1);
        if (best - totals.Max() < 1.5f * scale) return [];

        var hits = new List<Evidence>();
        foreach (var (window, scores) in passages)
        {
            int at = index - origin + window.Start;
            if ((uint)at >= (uint)scores.Length || scores[at] < 2.5f) continue;
            int local = at;
            for (int i = Math.Max(0, at - 4); i <= Math.Min(scores.Length - 1, at + 4); i++)
                if (scores[i] > scores[local]) local = i;
            hits.Add(new(window, local - window.Start, Math.Min(1, scores[local] / 8), Algorithm));
        }
        return hits.Count >= 3 ? hits.ToArray() : [];
    }

    private static float[] Compare(List<Spectrum> source, Window window, ulong[] live, CancellationToken token)
    {
        const int stride = 2;
        var scores = new float[live.Length - window.Length + 1];
        var template = new ulong[(window.Length + stride - 1) / stride];
        for (int j = 0; j < template.Length; j++) template[j] = source[window.Start + j * stride].Contrast;
        double sum = 0, squared = 0;
        for (int i = 0; i < scores.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            int agreement = 0;
            for (int j = 0; j < template.Length; j++)
            {
                ulong a = template[j], b = live[i + j * stride];
                if (a != 0 && b != 0) agreement += 32 - BitOperations.PopCount(a ^ b);
            }
            float score = agreement / (32f * template.Length);
            scores[i] = score;
            sum += score;
            squared += (double)score * score;
        }

        // Standardize against this passage's background agreement at other placements.
        double mean = sum / scores.Length;
        double deviation = Math.Sqrt(Math.Max(0.000004, squared / scores.Length - mean * mean));
        for (int i = 0; i < scores.Length; i++) scores[i] = (float)((scores[i] - mean) / deviation);
        return scores;
    }
}
