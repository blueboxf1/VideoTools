using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoTools.Models;

namespace VideoTools.Core;

public sealed class PresetStorePayload
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string? DefaultPresetId { get; set; }
    public List<EncodePreset> CustomPresets { get; set; } = [];
}

public sealed class PresetExportEnvelope
{
    public int SchemaVersion { get; set; } = 1;
    public string Application { get; set; } = "VideoTools Studio";
    public DateTime ExportedUtc { get; set; } = DateTime.UtcNow;
    public List<EncodePreset> Presets { get; set; } = [];
}

public sealed record PresetImportResult(
    int ImportedCount,
    IReadOnlyList<EncodePreset> ImportedPresets,
    string? ErrorMessage);

public sealed class PresetManagerService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _storeFilePath;
    private readonly List<EncodePreset> _customPresets = [];
    private string _defaultPresetId;

    public event EventHandler? PresetsChanged;

    public PresetManagerService(string? customStorePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customStorePath))
        {
            _storeFilePath = customStorePath;
        }
        else
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VideoToolsStudio");
            _storeFilePath = Path.Combine(appDataDir, "presets.json");
        }

        _defaultPresetId = EncodePreset.DefaultCustomPresetId;
        Load();
    }

    public string StoreFilePath => _storeFilePath;

    public string DefaultPresetId => _defaultPresetId;

    public IReadOnlyList<EncodePreset> GetAllPresets()
    {
        var list = new List<EncodePreset>(_customPresets.Count + EncodePreset.BuiltInPresets.Count);

        foreach (EncodePreset custom in _customPresets)
        {
            EncodePreset copy = custom.Clone();
            copy.IsBuiltIn = false;
            copy.IsDefault = string.Equals(copy.Id, _defaultPresetId, StringComparison.OrdinalIgnoreCase);
            list.Add(copy);
        }

        foreach (EncodePreset builtIn in EncodePreset.BuiltInPresets)
        {
            EncodePreset copy = builtIn.Clone();
            copy.IsBuiltIn = true;
            copy.IsDefault = string.Equals(copy.Id, _defaultPresetId, StringComparison.OrdinalIgnoreCase);
            list.Add(copy);
        }

        return list;
    }

    public IReadOnlyList<EncodePreset> Search(string? query, string? categoryFilter = null)
    {
        IEnumerable<EncodePreset> items = GetAllPresets();

        if (!string.IsNullOrWhiteSpace(categoryFilter) &&
            !string.Equals(categoryFilter, "Tümü", StringComparison.OrdinalIgnoreCase))
        {
            items = items.Where(p => string.Equals(p.Category, categoryFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            items = items.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.ContainerDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.CodecDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.QuickSpecsLine.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return items.ToList();
    }

    public EncodePreset GetDefaultPreset()
    {
        IReadOnlyList<EncodePreset> all = GetAllPresets();
        return all.FirstOrDefault(p => p.IsDefault)
               ?? all.FirstOrDefault(p => p.IsBuiltIn)
               ?? EncodePreset.BuiltInPresets[0].Clone();
    }

    public EncodePreset? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return GetAllPresets().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public EncodePreset AddCustomPreset(EncodePreset preset)
    {
        EncodePreset entry = preset.Clone();
        entry.Id = Guid.NewGuid().ToString("N");
        entry.IsBuiltIn = false;
        entry.Category = string.IsNullOrWhiteSpace(entry.Category) ? PresetCategories.Custom : entry.Category.Trim();
        entry.Name = EnsureUniqueName(string.IsNullOrWhiteSpace(entry.Name) ? "Yeni Özel Profil" : entry.Name.Trim());

        _customPresets.Insert(0, entry);
        Save();
        PresetsChanged?.Invoke(this, EventArgs.Empty);

        EncodePreset result = entry.Clone();
        result.IsDefault = string.Equals(result.Id, _defaultPresetId, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    public EncodePreset ClonePreset(EncodePreset source, string? newName = null)
    {
        EncodePreset cloned = source.Clone();
        cloned.Id = Guid.NewGuid().ToString("N");
        cloned.IsBuiltIn = false;
        cloned.IsDefault = false;
        cloned.Category = PresetCategories.Custom;
        cloned.Name = EnsureUniqueName(string.IsNullOrWhiteSpace(newName)
            ? $"{source.Name} (Kopya)"
            : newName.Trim());

        _customPresets.Insert(0, cloned);
        Save();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return cloned.Clone();
    }

    public bool UpdateCustomPreset(EncodePreset updated)
    {
        int idx = _customPresets.FindIndex(p => string.Equals(p.Id, updated.Id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;

        EncodePreset saved = updated.Clone();
        saved.IsBuiltIn = false;
        saved.Name = string.IsNullOrWhiteSpace(saved.Name) ? _customPresets[idx].Name : saved.Name.Trim();
        saved.Category = string.IsNullOrWhiteSpace(saved.Category) ? PresetCategories.Custom : saved.Category.Trim();

        _customPresets[idx] = saved;
        Save();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool DeleteCustomPreset(string presetId)
    {
        int idx = _customPresets.FindIndex(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;

        _customPresets.RemoveAt(idx);

        if (string.Equals(_defaultPresetId, presetId, StringComparison.OrdinalIgnoreCase))
        {
            _defaultPresetId = _customPresets.FirstOrDefault()?.Id ?? EncodePreset.BuiltInPresets[0].Id;
        }

        Save();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void SetDefaultPreset(string presetId)
    {
        if (FindById(presetId) is null)
            return;

        _defaultPresetId = presetId;
        Save();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ExportPresetsToFile(string filePath, IEnumerable<EncodePreset> presets)
    {
        var envelope = new PresetExportEnvelope
        {
            ExportedUtc = DateTime.UtcNow,
            Presets = presets.Select(p =>
            {
                EncodePreset clone = p.Clone();
                clone.IsBuiltIn = false;
                return clone;
            }).ToList()
        };

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(envelope, JsonOptions);
        File.WriteAllText(filePath, json);
    }

    public PresetImportResult ImportPresetsFromFile(string filePath)
    {
        if (!File.Exists(filePath))
            return new PresetImportResult(0, [], "Dosya bulunamadı.");

        try
        {
            string json = File.ReadAllText(filePath);
            List<EncodePreset>? parsed = null;

            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    parsed = JsonSerializer.Deserialize<List<EncodePreset>>(json, JsonOptions);
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("Presets", out _) || root.TryGetProperty("presets", out _))
                    {
                        PresetExportEnvelope? env = JsonSerializer.Deserialize<PresetExportEnvelope>(json, JsonOptions);
                        parsed = env?.Presets;
                    }
                    else if (root.TryGetProperty("CustomPresets", out _) || root.TryGetProperty("customPresets", out _))
                    {
                        PresetStorePayload? payload = JsonSerializer.Deserialize<PresetStorePayload>(json, JsonOptions);
                        parsed = payload?.CustomPresets;
                    }
                    else if (root.TryGetProperty("Name", out _) || root.TryGetProperty("name", out _))
                    {
                        EncodePreset? single = JsonSerializer.Deserialize<EncodePreset>(json, JsonOptions);
                        if (single is not null)
                            parsed = [single];
                    }
                }
            }

            if (parsed is null || parsed.Count == 0)
                return new PresetImportResult(0, [], "Dosyada geçerli ön ayar bulunamadı.");

            var imported = new List<EncodePreset>();
            foreach (EncodePreset raw in parsed)
            {
                EncodePreset clean = raw.Clone();
                clean.Id = Guid.NewGuid().ToString("N");
                clean.IsBuiltIn = false;
                clean.Category = string.IsNullOrWhiteSpace(clean.Category) ||
                                 EncodePreset.BuiltInPresets.Any(b => string.Equals(b.Category, clean.Category, StringComparison.OrdinalIgnoreCase))
                    ? PresetCategories.Custom
                    : clean.Category.Trim();
                clean.Name = EnsureUniqueName(string.IsNullOrWhiteSpace(clean.Name) ? "İçe Aktarılan Profil" : clean.Name.Trim());
                clean.QualityValue = Math.Clamp(clean.QualityValue, 0, 55);
                clean.TargetSizeMb = Math.Clamp(clean.TargetSizeMb <= 0 ? 25 : clean.TargetSizeMb, 1, 100000);

                _customPresets.Insert(0, clean);
                imported.Add(clean.Clone());
            }

            Save();
            PresetsChanged?.Invoke(this, EventArgs.Empty);
            return new PresetImportResult(imported.Count, imported, null);
        }
        catch (Exception ex)
        {
            return new PresetImportResult(0, [], $"İçe aktarma hatası: {ex.Message}");
        }
    }

    private string EnsureUniqueName(string baseName)
    {
        HashSet<string> existing = GetAllPresets()
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!existing.Contains(baseName))
            return baseName;

        int suffix = 2;
        while (existing.Contains($"{baseName} ({suffix})"))
            suffix++;

        return $"{baseName} ({suffix})";
    }

    private void Load()
    {
        _customPresets.Clear();

        if (!File.Exists(_storeFilePath))
        {
            foreach (EncodePreset starter in EncodePreset.CreateStarterCustomPresets())
            {
                _customPresets.Add(starter.Clone());
            }

            Save();
            return;
        }

        try
        {
            string json = File.ReadAllText(_storeFilePath);
            PresetStorePayload? payload = JsonSerializer.Deserialize<PresetStorePayload>(json, JsonOptions);
            bool needsSave = false;

            if (payload is not null)
            {
                if (payload.CustomPresets is not null)
                {
                    foreach (EncodePreset p in payload.CustomPresets)
                    {
                        EncodePreset clean = p.Clone();
                        clean.IsBuiltIn = false;
                        if (string.IsNullOrWhiteSpace(clean.Id))
                            clean.Id = Guid.NewGuid().ToString("N");
                        if (string.IsNullOrWhiteSpace(clean.Category))
                            clean.Category = PresetCategories.Custom;
                        _customPresets.Add(clean);
                    }
                }

                if (!string.IsNullOrWhiteSpace(payload.DefaultPresetId) &&
                    FindById(payload.DefaultPresetId) is not null)
                {
                    _defaultPresetId = payload.DefaultPresetId;
                }

                // Migrate v1 starter preset "MKV Toplu" -> "Default" (x265 fast, RF 22) and make it default
                if (payload.SchemaVersion < PresetStorePayload.CurrentSchemaVersion)
                {
                    EncodePreset? starter = _customPresets.FirstOrDefault(p =>
                        string.Equals(p.Id, EncodePreset.DefaultCustomPresetId, StringComparison.OrdinalIgnoreCase));

                    if (starter is not null)
                    {
                        if (string.Equals(starter.Name, "MKV Toplu", StringComparison.OrdinalIgnoreCase))
                            starter.Name = "Default";

                        if (starter.VideoEncoder == VideoEncoderId.Auto)
                        {
                            starter.VideoEncoder = VideoEncoderId.X265_8Bit;
                            starter.PreferHardware = false;
                        }

                        if (starter.EncoderPresetIndex < 0)
                        {
                            starter.EncoderPresetIndex = 4; // x265 "fast"
                            starter.SpeedTier = EncodeSpeedTier.Fast;
                        }

                        if (starter.QualityValue == 24)
                            starter.QualityValue = 22;

                        if (string.IsNullOrWhiteSpace(payload.DefaultPresetId) ||
                            string.Equals(payload.DefaultPresetId, EncodePreset.BuiltInPresets[0].Id, StringComparison.OrdinalIgnoreCase))
                        {
                            _defaultPresetId = starter.Id;
                        }
                    }

                    needsSave = true;
                }
            }

            if (FindById(_defaultPresetId) is null)
            {
                _defaultPresetId = _customPresets.FirstOrDefault()?.Id ?? EncodePreset.BuiltInPresets[0].Id;
                needsSave = true;
            }

            if (needsSave)
                Save();
        }
        catch
        {
            // Keep built-in defaults if store file is corrupt
            _customPresets.Clear();
            foreach (EncodePreset starter in EncodePreset.CreateStarterCustomPresets())
            {
                _customPresets.Add(starter.Clone());
            }
            _defaultPresetId = EncodePreset.DefaultCustomPresetId;
        }
    }

    private void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_storeFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var payload = new PresetStorePayload
            {
                SchemaVersion = PresetStorePayload.CurrentSchemaVersion,
                DefaultPresetId = _defaultPresetId,
                CustomPresets = _customPresets.Select(p => p.Clone()).ToList()
            };

            string json = JsonSerializer.Serialize(payload, JsonOptions);
            File.WriteAllText(_storeFilePath, json);
        }
        catch
        {
            // Ignore write errors (e.g., restricted folder)
        }
    }
}
