using System.Globalization;

namespace InterpolatIt.Core;

/// <summary>User-visible texts that exist in more than one language. English is the fallback.</summary>
public static class Text
{
    public const string English = "en", Hungarian = "hu";

    private static readonly Dictionary<string, (string En, string Hu)> Table = new(StringComparer.Ordinal)
    {
        ["model.anime"] = ("Optimised for anime/cartoon content.", "Animéhez és rajzfilmhez optimalizálva."),
        ["model.live"] = ("Worth comparing on live-action films.", "Élőszereplős filmeknél érdemes összehasonlítani."),
        ["model.recommended"] = ("Recommended by the authors for most scenes.", "A készítők ezt ajánlják a legtöbb jelenethez."),
        ["model.newest"] = ("Newest model; compare against 4.25.", "A legújabb modell; hasonlítsd össze a 4.25-tel."),
        ["model.lite"] = ("Lighter and faster, slightly lower quality; good for older GPUs.",
            "Könnyebb és gyorsabb, kicsit gyengébb minőség; régebbi videókártyákhoz jó."),
        ["model.general"] = ("General model, released shortly before 4.25.", "Általános modell, röviddel a 4.25 előtt jelent meg."),
        ["model.unavailable"] = ("Not available yet. {0}", "Még nem érhető el. {0}"),
        ["model.replacedFixed"] = ("At a fixed output rate {0} runs instead of {1}, because it spreads motion more evenly between frames.",
            "Rögzített kimeneti FPS-nél a(z) {1} helyett a(z) {0} fut, mert egyenletesebben osztja el a mozgást a képkockák között."),
        ["model.replacedMaybe"] = ("If the film's rate does not fit the display's refresh rate, {0} runs instead of {1}.",
            "Ha a film képsebessége nem illik a kijelző frissítéséhez, a(z) {1} helyett a(z) {0} fut."),
    };

    public static IEnumerable<string> Keys => Table.Keys;

    public static bool Has(string? key) => key is not null && Table.ContainsKey(key);

    /// <summary>The text for a language tag such as "hu" or "hu-HU".</summary>
    public static string Get(string key, string? language = English, params object[] values)
    {
        if (!Table.TryGetValue(key, out var entry)) throw new KeyNotFoundException($"There is no text '{key}'.");
        bool hungarian = language is not null && (language.Equals(Hungarian, StringComparison.OrdinalIgnoreCase)
            || language.StartsWith(Hungarian + "-", StringComparison.OrdinalIgnoreCase));
        string text = hungarian ? entry.Hu : entry.En;
        return values.Length == 0 ? text : string.Format(CultureInfo.InvariantCulture, text, values);
    }
}
