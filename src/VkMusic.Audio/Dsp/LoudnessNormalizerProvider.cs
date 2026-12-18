using NAudio.Wave;

namespace VkMusic.Audio.Dsp;

public sealed class LoudnessNormalizerProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private float _currentGain = 1.0f;
    private float _rmsEstimate = 0.15f;
    private volatile bool _enabled = true;

    private const float TargetRms = 0.18f;
    private const float MinGain = 0.45f;
    private const float MaxGain = 1.85f;

    public LoudnessNormalizerProvider(ISampleProvider source)
    {
        _source = source;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (!_enabled || read == 0)
            return read;

        double sumSq = 0;
        for (int i = 0; i < read; i++)
        {
            float s = buffer[offset + i];
            sumSq += s * s;
        }

        float blockRms = MathF.Sqrt((float)(sumSq / read));
        if (blockRms > 0.005f) // Ignore silence
        {
            _rmsEstimate = _rmsEstimate * 0.92f + blockRms * 0.08f;
            float desiredGain = Math.Clamp(TargetRms / MathF.Max(_rmsEstimate, 0.01f), MinGain, MaxGain);
            _currentGain = _currentGain * 0.90f + desiredGain * 0.10f;
        }

        for (int i = 0; i < read; i++)
        {
            float sample = buffer[offset + i] * _currentGain;
            // Soft clip limiter to prevent harsh digital clipping
            if (sample > 0.95f || sample < -0.95f)
                sample = MathF.Tanh(sample);
            buffer[offset + i] = sample;
        }

        return read;
    }
}
