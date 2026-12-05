using Magpienest.Sdk;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>
/// Global browser display preferences owned by the Library plugin and shared with open browsers
/// and the settings view so changes apply live without static state.
/// </summary>
internal sealed class BrowserPreferences
{
    public const string TitlesKey = "browser.titles";
    public const string TitlesAlways = "always";
    public const string TitlesHover = "hover";

    private readonly IPluginConfig _config;
    private bool _titlesOnHover;

    public BrowserPreferences(IPluginConfig config)
    {
        _config = config;
        _titlesOnHover = ReadTitlesOnHover(config);
    }

    /// <summary>Raised when any browser preference changes.</summary>
    public event Action? Changed;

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
}
