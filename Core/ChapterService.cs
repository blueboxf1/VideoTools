using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VideoTools.Models;

namespace VideoTools.Core;

public sealed record ChapterImportResult(
    bool Success,
    IReadOnlyList<ChapterMarker> Chapters,
    string Message);

public static class ChapterService
{
    private static readonly Regex OgmTimeRegex = new(@"^CHAPTER(\d+)\s*=\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OgmNameRegex = new(@"^CHAPTER(\d+)NAME\s*=\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LeadingTimeRegex = new(@"^(?:(\d{1,2}):)?(\d{1,2}):(\d{2}(?:[.,]\d{1,3})?)\s*[-–—|]?\s*(.*)$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ChapterJsonItem
    {
        public int Index { get; set; }
        public double StartSeconds { get; set; }
        public double EndSeconds { get; set; }
        public string? StartTimecode { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    public static void NormalizeChapters(List<ChapterMarker> chapters, double totalDurationSeconds)
    {
        chapters.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));

        for (int i = 0; i < chapters.Count; i++)
        {
            chapters[i].Index = i + 1;
            if (string.IsNullOrWhiteSpace(chapters[i].Title))
                chapters[i].Title = $"Bölüm {i + 1}";

            double nextStart = i + 1 < chapters.Count
                ? chapters[i + 1].StartSeconds
                : (totalDurationSeconds > chapters[i].StartSeconds ? totalDurationSeconds : chapters[i].StartSeconds + 1.0);

            chapters[i].EndSeconds = Math.Max(chapters[i].StartSeconds, nextStart);
        }
    }

    public static string BuildFfmetadataContent(
        IReadOnlyList<ChapterMarker> chapters,
        double totalDurationSeconds,
        CutSegment? trimSegment = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(";FFMETADATA1");

        double trimStart = trimSegment is not null && trimSegment.DurationSeconds > 0.05
            ? trimSegment.StartSeconds
            : 0.0;
        double effectiveDuration = trimSegment is not null && trimSegment.DurationSeconds > 0.05
            ? trimSegment.DurationSeconds
            : totalDurationSeconds;

        var adjusted = new List<(double Start, string Title)>();
        foreach (ChapterMarker ch in chapters.OrderBy(c => c.StartSeconds))
        {
            double shiftedStart = ch.StartSeconds - trimStart;
            if (trimSegment is not null && shiftedStart >= effectiveDuration - 0.05)
                continue;

            if (shiftedStart < 0)
            {
                // Only keep a chapter before trim if it spans into the trimmed region
                double shiftedEnd = ch.EndSeconds - trimStart;
                if (shiftedEnd <= 0.05)
                    continue;
                shiftedStart = 0;
            }

            adjusted.Add((Math.Max(0, shiftedStart), ch.Title));
        }

        for (int i = 0; i < adjusted.Count; i++)
        {
            long startMs = (long)Math.Round(adjusted[i].Start * 1000.0);
            double endSec = i + 1 < adjusted.Count
                ? adjusted[i + 1].Start
                : (effectiveDuration > adjusted[i].Start ? effectiveDuration : adjusted[i].Start + 1.0);
            long endMs = Math.Max(startMs + 1, (long)Math.Round(endSec * 1000.0));
            string title = string.IsNullOrWhiteSpace(adjusted[i].Title)
                ? $"Bölüm {i + 1}"
                : adjusted[i].Title.Trim();

            sb.AppendLine("[CHAPTER]");
            sb.AppendLine("TIMEBASE=1/1000");
            sb.AppendLine($"START={startMs}");
            sb.AppendLine($"END={endMs}");
            sb.AppendLine($"title={EscapeFfmetadataValue(title)}");
        }

        return sb.ToString();
    }

    public static string? WriteTempFfmetadataFile(
        ChapterOptions? chapterOptions,
        double totalDurationSeconds,
        CutSegment? trimSegment = null)
    {
        if (chapterOptions is not { ShouldWriteCustomMetadata: true })
            return null;

        string content = BuildFfmetadataContent(chapterOptions.Chapters, totalDurationSeconds, trimSegment);
        string tempPath = Path.Combine(Path.GetTempPath(), $"VideoTools_chapters_{Guid.NewGuid():N}.ffmetadata");
        File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return tempPath;
    }

    public static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore temp cleanup failures
        }
    }

    public static ChapterImportResult ImportFromFile(string filePath, double totalDurationSeconds)
    {
        if (!File.Exists(filePath))
            return new ChapterImportResult(false, [], "Bölüm dosyası bulunamadı.");

        try
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            string content = File.ReadAllText(filePath, Encoding.UTF8);
            List<ChapterMarker> parsed;

            if (ext == ".json")
                parsed = ParseJson(content);
            else if (ext == ".ffmetadata" || content.TrimStart().StartsWith(";FFMETADATA", StringComparison.OrdinalIgnoreCase))
                parsed = ParseFfmetadata(content);
            else if (ext == ".csv")
                parsed = ParseCsv(content);
            else
                parsed = ParseTextOrOgm(content);

            if (parsed.Count == 0)
                return new ChapterImportResult(false, [], "Dosyada geçerli bölüm işaretçisi bulunamadı.");

            NormalizeChapters(parsed, totalDurationSeconds);
            return new ChapterImportResult(true, parsed, $"{parsed.Count} bölüm başarıyla içe aktarıldı.");
        }
        catch (Exception ex)
        {
            return new ChapterImportResult(false, [], $"Bölüm içe aktarma hatası: {ex.Message}");
        }
    }

    public static void ExportToFile(
        string filePath,
        IReadOnlyList<ChapterMarker> chapters,
        double totalDurationSeconds)
    {
        var copy = chapters.Select(c => c.Clone()).ToList();
        NormalizeChapters(copy, totalDurationSeconds);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        string output = ext switch
        {
            ".csv" => BuildCsv(copy),
            ".ffmetadata" => BuildFfmetadataContent(copy, totalDurationSeconds),
            ".json" => BuildJson(copy),
            _ => BuildOgmText(copy)
        };

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(filePath, output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string BuildCsv(List<ChapterMarker> chapters)
    {
        var sb = new StringBuilder();
        foreach (ChapterMarker ch in chapters)
        {
            string escapedTitle = ch.Title.Contains(',') || ch.Title.Contains('"')
                ? $"\"{ch.Title.Replace("\"", "\"\"")}\""
                : ch.Title;
            sb.AppendLine($"{ch.Index},{ch.StartTimecode},{escapedTitle}");
        }
        return sb.ToString();
    }

    private static string BuildOgmText(List<ChapterMarker> chapters)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < chapters.Count; i++)
        {
            string num = (i + 1).ToString("00", CultureInfo.InvariantCulture);
            sb.AppendLine($"CHAPTER{num}={chapters[i].StartTimecode}");
            sb.AppendLine($"CHAPTER{num}NAME={chapters[i].Title}");
        }
        return sb.ToString();
    }

    private static string BuildJson(List<ChapterMarker> chapters)
    {
        var list = chapters.Select(c => new ChapterJsonItem
        {
            Index = c.Index,
            StartSeconds = Math.Round(c.StartSeconds, 3),
            EndSeconds = Math.Round(c.EndSeconds, 3),
            StartTimecode = c.StartTimecode,
            Title = c.Title
        }).ToList();

        return JsonSerializer.Serialize(list, JsonOptions);
    }

    private static List<ChapterMarker> ParseJson(string content)
    {
        List<ChapterJsonItem>? items = JsonSerializer.Deserialize<List<ChapterJsonItem>>(content, JsonOptions);
        if (items is null)
            return [];

        var result = new List<ChapterMarker>(items.Count);
        foreach (ChapterJsonItem item in items)
        {
            double start = item.StartSeconds;
            if (start <= 0 && !string.IsNullOrWhiteSpace(item.StartTimecode) &&
                ChapterMarker.TryParseTimestamp(item.StartTimecode, out double parsedTs))
            {
                start = parsedTs;
            }

            result.Add(new ChapterMarker
            {
                StartSeconds = Math.Max(0, start),
                EndSeconds = Math.Max(0, item.EndSeconds),
                Title = item.Title ?? string.Empty
            });
        }

        return result;
    }

    private static List<ChapterMarker> ParseCsv(string content)
    {
        var result = new List<ChapterMarker>();
        using var reader = new StringReader(content);
        string? line;
        int autoIndex = 0;

        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            List<string> cols = SplitCsvLine(trimmed);
            if (cols.Count == 0)
                continue;

            // Format A: Index,Timestamp,Title
            if (cols.Count >= 2 && int.TryParse(cols[0].Trim(), out _) &&
                ChapterMarker.TryParseTimestamp(cols[1], out double tsA))
            {
                autoIndex++;
                string title = cols.Count >= 3 ? cols[2].Trim() : $"Bölüm {autoIndex}";
                result.Add(new ChapterMarker { StartSeconds = tsA, Title = title });
                continue;
            }

            // Format B: Timestamp,Title
            if (ChapterMarker.TryParseTimestamp(cols[0], out double tsB))
            {
                autoIndex++;
                string title = cols.Count >= 2 ? cols[1].Trim() : $"Bölüm {autoIndex}";
                result.Add(new ChapterMarker { StartSeconds = tsB, Title = title });
                continue;
            }

            // Format C: Simple CSV (Index,Title) — no timestamp, fallback to 0-spaced if only names
            if (cols.Count >= 2 && int.TryParse(cols[0].Trim(), out int csvIdx) && !string.IsNullOrWhiteSpace(cols[1]))
            {
                result.Add(new ChapterMarker { StartSeconds = Math.Max(0, (csvIdx - 1) * 60.0), Title = cols[1].Trim() });
            }
        }

        return result;
    }

    private static List<ChapterMarker> ParseTextOrOgm(string content)
    {
        var ogmTimes = new Dictionary<int, double>();
        var ogmNames = new Dictionary<int, string>();
        var plainChapters = new List<ChapterMarker>();

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            Match nameMatch = OgmNameRegex.Match(trimmed);
            if (nameMatch.Success && int.TryParse(nameMatch.Groups[1].Value, out int nameIdx))
            {
                ogmNames[nameIdx] = nameMatch.Groups[2].Value.Trim();
                continue;
            }

            Match timeMatch = OgmTimeRegex.Match(trimmed);
            if (timeMatch.Success && int.TryParse(timeMatch.Groups[1].Value, out int timeIdx) &&
                ChapterMarker.TryParseTimestamp(timeMatch.Groups[2].Value, out double ogmSec))
            {
                ogmTimes[timeIdx] = ogmSec;
                continue;
            }

            Match leadMatch = LeadingTimeRegex.Match(trimmed);
            if (leadMatch.Success)
            {
                string tsText = string.IsNullOrEmpty(leadMatch.Groups[1].Value)
                    ? $"{leadMatch.Groups[2].Value}:{leadMatch.Groups[3].Value}"
                    : $"{leadMatch.Groups[1].Value}:{leadMatch.Groups[2].Value}:{leadMatch.Groups[3].Value}";

                if (ChapterMarker.TryParseTimestamp(tsText, out double sec))
                {
                    plainChapters.Add(new ChapterMarker
                    {
                        StartSeconds = sec,
                        Title = leadMatch.Groups[4].Value.Trim()
                    });
                }
            }
        }

        if (ogmTimes.Count > 0)
        {
            return ogmTimes.OrderBy(kv => kv.Key)
                .Select(kv => new ChapterMarker
                {
                    StartSeconds = kv.Value,
                    Title = ogmNames.TryGetValue(kv.Key, out string? title) ? title : string.Empty
                })
                .ToList();
        }

        return plainChapters;
    }

    private static List<ChapterMarker> ParseFfmetadata(string content)
    {
        var result = new List<ChapterMarker>();
        using var reader = new StringReader(content);

        bool inChapter = false;
        double timebaseNum = 1.0;
        double timebaseDen = 1000.0;
        long? startVal = null;
        long? endVal = null;
        string title = string.Empty;

        void FlushCurrent()
        {
            if (inChapter && startVal.HasValue)
            {
                double scale = timebaseDen > 0 ? timebaseNum / timebaseDen : 0.001;
                result.Add(new ChapterMarker
                {
                    StartSeconds = Math.Max(0, startVal.Value * scale),
                    EndSeconds = endVal.HasValue ? Math.Max(0, endVal.Value * scale) : 0,
                    Title = title
                });
            }
            timebaseNum = 1.0;
            timebaseDen = 1000.0;
            startVal = null;
            endVal = null;
            title = string.Empty;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Equals("[CHAPTER]", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                inChapter = true;
                continue;
            }

            if (trimmed.StartsWith('['))
            {
                FlushCurrent();
                inChapter = false;
                continue;
            }

            if (!inChapter || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
                continue;

            int eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;

            string key = trimmed[..eq].Trim();
            string val = trimmed[(eq + 1)..].Trim();

            if (key.Equals("TIMEBASE", StringComparison.OrdinalIgnoreCase))
            {
                string[] tb = val.Split('/');
                if (tb.Length == 2 &&
                    double.TryParse(tb[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
                    double.TryParse(tb[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                    d > 0)
                {
                    timebaseNum = n;
                    timebaseDen = d;
                }
            }
            else if (key.Equals("START", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long s))
            {
                startVal = s;
            }
            else if (key.Equals("END", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long e))
            {
                endVal = e;
            }
            else if (key.Equals("title", StringComparison.OrdinalIgnoreCase))
            {
                title = UnescapeFfmetadataValue(val);
            }
        }

        FlushCurrent();
        return result;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static string EscapeFfmetadataValue(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("=", "\\=")
            .Replace(";", "\\;")
            .Replace("#", "\\#")
            .Replace("\r", string.Empty)
            .Replace("\n", "\\\n");
    }

    private static string UnescapeFfmetadataValue(string value)
    {
        return value
            .Replace("\\=", "=")
            .Replace("\\;", ";")
            .Replace("\\#", "#")
            .Replace("\\\\", "\\");
    }
}
