using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Plugin;

namespace DPS.Services;

internal sealed class DetachedWindowsService(
    Configuration configuration,
    object interfaceManager,
    MethodInvoker getBackend,
    Func<bool> viewportsDisabled) : IDisposable
{
    private readonly object gate = new();
    private volatile BackendSubscription? subscription;
    private volatile bool disposed;

    internal static DetachedWindowsService? TryCreate(Configuration configuration)
    {
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var service = assembly.GetType("Dalamud.Service`1", throwOnError: true)!;
            var managerType = assembly.GetType("Dalamud.Interface.Internal.InterfaceManager", throwOnError: true)!;
            var configType = assembly.GetType("Dalamud.Configuration.Internal.DalamudConfiguration", throwOnError: true)!;
            var manager = GetService(service, managerType);
            var hostConfig = GetService(service, configType);
            var readBackend = MethodInvoker.Create(managerType.GetProperty("Backend")!.GetMethod!);
            var readDisabled = configType.GetProperty("IsDisableViewport")!.GetMethod!.CreateDelegate<Func<bool>>(hostConfig);
            return new(configuration, manager, readBackend, readDisabled);
        }
        catch (Exception error)
        {
            Plugin.Log.Warning(error, "[DPS] Single-monitor window detachment is unavailable in this Dalamud build.");
            return null;
        }
    }

    // Reuse UiBuilder.Draw to observe backend identity. The cached getter only
    // returns a reference, and a replacement is bound before its next frame.
    internal void UpdateBackend()
    {
        if (disposed)
            return;

        var backend = configuration.DetachWindowsOnOneMonitor ? getBackend.Invoke(interfaceManager) : null;
        if (ReferenceEquals(backend, subscription?.Backend))
            return;

        lock (gate)
        {
            if (disposed || ReferenceEquals(backend, subscription?.Backend))
                return;

            try
            {
                Unsubscribe();
                if (backend is null)
                    return;

                var type = backend.GetType();
                var renderFrame = type.GetEvent("NewRenderFrame") ?? throw new MissingMemberException(type.FullName, "NewRenderFrame");
                var isFullscreen = type.GetMethod("IsMainViewportFullScreen")!.CreateDelegate<Func<bool>>(backend);
                ImGuiNewRenderFrameDelegate callback = () => OnRenderFrame(backend, isFullscreen);
                renderFrame.AddEventHandler(backend, callback);
                subscription = new(backend, renderFrame, callback);
            }
            catch (Exception error)
            {
                disposed = true;
                Plugin.Log.Warning(error, "[DPS] Could not attach to the Dalamud renderer for single-monitor window detachment.");
            }
        }
    }

    private void OnRenderFrame(object backend, Func<bool> isFullscreen)
    {
        if (disposed || !ReferenceEquals(subscription?.Backend, backend) || !configuration.DetachWindowsOnOneMonitor)
            return;

        var io = ImGui.GetIO();
        // Dalamud has set the flag for this frame. Override it before the
        // Win32 backend computes mouse positions in viewport coordinates.
        if ((io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) == 0 &&
            ImGui.GetPlatformIO().Monitors.Size == 1 && !viewportsDisabled() && !isFullscreen())
            io.ConfigFlags |= ImGuiConfigFlags.ViewportsEnable;
    }

    private void Unsubscribe()
    {
        var current = subscription;
        subscription = null;
        if (current is not null)
            current.RenderFrame.RemoveEventHandler(current.Backend, current.Callback);
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Unsubscribe();
        }
    }

    private static object GetService(Type service, Type type)
        => service.MakeGenericType(type).GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, null)!;

    private sealed record BackendSubscription(object Backend, EventInfo RenderFrame, ImGuiNewRenderFrameDelegate Callback);
}
