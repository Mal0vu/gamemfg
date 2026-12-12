using InterpolatIt.Timing;

namespace InterpolatIt.Timing.Tests;

public class SceneCutDetectorTests
{
    private const int Width = 60, Height = 24;

    /// <summary>A film picture between two black side bars, made of soft shapes that depend on the scene.</summary>
    private static float[] Scene(int scene, float brightness, float shift = 0)
    {
        var random = new Random(scene);
        var waves = Enumerable.Range(0, 8).Select(_ => (Fx: 0.8 * random.NextDouble() - 0.4, Fy: 0.8 * random.NextDouble() - 0.4, P: 6.3 * random.NextDouble())).ToArray();
        var picture = new float[Width * Height];
        for (int y = 0; y < Height; y++)
            for (int x = 11; x < 49; x++)
                picture[y * Width + x] = brightness * (float)(1 + waves.Average(w => Math.Sin((x - shift) * w.Fx + y * w.Fy + w.P)));
        return picture;
    }

    [Theory]
    [InlineData(0.4f)]
    [InlineData(0.05f)]     // a night scene
    [InlineData(0.03f)]
    public void A_cut_is_found_in_bright_and_dark_scenes_with_side_bars(float brightness)
    {
        // Two random soft pictures can resemble each other by chance, so a few of the pairs may pass as one scene.
        int found = Enumerable.Range(1, 400).Count(scene => SceneCutDetector.IsCut(Scene(scene, brightness), Scene(scene + 1, brightness), Width, Height));
        Assert.True(found >= 380, $"{found} of 400 cuts found");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1.5f)]
    [InlineData(4f)]        // a whip pan: 64 pixels of the inference picture between two frames
    public void Motion_is_not_a_cut(float shift)
    {
        for (int scene = 1; scene < 200; scene++)
            Assert.False(SceneCutDetector.IsCut(Scene(scene, 0.05f), Scene(scene, 0.05f, shift), Width, Height), $"scene {scene}");
    }

    [Fact]
    public void A_flash_or_fade_of_the_same_scene_is_not_a_cut()
    {
        Assert.False(SceneCutDetector.IsCut(Scene(3, 0.05f), Scene(3, 0.3f), Width, Height));
        Assert.False(SceneCutDetector.IsCut(Scene(3, 0.05f), Scene(3, 0.02f), Width, Height));
    }

    [Fact]
    public void Black_pictures_are_not_a_cut()
        => Assert.False(SceneCutDetector.IsCut(new float[Width * Height], new float[Width * Height], Width, Height));
}
