using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;

namespace DPS.Services;

public sealed record SavedPluginWindowPosition(int X, int Y, uint ViewportId, string? MonitorDevicePath);

internal sealed unsafe class PluginWindowLayout : IDisposable
{
    private const ImGuiWindowFlags TransientWindows =
        ImGuiWindowFlags.ChildWindow | ImGuiWindowFlags.Popup | ImGuiWindowFlags.Tooltip;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte BeginWindow(nint name, nint open, ImGuiWindowFlags flags);

    private readonly Dictionary<uint, (Vector2 Position, uint Viewport)> pending = [];
    private Hook<BeginWindow>? beginHook;
    private delegate* unmanaged[Cdecl]<nint, nuint, uint, uint> hashName;
    private nint context;
    private bool hookUnavailable;

    internal static Dictionary<uint, SavedPluginWindowPosition> Capture()
    {
        var saved = new Dictionary<uint, SavedPluginWindowPosition>();
        var monitors = WindowPlacementService.EnumerateAvailableMonitors();
        var main = ImGui.GetMainViewport();

        foreach (var id in IniWindowIds())
        {
            var settings = ImGuiP.FindWindowSettings(id);
            if (settings.IsNull || settings.DockId != 0 || !CanMove(ImGuiP.FindWindowByID(id)))
                continue;

            var offset = new Vector2(settings.Pos.X, settings.Pos.Y);
            saved[id] = settings.ViewportId == 0 || settings.ViewportId == main.ID
                ? SavePosition(offset, 0, null)
                : SaveDetached(offset + new Vector2(settings.ViewportPos.X, settings.ViewportPos.Y), settings.ViewportId, monitors);
        }

        // A plugin can opt out of ImGui's ini file and still own a real window.
        var windows = ImGui.GetCurrentContext().Windows;
        for (var i = 0; i < windows.Size; i++)
        {
            var window = windows[i];
            if (window.IsNull || !CanMove(window) || (!window.Active && !window.WasActive))
                continue;

            var viewportId = window.Viewport.IsNull ? main.ID : window.Viewport.ImGuiViewport.ID;
            saved[window.ID] = viewportId == main.ID || viewportId == 0
                ? SavePosition(window.Pos - main.Pos, 0, null)
                : SaveDetached(window.Pos, viewportId, monitors);
        }

        return saved;
    }

    internal int Restore(IReadOnlyDictionary<uint, SavedPluginWindowPosition> saved, IReadOnlySet<uint> handledByOwner)
    {
        pending.Clear();
        if (saved.Count == 0 || !EnsureHook())
            return 0;

        var monitors = WindowPlacementService.EnumerateAvailableMonitors();
        var main = ImGui.GetMainViewport();
        var viewports = (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0;

        foreach (var (id, savedPosition) in saved)
        {
            if (handledByOwner.Contains(id))
                continue;
            pending[id] = ResolvePosition(savedPosition, monitors, main, viewports);
        }

        return pending.Count;
    }

    internal int Recover()
    {
        pending.Clear();
        if (!EnsureHook())
            return 0;

        var main = ImGui.GetMainViewport();
        foreach (var id in Capture().Keys)
            pending[id] = (main.Pos + Vector2.One, main.ID);
        return pending.Count;
    }

    private bool EnsureHook()
    {
        var current = ImGui.GetCurrentContext();
        if (current.IsNull || hookUnavailable)
            return false;

        context = (nint)current.Handle;
        if (beginHook != null)
            return true;

        var library = GetModuleHandleW("cimgui.dll");
        if (library == 0 || !NativeLibrary.TryGetExport(library, "igBegin", out var begin)
            || !NativeLibrary.TryGetExport(library, "igImHashStr", out var hash))
        {
            hookUnavailable = true;
            Plugin.Log.Warning("[DPS] Plugin window positioning is unavailable in this ImGui build.");
            return false;
        }

        try
        {
            hashName = (delegate* unmanaged[Cdecl]<nint, nuint, uint, uint>)hash;
            beginHook = Plugin.GameInteropProvider.HookFromAddress<BeginWindow>(begin, OnBeginWindow);
            beginHook.Enable();
            return true;
        }
        catch (Exception error)
        {
            beginHook?.Dispose();
            beginHook = null;
            hookUnavailable = true;
            Plugin.Log.Warning(error, "[DPS] Could not attach plugin window positioning to ImGui.");
            return false;
        }
    }

    private byte OnBeginWindow(nint name, nint open, ImGuiWindowFlags flags)
    {
        if (pending.Count != 0 && name != 0 && (flags & TransientWindows) == 0
            && (nint)ImGui.GetCurrentContext().Handle == context)
        {
            var id = hashName(name, 0, 0);
            if (pending.TryGetValue(id, out var move))
            {
                var window = ImGuiP.FindWindowByID(id);
                if (CanMove(window) && (window.IsNull || window.LastFrameActive != ImGui.GetFrameCount()))
                {
                    pending.Remove(id);
                    if (move.Viewport != 0 && (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0)
                        ImGui.SetNextWindowViewport(move.Viewport);
                    // ImGui chooses and updates its own viewport before emitting draw lists.
                    ImGui.SetNextWindowPos(move.Position, ImGuiCond.Always);
                }
            }
        }

        return beginHook!.Original(name, open, flags);
    }

    public void Dispose()
    {
        beginHook?.Dispose();
        pending.Clear();
    }

    private static IEnumerable<uint> IniWindowIds()
    {
        using var reader = new StringReader(ImGui.SaveIniSettingsToMemory());
        const string header = "[Window][";
        while (reader.ReadLine() is { } line)
            if (line.StartsWith(header, StringComparison.Ordinal) && line.EndsWith(']'))
                yield return ImGuiP.ImHashStr(line[header.Length..^1]);
    }

    private static bool CanMove(ImGuiWindowPtr window)
        => window.IsNull || (!window.IsFallbackWindow && !window.DockIsActive && window.DockId == 0
            && (window.Flags & TransientWindows) == 0
            && !FreeNativeWindowService.OwnsViewport(Marshal.PtrToStringUTF8((nint)window.Name)));

    internal static SavedPluginWindowPosition SaveDetached(Vector2 position, uint viewportId, IReadOnlyList<WindowPlacementMonitor> monitors)
    {
        var monitor = monitors.FirstOrDefault(m => position.X >= m.Left && position.X < m.Right
            && position.Y >= m.Top && position.Y < m.Bottom);
        return monitor == null
            ? SavePosition(position, viewportId, null)
            : SavePosition(position - new Vector2(monitor.Left, monitor.Top), viewportId, monitor.MonitorDevicePath);
    }

    private static SavedPluginWindowPosition SavePosition(Vector2 position, uint viewportId, string? monitor)
        => new((int)position.X, (int)position.Y, viewportId, monitor);

    internal static (Vector2 Position, uint Viewport) ResolvePosition(SavedPluginWindowPosition saved,
        IReadOnlyList<WindowPlacementMonitor> monitors, ImGuiViewportPtr main, bool viewports)
    {
        var offset = new Vector2(saved.X, saved.Y);
        if (viewports && saved.ViewportId != 0)
        {
            var monitor = saved.MonitorDevicePath is { Length: > 0 } device
                ? monitors.FirstOrDefault(m => string.Equals(m.MonitorDevicePath, device, StringComparison.OrdinalIgnoreCase))
                : null;
            if (monitor != null)
            {
                var origin = new Vector2(monitor.Left, monitor.Top);
                var size = new Vector2(monitor.Right - monitor.Left, monitor.Bottom - monitor.Top);
                return (origin + ClampOffset(offset, size), 0);
            }

            if (saved.MonitorDevicePath is null && IsOnDesktop(offset))
                return (offset, 0);
        }

        return (main.Pos + ClampOffset(offset, main.Size), main.ID);
    }

    private static Vector2 ClampOffset(Vector2 offset, Vector2 size)
        => Vector2.Clamp(offset, Vector2.Zero, Vector2.Max(Vector2.Zero, size - new Vector2(32)));

    private static bool IsOnDesktop(Vector2 position)
    {
        var monitors = ImGui.GetPlatformIO().Monitors;
        for (var i = 0; i < monitors.Size; ++i)
        {
            var monitor = monitors[i];
            var max = monitor.MainPos + monitor.MainSize;
            if (position.X >= monitor.MainPos.X && position.X < max.X && position.Y >= monitor.MainPos.Y && position.Y < max.Y)
                return true;
        }
        return false;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string moduleName);
}
