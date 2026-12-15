using System.Collections;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;

namespace DPS.Services;

public sealed record SavedQoLBarPosition(int Index, string Name, float X, float Y, int DockSide, int Alignment);

internal static class QoLBarLayout
{
    private sealed record Bar(object Window, object Config, int Index, string Name, FieldInfo Position,
        FieldInfo DockSide, FieldInfo Alignment, MethodInfo SetupPivot);

    internal static List<SavedQoLBarPosition> Capture()
    {
        var saved = new List<SavedQoLBarPosition>();
        foreach (var bar in LiveBars())
        {
            if (bar.Position.GetValue(bar.Config) is float[] { Length: >= 2 } pos)
                saved.Add(new(bar.Index, bar.Name, pos[0], pos[1],
                    Convert.ToInt32(bar.DockSide.GetValue(bar.Config)), Convert.ToInt32(bar.Alignment.GetValue(bar.Config))));
        }
        return saved;
    }

    internal static HashSet<uint> Restore(IReadOnlyList<SavedQoLBarPosition> saved)
    {
        var handled = new HashSet<uint>();
        if (saved.Count == 0)
            return handled;

        var bars = LiveBars().ToArray();
        foreach (var position in saved)
        {
            var bar = bars.FirstOrDefault(b => b.Index == position.Index && b.Name == position.Name);
            if (bar == null && position.Name.Length != 0)
            {
                var matching = bars.Where(b => b.Name == position.Name).Take(2).ToArray();
                if (matching.Length == 1)
                    bar = matching[0];
            }

            if (bar == null || !Apply(bar, position.X, position.Y, position.DockSide, position.Alignment))
                continue;

            handled.Add(WindowId(position.Index));
            handled.Add(WindowId(bar.Index));
        }
        return handled;
    }

    internal static int Recover()
    {
        var main = ImGui.GetMainViewport();
        var monitors = ImGui.GetPlatformIO().Monitors;
        var monitorSize = monitors.Size > 0 ? monitors[0].MainSize : main.Size;
        if (monitorSize.X <= 0 || monitorSize.Y <= 0)
            return 0;

        var target = (main.Pos + Vector2.One) / monitorSize;
        var moved = 0;
        foreach (var bar in LiveBars())
        {
            if (Enum.TryParse(bar.DockSide.FieldType, "Undocked", out var undocked)
                && Apply(bar, target.X, target.Y, Convert.ToInt32(undocked), Convert.ToInt32(bar.Alignment.GetValue(bar.Config))))
                moved++;
        }
        return moved;
    }

    private static bool Apply(Bar bar, float x, float y, int dock, int alignment)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)
            || !Enum.IsDefined(bar.DockSide.FieldType, dock) || !Enum.IsDefined(bar.Alignment.FieldType, alignment))
            return false;

        bar.Position.SetValue(bar.Config, new[] { x, y });
        bar.DockSide.SetValue(bar.Config, Enum.ToObject(bar.DockSide.FieldType, dock));
        bar.Alignment.SetValue(bar.Config, Enum.ToObject(bar.Alignment.FieldType, alignment));
        bar.SetupPivot.Invoke(bar.Window, null);
        return true;
    }

    internal static uint WindowId(int index) => ImGuiP.ImHashStr($"QoLBar##{index}");

    private static IEnumerable<Bar> LiveBars()
    {
        // QoLBar owns the anchors for its hotbars and opts them out of ImGui .ini settings.
        // Its IPC doesn't expose placement, so use its live bar objects when the API shape is present.
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "QoLBar")
                continue;
            var type = assembly.GetType("QoLBar.QoLBar");
            var plugin = type?.GetProperty("Plugin", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var ui = plugin == null ? null : type?.GetField("ui")?.GetValue(plugin);
            if (ui?.GetType().GetField("bars")?.GetValue(ui) is not IList bars)
                continue;

            foreach (var window in bars)
            {
                var windowType = window?.GetType();
                if (window == null || windowType?.GetProperty("ID")?.GetValue(window) is not int index
                    || windowType.GetProperty("Config")?.GetValue(window) is not { } cfg)
                    continue;

                var config = cfg.GetType();
                if (config.GetField("Name")?.GetValue(cfg) is string name
                    && config.GetField("Position") is { FieldType: var positionType } position && positionType == typeof(float[])
                    && config.GetField("DockSide") is { FieldType.IsEnum: true } dock
                    && config.GetField("Alignment") is { FieldType.IsEnum: true } alignment
                    && windowType.GetMethod("SetupPivot", Type.EmptyTypes) is { } setup)
                    yield return new(window, cfg, index, name, position, dock, alignment, setup);
            }
            yield break;
        }
    }
}
