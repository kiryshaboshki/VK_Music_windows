namespace VkMusic.Audio.Dsp;

public static class EqualizerPresets
{
    public static readonly float[] Frequencies =
        [32f, 64f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f];

    public static readonly IReadOnlyDictionary<string, float[]> Presets = new Dictionary<string, float[]>
    {
        ["Flat"] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
        ["Bass Boost"] = [6, 5, 4, 2, 0, 0, 0, 1, 2, 2],
        ["Electronic"] = [5, 4, 1, 0, -2, 2, 1, 2, 4, 5],
        ["Rock"] = [4, 3, 2, 0, -1, -1, 1, 3, 4, 4],
        ["Pop"] = [-1, 1, 3, 4, 3, 0, -1, -1, 1, 2],
        ["Gaming (Clear)"] = [-3, -2, -1, 0, 2, 3, 4, 4, 2, 1],
        ["Night"] = [-4, -2, 0, 1, 2, 2, 1, 0, -2, -3]
    };
}
