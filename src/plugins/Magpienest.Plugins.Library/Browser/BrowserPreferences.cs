using Magpienest.Sdk;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>
/// Global browser display preferences owned by the Library plugin and shared with open browsers
/// and the settings view so changes apply live without static state.
/// </summary>
internal sealed class BrowserPreferences
{
    public const string TitlesKey = "browser.titles";
    public const string HideUnreachableKey = "browser.hideUnreachable";
    public const string WheelScrollKey = "browser.wheelScroll";
    public const int MinWheelScrollPercent = 25;
    public const int MaxWheelScrollPercent = 400;
    public const int DefaultWheelScrollPercent = 100;
    public const string TitlesAlways = "always";
    public const string TitlesHover = "hover";
    public const string LayoutGrid = "grid";
    public const string LayoutMasonry = "masonry";
    public const string ViewItems = "items";
    public const string ViewFolders = "folders";

    /// <summary>Default kind known to provide <see cref="Sdk.Library.BrowserOptions.ItemAspectRatio"/> before its browser is opened.</summary>
    private const string DefaultMasonryKind = "illustration";

    private readonly IPluginConfig _config;
    private readonly Dictionary<string, bool> _masonryByKind = new(StringComparer.Ordinal);
    private readonly HashSet<string> _masonryKinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _folderViewByKind = new(StringComparer.Ordinal);
    private bool _titlesOnHover;
    private bool _hideUnreachable;
    private int _wheelScrollPercent;

    public BrowserPreferences(IPluginConfig config)
    {
        _config = config;
        _titlesOnHover = ReadTitlesOnHover(config);
        _hideUnreachable = ReadHideUnreachable(config);
        _wheelScrollPercent = ReadWheelScrollPercent(config);
    }

    /// <summary>Raised when any browser preference changes.</summary>
    public event Action? Changed;

    /// <summary>Config key storing the gallery layout for a kind.</summary>
    public static string LayoutKey(string kind) => $"browser.{kind}.layout";

    /// <summary>Config key storing the view mode ("items" or "folders") for a kind.</summary>
    public static string ViewKey(string kind) => $"browser.{kind}.view";

    /// <summary>True when tile names are omitted below the thumbnail and shown only on hover.</summary>
    public bool TitlesOnHover
    {
        get => _titlesOnHover;
        set
        {
            if (_titlesOnHover == value)
            {
                return;
            }

            _titlesOnHover = value;
            _config.Set(TitlesKey, value ? TitlesHover : TitlesAlways);
            Changed?.Invoke();
        }
    }

    /// <summary>True when items in unreachable library folders are hidden unless missing items are shown.</summary>
    public bool HideUnreachable
    {
        get => _hideUnreachable;
        set
        {
            if (_hideUnreachable == value)
            {
                return;
            }

            _hideUnreachable = value;
            _config.Set(HideUnreachableKey, value);
            Changed?.Invoke();
        }
    }

    /// <summary>Gallery mouse-wheel scroll speed as a percentage of the base step (25..400, default 100).</summary>
    public int WheelScrollPercent
    {
        get => _wheelScrollPercent;
        set
        {
            var clamped = Math.Clamp(value, MinWheelScrollPercent, MaxWheelScrollPercent);
            if (_wheelScrollPercent == clamped)
            {
                return;
            }

            _wheelScrollPercent = clamped;
            _config.Set(WheelScrollKey, clamped);
            Changed?.Invoke();
        }
    }

    /// <summary>Records that a kind's browser provides item aspect ratios and therefore supports masonry layout.</summary>
    public void RegisterMasonryKind(string kind)
    {
        if (!string.IsNullOrEmpty(kind))
        {
            _masonryKinds.Add(kind);
        }
    }

    /// <summary>True when <paramref name="kind"/> supports the masonry layout choice in settings.</summary>
    public bool SupportsMasonry(string kind) =>
        _masonryKinds.Contains(kind) || string.Equals(kind, DefaultMasonryKind, StringComparison.Ordinal);

    /// <summary>True when <paramref name="kind"/> is configured to use masonry layout.</summary>
    public bool IsMasonry(string kind)
    {
        if (!_masonryByKind.TryGetValue(kind, out var masonry))
        {
            masonry = ReadMasonry(_config, kind);
            _masonryByKind[kind] = masonry;
        }

        return masonry;
    }

    /// <summary>Sets the layout mode for <paramref name="kind"/> and notifies open browsers.</summary>
    public void SetMasonry(string kind, bool masonry)
    {
        if (IsMasonry(kind) == masonry)
        {
            return;
        }

        _masonryByKind[kind] = masonry;
        _config.Set(LayoutKey(kind), masonry ? LayoutMasonry : LayoutGrid);
        Changed?.Invoke();
    }

    /// <summary>True when <paramref name="kind"/> is configured to use the hierarchical folders view.</summary>
    public bool IsFolderView(string kind)
    {
        if (!_folderViewByKind.TryGetValue(kind, out var folderView))
        {
            folderView = ReadFolderView(_config, kind);
            _folderViewByKind[kind] = folderView;
        }

        return folderView;
    }

    /// <summary>Sets the view mode for <paramref name="kind"/> and notifies open browsers.</summary>
    public void SetFolderView(string kind, bool folderView)
    {
        if (IsFolderView(kind) == folderView)
        {
            return;
        }

        _folderViewByKind[kind] = folderView;
        _config.Set(ViewKey(kind), folderView ? ViewFolders : ViewItems);
        Changed?.Invoke();
    }

    private static bool ReadTitlesOnHover(IPluginConfig config)
    {
        try
        {
            return string.Equals(config.Get(TitlesKey, TitlesAlways), TitlesHover, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ReadHideUnreachable(IPluginConfig config)
    {
        try
        {
            return config.Get(HideUnreachableKey, true);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static int ReadWheelScrollPercent(IPluginConfig config)
    {
        try
        {
            return Math.Clamp(
                config.Get(WheelScrollKey, DefaultWheelScrollPercent),
                MinWheelScrollPercent,
                MaxWheelScrollPercent);
        }
        catch (Exception)
        {
            return DefaultWheelScrollPercent;
        }
    }

    private static bool ReadMasonry(IPluginConfig config, string kind)
    {
        try
        {
            return string.Equals(config.Get(LayoutKey(kind), LayoutGrid), LayoutMasonry, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ReadFolderView(IPluginConfig config, string kind)
    {
        try
        {
            return string.Equals(config.Get(ViewKey(kind), ViewItems), ViewFolders, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
