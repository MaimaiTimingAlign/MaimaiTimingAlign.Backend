namespace MaimaiTimingAlign.Core;

internal readonly record struct Window(int Start, int Length);
internal readonly record struct Evidence(Window Window, int Offset, float Strength, string Algorithm);

internal static class Matchers
{
    public static Window[] Windows(int frames)
    {
        if (frames < 30) return [];
        // Smaller selections still need several independently located witnesses.
        var width = Math.Clamp(frames / 4, 30, 160);
        var windows = new List<Window>();
        for (int start = 0; start < frames; start += width)
        {
            var length = Math.Min(width, frames - start);
            if (length >= 30) windows.Add(new(start, length));
            else if (windows.Count > 0) windows.Add(new(frames - width, width));
        }
        return windows.ToArray();
    }

    internal static float Correlate(List<Spectrum> source, List<Spectrum> video, Window w, int offset, int stride)
    {
        float sum = 0;
        int count = 0;
        for (int i = w.Start; i < w.Start + w.Length; i += stride)
        {
            sum += source[i].Similarity(video[i + offset]);
            count++;
        }
        return sum / count;
    }

    public static List<Evidence> Bands(List<Spectrum> source, List<Spectrum> video, Window[] windows,
        Action<double> progress, CancellationToken token)
    {
        var matches = new List<Evidence>();
        var scores = new float[(video.Count + 4) / 5];
        foreach (var w in windows)
        {
            int used = 0;
            for (int start = 0; start + w.Length <= video.Count; start += 5)
            {
                if ((used & 1023) == 0) token.ThrowIfCancellationRequested();
                scores[used++] = Correlate(source, video, w, start - w.Start, 8);
            }
            for (int n = 0; n < 12 && used > 0; n++)
            {
                int best = 0;
                for (int i = 1; i < used; i++) if (scores[i] > scores[best]) best = i;
                if (scores[best] < 0.34f) break;
                matches.Add(new(w, best * 5 - w.Start, scores[best], "bands"));
                int lo = Math.Max(0, best - 6), hi = Math.Min(used, best + 7);
                Array.Fill(scores, -1, lo, hi - lo);
            }
            progress((w.Start + w.Length) / (double)source.Count);
        }
        return matches;
    }

    private static int Keys(List<Spectrum> frames, int anchor, int end, Span<int> keys)
    {
        int count = 0;
        var a = frames[anchor];
        for (int target = anchor + 8; target < end && target <= anchor + 24; target += 16)
        {
            var b = frames[target];
            for (int pair = 0; pair < 4; pair++)
            {
                int f1 = pair < 2 ? a.Peak1 : a.Peak2;
                int f2 = (pair & 1) == 0 ? b.Peak1 : b.Peak2;
                if (f1 != 0 && f2 != 0) keys[count++] = ((target - anchor) << 16) | ((f1 / 2) << 8) | (f2 / 2);
            }
        }
        return count;
    }

    public static List<Evidence> Fingerprints(List<Spectrum> source, List<Spectrum> video, Window[] windows,
        Action<double> progress, CancellationToken token)
    {
        const int commonKeyLimit = 384;
        var index = new Dictionary<int, List<int>>();
        Span<int> keys = stackalloc int[8];
        for (int t = 0; t < video.Count; t += 3)
        {
            if (t % 3000 == 0) { token.ThrowIfCancellationRequested(); progress(0.25 * t / video.Count); }
            int count = Keys(video, t, video.Count, keys);
            foreach (int key in keys[..count])
            {
                if (!index.TryGetValue(key, out var times)) index.Add(key, times = []);
                if (times.Count <= commonKeyLimit) times.Add(t);
            }
        }
        var matches = new List<Evidence>();
        foreach (var w in windows)
        {
            token.ThrowIfCancellationRequested();
            var votes = new Dictionary<int, float>();
            for (int i = w.Start; i < w.Start + w.Length; i += 3)
            {
                int count = Keys(source, i, w.Start + w.Length, keys);
                foreach (int key in keys[..count])
                {
                    if (!index.TryGetValue(key, out var hits) || hits.Count > commonKeyLimit) continue;
                    float weight = 1 / MathF.Log2(2 + hits.Count);
                    foreach (int hit in hits)
                    {
                        int bin = (int)Math.Round((hit - i) / 5.0);
                        votes[bin] = votes.GetValueOrDefault(bin) + weight;
                    }
                }
            }
            var peaks = new List<int>();
            foreach (var vote in votes.Where(v => v.Value >= Math.Max(2, w.Length * 0.035)).OrderByDescending(v => v.Value))
            {
                if (peaks.Any(p => Math.Abs(p - vote.Key) <= 5)) continue;
                peaks.Add(vote.Key);
                matches.Add(new(w, vote.Key * 5, Math.Min(1, vote.Value / (w.Length * 0.3f)), "fingerprint"));
                if (peaks.Count == 12) break;
            }
            progress(0.25 + 0.75 * (w.Start + w.Length) / source.Count);
        }
        return matches;
    }
}
