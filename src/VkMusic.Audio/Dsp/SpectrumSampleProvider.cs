using NAudio.Dsp;
using NAudio.Wave;

namespace VkMusic.Audio.Dsp;

public sealed class SpectrumSampleProvider : ISampleProvider
{
    private const int FftLength = 512; // Power of 2
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly Complex[] _fftBuffer = new Complex[FftLength];
    private readonly float[] _window = new float[FftLength];
    private readonly float[] _bands = new float[16];
    private readonly object _bandLock = new();
    private int _fftPos;
    private volatile bool _enabled = true;

    public SpectrumSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        for (int i = 0; i < FftLength; i++)
            _window[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftLength - 1))));
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void CopyBands(float[] dest)
    {
        lock (_bandLock)
        {
            var len = Math.Min(dest.Length, _bands.Length);
            Array.Copy(_bands, dest, len);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (!_enabled || read == 0)
            return read;

        for (int i = 0; i < read; i += _channels)
        {
            float mono = buffer[offset + i];
            if (_channels > 1 && i + 1 < read)
                mono = 0.5f * (mono + buffer[offset + i + 1]);

            _fftBuffer[_fftPos].X = mono * _window[_fftPos];
            _fftBuffer[_fftPos].Y = 0;
            _fftPos++;

            if (_fftPos >= FftLength)
            {
                _fftPos = 0;
                ComputeBands();
            }
        }

        return read;
    }

    private void ComputeBands()
    {
        FastFourierTransform.FFT(true, 9, _fftBuffer); // 2^9 = 512

        // Log-spaced bin ranges across 0..255
        ReadOnlySpan<int> binEnds = [2, 3, 5, 7, 10, 14, 20, 28, 38, 52, 70, 94, 124, 160, 205, 255];
        int start = 1;

        lock (_bandLock)
        {
            for (int b = 0; b < 16; b++)
            {
                int end = binEnds[b];
                float maxMag = 0;
                for (int k = start; k <= end; k++)
                {
                    float mag = MathF.Sqrt(_fftBuffer[k].X * _fftBuffer[k].X + _fftBuffer[k].Y * _fftBuffer[k].Y);
                    if (mag > maxMag) maxMag = mag;
                }
                start = end + 1;

                float normalized = Math.Clamp(MathF.Log10(1f + maxMag * 85f) * 0.72f, 0f, 1f);
                _bands[b] = normalized > _bands[b]
                    ? _bands[b] * 0.35f + normalized * 0.65f
                    : _bands[b] * 0.78f + normalized * 0.22f;
            }
        }
    }
}
