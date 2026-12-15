using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace DPS.Services;

public sealed record SavedPluginWindowPosition(int X, int Y, uint ViewportId, string? MonitorDevicePath);

internal static unsafe class PluginWindowLayout
{
    internal static Dictionary<uint, SavedPluginWindowPosition> Capture()
    {
        var saved = new Dictionary<uint, SavedPluginWindowPosition>();
        var monitors = WindowPlacementService.EnumerateAvailableMonitors();
        var main = ImGui.GetMainViewport();
        foreach (var id in SavedWindowIds())
        {
            var settings = ImGuiP.FindWindowSettings(id);
            if (settings.IsNull || settings.DockId != 0 || !CanMove(ImGuiP.FindWindowByID(id)))
                continue;

            var position = new Vector2(settings.Pos.X, settings.Pos.Y);
            if (settings.ViewportId == 0 || settings.ViewportId == main.ID)
            {
                saved[id] = new((int)position.X, (int)position.Y, 0, null);
                continue;
            }

            position += new Vector2(settings.ViewportPos.X, settings.ViewportPos.Y);
            var monitor = monitors.FirstOrDefault(m => position.X >= m.Left && position.X < m.Right
                && position.Y >= m.Top && position.Y < m.Bottom);
            if (monitor != null)
                position -= new Vector2(monitor.Left, monitor.Top);
            saved[id] = new((int)position.X, (int)position.Y, settings.ViewportId, monitor?.MonitorDevicePath);
        }
        return saved;
    }

    internal static void Restore(IReadOnlyDictionary<uint, SavedPluginWindowPosition> saved)
    {
        var monitors = WindowPlacementService.EnumerateAvailableMonitors();
        var main = ImGui.GetMainViewport();
        var viewports = (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0;
        foreach (var (id, savedPosition) in saved)
        {
            var position = new Vector2(savedPosition.X, savedPosition.Y);
            if (savedPosition.ViewportId == 0)
            {
                position = Vector2.Clamp(position, Vector2.Zero, Vector2.Max(Vector2.Zero, main.Size - new Vector2(32)));
                Move(id, main.Pos + position, 0);
                continue;
            }

            if (viewports && savedPosition.MonitorDevicePath is { Length: > 0 } device)
            {
                var monitor = monitors.FirstOrDefault(m => string.Equals(m.MonitorDevicePath, device, StringComparison.OrdinalIgnoreCase));
                if (monitor != null)
                {
                    position.X = monitor.Left + Math.Clamp(position.X, 0, Math.Max(0, monitor.Right - monitor.Left - 32));
                    position.Y = monitor.Top + Math.Clamp(position.Y, 0, Math.Max(0, monitor.Bottom - monitor.Top - 32));
                    Move(id, position, savedPosition.ViewportId);
                    continue;
                }
            }
            else if (viewports && IsOnDesktop(position))
            {
                Move(id, position, savedPosition.ViewportId);
                continue;
            }

            Move(id, main.Pos + Vector2.One, 0);
        }
        ImGuiP.MarkIniSettingsDirty();
    }

    internal static void Recover()
    {
        var position = ImGui.GetMainViewport().Pos + Vector2.One;
        foreach (var id in SavedWindowIds())
            Move(id, position, 0);
        ImGuiP.MarkIniSettingsDirty();
    }

    private static IEnumerable<uint> SavedWindowIds()
    {
        // Ask ImGui to synchronize the live positions with its own settings.
        // The window records also include windows that are currently closed.
        using var reader = new StringReader(ImGui.SaveIniSettingsToMemory());
        const string header = "[Window][";
        while (reader.ReadLine() is { } line)
            if (line.StartsWith(header, StringComparison.Ordinal) && line.EndsWith(']'))
                yield return ImGuiP.ImHashStr(line[header.Length..^1]);
    }

    private static bool CanMove(ImGuiWindowPtr window)
        => window.IsNull || (!window.IsFallbackWindow && !window.DockIsActive
            && (window.Flags & (ImGuiWindowFlags.ChildWindow | ImGuiWindowFlags.Popup | ImGuiWindowFlags.Tooltip
                | ImGuiWindowFlags.NoSavedSettings)) == 0);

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

    private static void Move(uint id, Vector2 position, uint viewportId)
    {
        var main = ImGui.GetMainViewport();
        var window = ImGuiP.FindWindowByID(id);
        var settings = ImGuiP.FindWindowSettings(id);
        if (!CanMove(window) || settings.IsNull || settings.DockId != 0)
            return;

        if (!window.IsNull)
        {
            if (viewportId == 0)
            {
                ImGuiP.SetWindowViewport(window, new ImGuiViewportPPtr((ImGuiViewportP*)main.Handle));
                window.ViewportPos = main.Pos;
            }
            else if (window.ViewportOwned && !window.Viewport.IsNull)
            {
                window.Viewport.ImGuiViewport.Pos = position;
                window.ViewportPos = position;
                viewportId = window.ViewportId;
            }
            else
            {
                // Begin can recreate the saved viewport when its live pointer is absent.
                window.Viewport = ImGuiViewportPPtr.Null;
                window.ViewportOwned = false;
                window.ViewportId = viewportId;
                window.ViewportPos = position;
            }
            ImGuiP.SetWindowPos(window, position, ImGuiCond.Always);
        }

        settings.Pos = viewportId == 0 ? ToIniPosition(position - main.Pos) : default;
        settings.ViewportId = viewportId;
        settings.ViewportPos = viewportId == 0 ? default : ToIniPosition(position);
    }

    private static ImVec2Ih ToIniPosition(Vector2 position) => new(
        (short)Math.Clamp(position.X, short.MinValue, short.MaxValue),
        (short)Math.Clamp(position.Y, short.MinValue, short.MaxValue));
}
