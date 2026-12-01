using NAudio.Wave;

namespace MeetingRecorder;

/// <summary>
/// Takes the speakers' sound out of the microphone for the videos' sound. When a call is played on speakers, the
/// microphone hears the other participants too, a little later than the system audio has them (their way out of the
/// speakers and back into the microphone took ~80 ms on a laptop), so the two files mixed as recorded play every word
/// of theirs twice: an echo. The meeting app cancels it for the call, but the microphone is recorded as the device
/// delivers it.
/// </summary>
/// <remarks>
/// Works on the finished files, so it can look ahead. First it finds, every <see cref="DelayStepSeconds"/> s, how late
/// the system audio arrives in the microphone (GCC-PHAT), which also says whether it arrives at all: a headset leaks
/// nothing, and the microphone is then left alone. Then it lowers each frequency of the microphone as far as it
/// matches the system audio at that delay (magnitude-squared coherence), which leaves the user's own voice, as it
/// matches nothing. This suppresses rather than subtracts the echo: on a laptop a subtracting (NLMS) filter took out
/// only ~5 dB, as the delay drifts and steps by tens of milliseconds during a call, while this takes out ~25 dB and
/// keeps the voice within ~3 dB where both talk at once.
/// </remarks>
static class EchoRemover
{
    // Delay search: GCC-PHAT on both files reduced to 8 kHz, over windows this long, this often.
    private const int Decimation = 6;
    private const double DelayWindowSeconds = 3;
    private const double DelayStepSeconds = 2;
    private const double MinDelaySeconds = -0.05;
    private const double MaxDelaySeconds = 0.4;
    // A window decides a delay only when its peak stands this far above the rest, so noise and the user's own voice don't.
    private const double PeakOverMedian = 8;
    private const double MinPeak = 0.05;
    private const double VoiceLowHz = 150;
    private const double VoiceHighHz = 3400;
    // Below this (mean square, about -60 dBFS) a window has nothing to compare.
    private const double MinPower = 1e-6;
    // The microphone is only touched this close to a moment the echo was found, so a headset call stays as recorded.
    private const double ActiveSeconds = 20;
    // Fewer windows than this finding the echo is chance (a sound both happen to have), not a microphone hearing the speakers.
    private const int MinEchoWindows = 3;

    // Suppression: frames of ~21 ms at 48 kHz, half overlapping.
    private const int FrameLength = 1024;
    private const int Hop = FrameLength / 2;
    // Averaging of the spectra over ~70 ms: long enough to measure coherence, short enough to follow speech.
    private const double Smoothing = 0.862;
    private const double OverSuppression = 2;
    private const float MinGain = 0.03f;
    // How fast a lowered frequency comes back per frame (lowering is immediate), against "musical" noise.
    private const float GainRelease = 0.63f;

    /// <summary>
    /// Writes <paramref name="target"/>: the microphone file without the speakers' sound, the same length and format.
    /// Returns what was found, or null when the microphone didn't pick up the speakers (nothing is written then).
    /// <paramref name="progress"/> is told how much of the work is done (0 to 1), as an hour of sound takes a while.
    /// </summary>
    public static EchoReport? Write(string systemWav, string microphoneWav, string target, Action<double>? progress = null)
    {
        int sampleRate;
        using (var reader = new WaveFileReader(microphoneWav))
            sampleRate = reader.WaveFormat.SampleRate;
        var delays = FindDelays(systemWav, microphoneWav, sampleRate, progress);
        if (delays.Found.Count < MinEchoWindows)
            return null;
        Suppress(systemWav, microphoneWav, target, sampleRate, delays, progress);
        var found = delays.Found.Order().ToList();
        int Ms(double quantile) => (int)Math.Round(found[(int)(quantile * (found.Count - 1))] * 1000.0 / sampleRate);
        return new EchoReport(Math.Round(found.Count * DelayStepSeconds), Ms(0.5), Ms(0.05), Ms(0.95));
    }

    /// <summary>The delay (in samples, at the files' rate) of the echo in each window, and whether one was found near it.</summary>
    private sealed class Delays
    {
        public required int[] Samples { get; init; }
        public required bool[] Active { get; init; }
        /// <summary>The delays the windows found, in samples.</summary>
        public required List<int> Found { get; init; }

        public int Window(long sample, int sampleRate) =>
            (int)Math.Clamp(Math.Round((sample / (double)sampleRate - DelayWindowSeconds / 2) / DelayStepSeconds), 0, Samples.Length - 1);
    }

    private static Delays FindDelays(string systemWav, string microphoneWav, int sampleRate, Action<double>? progress)
    {
        int rate = sampleRate / Decimation;
        int window = (int)(DelayWindowSeconds * rate);
        int before = (int)(-MinDelaySeconds * rate);
        int after = (int)(MaxDelaySeconds * rate);
        int step = (int)(DelayStepSeconds * rate);
        int size = 1;
        while (size < 2 * window + before + after)
            size *= 2;
        var fft = new Fft(size);
        var xRe = new float[size];
        var xIm = new float[size];
        var yRe = new float[size];
        var yIm = new float[size];
        var correlation = new float[before + after];
        int lowBin = (int)(VoiceLowHz * size / rate);
        int highBin = (int)(VoiceHighHz * size / rate);

        var raw = new List<int?>();
        using var system = new Signal(systemWav, Decimation, 0);
        using var microphone = new Signal(microphoneWav, Decimation, 0);
        long length = Math.Min(system.Length, microphone.Length);
        for (long start = before; start + window + after <= length; start += step)
        {
            // The delay search is the first half of the work, the suppression the second.
            progress?.Invoke(0.5 * start / Math.Max(1, length));
            ReadOnlySpan<float> x = system.Get(start, window);
            if (MeanSquare(x) < MinPower)
            {
                raw.Add(null);
                continue;
            }
            Array.Clear(xRe);
            Array.Clear(xIm);
            Array.Clear(yRe);
            Array.Clear(yIm);
            x.CopyTo(xRe);
            ReadOnlySpan<float> y = microphone.Get(start - before, before + window + after);
            if (MeanSquare(y) < MinPower / 10)
            {
                raw.Add(null);
                continue;
            }
            y.CopyTo(yRe);
            fft.Transform(xRe, xIm, inverse: false);
            fft.Transform(yRe, yIm, inverse: false);
            // Cross-spectrum Y·conj(X), whitened (PHAT) so the peak is sharp whatever the voices' colour. Only the
            // voice band counts: elsewhere the microphone's own noise, which whitening would raise to the voices' weight.
            for (int k = 0; k < size; k++)
            {
                int bin = Math.Min(k, size - k);
                if (bin < lowBin || bin > highBin)
                {
                    yRe[k] = yIm[k] = 0;
                    continue;
                }
                float re = yRe[k] * xRe[k] + yIm[k] * xIm[k];
                float im = yIm[k] * xRe[k] - yRe[k] * xIm[k];
                float magnitude = MathF.Sqrt(re * re + im * im) + 1e-20f;
                yRe[k] = re / magnitude;
                yIm[k] = im / magnitude;
            }
            fft.Transform(yRe, yIm, inverse: true);
            // Lag L (microphone later by L) is at index before + L of y's window against x.
            for (int i = 0; i < correlation.Length; i++)
                correlation[i] = yRe[i];
            int peak = 0;
            for (int i = 1; i < correlation.Length; i++)
            {
                if (correlation[i] > correlation[peak])
                    peak = i;
            }
            var magnitudes = correlation.Select(MathF.Abs).Order().ToArray();
            float median = magnitudes[magnitudes.Length / 2];
            bool sharp = correlation[peak] > PeakOverMedian * median && correlation[peak] > MinPeak
                && peak > 0 && peak < correlation.Length - 1;
            raw.Add(sharp ? (peak - before) * Decimation : null);
        }

        // One window can be fooled (a repeated sound); the median of its neighbours that found one can't.
        int count = Math.Max(raw.Count, 1);
        var samples = new int[count];
        var active = new bool[count];
        int current = raw.FirstOrDefault(d => d != null) ?? 0;
        int reach = (int)Math.Ceiling(ActiveSeconds / DelayStepSeconds);
        for (int i = 0; i < raw.Count; i++)
        {
            var near = raw.Skip(Math.Max(0, i - 2)).Take(5).OfType<int>().Order().ToList();
            if (raw[i] != null && near.Count > 0)
                current = near[near.Count / 2];
            samples[i] = current;
            active[i] = raw.Skip(Math.Max(0, i - reach)).Take(2 * reach + 1).Any(d => d != null);
        }
        return new Delays { Samples = samples, Active = active, Found = raw.OfType<int>().ToList() };
    }

    private static void Suppress(string systemWav, string microphoneWav, string target, int sampleRate, Delays delays,
        Action<double>? progress)
    {
        const int bins = FrameLength / 2 + 1;
        var fft = new Fft(FrameLength);
        var window = new float[FrameLength];
        for (int n = 0; n < FrameLength; n++)
            window[n] = MathF.Sqrt(0.5f - 0.5f * MathF.Cos(2 * MathF.PI * n / FrameLength));
        var re = new float[FrameLength];
        var im = new float[FrameLength];
        var overlap = new float[FrameLength];
        var sxx = new double[bins];
        var syy = new double[bins];
        var sxyRe = new double[bins];
        var sxyIm = new double[bins];
        var gain = new float[bins];
        Array.Fill(gain, 1f);
        // Coherence measured over few frames is never 0, even between unrelated sounds; this much is that bias.
        double bias = (1 - Smoothing) / (1 + Smoothing);
        // A frequency of the system audio quieter than about -63 dBFS can't explain anything in the microphone.
        double quiet = MinPower * FrameLength / 4;

        using var system = new Signal(systemWav, 1, sampleRate);
        using var microphone = new Signal(microphoneWav, 1, sampleRate);
        using var writer = new WaveFileWriter(target, new WaveFormat(sampleRate, 16, 1));
        long length = microphone.Length;
        var pcm = new byte[Hop * 2];
        for (long start = -Hop; start < length; start += Hop)
        {
            progress?.Invoke(0.5 + 0.5 * Math.Max(0, start) / Math.Max(1, length));
            int w = delays.Window(start + FrameLength / 2, sampleRate);
            bool active = delays.Active[w];
            ReadOnlySpan<float> x = system.Get(start - delays.Samples[w], FrameLength);
            ReadOnlySpan<float> y = microphone.Get(start, FrameLength);
            for (int n = 0; n < FrameLength; n++)
            {
                re[n] = x[n] * window[n];
                im[n] = y[n] * window[n];
            }
            // Both frames in one transform: Z = x + iy, so X = (Z[k] + conj Z[N-k]) / 2 and Y = (Z[k] - conj Z[N-k]) / 2i.
            fft.Transform(re, im, inverse: false);
            for (int k = 0; k < bins; k++)
            {
                int m = (FrameLength - k) % FrameLength;
                double xr = (re[k] + re[m]) / 2, xi = (im[k] - im[m]) / 2;
                double yr = (im[k] + im[m]) / 2, yi = (re[m] - re[k]) / 2;
                double px = xr * xr + xi * xi;
                double py = yr * yr + yi * yi;
                sxx[k] = Smoothing * sxx[k] + (1 - Smoothing) * px;
                syy[k] = Smoothing * syy[k] + (1 - Smoothing) * py;
                sxyRe[k] = Smoothing * sxyRe[k] + (1 - Smoothing) * (yr * xr + yi * xi);
                sxyIm[k] = Smoothing * sxyIm[k] + (1 - Smoothing) * (yi * xr - yr * xi);
                double coherence = 0;
                if (active && sxx[k] > quiet && syy[k] > 0)
                {
                    coherence = (sxyRe[k] * sxyRe[k] + sxyIm[k] * sxyIm[k]) / (sxx[k] * syy[k]);
                    coherence = Math.Max(0, (coherence - bias) / (1 - bias));
                }
                float g = (float)Math.Max(MinGain, 1 - OverSuppression * coherence);
                gain[k] = g < gain[k] ? g : GainRelease * gain[k] + (1 - GainRelease) * g;
                re[k] = (float)(yr * gain[k]);
                im[k] = (float)(yi * gain[k]);
            }
            for (int k = 1; k < bins - 1; k++)
            {
                re[FrameLength - k] = re[k];
                im[FrameLength - k] = -im[k];
            }
            fft.Transform(re, im, inverse: true);
            for (int n = 0; n < FrameLength; n++)
                overlap[n] += re[n] * window[n];

            // The first half is complete now: no later frame reaches it.
            long done = start;
            int from = (int)Math.Max(0, -done);
            int count = (int)Math.Min(Hop, length - done);
            if (count > from)
            {
                for (int n = from; n < count; n++)
                {
                    short sample = (short)Math.Clamp(MathF.Round(overlap[n] * 32768f), short.MinValue, short.MaxValue);
                    pcm[2 * n] = (byte)sample;
                    pcm[2 * n + 1] = (byte)(sample >> 8);
                }
                writer.Write(pcm, 2 * from, 2 * (count - from));
            }
            Array.Copy(overlap, Hop, overlap, 0, FrameLength - Hop);
            Array.Clear(overlap, FrameLength - Hop, Hop);
        }
    }

    private static double MeanSquare(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float s in samples)
            sum += s * s;
        return samples.Length == 0 ? 0 : sum / samples.Length;
    }

    /// <summary>
    /// A 16-bit WAV file read as mono floats (channels averaged), optionally averaged down by <c>decimation</c>, by
    /// sample index: before the start and after the end read as silence. Reads only forward, keeping a little history,
    /// so a file of any length takes little memory.
    /// </summary>
    private sealed class Signal : IDisposable
    {
        private const int HistorySeconds = 1;
        private readonly WaveFileReader _reader;
        private readonly int _channels;
        private readonly int _decimation;
        private readonly int _history;
        private float[] _buffer = new float[1 << 16];
        private long _first;
        private int _count;
        private byte[] _bytes = [];
        private float[] _result = [];

        public long Length { get; }

        public Signal(string path, int decimation, int sampleRate)
        {
            _reader = new WaveFileReader(path);
            if (_reader.WaveFormat.BitsPerSample != 16 || _reader.WaveFormat.Channels is < 1 or > 2)
                throw new InvalidOperationException($"{Path.GetFileName(path)} is {_reader.WaveFormat}, not 16-bit mono or stereo");
            if (sampleRate != 0 && _reader.WaveFormat.SampleRate != sampleRate)
                throw new InvalidOperationException($"{Path.GetFileName(path)} is at {_reader.WaveFormat.SampleRate} Hz, not {sampleRate} Hz");
            _channels = _reader.WaveFormat.Channels;
            _decimation = decimation;
            _history = HistorySeconds * _reader.WaveFormat.SampleRate / decimation;
            Length = _reader.Length / _reader.WaveFormat.BlockAlign / decimation;
        }

        /// <summary>Samples [start, start + count). Each call may forget what lies over a second before its start, so a start may go back up to a second.</summary>
        public ReadOnlySpan<float> Get(long start, int count)
        {
            if (_result.Length < count)
                _result = new float[count];
            Span<float> result = _result.AsSpan(0, count);
            result.Clear();
            long keep = Math.Max(_first, start - _history);
            // Forgetting moves the buffer, so it waits until there's a second's worth to forget.
            if (keep - _first >= _history)
            {
                int drop = (int)Math.Min(keep - _first, _count);
                Array.Copy(_buffer, drop, _buffer, 0, _count - drop);
                _count -= drop;
                if (_count == 0)
                    _reader.Position = Math.Min(keep, Length) * _decimation * _reader.WaveFormat.BlockAlign;
                _first = keep;
            }
            Fill(start + count);
            long from = Math.Max(start, _first);
            long to = Math.Min(start + count, _first + _count);
            if (to > from)
                _buffer.AsSpan((int)(from - _first), (int)(to - from)).CopyTo(result[(int)(from - start)..]);
            return result;
        }

        private void Fill(long end)
        {
            int frameBytes = _reader.WaveFormat.BlockAlign;
            while (_first + _count < end && _first + _count < Length)
            {
                int wanted = (int)Math.Min(Math.Max(end - _first - _count, 4096), Length - _first - _count);
                if (_count + wanted > _buffer.Length)
                    Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + wanted));
                int bytes = wanted * _decimation * frameBytes;
                if (_bytes.Length < bytes)
                    _bytes = new byte[bytes];
                int read = 0;
                while (read < bytes)
                {
                    int n = _reader.Read(_bytes, read, bytes - read);
                    if (n <= 0)
                        break;
                    read += n;
                }
                int samples = read / frameBytes / _decimation;
                if (samples == 0)
                    break;
                int perSample = _decimation * _channels;
                float scale = 1f / (32768f * perSample);
                for (int i = 0; i < samples; i++)
                {
                    int sum = 0;
                    int offset = i * perSample * 2;
                    for (int j = 0; j < perSample; j++)
                        sum += (short)(_bytes[offset + 2 * j] | (_bytes[offset + 2 * j + 1] << 8));
                    _buffer[_count + i] = sum * scale;
                }
                _count += samples;
            }
        }

        public void Dispose() => _reader.Dispose();
    }

    /// <summary>In-place radix-2 complex FFT of one size; the inverse is scaled by 1/N.</summary>
    private sealed class Fft
    {
        private readonly int _size;
        private readonly int[] _reversed;
        private readonly float[] _cos;
        private readonly float[] _sin;

        public Fft(int size)
        {
            _size = size;
            int bits = System.Numerics.BitOperations.Log2((uint)size);
            _reversed = new int[size];
            for (int i = 0; i < size; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++)
                    r |= ((i >> b) & 1) << (bits - 1 - b);
                _reversed[i] = r;
            }
            _cos = new float[size / 2];
            _sin = new float[size / 2];
            for (int i = 0; i < size / 2; i++)
            {
                _cos[i] = (float)Math.Cos(2 * Math.PI * i / size);
                _sin[i] = (float)-Math.Sin(2 * Math.PI * i / size);
            }
        }

        public void Transform(float[] re, float[] im, bool inverse)
        {
            for (int i = 0; i < _size; i++)
            {
                int j = _reversed[i];
                if (j > i)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }
            float sign = inverse ? -1 : 1;
            for (int length = 2; length <= _size; length *= 2)
            {
                int half = length / 2;
                int stride = _size / length;
                for (int start = 0; start < _size; start += length)
                {
                    for (int k = 0; k < half; k++)
                    {
                        float wr = _cos[k * stride], wi = sign * _sin[k * stride];
                        int a = start + k, b = a + half;
                        float tr = re[b] * wr - im[b] * wi;
                        float ti = re[b] * wi + im[b] * wr;
                        re[b] = re[a] - tr;
                        im[b] = im[a] - ti;
                        re[a] += tr;
                        im[a] += ti;
                    }
                }
            }
            if (inverse)
            {
                float scale = 1f / _size;
                for (int i = 0; i < _size; i++)
                {
                    re[i] *= scale;
                    im[i] *= scale;
                }
            }
        }
    }
}

/// <summary>
/// The speakers' sound <see cref="EchoRemover"/> found in the microphone: in how many seconds of the recording, and
/// how late it arrived there (median, and the range of 90% of the measurements).
/// </summary>
sealed record EchoReport(double Seconds, int DelayMs, int MinDelayMs, int MaxDelayMs);
