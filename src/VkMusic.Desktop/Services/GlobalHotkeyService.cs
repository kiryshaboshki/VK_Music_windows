using System.Runtime.InteropServices;
using System.Windows.Interop;
using VkMusic.Core.Models;

namespace VkMusic.Desktop.Services;

public sealed partial class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly Dictionary<int, string> _idToAction = new();
    private HwndSource? _source;
    private IntPtr _hwnd;
    private int _nextId = 9000;

    public event Action<string>? HotkeyPressed;

    public void Attach(IntPtr windowHandle, Dictionary<string, HotkeyBinding> bindings)
    {
        Detach();
        _hwnd = windowHandle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        RegisterAll(bindings);
    }

    public void RegisterAll(Dictionary<string, HotkeyBinding> bindings)
    {
        UnregisterAll();
        if (_hwnd == IntPtr.Zero) return;

        foreach (var (action, binding) in bindings)
        {
            if (binding.VirtualKey == 0) continue;
            int id = _nextId++;
            if (RegisterHotKey(_hwnd, id, binding.Modifiers, binding.VirtualKey))
                _idToAction[id] = action;
        }
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (var id in _idToAction.Keys)
            UnregisterHotKey(_hwnd, id);
        _idToAction.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _idToAction.TryGetValue(wParam.ToInt32(), out var action))
        {
            HotkeyPressed?.Invoke(action);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Detach()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source = null;
        _hwnd = IntPtr.Zero;
    }

    public void Dispose() => Detach();
}
