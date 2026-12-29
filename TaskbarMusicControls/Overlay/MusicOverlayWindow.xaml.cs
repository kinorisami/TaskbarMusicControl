using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskbarMusicControls.Interop;
using TaskbarMusicControls.Services;

namespace TaskbarMusicControls.Overlay;

/// <summary>
/// Which block of free space on the taskbar the widget uses. With centred icons
/// there are two: one left of the task buttons and one right of them.
/// </summary>
public enum WidgetBlock
{
    /// <summary>The space right of the task buttons, up to the notification area.</summary>
    Right,
    /// <summary>The space left of the task buttons, up to the taskbar's left edge.</summary>
    Left
}

/// <summary>Which end of the chosen block the widget is anchored to.</summary>
public enum WidgetAlignment
{
    Right,
    Left
}

internal enum WidgetDisplayMode
{
    /// <summary>
    /// The default layout: the lyrics fill the widget, the metadata replaces them
    /// when the song has none, and the playback controls stay out of the way
    /// until the pointer is over the widget, then slide down from the top edge.
    /// </summary>
    Full,
    CoverAndControls,
    CoverOnly
}

/// <summary>
/// Why the overlay could not be placed inside the taskbar.
/// </summary>
public enum TaskbarPositionResult
{
    Positioned,
    /// <summary>The available area is empty or too narrow to host the widget.</summary>
    NoSpace,
    /// <summary>
    /// The window could not be attached to the taskbar window. This normally
    /// means Explorer runs with different privileges than this process, which
    /// makes Windows block the cross process re-parenting.
    /// </summary>
    NotAttached
}

internal sealed record FocusStateChangedEventArgs(
    bool Enabled, IReadOnlyList<string> Goals, int GoalIndex);

public partial class MusicOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int GwlStyle = -16;
    private const long WsChild = 0x40000000L;
    private const long WsPopup = unchecked((long)0x80000000);
    private const long WsClipSiblings = 0x04000000L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly nint HwndTop = 0;
    private const double DefaultWidth = 350;
    /// <summary>
    /// The cover-only layout is exactly as wide as the artwork; anything wider
    /// leaves a transparent seam on both sides of it, which shows as the taskbar
    /// between the widget edge and the cover.
    /// </summary>
    private const double MinimumWidth = 48;
    private const double TransportLayoutWidth = 130;

    /// <summary>
    /// How far the control drawer drops down. It covers the whole text area so
    /// the line underneath never peeks out under the drawer.
    /// </summary>
    private double DrawerRevealHeight => Height > 0 ? Height : 60;

    private static readonly Brush AccentBrush = CreateFrozenBrush(0xFF, 0x16, 0x7C, 0x69);
    private static readonly Brush InactiveBrush = CreateFrozenBrush(0xFF, 0x30, 0x34, 0x3A);
    /// <summary>The text of the drop hint. The XAML starts with the same.</summary>
    private const string DropHintText = "Drop to stash";
    private const string CopyGlyph = "\uE8C8";
    private const string CopiedGlyph = "\uE73E";

    private nint _taskbarHandle;
    private nint _parentTaskbarHandle;
    private nint _nativeHandle;
    private string _currentTitle = "No media playing";
    private string _currentArtist = "Start playback in a media app";
    private byte[]? _currentArtworkBytes;
    private int _artworkDecodeWidth;
    private bool _artworkRenderFailed;
    private bool _lyricsMode;
    private TimeSpan _lyricsOffset;
    private TimeSpan _lastLyricsPosition;
    private bool _hoverPlaybackOnlyMode;
    private bool _hoverControlsMode;
    private bool _drawerOpen;
    private bool _stashMode;
    private bool _focusMode;
    private readonly List<string> _focusGoals = [];
    private int _focusGoalIndex;
    private bool _stashDragActive;
    private bool _stashDragOut;
    /// <summary>
    /// The mouse button was down during this drag. A drag that never presses
    /// it - a touch drag, for instance - must not be taken for a finished one.
    /// </summary>
    private bool _stashDragButtonSeen;
    /// <summary>
    /// Watches the pointer while a drag hovers the widget. WPF raises no
    /// DragLeave at all when the drag ends over an element that is not a drop
    /// target, and the drop hint would then survive the drag.
    /// </summary>
    private readonly DispatcherTimer _stashDragWatchTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(120)
    };
    /// <summary>
    /// How long a refusal stays on screen. The drop hint is the element the
    /// user is looking at, so the reason for a refused drop goes there.
    /// </summary>
    private readonly DispatcherTimer _stashNoticeTimer = new()
    {
        Interval = TimeSpan.FromSeconds(4)
    };
    private readonly StashService _stash = new();
    private readonly Popup _focusGoalsPopup;
    private readonly Border _focusGoalsPopupBorder;
    private readonly ScrollViewer _focusGoalsPopupScroll;
    private readonly StackPanel _focusGoalList;
    private TextBox? _focusGoalEntryBox;
    private nint _focusEntryRestoreForeground;
    private StashItem? _stashPressItem;
    private Border? _stashPressChip;
    private Point _stashPressPoint;
    private bool _stashPressed;
    private readonly DispatcherTimer _stashDeleteRevealTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private Button? _stashPendingDeleteButton;
    private readonly DispatcherTimer _drawerHideTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };
    private readonly DispatcherTimer _progressTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private TimeSpan _progressPosition;
    private TimeSpan _progressDuration;
    private bool _progressPlaying;
    private long _progressAnchorTimestamp;
    private bool _canSeek;
    private bool _seeking;
    private double _seekFraction;
    private bool _showTranslation = true;
    private readonly DispatcherTimer _copyFeedbackTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(700)
    };
    private WidgetDisplayMode _displayMode = WidgetDisplayMode.Full;
    private LyricsSourceSettings _lyricsSourceSettings = LyricsSourceSettings.Default;
    private LyricsSource? _lyricsSource;
    private bool _lyricsLocked;
    private bool _startWithWindows;
    private bool _hideWhenIdle;
    private int _pauseHideSeconds;
    private bool _manualHidden;
    private nint _menuOwner;
    private bool _hidden;
    private string _hiddenReason = "";
    private IReadOnlyList<MediaPlayerOption> _players = Array.Empty<MediaPlayerOption>();
    private string? _activePlayerId;
    private string _pinnedPlayerId = "";

    private bool _lightTheme = true;
    private bool _themeRefreshQueued;
    private WidgetBlock _block = WidgetBlock.Right;
    private WidgetAlignment _alignment = WidgetAlignment.Right;
    private bool _taskbarCentered;
    private Rect _taskbarBounds;
    private Rect _availableBounds;
    private Rect _leftBlockBounds;
    private IReadOnlyList<TaskbarOption> _taskbarOptions = Array.Empty<TaskbarOption>();
    private string _selectedTaskbarDeviceId = "";
    private double _lastAvailableWidth = DefaultWidth;
    private double _responsiveLayoutWidth = -1;
    private LyricsDocument? _lyrics;
    private string _renderedOriginal = "";
    private string? _renderedTranslation;
    private TimeSpan? _renderedOriginalTime;
    private TimeSpan? _renderedTranslationTime;
    private TimeSpan? _originalTimeRemaining;
    private TimeSpan? _translationTimeRemaining;

    public event EventHandler? PreviousRequested;
    public event EventHandler? ToggleRequested;
    public event EventHandler? NextRequested;
    public event Action<object?, bool>? LyricsModeChanged;
    internal event Action<object?, WidgetDisplayMode>? DisplayModeChanged;
    internal event Action<object?, LyricsSourceSettings>? LyricsSourceSettingsChanged;
    internal event EventHandler? LyricsRefetchRequested;
    internal event Action<object?, bool>? LyricsLockChanged;
    internal event Action<object?, bool>? TranslationChanged;
    internal event Action<object?, bool>? StashModeChanged;
    internal event Action<object?, FocusStateChangedEventArgs>? FocusStateChanged;
    internal event Action<object?, bool>? StartupChanged;
    internal event Action<object?, bool>? HideWhenIdleChanged;
    internal event Action<object?, bool>? ManualHiddenChanged;
    internal event Action<object?, int>? PauseHideChanged;
    internal event Action<object?, string?>? PlayerSelectedChanged;

    /// <summary>
    /// The players that currently expose a media session, and the one being
    /// shown. With a single player there is nothing to choose, so the menu omits
    /// the list entirely.
    /// </summary>
    internal void SetPlayerOptions(
        IReadOnlyList<MediaPlayerOption> players,
        string? activePlayerId,
        string pinnedPlayerId)
    {
        _players = players;
        _activePlayerId = activePlayerId;
        _pinnedPlayerId = pinnedPlayerId;
    }
    internal event Action<object?, TimeSpan>? LyricsOffsetChanged;
    internal event Action<object?, string>? TaskbarSelectionChanged;
    internal event Action<object?, TimeSpan>? SeekRequested;
    internal event EventHandler? PlayerActivateRequested;
    internal event Action<object?, WidgetAlignment>? AlignmentChanged;
    internal event Action<object?, WidgetBlock>? BlockChanged;

    /// <summary>
    /// Raised when the taskbar icons switch between centred and left aligned,
    /// which decides whether a second block exists at all.
    /// </summary>
    internal event Action<object?, bool>? TaskbarCenteredChanged;

    public bool HasValidNativeHandle =>
        _nativeHandle != 0 && IsWindow(_nativeHandle);

    public MusicOverlayWindow()
    {
        InitializeComponent();
        _focusGoalList = new StackPanel();
        _focusGoalsPopupScroll = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _focusGoalList
        };
        _focusGoalsPopupBorder = new Border
        {
            Width = Width,
            Background = (Brush)Resources["FocusPopupBackground"],
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Language = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
            Child = _focusGoalsPopupScroll
        };
        _focusGoalsPopup = new Popup
        {
            PlacementTarget = ControlsReveal,
            Placement = PlacementMode.Top,
            VerticalOffset = 2,
            StaysOpen = false,
            Focusable = true,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = _focusGoalsPopupBorder
        };
        System.Windows.Input.FocusManager.SetIsFocusScope(_focusGoalsPopup, true);
        _focusGoalsPopup.Opened += (_, _) => _drawerHideTimer.Stop();
        _focusGoalsPopup.Closed += OnFocusGoalsPopupClosed;
        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += OnIsVisibleChanged;
        Closed += OnWindowClosed;
        _drawerHideTimer.Tick += OnDrawerHideTimerTick;
        _stashDeleteRevealTimer.Tick += OnStashDeleteRevealTick;
        _stashDragWatchTimer.Tick += OnStashDragWatchTick;
        _stashNoticeTimer.Tick += OnStashNoticeTick;
        _progressTimer.Tick += (_, _) => RenderProgress();
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer.Stop();
            CopyButton.Content = CopyGlyph;
        };
        _stash.ItemsChanged += OnStashItemsChanged;
        ApplyTaskbarTheme();
        RefreshStashUi();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _stash.ItemsChanged -= OnStashItemsChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private void OnUserPreferenceChanged(
        object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (_themeRefreshQueued)
            return;

        _themeRefreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _themeRefreshQueued = false;
            ApplyTaskbarTheme();
        });
    }

    /// <summary>
    /// The widget draws no background of its own, so its text sits directly on
    /// the taskbar and has to follow the taskbar's light or dark appearance.
    /// Windows keeps that setting in SystemUsesLightTheme; a preference change -
    /// switching the system theme - re-applies it.
    /// </summary>
    internal void ApplyTaskbarTheme()
    {
        var light = true;
        try
        {
            var value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme",
                1);
            light = value is not int flag || flag != 0;
        }
        catch (Exception)
        {
            // A missing key means the default appearance; light is the default.
        }

        _lightTheme = light;
        TaskbarLayoutDiagnostics.Write($"theme: {(light ? "light" : "dark")} taskbar");
        SetThemeBrush("TextPrimary", light ? 0xFF202124u : 0xFFEDEFF2u);
        SetThemeBrush("TextSecondary", light ? 0xFF50545Au : 0xFFA8AEB8u);
        SetThemeBrush("IconForeground", light ? 0xFF30343Au : 0xFFE3E6EAu);
        SetThemeBrush("Accent", light ? 0xFF167C69u : 0xFF4CC2A8u);
        SetThemeBrush("FocusGoalHoverBackground", light ? 0xFFC4E8FAu : 0xFF3C6078u);
        SetThemeBrush("FocusGoalBackground", light ? 0x66FFFFFFu : 0x42FFFFFFu);
        SetThemeBrush("FocusGoalAlternateBackground", light ? 0x40FFFFFFu : 0x28FFFFFFu);
        SetThemeBrush("FocusGoalCurrentBackground", light ? 0xA6FFFFFFu : 0x66FFFFFFu);
        SetThemeBrush("FocusGoalCurrentBorder", light ? 0x70FFFFFFu : 0x42FFFFFFu);
        SetThemeBrush("HoverOverlay", light ? 0x18000000u : 0x22FFFFFFu);
        SetThemeBrush("PressedOverlay", light ? 0x28000000u : 0x33FFFFFFu);
        SetThemeBrush("PlayOverlay", light ? 0x22000000u : 0x33FFFFFFu);
        SetThemeBrush("PlayOverlayHover", light ? 0x44000000u : 0x4DFFFFFFu);
        SetThemeBrush("PlayOverlayPressed", light ? 0x66000000u : 0x66FFFFFFu);
        SetThemeBrush("StashDropBackground", light ? 0x33167C69u : 0x334CC2A8u);
        SetLyricsMode(_lyricsMode);
        UpdateStashButtonVisuals();
        UpdateFocusButtonVisuals();
    }

    private void SetThemeBrush(string key, uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        Resources[key] = brush;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public void UpdateMedia(string title, string artist, byte[]? artworkBytes)
    {
        _currentTitle = string.IsNullOrWhiteSpace(title)
            ? "No media playing"
            : title;
        _currentArtist = string.IsNullOrWhiteSpace(artist)
            ? "Start playback in a media app"
            : artist;
        TitlePrimary.Text = TitleSecondary.Text = _currentTitle;
        ArtistPrimary.Text = ArtistSecondary.Text = _currentArtist;
        TitleCanvas.ToolTip = $"{_currentTitle}{Environment.NewLine}{_currentArtist}";
        ArtistCanvas.ToolTip = _currentArtist;

        // The same byte array means the same image: decoding it again would
        // only throw away the bitmap that is already on screen. A failed decode
        // and a changed display scale are the exceptions.
        var decodeWidth = GetArtworkDecodeWidth();
        if (!ReferenceEquals(artworkBytes, _currentArtworkBytes) ||
            decodeWidth != _artworkDecodeWidth ||
            _artworkRenderFailed)
        {
            _currentArtworkBytes = artworkBytes;
            _artworkDecodeWidth = decodeWidth;
            _artworkRenderFailed = !ApplyArtwork(artworkBytes, decodeWidth);
        }

        ScheduleMarqueeRefresh();
    }

    /// <summary>
    /// The width the cover is decoded at. The cover is rendered 48x48 DIP, so
    /// decoding it larger would keep a full resolution bitmap alive for a
    /// thumbnail.
    /// </summary>
    private int GetArtworkDecodeWidth()
    {
        var dpi = GetDpiScale(_taskbarHandle);
        return (int)Math.Max(
            48,
            Math.Ceiling(48 * Math.Max(dpi.DpiScaleX, dpi.DpiScaleY)));
    }

    private bool ApplyArtwork(byte[]? artworkBytes, int decodeWidth)
    {
        if (artworkBytes is not { Length: > 0 })
        {
            ArtworkImage.Source = null;
            ArtworkImage.Visibility = Visibility.Collapsed;
            ArtworkGlyph.Visibility = Visibility.Visible;
            return true;
        }

        try
        {
            using var stream = new MemoryStream(artworkBytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = decodeWidth;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();

            // Drop the previous bitmap before handing over the new one so old and
            // new artwork never both stay referenced.
            ArtworkImage.Source = null;
            ArtworkImage.Source = image;
            ArtworkImage.Visibility = Visibility.Visible;
            ArtworkGlyph.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception)
        {
            ArtworkImage.Source = null;
            ArtworkImage.Visibility = Visibility.Collapsed;
            ArtworkGlyph.Visibility = Visibility.Visible;
            return false;
        }
    }

    public void UpdatePlaybackState(
        bool isPlaying,
        bool canPlayPause,
        bool canGoPrevious,
        bool canGoNext,
        bool canSeek)
    {
        ToggleButton.Content = isPlaying ? "Ⅱ" : "▶";
        ToggleButton.IsEnabled = canPlayPause;
        HoverPlaybackButton.IsEnabled = canPlayPause;
        PreviousButton.IsEnabled = canGoPrevious;
        NextButton.IsEnabled = canGoNext;
        ToggleButton.SetValue(
            AutomationProperties.NameProperty,
            isPlaying ? "Pause" : "Play");
        _canSeek = canSeek;
        UpdateProgressCursor();
    }

    /// <summary>
    /// The bar is only clickable when the player accepts a seek *and* a total
    /// length is known - without one there is nothing to map the click onto.
    /// </summary>
    private bool ProgressInteractive => _canSeek && _progressDuration > TimeSpan.Zero;

    private void UpdateProgressCursor() =>
        ProgressHit.Cursor = ProgressInteractive ? System.Windows.Input.Cursors.Hand
            : System.Windows.Input.Cursors.Arrow;

    internal void UpdateLyrics(LyricsDocument? lyrics, TimeSpan position)
    {
        _lyrics = lyrics;
        _lastLyricsPosition = position;
        var lyricPosition = position - _lyricsOffset;
        if (lyricPosition < TimeSpan.Zero)
            lyricPosition = TimeSpan.Zero;
        var current = lyrics?.At(lyricPosition);
        var originalFrame = current?.Original;
        var translationFrame = _showTranslation ? current?.Translation : null;
        var original = originalFrame?.Text;
        var translation = translationFrame?.Text;
        var hasTranslation = !string.IsNullOrWhiteSpace(translation);
        var hasLine = _lyricsMode && !string.IsNullOrWhiteSpace(original);
        if (_focusMode)
        {
            UpdateFocusContent();
            return;
        }
        LyricsPanel.Visibility = hasLine ? Visibility.Visible : Visibility.Collapsed;
        MetadataTextPanel.Visibility = hasLine ? Visibility.Collapsed : Visibility.Visible;
        // Nothing to copy before the first line of the song, and nothing to
        // toggle when the source delivered no translation at all.
        CopyButton.IsEnabled = hasLine;
        TranslationButton.IsEnabled = lyrics is { TranslationLines.Count: > 0 };
        if (!hasLine) return;

        var originalChanged = original != _renderedOriginal || originalFrame!.Time != _renderedOriginalTime;
        var translationChanged = translation != _renderedTranslation || translationFrame?.Time != _renderedTranslationTime;
        var translationVisibilityChanged = hasTranslation != (_renderedTranslation is not null);
        if (!originalChanged && !translationChanged) return;
        _renderedOriginal = original!;
        _renderedTranslation = hasTranslation ? translation : null;
        _renderedOriginalTime = originalFrame!.Time;
        _renderedTranslationTime = translationFrame?.Time;
        _originalTimeRemaining = originalFrame.NextTime is { } originalNext
            ? originalNext - lyricPosition
            : null;
        _translationTimeRemaining = translationFrame?.NextTime is { } translationNext
            ? translationNext - lyricPosition
            : null;
        LyricsOriginalText.Text = _renderedOriginal;
        LyricsTranslationText.Text = _renderedTranslation ?? "";
        if (originalChanged)
            AnimateLineEnter(LyricsOriginalText);
        if (translationChanged)
            AnimateLineEnter(LyricsTranslationText);
        LyricsOriginalCanvas.VerticalAlignment = hasTranslation
            ? VerticalAlignment.Top
            : VerticalAlignment.Center;
        LyricsTranslationCanvas.Visibility = _renderedTranslation is null
            ? Visibility.Collapsed
            : Visibility.Visible;
        ScheduleLyricsMarqueeRefresh(
            originalChanged || translationVisibilityChanged,
            translationChanged || translationVisibilityChanged);
    }

    internal void SetLyricsMode(bool enabled)
    {
        _lyricsMode = enabled;
        // The brush comes from the theme resources, so it stays readable when the
        // taskbar switches appearance.
        LyricsButton.Foreground = (Brush)Resources[
            enabled ? "Accent" : "IconForeground"];
    }

    internal void SetDisplayMode(WidgetDisplayMode mode)
    {
        _displayMode = mode;
        var width = GetEffectiveWidth(_lastAvailableWidth, _lastAvailableWidth);
        if (Math.Abs(Width - width) > 0.5)
            Width = width;
        ApplyResponsiveLayout(width);
    }

    public TaskbarPositionResult PositionInAvailableArea(
        nint taskbarHandle,
        Rect taskbarBounds,
        Rect availableBounds,
        Rect leftBlockBounds = default,
        bool centered = false)
    {
        if (centered != _taskbarCentered)
        {
            _taskbarCentered = centered;
            TaskbarCenteredChanged?.Invoke(this, centered);
        }

        if (availableBounds.IsEmpty || availableBounds.Width <= 0 ||
            taskbarBounds.Height <= 0)
            return TaskbarPositionResult.NoSpace;

        var dpi = GetDpiScale(taskbarHandle);
        _leftBlockBounds = leftBlockBounds;
        _availableBounds = availableBounds;

        // Two blocks of free space exist when the taskbar icons are centred: one
        // left of the task list and one right of it. The block setting picks one
        // and the alignment setting picks the end of it - the taskbar corner or
        // the icon edge on the left, the icon edge or the notification area on
        // the right.
        var useLeftBlock = _block == WidgetBlock.Left &&
            !leftBlockBounds.IsEmpty &&
            leftBlockBounds.Width >= MinimumWidth * dpi.DpiScaleX;
        var block = useLeftBlock ? leftBlockBounds : availableBounds;

        var availableWidth = block.Width / dpi.DpiScaleX;
        var previousWidth = _lastAvailableWidth;
        _lastAvailableWidth = availableWidth;
        var width = GetEffectiveWidth(availableWidth, previousWidth);
        if (width < MinimumWidth)
            return TaskbarPositionResult.NoSpace;

        TaskbarLayoutDiagnostics.Write(
            $"place: width={width:F1} (current {Width:F1}) layoutMode={_responsiveLayoutWidth:F1} " +
            $"block={(useLeftBlock ? "left" : "right")} align={_alignment} " +
            $"avail={availableWidth:F1} prev={previousWidth:F1} " +
            $"mode={_displayMode} effective={GetEffectiveMode(availableWidth, previousWidth)}");
        if (Math.Abs(Width - width) > 0.5)
            Width = width;
        if (Math.Abs(_responsiveLayoutWidth - width) > 0.5)
            ApplyResponsiveLayout(width);
        _taskbarHandle = taskbarHandle;
        _taskbarBounds = taskbarBounds;

        var physicalWidth = width * dpi.DpiScaleX;
        var physicalHeight = Height * dpi.DpiScaleY;
        var physicalLeft = _alignment == WidgetAlignment.Left
            ? block.Left
            : block.Right - physicalWidth;
        var physicalTop = taskbarBounds.Top +
            (taskbarBounds.Height - physicalHeight) / 2;

        // Left/Top are deliberately not assigned: WPF would send its own
        // SetWindowPos for them - with screen coordinates, which a child window
        // does not use - and the window would move twice and repaint twice. A
        // child window is placed by the explicit SetWindowPos below only.
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != 0)
        {
            if (!AttachToTaskbar(handle, taskbarHandle))
                return TaskbarPositionResult.NotAttached;

            // The available area can change without moving the widget - its right
            // edge is what matters, and that stayed the same when the task list
            // grew on the other side. Repositioning anyway repaints the whole
            // layered window, which shows up as a flash.
            if (!NeedsReposition(handle, physicalLeft, physicalTop, physicalWidth, physicalHeight))
                return TaskbarPositionResult.Positioned;

            var rect = new NativeRect(
                (int)Math.Round(physicalLeft),
                (int)Math.Round(physicalTop),
                (int)Math.Round(physicalLeft + physicalWidth),
                (int)Math.Round(physicalTop + physicalHeight));
            MapWindowPoints(0, taskbarHandle, ref rect, 2);
            SetWindowPos(
                handle,
                HwndTop,
                rect.Left,
                rect.Top,
                (int)Math.Round(physicalWidth),
                (int)Math.Round(physicalHeight),
                SwpNoActivate);
        }

        return TaskbarPositionResult.Positioned;
    }

    /// <summary>
    /// Compares the target rectangle with the one the window already has. The
    /// widget is anchored to the right edge of the available area, so a lot of
    /// "layout changed" events do not move it at all.
    /// </summary>
    private static bool NeedsReposition(
        nint handle, double left, double top, double width, double height)
    {
        if (!GetWindowRect(handle, out var current))
            return true;

        return current.Left != (int)Math.Round(left) ||
               current.Top != (int)Math.Round(top) ||
               current.Right != (int)Math.Round(left + width) ||
               current.Bottom != (int)Math.Round(top + height);
    }

    private void ApplyResponsiveLayout(double width)
    {
        _responsiveLayoutWidth = width;
        var effectiveMode = GetEffectiveMode(width, width);
        _hoverControlsMode = effectiveMode == WidgetDisplayMode.Full;

        if (effectiveMode == WidgetDisplayMode.CoverOnly)
        {
            Artwork.Visibility = Visibility.Visible;
            ArtworkColumn.Width = new GridLength(1, GridUnitType.Star);
            Artwork.HorizontalAlignment = HorizontalAlignment.Center;
            MetadataPanel.Visibility = Visibility.Collapsed;
            MetadataColumn.Width = new GridLength(0);
            DockControlsInColumn(0);
            PlaybackControls.Visibility = Visibility.Collapsed;
            SetHoverPlaybackOnlyMode(true);
            return;
        }

        Artwork.Visibility = Visibility.Visible;
        Artwork.HorizontalAlignment = HorizontalAlignment.Left;
        ArtworkColumn.Width = new GridLength(50);
        PlaybackControls.Visibility = Visibility.Visible;
        SetHoverPlaybackOnlyMode(false);
        PreviousButton.Width = 22;
        ToggleButton.Width = 30;
        NextButton.Width = 22;

        if (effectiveMode == WidgetDisplayMode.CoverAndControls)
        {
            LyricsButton.Visibility = Visibility.Collapsed;
            LyricsButton.Width = 0;
            MetadataPanel.Visibility = Visibility.Collapsed;
            MetadataColumn.Width = new GridLength(1, GridUnitType.Star);
            DockControlsInColumn(74);
            return;
        }

        // Full: no separate controls column; the lyrics use the whole width and
        // the strip becomes a drawer over the text area.
        LyricsButton.Visibility = Visibility.Visible;
        LyricsButton.Width = 24;
        MetadataPanel.Visibility = Visibility.Visible;
        MetadataColumn.Width = new GridLength(1, GridUnitType.Star);
        ControlsColumn.Width = new GridLength(0);
        UpdateFocusContent();
        PlaceControlsAsDrawer();
        ScheduleMarqueeRefresh();
    }

    /// <summary>
    /// Puts the control strip back into its own column on the right, where every
    /// layout except the lyrics one shows it.
    /// </summary>
    private void DockControlsInColumn(double columnWidth)
    {
        ControlsColumn.Width = new GridLength(columnWidth);
        Grid.SetColumn(ControlsReveal, 2);
        ControlsReveal.BeginAnimation(FrameworkElement.HeightProperty, null);
        // The drawer fades itself out when it closes; without this the docked
        // strip would inherit that zero opacity and stay invisible.
        ControlsReveal.BeginAnimation(UIElement.OpacityProperty, null);
        ControlsReveal.Opacity = 1;
        ControlsReveal.Height = double.NaN;
        ControlsReveal.Background = null;
        ControlsReveal.BorderThickness = new Thickness(0);
        ControlsReveal.VerticalAlignment = VerticalAlignment.Stretch;
        DrawerLayout.Margin = new Thickness(0);
        PlaybackControls.HorizontalAlignment = HorizontalAlignment.Stretch;
        PlaybackControls.Margin = new Thickness(0);
        ProgressText.Visibility = Visibility.Collapsed;
        ProgressHit.Visibility = Visibility.Collapsed;
        ShelfScroll.Visibility = Visibility.Collapsed;
        ShelfHoverText.Visibility = Visibility.Collapsed;
        StashButton.Visibility = Visibility.Collapsed;
        FocusModeButton.Visibility = Visibility.Collapsed;
        FocusGoalsButton.Visibility = Visibility.Collapsed;
        CopyButton.Visibility = Visibility.Collapsed;
        TranslationButton.Visibility = Visibility.Collapsed;
        MetadataPanel.BeginAnimation(UIElement.OpacityProperty, null);
        MetadataPanel.Opacity = 1;
        _seeking = false;
        _drawerOpen = false;
        _drawerHideTimer.Stop();
        _progressTimer.Stop();
    }

    /// <summary>
    /// Moves the control strip over the text area, where it drops down from the
    /// top edge as a drawer with its own background.
    /// </summary>
    private void PlaceControlsAsDrawer()
    {
        Grid.SetColumn(ControlsReveal, 1);
        // No surface of its own: the taskbar shows through, so the drawer always
        // matches the taskbar colour whatever the wallpaper does to it. The
        // lyrics are faded out while it is open, so nothing shows through.
        ControlsReveal.Background = null;
        ControlsReveal.BorderThickness = new Thickness(0);
        ControlsReveal.VerticalAlignment = VerticalAlignment.Top;
        DrawerLayout.Margin = new Thickness(10, 0, 10, 0);
        PlaybackControls.HorizontalAlignment = HorizontalAlignment.Right;
        PlaybackControls.Margin = new Thickness(0);
        ProgressText.Visibility = Visibility.Visible;
        ProgressHit.Visibility = Visibility.Visible;
        StashButton.Visibility = Visibility.Visible;
        FocusModeButton.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        TranslationButton.Visibility = Visibility.Visible;
        UpdateTranslationButton();
        UpdateProgressCursor();
        RenderProgress();
        UpdateDrawerContent();
        ApplyDrawerRestState();
    }

    /// <summary>
    /// Puts the drawer back in place without animating: open where the pointer
    /// already is, closed everywhere else.
    /// </summary>
    private void ApplyDrawerRestState()
    {
        _drawerOpen = _hoverControlsMode &&
            (ContentArea.IsMouseOver || ControlsReveal.IsMouseOver || IsContextMenuOpen ||
             _focusGoalsPopup.IsOpen);
        ControlsReveal.BeginAnimation(FrameworkElement.HeightProperty, null);
        ControlsReveal.BeginAnimation(UIElement.OpacityProperty, null);
        ControlsReveal.Height = _drawerOpen ? DrawerRevealHeight : 0;
        ControlsReveal.Opacity = 1;

        // The drawer has no background, so the lyrics are hidden while it covers
        // them instead of showing through it.
        MetadataPanel.BeginAnimation(UIElement.OpacityProperty, null);
        MetadataPanel.Opacity = _drawerOpen ? 0 : 1;
        if (_drawerOpen)
        {
            _progressTimer.Start();
            RenderProgress();
        }
        else
        {
            _progressTimer.Stop();
        }
    }

    /// <summary>
    /// Feeds the progress bar with the position the widget last received. The
    /// media service only publishes a state when something changes, so the
    /// overlay advances the bar itself between those updates.
    /// </summary>
    internal void UpdateProgress(TimeSpan position, TimeSpan duration, bool isPlaying)
    {
        _progressPosition = position;
        _progressDuration = duration;
        _progressPlaying = isPlaying;
        _progressAnchorTimestamp = Stopwatch.GetTimestamp();
        UpdateProgressCursor();
        RenderProgress();
    }

    private void RenderProgress()
    {
        var position = _seeking ? PreviewPosition() : CurrentProgressPosition();
        if (_progressDuration > TimeSpan.Zero)
        {
            ProgressText.Text =
                $"{FormatPlaybackTime(position)} / {FormatPlaybackTime(_progressDuration)}";
            var fraction = Math.Clamp(
                position.TotalSeconds / _progressDuration.TotalSeconds, 0, 1);
            ProgressFill.Width = Math.Max(0, ProgressTrack.ActualWidth * fraction);
            return;
        }

        // The player reports no length (an empty timeline), so only the elapsed
        // time can be shown - the bar itself would have nothing to measure.
        ProgressText.Text = FormatPlaybackTime(position);
        ProgressFill.Width = 0;
    }

    private TimeSpan CurrentProgressPosition()
    {
        var position = _progressPosition;
        if (_progressPlaying)
            position += Stopwatch.GetElapsedTime(_progressAnchorTimestamp);
        if (_progressDuration > TimeSpan.Zero && position > _progressDuration)
            position = _progressDuration;
        return position < TimeSpan.Zero ? TimeSpan.Zero : position;
    }

    private static string FormatPlaybackTime(TimeSpan value) =>
        $"{(int)value.TotalMinutes}:{value.Seconds:00}";

    private TimeSpan PreviewPosition() => TimeSpan.FromTicks(
        (long)(_progressDuration.Ticks * Math.Clamp(_seekFraction, 0, 1)));

    private void OnProgressMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!ProgressInteractive)
            return;

        _seeking = true;
        // Stop the interpolation so the preview is not overwritten mid-drag.
        _progressTimer.Stop();
        _seekFraction = FractionAt(e.GetPosition(ProgressHit).X);
        RenderProgress();
        ProgressHit.CaptureMouse();
        e.Handled = true;
    }

    private void OnProgressMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_seeking)
            return;

        _seekFraction = FractionAt(e.GetPosition(ProgressHit).X);
        RenderProgress();
    }

    private void OnProgressMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_seeking)
            return;

        _seekFraction = FractionAt(e.GetPosition(ProgressHit).X);
        CommitSeek();
        if (ProgressHit.IsMouseCaptured)
            ProgressHit.ReleaseMouseCapture();
    }

    private void OnProgressLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_seeking)
            return;

        // Capture can be lost without a mouse-up (the context menu, alt-tab).
        // Keep the preview position: the user still asked to go there.
        CommitSeek();
    }

    private double FractionAt(double x)
    {
        var width = ProgressHit.ActualWidth;
        return width <= 0 ? 0 : Math.Clamp(x / width, 0, 1);
    }

    private void CommitSeek()
    {
        _seeking = false;
        _progressTimer.Start();
        var target = PreviewPosition();
        // Move the widget right away; the player may take a moment to catch up.
        _progressPosition = target;
        _progressAnchorTimestamp = Stopwatch.GetTimestamp();
        RenderProgress();
        SeekRequested?.Invoke(this, target);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var text = CurrentLyricText();
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            // The clipboard can be held open by another process; doing nothing
            // is better than crashing the widget.
            return;
        }

        CopyButton.Content = CopiedGlyph;
        _copyFeedbackTimer.Stop();
        _copyFeedbackTimer.Start();
    }

    /// <summary>
    /// What the copy button puts on the clipboard: the line on screen, so the
    /// translation is only included while it is displayed.
    /// </summary>
    private string CurrentLyricText()
    {
        if (string.IsNullOrWhiteSpace(_renderedOriginal))
            return "";
        return string.IsNullOrWhiteSpace(_renderedTranslation)
            ? _renderedOriginal
            : _renderedOriginal + Environment.NewLine + _renderedTranslation;
    }

    /// <summary>
    /// Whether the translation line is shown. Kept in settings.json, so the
    /// choice survives a restart.
    /// </summary>
    internal void SetShowTranslation(bool enabled)
    {
        _showTranslation = enabled;
        UpdateTranslationButton();
        if (_lyrics is not null)
            UpdateLyrics(_lyrics, _lastLyricsPosition);
    }

    private void OnTranslationClick(object sender, RoutedEventArgs e)
    {
        SetShowTranslation(!_showTranslation);
        TranslationChanged?.Invoke(this, _showTranslation);
    }

    internal void SetStartWithWindows(bool enabled) => _startWithWindows = enabled;

    internal void SetHideWhenIdle(bool enabled) => _hideWhenIdle = enabled;

    internal void SetPauseHideSeconds(int seconds) => _pauseHideSeconds = seconds;

    internal void SetManualHidden(bool hidden) => _manualHidden = hidden;

    /// <summary>
    /// The window the context menu belongs to. It has to be a top-level window of
    /// this process: TrackPopupMenuEx refuses to run its modal loop while the
    /// owner is not the foreground window, and SetForegroundWindow never succeeds
    /// for the widget itself - it is a WS_EX_NOACTIVATE child of the taskbar. The
    /// tray icon's hidden window is used instead. This does not close the Start
    /// menu: it only makes the menu appear where and when it is asked for.
    /// </summary>
    internal void SetMenuOwner(nint owner) => _menuOwner = owner;

    /// <summary>
    /// The service owns why the widget is hidden - by hand, no media, paused for
    /// a while - and hands the answer down with a word for the menu. The window
    /// only turns transparent: it is a child of the taskbar and stays attached, so
    /// it has to be revealed rather than recreated.
    /// </summary>
    internal void SetHidden(bool hidden, string reason)
    {
        _hiddenReason = reason;
        if (_hidden == hidden)
            return;

        _hidden = hidden;
        ApplyHiddenState();
    }

    /// <summary>
    /// The service hides the widget when nothing is playing, but a stash that is
    /// armed has to stay usable without media: the mode keeps the window
    /// visible. Turning the mode off re-applies the service's last request.
    /// </summary>
    private void ApplyHiddenState()
    {
        var visible = !_hidden || _stashMode;
        Opacity = visible ? 1 : 0;
        IsHitTestVisible = visible;
        if (!visible)
            SetDrawerOpen(false);
    }

    private void UpdateTranslationButton() =>
        TranslationButton.Foreground = _showTranslation ? AccentBrush : InactiveBrush;

    private void SetDrawerOpen(bool open)
    {
        if (!_hoverControlsMode || _drawerOpen == open)
            return;

        TaskbarLayoutDiagnostics.Write($"drawer {(open ? "open" : "close")}");
        _drawerOpen = open;
        if (open)
        {
            _progressTimer.Start();
            // The bar is sized from the track width, which is only known after
            // the drawer has been laid out.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RenderProgress));
        }
        else
        {
            _progressTimer.Stop();
            ClearShelfHover();
        }

        var easing = new CubicEase
        {
            EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn
        };
        ControlsReveal.BeginAnimation(
            FrameworkElement.HeightProperty,
            new DoubleAnimation(open ? DrawerRevealHeight : 0,
                TimeSpan.FromMilliseconds(open ? 180 : 140))
            {
                EasingFunction = easing,
                FillBehavior = FillBehavior.HoldEnd
            });

        // The height alone makes the panel slide over the lyrics as a hard edge;
        // fading it in at the same time softens that line.
        ControlsReveal.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(open ? 1 : 0, TimeSpan.FromMilliseconds(open ? 160 : 120))
            {
                EasingFunction = easing,
                FillBehavior = FillBehavior.HoldEnd
            });

        // The lyrics step aside as the drawer arrives, so the drawer itself needs
        // no background to hide them.
        MetadataPanel.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(open ? 0 : 1, TimeSpan.FromMilliseconds(open ? 120 : 140))
            {
                EasingFunction = easing,
                FillBehavior = FillBehavior.HoldEnd
            });
    }

    private void OnContentMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _drawerHideTimer.Stop();
        SetDrawerOpen(true);
    }

    private void OnContentMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (IsContextMenuOpen || _stashDragActive)
            return;

        // The text area and the drawer are siblings, so moving onto the open
        // drawer leaves the text area for a moment. The short delay turns that
        // into a hand-over instead of a flicker.
        _drawerHideTimer.Stop();
        _drawerHideTimer.Start();
    }

    private void OnDrawerHideTimerTick(object? sender, EventArgs e)
    {
        _drawerHideTimer.Stop();
        if (_stashDragActive || ContentArea.IsMouseOver ||
            ControlsReveal.IsMouseOver || IsContextMenuOpen || _focusGoalsPopup.IsOpen)
            return;
        SetDrawerOpen(false);
    }

    // ---- Stash -------------------------------------------------------------

    private void OnStashClick(object sender, RoutedEventArgs e) =>
        ToggleStashMode();

    private void OnFocusModeClick(object sender, RoutedEventArgs e)
    {
        _focusMode = !_focusMode;
        if (!_focusMode)
            _focusGoalsPopup.IsOpen = false;
        UpdateFocusContent();
        UpdateDrawerContent();
        UpdateFocusButtonVisuals();
        RaiseFocusStateChanged();
    }

    private void OnFocusGoalsClick(object sender, RoutedEventArgs e)
    {
        RebuildFocusGoalList();
        _focusGoalsPopup.IsOpen = !_focusGoalsPopup.IsOpen;
        if (_focusGoalsPopup.IsOpen)
        {
            _focusGoalsPopupBorder.Width = ControlsReveal.ActualWidth;
            _focusGoalsPopupScroll.MaxHeight = DrawerRevealHeight * 6;
            _drawerHideTimer.Stop();
        }
    }

    private void DeleteFocusGoalAt(int index)
    {
        if (index < 0 || index >= _focusGoals.Count)
            return;
        _focusGoals.RemoveAt(index);
        if (_focusGoals.Count == 0)
            _focusGoalIndex = 0;
        else if (index < _focusGoalIndex)
            _focusGoalIndex--;
        else if (_focusGoalIndex >= _focusGoals.Count)
            _focusGoalIndex = _focusGoals.Count - 1;
        UpdateFocusContent();
        RebuildFocusGoalList();
        UpdateDrawerContent();
        RaiseFocusStateChanged();
    }

    private void SelectFocusGoal(int index)
    {
        if (index < 0 || index >= _focusGoals.Count)
            return;
        if (index == _focusGoalIndex)
        {
            _focusGoalsPopup.IsOpen = false;
            return;
        }
        _focusGoalIndex = index;
        UpdateFocusContent();
        RebuildFocusGoalList();
        UpdateDrawerContent();
        RaiseFocusStateChanged();
        _focusGoalsPopup.IsOpen = false;
    }

    private void RebuildFocusGoalList()
    {
        _focusGoalList.Children.Clear();
        var displayOrder = Enumerable.Range(0, _focusGoals.Count)
            .OrderBy(index => index == _focusGoalIndex ? 0 : 1)
            .ThenBy(index => index);
        var alternateRowIndex = 0;
        foreach (var index in displayOrder)
        {
            var goalIndex = index;
            var goal = _focusGoals[index];
            var isCurrentGoal = index == _focusGoalIndex;
            var rowBackground = isCurrentGoal
                ? (Brush)Resources["FocusGoalCurrentBackground"]
                : alternateRowIndex++ % 2 == 0
                    ? (Brush)Resources["FocusGoalBackground"]
                    : (Brush)Resources["FocusGoalAlternateBackground"];
            var rowHeight = Math.Max(36, DrawerRevealHeight * 0.7);
            var row = new Border
            {
                Background = rowBackground,
                Margin = new Thickness(0),
                Padding = new Thickness(0),
                Height = rowHeight,
                BorderBrush = isCurrentGoal
                    ? (Brush)Resources["FocusGoalCurrentBorder"]
                    : Brushes.Transparent,
                BorderThickness = isCurrentGoal ? new Thickness(1) : new Thickness(0)
            };
            row.MouseEnter += (_, _) =>
                row.Background = (Brush)Resources["FocusGoalHoverBackground"];
            row.MouseLeave += (_, _) => row.Background = rowBackground;
            var rowLayout = new Grid();
            rowLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            rowLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

            if (isCurrentGoal)
            {
                var pin = new TextBlock
                {
                    Text = "\uE718",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Foreground = (Brush)Resources["Accent"],
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Current focus goal"
                };
                Grid.SetColumn(pin, 0);
                rowLayout.Children.Add(pin);
            }

            var choose = new Button
            {
                Content = new TextBlock
                {
                    Text = goal,
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    Language = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
                    Foreground = (Brush)Resources["TextPrimary"],
                    FontSize = 15,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = goal,
                    Margin = new Thickness(4, 0, 4, 0)
                },
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Height = Math.Max(0, rowHeight - 2),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Cursor = System.Windows.Input.Cursors.Hand,
                Focusable = false
            };
            AutomationProperties.SetName(choose, $"Focus on {goal}");
            choose.Click += (_, _) => SelectFocusGoal(goalIndex);
            Grid.SetColumn(choose, 1);

            var delete = new Button
            {
                Content = "×",
                Style = (Style)Resources["FocusGoalDeleteButton"],
                Width = 28,
                Height = 28,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(2, 2, 8, 2),
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 13
            };
            AutomationProperties.SetName(delete, $"Delete {goal}");
            delete.Click += (_, e) =>
            {
                e.Handled = true;
                DeleteFocusGoalAt(goalIndex);
            };
            Grid.SetColumn(delete, 2);

            rowLayout.Children.Add(choose);
            rowLayout.Children.Add(delete);
            row.Child = rowLayout;
            _focusGoalList.Children.Add(row);
        }

        var addRow = new Border
        {
            Background = Brushes.Transparent,
            Height = Math.Max(36, DrawerRevealHeight * 0.7)
        };
        addRow.MouseEnter += (_, _) =>
            addRow.Background = (Brush)Resources["FocusGoalHoverBackground"];
        addRow.MouseLeave += (_, _) => addRow.Background = Brushes.Transparent;

        if (_focusGoalEntryBox is { } entryBox)
        {
            var entryLayout = new Grid();
            entryLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            entryLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            entryLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            entryBox.Height = Math.Max(0, addRow.Height - 2);
            Grid.SetColumn(entryBox, 1);

            var confirm = new Button
            {
                Content = "✓",
                Style = (Style)Resources["FocusGoalDeleteButton"],
                Foreground = (Brush)Resources["Accent"],
                Width = 28,
                Height = 28,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(2, 2, 8, 2),
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 15
            };
            AutomationProperties.SetName(confirm, "Confirm focus goal");
            confirm.Click += (_, _) => CommitFocusGoalEntry();
            Grid.SetColumn(confirm, 2);

            if (entryBox.Parent is Panel parentPanel)
                parentPanel.Children.Remove(entryBox);
            entryLayout.Children.Add(entryBox);
            entryLayout.Children.Add(confirm);
            addRow.Child = entryLayout;
        }
        else
        {
            var addButton = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Height = Math.Max(0, addRow.Height - 2),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Cursor = System.Windows.Input.Cursors.Hand,
                Focusable = false,
                Content = new TextBlock
                {
                    Text = "+   Add focus goal",
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    Language = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
                    Foreground = (Brush)Resources["TextSecondary"],
                    FontSize = 14,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            AutomationProperties.SetName(addButton, "Add focus goal");
            addButton.Click += (_, _) => StartFocusGoalEntry();
            addRow.Child = addButton;
        }

        _focusGoalList.Children.Add(addRow);
    }

    private void StartFocusGoalEntry()
    {
        if (_focusGoalEntryBox is not null)
            return;

        var entryBox = new TextBox
        {
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            Language = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
            Foreground = (Brush)Resources["TextPrimary"],
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 0, 4, 0),
            FontSize = 15,
            MaxLength = 200,
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            AcceptsReturn = false,
            Focusable = true
        };
        AutomationProperties.SetName(entryBox, "New focus goal");
        entryBox.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                e.Handled = true;
                CommitFocusGoalEntry();
            }
            else if (e.Key == System.Windows.Input.Key.Escape)
            {
                e.Handled = true;
                CancelFocusGoalEntry();
            }
        };
        _focusGoalEntryBox = entryBox;
        _focusGoalsPopup.StaysOpen = true;
        RebuildFocusGoalList();
        if (_focusEntryRestoreForeground == 0)
            _focusEntryRestoreForeground = NativeMethods.GetForegroundWindow();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_focusGoalsPopup.IsOpen || !ReferenceEquals(_focusGoalEntryBox, entryBox))
                return;

            var popupActivated = false;
            if (HwndSource.FromVisual(entryBox) is HwndSource source &&
                source.Handle != 0)
            {
                NativeMethods.SetForegroundWindow(source.Handle);
                NativeMethods.SetFocus(source.Handle);
                popupActivated = NativeMethods.GetForegroundWindow() == source.Handle;
            }
            entryBox.Focus();
            System.Windows.Input.Keyboard.Focus(entryBox);
            if (!popupActivated ||
                !ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, entryBox))
                ShowFocusGoalDialog(entryBox.Text);
        }));
    }

    private void ShowFocusGoalDialog(string initialGoal)
    {
        _focusGoalEntryBox = null;
        _focusGoalsPopup.StaysOpen = false;
        _focusGoalsPopup.IsOpen = false;
        var dialog = new FocusGoalDialog
        {
            Owner = this,
            InitialGoal = initialGoal
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.Goal))
            AddFocusGoal(dialog.Goal);
        else
            RebuildFocusGoalList();
    }

    private void CommitFocusGoalEntry()
    {
        var goal = _focusGoalEntryBox?.Text.Trim();
        _focusGoalEntryBox = null;
        _focusGoalsPopup.StaysOpen = false;
        if (string.IsNullOrWhiteSpace(goal))
        {
            RebuildFocusGoalList();
            _focusGoalsPopup.IsOpen = false;
            return;
        }

        AddFocusGoal(goal);
        _focusGoalsPopup.IsOpen = false;
    }

    private void AddFocusGoal(string value)
    {
        var goal = value.Trim();
        if (string.IsNullOrWhiteSpace(goal))
            return;
        _focusGoals.Add(goal.Length > 200 ? goal[..200] : goal);
        _focusGoalIndex = _focusGoals.Count - 1;
        UpdateFocusContent();
        RebuildFocusGoalList();
        UpdateDrawerContent();
        RaiseFocusStateChanged();
    }

    private void CancelFocusGoalEntry()
    {
        if (_focusGoalEntryBox is null)
            return;
        _focusGoalEntryBox = null;
        _focusGoalsPopup.StaysOpen = false;
        RebuildFocusGoalList();
    }

    private void OnFocusGoalsPopupClosed(object? sender, EventArgs e)
    {
        CancelFocusGoalEntry();
        if (_focusEntryRestoreForeground != 0)
        {
            NativeMethods.SetForegroundWindow(_focusEntryRestoreForeground);
            _focusEntryRestoreForeground = 0;
        }
        if (!ContentArea.IsMouseOver && !ControlsReveal.IsMouseOver)
            _drawerHideTimer.Start();
    }

    internal void SetFocusState(bool enabled, IReadOnlyList<string> goals, int goalIndex)
    {
        _focusMode = enabled;
        _focusGoals.Clear();
        _focusGoals.AddRange(goals.Where(goal => !string.IsNullOrWhiteSpace(goal)));
        _focusGoalIndex = _focusGoals.Count == 0 ? 0 : Math.Clamp(goalIndex, 0, _focusGoals.Count - 1);
        UpdateFocusContent();
        RebuildFocusGoalList();
        UpdateDrawerContent();
        UpdateFocusButtonVisuals();
    }

    private void UpdateFocusContent()
    {
        var active = _focusMode;
        FocusGoalText.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            MetadataTextPanel.Visibility = Visibility.Collapsed;
            LyricsPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            UpdateLyrics(_lyrics, _lastLyricsPosition);
        }
        FocusGoalText.Text = _focusGoals.Count == 0
            ? "Add a focus goal"
            : _focusGoals[_focusGoalIndex];
        FocusGoalText.ToolTip = _focusGoals.Count == 0 ? null : FocusGoalText.Text;
        UpdateFocusButtonVisuals();
    }

    private void UpdateFocusButtonVisuals()
    {
        FocusModeButton.Foreground = (Brush)Resources[
            _focusMode ? "Accent" : "IconForeground"];
        FocusGoalsButton.Foreground = (Brush)Resources[
            _focusMode ? "Accent" : "IconForeground"];
        FocusGoalsButton.ToolTip = _focusGoals.Count == 0
            ? "No focus goals"
            : $"Choose focus goal ({_focusGoalIndex + 1}/{_focusGoals.Count})";
    }

    private void RaiseFocusStateChanged() => FocusStateChanged?.Invoke(
        this, new FocusStateChangedEventArgs(
            _focusMode, [.. _focusGoals], _focusGoalIndex));

    private void ToggleStashMode()
    {
        SetStashMode(!_stashMode);
        StashModeChanged?.Invoke(this, _stashMode);
    }

    /// <summary>
    /// Applies the mode without notifying: the service calls this once at
    /// startup with the saved value. The click and the menu go through
    /// ToggleStashMode so the change is written back to settings.json.
    /// </summary>
    internal void SetStashMode(bool enabled)
    {
        _stashMode = enabled;
        StashDropSurface.Visibility = enabled
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!enabled)
        {
            _stashDragActive = false;
            _stashDragWatchTimer.Stop();
            StashDropOverlay.Visibility = Visibility.Collapsed;
            ClearShelfHover();
        }

        UpdateStashButtonVisuals();
        UpdateDrawerContent();
        ApplyHiddenState();
        StashDiagnostics.Write(
            $"stash mode {(enabled ? "on" : "off")} items={_stash.Count} " +
            $"full={_hoverControlsMode} drawer={_drawerOpen}");
    }

    private void UpdateStashButtonVisuals() =>
        StashButton.Foreground = (Brush)Resources[
            _stashMode ? "Accent" : "IconForeground"];

    private void OnStashItemsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
            RefreshStashUi();
        else
            Dispatcher.BeginInvoke(new Action(RefreshStashUi));
    }

    private void RefreshStashUi()
    {
        var count = _stash.Count;
        StashCountText.Text = count.ToString(CultureInfo.InvariantCulture);
        StashCountBadge.Visibility = count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        RebuildShelfRail();
        UpdateDrawerContent();
        if (count == 0)
            ClearShelfHover();
    }

    private void RebuildShelfRail()
    {
        ClearShelfHover();
        ShelfRail.Children.Clear();
        foreach (var item in _stash.Items)
            ShelfRail.Children.Add(CreateStashChip(item));

        if (ShelfScroll.Visibility == Visibility.Visible)
            ShelfScroll.ScrollToHorizontalOffset(0);
    }

    /// <summary>
    /// The drawer shows the controls unless the stash mode is on and there is
    /// something to show; then the shelf replaces the progress text and the
    /// lyric-only buttons, while previous/play/next stay within reach.
    /// </summary>
    private void UpdateDrawerContent()
    {
        var shelf = _hoverControlsMode && _stashMode && _stash.Count > 0;
        FocusModeButton.Visibility = _hoverControlsMode
            ? Visibility.Visible
            : Visibility.Collapsed;
        FocusGoalsButton.Visibility = _hoverControlsMode && _focusMode ? Visibility.Visible : Visibility.Collapsed;
        ShelfScroll.Visibility = shelf
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (shelf)
        {
            ProgressText.Visibility = Visibility.Collapsed;
            CopyButton.Visibility = Visibility.Collapsed;
            TranslationButton.Visibility = Visibility.Collapsed;
            LyricsButton.Visibility = Visibility.Collapsed;
            PreviousButton.Visibility = Visibility.Visible;
            ToggleButton.Visibility = Visibility.Visible;
            NextButton.Visibility = Visibility.Visible;
            StashButton.Visibility = Visibility.Visible;
            return;
        }

        if (!_hoverControlsMode)
            return;

        ProgressText.Visibility = Visibility.Visible;
        CopyButton.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
        TranslationButton.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
        LyricsButton.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
        PreviousButton.Visibility = Visibility.Visible;
        ToggleButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;
        StashButton.Visibility = Visibility.Visible;
        ClearShelfHover();
    }

    /// <summary>
    /// The shelf has no room for a tooltip window, and a WPF Popup would pay
    /// its first-open cost at exactly the wrong moment. The chip's name takes
    /// the progress bar's line instead; the bar comes back on leave.
    /// </summary>
    private void ClearShelfHover()
    {
        _stashDeleteRevealTimer.Stop();
        if (_stashPendingDeleteButton is { } button)
        {
            button.Visibility = Visibility.Collapsed;
            _stashPendingDeleteButton = null;
        }

        ShelfHoverText.Visibility = Visibility.Collapsed;
        if (_hoverControlsMode)
            ProgressHit.Visibility = Visibility.Visible;
    }

    private void OnStashDeleteRevealTick(object? sender, EventArgs e)
    {
        _stashDeleteRevealTimer.Stop();
        if (_stashPendingDeleteButton is { } button)
            button.Visibility = Visibility.Visible;
    }

    private void ShowShelfHover(StashItem item)
    {
        ShelfHoverText.Text = item.HoverText;
        ShelfHoverText.Visibility = Visibility.Visible;
        ProgressHit.Visibility = Visibility.Collapsed;
    }

    private void ShowShelfMessage(string message)
    {
        ShelfHoverText.Text = message;
        ShelfHoverText.Visibility = Visibility.Visible;
        ProgressHit.Visibility = Visibility.Collapsed;
    }

    private Border CreateStashChip(StashItem item)
    {
        var chip = new Border
        {
            Width = 30,
            Height = 30,
            Margin = new Thickness(0, 0, 5, 0),
            CornerRadius = new CornerRadius(6),
            Cursor = item.IsPending
                ? System.Windows.Input.Cursors.Arrow
                : System.Windows.Input.Cursors.Hand,
            Tag = item,
            SnapsToDevicePixels = true,
            Opacity = item.IsPending ? 0.65 : 1
        };
        chip.SetResourceReference(Border.BackgroundProperty, "HoverOverlay");

        UIElement content;
        if (item.IsPending)
        {
            content = CreateChipText("···", 11);
        }
        else if (item.Kind == StashItemKind.Image)
        {
            var thumbnail = _stash.LoadThumbnail(item, 60);
            content = thumbnail is null
                ? CreateChipText("IMG", 8)
                : new System.Windows.Shapes.Rectangle
                {
                    RadiusX = 5,
                    RadiusY = 5,
                    Fill = new ImageBrush(thumbnail)
                    {
                        Stretch = Stretch.UniformToFill
                    }
                };
        }
        else if (item.Kind == StashItemKind.Text)
        {
            content = CreateChipText("Aa", 11, bold: true);
        }
        else if (item.Kind == StashItemKind.Folder)
        {
            var folder = CreateChipText("\uD83D\uDCC1", 12);
            folder.FontFamily = new FontFamily("Segoe UI Symbol");
            content = folder;
        }
        else
        {
            content = CreateChipText(
                ExtensionLabel(item.Name), 9, bold: true);
        }

        var layout = new Grid();
        layout.Children.Add(content);

        if (!item.IsPending)
        {
            // A delete button per chip, bound to this item. It is revealed
            // after a short hover so a quick grab for a drag never lands on
            // it. The rest of the chip stays the drag/click surface.
            var delete = new Button
            {
                Style = (Style)Resources["StashChipDeleteButton"],
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 1, 0),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetName(delete, $"Delete {item.Name}");
            delete.Click += (_, _) =>
            {
                ClearShelfHover();
                _stash.Remove(item);
                StashDiagnostics.Write($"deleted '{item.Name}'");
            };
            layout.Children.Add(delete);

            chip.MouseLeftButtonDown += OnStashChipMouseDown;
            chip.MouseMove += OnStashChipMouseMove;
            chip.MouseLeftButtonUp += OnStashChipMouseUp;
            chip.MouseRightButtonUp += OnStashChipRightButtonUp;
            chip.MouseEnter += (_, _) =>
            {
                _stashDeleteRevealTimer.Stop();
                _stashPendingDeleteButton = delete;
                _stashDeleteRevealTimer.Start();
            };
            chip.MouseLeave += (_, _) =>
            {
                _stashDeleteRevealTimer.Stop();
                if (ReferenceEquals(_stashPendingDeleteButton, delete))
                    _stashPendingDeleteButton = null;
                delete.Visibility = Visibility.Collapsed;
            };
        }

        chip.Child = layout;
        chip.MouseEnter += OnStashChipMouseEnter;
        chip.MouseLeave += OnStashChipMouseLeave;
        return chip;
    }

    private TextBlock CreateChipText(
        string text, double fontSize, bool bold = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        block.SetResourceReference(
            TextBlock.ForegroundProperty, "IconForeground");
        return block;
    }

    private static string ExtensionLabel(string name)
    {
        var extension = Path.GetExtension(name).TrimStart('.');
        if (extension.Length == 0)
            return "▤";
        var label = extension.Length > 3 ? extension[..3] : extension;
        return label.ToUpperInvariant();
    }

    private void OnStashChipMouseDown(
        object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left ||
            sender is not Border { Tag: StashItem item } chip)
            return;

        _stashPressed = true;
        _stashPressItem = item;
        _stashPressChip = chip;
        _stashPressPoint = e.GetPosition(this);
        chip.CaptureMouse();
        e.Handled = true;
    }

    private void OnStashChipMouseMove(
        object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_stashPressed || _stashPressItem is null ||
            _stashPressChip is null)
            return;

        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
        {
            ResetStashPress();
            return;
        }

        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _stashPressPoint.X) <
                SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _stashPressPoint.Y) <
                SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _stashPressItem;
        var chip = _stashPressChip;
        ResetStashPress();
        StartStashDrag(item, chip);
        e.Handled = true;
    }

    private void OnStashChipMouseUp(
        object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left ||
            !_stashPressed || _stashPressItem is null)
            return;

        var item = _stashPressItem;
        ResetStashPress();
        CopyStashItemToClipboard(item);
        e.Handled = true;
    }

    private void ResetStashPress()
    {
        _stashPressed = false;
        _stashPressItem = null;
        _stashPressChip?.ReleaseMouseCapture();
        _stashPressChip = null;
    }

    private void StartStashDrag(StashItem item, UIElement source)
    {
        var data = CreateStashDataObject(item);
        if (data is null)
            return;

        _stashDragActive = true;
        _stashDragOut = true;
        try
        {
            StashDiagnostics.Write($"drag-out '{item.Name}' ({item.Kind})");
            var result = DragDrop.DoDragDrop(
                source, data, DragDropEffects.Copy);
            StashDiagnostics.Write($"drag-out end result={result}");
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"drag-out failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _stashDragOut = false;
            _stashDragActive = false;
        }
    }

    private DataObject? CreateStashDataObject(StashItem item)
    {
        if (item.Kind == StashItemKind.Text)
            return new DataObject(DataFormats.UnicodeText, item.Text ?? "");

        var path = _stash.GetAbsolutePath(item);
        if (path is null ||
            (!File.Exists(path) && !Directory.Exists(path)))
        {
            StashDiagnostics.WriteError(
                $"missing stash file for '{item.Name}'");
            return null;
        }

        return new DataObject(DataFormats.FileDrop, new[] { path });
    }

    private void CopyStashItemToClipboard(StashItem item)
    {
        try
        {
            switch (item.Kind)
            {
                case StashItemKind.Text:
                    Clipboard.SetText(item.Text ?? "");
                    break;
                case StashItemKind.Image:
                    var image = _stash.LoadImage(item);
                    if (image is not null)
                        Clipboard.SetImage(image);
                    break;
                default:
                    var path = _stash.GetAbsolutePath(item);
                    if (path is not null &&
                        (File.Exists(path) || Directory.Exists(path)))
                    {
                        Clipboard.SetFileDropList(
                            new StringCollection { path });
                    }
                    break;
            }

            ShowShelfMessage("Copied to clipboard");
            StashDiagnostics.Write($"copied '{item.Name}' to clipboard");
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"clipboard failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnStashChipMouseEnter(
        object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is Border { Tag: StashItem item })
            ShowShelfHover(item);
    }

    private void OnStashChipMouseLeave(
        object sender, System.Windows.Input.MouseEventArgs e) =>
        ClearShelfHover();

    private void OnStashChipRightButtonUp(
        object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: StashItem item })
            return;

        e.Handled = true;
        var position = PointToScreen(e.GetPosition(this));
        const int copy = 900;
        const int reveal = 901;
        const int delete = 902;

        using var menu = new NativeMenu();
        menu.AddItem("Copy to clipboard", copy);
        if (item.Kind != StashItemKind.Text)
            menu.AddItem("Show in Explorer", reveal);
        menu.AddSeparator();
        menu.AddItem("Delete", delete);

        var owner = _menuOwner != 0
            ? _menuOwner
            : _nativeHandle != 0 ? _nativeHandle : _taskbarHandle;
        _menuOpen = true;
        int command;
        try
        {
            command = NativeMenu.Show(
                menu.Handle, owner, (int)position.X, (int)position.Y);
        }
        finally
        {
            _menuOpen = false;
            if (!ContentArea.IsMouseOver && !ControlsReveal.IsMouseOver)
                SetDrawerOpen(false);
        }

        switch (command)
        {
            case copy:
                CopyStashItemToClipboard(item);
                break;
            case reveal:
                RevealStashItem(item);
                break;
            case delete:
                _stash.Remove(item);
                break;
        }
    }

    private void RevealStashItem(StashItem item)
    {
        var path = _stash.GetAbsolutePath(item);
        if (path is null || !File.Exists(path))
            return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"reveal failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnShelfMouseWheel(
        object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (ShelfScroll.Visibility != Visibility.Visible)
            return;

        e.Handled = true;
        ShelfScroll.ScrollToHorizontalOffset(
            ShelfScroll.HorizontalOffset - e.Delta);
    }

    private void OnStashDragEnter(object sender, DragEventArgs e)
    {
        if (!_stashMode)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_stashDragOut)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_stashDragActive)
        {
            UpdateStashDropEffect(e);
            return;
        }

        StashDiagnostics.Write(
            $"dragenter formats=[{FormatDragFormats(e.Data)}] " +
            $"fileDrop={HasFileDrop(e.Data)} text={HasText(e.Data)} " +
            $"bitmap={HasBitmap(e.Data)} virtual={HasVirtualFiles(e.Data)}");

        _stashDragActive = true;
        _stashDragButtonSeen = false;
        _stashDragWatchTimer.Start();
        _drawerHideTimer.Stop();
        if (_hoverControlsMode)
        {
            SetDrawerOpen(true);
            ShelfScroll.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
            ClearShelfHover();
        }

        StashDropOverlay.Visibility = Visibility.Visible;
        UpdateStashDropEffect(e);
    }

    private void OnStashDragOver(object sender, DragEventArgs e)
    {
        if (!_stashMode)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_stashDragOut)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        UpdateStashDropEffect(e);
    }

    /// <summary>
    /// WPF raises DragLeave for two very different reasons. The hit element
    /// inside the widget changed - a DragEnter follows right after - or the
    /// drag itself ended: the pointer left the widget, the mouse was
    /// released somewhere else, or the drag was cancelled. The leave that
    /// ends the drag carries the point (0,0): WPF raises it that way in
    /// OleDropTarget.OleDragLeave. The old check read that point as "still
    /// inside the widget" and never hid the drop hint, so a drag that ended
    /// outside the widget left the hint on screen for good.
    /// </summary>
    private void OnStashDragLeave(object sender, DragEventArgs e)
    {
        if (_stashDragOut || !_stashDragActive)
            return;

        // The event carries the position of the drop, not of the pointer, so
        // the pointer decides whether the drag still hovers the widget.
        if (IsPointerOverWidget() && !IsEndOfDragSession(e))
            return;

        StashDiagnostics.Write("drag left the widget");
        FinishStashDrag();
    }

    private void OnStashDrop(object sender, DragEventArgs e)
    {
        if (!_stashMode)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_stashDragOut)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        UpdateStashDropEffect(e);
        var accepted = e.Effects != DragDropEffects.None;
        EndStashDrag();
        if (!accepted)
        {
            e.Handled = true;
            return;
        }

        StashDiagnostics.Write($"drop formats=[{FormatDragFormats(e.Data)}]");
        try
        {
            if (HasFileDrop(e.Data) &&
                e.Data.GetData(DataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                StashDiagnostics.Write($"drop files count={files.Length}");
                var refused = _stash.QueueFiles(files);
                if (refused.Count > 0)
                    ShowStashNotice(refused[0]);
            }
            else if (HasText(e.Data))
            {
                var text =
                    e.Data.GetData(DataFormats.UnicodeText) as string ??
                    e.Data.GetData(DataFormats.Text) as string ??
                    "";
                StashDiagnostics.Write($"drop text length={text.Length}");
                _stash.AddText(text);
            }
            else if (HasBitmap(e.Data))
            {
                var image = e.Data.GetData(DataFormats.Bitmap)
                    as System.Windows.Media.Imaging.BitmapSource;
                if (image is not null)
                {
                    StashDiagnostics.Write(
                        $"drop bitmap {image.PixelWidth}x{image.PixelHeight}");
                    _stash.AddBitmap(image);
                }
            }
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"drop read failed: {ex.GetType().Name}: {ex.Message}");
        }

        UpdateDrawerContent();
        e.Handled = true;
    }

    /// <summary>
    /// Says that a drop did not make it into the stash. Without this the drop
    /// is silent, and a silent drop looks like a widget that is broken.
    /// </summary>
    private void ShowStashNotice(string message)
    {
        StashDiagnostics.Write($"stash refused the drop: {message}");
        StashDropText.Text = message;
        StashDropOverlay.Visibility = Visibility.Visible;
        _stashNoticeTimer.Stop();
        _stashNoticeTimer.Start();
    }

    private void OnStashNoticeTick(object? sender, EventArgs e)
    {
        _stashNoticeTimer.Stop();
        StashDropText.Text = DropHintText;
        StashDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void EndStashDrag()
    {
        _stashDragActive = false;
        _stashDragButtonSeen = false;
        _stashDragWatchTimer.Stop();
        StashDropOverlay.Visibility = Visibility.Collapsed;
        UpdateDrawerContent();
    }

    /// <summary>
    /// Hides the drop hint and lets the drawer close again.
    /// </summary>
    private void FinishStashDrag()
    {
        EndStashDrag();
        if (!ContentArea.IsMouseOver && !ControlsReveal.IsMouseOver &&
            !IsContextMenuOpen)
            _drawerHideTimer.Start();
    }

    /// <summary>
    /// True while the pointer is over the widget window. The window is the
    /// OLE drop target, so the pointer position is what tells whether a drag
    /// still hovers the widget.
    /// </summary>
    private bool IsPointerOverWidget()
    {
        if (_nativeHandle == 0)
            return true;

        if (!NativeMethods.GetCursorPos(out var cursor))
            return true;

        if (!NativeMethods.GetWindowRect(_nativeHandle, out var rect))
            return true;

        const int tolerance = 2;
        return cursor.X >= rect.Left - tolerance &&
               cursor.Y >= rect.Top - tolerance &&
               cursor.X <= rect.Right + tolerance &&
               cursor.Y <= rect.Bottom + tolerance;
    }

    /// <summary>
    /// True when the leave ends the drag session instead of only changing the
    /// hit element inside the widget. WPF raises that leave with the point
    /// (0,0) and without any key state, while the leave of a changed hit
    /// element carries the cursor position and the state of the mouse button.
    /// </summary>
    private static bool IsEndOfDragSession(DragEventArgs e)
    {
        if (e.KeyStates != DragDropKeyStates.None)
            return false;

        if (e.OriginalSource is not UIElement origin)
            return false;

        var point = e.GetPosition(origin);
        return point.X <= 0.01 && point.Y <= 0.01;
    }

    /// <summary>
    /// The drop hint may only stay while the pointer hovers the widget. WPF
    /// raises no DragLeave when the drag ends over an element that is not a
    /// drop target - the artwork, the text, the transport buttons - and the
    /// hint would then survive the drag.
    /// </summary>
    private void OnStashDragWatchTick(object? sender, EventArgs e)
    {
        if (!_stashDragActive || _stashDragOut)
        {
            _stashDragWatchTimer.Stop();
            return;
        }

        // The mouse button is held down for as long as the drag lasts, so it
        // tells a finished drag from a running one. The drag of another
        // application sends no mouse messages here, hence the key state.
        if (IsLeftMouseButtonDown())
        {
            _stashDragButtonSeen = true;
        }
        else if (_stashDragButtonSeen)
        {
            // The mouse was released and no drop arrived: the drag ended over
            // an element that does not accept drops.
            StashDiagnostics.Write("drag released without a drop");
            FinishStashDrag();
            return;
        }

        if (IsPointerOverWidget())
            return;

        StashDiagnostics.Write("drag ended outside the widget");
        FinishStashDrag();
    }

    /// <summary>
    /// True while the left mouse button is held down.
    /// </summary>
    private static bool IsLeftMouseButtonDown() =>
        (NativeMethods.GetAsyncKeyState(NativeMethods.VirtualKeyLeftButton) &
         0x8000) != 0;

    private void UpdateStashDropEffect(DragEventArgs e)
    {
        e.Effects = HasFileDrop(e.Data) || HasText(e.Data) || HasBitmap(e.Data)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private static bool HasFileDrop(System.Windows.IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop);

    private static bool HasText(System.Windows.IDataObject data) =>
        data.GetDataPresent(DataFormats.UnicodeText) ||
        data.GetDataPresent(DataFormats.Text);

    private static bool HasBitmap(System.Windows.IDataObject data) =>
        data.GetDataPresent(DataFormats.Bitmap);

    private static bool HasVirtualFiles(System.Windows.IDataObject data) =>
        data.GetDataPresent("FileGroupDescriptorW") ||
        data.GetDataPresent("FileGroupDescriptor");

    private static string FormatDragFormats(System.Windows.IDataObject data)
    {
        try
        {
            return string.Join(", ", data.GetFormats());
        }
        catch (Exception ex)
        {
            return $"<{ex.GetType().Name}>";
        }
    }

    /// <summary>
    /// How far the width has to move past a threshold before the layout switches.
    /// The shell animates the task list right at those thresholds, and without
    /// the margin the widget flips between layouts several times in a row.
    /// </summary>
    private const double ModeHysteresis = 16;

    private WidgetDisplayMode GetEffectiveMode(double availableWidth, double previousWidth)
    {
        var mode = _displayMode;
        var current = _responsiveLayoutWidth >= 0
            ? ModeAtWidth(_responsiveLayoutWidth, mode)
            : mode;

        // The margin only applies to small steps, which is what the shell's
        // animation produces. A real change - a different block, a window
        // closing - goes past the thresholds immediately instead of needing a
        // second refresh to grow out of the compact layout.
        var damped = Math.Abs(availableWidth - previousWidth) <= ModeHysteresis;

        var coverOnlyCeiling = damped && current == WidgetDisplayMode.CoverOnly
            ? TransportLayoutWidth + ModeHysteresis
            : TransportLayoutWidth;
        var fullCeiling = !damped
            ? DefaultWidth
            : current == WidgetDisplayMode.Full
                ? DefaultWidth - ModeHysteresis
                : DefaultWidth + ModeHysteresis;

        // If the available width cannot fit the full layout at its natural size,
        // drop straight to cover-and-controls instead of squeezing the full layout.
        if (mode == WidgetDisplayMode.Full && availableWidth < fullCeiling)
            mode = WidgetDisplayMode.CoverAndControls;
        if (availableWidth < coverOnlyCeiling)
            mode = WidgetDisplayMode.CoverOnly;
        return mode;
    }

    private static WidgetDisplayMode ModeAtWidth(double width, WidgetDisplayMode mode)
    {
        if (width < TransportLayoutWidth)
            return WidgetDisplayMode.CoverOnly;
        if (mode == WidgetDisplayMode.Full && width < DefaultWidth)
            return WidgetDisplayMode.CoverAndControls;
        return mode;
    }

    private double GetEffectiveWidth(double availableWidth, double previousWidth)
    {
        var preferred = GetEffectiveMode(availableWidth, previousWidth) switch
        {
            WidgetDisplayMode.CoverOnly => MinimumWidth,
            WidgetDisplayMode.CoverAndControls => TransportLayoutWidth,
            _ => DefaultWidth
        };
        return Math.Min(preferred, availableWidth);
    }

    // Command ids for the native context menu.
    private const int CmdDisplayModeBase = 100;
    private const int CmdLyricsLock = 200;
    private const int CmdLyricsRefetch = 201;
    private const int CmdPreferLocal = 202;
    private const int CmdOrderNeteaseFirst = 203;
    private const int CmdOrderLrclibFirst = 204;
    private const int CmdOffsetBase = 300;
    private const int CmdOffsetReset = 310;
    private const int CmdTaskbarBase = 400;
    private const int CmdStartWithWindows = 500;
    private const int CmdHideWhenIdle = 502;
    private const int CmdManualHide = 503;
    private const int CmdPauseHideBase = 520;
    private const int CmdPlayerFollow = 700;
    private const int CmdPlayerBase = 701;
    private const int CmdStashMode = 810;
    private const int CmdStashClear = 811;
    private const int CmdExit = 501;
    private const int CmdAlignLeft = 600;
    private const int CmdAlignRight = 601;
    private const int CmdBlockLeft = 610;
    private const int CmdBlockRight = 611;

    private static readonly int[] OffsetDeltas = [-200, -1000, 200, 1000];

    private bool _menuOpen;

    private bool IsContextMenuOpen => _menuOpen;

    /// <summary>
    /// Opens the widget's own context menu from outside the widget - the tray
    /// icon - using the tray's message window as the menu owner. The owner has to
    /// belong to this thread, which it does.
    /// </summary>
    internal void ShowContextMenuAt(nint owner, int screenX, int screenY)
    {
        var command = ShowContextMenu(screenX, screenY, owner);
        if (command != 0)
            DispatchMenuCommand(command);
    }

    private void OnRootRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Right)
            return;

        e.Handled = true;
        var position = PointToScreen(e.GetPosition(this));
        var command = ShowContextMenu((int)position.X, (int)position.Y);
        if (command != 0)
            DispatchMenuCommand(command);
    }

    /// <summary>
    /// Reopening a native menu after a command makes it flash, so repeated
    /// adjustment uses the wheel instead: Ctrl + wheel moves the lyric offset by
    /// 0.2 s per notch while the pointer is over the widget.
    /// </summary>
    private void OnRootMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0)
            return;

        e.Handled = true;
        var step = Math.Sign(e.Delta) * 200;
        ApplyOffset(_lyricsOffset + TimeSpan.FromMilliseconds(step));
    }

    /// <summary>
    /// Builds the menu from the current state and shows it. The menu is rebuilt
    /// every time instead of being kept in sync, which is what makes the native
    /// menu cheaper than the WPF one.
    /// </summary>
    private int ShowContextMenu(int screenX, int screenY, nint? ownerOverride = null)
    {
        using var menu = new NativeMenu();

        var layout = menu.AddSubmenu("Layout");
        AddDisplayMode(layout, "Full (controls on hover)", WidgetDisplayMode.Full);
        AddDisplayMode(layout, "Cover and controls", WidgetDisplayMode.CoverAndControls);
        AddDisplayMode(layout, "Cover only (hover to play/pause)", WidgetDisplayMode.CoverOnly);

        var stash = menu.AddSubmenu("Stash");
        stash.AddItem("Stash mode", CmdStashMode, _stashMode);
        stash.AddItem($"Clear stash ({_stash.Count})", CmdStashClear,
            isEnabled: _stash.Count > 0);

        var source = menu.AddSubmenu("Lyric source");
        source.AddItem(LockText(), CmdLyricsLock, _lyricsLocked, _lyricsSource is not null);
        source.AddSeparator();
        source.AddItem("Refresh lyrics (this song)", CmdLyricsRefetch);
        source.AddSeparator();
        source.AddItem("Local files first", CmdPreferLocal,
            _lyricsSourceSettings.PreferLocal, !_lyricsLocked);
        source.AddItem("NetEase → LRCLIB", CmdOrderNeteaseFirst,
            _lyricsSourceSettings.Order == LyricsOnlineOrder.NeteaseFirst, !_lyricsLocked);
        source.AddItem("LRCLIB → NetEase", CmdOrderLrclibFirst,
            _lyricsSourceSettings.Order == LyricsOnlineOrder.LrclibFirst, !_lyricsLocked);

        var timing = menu.AddSubmenu("Lyric timing (this song)");
        timing.AddItem(OffsetText(), 0, isEnabled: false);
        timing.AddSeparator();
        for (var i = 0; i < OffsetDeltas.Length; i++)
        {
            var delta = OffsetDeltas[i];
            var label = delta < 0 ? $"Earlier {delta / 1000.0:+0.0;-0.0} s"
                : $"Later {delta / 1000.0:+0.0;-0.0} s";
            timing.AddItem(label, CmdOffsetBase + i);
        }

        timing.AddSeparator();
        timing.AddItem("Reset (0.0 s)", CmdOffsetReset, isEnabled: _lyricsOffset != TimeSpan.Zero);

        if (_taskbarOptions.Count > 0)
        {
            var taskbar = menu.AddSubmenu("Taskbar");
            for (var i = 0; i < _taskbarOptions.Count; i++)
            {
                var option = _taskbarOptions[i];
                var label = option.IsPrimary ? $"{option.DisplayName} (primary)" : option.DisplayName;
                taskbar.AddItem(label, CmdTaskbarBase + i,
                    string.Equals(option.DeviceId, _selectedTaskbarDeviceId, StringComparison.Ordinal));
            }
        }

        // Only centred taskbar icons leave a second block to choose from; with
        // left aligned icons there is a single block and nothing to pick.
        if (_taskbarCentered)
        {
            var block = menu.AddSubmenu("Block");
            block.AddItem("Left of the task buttons", CmdBlockLeft, _block == WidgetBlock.Left);
            block.AddItem("Right of the task buttons", CmdBlockRight, _block == WidgetBlock.Right);
        }

        if (_players.Count > 1)
        {
            var player = menu.AddSubmenu("Player");
            player.AddItem("Follow the current player", CmdPlayerFollow,
                _pinnedPlayerId.Length == 0);
            for (var i = 0; i < _players.Count; i++)
            {
                var option = _players[i];
                player.AddItem(
                    option.DisplayName,
                    CmdPlayerBase + i,
                    string.Equals(option.Id, _pinnedPlayerId, StringComparison.Ordinal));
            }
        }

        var alignment = menu.AddSubmenu("Alignment");
        alignment.AddItem("Left", CmdAlignLeft, _alignment == WidgetAlignment.Left);
        alignment.AddItem("Right", CmdAlignRight, _alignment == WidgetAlignment.Right);

        var visibility = menu.AddSubmenu("Visibility");
        if (_hidden)
            visibility.AddItem($"Hidden: {_hiddenReason}", 0, isEnabled: false);
        visibility.AddItem("Hide the widget", CmdManualHide, _manualHidden);
        visibility.AddItem("Hide when nothing is playing", CmdHideWhenIdle, _hideWhenIdle);
        var paused = visibility.AddSubmenu("Hide when paused");
        for (var i = 0; i < PauseHideSeconds.Length; i++)
            AddPauseHideOption(paused, PauseHideTexts[i], i);

        menu.AddSeparator();
        menu.AddItem("Start with Windows", CmdStartWithWindows, _startWithWindows);
        menu.AddItem("Exit Taskbar Music Widget", CmdExit);

        // The menu must be owned by a window of this thread: TrackPopupMenuEx
        // posts its messages to the owner, and an owner in another process never
        // receives them, which cancels the menu immediately.
        var owner = ownerOverride
            ?? (_menuOwner != 0
                ? _menuOwner
                : _nativeHandle != 0 ? _nativeHandle : _taskbarHandle);
        _menuOpen = true;
        try
        {
            return NativeMenu.Show(menu.Handle, owner, screenX, screenY);
        }
        finally
        {
            _menuOpen = false;

            // The pointer may have left while the menu held the mouse, so the
            // hover states are restored from where it is now - the same thing the
            // WPF menu's Closed handler used to do.
            if (_hoverPlaybackOnlyMode)
            {
                HoverPlaybackButton.Visibility = Artwork.IsMouseOver
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (!ContentArea.IsMouseOver && !ControlsReveal.IsMouseOver)
                SetDrawerOpen(false);
        }
    }

    /// <summary>The pause timeouts the menu offers; index 0 is off.</summary>
    private static readonly int[] PauseHideSeconds = [0, 15, 30, 60, 300];
    private static readonly string[] PauseHideTexts =
        ["Off", "15 seconds", "30 seconds", "1 minute", "5 minutes"];

    private void AddPauseHideOption(NativeMenu menu, string text, int index) =>
        menu.AddItem(text, CmdPauseHideBase + index, _pauseHideSeconds == PauseHideSeconds[index]);

    private void AddDisplayMode(NativeMenu menu, string text, WidgetDisplayMode mode) =>
        menu.AddItem(text, CmdDisplayModeBase + (int)mode, _displayMode == mode);

    private void DispatchMenuCommand(int command)
    {
        if (command >= CmdDisplayModeBase && command < CmdDisplayModeBase + 16)
        {
            var mode = (WidgetDisplayMode)(command - CmdDisplayModeBase);
            SetDisplayMode(mode);
            DisplayModeChanged?.Invoke(this, mode);
            return;
        }

        if (command >= CmdOffsetBase && command < CmdOffsetBase + OffsetDeltas.Length)
        {
            ApplyOffset(_lyricsOffset + TimeSpan.FromMilliseconds(OffsetDeltas[command - CmdOffsetBase]));
            return;
        }

        if (command >= CmdTaskbarBase && command < CmdTaskbarBase + _taskbarOptions.Count)
        {
            var deviceId = _taskbarOptions[command - CmdTaskbarBase].DeviceId;
            if (!string.Equals(deviceId, _selectedTaskbarDeviceId, StringComparison.Ordinal))
            {
                _selectedTaskbarDeviceId = deviceId;
                TaskbarSelectionChanged?.Invoke(this, deviceId);
            }

            return;
        }

        switch (command)
        {
            case CmdLyricsLock:
                LyricsLockChanged?.Invoke(this, !_lyricsLocked);
                break;
            case CmdLyricsRefetch:
                LyricsRefetchRequested?.Invoke(this, EventArgs.Empty);
                break;
            case CmdPreferLocal:
                ChangeSourceSettings(_lyricsSourceSettings with
                {
                    PreferLocal = !_lyricsSourceSettings.PreferLocal
                });
                break;
            case CmdOrderNeteaseFirst:
                ChangeSourceSettings(_lyricsSourceSettings with
                {
                    Order = LyricsOnlineOrder.NeteaseFirst
                });
                break;
            case CmdOrderLrclibFirst:
                ChangeSourceSettings(_lyricsSourceSettings with
                {
                    Order = LyricsOnlineOrder.LrclibFirst
                });
                break;
            case CmdOffsetReset:
                ApplyOffset(TimeSpan.Zero);
                break;
            case CmdBlockLeft:
                ChangeBlock(WidgetBlock.Left);
                break;
            case CmdBlockRight:
                ChangeBlock(WidgetBlock.Right);
                break;
            case CmdAlignLeft:
                ChangeAlignment(WidgetAlignment.Left);
                break;
            case CmdAlignRight:
                ChangeAlignment(WidgetAlignment.Right);
                break;
            case CmdStartWithWindows:
                _startWithWindows = !_startWithWindows;
                StartupChanged?.Invoke(this, _startWithWindows);
                break;
            case CmdPlayerFollow:
                PlayerSelectedChanged?.Invoke(this, null);
                break;
            case >= CmdPlayerBase and < CmdPlayerBase + 100:
                var index = command - CmdPlayerBase;
                if (index < _players.Count)
                    PlayerSelectedChanged?.Invoke(this, _players[index].Id);
                break;
            case CmdStashMode:
                ToggleStashMode();
                break;
            case CmdStashClear:
                _stash.Clear();
                break;
            case CmdHideWhenIdle:
                _hideWhenIdle = !_hideWhenIdle;
                HideWhenIdleChanged?.Invoke(this, _hideWhenIdle);
                break;
            case CmdManualHide:
                _manualHidden = !_manualHidden;
                ManualHiddenChanged?.Invoke(this, _manualHidden);
                break;
            case >= CmdPauseHideBase and < CmdPauseHideBase + 10:
                _pauseHideSeconds = PauseHideSeconds[command - CmdPauseHideBase];
                PauseHideChanged?.Invoke(this, _pauseHideSeconds);
                break;
            case CmdExit:
                ExitWidget();
                break;
        }
    }

    private void ChangeSourceSettings(LyricsSourceSettings settings)
    {
        if (_lyricsSourceSettings == settings)
            return;

        _lyricsSourceSettings = settings;
        LyricsSourceSettingsChanged?.Invoke(this, settings);
    }

    private void ApplyOffset(TimeSpan offset)
    {
        SetLyricsOffset(offset);
        LyricsOffsetChanged?.Invoke(this, _lyricsOffset);
    }

    private string LockText() => _lyricsSource switch
    {
        null => "Lock source",
        var source => _lyricsLocked
            ? $"Locked to {SourceName(source)}"
            : $"Lock to {SourceName(source)}"
    };

    private static string SourceName(LyricsSource? source) => source switch
    {
        LyricsSource.Netease => "NetEase Music",
        LyricsSource.Lrclib => "LRCLIB",
        LyricsSource.Local => "Local file",
        _ => "-"
    };

    private string OffsetText()
    {
        var seconds = _lyricsOffset.TotalSeconds;
        var text = seconds == 0
            ? "0.0 s"
            : seconds.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " s";
        return $"Current: {text}";
    }

    /// <summary>How far the lyric offset can be pushed in either direction.</summary>
    private const int MaxOffsetMs = 15000;

    internal void SetLyricsSourceSettings(LyricsSourceSettings settings) => _lyricsSourceSettings = settings;

    internal void SetLyricsStatus(LyricsSource? source) => _lyricsSource = source;

    internal void SetLyricsLock(bool locked, LyricsSource? source)
    {
        _lyricsLocked = locked;
        if (source is not null)
            _lyricsSource = source;
    }

    internal void SetBlock(WidgetBlock block) => _block = block;

    internal void SetAlignment(WidgetAlignment alignment) => _alignment = alignment;

    private void ChangeBlock(WidgetBlock block)
    {
        if (_block == block)
            return;

        _block = block;
        Reposition();
        BlockChanged?.Invoke(this, block);
    }

    private void ChangeAlignment(WidgetAlignment alignment)
    {
        if (_alignment == alignment)
            return;

        _alignment = alignment;
        Reposition();
        AlignmentChanged?.Invoke(this, alignment);
    }

    private void Reposition() => PositionInAvailableArea(
        _taskbarHandle, _taskbarBounds, _availableBounds, _leftBlockBounds,
        _taskbarCentered);

    internal void SetLyricsOffset(TimeSpan offset)
    {
        _lyricsOffset = TimeSpan.FromMilliseconds(
            Math.Clamp((int)offset.TotalMilliseconds, -MaxOffsetMs, MaxOffsetMs));
        if (_lyrics is not null)
            UpdateLyrics(_lyrics, _lastLyricsPosition);
    }

    internal void SetTaskbarOptions(IReadOnlyList<TaskbarOption> options, string selectedDeviceId)
    {
        _taskbarOptions = options;
        _selectedTaskbarDeviceId = selectedDeviceId;
    }

    internal void SetTaskbarSelection(string selectedDeviceId) => _selectedTaskbarDeviceId = selectedDeviceId;

    private void SetHoverPlaybackOnlyMode(bool enabled)
    {
        _hoverPlaybackOnlyMode = enabled;
        Artwork.Background = enabled
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromRgb(38, 53, 61));
        HoverPlaybackButton.Visibility = enabled && Artwork.IsMouseOver
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnArtworkMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_hoverPlaybackOnlyMode && !IsContextMenuOpen)
            HoverPlaybackButton.Visibility = Visibility.Visible;
    }

    /// <summary>Left click on the cover brings the player's window forward.</summary>
    private void OnArtworkMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left)
            return;

        PlayerActivateRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Middle click copies "title - artist".</summary>
    private void OnArtworkMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Middle)
            return;
        if (_currentTitle is "No media playing" || _currentTitle is "Start playback in a media app")
            return;

        var text = string.IsNullOrWhiteSpace(_currentArtist)
            ? _currentTitle
            : $"{_currentTitle} - {_currentArtist}";
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            return;
        }

        // A short dip in opacity is the only feedback that fits in 48 px.
        Artwork.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(1, 0.5, TimeSpan.FromMilliseconds(90))
            {
                AutoReverse = true,
                FillBehavior = FillBehavior.Stop
            });
        e.Handled = true;
    }

    private void OnArtworkMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // Opening the context menu steals mouse capture and raises MouseLeave even
        // though the cursor is still over the artwork. Keep the hover button stable
        // while the menu is open instead of toggling it for one frame.
        if (!IsContextMenuOpen)
            HoverPlaybackButton.Visibility = Visibility.Collapsed;
    }

    private void OnHoverPlaybackClick(object sender, RoutedEventArgs e) =>
        ToggleRequested?.Invoke(this, EventArgs.Empty);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _nativeHandle = handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(
            handle,
            GwlExStyle,
            new nint(style | WsExToolWindow | WsExNoActivate));
        AttachToTaskbar(handle, _taskbarHandle);
    }

    private bool AttachToTaskbar(nint handle, nint taskbarHandle)
    {
        if (handle == 0 || taskbarHandle == 0)
            return false;
        if (_parentTaskbarHandle == taskbarHandle && GetParent(handle) == taskbarHandle)
            return true;

        var style = GetWindowLongPtr(handle, GwlStyle).ToInt64();
        style = (style & ~WsPopup) | WsChild | WsClipSiblings;
        SetWindowLongPtr(handle, GwlStyle, new nint(style));
        SetParent(handle, taskbarHandle);
        if (GetParent(handle) != taskbarHandle)
            return false;

        _parentTaskbarHandle = taskbarHandle;
        return true;
    }

    internal void RaiseToTop()
    {
        var handle = _nativeHandle != 0 ? _nativeHandle : new WindowInteropHelper(this).Handle;
        if (handle != 0 && IsWindow(handle))
            SetWindowPos(
                handle,
                HwndTop,
                0,
                0,
                0,
                0,
                SwpNoActivate | SwpNoMove | SwpNoSize);
    }

    private void OnMetadataSizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleMarqueeRefresh();

    private void ScheduleMarqueeRefresh() => Dispatcher.BeginInvoke(
        System.Windows.Threading.DispatcherPriority.Loaded,
        new Action(RefreshMarquees));

    private void RefreshMarquees()
    {
        if (!IsLoaded || MetadataPanel.Visibility != Visibility.Visible ||
            MetadataPanel.ActualWidth <= 0)
            return;

        UpdateMarquee(TitleCanvas, TitlePanel, TitlePrimary, TitleSpacer, TitleSecondary,
            TitleTranslation, _currentTitle);
        UpdateMarquee(ArtistCanvas, ArtistPanel, ArtistPrimary, ArtistSpacer, ArtistSecondary,
            ArtistTranslation, _currentArtist);
        RefreshLyricsMarquees();
    }

    private void ScheduleLyricsMarqueeRefresh(bool refreshOriginal, bool refreshTranslation) => Dispatcher.BeginInvoke(
        System.Windows.Threading.DispatcherPriority.Loaded,
        new Action(() => RefreshLyricsMarquees(refreshOriginal, refreshTranslation)));

    private void RefreshLyricsMarquees(bool refreshOriginal = true, bool refreshTranslation = true)
    {
        if (!IsLoaded || LyricsPanel.Visibility != Visibility.Visible) return;
        if (refreshOriginal)
            UpdateLyricsMarquee(LyricsOriginalCanvas, LyricsOriginalText, _renderedOriginal,
                true, _originalTimeRemaining);
        if (refreshTranslation && _renderedTranslation is not null)
            UpdateLyricsMarquee(LyricsTranslationCanvas, LyricsTranslationText,
                _renderedTranslation, true, _translationTimeRemaining);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            ScheduleMarqueeRefresh();
        }
        else
        {
            StopMarqueeAnimations();
            _progressTimer.Stop();
        }
    }

    private void StopMarqueeAnimations()
    {
        StopTextMarquee(TitleTranslation);
        StopTextMarquee(ArtistTranslation);
        StopTextMarquee(LyricsOriginalText.RenderTransform as TranslateTransform);
        StopTextMarquee(LyricsTranslationText.RenderTransform as TranslateTransform);
    }

    /// <summary>
    /// Slides a new lyric line up into place instead of swapping it in. The
    /// X axis of the same transform belongs to the marquee, so only Y is used.
    /// </summary>
    private static void AnimateLineEnter(TextBlock textBlock)
    {
        if (textBlock.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            textBlock.RenderTransform = transform;
        }

        transform.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        textBlock.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    private static void StopTextMarquee(TranslateTransform? transform)
    {
        if (transform is null)
            return;

        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = 0;
    }

    private static void UpdateLyricsMarquee(
        Canvas canvas,
        TextBlock textBlock,
        string text,
        bool center,
        TimeSpan? timeUntilNext)
    {
        var transform = textBlock.RenderTransform as TranslateTransform;
        if (transform is null)
        {
            transform = new TranslateTransform();
            textBlock.RenderTransform = transform;
        }
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = 0;
        textBlock.ClearValue(WidthProperty);
        var textWidth = MeasureTextWidth(textBlock, text);
        var viewportWidth = canvas.ActualWidth;
        if (viewportWidth <= 0) return;
        Canvas.SetLeft(textBlock, center && textWidth < viewportWidth
            ? Math.Max(0, (viewportWidth - textWidth) / 2)
            : 0);
        if (textWidth <= viewportWidth + 1) return;
        textBlock.Width = textWidth;
        var naturalDuration = textWidth / 70.0;
        var delay = timeUntilNext is { } remainingTime
            ? Math.Min(0.12, Math.Max(0, remainingTime.TotalSeconds * 0.1))
            : 0.8;
        var duration = timeUntilNext is { } remaining
            ? Math.Min(naturalDuration, Math.Max(0.12, remaining.TotalSeconds - delay - 0.03))
            : naturalDuration;
        var animation = new DoubleAnimation
        {
            From = 0,
            To = -(textWidth - viewportWidth + 24),
            Duration = TimeSpan.FromSeconds(Math.Max(0.2, duration)),
            BeginTime = TimeSpan.FromSeconds(delay),
            RepeatBehavior = timeUntilNext.HasValue
                ? new RepeatBehavior(1)
                : RepeatBehavior.Forever
        };
        transform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private static void UpdateMarquee(
        Canvas viewport,
        StackPanel panel,
        TextBlock first,
        Border spacer,
        TextBlock second,
        TranslateTransform translation,
        string text)
    {
        translation.BeginAnimation(TranslateTransform.XProperty, null);
        translation.X = 0;
        first.Text = second.Text = text;
        spacer.Visibility = Visibility.Collapsed;
        second.Visibility = Visibility.Collapsed;
        first.ClearValue(WidthProperty);
        second.ClearValue(WidthProperty);

        var textWidth = MeasureTextWidth(first, text);
        var viewportWidth = viewport.ActualWidth;
        if (viewportWidth <= 0)
            return;

        // Centre the text while it fits; a line that has to scroll starts from
        // the left edge instead, or its beginning would never be visible.
        Canvas.SetLeft(panel, textWidth <= viewportWidth + 1
            ? Math.Max(0, (viewportWidth - textWidth) / 2)
            : 0);
        if (textWidth <= viewportWidth + 1)
            return;

        const double gap = 32;
        spacer.Visibility = Visibility.Visible;
        second.Visibility = Visibility.Visible;
        first.UpdateLayout();
        var distance = first.ActualWidth + gap;
        var animation = new DoubleAnimation
        {
            From = 0,
            To = -distance,
            Duration = TimeSpan.FromSeconds(Math.Max(4, distance / 30)),
            BeginTime = TimeSpan.FromSeconds(1.5),
            RepeatBehavior = RepeatBehavior.Forever
        };

        translation.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private static double MeasureTextWidth(TextBlock textBlock, string text)
    {
        var typeface = new Typeface(
            textBlock.FontFamily,
            textBlock.FontStyle,
            textBlock.FontWeight,
            textBlock.FontStretch);
        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            textBlock.FlowDirection,
            typeface,
            textBlock.FontSize,
            textBlock.Foreground,
            VisualTreeHelper.GetDpi(textBlock).PixelsPerDip);
        return formattedText.WidthIncludingTrailingWhitespace;
    }

    private static DpiScale GetDpiScale(nint hwnd)
    {
        var dpi = hwnd == 0 ? 0 : GetDpiForWindow(hwnd);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        return new DpiScale(scale, scale);
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e) =>
        PreviousRequested?.Invoke(this, EventArgs.Empty);

    private void OnToggleClick(object sender, RoutedEventArgs e) =>
        ToggleRequested?.Invoke(this, EventArgs.Empty);

    private void OnNextClick(object sender, RoutedEventArgs e) =>
        NextRequested?.Invoke(this, EventArgs.Empty);

    private void OnLyricsClick(object sender, RoutedEventArgs e)
    {
        SetLyricsMode(!_lyricsMode);
        LyricsModeChanged?.Invoke(this, _lyricsMode);
    }

    /// <summary>True when the window is closing because the user chose Exit.</summary>
    internal bool ExitRequested { get; private set; }

    internal void ExitWidget()
    {
        ExitRequested = true;
        Close();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect(int left, int top, int right, int bottom)
    {
        public int Left = left;
        public int Top = top;
        public int Right = right;
        public int Bottom = bottom;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetParent(nint child, nint newParent);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int MapWindowPoints(
        nint from,
        nint to,
        ref NativeRect points,
        uint pointCount);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        nint hwnd,
        nint insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);
}
