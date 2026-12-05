using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Magpienest.Sdk;
using Magpienest.Sdk.Library;
using Magpienest.Sdk.Localization;
using Magpienest.Sdk.Shell;
using Magpienest.Sdk.Thumbnails;

namespace Magpienest.Plugins.Library;

/// <summary>The "scan at startup" setting and the background scan it triggers 3 s after <see cref="AppStarted"/>.</summary>
internal sealed class StartupScan(IPluginContext ctx, ILibraryService library, IShellService shell)
{
    public const string ConfigKey = "startupScan";
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);

    public void OnAppStarted(AppStarted evt)
    {
        if (ctx.Config.Get(ConfigKey, true))
        {
            _ = RunAsync(ctx.Deactivating);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Delay, ct);
            var sources = new List<(LibrarySource Source, string KindKey)>();
            foreach (var kind in library.Kinds.Where(k => k.Scanner is not null))
            {
                foreach (var source in await library.GetSourcesAsync(kind.Id))
                {
                    sources.Add((source, kind.DisplayNameKey));
                }
            }

            if (sources.Count == 0)
            {
                return;
            }

            int added = 0, missing = 0, relinked = 0;
            using var task = shell.BeginTask(ctx, Loc.Get("Library.Settings.StartupScanTask"));
            foreach (var (source, _) in sources)
            {
                ct.ThrowIfCancellationRequested();
                var result = await library.ScanAsync(source.Id, null, ct);
                added += result.Added;
                missing += result.MarkedMissing;
                relinked += result.Relinked;
            }

            if (added + missing + relinked > 0)
            {
                shell.Notify(Loc.Format("Library.Scan.Result", added, missing, relinked), NotifySeverity.Success);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ctx.Log.Error("The startup scan failed.", ex);
        }
    }
}

/// <summary>One kind in the "Remove missing items" list.</summary>
internal sealed class MissingKindRow(ItemKindDescriptor kind, LibrarySettingsViewModel owner)
{
    public string Name => Loc.Get(kind.DisplayNameKey);

    public IAsyncRelayCommand RemoveMissingCommand { get; } = new AsyncRelayCommand(() => owner.RemoveMissingAsync(kind));
}

/// <summary>One kind's gallery layout choice (Grid / Masonry) in Settings → Library → Gallery.</summary>
internal sealed partial class GalleryLayoutRow : ObservableObject
{
    private readonly ItemKindDescriptor _kind;
    private readonly Browser.BrowserPreferences _preferences;

    public GalleryLayoutRow(ItemKindDescriptor kind, Browser.BrowserPreferences preferences)
    {
        _kind = kind;
        _preferences = preferences;
        LayoutModes =
        [
            new(false, "Library.Settings.LayoutGrid"),
            new(true, "Library.Settings.LayoutMasonry"),
        ];
        SelectedLayout = LayoutModes.First(o => o.Value == preferences.IsMasonry(kind.Id));
    }

    public string KindId => _kind.Id;

    public string Label => Loc.Format("Library.Settings.GalleryLayout", Loc.Get(_kind.DisplayNameKey));

    public IReadOnlyList<Browser.LocalizedOption<bool>> LayoutModes { get; }

    [ObservableProperty]
    public partial Browser.LocalizedOption<bool> SelectedLayout { get; set; }

    partial void OnSelectedLayoutChanged(Browser.LocalizedOption<bool> value) =>
        _preferences.SetMasonry(_kind.Id, value.Value);
}

/// <summary>Settings section "library".</summary>
internal sealed partial class LibrarySettingsViewModel : ObservableObject
{
    private readonly IPluginContext _ctx;
    private readonly ILibraryService _library;
    private readonly IThumbnailService _thumbnails;
    private readonly IShellService _shell;
    private readonly Browser.BrowserPreferences _preferences;

    public LibrarySettingsViewModel(
        IPluginContext ctx,
        ILibraryService library,
        IThumbnailService thumbnails,
        IShellService shell,
        Browser.BrowserPreferences preferences)
    {
        _ctx = ctx;
        _library = library;
        _thumbnails = thumbnails;
        _shell = shell;
        _preferences = preferences;
        ScanOnStartup = ctx.Config.Get(StartupScan.ConfigKey, true);
        TitleMode = TitleModes.First(o => o.Value == preferences.TitlesOnHover);
        HideUnreachable = preferences.HideUnreachable;
        WheelScrollPercent = Math.Clamp(
            (int)Math.Round(preferences.WheelScrollPercent / 25.0) * 25,
            Browser.BrowserPreferences.MinWheelScrollPercent,
            Browser.BrowserPreferences.MaxWheelScrollPercent);
        foreach (var kind in library.Kinds)
        {
            Kinds.Add(new MissingKindRow(kind, this));
            if (preferences.SupportsMasonry(kind.Id))
            {
                GalleryLayouts.Add(new GalleryLayoutRow(kind, preferences));
            }
        }

        UpdateCacheSize();
    }

    public IReadOnlyList<Browser.LocalizedOption<bool>> TitleModes { get; } =
    [
        new(false, "Library.Settings.ItemNamesAlways"),
        new(true, "Library.Settings.ItemNamesHover"),
    ];

    [ObservableProperty]
    public partial Browser.LocalizedOption<bool> TitleMode { get; set; }

    [ObservableProperty]
    public partial bool ScanOnStartup { get; set; }

    [ObservableProperty]
    public partial bool HideUnreachable { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WheelScrollLabel))]
    public partial int WheelScrollPercent { get; set; }

    public string WheelScrollLabel => $"{WheelScrollPercent} %";

    [ObservableProperty]
    public partial string CacheSizeText { get; private set; } = "";

    public ObservableCollection<MissingKindRow> Kinds { get; } = [];

    public ObservableCollection<GalleryLayoutRow> GalleryLayouts { get; } = [];

    public bool HasKinds => Kinds.Count > 0;

    partial void OnScanOnStartupChanged(bool value) => _ctx.Config.Set(StartupScan.ConfigKey, value);

    partial void OnTitleModeChanged(Browser.LocalizedOption<bool> value) => _preferences.TitlesOnHover = value.Value;

    partial void OnHideUnreachableChanged(bool value) => _preferences.HideUnreachable = value;

    partial void OnWheelScrollPercentChanged(int value) => _preferences.WheelScrollPercent = value;

    [RelayCommand]
    private async Task ClearCache()
    {
        var confirmed = await _shell.ConfirmAsync(
            Loc.Get("Library.Settings.ClearCacheTitle"),
            Loc.Get("Library.Settings.ClearCacheMessage"),
            Loc.Get("Library.Settings.ClearCacheConfirm"));
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _thumbnails.ClearCacheAsync();
            _shell.Notify(Loc.Get("Library.Settings.CacheCleared"), NotifySeverity.Success);
        }
        catch (Exception ex)
        {
            _ctx.Log.Error("Clearing the thumbnail cache failed.", ex);
            _shell.Notify(Loc.Get("Library.Error.SaveFailed"), NotifySeverity.Error);
        }

        UpdateCacheSize();
    }

    internal async Task RemoveMissingAsync(ItemKindDescriptor kind)
    {
        var items = await _library.QueryAsync(new ItemQuery { Kind = kind.Id, IncludeMissing = true });
        var missing = items.Where(i => i.IsMissing).Select(i => i.Id).ToList();
        var name = Loc.Get(kind.DisplayNameKey);
        if (missing.Count == 0)
        {
            await _shell.ShowMessageAsync(Loc.Get("Library.Settings.RemoveMissingTitle"), Loc.Format("Library.Settings.NoMissing", name));
            return;
        }

        var confirmed = await _shell.ConfirmAsync(
            Loc.Get("Library.Settings.RemoveMissingTitle"),
            Loc.Format("Library.Settings.RemoveMissingMessage", missing.Count, name),
            Loc.Get("Library.Remove.Confirm"));
        if (confirmed)
        {
            await _library.RemoveAsync(missing);
        }
    }

    private void UpdateCacheSize()
    {
        long bytes = 0;
        try
        {
            var cache = _ctx.Environment.CacheDirectory;
            if (Directory.Exists(cache))
            {
                foreach (var file in Directory.EnumerateFiles(cache, "thumbnails.db*"))
                {
                    bytes += new FileInfo(file).Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        CacheSizeText = Loc.Format("Library.Settings.CacheSize", Browser.DetailsViewModel.FormatSize(bytes));
    }
}

/// <summary>View of the "library" settings section.</summary>
internal sealed partial class LibrarySettingsView : UserControl
{
    public LibrarySettingsView() => InitializeComponent();
}
