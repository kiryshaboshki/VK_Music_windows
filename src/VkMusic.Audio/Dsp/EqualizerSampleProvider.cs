using NAudio.Dsp;
using NAudio.Wave;

namespace VkMusic.Audio.Dsp;

public sealed class EqualizerSampleProvider : ISampleProvider
{
    public const int BandCount = 24;
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly BiQuadFilter[,] _filters;
    private readonly float[] _gains = new float[BandCount];
    private volatile bool _enabled;

    public EqualizerSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        _filters = new BiQuadFilter[_channels, BandCount];
        UpdateFilters();
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void SetBands(ReadOnlySpan<float> gainsDb)
    {
        var count = Math.Min(BandCount, gainsDb.Length);
        for (int i = 0; i < count; i++)
            _gains[i] = Math.Clamp(gainsDb[i], -12f, 12f);
        UpdateFilters();
    }

    private void UpdateFilters()
    {
        var sampleRate = _source.WaveFormat.SampleRate;
        for (int band = 0; band < BandCount; band++)
        {
            var freq = EqualizerPresets.Frequencies[band];
            var gain = _gains[band];
            for (int ch = 0; ch < _channels; ch++)
            {
                _filters[ch, band] = BiQuadFilter.PeakingEQ(sampleRate, freq, 2.4f, gain);
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (!_enabled || read == 0)
            return read;

        for (int n = 0; n < read; n++)
        {
            int ch = n % _channels;
            float sample = buffer[offset + n];
            for (int band = 0; band < BandCount; band++)
            {
                if (_gains[band] != 0f)
                    sample = _filters[ch, band].Transform(sample);
            }
            buffer[offset + n] = sample;
        }
        return read;
    }
}
