using System.Windows.Automation;

namespace TaskbarMusicControls.Services;

/// <summary>
/// Reads the selection of the focused element through UI Automation. The widget
/// is a WS_EX_NOACTIVATE child of the taskbar, so the app the user selected in
/// keeps the focus while the lookup runs; the selection is still there.
/// </summary>
internal static class SelectionReader
{
    public static string? ReadSelectedText()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
                return null;

            if (!focused.TryGetCurrentPattern(
                    TextPattern.Pattern, out var patternObject))
            {
                LookupDiagnostics.Write(
                    "selection: focused element has no TextPattern");
                return null;
            }

            var ranges = ((TextPattern)patternObject).GetSelection();
            var parts = new List<string>();
            foreach (var range in ranges)
            {
                var text = range.GetText(-1);
                if (!string.IsNullOrWhiteSpace(text))
                    parts.Add(text);
            }

            var selection = string.Join(" ", parts).Trim();
            if (selection.Length == 0)
            {
                LookupDiagnostics.Write("selection: empty");
                return null;
            }

            LookupDiagnostics.Write($"selection: {selection.Length} chars");
            return selection;
        }
        catch (Exception ex)
        {
            LookupDiagnostics.WriteError(
                $"selection failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
