using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Config;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Bindings.ImGui;
using Dalamud.IoC;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DPS.Services;
using DPS.Windows;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Diagnostics;
using System.Linq;

namespace DPS;

public sealed class Plugin : IDalamudPlugin
{
    private static readonly TimeSpan StartupWindowSizeRestoreRetryCap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan[] StartupWindowSizeRestoreRetryDelays =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30),
    };

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDtrBar DtrBar { get; private set; } = null!;
    [PluginService] internal static IKeyState KeyState { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;

    public static Plugin PluginInstance { get; private set; } = null!;
    public Configuration Configuration { get; }
    internal DpsAppearance Appearance { get; }
    public ActorSuppressionService ActorSuppressionService { get; }
    public TextureRedirectService TextureRedirectService { get; }
    public BackgroundRenderGateService BackgroundRenderGateService { get; }
    public ForegroundRenderControlService ForegroundRenderControlService { get; }
    public RenderTrimService RenderTrimService { get; }
    public WindowPlacementService WindowPlacementService { get; }
    public DisplayRecoveryService DisplayRecoveryService { get; }
    public ResolutionScalingService ResolutionScalingService { get; }
    public bool DebugModeEnabled { get; private set; }

    public WindowSystem WindowSystem { get; } = new(PluginInfo.InternalName);
    private readonly MainWindow mainWindow;
    private readonly AdvancedWindow advancedWindow;
    private readonly DetachedWindowsService? detachedWindows;
    private readonly PluginWindowLayout pluginWindowLayout = new();
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    internal FreeNativeWindowService FreeNativeWindows { get; }
    private readonly Random backgroundRecoveryRandom = new();
    private IDtrBarEntry? dtrEntry;
    private DateTime? nextBackgroundRecoveryUtc;
    private DateTime? backgroundRecoveryResumeUtc;
    private DateTime nextFrameworkHitchLogUtc = DateTime.MinValue;
    private double lastFrameworkSlowUpdateMs;
    private string lastFrameworkSlowSection = "none";
    private bool foregroundHotkeyDown;
    private bool backgroundHotkeyDown;
    private bool crowdHotkeyDown;
    private bool allOffHotkeyDown;
    private bool windowPlacementAndSizeLoadHotkeyDown;
    private bool recoverPluginPositionsHotkeyDown;
    private bool borderlessFullscreenHotkeyDown;
    private bool freeNativeWindowHotkeyDown;
    private bool resolutionToggleHotkeyDown;
    private bool renderTrimMasterHotkeyDown;
    private bool renderTrimRevertHotkeyDown;
    private readonly bool[] renderTrimHotkeyDown = new bool[Services.RenderTrimService.Controls.Count];
    private readonly Action[] renderTrimHotkeyActions;
    private StartupWindowRestoreState startupWindowPositionRestoreState;
    private StartupWindowRestoreState startupWindowSizeRestoreState;
    private DateTime? startupWindowSizeRestoreStartedUtc;
    private DateTime nextStartupWindowSizeRestoreAttemptUtc = DateTime.MinValue;
    private int startupWindowSizeRestoreFailedAttempts;
    private string startupWindowSizeRestoreLastFailure = string.Empty;
    private bool startupAutoApplyCompleted;
    private bool startupPluginPositionsHandled;
    private int pluginPositionRequest;
    internal int SavedPluginPositionCount => Configuration.PluginWindowPositions.Count + Configuration.QoLBarPositions.Count;
    internal int SavedNativePositionCount => Configuration.IncludeNativeWindowsInLayout ? Configuration.NativeWindowPositions.Count : 0;
    internal string PluginPositionStatus { get; private set; } = "Plugin positions idle.";

    private enum PluginPositionRequest { None, Restore, Recover }
    private DateTime nextStartupPreloadWarningUtc = DateTime.MinValue;

    public Plugin()
    {
        PluginInstance = this;
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        MigrateConfiguration();
        Appearance = new DpsAppearance(this);
        ActorSuppressionService = new ActorSuppressionService();
        TextureRedirectService = new TextureRedirectService();
        BackgroundRenderGateService = new BackgroundRenderGateService();
        ForegroundRenderControlService = new ForegroundRenderControlService(BackgroundRenderGateService);
        RenderTrimService = new RenderTrimService(Configuration, BackgroundRenderGateService, ForegroundRenderControlService);
        BackgroundRenderGateService.NormalRenderFrame = RenderTrimService.AdmitNormalRenderFrame;
        renderTrimHotkeyActions = Services.RenderTrimService.Controls.Select(control => (Action)(() => RenderTrimService.Toggle(control.Option))).ToArray();
        WindowPlacementService = new WindowPlacementService();
        DisplayRecoveryService = new DisplayRecoveryService();
        ResolutionScalingService = new ResolutionScalingService(Configuration);
        FreeNativeWindows = new FreeNativeWindowService(Configuration, AddonLifecycle);

        mainWindow = new MainWindow(this);
        advancedWindow = new AdvancedWindow(this);
        WindowSystem.AddWindow(mainWindow);
        WindowSystem.AddWindow(advancedWindow);

        CommandManager.AddHandler(PluginInfo.Command, new CommandInfo(OnCommand)
        {
            HelpMessage = $"Open {PluginInfo.DisplayName}. Use '/dps roff' and '/dps ron' for background no-render, '/dps foff' and '/dps fon' for foreground render, '/dps ws' and '/dps j' for the plugin UI window, '/dps wsave', '/dps wload', '/dps wloadall', and '/dps wreset' for game window position/size, and '/dps debug' to expose the paused experimental texture lab for this session.",
        });

        detachedWindows = DetachedWindowsService.TryCreate(Configuration);
        PluginInterface.UiBuilder.Draw += DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;

        SetupDtrBar();
        DisplayRecoveryService.LogStartupConfig(Configuration);
        UpdateDtrBar();
        Appearance.ProfileMemory("plugin initialized");
        Log.Information("[DPS] Plugin loaded. Build marker: devhub-I560-titlebars-20261014-01.");
    }

    private void MigrateConfiguration()
    {
        var changed = false;
        Configuration.RenderTrim ??= new RenderTrimConfiguration();
        Configuration.BorderlessFullscreenHotkey ??= new HotkeyBinding();
        Configuration.RecoverPluginPositionsHotkey ??= new HotkeyBinding();
        Configuration.PluginWindowPositions ??= [];
        Configuration.NativeWindowPositions ??= new(StringComparer.Ordinal);
        Configuration.QoLBarPositions ??= [];
        Configuration.FreeNativeWindowHotkey ??= new HotkeyBinding();
        Configuration.EnabledNativeAddons ??= new(StringComparer.Ordinal);
        if (!Enum.IsDefined(Configuration.RenderTrim.MainViewMode))
            Configuration.RenderTrim.MainViewMode = RenderTrimMainViewMode.BytePatch;

        if (Configuration.Version < 2)
        {
            Configuration.CleanDisableExperimentalRenderHack = true;
            Configuration.Version = 2;
            changed = true;
        }

        if (Configuration.Version < 3)
        {
            Configuration.ForegroundNoRenderEnabled = false;
            Configuration.Version = 3;
            changed = true;
        }

        if (Configuration.Version < 4)
        {
            Configuration.CrowdSuppressionEnabled = Configuration.HideNonPartyPlayers
                                                 || Configuration.HideNonPartyPets
                                                 || Configuration.HideNonPartyChocobos
                                                 || Configuration.HideNonPartyMinions;
            Configuration.Version = 4;
            changed = true;
        }

        if (Configuration.Version < 5)
        {
            Configuration.ForegroundNoRenderMode = ForegroundNoRenderMode.SafeFrozenFrame;
            Configuration.Version = 5;
            changed = true;
        }

        if (Configuration.Version < 6)
        {
            Configuration.BackgroundThrottleSleepMs = 0;
            Configuration.Version = 6;
            changed = true;
        }

        if (Configuration.Version < 7)
        {
            Configuration.WindowPlacementAutoLoadEnabled = false;
            Configuration.Version = 7;
            changed = true;
        }

        if (Configuration.Version < 8)
        {
            Configuration.DtrClickTurnEverythingOff = true;
            Configuration.DtrClickOpenMainWindow = true;
            Configuration.DtrClickTogglePluginEnabled = false;
            Configuration.DtrClickToggleBackgroundNoRender = false;
            Configuration.DtrClickToggleForegroundNoRender = false;
            Configuration.DtrClickToggleCrowdSuppression = false;
            Configuration.Version = 8;
            changed = true;
        }

        if (Configuration.Version < 9)
        {
            Configuration.WindowSizeAutoLoadEnabled = true;
            Configuration.Version = 9;
            changed = true;
        }

        if (Configuration.Version < 10)
        {
            Configuration.ForegroundDisplayRecoveryGuardEnabled = true;
            Configuration.ForegroundDisplayRecoveryPauseSeconds = 180;
            Configuration.ForegroundDisplayRecoveryStableSeconds = 30;
            Configuration.Version = 10;
            changed = true;
        }

        if (Configuration.Version < 11)
        {
            Configuration.WindowPlacementAndSizeLoadHotkey ??= new HotkeyBinding();
            Configuration.Version = 11;
            changed = true;
        }

        if (Configuration.Version < 12)
        {
            Configuration.WindowSizeAutoLoadEnabled = false;
            Configuration.Version = 12;
            changed = true;
        }

        if (Configuration.Version < 13)
        {
            Configuration.ForegroundDisplayRecoveryGuardEnabled = false;
            Configuration.BackgroundRecoveryLoopEnabled = false;
            Configuration.RenderDuringAreaTransitions = false;
            Configuration.RenderWhileLoggedOut = false;
            Configuration.PeriodicRenderFramesEnabled = false;
            Configuration.AutoRetainerRenderConflictResolutionEnabled = false;
            Configuration.DisplayRecoveryNoMonitors = false;
            Configuration.DisplayRecoveryNoCurrentMonitor = false;
            Configuration.DisplayRecoveryMissingWindow = false;
            Configuration.DisplayRecoveryHiddenWindow = false;
            Configuration.DisplayRecoveryMinimizedWindow = false;
            Configuration.DisplayRecoveryInvalidWindowSize = false;
            Configuration.DisplayRecoveryMonitorTopologyChanges = false;
            Configuration.DisplayRecoveryCurrentMonitorChanges = false;
            Configuration.DisplayRecoveryWindowMovement = false;
            Configuration.DisplayRecoveryWindowResizing = false;
            Configuration.Version = 13;
            changed = true;
        }

        if (Configuration.Version < 14)
        {
            Configuration.FillEmptyHotkeys();
            Configuration.Version = 14;
            changed = true;
        }

        if (changed)
            Configuration.Save();
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        if (!WindowPlacementService.TryExitBorderlessFullscreen(out var windowStatus))
            Log.Warning("[DPS] Could not restore windowed mode on unload: {Status}", windowStatus);
        BackgroundRenderGateService.NormalRenderFrame = null;
        RenderTrimService.Dispose();
        ResetBackgroundRecoveryState("Automatic recovery pulse cancelled on unload.");
        ApplyForegroundDisplayRecoveryBypass(false);
        ForegroundRenderControlService.Dispose();
        BackgroundRenderGateService.Dispose();
        TextureRedirectService.Dispose();
        ActorSuppressionService.ShowAll();
        PluginInterface.UiBuilder.Draw -= DrawUi;
        pluginWindowLayout.Dispose();
        FreeNativeWindows.Dispose();
        detachedWindows?.Dispose();
        Appearance.Dispose();
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(PluginInfo.Command);
        WindowSystem.RemoveAllWindows();
        dtrEntry?.Remove();
    }

    private void DrawUi()
    {
        detachedWindows?.UpdateBackend();
        ApplyPluginPositions();
        Appearance.Draw();
        FreeNativeWindows.Draw();
    }

    internal void SavePluginPositions()
    {
        var positions = PluginWindowLayout.Capture();
        var qolBars = WithQoLBarLayout(QoLBarLayout.Capture, new List<SavedQoLBarPosition>());
        foreach (var bar in qolBars)
            positions.Remove(QoLBarLayout.WindowId(bar.Index));
        var nativeCount = Configuration.IncludeNativeWindowsInLayout ? FreeNativeWindows.CapturePositions(Configuration.NativeWindowPositions) : 0;
        if (positions.Count == 0 && qolBars.Count == 0 && nativeCount == 0)
        {
            PluginPositionStatus = "No windows were available to save.";
            return;
        }

        Configuration.PluginWindowPositions = positions;
        if (qolBars.Count != 0)
            Configuration.QoLBarPositions = qolBars;
        Configuration.Save();
        PluginPositionStatus = "Window positions saved.";
        Log.Information("[DPS] Saved positions for {PluginCount} plugin windows and {NativeCount} native windows.", SavedPluginPositionCount, nativeCount);
    }

    internal void LoadSavedPluginPositions()
    {
        if (SavedPluginPositionCount == 0 && SavedNativePositionCount == 0)
        {
            PluginPositionStatus = "No saved window positions.";
            return;
        }

        Interlocked.Exchange(ref pluginPositionRequest, (int)PluginPositionRequest.Restore);
    }

    private void ApplyPluginPositions()
    {
        var request = (PluginPositionRequest)Interlocked.Exchange(ref pluginPositionRequest, 0);
        if (!startupPluginPositionsHandled && (request != PluginPositionRequest.None || IsStartupWindowRestoreFinished()))
        {
            startupPluginPositionsHandled = true;
            if (request == PluginPositionRequest.None && Configuration.RestorePluginPositionsOnLoad)
                request = PluginPositionRequest.Restore;
        }

        if (request == PluginPositionRequest.Recover)
        {
            var count = pluginWindowLayout.Recover();
            WithQoLBarLayout(QoLBarLayout.Recover, 0);
            var nativeCount = Configuration.IncludeNativeWindowsInRecovery ? FreeNativeWindows.RecoverPositions() : 0;
            PluginPositionStatus = count + nativeCount > 0 ? "Window move to (1, 1) queued." : "No windows were available to move.";
            Log.Information("[DPS] Queued move to (1, 1) for {PluginCount} plugin windows and {NativeCount} native windows.", count, nativeCount);
        }
        else if (request == PluginPositionRequest.Restore && (SavedPluginPositionCount != 0 || SavedNativePositionCount != 0))
        {
            var handled = WithQoLBarLayout(() => QoLBarLayout.Restore(Configuration.QoLBarPositions), new HashSet<uint>());
            var count = pluginWindowLayout.Restore(Configuration.PluginWindowPositions, handled);
            var nativeCount = Configuration.IncludeNativeWindowsInLayout ? FreeNativeWindows.RestorePositions(Configuration.NativeWindowPositions) : 0;
            PluginPositionStatus = count + handled.Count + nativeCount != 0
                ? "Saved window positions queued for restore."
                : "Saved window positions could not be restored.";
            Log.Information("[DPS] Position load queued {Count} ImGui windows, matched {QoLBarIds} QoLBar window IDs, and queued {NativeCount} native windows.",
                count, handled.Count, nativeCount);
        }
    }

    private static T WithQoLBarLayout<T>(Func<T> action, T fallback)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            Log.Warning(error, "[DPS] Could not access the live QoLBar positions.");
            return fallback;
        }
    }

    public void ToggleMainUi() => mainWindow.Toggle();
    public void OpenAdvancedUi() => advancedWindow.IsOpen = true;
    public void ToggleConfigUi() => mainWindow.OpenHotkeysTab();
    public void ResetWindowPositions()
    {
        mainWindow.QueueTopLeftPlacement();
    }

    public void RandomizeWindowPositions()
    {
        mainWindow.QueueRandomPlacement();
    }

    public bool SaveCurrentWindowPlacement(string source)
    {
        if (!WindowPlacementService.TryCreateSavedPlacement(out var placement, out var status) || placement == null)
        {
            WindowPlacementService.SetStatus(status);
            Log.Warning("[DPS] Game window placement save failed via {Source}: {Status}", source, status);
            return false;
        }

        Configuration.WindowPlacement = placement;
        Configuration.Save();
        WindowPlacementService.SetStatus(status);
        Log.Information("[DPS] Game window placement saved via {Source}: X={X}, Y={Y}, Width={Width}, Height={Height}, Monitor={Monitor}.", source, placement.X, placement.Y, placement.Width, placement.Height, placement.MonitorDeviceName ?? "unknown");
        return true;
    }

    internal bool SelectWindowPlacementMonitor(WindowPlacementMonitor monitor, string source)
    {
        var placement = Configuration.WindowPlacement;
        if (placement == null)
        {
            const string status = "No saved game window placement.";
            WindowPlacementService.SetStatus(status);
            Log.Warning("[DPS] Monitor selection skipped via {Source}: {Status}", source, status);
            return false;
        }

        var moved = WindowPlacementService.TryMoveSavedPlacementToMonitor(
            placement,
            monitor.MonitorDevicePath,
            out var connectedTarget,
            out var translatedX,
            out var translatedY,
            out var result);
        WindowPlacementService.SetStatus(result);
        if (!moved || connectedTarget == null)
        {
            Log.Warning("[DPS] Monitor selection failed via {Source}: {Status}", source, result);
            return false;
        }

        placement.X = translatedX;
        placement.Y = translatedY;
        placement.MonitorDevicePath = connectedTarget.MonitorDevicePath;
        placement.MonitorDeviceName = connectedTarget.GdiDeviceName;
        placement.MonitorLeft = connectedTarget.Left;
        placement.MonitorTop = connectedTarget.Top;
        placement.MonitorRight = connectedTarget.Right;
        placement.MonitorBottom = connectedTarget.Bottom;
        Configuration.Save();
        Log.Information("[DPS] Monitor selected via {Source}: X={X}, Y={Y}, Monitor={Monitor}.", source, translatedX, translatedY, connectedTarget.GdiDeviceName);
        return true;
    }

    public bool LoadSavedWindowPlacement(string source)
    {
        if (Configuration.WindowPlacement == null)
        {
            const string status = "No saved game window placement.";
            WindowPlacementService.SetStatus(status);
            Log.Warning("[DPS] Game window placement load skipped via {Source}: {Status}", source, status);
            return false;
        }

        var loaded = WindowPlacementService.TryRestorePosition(Configuration.WindowPlacement, out var result);
        WindowPlacementService.SetStatus(result);
        if (loaded)
            Log.Information("[DPS] Game window placement loaded via {Source}: {Status}", source, result);
        else
            Log.Warning("[DPS] Game window placement load failed via {Source}: {Status}", source, result);

        return loaded;
    }

    public bool LoadSavedWindowSize(string source)
    {
        if (Configuration.WindowPlacement == null)
        {
            const string status = "No saved game window size.";
            WindowPlacementService.SetStatus(status);
            Log.Warning("[DPS] Game window size load skipped via {Source}: {Status}", source, status);
            return false;
        }

        var loaded = WindowPlacementService.TryRestoreSize(Configuration.WindowPlacement, out var result);
        WindowPlacementService.SetStatus(result);
        if (loaded)
            Log.Information("[DPS] Game window size loaded via {Source}: {Status}", source, result);
        else
            Log.Warning("[DPS] Game window size load failed via {Source}: {Status}", source, result);

        return loaded;
    }

    public bool LoadSavedWindowPlacementAndSize(string source)
    {
        var placement = Configuration.WindowPlacement;
        if (placement == null)
        {
            const string status = "No saved game window placement/size.";
            WindowPlacementService.SetStatus(status);
            Log.Warning("[DPS] Game window placement + size load skipped via {Source}: {Status}", source, status);
            return false;
        }

        if (!WindowPlacementService.TryExitBorderlessFullscreen(out var frameStatus))
        {
            WindowPlacementService.SetStatus(frameStatus);
            Log.Warning("[DPS] Could not restore windowed mode via {Source}: {Status}", source, frameStatus);
            return false;
        }

        var loaded = WindowPlacementService.TryRestorePositionAndSize(placement, out var result);
        WindowPlacementService.SetStatus(result);
        if (loaded)
        {
            if (Configuration.RestorePluginPositionsOnLoad)
                LoadSavedPluginPositions();
            Log.Information("[DPS] Game window placement + size loaded via {Source}: {Status}", source, result);
        }
        else
            Log.Warning("[DPS] Game window placement + size load failed via {Source}: {Status}", source, result);

        return loaded;
    }

    public bool MoveGameWindow(int x, int y, string source)
    {
        var moved = WindowPlacementService.TryMove(x, y, out var result);
        WindowPlacementService.SetStatus(result);
        if (!moved)
            Log.Warning("[DPS] Game window move failed via {Source}: {Status}", source, result);

        return moved;
    }

    public bool ResizeGameWindow(int width, int height, string source)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        var resized = WindowPlacementService.TryResize(width, height, out var result);
        WindowPlacementService.SetStatus(result);
        if (!resized)
            Log.Warning("[DPS] Game window resize failed via {Source}: {Status}", source, result);

        return resized;
    }

    public void ResetWindowPlacementTab(string source)
    {
        Configuration.WindowPlacementAutoLoadEnabled = false;
        Configuration.WindowSizeAutoLoadEnabled = false;
        Configuration.WindowPlacement = null;
        Configuration.Save();
        const string status = "Window XY tab reset. Auto-load disabled and saved placement/size cleared.";
        WindowPlacementService.SetStatus(status);
        Log.Information("[DPS] Game window placement reset via {Source}.", source);
    }

    public void SetWindowPlacementAutoLoadEnabled(bool enabled, string source)
    {
        if (Configuration.WindowPlacementAutoLoadEnabled == enabled)
            return;

        Configuration.WindowPlacementAutoLoadEnabled = enabled;
        Configuration.Save();
        WindowPlacementService.SetStatus(enabled
            ? "Game window placement auto-load enabled."
            : "Game window placement auto-load disabled.");
        Log.Information("[DPS] Game window placement auto-load {State} via {Source}.", enabled ? "enabled" : "disabled", source);
    }

    public void SetWindowSizeAutoLoadEnabled(bool enabled, string source)
    {
        if (Configuration.WindowSizeAutoLoadEnabled == enabled)
            return;

        Configuration.WindowSizeAutoLoadEnabled = enabled;
        Configuration.Save();
        WindowPlacementService.SetStatus(enabled
            ? "Game window size auto-load enabled."
            : "Game window size auto-load disabled.");
        Log.Information("[DPS] Game window size auto-load {State} via {Source}.", enabled ? "enabled" : "disabled", source);
    }

    public string BackgroundRecoveryStatus { get; private set; } = "Automatic recovery pulse disabled.";
    public void SetDebugMode(bool enabled)
    {
        if (DebugModeEnabled == enabled)
            return;

        DebugModeEnabled = enabled;
        ApplyConfiguration();
    }

    public void ApplyConfiguration()
    {
        ApplyConfigurationCore();
        startupAutoApplyCompleted = true;
    }

    private void ApplyConfigurationCore()
    {
        RefreshBackgroundRecoveryStatus();
        ApplyForegroundDisplayRecoveryBypass(DisplayRecoveryService.RefreshConfiguration(Configuration));
        DisableAutoRetainerRenderSuppression();

        try
        {
            BackgroundRenderGateService.RefreshState(Configuration);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DPS] Background no-render refresh failed.");
        }

        try
        {
            ForegroundRenderControlService.RefreshState(Configuration);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DPS] Foreground no-render refresh failed.");
        }

        try
        {
            TextureRedirectService.RefreshState(Configuration, DebugModeEnabled);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DPS] Texture redirect refresh failed.");
        }

        try { RenderTrimService.RefreshState(); }
        catch (Exception ex) { Log.Warning(ex, "[DPS] RenderTrim refresh failed."); }

        Framework.RunOnTick(() =>
        {
            try
            {
                ActorSuppressionService.Update(Configuration);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[DPS] Actor suppression update failed during apply.");
            }
        });
    }

    private void ApplyForegroundDisplayRecoveryBypass(bool bypassActive)
    {
        BackgroundRenderGateService.SetForegroundDisplayRecoveryBypass(bypassActive);
        ForegroundRenderControlService.SetDisplayRecoveryBypass(bypassActive);
    }

    private void DisableAutoRetainerRenderSuppression()
    {
        if (!Configuration.AutoRetainerRenderConflictResolutionEnabled
            || !Configuration.PluginEnabled || !Configuration.ForegroundNoRenderEnabled)
            return;

        try
        {
            var multiDisableRender = PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.GetConfig.MultiDisableRender");
            if (!multiDisableRender.InvokeFunc())
                return;

            CommandManager.ProcessCommand("/autoretainer set MultiDisableRender false");
            if (multiDisableRender.InvokeFunc())
                Log.Warning("[DPS] AutoRetainer rejected disabling MultiDisableRender.");
            else
                Log.Information("[DPS] Disabled AutoRetainer MultiDisableRender to prevent foreground no-render conflicts.");
        }
        catch
        {
            // AutoRetainer is optional; unavailable IPC is a harmless no-op.
        }
    }

    public void UpdateDtrBar()
    {
        if (dtrEntry == null)
            return;

        dtrEntry.Shown = Configuration.DtrBarEnabled;
        if (!Configuration.DtrBarEnabled)
            return;

        var icon = Configuration.PluginEnabled ? Configuration.DtrIconEnabled : Configuration.DtrIconDisabled;
        var status = Configuration.PluginEnabled ? "On" : "Off";
        dtrEntry.Text = Configuration.DtrBarMode switch
        {
            1 => new SeString(new TextPayload($"{icon} DPS")),
            2 => new SeString(new TextPayload(icon)),
            _ => new SeString(new TextPayload($"DPS: {status}")),
        };
        dtrEntry.Tooltip = new SeString(new TextPayload($"{PluginInfo.DisplayName} {status}. {GetDtrClickActionSummary()}"));
    }

    private void SetupDtrBar()
    {
        dtrEntry = DtrBar.Get(PluginInfo.DisplayName);
        dtrEntry.OnClick = _ => RunDtrClickActions();
    }

    public string GetDtrClickActionSummary()
    {
        var actions = new List<string>();

        if (Configuration.DtrClickTurnEverythingOff)
            actions.Add("turn everything off");
        if (Configuration.DtrClickTogglePluginEnabled)
            actions.Add("toggle plugin");
        if (Configuration.DtrClickToggleBackgroundNoRender)
            actions.Add("toggle background no-render");
        if (Configuration.DtrClickToggleForegroundNoRender)
            actions.Add("toggle foreground no-render");
        if (Configuration.DtrClickToggleCrowdSuppression)
            actions.Add("toggle crowd suppression");
        if (Configuration.DtrClickOpenMainWindow)
            actions.Add("open main window");

        return actions.Count == 0
            ? "No click actions configured."
            : $"Click: {string.Join("; then ", actions)}.";
    }

    public void RunDtrClickActions()
    {
        if (!Configuration.DtrClickTurnEverythingOff
            && !Configuration.DtrClickTogglePluginEnabled
            && !Configuration.DtrClickToggleBackgroundNoRender
            && !Configuration.DtrClickToggleForegroundNoRender
            && !Configuration.DtrClickToggleCrowdSuppression
            && !Configuration.DtrClickOpenMainWindow)
        {
            return;
        }

        const string source = "DTR click";

        if (Configuration.DtrClickTurnEverythingOff)
            AllOff(source);

        if (Configuration.DtrClickTogglePluginEnabled)
            SetPluginEnabled(!Configuration.PluginEnabled, source, showAllOnDisable: Configuration.PluginEnabled);

        if (Configuration.DtrClickToggleBackgroundNoRender)
            ToggleBackgroundNoRender(source);

        if (Configuration.DtrClickToggleForegroundNoRender)
            ToggleForegroundNoRender(source);

        if (Configuration.DtrClickToggleCrowdSuppression)
            SetCrowdSuppressionEnabled(!Configuration.CrowdSuppressionEnabled, source, enablePluginOnEnable: true);

        if (Configuration.DtrClickOpenMainWindow)
            mainWindow.IsOpen = true;
    }

    public bool IsCustomResolutionInstalled()
    {
        try
        {
            return PluginInterface.InstalledPlugins.Any(plugin =>
                plugin.InternalName.StartsWith("CustomResolution", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public void ArmBackgroundNoRender(string source)
    {
        CancelBackgroundRecovery(source);
        if (Configuration.ForegroundNoRenderEnabled || ForegroundRenderControlService.RenderDisabledByDps)
        {
            Configuration.ForegroundNoRenderEnabled = false;
            ForegroundRenderControlService.RestoreRender($"background no-render arm via {source}");
        }

        Configuration.PluginEnabled = true;
        Configuration.BackgroundNoRenderEnabled = true;
        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] Background no-render armed via {Source}.", source);
    }

    public void ArmForegroundNoRender(string source)
    {
        Configuration.PluginEnabled = true;
        Configuration.BackgroundNoRenderEnabled = false;
        CancelBackgroundRecovery(source);

        try
        {
            BackgroundRenderGateService.RefreshState(Configuration);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DPS] Background no-render refresh failed while arming foreground no-render.");
        }

        Configuration.ForegroundNoRenderEnabled = true;
        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] Foreground no-render armed via {Source}.", source);
    }

    public void DisableBackgroundNoRender(string source)
    {
        CancelBackgroundRecovery(source);
        var cleanDisable = Configuration.CleanDisableExperimentalRenderHack;
        Configuration.BackgroundNoRenderEnabled = false;
        if (cleanDisable)
        {
            Configuration.ForegroundNoRenderEnabled = false;
            ForegroundRenderControlService.RestoreRender($"background no-render clean-disable via {source}");
            Configuration.PluginEnabled = false;
            ActorSuppressionService.ShowAll();
        }

        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] Background no-render disabled via {Source}{Mode}.", source, cleanDisable ? " with clean-disable" : string.Empty);
    }

    public void DisableForegroundNoRender(string source)
    {
        CancelBackgroundRecovery(source);
        var cleanDisable = Configuration.CleanDisableExperimentalRenderHack;
        Configuration.ForegroundNoRenderEnabled = false;
        ForegroundRenderControlService.RestoreRender($"foreground no-render disable via {source}");
        if (cleanDisable)
        {
            Configuration.BackgroundNoRenderEnabled = false;
            Configuration.PluginEnabled = false;
            ActorSuppressionService.ShowAll();
        }

        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] Foreground no-render disabled via {Source}{Mode}.", source, cleanDisable ? " with clean-disable" : string.Empty);
    }

    public void SetForegroundNoRenderMode(ForegroundNoRenderMode mode, string source)
    {
        if (Configuration.ForegroundNoRenderMode == mode)
            return;

        var previousMode = Configuration.ForegroundNoRenderMode;
        var foregroundWasEnabled = Configuration.ForegroundNoRenderEnabled;
        var legacyByteMayNeedRestore = previousMode == ForegroundNoRenderMode.LegacyBlackScreen
                                    && (foregroundWasEnabled || ForegroundRenderControlService.RenderDisabledByDps);
        if (foregroundWasEnabled || ForegroundRenderControlService.RenderDisabledByDps || BackgroundRenderGateService.IsForegroundNoRenderActive)
        {
            Configuration.ForegroundNoRenderEnabled = false;

            try
            {
                BackgroundRenderGateService.RefreshState(Configuration);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[DPS] Background no-render refresh failed while switching foreground no-render mode.");
            }

            var restored = ForegroundRenderControlService.RestoreRender($"foreground mode switch via {source}");
            Configuration.ForegroundNoRenderEnabled = foregroundWasEnabled;

            if (!restored && legacyByteMayNeedRestore)
            {
                ApplyConfiguration();
                UpdateDtrBar();
                Log.Warning("[DPS] Foreground no-render mode switch via {Source} aborted because legacy render byte restore failed.", source);
                return;
            }
        }

        Configuration.ForegroundNoRenderMode = mode;
        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] Foreground no-render mode changed via {Source}: {PreviousMode} -> {Mode}.", source, previousMode, mode);
    }

    public void ToggleBackgroundNoRenderHotkey()
        => ToggleBackgroundNoRender("background hotkey");

    private void ToggleBackgroundNoRender(string source)
    {
        if (Configuration.BackgroundNoRenderEnabled)
        {
            CancelBackgroundRecovery(source);
            Configuration.BackgroundNoRenderEnabled = false;
            Configuration.Save();
            ApplyConfiguration();
            UpdateDtrBar();
            Log.Information("[DPS] Background no-render toggled off via {Source}.", source);
            return;
        }

        ArmBackgroundNoRender(source);
    }

    public void ToggleForegroundNoRenderHotkey()
        => ToggleForegroundNoRender("foreground hotkey");

    private void ToggleForegroundNoRender(string source)
    {
        if (Configuration.ForegroundNoRenderEnabled || ForegroundRenderControlService.RenderDisabledByDps)
        {
            CancelBackgroundRecovery(source);
            Configuration.ForegroundNoRenderEnabled = false;
            ForegroundRenderControlService.RestoreRender(source);
            Configuration.Save();
            ApplyConfiguration();
            UpdateDtrBar();
            Log.Information("[DPS] Foreground no-render toggled off via {Source}.", source);
            return;
        }

        ArmForegroundNoRender(source);
    }

    public void SetCrowdSuppressionEnabled(bool enabled, string source, bool enablePluginOnEnable = false)
    {
        Configuration.CrowdSuppressionEnabled = enabled;
        if (enabled && enablePluginOnEnable)
            Configuration.PluginEnabled = true;
        if (!enabled)
            ActorSuppressionService.ShowAll();

        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] Crowd suppression {State} via {Source}.", enabled ? "enabled" : "disabled", source);
    }

    public void ToggleCrowdSuppressionHotkey()
        => SetCrowdSuppressionEnabled(!Configuration.CrowdSuppressionEnabled, "crowd hotkey", enablePluginOnEnable: true);

    public void AllOff(string source)
    {
        RenderTrimService.RevertAll(save: false);
        CancelBackgroundRecovery(source);
        Configuration.PluginEnabled = false;
        Configuration.BackgroundNoRenderEnabled = false;
        Configuration.ForegroundNoRenderEnabled = false;
        Configuration.CrowdSuppressionEnabled = false;
        FreeNativeWindows.SetEnabled(false, save: false);
        ForegroundRenderControlService.RestoreRender($"all off via {source}");
        ActorSuppressionService.ShowAll();
        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();
        Log.Information("[DPS] All operation modes disabled via {Source}.", source);
    }

    public void SetPluginEnabled(bool enabled, string source, bool showAllOnDisable = false)
    {
        if (!enabled)
        {
            RenderTrimService.RevertAll(save: false);
            FreeNativeWindows.SetEnabled(false, save: false);
            CancelBackgroundRecovery(source);
            Configuration.BackgroundNoRenderEnabled = false;
            Configuration.ForegroundNoRenderEnabled = false;
            ForegroundRenderControlService.RestoreRender($"plugin disable via {source}");
        }

        Configuration.PluginEnabled = enabled;
        Configuration.Save();
        ApplyConfiguration();
        UpdateDtrBar();

        if (!enabled && showAllOnDisable)
            ActorSuppressionService.ShowAll();

        Log.Information("[DPS] Plugin {State} via {Source}.", enabled ? "enabled" : "disabled", source);
    }

    private void OnCommand(string command, string arguments)
    {
        var trimmedArguments = arguments?.Trim() ?? string.Empty;
        if (trimmedArguments.Equals("roff", StringComparison.OrdinalIgnoreCase))
        {
            ArmBackgroundNoRender("slash command");
            mainWindow.IsOpen = true;
            return;
        }

        if (trimmedArguments.Equals("ron", StringComparison.OrdinalIgnoreCase))
        {
            DisableBackgroundNoRender("slash command");
            mainWindow.IsOpen = true;
            return;
        }

        if (trimmedArguments.Equals("foff", StringComparison.OrdinalIgnoreCase))
        {
            ArmForegroundNoRender("slash command");
            mainWindow.IsOpen = true;
            return;
        }

        if (trimmedArguments.Equals("fon", StringComparison.OrdinalIgnoreCase))
        {
            DisableForegroundNoRender("slash command");
            mainWindow.IsOpen = true;
            return;
        }

        if (trimmedArguments.Equals("debug", StringComparison.OrdinalIgnoreCase))
        {
            if (!DebugModeEnabled)
            {
                DebugModeEnabled = true;
                ApplyConfiguration();
                Log.Information("[DPS] Debug mode enabled for this session.");
            }

            mainWindow.IsOpen = true;
            return;
        }

        if (trimmedArguments.Equals("ws", StringComparison.OrdinalIgnoreCase))
        {
            ResetWindowPositions();
            Log.Information("[DPS] Main window moved to 1,1.");
            return;
        }

        if (trimmedArguments.Equals("j", StringComparison.OrdinalIgnoreCase))
        {
            RandomizeWindowPositions();
            Log.Information("[DPS] Main window randomized within viewport.");
            return;
        }

        if (trimmedArguments.Equals("wsave", StringComparison.OrdinalIgnoreCase))
        {
            SaveCurrentWindowPlacement("slash command");
            return;
        }

        if (trimmedArguments.Equals("wload", StringComparison.OrdinalIgnoreCase))
        {
            LoadSavedWindowPlacement("slash command");
            return;
        }

        if (trimmedArguments.Equals("wloadall", StringComparison.OrdinalIgnoreCase))
        {
            LoadSavedWindowPlacementAndSize("slash command");
            return;
        }

        if (trimmedArguments.Equals("wreset", StringComparison.OrdinalIgnoreCase))
        {
            ResetWindowPlacementTab("slash command");
            return;
        }

        if (trimmedArguments.Equals("debug off", StringComparison.OrdinalIgnoreCase) ||
            trimmedArguments.Equals("nodebug", StringComparison.OrdinalIgnoreCase))
        {
            if (DebugModeEnabled)
            {
                DebugModeEnabled = false;
                ApplyConfiguration();
                Log.Information("[DPS] Debug mode disabled for this session.");
            }

            mainWindow.IsOpen = true;
            return;
        }

        ToggleMainUi();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var updateStopwatch = Stopwatch.StartNew();
        var slowestSection = "none";
        var slowestMs = 0d;

        void Measure(string section, Action action)
        {
            var sectionStopwatch = Stopwatch.StartNew();
            action();
            sectionStopwatch.Stop();

            var elapsedMs = sectionStopwatch.Elapsed.TotalMilliseconds;
            if (elapsedMs > slowestMs)
            {
                slowestMs = elapsedMs;
                slowestSection = section;
            }
        }

        Measure("window-placement", TickStartupWindowPlacementRestore);
        Measure("startup-auto-apply", TickStartupAutoApply);
        Measure("hotkeys", TickHotkeys);
        if (startupAutoApplyCompleted)
            Measure("display-recovery", TickForegroundDisplayRecovery);

        if (startupAutoApplyCompleted)
        {
            Measure("foreground-render", () =>
            {
                try
                {
                    ForegroundRenderControlService.Tick(Configuration);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[DPS] Foreground no-render tick failed.");
                }
            });

            Measure("actor-suppression", () =>
            {
                try
                {
                    ActorSuppressionService.Update(Configuration);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[DPS] Actor suppression update failed during framework tick.");
                }
            });

            Measure("background-recovery", TickBackgroundRecoveryLoop);
            Measure("render-trim", () =>
            {
                try { RenderTrimService.Tick(); }
                catch (Exception ex) { Log.Warning(ex, "[DPS] RenderTrim tick failed."); }
            });
        }
        Measure("dtr", UpdateDtrBar);

        updateStopwatch.Stop();
        ReportFrameworkHitch(updateStopwatch.Elapsed.TotalMilliseconds, slowestSection, slowestMs);
    }

    private void TickForegroundDisplayRecovery()
    {
        try
        {
            var recoveryWasActive = DisplayRecoveryService.RecoveryActive;
            var recoveryIsActive = DisplayRecoveryService.Tick(Configuration);
            ApplyForegroundDisplayRecoveryBypass(recoveryIsActive);
            if (!recoveryWasActive && recoveryIsActive)
                DisableAutoRetainerRenderSuppression();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DPS] Foreground display recovery tick failed.");
            ApplyForegroundDisplayRecoveryBypass(false);
        }
    }

    private void TickStartupAutoApply()
    {
        if (startupAutoApplyCompleted)
            return;

        if (!IsStartupPreloadReady())
            return;

        ApplyConfigurationCore();
        startupAutoApplyCompleted = true;
        Log.Information("[DPS] Startup saved render/crowd effects applied after preload readiness.");
    }

    private void TickStartupWindowPlacementRestore()
    {
        if (IsStartupWindowRestoreFinished())
            return;

        if (!Configuration.WindowPlacementAutoLoadEnabled)
            startupWindowPositionRestoreState = StartupWindowRestoreState.Completed;

        if (!Configuration.WindowSizeAutoLoadEnabled)
            startupWindowSizeRestoreState = StartupWindowRestoreState.Completed;

        if (IsStartupWindowRestoreFinished())
        {
            const string skipStatus = "Client load restore skipped: saved window position and size auto-load are disabled.";
            WindowPlacementService.SetStatus(skipStatus);
            Log.Information("[DPS] Game window startup restore via client load: {Status}", skipStatus);
            return;
        }

        var placement = Configuration.WindowPlacement;
        if (placement == null)
        {
            if (Configuration.WindowPlacementAutoLoadEnabled)
                startupWindowPositionRestoreState = StartupWindowRestoreState.Failed;

            if (Configuration.WindowSizeAutoLoadEnabled)
                startupWindowSizeRestoreState = StartupWindowRestoreState.Completed;

            const string noSavedStatus = "Auto-load enabled but no saved game window placement/size exists.";
            WindowPlacementService.SetStatus(noSavedStatus);
            Log.Information("[DPS] Game window startup restore via client load: {Status}", noSavedStatus);
            return;
        }

        var restoreStatuses = new List<string>();
        if (Configuration.WindowSizeAutoLoadEnabled
            && startupWindowSizeRestoreState == StartupWindowRestoreState.Pending
            && !HasSavedWindowSize(placement)
            && startupWindowPositionRestoreState != StartupWindowRestoreState.Pending)
        {
            startupWindowSizeRestoreState = StartupWindowRestoreState.Completed;
            restoreStatuses.Add("Saved game window size is unavailable; size auto-load skipped.");
        }

        var now = DateTime.UtcNow;
        TryCompleteStartupWindowSizeRetryCap(now, restoreStatuses);

        if (!IsStartupWindowRestoreFinished() && !IsStartupPreloadReady())
            return;

        if (!IsStartupWindowRestoreFinished() && !WindowPlacementService.TryResolveWindowHandle(out _, out _))
            return;

        if (Configuration.WindowPlacementAutoLoadEnabled
            && startupWindowPositionRestoreState == StartupWindowRestoreState.Pending)
        {
            var restored = WindowPlacementService.TryRestorePosition(placement, out var positionStatus);
            startupWindowPositionRestoreState = restored
                ? StartupWindowRestoreState.Completed
                : StartupWindowRestoreState.Failed;
            restoreStatuses.Add(positionStatus);
        }

        if (Configuration.WindowSizeAutoLoadEnabled
            && startupWindowSizeRestoreState == StartupWindowRestoreState.Pending
            && !HasSavedWindowSize(placement))
        {
            startupWindowSizeRestoreState = StartupWindowRestoreState.Completed;
            restoreStatuses.Add("Saved game window size is unavailable; size auto-load skipped.");
        }

        if (Configuration.WindowSizeAutoLoadEnabled
            && startupWindowSizeRestoreState == StartupWindowRestoreState.Pending)
        {
            TickStartupWindowSizeRestore(placement, now, restoreStatuses);
        }

        if (restoreStatuses.Count == 0)
            return;

        var status = $"Client load restore: {string.Join(" ", restoreStatuses)}";
        WindowPlacementService.SetStatus(status);
        Log.Information("[DPS] Game window startup restore via client load: {Status}", status);
    }

    private bool IsStartupWindowRestoreFinished()
        => startupWindowPositionRestoreState != StartupWindowRestoreState.Pending
        && startupWindowSizeRestoreState != StartupWindowRestoreState.Pending;

    private void TickStartupWindowSizeRestore(SavedWindowPlacement placement, DateTime now, List<string> restoreStatuses)
    {
        if (startupWindowSizeRestoreStartedUtc == null)
            startupWindowSizeRestoreStartedUtc = now;

        TryCompleteStartupWindowSizeRetryCap(now, restoreStatuses);
        if (startupWindowSizeRestoreState != StartupWindowRestoreState.Pending)
            return;

        if (now < nextStartupWindowSizeRestoreAttemptUtc)
            return;

        if (WindowPlacementService.TryRestoreSizeWithReadback(placement, out var sizeStatus))
        {
            startupWindowSizeRestoreState = StartupWindowRestoreState.Completed;
            startupWindowSizeRestoreLastFailure = string.Empty;
            restoreStatuses.Add(sizeStatus);
            return;
        }

        startupWindowSizeRestoreFailedAttempts++;
        startupWindowSizeRestoreLastFailure = sizeStatus;

        var retryDelay = GetStartupWindowSizeRestoreRetryDelay(startupWindowSizeRestoreFailedAttempts);
        var retryUtc = now + retryDelay;
        var capUtc = startupWindowSizeRestoreStartedUtc.Value + StartupWindowSizeRestoreRetryCap;
        if (retryUtc <= capUtc)
        {
            nextStartupWindowSizeRestoreAttemptUtc = retryUtc;
            restoreStatuses.Add($"{sizeStatus} Retrying saved size in {FormatDuration(retryDelay)}.");
            return;
        }

        nextStartupWindowSizeRestoreAttemptUtc = capUtc;
        restoreStatuses.Add($"{sizeStatus} No further size retry is scheduled; retry cap will be reached in {FormatDuration(capUtc - now)}.");
    }

    private void TryCompleteStartupWindowSizeRetryCap(DateTime now, List<string> restoreStatuses)
    {
        if (startupWindowSizeRestoreState != StartupWindowRestoreState.Pending || startupWindowSizeRestoreStartedUtc == null)
            return;

        if (now - startupWindowSizeRestoreStartedUtc.Value < StartupWindowSizeRestoreRetryCap)
            return;

        startupWindowSizeRestoreState = StartupWindowRestoreState.Failed;
        var lastFailure = string.IsNullOrWhiteSpace(startupWindowSizeRestoreLastFailure)
            ? "no size attempt completed"
            : startupWindowSizeRestoreLastFailure;
        restoreStatuses.Add($"Saved game window size restore failed after {FormatDuration(StartupWindowSizeRestoreRetryCap)}; retry cap reached. Last result: {lastFailure}");
    }

    private static TimeSpan GetStartupWindowSizeRestoreRetryDelay(int failedAttempts)
    {
        var index = Math.Clamp(failedAttempts - 1, 0, StartupWindowSizeRestoreRetryDelays.Length - 1);
        return StartupWindowSizeRestoreRetryDelays[index];
    }

    private static bool HasSavedWindowSize(SavedWindowPlacement placement)
        => placement.Width > 0 && placement.Height > 0;

    private unsafe bool IsStartupPreloadReady()
    {
        try
        {
            return IsTitleMenuPreloadReady() || IsInWorldPreloadReady();
        }
        catch (Exception ex)
        {
            var now = DateTime.UtcNow;
            if (now >= nextStartupPreloadWarningUtc)
            {
                nextStartupPreloadWarningUtc = now.AddSeconds(5);
                Log.Warning(ex, "[DPS] Startup preload readiness check failed.");
            }

            return false;
        }
    }

    private unsafe bool IsTitleMenuPreloadReady()
    {
        if (ClientState.IsLoggedIn || Condition.Any())
            return false;

        if (!TryGetAddon("_TitleMenu", out var title) || !IsAddonReady(title))
            return false;

        var readyNode = title->GetNodeById(7);
        var fadeNode = title->GetNodeById(3);

        return readyNode != null
            && readyNode->IsVisible()
            && fadeNode != null
            && fadeNode->Color.A == 0xFF
            && !TryGetAddon("TitleDCWorldMap", out _)
            && !TryGetAddon("TitleConnect", out _);
    }

    private bool IsInWorldPreloadReady()
    {
        var localPlayer = ObjectTable.LocalPlayer;
        return ClientState.IsLoggedIn
            && localPlayer != null
            && localPlayer.IsTargetable
            && PlayerState.ContentId != 0
            && !HasLoadingOrOccupiedConditions();
    }

    private static bool HasLoadingOrOccupiedConditions()
        => Condition.Any(
            ConditionFlag.BetweenAreas,
            ConditionFlag.BetweenAreas51,
            ConditionFlag.LoggingOut,
            ConditionFlag.Occupied,
            ConditionFlag.Occupied30,
            ConditionFlag.Occupied33,
            ConditionFlag.Occupied38,
            ConditionFlag.Occupied39,
            ConditionFlag.OccupiedInCutSceneEvent,
            ConditionFlag.OccupiedInEvent,
            ConditionFlag.OccupiedInQuestEvent,
            ConditionFlag.OccupiedSummoningBell,
            ConditionFlag.WatchingCutscene,
            ConditionFlag.WatchingCutscene78);

    private static unsafe bool TryGetAddon(string name, out AtkUnitBase* addon)
    {
        var pointer = GameGui.GetAddonByName(name, 1);
        addon = pointer.IsNull ? null : (AtkUnitBase*)pointer.Address;
        return addon != null;
    }

    private static unsafe bool IsAddonReady(AtkUnitBase* addon)
        => addon != null && addon->IsVisible && addon->IsReady;

    private void ReportFrameworkHitch(double elapsedMs, string slowestSection, double slowestMs)
    {
        lastFrameworkSlowUpdateMs = elapsedMs;
        lastFrameworkSlowSection = slowestSection;
        if (elapsedMs < 100d)
            return;

        var now = DateTime.UtcNow;
        if (now < nextFrameworkHitchLogUtc)
            return;

        nextFrameworkHitchLogUtc = now.AddSeconds(5);
        var transition = Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51];
        Log.Warning(
            "[DPS][HITCH] framework update slow elapsedMs={ElapsedMs:0.0}; slowSection={SlowSection}; slowSectionMs={SlowSectionMs:0.0}; transition={Transition}; mode=bg:{BackgroundEnabled}/fg:{ForegroundEnabled}:{ForegroundMode}; activeGate={ActiveGate}; hooksActive={HooksActive}; lastHookMaxMs={HookMaxMs:0.0}.",
            elapsedMs,
            slowestSection,
            slowestMs,
            transition,
            Configuration.BackgroundNoRenderEnabled,
            Configuration.ForegroundNoRenderEnabled,
            Configuration.ForegroundNoRenderMode,
            BackgroundRenderGateService.ActiveGateMode,
            BackgroundRenderGateService.HooksActive,
            BackgroundRenderGateService.MaxRenderHookDelayMs);
    }

    private void TickHotkeys()
    {
        var inputCaptured = IsKeyboardInputCaptured();
        TickHotkey(Configuration.ForegroundToggleHotkey, ref foregroundHotkeyDown, ToggleForegroundNoRenderHotkey, inputCaptured);
        TickHotkey(Configuration.BackgroundToggleHotkey, ref backgroundHotkeyDown, ToggleBackgroundNoRenderHotkey, inputCaptured);
        TickHotkey(Configuration.CrowdToggleHotkey, ref crowdHotkeyDown, ToggleCrowdSuppressionHotkey, inputCaptured);
        TickHotkey(Configuration.AllOffHotkey, ref allOffHotkeyDown, () => AllOff("all off hotkey"), inputCaptured);
        TickHotkey(Configuration.WindowPlacementAndSizeLoadHotkey, ref windowPlacementAndSizeLoadHotkeyDown,
            () => LoadSavedWindowPlacementAndSize("window + size load hotkey"), inputCaptured);
        TickHotkey(Configuration.RecoverPluginPositionsHotkey, ref recoverPluginPositionsHotkeyDown,
            () => Interlocked.Exchange(ref pluginPositionRequest, (int)PluginPositionRequest.Recover), inputCaptured);
        TickHotkey(Configuration.BorderlessFullscreenHotkey, ref borderlessFullscreenHotkeyDown, EnterBorderlessFullscreen, inputCaptured);
        TickHotkey(Configuration.FreeNativeWindowHotkey, ref freeNativeWindowHotkeyDown, FreeNativeWindows.Toggle, inputCaptured);
        TickHotkey(Configuration.ResolutionToggleHotkey, ref resolutionToggleHotkeyDown, ResolutionScalingService.Toggle, inputCaptured);
        var trims = Configuration.RenderTrim;
        TickHotkey(trims.MasterHotkey, ref renderTrimMasterHotkeyDown, () => RenderTrimService.SetMaster(!RenderTrimService.MasterRequested), inputCaptured);
        TickHotkey(trims.RevertAllHotkey, ref renderTrimRevertHotkeyDown, () => RenderTrimService.RevertAll(), inputCaptured);
        for (var index = 0; index < Services.RenderTrimService.Controls.Count; index++)
            TickHotkey(trims.GetHotkey(Services.RenderTrimService.Controls[index].Option), ref renderTrimHotkeyDown[index], renderTrimHotkeyActions[index], inputCaptured);
    }

    private void EnterBorderlessFullscreen()
    {
        if (WindowPlacementService.IsBorderlessFullscreen)
            return;

        // ScreenMode 0 is the game's windowed mode. DPS changes only the window frame.
        if (!GameConfig.TryGet(SystemConfigOption.ScreenMode, out uint screenMode) || screenMode != 0)
        {
            WindowPlacementService.SetStatus("Set FFXIV to Windowed to use the borderless fullscreen hotkey.");
            return;
        }

        var entered = WindowPlacementService.TryEnterBorderlessFullscreen(out var status);
        WindowPlacementService.SetStatus(status);
        if (!entered)
            Log.Warning("[DPS] Could not enter borderless fullscreen: {Status}", status);
    }

    private void TickHotkey(HotkeyBinding binding, ref bool wasDown, Action action, bool inputCaptured)
    {
        if (!IsUsableHotkey(binding))
        {
            wasDown = false;
            return;
        }

        var isDown = IsHotkeyDown(binding);
        if (inputCaptured)
        {
            wasDown = isDown;
            return;
        }

        if (isDown && !wasDown)
            action();

        wasDown = isDown;
    }

    private bool IsKeyboardInputCaptured()
    {
        if (mainWindow.IsCapturingHotkey)
            return true;

        try
        {
            var io = ImGui.GetIO();
            return io.WantCaptureKeyboard || io.WantTextInput;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUsableHotkey(HotkeyBinding binding)
        => binding.Enabled
        && binding.KeyCode != 0
        && !IsModifierKey(binding.KeyCode)
        && KeyState.IsVirtualKeyValid(binding.KeyCode);

    private static bool IsHotkeyDown(HotkeyBinding binding)
        => IsVirtualKeyPressed(binding.KeyCode)
        && binding.Ctrl == IsCtrlDown()
        && binding.Alt == IsAltDown()
        && binding.Shift == IsShiftDown();

    internal static bool IsVirtualKeyPressed(int keyCode)
        => KeyState.IsVirtualKeyValid(keyCode) && KeyState[keyCode];

    internal static bool IsModifierKey(int keyCode)
        => keyCode == (int)VirtualKey.SHIFT
        || keyCode == (int)VirtualKey.LSHIFT
        || keyCode == (int)VirtualKey.RSHIFT
        || keyCode == (int)VirtualKey.CONTROL
        || keyCode == (int)VirtualKey.LCONTROL
        || keyCode == (int)VirtualKey.RCONTROL
        || keyCode == (int)VirtualKey.MENU
        || keyCode == (int)VirtualKey.LMENU
        || keyCode == (int)VirtualKey.RMENU
        || keyCode == (int)VirtualKey.LWIN
        || keyCode == (int)VirtualKey.RWIN;

    internal static bool IsCtrlDown()
        => IsVirtualKeyPressed((int)VirtualKey.CONTROL)
        || IsVirtualKeyPressed((int)VirtualKey.LCONTROL)
        || IsVirtualKeyPressed((int)VirtualKey.RCONTROL);

    internal static bool IsAltDown()
        => IsVirtualKeyPressed((int)VirtualKey.MENU)
        || IsVirtualKeyPressed((int)VirtualKey.LMENU)
        || IsVirtualKeyPressed((int)VirtualKey.RMENU);

    internal static bool IsShiftDown()
        => IsVirtualKeyPressed((int)VirtualKey.SHIFT)
        || IsVirtualKeyPressed((int)VirtualKey.LSHIFT)
        || IsVirtualKeyPressed((int)VirtualKey.RSHIFT);

    private void TickBackgroundRecoveryLoop()
    {
        RefreshBackgroundRecoveryStatus();
        if (!Configuration.BackgroundRecoveryLoopEnabled
            || !Configuration.PluginEnabled || !Configuration.BackgroundNoRenderEnabled)
            return;

        var now = DateTime.UtcNow;
        if (backgroundRecoveryResumeUtc is { } resumeUtc)
        {
            if (now >= resumeUtc)
            {
                FinishBackgroundRecoveryPulse();
            }
            else
            {
                BackgroundRecoveryStatus = $"Automatic recovery pulse active for another {FormatDuration(resumeUtc - now)}.";
            }

            return;
        }

        if (nextBackgroundRecoveryUtc is { } recoveryUtc && now >= recoveryUtc)
        {
            if (BackgroundRenderGateService.IsBackgroundNoRenderActive)
            {
                StartBackgroundRecoveryPulse();
            }
            else
            {
                BackgroundRecoveryStatus = "Automatic recovery pulse is due and will run on the next active background no-render cycle.";
            }

            return;
        }

    }

    private void StartBackgroundRecoveryPulse()
    {
        var pulseSeconds = Math.Clamp(Configuration.BackgroundRecoveryPulseSeconds, 1, 30);
        backgroundRecoveryResumeUtc = DateTime.UtcNow.AddSeconds(pulseSeconds);
        nextBackgroundRecoveryUtc = null;
        BackgroundRenderGateService.SetBackgroundRecoveryBypass(true);
        BackgroundRecoveryStatus = $"Automatic recovery pulse active for {pulseSeconds}s.";
        Log.Information("[DPS] Automatic background recovery pulse started for {PulseSeconds}s.", pulseSeconds);
    }

    private void FinishBackgroundRecoveryPulse()
    {
        backgroundRecoveryResumeUtc = null;
        BackgroundRenderGateService.SetBackgroundRecoveryBypass(false);
        ScheduleNextBackgroundRecovery();
        Log.Information("[DPS] Automatic background recovery pulse ended; background no-render re-armed.");
    }

    private void CancelBackgroundRecovery(string source)
    {
        if (nextBackgroundRecoveryUtc == null && backgroundRecoveryResumeUtc == null && !Configuration.BackgroundRecoveryLoopEnabled)
            return;

        if (backgroundRecoveryResumeUtc != null || nextBackgroundRecoveryUtc != null)
            Log.Information("[DPS] Automatic background recovery pulse cancelled via {Source}.", source);

        ResetBackgroundRecoveryState("Automatic recovery pulse cancelled.");
    }

    private void RefreshBackgroundRecoveryStatus()
    {
        if (!Configuration.BackgroundRecoveryLoopEnabled)
        {
            ResetBackgroundRecoveryState("Automatic recovery pulse disabled.");
            return;
        }

        if (!Configuration.BackgroundNoRenderEnabled)
        {
            ResetBackgroundRecoveryState("Automatic recovery pulse waiting for background no-render.");
            return;
        }

        if (!Configuration.PluginEnabled)
        {
            ResetBackgroundRecoveryState("Automatic recovery pulse waiting for plugin enable.");
            return;
        }

        if (backgroundRecoveryResumeUtc != null)
            return;

        if (nextBackgroundRecoveryUtc == null)
        {
            ScheduleNextBackgroundRecovery();
            return;
        }

        BackgroundRecoveryStatus = $"Automatic recovery pulse queued in {FormatDuration(nextBackgroundRecoveryUtc.Value - DateTime.UtcNow)}.";
    }

    private void ResetBackgroundRecoveryState(string status)
    {
        nextBackgroundRecoveryUtc = null;
        backgroundRecoveryResumeUtc = null;
        BackgroundRenderGateService.SetBackgroundRecoveryBypass(false);
        BackgroundRecoveryStatus = status;
    }

    private void ScheduleNextBackgroundRecovery()
    {
        var minMinutes = Math.Clamp(Configuration.BackgroundRecoveryMinMinutes, 1, 120);
        var maxMinutes = Math.Clamp(Configuration.BackgroundRecoveryMaxMinutes, minMinutes, 120);
        var nextMinutes = backgroundRecoveryRandom.Next(minMinutes, maxMinutes + 1);
        nextBackgroundRecoveryUtc = DateTime.UtcNow.AddMinutes(nextMinutes);
        BackgroundRecoveryStatus = $"Automatic recovery pulse queued in about {nextMinutes}m.";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return "0s";

        if (duration.TotalMinutes >= 1d)
            return $"{Math.Ceiling(duration.TotalMinutes):0}m";

        return $"{Math.Ceiling(duration.TotalSeconds):0}s";
    }

    private enum StartupWindowRestoreState
    {
        Pending,
        Completed,
        Failed,
    }
}
