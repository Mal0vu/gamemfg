using System.Text.Json;
using System.Text.Json.Serialization;

namespace InterpolatIt.Core.Inference;

/// <summary>An ONNX file of a model. The path is relative to the models folder.</summary>
public sealed record ModelFile(string Path, string Sha256, long Bytes);

/// <summary>One RIFE version as listed in rife-models.json, whether or not it can be used yet.</summary>
public sealed record RifeModel
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Version { get; init; }

    /// <summary>Key of the hint in <see cref="Text"/>.</summary>
    public required string Tooltip { get; init; }

    /// <summary>The network takes the position between the two frames as an input.</summary>
    public required bool NeedsTimestep { get; init; }
    public required int Multiple { get; init; }

    /// <summary>See <see cref="ModelInfo.MinTimestep"/>.</summary>
    public required double TimestepMin { get; init; }
    public required string License { get; init; }
    public required string Credit { get; init; }
    public required string Weights { get; init; }
    public required string WeightsSha256 { get; init; }

    /// <summary>"available" after a successful conversion and smoke test, otherwise "not-converted" with a reason.</summary>
    public required string Status { get; init; }
    public string? Reason { get; init; }
    public required IReadOnlyDictionary<string, ModelFile> Files { get; init; }

    [JsonIgnore] public bool IsConverted => Status == "available";
}

/// <summary>
/// The single list of RIFE versions, built into this assembly. tools/convert_rife.py maintains the file; everything
/// else (user interface, engine, build, tests) reads it from here.
/// </summary>
public sealed class ModelCatalog
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Lazy<ModelCatalog> Embedded = new(() =>
    {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream("rife-models.json")
            ?? throw new InvalidOperationException("The model registry is missing from the application.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    private sealed record Document(string Default, IReadOnlyList<RifeModel> Models);

    public static ModelCatalog Current => Embedded.Value;

    public RifeModel Default { get; }
    public IReadOnlyList<RifeModel> Models { get; }

    private ModelCatalog(RifeModel @default, IReadOnlyList<RifeModel> models)
    {
        Default = @default;
        Models = models;
    }

    public RifeModel? Find(string? id) => Models.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads and checks a registry. Throws <see cref="InvalidDataException"/> for one that cannot be trusted.</summary>
    public static ModelCatalog Parse(string json)
    {
        Document document;
        try { document = JsonSerializer.Deserialize<Document>(json, Json) ?? throw new InvalidDataException("The model registry is empty."); }
        catch (JsonException e) { throw new InvalidDataException("The model registry is not valid: " + e.Message, e); }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in document.Models ?? [])
        {
            void Require(bool condition, string problem)
            {
                if (!condition) throw new InvalidDataException($"Model registry, {m.Id}: {problem}.");
            }
            Require(ids.Add(m.Id), "listed twice");
            Require(m.Status is "available" or "not-converted", $"unknown status '{m.Status}'");
            Require(m.License.Length > 0 && m.Credit.Length > 0, "no license or credit");
            Require(m.Multiple >= 32 && m.Multiple % 32 == 0, "invalid size multiple");
            Require(m.TimestepMin is > 0 and < 0.5, "invalid timestep range");
            Require(Text.Has(m.Tooltip), $"no text for '{m.Tooltip}'");
            Require(!m.IsConverted || m.Files.ContainsKey("fp16"), "available without an fp16 file");
            Require(m.IsConverted || !string.IsNullOrWhiteSpace(m.Reason), "not available without a reason");
            foreach (var file in m.Files.Values)
                Require(file.Bytes > 0 && file.Sha256.Length == 64 && file.Path == Path.GetFileName(file.Path), $"invalid file entry '{file.Path}'");
        }
        var preset = (document.Models ?? []).FirstOrDefault(m => m.Id == document.Default);
        if (preset is not { IsConverted: true }) throw new InvalidDataException("The default model is not available.");
        // The engine may replace a model by a more linear one. Nothing may replace the default.
        if (document.Models!.Any(m => m.TimestepMin < preset.TimestepMin))
            throw new InvalidDataException("No model may have a wider timestep range than the default.");
        return new ModelCatalog(preset, document.Models!);
    }

    /// <summary>Why a model cannot be used from this folder, or null when its file is there.</summary>
    public static string? Problem(RifeModel model, string directory, string precision = "fp16")
    {
        if (!model.IsConverted) return model.Reason;
        if (!model.Files.TryGetValue(precision, out var file)) return $"There is no {precision} file for this model.";
        var info = new FileInfo(Path.Combine(directory, file.Path));
        return !info.Exists ? $"{file.Path} is missing." : info.Length != file.Bytes ? $"{file.Path} is damaged." : null;
    }
}
