namespace TaskbarMusicControls.Services;

/// <summary>The shortcuts the lookup can be bound to. Stored in settings.json.</summary>
internal enum LookupHotkey
{
    CtrlAltD,
    CtrlShiftD,
    CtrlAltQ,
    AltQ,
    Off
}

internal static class LookupHotkeyInfo
{
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;

    public static IReadOnlyList<LookupHotkey> Options { get; } =
    [
        LookupHotkey.CtrlAltD,
        LookupHotkey.CtrlShiftD,
        LookupHotkey.CtrlAltQ,
        LookupHotkey.AltQ
    ];

    public static string Label(LookupHotkey hotkey) => hotkey switch
    {
        LookupHotkey.CtrlAltD => "Ctrl+Alt+D",
        LookupHotkey.CtrlShiftD => "Ctrl+Shift+D",
        LookupHotkey.CtrlAltQ => "Ctrl+Alt+Q",
        LookupHotkey.AltQ => "Alt+Q",
        _ => "Off"
    };

    public static (uint Modifiers, uint Key) ToNative(LookupHotkey hotkey) => hotkey switch
    {
        LookupHotkey.CtrlAltD => (ModControl | ModAlt, 0x44),
        LookupHotkey.CtrlShiftD => (ModControl | ModShift, 0x44),
        LookupHotkey.CtrlAltQ => (ModControl | ModAlt, 0x51),
        LookupHotkey.AltQ => (ModAlt, 0x51),
        _ => (0, 0)
    };
}
