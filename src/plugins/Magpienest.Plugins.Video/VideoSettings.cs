using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Magpienest.Sdk;

namespace Magpienest.Plugins.Video;

/// <summary>The plugin's stored settings (config/magpienest.video.json).</summary>
internal sealed class VideoSettings(IPluginConfig config)
{
    internal const string ExtensionsKey = "extensions";
    internal const string ContinueNextKey = "continueNext";
    internal const string LoopKey = "loop";
    internal const string VolumeKey = "volume";
    internal const string MutedKey = "muted";
    internal const string RateKey = "rate";
    internal const string RememberKey = "rememberPosition";
    internal const string MaxVolumeKey = "maxVolume";

    /// <summary>Lowest choice for the volume limit (the file's own level).</summary>
    public const int MinMaxVolume = 100;

    /// <summary>Highest volume the player supports (twice the file's level).</summary>
    public const int MaxMaxVolume = 200;

    /// <summary>Default scanned extensions.</summary>
    internal static readonly string[] DefaultExtensions =
    [
        ".mp4", ".m4v", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".asf", ".flv", ".f4v", ".mpg", ".mpeg",
        ".m2ts", ".mts", ".ts", ".vob", ".ogv", ".3gp", ".rm", ".rmvb", ".divx",
    ];

    /// <summary>Lower-case extensions with a leading dot.</summary>
    public IReadOnlySet<string> Extensions
    {
        get
        {
            var stored = config.Get<string[]?>(ExtensionsKey, null);
            return new HashSet<string>(stored is { Length: > 0 } ? stored : DefaultExtensions, StringComparer.OrdinalIgnoreCase);
        }
    }

    public string[] ExtensionList => [.. Extensions.Order(StringComparer.Ordinal)];

    public void SetExtensions(IReadOnlyCollection<string> extensions) =>
        config.Set<string[]?>(ExtensionsKey, extensions.Count == 0 ? null : [.. extensions]);

    public bool ContinueWithNext
    {
        get => config.Get(ContinueNextKey, false);
        set => config.Set(ContinueNextKey, value);
    }

    /// <summary>Whether the current video repeats from the start when it reaches the end.</summary>
    public bool Loop
    {
        get => config.Get(LoopKey, false);
        set => config.Set(LoopKey, value);
    }

    /// <summary>
    /// Remember where each video stopped and resume there; also keeps the watched status and the progress bars.
    /// Off: every video starts at the beginning and playback records nothing but "last opened".
    /// </summary>
    public bool RememberPosition
    {
        get => config.Get(RememberKey, true);
        set => config.Set(RememberKey, value);
    }

    /// <summary>The highest volume the player's slider, wheel and keys reach (100..200, default 200).</summary>
    public int MaxVolume
    {
        get => Math.Clamp(config.Get(MaxVolumeKey, MaxMaxVolume), MinMaxVolume, MaxMaxVolume);
        set => config.Set(MaxVolumeKey, Math.Clamp(value, MinMaxVolume, MaxMaxVolume));
    }

    /// <summary>The last volume, never above <see cref="MaxVolume"/>.</summary>
    public int Volume
    {
        get => Math.Clamp(config.Get(VolumeKey, 100), 0, MaxVolume);
        set => config.Set(VolumeKey, Math.Clamp(value, 0, MaxVolume));
    }

    public bool Muted
    {
        get => config.Get(MutedKey, false);
        set => config.Set(MutedKey, value);
    }

    public double Rate
    {
        get => Math.Clamp(config.Get(RateKey, 1.0), 0.25, 4.0);
        set => config.Set(RateKey, Math.Clamp(value, 0.25, 4.0));
    }

    /// <summary>
    /// Parses user text such as "mp4, .MKV avi" into distinct ".ext" values; separators are spaces, commas and
    /// semicolons. Invalid parts (containing path characters) are dropped.
    /// </summary>
    public static IReadOnlyList<string> ParseExtensions(string? text)
    {
        var result = new List<string>();
        foreach (var part in (text ?? "").Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var ext = "." + part.Trim().TrimStart('.', '*').ToLowerInvariant();
            if (ext.Length > 1 && ext.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|', '.'], 1) < 0 &&
                !result.Contains(ext))
            {
                result.Add(ext);
            }
        }

        return result;
    }
}

/// <summary>The "Videos" settings section.</summary>
internal sealed partial class VideoSettingsViewModel : ObservableObject
{
    private readonly VideoSettings _settings;

    public VideoSettingsViewModel(VideoSettings settings)
    {
        _settings = settings;
        _extensions = string.Join(" ", settings.ExtensionList);
        _continueWithNext = settings.ContinueWithNext;
        _rememberPosition = settings.RememberPosition;
        _maxVolume = settings.MaxVolume;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxVolumeText))]
    private int _maxVolume;

    /// <summary>The limit as shown next to its slider.</summary>
    public string MaxVolumeText => Magpienest.Sdk.Localization.Loc.Format("Video.Player.VolumeValue", MaxVolume);

    partial void OnMaxVolumeChanged(int value) => _settings.MaxVolume = value;

    [ObservableProperty]
    private bool _rememberPosition;

    partial void OnRememberPositionChanged(bool value) => _settings.RememberPosition = value;

    [ObservableProperty]
    private string _extensions;

    [ObservableProperty]
    private bool _continueWithNext;

    partial void OnExtensionsChanged(string value)
    {
        var parsed = VideoSettings.ParseExtensions(value);
        _settings.SetExtensions(parsed);
    }

    partial void OnContinueWithNextChanged(bool value) => _settings.ContinueWithNext = value;

    [RelayCommand]
    private void ResetExtensions()
    {
        _settings.SetExtensions([]);
        Extensions = string.Join(" ", _settings.ExtensionList);
    }
}
