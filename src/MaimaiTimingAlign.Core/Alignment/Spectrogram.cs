using System.Buffers.Binary;
using System.Numerics;

namespace MaimaiTimingAlign.Core;

internal readonly record struct Spectrum(Vector4 Low, Vector4 Mid, Vector4 High, byte Peak1, byte Peak2, float Onset, ulong Contrast)
{
    public float Similarity(in Spectrum other) => Vector4.Dot(Low, other.Low) + Vector4.Dot(Mid, other.Mid) + Vector4.Dot(High, other.High);
}

internal sealed class Spectrogram
{
    public const int Rate = 8000, Hop = 80, Size = 512;
    public const long HopUs = 10_000, FrameUs = 64_000;
    private readonly float[] samples = new float[Size], real = new float[Size], imaginary = new float[Size];
    private readonly float[] window = new float[Size], power = new float[Size / 2];
    private readonly float[] cosine = new float[Size / 2], sine = new float[Size / 2];
    private readonly int[] reversed = new int[Size];
    private readonly float[] average = new float[12];
    private readonly float[] previous = new float[12];
    private float onsetAverage;
    private readonly float[] contrastAverage = new float[64];
    private static readonly int[] Edges = [4, 7, 10, 14, 20, 28, 39, 54, 74, 101, 138, 188, 255];

    public Spectrogram()
    {
        for (int i = 0; i < Size; i++)
        {
            reversed[i] = (reversed[i >> 1] >> 1) | ((i & 1) * (Size >> 1));
            window[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / (Size - 1));
        }
        for (int i = 0; i < Size / 2; i++) (sine[i], cosine[i]) = MathF.SinCos(-2 * MathF.PI * i / Size);
    }

    public async Task<List<Spectrum>> Read(Stream pcm, long durationUs, Action<double> progress, CancellationToken token)
    {
        var frames = new List<Spectrum>();
        byte[] block = new byte[32768];
        int filled = 0, count;
        while ((count = await pcm.ReadAtLeastAsync(block, block.Length, false, token)) != 0)
        {
            for (int i = 0; i + 1 < count; i += 2)
            {
                samples[filled++] = BinaryPrimitives.ReadInt16LittleEndian(block.AsSpan(i)) / 32768f;
                if (filled != Size) continue;
                frames.Add(AnalyzeFrame(frames.Count == 0));
                Array.Copy(samples, Hop, samples, 0, Size - Hop);
                filled -= Hop;
            }
            progress(Math.Min(1, frames.Count * (double)HopUs / durationUs));
        }
        return frames;
    }

    private Spectrum AnalyzeFrame(bool first)
    {
        for (int i = 0; i < Size; i++) real[reversed[i]] = samples[i] * window[i];
        Array.Clear(imaginary);
        for (int width = 2; width <= Size; width *= 2)
        {
            int half = width / 2, step = Size / width;
            for (int start = 0; start < Size; start += width)
            for (int j = 0; j < half; j++)
            {
                int a = start + j, b = a + half, k = j * step;
                float r = real[b] * cosine[k] - imaginary[b] * sine[k];
                float im = real[b] * sine[k] + imaginary[b] * cosine[k];
                real[b] = real[a] - r; imaginary[b] = imaginary[a] - im;
                real[a] += r; imaginary[a] += im;
            }
        }
        for (int i = 0; i < power.Length; i++) power[i] = real[i] * real[i] + imaginary[i] * imaginary[i];
        Span<float> bands = stackalloc float[12];
        float mean = 0, flux = 0;
        for (int band = 0; band < bands.Length; band++)
        {
            float sum = 0;
            for (int k = Edges[band]; k < Edges[band + 1]; k++) sum += power[k];
            var energy = MathF.Log(0.001f + sum / (Edges[band + 1] - Edges[band]));
            if (!first) flux += Math.Max(0, energy - previous[band]);
            previous[band] = energy;
            if (first) average[band] = energy;
            bands[band] = energy - average[band];
            average[band] += 0.025f * bands[band];
            mean += bands[band];
        }
        float norm = 0;
        for (int i = 0; i < bands.Length; i++) { bands[i] -= mean / 12; norm += bands[i] * bands[i]; }
        float scale = 1 / MathF.Sqrt(Math.Max(norm, 1));
        var low = new Vector4(bands[..4]) * scale;
        var mid = new Vector4(bands[4..8]) * scale;
        var high = new Vector4(bands[8..]) * scale;
        int best = 0, next = 0;
        for (int k = Edges[0]; k < Edges[^1]; k++)
        {
            if (power[k] <= 0.01f || power[k] <= power[k - 1] || power[k] <= power[k + 1]) continue;
            if (best == 0 || power[k] > power[best]) { next = best; best = k; }
            else if (next == 0 || power[k] > power[next]) next = k;
        }
        // Positive spectral flux retains button attacks even when their timbre differs
        // from the chart audio. Limit the influence of isolated loud cabinet sounds.
        onsetAverage += 0.02f * (flux - onsetAverage);
        float onset = Math.Min(4, flux / Math.Max(0.25f, onsetAverage));
        return new(low, mid, high, (byte)best, (byte)next, onset, Contrast(first));
    }

    // A button strike raises many adjacent bins together. Subtract their local mean
    // in log power, then remove persistent coloration from the cabinet and microphone.
    private ulong Contrast(bool first)
    {
        Span<float> logPower = stackalloc float[72];
        for (int i = 0; i < logPower.Length; i++) logPower[i] = MathF.Log(power[8 + i] + 1e-7f);
        float sum = 0;
        for (int i = 0; i < 8; i++) sum += logPower[i];
        ulong bits = 0;
        for (int i = 0; i < contrastAverage.Length; i++)
        {
            sum += logPower[i + 8];
            float contrast = logPower[i + 4] - sum / 9;
            sum -= logPower[i];
            if (first) contrastAverage[i] = contrast;
            float change = contrast - contrastAverage[i];
            contrastAverage[i] += 0.05f * change;
            if (change > 0) bits |= 1UL << i;
        }
        return bits;
    }
}
