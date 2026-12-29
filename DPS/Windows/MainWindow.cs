using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using AethertekUI;
using AethertekUI.Dalamud;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Windowing;
using DPS.Services;

namespace DPS.Windows;

public sealed class MainWindow : Window
{
    private enum PendingPlacement
    {
        None,
        TopLeft,
        Random,
    }

    private enum HotkeyTarget
    {
        Foreground,
        Background,
        Crowd,
        AllOff,
        WindowPlacementAndSizeLoad,
        RecoverPluginPositions,
        BorderlessFullscreen,
        FreeNativeWindow,
        Resolution,
        RenderTrimMaster,
        RenderTrimMainView,
        RenderTrimPostEffects,
        RenderTrimCharacterAnimations,
        RenderTrimModelRenderer,
        RenderTrimHumanRenderer,
        RenderTrimCharacterBase,
        RenderTrimCharacterMaterials,
        RenderTrimVfxObjects,
        RenderTrimTerrain,
        RenderTrimWater,
        RenderTrimLights,
        RenderTrimGeometry,
        RenderTrimCameraMatrices,
        RenderTrimWorkingSet,
        RenderTrimRevertAll,
    }

    private enum WindowPositionSetupStage
    {
        DetectWindow,
        EditPosition,
        AwaitReadback,
        ReviewPosition,
    }

    private const string AllOffHotkeySetupPopup = "All Off Hotkey Setup##DpsAllOffHotkeySetup";
    private const string WindowPositionSetupPopup = "Window Position Setup##DpsWindowPositionSetup";

    private readonly Plugin plugin;
    private readonly MaterialWindowMotion titlebarMotion = new();
    private PendingPlacement pendingPlacement;
    private HotkeyTarget? hotkeyCaptureTarget;
    private int capturedKeyAwaitingRelease;
    private bool selectHotkeysTab;
    private bool showAdvancedOptions;
    private bool allOffHotkeySetupOpen;
    private bool allOffHotkeySetupRequested;
    private bool allOffHotkeySetupListening;
    private readonly HotkeyBinding allOffHotkeySetupDraft = new();
    private bool windowPositionSetupOpen;
    private bool windowPositionSetupRequested;
    private WindowPositionSetupStage windowPositionSetupStage;
    private WindowPlacementSnapshot? windowPositionSetupOriginal;
    private WindowPlacementSnapshot? windowPositionSetupCurrent;
    private int windowPositionSetupDraftX;
    private int windowPositionSetupDraftY;
    private bool windowPositionSetupAutoLoad;
    private bool savedMonitorDeviceNameEditing;
    private string savedMonitorDeviceNameDraft = string.Empty;

    public bool IsCapturingHotkey
    {
        get
        {
            if (capturedKeyAwaitingRelease != 0 && !Plugin.IsVirtualKeyPressed(capturedKeyAwaitingRelease))
                capturedKeyAwaitingRelease = 0;
            return hotkeyCaptureTarget != null || allOffHotkeySetupOpen || capturedKeyAwaitingRelease != 0;
        }
    }

    public MainWindow(Plugin plugin)
        : base($"{PluginInfo.DisplayName}##DPSMain")
    {
        this.plugin = plugin;
        Flags |= ImGuiWindowFlags.HorizontalScrollbar;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560f, 390f),
            MaximumSize = new Vector2(2280f, 1800f),
        };
        Size = new Vector2(760f, 640f);
        SizeCondition = ImGuiCond.FirstUseEver;
        plugin.Appearance.Register(this);
    }

    public void QueueTopLeftPlacement()
    {
        pendingPlacement = PendingPlacement.TopLeft;
        IsOpen = true;
    }

    public void QueueRandomPlacement()
    {
        pendingPlacement = PendingPlacement.Random;
        IsOpen = true;
    }

    public void OpenHotkeysTab()
    {
        selectHotkeysTab = true;
        IsOpen = true;
    }

    internal void CancelCrowdHotkeyCapture()
    {
        if (hotkeyCaptureTarget == HotkeyTarget.Crowd)
            hotkeyCaptureTarget = null;
    }

    public override void PreDraw() => titlebarMotion.Prepare(this, reducedMotion: true, roundedCorners: false);

    public override void PostDraw() => titlebarMotion.Restore(this);

    public override void Draw()
    {
        titlebarMotion.DrawChrome();
        ApplyPendingPlacement();
        DrawTopBar();

        if (ImGui.BeginTabBar("##DpsMainTabs", ImGuiTabBarFlags.FittingPolicyScroll))
        {
            if (UiGui.BeginTabItem("Render"))
            {
                DrawRenderTab();
                ImGui.EndTabItem();
            }

            if (plugin.DebugModeEnabled && UiGui.BeginTabItem("Crowd"))
            {
                DrawCrowdTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("RenderTrim"))
            {
                DrawRenderTrimTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("Resolution"))
            {
                DrawResolutionTab();
                ImGui.EndTabItem();
            }

            var hotkeyTabFlags = selectHotkeysTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (UiGui.BeginTabItem("Hotkeys", hotkeyTabFlags))
            {
                selectHotkeysTab = false;
                DrawHotkeysTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("DTR"))
            {
                DrawDtrTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("Window XY"))
            {
                DrawWindowPlacementTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("FNW"))
            {
                DrawFreeNativeWindowTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("Diagnostics"))
            {
                DrawDiagnosticsTab();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("Appearance"))
            {
                plugin.Appearance.DrawSettings();
                ImGui.EndTabItem();
            }

            if (UiGui.BeginTabItem("About"))
            {
                DrawAboutTab();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        DrawAllOffHotkeySetupWizard();
        DrawWindowPositionSetupWizard();
    }

    private void ApplyPendingPlacement()
    {
        if (pendingPlacement == PendingPlacement.None)
            return;

        if (pendingPlacement == PendingPlacement.TopLeft)
        {
            ImGui.SetWindowPos(new Vector2(1f, 1f));
            pendingPlacement = PendingPlacement.None;
            return;
        }

        var viewport = ImGui.GetMainViewport();
        var size = ImGui.GetWindowSize();
        var maxX = Math.Max(viewport.WorkPos.X, viewport.WorkPos.X + viewport.WorkSize.X - size.X);
        var maxY = Math.Max(viewport.WorkPos.Y, viewport.WorkPos.Y + viewport.WorkSize.Y - size.Y);
        var x = viewport.WorkPos.X + (float)(Random.Shared.NextDouble() * Math.Max(1f, maxX - viewport.WorkPos.X));
        var y = viewport.WorkPos.Y + (float)(Random.Shared.NextDouble() * Math.Max(1f, maxY - viewport.WorkPos.Y));
        ImGui.SetWindowPos(new Vector2(x, y));
        pendingPlacement = PendingPlacement.None;
    }

    private void DrawTopBar()
    {
        var cfg = plugin.Configuration;
        using var actions = UiText.Font(UiFontRole.Action);
        ImGui.PushStyleColor(ImGuiCol.Button, cfg.PluginEnabled ? new Vector4(.48f, .12f, .24f, 1) : MaterialTheme.Current.Colors.PrimaryContainer);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, cfg.PluginEnabled ? new Vector4(.59f, .15f, .29f, 1) : MaterialTheme.Current.Colors.Primary);
        if (UiHelpers.CompactButton(
                cfg.PluginEnabled ? "Stop" : "Run",
                58f,
                cfg.PluginEnabled ? "Stop DPS and restore visibility." : "Start DPS controls."))
        {
            plugin.SetPluginEnabled(!cfg.PluginEnabled, "main window top bar", showAllOnDisable: cfg.PluginEnabled);
        }
        ImGui.PopStyleColor(2);

        ButtonFlow("All Off", 70);
        if (UiHelpers.CompactButton("All Off", 70f, "Disable foreground, background, and crowd suppression."))
            plugin.AllOff("main window top bar");
        ButtonFlow("Restore FG", 92);
        if (UiHelpers.CompactButton("Restore FG", 92f, "Restore foreground rendering."))
            plugin.DisableForegroundNoRender("main window top bar");
        ButtonFlow("Restore BG", 92);
        if (UiHelpers.CompactButton("Restore BG", 92f, "Restore background rendering."))
            plugin.DisableBackgroundNoRender("main window top bar");
        ButtonFlow("Show All", 86);
        if (UiHelpers.CompactButton("Show All", 86f, "Disable DPS and restore all hidden visuals."))
            plugin.SetPluginEnabled(false, "main window top bar show all", showAllOnDisable: true);
        ButtonFlow(cfg.DtrBarEnabled ? "DTR On" : "DTR Off", 72);
        if (UiHelpers.CompactButton(cfg.DtrBarEnabled ? "DTR On" : "DTR Off", 72f, "Toggle the DPS DTR bar entry."))
        {
            cfg.DtrBarEnabled = !cfg.DtrBarEnabled;
            cfg.Save();
            plugin.UpdateDtrBar();
        }
        ButtonFlow("Hotkeys", 76);
        if (UiHelpers.CompactButton("Hotkeys", 76f, "Open hotkey bindings."))
            OpenHotkeysTab();
        ButtonFlow("Advanced", 86);
        if (UiHelpers.CompactButton("Advanced", 86f, "Open automatic rendering exceptions, recovery, and throttle controls."))
            plugin.OpenAdvancedUi();
        using (UiText.Font(UiFontRole.Body))
        {
            DpsPresentation.Panel(() =>
            {
                UiHelpers.StatusPill("Plugin", cfg.PluginEnabled,filled:false);
                UiHelpers.SameLineIfFits(132);
                UiHelpers.ForegroundRenderStatus(plugin, includeIntent: false,filled:false);
                UiHelpers.SameLineIfFits(150);
                UiHelpers.StatusPill("BG",cfg.BackgroundNoRenderEnabled
                    ? plugin.BackgroundRenderGateService.IsBackgroundNoRenderActive ? "ACTIVE" : "ARMED" : "OFF",
                    cfg.BackgroundNoRenderEnabled ? plugin.BackgroundRenderGateService.IsBackgroundNoRenderActive ? UiHelpers.Good : UiHelpers.Warn : UiHelpers.Muted,filled:false);
                if (plugin.DebugModeEnabled)
                {
                    UiHelpers.SameLineIfFits(130);
                    UiHelpers.StatusPill("Crowd", plugin.CrowdSuppressionEnabled, filled: false);
                }
            }, ImGui.GetID(""),inset:new Vector2(12,4));
        }
    }

    private static void ButtonFlow(string label, float minimumWidth)
    {
        var s = MaterialTheme.Metrics.Scale;
        var required = Math.Max(minimumWidth * s, ImGui.CalcTextSize(UiText.T(label)).X + 44 * s);
        var right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + required <= right) ImGui.SameLine();
    }

    private void DrawRenderTab()
    {
        var cfg = plugin.Configuration;

        var originalIdRoot = ImGui.GetID("");
        var longest= new[] { "Enable foreground no-render", "Enable background no-render", "De-render with frozen frame",
            "De-render with black screen", "Only while minimized/iconic", "Clean disable restores plugin state" }
            .Max(label=>ImGui.CalcTextSize(UiText.T(label)).X);
        var panelMinimum=longest+ImGui.GetFrameHeight()+ImGui.GetStyle().ItemInnerSpacing.X+(cfg.UiCompact?28:40)*MaterialTheme.Metrics.Scale;
        var twoColumns = ImGui.GetContentRegionAvail().X >= Math.Max(820*MaterialTheme.Metrics.Scale,2*panelMinimum+ImGui.GetStyle().CellPadding.X*4);
        if (ImGui.BeginTable("##DpsRenderLayout", twoColumns ? 2 : 1, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings))
        {
            ImGui.TableSetupColumn("Foreground", ImGuiTableColumnFlags.WidthStretch);
            if (twoColumns) ImGui.TableSetupColumn("Background", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableNextColumn();
            DpsPresentation.Panel(() =>
            {
                using (UiText.Font(UiFontRole.PluginName)) UiGui.Text("Foreground");
                UiGui.TextColored(MaterialTheme.Current.Colors.OnSurfaceVariant, "No-render while the game window is in focus.");
                UiHelpers.HotkeyStatus("Hotkey", cfg.ForegroundToggleHotkey);
                UiHelpers.ForegroundRenderOffCheckbox(plugin, "main render tab");
                DrawForegroundNoRenderModeSelector();
                UiHelpers.ForegroundRenderStatus(plugin,filled:false);
                UiHelpers.StatusHeading();
                UiHelpers.StatusCell(plugin.ForegroundRenderControlService.Status,
                    plugin.ForegroundRenderControlService.RenderDisabledByDps?UiHelpers.Warn:UiHelpers.Good);

                if (cfg.BackgroundNoRenderEnabled && cfg.ForegroundNoRenderEnabled)
                    UiHelpers.WarningStrip("Mutual exclusion failed: both render modes are enabled.", danger: true);
                else
                    UiHelpers.StatusPill("Mutual exclusion", "OK", UiHelpers.Good);
            }, originalIdRoot);

            ImGui.TableNextColumn();
            DpsPresentation.Panel(() =>
            {
                using (UiText.Font(UiFontRole.PluginName)) UiGui.Text("Background");
                UiGui.TextColored(MaterialTheme.Current.Colors.OnSurfaceVariant, "No-render while the game window is unfocused.");
                UiHelpers.HotkeyStatus("Hotkey", cfg.BackgroundToggleHotkey);
                var backgroundEnabled = cfg.BackgroundNoRenderEnabled;
                if (UiGui.Checkbox("Background no-render", ref backgroundEnabled, "Enable background no-render"))
                {
                    if (backgroundEnabled)
                        plugin.ArmBackgroundNoRender("main render tab");
                    else
                        plugin.DisableBackgroundNoRender("main render tab");
                }

                var onlyWhenMinimized = cfg.BackgroundNoRenderOnlyWhenMinimized;
                if (UiGui.Checkbox("Only while minimized/iconic", ref onlyWhenMinimized))
                {
                    cfg.BackgroundNoRenderOnlyWhenMinimized = onlyWhenMinimized;
                    SaveAndApply();
                }

                var cleanDisable = cfg.CleanDisableExperimentalRenderHack;
                if (UiGui.Checkbox("Clean disable restores plugin state", ref cleanDisable))
                {
                    cfg.CleanDisableExperimentalRenderHack = cleanDisable;
                    SaveAndApply();
                }

                UiHelpers.StatusHeading();
                UiHelpers.StatusPill("Hook", plugin.BackgroundRenderGateService.HooksActive, "READY", "IDLE");
                UiHelpers.StatusPill("Gate",plugin.BackgroundRenderGateService.IsBackgroundNoRenderActive?"ACTIVE":"WAIT",
                    plugin.BackgroundRenderGateService.IsBackgroundNoRenderActive?UiHelpers.Good:UiHelpers.Warn);
                UiHelpers.StatusPill("Transition", !plugin.BackgroundRenderGateService.TransitionBypassActive, "NORMAL", "BYPASS");
                UiHelpers.Wrapped(plugin.BackgroundRenderGateService.Status);
            }, originalIdRoot);
            ImGui.EndTable();
        }

        DpsPresentation.Panel(() =>
        {
            UiGui.TextWrapped("Do not enable foreground and background no-render simultaneously.");
            DrawToggle("Continuously enforce black-screen mode", cfg.ContinuousBlackScreenEnforcementEnabled,
                value => cfg.ContinuousBlackScreenEnforcementEnabled = value);
            ImGui.PushStyleColor(ImGuiCol.Text, UiHelpers.Warn);
            UiHelpers.Wrapped("Running many clients or low on system resources? If you experience crashes or instability, consider disabling continuous enforcement. Rendering may resume automatically when it is off.");
            ImGui.PopStyleColor();
            UiGui.Checkbox("Advanced options", ref showAdvancedOptions);
        }, originalIdRoot);
    }

    private void DrawForegroundNoRenderModeSelector()
    {
        var cfg = plugin.Configuration;
        if (showAdvancedOptions)
        {
            var safeMode = cfg.ForegroundNoRenderMode == ForegroundNoRenderMode.SafeFrozenFrame;
            if (UiGui.RadioButton("De-render with frozen frame", safeMode))
                plugin.SetForegroundNoRenderMode(ForegroundNoRenderMode.SafeFrozenFrame, "main render tab");
            UiHelpers.Tooltip("Uses the render gate path and leaves the last rendered frame visible.");
        }

        var legacyMode = cfg.ForegroundNoRenderMode == ForegroundNoRenderMode.LegacyBlackScreen;
        if (UiGui.RadioButton("De-render with black screen", legacyMode))
            plugin.SetForegroundNoRenderMode(ForegroundNoRenderMode.LegacyBlackScreen, "main render tab");
        UiHelpers.Tooltip("Uses the legacy render-byte path and blanks foreground rendering.");
    }

    private void DrawCrowdTab()
    {
        var cfg = plugin.Configuration;

        UiHelpers.SectionHeader("Visibility");
        var crowdEnabled = plugin.CrowdSuppressionEnabled;
        if (UiGui.Checkbox("Crowd suppression", ref crowdEnabled))
            plugin.SetCrowdSuppressionEnabled(crowdEnabled, "main crowd tab");
        UiHelpers.HotkeyStatus("Hotkey", cfg.CrowdToggleHotkey);
        DrawToggle("Hide players", cfg.HideNonPartyPlayers, value => cfg.HideNonPartyPlayers = value);
        DrawToggle("Hide pets", cfg.HideNonPartyPets, value => cfg.HideNonPartyPets = value);
        DrawToggle("Hide chocobos", cfg.HideNonPartyChocobos, value => cfg.HideNonPartyChocobos = value);
        DrawToggle("Hide minions", cfg.HideNonPartyMinions, value => cfg.HideNonPartyMinions = value);
        DrawToggle("Keep target visible", cfg.KeepCurrentTargetVisible, value => cfg.KeepCurrentTargetVisible = value);

        UiHelpers.SectionHeader("Counts");
        if (ImGui.BeginTable("##DpsCrowdCounts", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawCountRow("Players", plugin.ActorSuppressionService.HiddenPlayers);
            DrawCountRow("Pets", plugin.ActorSuppressionService.HiddenPets);
            DrawCountRow("Chocobos", plugin.ActorSuppressionService.HiddenChocobos);
            DrawCountRow("Minions", plugin.ActorSuppressionService.HiddenMinions);
            ImGui.EndTable();
        }

        UiHelpers.Wrapped(plugin.ActorSuppressionService.Status);
        if (UiHelpers.CompactButton("Show Everything Again", 170f, "Disable DPS and restore all hidden crowd actors."))
            plugin.SetPluginEnabled(false, "crowd tab", showAllOnDisable: true);
    }

    private void DrawResolutionTab()
    {
        var cfg = plugin.Configuration;
        var resolution = plugin.ResolutionScalingService;

        ImGui.BeginDisabled(resolution.Installing);
        if (UiGui.RadioButton("XA Slave (IPC)", cfg.ResolutionProvider == ResolutionProvider.XASlave))
        {
            cfg.ResolutionProvider = ResolutionProvider.XASlave;
            cfg.Save();
        }
        ImGui.SameLine();
        if (UiGui.RadioButton("Custom Resolution (first-party)", cfg.ResolutionProvider == ResolutionProvider.CustomResolution))
        {
            cfg.ResolutionProvider = ResolutionProvider.CustomResolution;
            cfg.Save();
        }
        ImGui.EndDisabled();

        if (!resolution.HasProvider)
        {
            UiHelpers.Wrapped("Choose a resolution plugin above to manage gameplay scaling.");
            return;
        }

        var installed = resolution.FindInstallation();
        UiHelpers.StatusPill(resolution.ProviderName, installed == null ? "NOT INSTALLED" : resolution.Ready ? "READY" : "NOT LOADED / INCOMPATIBLE",
            resolution.Ready ? UiHelpers.Good : UiHelpers.Muted);
        ImGui.BeginDisabled(resolution.Installing);
        if (installed == null)
        {
            var label = cfg.ResolutionProvider == ResolutionProvider.XASlave && !resolution.SlaveRepositoryEnabled()
                ? "Add repo + install XA Slave"
                : $"Install {resolution.ProviderName}";
            if (UiGui.Button(label))
                _ = resolution.InstallAsync();
        }
        else if (!resolution.Ready && UiGui.Button("Open Plugin Installer"))
        {
            Plugin.CommandManager.ProcessCommand("/xlplugins");
        }
        ImGui.EndDisabled();

        if (resolution.Installing)
            UiGui.TextUnformatted("Installing...");
        if (!string.IsNullOrEmpty(resolution.Status))
            UiHelpers.Wrapped(resolution.Status);

        if (cfg.ResolutionProvider == ResolutionProvider.XASlave)
        {
            UiHelpers.SectionHeader("XA Slave gameplay scaling");
            var scale = cfg.ResolutionScale;
            if (UiGui.SliderFloat("Scale", ref scale, 0.01f, 1f, "%.2fx"))
            {
                cfg.ResolutionScale = Math.Clamp(float.IsFinite(scale) ? scale : 0.25f, 0.01f, 1f);
                cfg.Save();
            }
        }
        else
        {
            UiHelpers.SectionHeader("DPS gameplay toggle");
            UiHelpers.Wrapped("Off sets gameplay to 1.0x. On restores your last saved gameplay scale; display settings are preserved.");
            if (!cfg.CustomResolutionDefaultsApplied)
                UiHelpers.Wrapped("The first enable applies the DPS preset: display disabled, gameplay 0.05x, Point upscaling, and native hotkeys unbound. Customize the native settings below afterward.");
        }

        ImGui.BeginDisabled(!resolution.Ready || resolution.Installing);
        if (UiGui.Button(cfg.ResolutionProvider == ResolutionProvider.XASlave ? "Enable / apply scale" : "Enable gameplay scaling"))
            resolution.Apply(true);
        ImGui.SameLine();
        if (UiGui.Button(cfg.ResolutionProvider == ResolutionProvider.XASlave ? "Disable scaling" : "Set gameplay to 1.0x"))
            resolution.Apply(false);
        ImGui.EndDisabled();

        UiHelpers.HotkeyStatus("Toggle hotkey", cfg.ResolutionToggleHotkey);
        if (UiGui.Button("Hotkey settings"))
            OpenHotkeysTab();
        if (cfg.ResolutionProvider == ResolutionProvider.XASlave)
            UiHelpers.Wrapped(UiText.F("XA Slave toggle follows the last successful DPS request this session ({0}). After changing scaling in XA Slave, use these enable/disable buttons to set the toggle state.", resolution.SlaveRequestEnabled ? "enabled" : "disabled"));
        else if (resolution.Ready && !resolution.Installing)
        {
            UiHelpers.SectionHeader("Custom Resolution settings");
            ImGui.PushID("CustomResolutionSettings");
            try
            {
                resolution.DrawCustomSettings();
            }
            finally
            {
                ImGui.PopID();
            }
        }
    }

    private void DrawHotkeysTab()
    {
        ProcessHotkeyCapture();

        UiHelpers.SectionHeader("Guided Setup");
        UiHelpers.Wrapped("Set a safety hotkey that turns every DPS mode off, restores rendering, and shows hidden crowd actors again.");
        if (UiHelpers.CompactButton("Set Up All Off Hotkey", 184f, "Open the guided All Off hotkey setup."))
            OpenAllOffHotkeySetupWizard();

        UiHelpers.SectionHeader("Hotkeys");
        if (ImGui.BeginTable("##DpsHotkeyTable", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Action");
            ImGui.TableSetupColumn("Enable");
            ImGui.TableSetupColumn("Binding");
            ImGui.TableSetupColumn("Set");
            ImGui.TableSetupColumn("Clear");
            UiGui.TableHeadersRow();

            DrawHotkeyRow("Foreground", HotkeyTarget.Foreground, plugin.Configuration.ForegroundToggleHotkey);
            DrawHotkeyRow("Background", HotkeyTarget.Background, plugin.Configuration.BackgroundToggleHotkey);
            if (plugin.DebugModeEnabled)
                DrawHotkeyRow("Crowd", HotkeyTarget.Crowd, plugin.Configuration.CrowdToggleHotkey);
            DrawHotkeyRow("All Off", HotkeyTarget.AllOff, plugin.Configuration.AllOffHotkey);
            DrawHotkeyRow(HotkeyTargetLabel(HotkeyTarget.WindowPlacementAndSizeLoad), HotkeyTarget.WindowPlacementAndSizeLoad, plugin.Configuration.WindowPlacementAndSizeLoadHotkey);
            DrawHotkeyRow("Move All Plugin Windows to (1, 1)", HotkeyTarget.RecoverPluginPositions, plugin.Configuration.RecoverPluginPositionsHotkey);
            DrawHotkeyRow("Borderless Fullscreen", HotkeyTarget.BorderlessFullscreen, plugin.Configuration.BorderlessFullscreenHotkey);
            DrawHotkeyRow("Toggle FNW", HotkeyTarget.FreeNativeWindow, plugin.Configuration.FreeNativeWindowHotkey);
            DrawHotkeyRow("Resolution", HotkeyTarget.Resolution, plugin.Configuration.ResolutionToggleHotkey);

            ImGui.EndTable();
        }

        if (hotkeyCaptureTarget is { } target)
        {
            ImGui.Spacing();
            UiHelpers.StatusPill("Capture", UiText.F("{0} listening", HotkeyTargetLabel(target)), UiHelpers.Info);
        }

        if (UiGui.CollapsingHeader("RenderTrim hotkeys##DpsRenderTrimBindings"))
            DrawRenderTrimHotkeys();
    }

    private void DrawRenderTrimTab()
    {
        ProcessHotkeyCapture();
        var settings = plugin.Configuration.RenderTrim;
        var service = plugin.RenderTrimService;
        UiHelpers.SectionHeader("RenderTrim");
        UiHelpers.Wrapped("Local to this DPS/game process. All new options and hotkeys start off.");
        var master = service.MasterRequested;
        if (UiGui.Checkbox("Enable RenderTrim##DpsRenderTrimMaster", ref master)) service.SetMaster(master);
        UiHelpers.Wrapped("RenderTrim requires the DPS master. Saved selections stay inactive after reload unless startup restoration is enabled.");
        if (UiHelpers.CompactButton("Activate selected trims##DpsRenderTrimApply", 184)) service.ActivateSelected();
        UiHelpers.SameLineIfFits(170);
        if (UiHelpers.CompactButton("Revert all trims##DpsRenderTrimRevert", 170)) service.RevertAll();
        UiHelpers.Wrapped("Revert preserves selections. All Off and Stop clear activation requests and release DPS-owned changes.");

        var restore = settings.RestoreOnStartup;
        if (UiGui.Checkbox("Restore selected trims on startup##DpsRenderTrimStartup", ref restore))
        {
            settings.RestoreOnStartup = restore;
            plugin.Configuration.Save();
        }
        var diagnostics = settings.StartupDiagnostics;
        if (UiGui.Checkbox("Log trim availability on startup##DpsRenderTrimDiagnostics", ref diagnostics))
        {
            settings.StartupDiagnostics = diagnostics;
            plugin.Configuration.Save();
        }
        UiHelpers.SectionHeader("Main-view implementation");
        if (UiGui.RadioButton("BytePatch (instruction)", settings.MainViewMode == RenderTrimMainViewMode.BytePatch))
        {
            settings.MainViewMode = RenderTrimMainViewMode.BytePatch;
            SaveAndApply();
        }
        if (UiGui.RadioButton("DirectFieldWrite (initialization flags)", settings.MainViewMode == RenderTrimMainViewMode.DirectFieldWrite))
        {
            settings.MainViewMode = RenderTrimMainViewMode.DirectFieldWrite;
            SaveAndApply();
        }
        UiHelpers.Wrapped("These controls use separate native operations from DPS's legacy black-screen byte and frozen-frame gate.");
        UiHelpers.Wrapped("Safe, Tradeoff and Risky are upstream labels. CPU, GPU and memory savings are source claims; this client has not been measured.");
        foreach (var control in RenderTrimService.Controls)
        {
            ImGui.PushID(control.Id);
            ImGui.Separator();
            var selected = settings.SelectedOptions.HasFlag(control.Option);
            ImGui.BeginDisabled(!service.CanRequest(control.Option) && !selected);
            if (UiGui.Checkbox(control.Name + "##DpsRenderTrimSelection", ref selected)) service.Select(control.Option, selected);
            ImGui.EndDisabled();
            UiHelpers.Wrapped(control.Description);
            UiGui.TextUnformatted(UiText.F("Upstream label: {0}", UiText.T(control.Risk)));
            UiGui.TextUnformatted(UiText.F("Requested: {0}; actual: {1}", UiText.T(service.IsRequested(control.Option) ? "ON" : "OFF"), UiText.T(service.State(control.Option))));
            UiHelpers.Wrapped(UiText.F("Availability: {0}", UiText.T(service.Availability(control.Option))));
            if (service.Failure(control.Option) is { } failure)
            {
                UiHelpers.Wrapped(UiText.F("Reason: {0}", UiText.T(failure.Reason)));
                if (failure.Detail is { } detail) UiHelpers.Wrapped(UiText.F("Native detail: {0}", detail));
            }
            if (control.Option == RenderTrimOption.WorkingSet)
                UiGui.TextUnformatted(UiText.F("Last eviction: {0}", UiText.Date(service.LastWorkingSetEviction)));
            ImGui.PopID();
        }
        if (UiGui.CollapsingHeader("RenderTrim hotkeys##DpsRenderTrimBindings")) DrawRenderTrimHotkeys();
        DrawRenderTrimCredits();
    }

    private void DrawRenderTrimHotkeys()
    {
        var targets = Enum.GetValues<HotkeyTarget>().Where(target => (int)target >= (int)HotkeyTarget.RenderTrimMaster).ToArray();
        var scale = MaterialTheme.Metrics.Scale;
        var actionWidth = targets.Max(target => ImGui.CalcTextSize(UiText.T(HotkeyTargetLabel(target))).X) + 24 * scale;
        var height = Math.Min(500 * scale, Math.Max(180 * scale, ImGui.GetContentRegionAvail().Y - 60 * scale));
        if (!ImGui.BeginTable("##DpsRenderTrimHotkeyTable", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg |
                ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit, new(0, height), actionWidth + 380 * scale)) return;
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, actionWidth);
        ImGui.TableSetupColumn("Enable", ImGuiTableColumnFlags.WidthFixed, 70 * scale);
        ImGui.TableSetupColumn("Binding", ImGuiTableColumnFlags.WidthFixed, 150 * scale);
        ImGui.TableSetupColumn("Set", ImGuiTableColumnFlags.WidthFixed, 70 * scale);
        ImGui.TableSetupColumn("Clear", ImGuiTableColumnFlags.WidthFixed, 90 * scale);
        UiGui.TableHeadersRow();
        foreach (var target in targets) DrawHotkeyRow(HotkeyTargetLabel(target), target, GetHotkeyBinding(target));
        ImGui.EndTable();
    }

    private static void DrawRenderTrimCredits()
    {
        UiHelpers.SectionHeader("RenderTrim credits");
        UiHelpers.Wrapped("Suggestion by Montigrom. Independently implemented behavior inspired by thesupporthero/Rendertrim.");
        UiHelpers.LinkButton("Rendertrim source", "https://github.com/thesupporthero/Rendertrim", "Open the reviewed Rendertrim repository.");
    }

    private void OpenAllOffHotkeySetupWizard()
    {
        hotkeyCaptureTarget = null;
        allOffHotkeySetupDraft.Clear();
        allOffHotkeySetupListening = true;
        allOffHotkeySetupOpen = true;
        allOffHotkeySetupRequested = true;
    }

    private void DrawAllOffHotkeySetupWizard()
    {
        if (allOffHotkeySetupRequested)
        {
            ImGui.OpenPopup(AllOffHotkeySetupPopup);
            allOffHotkeySetupRequested = false;
        }

        if (!allOffHotkeySetupOpen || !UiGui.BeginPopupModal(AllOffHotkeySetupPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        if (Plugin.IsVirtualKeyPressed((int)VirtualKey.ESCAPE))
        {
            CloseAllOffHotkeySetupWizard();
            ImGui.EndPopup();
            return;
        }

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 34f);
        UiGui.TextUnformatted("All Off is the safety action: it disables foreground and background no-render modes, turns crowd suppression off, restores normal rendering, and makes hidden actors visible again.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        UiHelpers.StatusPill("Current", UiHelpers.HotkeyStatusText(plugin.Configuration.AllOffHotkey), UiHelpers.Muted);
        UiHelpers.StatusPill(
            "Draft",
            allOffHotkeySetupDraft.HasChord ? UiHelpers.HotkeyChordLabel(allOffHotkeySetupDraft) : "Unbound",
            allOffHotkeySetupDraft.HasChord ? UiHelpers.Info : UiHelpers.Muted);

        if (allOffHotkeySetupListening)
        {
            UiHelpers.WarningStrip("Press one non-modifier key, optionally while holding Ctrl, Alt, and/or Shift. Escape cancels setup; Backspace or Delete clears only the draft.");
            if (TryReadCapturedHotkey(out var binding, out var clear, out var cancel))
            {
                if (cancel)
                {
                    CloseAllOffHotkeySetupWizard();
                    ImGui.EndPopup();
                    return;
                }

                if (clear)
                    allOffHotkeySetupDraft.Clear();
                else
                    allOffHotkeySetupDraft.SetFrom(binding);

                allOffHotkeySetupListening = false;
            }
        }
        else if (UiGui.Button(allOffHotkeySetupDraft.HasChord ? "Capture Again" : "Capture Hotkey"))
        {
            allOffHotkeySetupListening = true;
        }

        var conflicts = GetHotkeyConflictLabels(HotkeyTarget.AllOff, allOffHotkeySetupDraft);
        if (!string.IsNullOrEmpty(conflicts))
            UiHelpers.WarningStrip(UiText.F("This chord is currently used by {0}. Confirming will clear those conflicting bindings.", conflicts));

        ImGui.Spacing();
        if (allOffHotkeySetupDraft.HasChord && UiGui.Button("Confirm All Off Hotkey"))
        {
            AssignHotkey(HotkeyTarget.AllOff, allOffHotkeySetupDraft);
            SaveAndApply();
            CloseAllOffHotkeySetupWizard();
        }

        if (allOffHotkeySetupDraft.HasChord)
            ImGui.SameLine();
        if (UiGui.Button("Cancel Setup"))
            CloseAllOffHotkeySetupWizard();

        ImGui.EndPopup();
    }

    private string GetHotkeyConflictLabels(HotkeyTarget owner, HotkeyBinding binding)
    {
        if (!binding.HasChord)
            return string.Empty;

        var labels = new List<string>();
        foreach (var target in Enum.GetValues<HotkeyTarget>())
        {
            if (target != owner && GetHotkeyBinding(target).SameChord(binding))
                labels.Add(HotkeyTargetLabel(target));
        }

        return string.Join(", ", labels);
    }

    private void CloseAllOffHotkeySetupWizard()
    {
        allOffHotkeySetupOpen = false;
        allOffHotkeySetupRequested = false;
        allOffHotkeySetupListening = false;
        allOffHotkeySetupDraft.Clear();
        ImGui.CloseCurrentPopup();
    }

    private void DrawHotkeyRow(string label, HotkeyTarget target, HotkeyBinding binding)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        UiGui.TextUnformatted(label);

        ImGui.TableSetColumnIndex(1);
        var enabled = binding.Enabled;
        if (UiGui.Checkbox($"##{target}Enabled", ref enabled))
        {
            binding.Enabled = enabled;
            if (enabled)
                ClearDuplicateHotkeys(target, binding);
            SaveAndApply();
        }

        ImGui.TableSetColumnIndex(2);
        UiGui.TextUnformatted(UiHelpers.HotkeyStatusText(binding));

        ImGui.TableSetColumnIndex(3);
        if (UiHelpers.SmallButton(
                hotkeyCaptureTarget == target ? $"...##{target}Set" : $"Set##{target}",
                UiText.F("Capture a new hotkey for {0}.", label)))
        {
            hotkeyCaptureTarget = target;
        }

        ImGui.TableSetColumnIndex(4);
        if (UiHelpers.SmallButton($"Clear##{target}", UiText.F("Clear the {0} hotkey.", label)))
        {
            binding.Clear();
            if (hotkeyCaptureTarget == target)
                hotkeyCaptureTarget = null;
            SaveAndApply();
        }
    }

    private void ProcessHotkeyCapture()
    {
        if (hotkeyCaptureTarget == null)
            return;

        if (!TryReadCapturedHotkey(out var binding, out var clear, out var cancel))
            return;

        var target = hotkeyCaptureTarget.Value;
        hotkeyCaptureTarget = null;

        if (cancel)
            return;

        var targetBinding = GetHotkeyBinding(target);
        if (clear)
            targetBinding.Clear();
        else
            AssignHotkey(target, binding);

        SaveAndApply();
    }

    private static bool TryReadCapturedHotkey(out HotkeyBinding binding, out bool clear, out bool cancel)
    {
        binding = new HotkeyBinding();
        clear = false;
        cancel = false;

        foreach (var key in Plugin.KeyState.GetValidVirtualKeys())
        {
            var keyCode = (int)key;
            if (!Plugin.IsVirtualKeyPressed(keyCode))
                continue;

            if (keyCode == (int)VirtualKey.ESCAPE)
            {
                cancel = true;
                return true;
            }

            if (keyCode == (int)VirtualKey.BACK || keyCode == (int)VirtualKey.DELETE)
            {
                clear = true;
                return true;
            }

            if (!IsCaptureKey(keyCode))
                continue;

            binding = new HotkeyBinding
            {
                Enabled = true,
                KeyCode = keyCode,
                Ctrl = Plugin.IsCtrlDown(),
                Alt = Plugin.IsAltDown(),
                Shift = Plugin.IsShiftDown(),
            };
            return true;
        }

        return false;
    }

    private static bool IsCaptureKey(int keyCode)
        => keyCode != (int)VirtualKey.NO_KEY
        && keyCode != (int)VirtualKey.LBUTTON
        && keyCode != (int)VirtualKey.RBUTTON
        && keyCode != (int)VirtualKey.MBUTTON
        && keyCode != (int)VirtualKey.XBUTTON1
        && keyCode != (int)VirtualKey.XBUTTON2
        && keyCode != (int)VirtualKey.ESCAPE
        && keyCode != (int)VirtualKey.BACK
        && keyCode != (int)VirtualKey.DELETE
        && !Plugin.IsModifierKey(keyCode)
        && Plugin.KeyState.IsVirtualKeyValid(keyCode);

    private void AssignHotkey(HotkeyTarget target, HotkeyBinding binding)
    {
        capturedKeyAwaitingRelease = binding.KeyCode;
        ClearDuplicateHotkeys(target, binding);
        GetHotkeyBinding(target).SetFrom(binding);
    }

    private void ClearDuplicateHotkeys(HotkeyTarget owner, HotkeyBinding binding)
    {
        if (!binding.HasChord)
            return;

        foreach (var target in Enum.GetValues<HotkeyTarget>())
        {
            if (target == owner)
                continue;

            var other = GetHotkeyBinding(target);
            if (other.SameChord(binding))
                other.Clear();
        }
    }

    private HotkeyBinding GetHotkeyBinding(HotkeyTarget target)
        => target switch
        {
            HotkeyTarget.Foreground => plugin.Configuration.ForegroundToggleHotkey,
            HotkeyTarget.Background => plugin.Configuration.BackgroundToggleHotkey,
            HotkeyTarget.Crowd => plugin.Configuration.CrowdToggleHotkey,
            HotkeyTarget.AllOff => plugin.Configuration.AllOffHotkey,
            HotkeyTarget.WindowPlacementAndSizeLoad => plugin.Configuration.WindowPlacementAndSizeLoadHotkey,
            HotkeyTarget.RecoverPluginPositions => plugin.Configuration.RecoverPluginPositionsHotkey,
            HotkeyTarget.BorderlessFullscreen => plugin.Configuration.BorderlessFullscreenHotkey,
            HotkeyTarget.FreeNativeWindow => plugin.Configuration.FreeNativeWindowHotkey,
            HotkeyTarget.Resolution => plugin.Configuration.ResolutionToggleHotkey,
            HotkeyTarget.RenderTrimMaster => plugin.Configuration.RenderTrim.MasterHotkey,
            HotkeyTarget.RenderTrimRevertAll => plugin.Configuration.RenderTrim.RevertAllHotkey,
            _ when (int)target >= (int)HotkeyTarget.RenderTrimMainView && (int)target <= (int)HotkeyTarget.RenderTrimWorkingSet => plugin.Configuration.RenderTrim.GetHotkey(
                (RenderTrimOption)(1 << ((int)target - (int)HotkeyTarget.RenderTrimMainView))),
            _ => plugin.Configuration.AllOffHotkey,
        };

    private static string HotkeyTargetLabel(HotkeyTarget target)
        => target switch
        {
            HotkeyTarget.Foreground => "Foreground",
            HotkeyTarget.Background => "Background",
            HotkeyTarget.Crowd => "Crowd",
            HotkeyTarget.AllOff => "All Off",
            HotkeyTarget.WindowPlacementAndSizeLoad => "Window + Size Load + Plugin X,Z load",
            HotkeyTarget.RecoverPluginPositions => "Move All Plugin Windows to (1, 1)",
            HotkeyTarget.BorderlessFullscreen => "Borderless Fullscreen",
            HotkeyTarget.FreeNativeWindow => "Toggle FNW",
            HotkeyTarget.Resolution => "Resolution",
            HotkeyTarget.RenderTrimMaster => "RenderTrim master",
            HotkeyTarget.RenderTrimRevertAll => "Revert all trims",
            _ when (int)target >= (int)HotkeyTarget.RenderTrimMainView && (int)target <= (int)HotkeyTarget.RenderTrimWorkingSet => RenderTrimService.Controls[
                (int)target - (int)HotkeyTarget.RenderTrimMainView].Name,
            _ => "Hotkey",
        };

    private void DrawFreeNativeWindowTab()
    {
        var nativeWindows = plugin.FreeNativeWindows;
        DpsPresentation.Panel(() =>
        {
            var enabled = nativeWindows.Enabled;
            using (UiText.Font(UiFontRole.BodyStrong))
                if (UiGui.Checkbox("Enable Free Native Window", ref enabled))
                    nativeWindows.SetEnabled(enabled);

            ImGui.Separator();
            var all = nativeWindows.AllAddons;
            ImGui.BeginDisabled(!nativeWindows.Enabled);
            if (UiGui.Checkbox("All addons", ref all)) nativeWindows.SetAllAddons(all);
            var chat = nativeWindows.IsSelected(FreeNativeWindowService.ChatAddonName);
            if (UiGui.Checkbox("Detach chat", ref chat)) nativeWindows.SetSelected(FreeNativeWindowService.ChatAddonName, chat);
            UiGui.TextWrapped("Drag the chat tab name itself, such as General or Battle, to move chat outside the game window.");
            ImGui.EndDisabled();

            var save = plugin.Configuration.SaveEnabledAddonSettings;
            if (UiGui.Checkbox("Save enabled addon settings", ref save)) nativeWindows.SetSaveSelections(save);
        }, ImGui.GetID(""));

        if (!nativeWindows.Enabled)
        {
            if (nativeWindows.Unavailable) UiGui.TextWrapped("Free Native Window is unavailable in this game build.");
            return;
        }

        if ((ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) == 0)
        {
            UiGui.TextWrapped("Enable Dalamud viewports and use windowed or borderless mode to detach windows.");
            return;
        }

        if (nativeWindows.AllAddons)
        {
            UiGui.Text("Addons detach as they open.");
            return;
        }

        ImGui.Spacing();
        using (UiText.Font(UiFontRole.BodyStrong)) UiGui.Text("On-screen addons");
        var addons = nativeWindows.GetVisibleAddons();
        if (addons.Count == 0)
        {
            UiGui.TextDisabled("Open a game window to add it here.");
            return;
        }

        var height = Math.Min(6, addons.Count) * (ImGui.GetFrameHeight() + 2 * ImGui.GetStyle().CellPadding.Y) + 2;
        if (!ImGui.BeginTable("##DpsNativeAddons", 1, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg
            | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings, new Vector2(0, height))) return;

        foreach (var addon in addons)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.PushID(addon.Name);
            var selected = nativeWindows.IsSelected(addon.Name);
            if (UiGui.Checkbox(addon.Label + "###Enabled", ref selected)) nativeWindows.SetSelected(addon.Name, selected);
            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    private void DrawWindowPlacementTab()
    {
        var cfg = plugin.Configuration;
        var hasCurrent = plugin.WindowPlacementService.TryReadCurrentPlacement(out var current, out var currentStatus);

        var saved = cfg.WindowPlacement;
        if (ImGui.BeginTable("##DpsWindowSummary", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            DrawInfoRow("Current Game Window", hasCurrent
                ? FormatWindowSummary(current.X, current.Y, current.Width, current.Height)
                : currentStatus);
            DrawInfoRow("Saved Window", saved != null
                ? FormatWindowSummary(saved.X, saved.Y, saved.Width, saved.Height)
                : "No saved game window placement/size.");
            ImGui.EndTable();
        }

        if (UiHelpers.CompactButton("Set Up Window Position", 184f, "Open the guided X/Y window position setup."))
            OpenWindowPositionSetupWizard();

        if (hasCurrent && UiGui.CollapsingHeader("Position Editor"))
        {
            var liveX = current.X;
            var liveY = current.Y;
            DrawWindowScalarEditor("X", ref liveX, target => plugin.MoveGameWindow(target, liveY, "main window xy position editor"), positiveOnly: false);
            DrawWindowScalarEditor("Y", ref liveY, target => plugin.MoveGameWindow(liveX, target, "main window xy position editor"), positiveOnly: false);

            if (ImGui.BeginTable("##DpsCurrentGameWindowPlacement", 2, ImGuiTableFlags.SizingStretchProp))
            {
                DrawInfoRow("Monitor", WindowPlacementService.FormatMonitor(current.MonitorDeviceName));
                DrawInfoRow("Monitor bounds", WindowPlacementService.FormatBounds(current.MonitorLeft, current.MonitorTop, current.MonitorRight, current.MonitorBottom));
                ImGui.EndTable();
            }
        }

        if (hasCurrent && UiGui.CollapsingHeader("Size Editor"))
        {
            var liveWidth = Math.Max(1, current.Width);
            var liveHeight = Math.Max(1, current.Height);
            DrawWindowScalarEditor("Width", ref liveWidth, target => plugin.ResizeGameWindow(target, liveHeight, "main window xy size editor"), positiveOnly: true);
            DrawWindowScalarEditor("Height", ref liveHeight, target => plugin.ResizeGameWindow(liveWidth, target, "main window xy size editor"), positiveOnly: true);
        }

        if (saved == null)
        {
            savedMonitorDeviceNameEditing = false;
            savedMonitorDeviceNameDraft = string.Empty;
        }
        else if (UiGui.CollapsingHeader("Saved Window") &&
                 ImGui.BeginTable("##DpsSavedGameWindowPlacement", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawSavedMonitorEditor(saved);
            DrawInfoRow("Monitor bounds", WindowPlacementService.FormatBounds(saved.MonitorLeft, saved.MonitorTop, saved.MonitorRight, saved.MonitorBottom));
            DrawInfoRow("Saved UTC", saved.SavedUtc == default ? "unknown" : saved.SavedUtc.ToString("g", UiText.Current.Culture));
            ImGui.EndTable();
        }

        var detachWindows = cfg.DetachWindowsOnOneMonitor;
        if (UiGui.Checkbox("Detach windows on one monitor", ref detachWindows))
        {
            cfg.DetachWindowsOnOneMonitor = detachWindows;
            cfg.Save();
        }
        UiHelpers.Tooltip("Allow plugin windows outside the game window on the active desktop. Requires Dalamud viewports and windowed or borderless mode.");

        UiHelpers.SectionHeader("Load");
        var autoLoad = cfg.WindowPlacementAutoLoadEnabled;
        if (UiGui.Checkbox("Load saved window position + display on client load", ref autoLoad))
            plugin.SetWindowPlacementAutoLoadEnabled(autoLoad, "main window xy tab");

        var sizeAutoLoad = cfg.WindowSizeAutoLoadEnabled;
        if (UiGui.Checkbox("Load saved window size on client load", ref sizeAutoLoad))
            plugin.SetWindowSizeAutoLoadEnabled(sizeAutoLoad, "main window xy tab");

        if (UiHelpers.CompactButton("Save Current Window", 164f, "Save the current game client position, size, and monitor."))
            plugin.SaveCurrentWindowPlacement("main window xy tab");
        UiHelpers.SameLineIfFits(164f);
        if (UiHelpers.CompactButton("Load Saved Window", 156f, "Move the game client to the saved position and monitor."))
            plugin.LoadSavedWindowPlacement("main window xy tab");
        UiHelpers.SameLineIfFits(142f);
        if (UiHelpers.CompactButton("Load Saved Size", 134f, "Resize the game client to the saved size."))
            plugin.LoadSavedWindowSize("main window xy tab");
        UiHelpers.SameLineIfFits(220f);
        if (UiHelpers.CompactButton("Load Saved Window + Size", 210f, "Restore the saved game window and plugin positions."))
            plugin.LoadSavedWindowPlacementAndSize("main window xy tab");
        UiHelpers.SameLineIfFits(132f);
        if (UiHelpers.CompactButton("Reset This Tab", 122f, "Clear saved game window placement/size and disable auto-load."))
            plugin.ResetWindowPlacementTab("main window xy tab");

        UiHelpers.SectionHeader("Plugin Positions");
        var restorePluginPositions = cfg.RestorePluginPositionsOnLoad;
        if (UiGui.Checkbox("Include plugin positions in layout loads", ref restorePluginPositions))
        {
            cfg.RestorePluginPositionsOnLoad = restorePluginPositions;
            cfg.Save();
        }
        UiHelpers.Tooltip("Restore saved plugin positions on client load and with Window + Size Load.");
        var includeNativeWindowsInLayout = cfg.IncludeNativeWindowsInLayout;
        if (UiGui.Checkbox("Include native windows when saving and loading positions", ref includeNativeWindowsInLayout))
            plugin.FreeNativeWindows.SetPositionInclusion(recovery: false, includeNativeWindowsInLayout);
        var includeNativeWindowsInRecovery = cfg.IncludeNativeWindowsInRecovery;
        if (UiGui.Checkbox("Include native windows in Move All to (1, 1)", ref includeNativeWindowsInRecovery))
            plugin.FreeNativeWindows.SetPositionInclusion(recovery: true, includeNativeWindowsInRecovery);
        if (UiHelpers.CompactButton("Save Plugin Positions", 180f))
            plugin.SavePluginPositions();
        UiHelpers.SameLineIfFits(180f);
        ImGui.BeginDisabled(plugin.SavedPluginPositionCount == 0 && plugin.SavedNativePositionCount == 0);
        if (UiHelpers.CompactButton("Load Plugin Positions", 180f))
            plugin.LoadSavedPluginPositions();
        ImGui.EndDisabled();
        UiHelpers.Wrapped(UiText.F("Saved plugin windows: {0}", plugin.SavedPluginPositionCount));
        if (includeNativeWindowsInLayout)
            UiHelpers.Wrapped(UiText.F("Saved native windows: {0}", plugin.SavedNativePositionCount));
        UiHelpers.Wrapped(plugin.PluginPositionStatus);

        UiHelpers.SectionHeader("Last Action");
        UiHelpers.Wrapped(plugin.WindowPlacementService.Status);
    }

    private void DrawSavedMonitorEditor(SavedWindowPlacement saved)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        UiGui.TextUnformatted("Monitor");
        ImGui.TableSetColumnIndex(1);

        if (savedMonitorDeviceNameEditing)
        {
            ImGui.SetNextItemWidth(Math.Max(120f, ImGui.GetContentRegionAvail().X - 104f));
            UiGui.InputText("##DpsSavedMonitorDeviceName", ref savedMonitorDeviceNameDraft, 32);
            ImGui.SameLine();
            if (UiGui.SmallButton("Save##DpsSavedMonitorDeviceName"))
            {
                saved.MonitorDeviceName = savedMonitorDeviceNameDraft;
                saved.MonitorDevicePath = null;
                plugin.Configuration.Save();
                savedMonitorDeviceNameEditing = false;
                savedMonitorDeviceNameDraft = string.Empty;
            }

            ImGui.SameLine();
            if (UiGui.SmallButton("Cancel##DpsSavedMonitorDeviceName"))
            {
                savedMonitorDeviceNameEditing = false;
                savedMonitorDeviceNameDraft = string.Empty;
            }

            return;
        }

        var availableMonitors = WindowPlacementService.EnumerateAvailableMonitors();
        var selectedMonitor = !string.IsNullOrWhiteSpace(saved.MonitorDevicePath)
            ? availableMonitors.FirstOrDefault(monitor =>
                string.Equals(saved.MonitorDevicePath, monitor.MonitorDevicePath, StringComparison.OrdinalIgnoreCase))
            : availableMonitors.FirstOrDefault(monitor =>
                string.Equals(saved.MonitorDeviceName, monitor.GdiDeviceName, StringComparison.OrdinalIgnoreCase));

        ImGui.SetNextItemWidth(Math.Max(120f, ImGui.GetContentRegionAvail().X - 48f));
        if (UiGui.BeginCombo("##DpsSavedMonitorDeviceName", selectedMonitor?.DisplayLabel ?? WindowPlacementService.FormatMonitor(saved.MonitorDeviceName)))
        {
            foreach (var monitor in availableMonitors)
            {
                var selected = !string.IsNullOrWhiteSpace(saved.MonitorDevicePath)
                    ? string.Equals(saved.MonitorDevicePath, monitor.MonitorDevicePath, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(saved.MonitorDeviceName, monitor.GdiDeviceName, StringComparison.OrdinalIgnoreCase);
                if (UiGui.Selectable(monitor.DisplayLabel, selected))
                    plugin.SelectWindowPlacementMonitor(monitor, "main window xy monitor picker");

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (UiGui.SmallButton("Edit##DpsSavedMonitorDeviceName"))
        {
            savedMonitorDeviceNameDraft = saved.MonitorDeviceName ?? string.Empty;
            savedMonitorDeviceNameEditing = true;
        }
    }

    private void OpenWindowPositionSetupWizard()
    {
        windowPositionSetupStage = WindowPositionSetupStage.DetectWindow;
        windowPositionSetupOriginal = null;
        windowPositionSetupCurrent = null;
        windowPositionSetupDraftX = 0;
        windowPositionSetupDraftY = 0;
        windowPositionSetupAutoLoad = plugin.Configuration.WindowPlacementAutoLoadEnabled;
        windowPositionSetupOpen = true;
        windowPositionSetupRequested = true;
        TryDetectWindowForPositionSetup();
    }

    private void DrawWindowPositionSetupWizard()
    {
        if (windowPositionSetupRequested)
        {
            ImGui.OpenPopup(WindowPositionSetupPopup);
            windowPositionSetupRequested = false;
        }

        if (!windowPositionSetupOpen || !UiGui.BeginPopupModal(WindowPositionSetupPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 38f);
        UiGui.TextUnformatted("This setup changes only the FFXIV window position. Negative coordinates are valid on monitors arranged left of or above the primary display. Window size and size auto-load are left unchanged.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        if (windowPositionSetupStage == WindowPositionSetupStage.DetectWindow)
        {
            UiHelpers.WarningStrip(plugin.WindowPlacementService.Status);
            if (UiGui.Button("Retry Window Detection"))
                TryDetectWindowForPositionSetup();
            ImGui.SameLine();
            if (UiGui.Button("Cancel Setup"))
                CloseWindowPositionSetupWizard();

            ImGui.EndPopup();
            return;
        }

        if (windowPositionSetupOriginal != null)
        {
            UiHelpers.SectionHeader("Original Position");
            DrawWindowPositionSetupSnapshot("##DpsWindowPositionSetupOriginal", windowPositionSetupOriginal);
        }

        if (windowPositionSetupCurrent != null)
        {
            UiHelpers.SectionHeader(windowPositionSetupStage == WindowPositionSetupStage.EditPosition ? "Detected Window" : "Readback");
            DrawWindowPositionSetupSnapshot("##DpsWindowPositionSetupCurrent", windowPositionSetupCurrent);
        }

        if (windowPositionSetupStage == WindowPositionSetupStage.EditPosition)
        {
            UiHelpers.SectionHeader("Draft Position");
            ImGui.SetNextItemWidth(140f);
            UiGui.InputInt("X##DpsWindowPositionSetupX", ref windowPositionSetupDraftX, 0, 0);
            ImGui.SetNextItemWidth(140f);
            UiGui.InputInt("Y##DpsWindowPositionSetupY", ref windowPositionSetupDraftY, 0, 0);

            if (UiGui.Button("Apply Position"))
                ApplyWindowPositionSetupDraft();
            ImGui.SameLine();
            if (UiGui.Button("Cancel Setup"))
                CloseWindowPositionSetupWizard();
        }
        else if (windowPositionSetupStage == WindowPositionSetupStage.AwaitReadback)
        {
            UiHelpers.WarningStrip(plugin.WindowPlacementService.Status);
            if (UiGui.Button("Retry Position Readback"))
                TryReadBackWindowPositionSetup();
            ImGui.SameLine();
            if (UiGui.Button("Cancel and Restore Original"))
                RestoreOriginalWindowPositionAndClose();
        }
        else
        {
            UiHelpers.SectionHeader("Finish");
            UiGui.Checkbox("Enable position/display auto-load", ref windowPositionSetupAutoLoad);
            UiGui.TextDisabled(UiText.F("Window size auto-load remains {0}.", plugin.Configuration.WindowSizeAutoLoadEnabled ? "enabled" : "disabled"));

            if (UiGui.Button("Cancel and Restore Original"))
                RestoreOriginalWindowPositionAndClose();
            ImGui.SameLine();
            if (UiGui.Button("Close and Keep Current Position"))
                SaveWindowPositionSetupAndClose();
        }

        UiHelpers.SectionHeader("Last Action");
        UiHelpers.Wrapped(plugin.WindowPlacementService.Status);

        ImGui.EndPopup();
    }

    private bool TryDetectWindowForPositionSetup()
    {
        if (!TryReadWindowPositionSetupSnapshot(out var snapshot))
        {
            windowPositionSetupStage = WindowPositionSetupStage.DetectWindow;
            return false;
        }

        windowPositionSetupOriginal = snapshot;
        windowPositionSetupCurrent = snapshot;
        windowPositionSetupDraftX = snapshot.X;
        windowPositionSetupDraftY = snapshot.Y;
        windowPositionSetupStage = WindowPositionSetupStage.EditPosition;
        return true;
    }

    private void ApplyWindowPositionSetupDraft()
    {
        if (!plugin.MoveGameWindow(windowPositionSetupDraftX, windowPositionSetupDraftY, "window position setup"))
            return;

        windowPositionSetupStage = WindowPositionSetupStage.AwaitReadback;
        TryReadBackWindowPositionSetup();
    }

    private bool TryReadBackWindowPositionSetup()
    {
        if (!TryReadWindowPositionSetupSnapshot(out var snapshot))
        {
            windowPositionSetupStage = WindowPositionSetupStage.AwaitReadback;
            return false;
        }

        windowPositionSetupCurrent = snapshot;
        windowPositionSetupStage = WindowPositionSetupStage.ReviewPosition;
        plugin.WindowPlacementService.SetStatus($"Window position readback: X/Y {snapshot.X}, {snapshot.Y} on {WindowPlacementService.FormatMonitor(snapshot.MonitorDeviceName)}.");
        return true;
    }

    private bool TryReadWindowPositionSetupSnapshot(out WindowPlacementSnapshot snapshot)
    {
        if (plugin.WindowPlacementService.TryReadCurrentPlacement(out snapshot, out var status))
        {
            plugin.WindowPlacementService.SetStatus(status);
            return true;
        }

        plugin.WindowPlacementService.SetStatus(status);
        return false;
    }

    private void RestoreOriginalWindowPositionAndClose()
    {
        var original = windowPositionSetupOriginal;
        if (original == null)
            return;

        if (!plugin.MoveGameWindow(original.X, original.Y, "window position setup cancel restore"))
            return;

        if (!TryReadWindowPositionSetupSnapshot(out var restored))
            return;

        windowPositionSetupCurrent = restored;
        if (restored.X != original.X || restored.Y != original.Y)
        {
            plugin.WindowPlacementService.SetStatus($"Original position restore requested X/Y {original.X}, {original.Y}, but readback is {restored.X}, {restored.Y}.");
            return;
        }

        plugin.WindowPlacementService.SetStatus($"Original window position restored at X/Y {restored.X}, {restored.Y}.");
        CloseWindowPositionSetupWizard();
    }

    private void SaveWindowPositionSetupAndClose()
    {
        if (!plugin.SaveCurrentWindowPlacement("window position setup finish"))
            return;

        plugin.SetWindowPlacementAutoLoadEnabled(windowPositionSetupAutoLoad, "window position setup finish");
        CloseWindowPositionSetupWizard();
    }

    private static void DrawWindowPositionSetupSnapshot(string tableId, WindowPlacementSnapshot snapshot)
    {
        if (!ImGui.BeginTable(tableId, 2, ImGuiTableFlags.SizingStretchProp))
            return;

        DrawInfoRow("Window", "FINAL FANTASY XIV");
        DrawInfoRow("Monitor", WindowPlacementService.FormatMonitor(snapshot.MonitorDeviceName));
        DrawInfoRow("Monitor bounds", WindowPlacementService.FormatBounds(snapshot.MonitorLeft, snapshot.MonitorTop, snapshot.MonitorRight, snapshot.MonitorBottom));
        DrawInfoRow("X", snapshot.X.ToString(UiText.Current.Culture));
        DrawInfoRow("Y", snapshot.Y.ToString(UiText.Current.Culture));
        ImGui.EndTable();
    }

    private void CloseWindowPositionSetupWizard()
    {
        windowPositionSetupOpen = false;
        windowPositionSetupRequested = false;
        windowPositionSetupOriginal = null;
        windowPositionSetupCurrent = null;
        ImGui.CloseCurrentPopup();
    }

    private void DrawWindowScalarEditor(string label, ref int value, Func<int, bool> applyValue, bool positiveOnly)
    {
        ImGui.AlignTextToFramePadding();
        UiGui.TextUnformatted(label);
        ImGui.SameLine(Math.Max(78f * MaterialTheme.Metrics.Scale, ImGui.CalcTextSize(UiText.T(label)).X + ImGui.GetStyle().ItemInnerSpacing.X));

        var inputValue = value;
        ImGui.SetNextItemWidth(110f);
        if (UiGui.InputInt($"##DpsWindow{label}", ref inputValue, 0, 0))
            ApplyWindowScalarValue(ref value, inputValue, applyValue, positiveOnly);

        ImGui.SameLine();
        if (UiHelpers.SmallButton($"[-]##DpsWindow{label}Minus", UiText.F("Decrease {0} by 1.", label)))
            ApplyWindowScalarValue(ref value, value - 1, applyValue, positiveOnly);

        ImGui.SameLine();
        if (UiHelpers.SmallButton($"[+]##DpsWindow{label}Plus", UiText.F("Increase {0} by 1.", label)))
            ApplyWindowScalarValue(ref value, value + 1, applyValue, positiveOnly);
    }

    private static bool ApplyWindowScalarValue(ref int value, int target, Func<int, bool> applyValue, bool positiveOnly)
    {
        if (positiveOnly)
            target = Math.Max(1, target);

        if (target == value)
            return false;

        if (!applyValue(target))
            return false;

        value = target;
        return true;
    }

    private static string FormatWindowSummary(int x, int y, int width, int height)
    {
        var culture = UiText.Current.Culture;
        var size = width > 0 && height > 0
            ? string.Create(culture, $"{width} x {height}")
            : UiText.T("unknown");
        return string.Create(culture, $"{x}, {y}  |  {size}");
    }

    private void DrawDiagnosticsTab()
    {
        UiHelpers.SectionHeader("Foreground Render");
        UiHelpers.Wrapped(plugin.ForegroundRenderControlService.GetDiagnosticsLine());

        UiHelpers.SectionHeader("Display Recovery");
        UiHelpers.StatusPill("Guard", plugin.Configuration.ForegroundDisplayRecoveryGuardEnabled, "ON", "OFF");
        ImGui.SameLine();
        UiHelpers.StatusPill("Recovery", plugin.DisplayRecoveryService.RecoveryActive, "ACTIVE", "IDLE");
        ImGui.SameLine();
        UiHelpers.StatusPill("Bypass", plugin.ForegroundRenderControlService.DisplayRecoveryBypassActive, "ON", "OFF");
        if (ImGui.BeginTable("##DpsDisplayRecoveryDiagnostics", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawInfoRow("Trigger", UiText.Causes(plugin.DisplayRecoveryService.TriggerReason));
            DrawInfoRow("Enabled exceptions", UiText.Causes(DisplayRecoveryService.GetEnabledCauses(plugin.Configuration).ToString()));
            DrawInfoRow("Last change UTC", plugin.DisplayRecoveryService.LastChangeUtc?.ToString("g", UiText.Current.Culture) ?? UiText.T("none"));
            DrawInfoRow("Rearm ETA", plugin.DisplayRecoveryService.RearmEtaText);
            DrawInfoRow("Poll seconds", plugin.DisplayRecoveryService.PollInterval.ToString(UiText.Current.Culture));
            ImGui.EndTable();
        }
        UiHelpers.Wrapped(plugin.DisplayRecoveryService.Status);
        UiHelpers.Wrapped(plugin.DisplayRecoveryService.CurrentSnapshotText);

        UiHelpers.SectionHeader("Background Hook");
        UiHelpers.StatusPill("Hook active", plugin.BackgroundRenderGateService.HooksActive, "YES", "NO");
        ImGui.SameLine();
        UiHelpers.StatusPill("No-render", plugin.BackgroundRenderGateService.IsBackgroundNoRenderActive, "YES", "NO");
        ImGui.SameLine();
        UiHelpers.StatusPill("Transition bypass", plugin.BackgroundRenderGateService.TransitionBypassActive, "YES", "NO");
        UiHelpers.StatusPill("Logged-out bypass", plugin.BackgroundRenderGateService.LoggedOutBypassActive, "YES", "NO");
        ImGui.SameLine();
        UiHelpers.StatusPill("Recovery pulse", plugin.BackgroundRenderGateService.BackgroundRecoveryBypassActive, "ACTIVE", "IDLE");
        UiHelpers.Wrapped(UiText.F("Transition exception: {0}; logged-out exception: {1}; periodic frames: {2}.",
            plugin.Configuration.RenderDuringAreaTransitions ? "enabled" : "disabled",
            plugin.Configuration.RenderWhileLoggedOut ? "enabled" : "disabled",
            plugin.Configuration.PeriodicRenderFramesEnabled ? UiText.F("enabled, every {0}s", plugin.BackgroundRenderGateService.SafetyFrameIntervalMs / 1000) : "disabled"));
        UiHelpers.Wrapped(UiText.F("Automatic AutoRetainer conflict resolution: {0}.", plugin.Configuration.AutoRetainerRenderConflictResolutionEnabled ? "enabled" : "disabled"));
        UiHelpers.Wrapped(plugin.BackgroundRenderGateService.Status);
        UiHelpers.Wrapped(UiText.F("Max render-hook delay: {0:0.0} ms", plugin.BackgroundRenderGateService.MaxRenderHookDelayMs));

        UiHelpers.SectionHeader("Recovery");
        UiHelpers.Wrapped(plugin.BackgroundRecoveryStatus);

        UiHelpers.SectionHeader("Helper Plugins");
        DrawHelperStatus("Custom Resolution", plugin.IsCustomResolutionInstalled());
        DrawHelperStatus("TTSL", IsPluginLoaded("TTSL"));

        UiHelpers.SectionHeader("Texture Lab");
        if (plugin.DebugModeEnabled)
            DrawTextureLab("Main");
        else
        {
            UiGui.TextDisabled("Debug texture lab hidden for this session.");
            if (UiHelpers.CompactButton("Enable Debug", 112f, "Show texture diagnostics for this session."))
                plugin.SetDebugMode(true);
        }
    }

    private void DrawAboutTab()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";

        UiHelpers.SectionHeader("Links");
        UiHelpers.LinkButton("Ko-fi", PluginInfo.SupportUrl, "Open Ko-fi support page.");
        ImGui.SameLine();
        UiHelpers.LinkButton("Discord", PluginInfo.DiscordUrl, "Open Discord community link.");
        UiHelpers.Wrapped(PluginInfo.DiscordFeedbackNote);
        DrawRenderTrimCredits();

        UiHelpers.SectionHeader("Version");
        var scale = MaterialTheme.Metrics.Scale;
        const float brandSize = 34;
        DpsPresentation.Brand(ImGui.GetCursorScreenPos(), brandSize * scale);
        ImGui.Dummy(new Vector2(brandSize) * scale);
        ImGui.SameLine();
        using (UiText.Font(plugin.Appearance.TitleFontRole))
            UiGui.TextUnformatted($"{PluginInfo.DisplayName} {version}");
        UiGui.TextWrapped(PluginInfo.Summary);

        UiHelpers.SectionHeader("Commands");
        UiGui.TextUnformatted("/dps");
        UiGui.TextUnformatted("/dps roff    arm background no-render");
        UiGui.TextUnformatted("/dps ron     restore background no-render");
        UiGui.TextUnformatted("/dps foff    foreground render OFF");
        UiGui.TextUnformatted("/dps fon     foreground render ON");
        UiGui.TextUnformatted("/dps ws      move plugin UI window to 1,1");
        UiGui.TextUnformatted("/dps j       randomize plugin UI window in viewport");
        UiGui.TextUnformatted("/dps wsave   save game window X/Y + size + monitor");
        UiGui.TextUnformatted("/dps wload   load saved game window X/Y + monitor");
        UiGui.TextUnformatted("/dps wloadall load saved game window X/Y + monitor + size");
        UiGui.TextUnformatted("/dps wreset  reset saved game window position/size");
        UiGui.TextUnformatted("/dps debug   show texture lab");
        UiGui.TextUnformatted("/dps debug off");
    }

    private void DrawDtrTab()
    {
        DrawDtrDisplaySection();
        DrawDtrClickActionsSection();
    }

    private void DrawDtrDisplaySection()
    {
        var cfg = plugin.Configuration;

        UiHelpers.SectionHeader("Display");
        var dtrEnabled = cfg.DtrBarEnabled;
        if (UiGui.Checkbox("Show DTR bar entry", ref dtrEnabled))
        {
            cfg.DtrBarEnabled = dtrEnabled;
            SaveAndApply(updateDtr: true);
        }

        var mode = cfg.DtrBarMode;
        if (UiGui.BeginCombo("DTR mode", DtrModeLabel(mode)))
        {
            for (var value = 0; value <= 2; value++)
            {
                var selected = value == mode;
                if (UiGui.Selectable(DtrModeLabel(value), selected))
                {
                    cfg.DtrBarMode = value;
                    SaveAndApply(updateDtr: true);
                }

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        var enabledIcon = cfg.DtrIconEnabled;
        if (UiGui.InputText("Enabled icon", ref enabledIcon, 16))
        {
            cfg.DtrIconEnabled = enabledIcon;
            SaveAndApply(updateDtr: true);
        }

        var disabledIcon = cfg.DtrIconDisabled;
        if (UiGui.InputText("Disabled icon", ref disabledIcon, 16))
        {
            cfg.DtrIconDisabled = disabledIcon;
            SaveAndApply(updateDtr: true);
        }

        UiHelpers.StatusPill("Plugin", cfg.PluginEnabled, filled: false);
        UiHelpers.SameLineIfFits(95);
        UiHelpers.StatusPill("DTR", cfg.DtrBarEnabled, filled: false);
        UiHelpers.SameLineIfFits(150);
        UiHelpers.StatusPill("Click", HasAnyDtrClickAction(cfg), "CONFIGURED", "NOOP", filled: false);
        UiHelpers.Wrapped(UiText.F("Preview: {0}", DtrPreviewText(cfg)));
        UiHelpers.Wrapped(UiText.F("Tooltip: {0} {1}. {2}", PluginInfo.DisplayName, cfg.PluginEnabled ? "On" : "Off", plugin.GetDtrClickActionSummary()));
    }

    private void DrawDtrClickActionsSection()
    {
        var cfg = plugin.Configuration;

        UiHelpers.SectionHeader("Click Actions");
        DrawDtrClickActionToggle("Turn everything off", cfg.DtrClickTurnEverythingOff, value => cfg.DtrClickTurnEverythingOff = value);
        DrawDtrClickActionToggle("Toggle plugin enabled", cfg.DtrClickTogglePluginEnabled, value => cfg.DtrClickTogglePluginEnabled = value);
        DrawDtrClickActionToggle("Toggle background no-render", cfg.DtrClickToggleBackgroundNoRender, value => cfg.DtrClickToggleBackgroundNoRender = value);
        DrawDtrClickActionToggle("Toggle foreground no-render", cfg.DtrClickToggleForegroundNoRender, value => cfg.DtrClickToggleForegroundNoRender = value);
        if (plugin.DebugModeEnabled)
            DrawDtrClickActionToggle("Toggle crowd suppression", cfg.DtrClickToggleCrowdSuppression, value => cfg.DtrClickToggleCrowdSuppression = value);
        DrawDtrClickActionToggle("Open main window", cfg.DtrClickOpenMainWindow, value => cfg.DtrClickOpenMainWindow = value);

        if (UiHelpers.CompactButton("Reset DTR Defaults", 154f, "Restore default DTR click actions."))
        {
            cfg.DtrClickTurnEverythingOff = true;
            cfg.DtrClickOpenMainWindow = true;
            cfg.DtrClickTogglePluginEnabled = false;
            cfg.DtrClickToggleBackgroundNoRender = false;
            cfg.DtrClickToggleForegroundNoRender = false;
            cfg.DtrClickToggleCrowdSuppression = false;
            SaveAndApply(updateDtr: true);
        }

        UiHelpers.Wrapped(plugin.GetDtrClickActionSummary());
    }

    private void DrawDtrClickActionToggle(string label, bool value, Action<bool> setValue)
    {
        var current = value;
        if (UiGui.Checkbox(label, ref current))
        {
            setValue(current);
            SaveAndApply(updateDtr: true);
        }
    }

    private bool HasAnyDtrClickAction(Configuration cfg)
        => cfg.DtrClickTurnEverythingOff
        || cfg.DtrClickTogglePluginEnabled
        || cfg.DtrClickToggleBackgroundNoRender
        || cfg.DtrClickToggleForegroundNoRender
        || plugin.DtrCrowdToggleEnabled
        || cfg.DtrClickOpenMainWindow;

    private static string DtrPreviewText(Configuration cfg)
    {
        var icon = cfg.PluginEnabled ? cfg.DtrIconEnabled : cfg.DtrIconDisabled;
        var status = cfg.PluginEnabled ? "On" : "Off";
        return cfg.DtrBarMode switch
        {
            1 => $"{icon} DPS",
            2 => icon,
            _ => UiText.F("DPS: {0}", status),
        };
    }

    private void DrawTextureLab(string id)
    {
        var cfg = plugin.Configuration;

        var textureEnabled = cfg.TextureRedirectEnabled;
        if (UiGui.Checkbox($"Enable texture redirect##{id}", ref textureEnabled))
        {
            cfg.TextureRedirectEnabled = textureEnabled;
            SaveAndApply();
        }

        var scope = cfg.TextureRedirectScope;
        if (UiGui.BeginCombo($"Texture scope##{id}", TextureRedirectService.ScopeLabel(scope)))
        {
            foreach (var value in Enum.GetValues<TextureRedirectScope>())
            {
                var selected = value == scope;
                if (UiGui.Selectable(TextureRedirectService.ScopeLabel(value), selected))
                {
                    cfg.TextureRedirectScope = value;
                    SaveAndApply();
                }

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        var asset = cfg.TextureReplacementAsset;
        if (UiGui.BeginCombo($"Replacement asset##{id}", TextureRedirectService.AssetLabel(asset)))
        {
            foreach (var value in Enum.GetValues<TextureReplacementAsset>())
            {
                var selected = value == asset;
                if (UiGui.Selectable(TextureRedirectService.AssetLabel(value), selected))
                {
                    cfg.TextureReplacementAsset = value;
                    SaveAndApply();
                }

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        var logRedirects = cfg.LogTextureRedirects;
        if (UiGui.Checkbox($"Log redirected textures##{id}", ref logRedirects))
        {
            cfg.LogTextureRedirects = logRedirects;
            SaveAndApply();
        }

        if (UiHelpers.CompactButton($"Chara##{id}", 74f, "Redirect character textures to the black 16x16 asset."))
            ApplyTexturePreset(TextureRedirectScope.CharaOnly, TextureReplacementAsset.Black16x16);
        ImGui.SameLine();
        if (UiHelpers.CompactButton($"World##{id}", 74f, "Redirect world textures to the black 16x16 asset."))
            ApplyTexturePreset(TextureRedirectScope.WorldOnly, TextureReplacementAsset.Black16x16);
        ImGui.SameLine();
        if (UiHelpers.CompactButton($"VFX##{id}", 64f, "Redirect effect textures to the black 16x16 asset."))
            ApplyTexturePreset(TextureRedirectScope.EffectsOnly, TextureReplacementAsset.Black16x16);
        ImGui.SameLine();
        if (UiHelpers.CompactButton($"Global##{id}", 76f, "Redirect all tracked textures to the black 1x1 asset."))
            ApplyTexturePreset(TextureRedirectScope.EverythingTex, TextureReplacementAsset.Black1x1);

        UiGui.TextUnformatted(UiText.F("Status: {0}", plugin.TextureRedirectService.Status));
        UiGui.TextUnformatted(UiText.F("Redirected textures: {0}", plugin.TextureRedirectService.RedirectedTextures));
        UiGui.TextUnformatted(UiText.F("Successful loads: {0}", plugin.TextureRedirectService.SuccessfulRedirectLoads));
        UiGui.TextUnformatted(UiText.F("Failed loads: {0}", plugin.TextureRedirectService.FailedRedirectLoads));
        UiHelpers.Wrapped(UiText.F("Last game path: {0}", plugin.TextureRedirectService.LastGameTexturePath));
        UiHelpers.Wrapped(UiText.F("Replacement path: {0}", plugin.TextureRedirectService.LastReplacementPath));
        if (UiHelpers.SmallButton($"Clear Texture Stats##{id}", "Reset texture redirect counters."))
            plugin.TextureRedirectService.ResetStats();
    }

    private void DrawToggle(string label, bool value, Action<bool> setValue)
    {
        var current = value;
        if (UiGui.Checkbox(label, ref current))
        {
            setValue(current);
            SaveAndApply();
        }
    }

    private static void DrawCountRow(string label, int value)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        UiGui.TextUnformatted(label);
        ImGui.TableSetColumnIndex(1);
        UiGui.TextUnformatted(value.ToString(UiText.Current.Culture));
    }

    private static void DrawInfoRow(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        UiGui.TextUnformatted(label);
        ImGui.TableSetColumnIndex(1);
        UiGui.TextUnformatted(value);
    }

    private static void DrawHelperStatus(string label, bool loaded)
    {
        UiHelpers.StatusPill(label, loaded, "LOADED", "MISSING");
    }

    private void ApplyTexturePreset(TextureRedirectScope scope, TextureReplacementAsset asset)
    {
        var cfg = plugin.Configuration;
        cfg.PluginEnabled = true;
        cfg.TextureRedirectEnabled = true;
        cfg.TextureRedirectScope = scope;
        cfg.TextureReplacementAsset = asset;
        cfg.HideNonPartyPlayers = false;
        cfg.HideNonPartyPets = false;
        cfg.HideNonPartyChocobos = false;
        cfg.HideNonPartyMinions = false;
        SaveAndApply();
        plugin.UpdateDtrBar();
    }

    private void SaveAndApply(bool updateDtr = false)
    {
        plugin.Configuration.Save();
        plugin.ApplyConfiguration();
        if (updateDtr)
            plugin.UpdateDtrBar();
    }

    private static string DtrModeLabel(int mode)
        => mode switch
        {
            1 => "Icon + DPS",
            2 => "Icon only",
            _ => "Text status",
        };

    private static bool IsPluginLoaded(string internalName)
    {
        try
        {
            return Plugin.PluginInterface.InstalledPlugins.Any(plugin =>
                string.Equals(plugin.InternalName, internalName, StringComparison.OrdinalIgnoreCase) &&
                plugin.IsLoaded);
        }
        catch
        {
            return false;
        }
    }
}
