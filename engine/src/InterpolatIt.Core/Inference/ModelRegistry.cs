namespace InterpolatIt.Core.Inference;

/// <summary>One exported flow network (see tools/export/export_rife_flow.py).</summary>
/// <param name="MinTimestep">
/// The network puts motion where the timestep says for t in [MinTimestep, 1 - MinTimestep]; nearer to a frame it
/// returns (almost) that frame. Measured with tools/export/measure_timestep_linearity.py.
/// </param>
public sealed record ModelInfo(string Id, string Version, string File, string Precision, int Multiple, string Path, double MinTimestep)
{
    public override string ToString() => $"{Id} ({Precision})";
}

/// <summary>The models of the <see cref="ModelCatalog"/> whose files are present.</summary>
public sealed class ModelRegistry
{
    public string Directory { get; }
    public IReadOnlyList<ModelInfo> Models { get; }

    private ModelRegistry(string directory, IReadOnlyList<ModelInfo> models)
    {
        Directory = directory;
        Models = models;
    }

    public static ModelRegistry Load(string? directory = null, ModelCatalog? catalog = null)
    {
        directory ??= LocateModelsDirectory();
        var models = new List<ModelInfo>();
        foreach (var m in (catalog ?? ModelCatalog.Current).Models)
            foreach (var (precision, file) in m.Files)
                if (ModelCatalog.Problem(m, directory, precision) is null)
                    models.Add(new ModelInfo(m.Id, m.Version, file.Path, precision, m.Multiple,
                        System.IO.Path.Combine(directory, file.Path), m.TimestepMin));
        if (models.Count == 0) throw new FileNotFoundException($"No model files in {directory}. See docs\\components.md.");
        return new ModelRegistry(directory, models);
    }

    public IEnumerable<string> Ids => Models.Select(m => m.Id).Distinct();

    public ModelInfo Find(string id, string precision)
        => Models.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && m.Precision == precision)
           ?? throw new KeyNotFoundException($"Model '{id}' with precision {precision} is not in {Directory}.");

    /// <summary>
    /// The model to use when timesteps can fall anywhere between two frames (a cadence that does not divide the
    /// display's rate, or a free-running source): the one with the widest linear range, or
    /// <paramref name="chosen"/> itself when nothing does better.
    /// </summary>
    public ModelInfo ForAnyTimestep(ModelInfo chosen)
    {
        ModelInfo best = chosen;
        foreach (var m in Models)
            if (m.Precision == chosen.Precision && m.Multiple == chosen.Multiple && m.MinTimestep < best.MinTimestep - 1e-9)
                best = m;
        return best;
    }

    /// <summary>
    /// INTERPOLATIT_MODELS, then a "models" folder next to the executable, then the same folder in any parent
    /// directory (so builds under artifacts\ find the repository's models\).
    /// </summary>
    public static string LocateModelsDirectory()
    {
        string marker = ModelCatalog.Current.Default.Files["fp16"].Path;
        string? env = Environment.GetEnvironmentVariable("INTERPOLATIT_MODELS");
        if (!string.IsNullOrEmpty(env) && File.Exists(System.IO.Path.Combine(env, marker))) return env;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = System.IO.Path.Combine(dir.FullName, "models");
            if (File.Exists(System.IO.Path.Combine(candidate, marker))) return candidate;
        }
        throw new DirectoryNotFoundException($"models\\{marker} was not found next to the application or in a parent folder.");
    }
}
