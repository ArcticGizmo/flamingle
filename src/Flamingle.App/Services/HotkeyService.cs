using Flamingle.App.Native;
using Flamingle.Core.Hotkeys;
using Flamingle.Core.Settings;

namespace Flamingle.App.Services;

/// <summary>
/// Registers Flamingle's global hotkeys from settings: "edit layout".
/// Construct and drive on the UI thread (see <see cref="MessageWindow"/>).
/// </summary>
internal sealed class HotkeyService : IDisposable
{
    private const int LayoutMenuId = 3;

    private readonly MessageWindow _window;
    private readonly List<int> _registered = [];

    public HotkeyService()
    {
        _window = new MessageWindow("FlamingleHotkeyWindow");
        _window.HotkeyPressed += OnHotkeyPressed;
    }

    public event Action? LayoutMenuRequested;

    /// <summary>Let go of every hotkey for now (while the settings window records a new combo); <see cref="Apply"/>
    /// takes them back.</summary>
    public void Suspend()
    {
        foreach (var id in _registered) _window.UnregisterHotkey(id);
        _registered.Clear();
    }

    /// <summary>(Re-)register every hotkey. Returns the combos the OS refused (usually: another app owns them).</summary>
    public IReadOnlyList<string> Apply(AppSettings settings)
    {
        Suspend();

        var failed = new List<string>();
        Register(LayoutMenuId, settings.LayoutMenuHotkey, failed);
        return failed;
    }

    private void Register(int id, string? text, List<string> failed)
    {
        if (Hotkey.TryParse(text) is not { } hk) return;
        if (_window.RegisterHotkey(id, hk.ToWin32Modifiers(), hk.ToVirtualKey()))
            _registered.Add(id);
        else
            failed.Add(hk.ToString());
    }

    private void OnHotkeyPressed(int id)
    {
        if (id == LayoutMenuId) LayoutMenuRequested?.Invoke();
    }

    public void Dispose() => _window.Dispose();
}
