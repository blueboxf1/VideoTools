using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using VideoTools.Core;

namespace VideoTools.Models;

public sealed class SourceTitleItem : INotifyPropertyChanged
{
    private MediaInfo? _cachedMediaInfo;
    private bool _isSelected = true;

    public int Index { get; set; }
    public string FilePath { get; init; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public string FolderName => Path.GetFileName(Path.GetDirectoryName(FilePath) ?? string.Empty);
    public long FileSizeBytes { get; init; }

    public MediaInfo? CachedMediaInfo
    {
        get => _cachedMediaInfo;
        set
        {
            if (ReferenceEquals(_cachedMediaInfo, value)) return;
            _cachedMediaInfo = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DurationLabel));
            OnPropertyChanged(nameof(MetadataSummary));
            OnPropertyChanged(nameof(DisplayTitle));
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public string DurationLabel
    {
        get
        {
            double sec = CachedMediaInfo?.DurationSeconds ?? 0;
            if (sec <= 0.05) return "--:--";
            TimeSpan ts = TimeSpan.FromSeconds(sec);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
                : $"{ts.Minutes:00}:{ts.Seconds:00}";
        }
    }

    public string FileSizeLabel
    {
        get
        {
            if (FileSizeBytes <= 0) return "--";
            double mb = FileSizeBytes / (1024.0 * 1024.0);
            return mb >= 1024.0 ? $"{mb / 1024.0:0.00} GB" : $"{mb:0.0} MB";
        }
    }

    public string MetadataSummary
    {
        get
        {
            if (CachedMediaInfo is { } info)
            {
                string codec = string.IsNullOrWhiteSpace(info.VideoCodec) ? "--" : info.VideoCodec.ToUpperInvariant();
                return $"{info.ResolutionText} • {codec} • {DurationLabel} • {FileSizeLabel}";
            }

            return $"{Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant()} • {FileSizeLabel}";
        }
    }

    public string DisplayTitle => CachedMediaInfo is not null
        ? $"{Index} - {FileName}  [{DurationLabel}]"
        : $"{Index} - {FileName}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public static SourceTitleItem FromPath(string filePath, int index)
    {
        long size = 0;
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Exists)
                size = fi.Length;
        }
        catch
        {
            // Ignore unreadable file metadata
        }

        return new SourceTitleItem
        {
            Index = index,
            FilePath = filePath,
            FileSizeBytes = size
        };
    }
}
