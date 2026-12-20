using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;
using Bounds = FFXIVClientStructs.FFXIV.Common.Math.Bounds;
using IntRectangle = FFXIVClientStructs.FFXIV.Common.Math.IntRectangle;

namespace DPS.Services;

internal sealed unsafe class FreeNativeWindowService : IDisposable
{
    internal const string ChatAddonName = "ChatLog";
    private const string ViewportNamePrefix = "##DpsNativeWindow";
    private const string AppendCommandSignature = "48 89 5C 24 ?? 83 41 68 FF 48 8B DA 4C 8B C9 0F 85";
    private const string PushClipRectSignature = "48 83 EC 28 44 8B 81 ?? ?? ?? ?? 4C 8B DA 4C 8B C9 41 83 F8 07";
    // The native hit test skips units with this bit set. We restore it before dispatching events.
    private const byte IgnoreMouseCollision = 0x80;
    private const int MaximumCommands = 65_536;
    private const int MaximumTextureSize = 16_384;

    private delegate void AppendCommand(AtkContext* context, AtkUICommand* command, ushort order);
    private delegate void PushClipRect(AtkServer* server, IntRectangle* bounds);

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct ClipRectCommand
    {
        [FieldOffset(0)] public AtkUICommand Header;
        [FieldOffset(8)] public uint Push;
        [FieldOffset(12)] public IntRectangle Bounds;
    }

    // The native render queue reads this layout when executing CopySubresourceRegion.
    [StructLayout(LayoutKind.Explicit, Size = 0x78)]
    private struct CopyRegionCommand
    {
        [FieldOffset(0)] public RenderCommandType Type;
        [FieldOffset(8)] public Texture* Destination;
        [FieldOffset(0x14)] public int DestinationX;
        [FieldOffset(0x18)] public int DestinationY;
        [FieldOffset(0x20)] public Texture* Source;
        [FieldOffset(0x30)] public IntRectangle* Region;
        [FieldOffset(0x38)] public IntRectangle Bounds;
    }

    internal readonly record struct AddonChoice(string Name, string Label);

    private sealed class NativeWindow(string selectionName, AtkUnitBase* addon)
    {
        internal readonly string SelectionName = selectionName;
        internal readonly ushort Id = addon->Id;
        internal readonly nint Address = (nint)addon;
        internal readonly string Key = $"{ViewportNamePrefix}{(nint)addon:X}";
        internal readonly string AddonName = addon->NameString;
        internal Texture* Texture;
        internal IntRectangle Bounds;
        internal IntRectangle CapturedBounds;
        internal NativeWindow? PopupOwner;
        internal Vector2 DesktopPosition;
        internal uint DesktopViewportId;
        internal bool IsTooltip;
        internal bool InvalidRange;
        internal bool UsesMask;
        internal bool Closed;
        internal bool Captured;
        internal bool Presented;
    }

    private readonly record struct DrawRange(NativeWindow Window, int First, int Last);

    private readonly record struct PointerInput(NativeWindow Window, Vector2 Offset, Vector2 GamePosition, MouseButtonFlags Held,
        MouseButtonFlags Pressed, MouseButtonFlags Released, int Wheel);

    [ThreadStatic] private static NativeWindow? collecting;
    [ThreadStatic] private static Stack<NativeWindow?>? parentDraws;
    [ThreadStatic] private static InputData* routedInputData;
    [ThreadStatic] private static NativeWindow? inputWindow;
    [ThreadStatic] private static bool handlingInput;
    [ThreadStatic] private static short routedX;
    [ThreadStatic] private static short routedY;

    private readonly object gate = new();
    private readonly Configuration configuration;
    private readonly IAddonLifecycle lifecycle;
    private readonly HashSet<string> selected;
    private readonly Dictionary<nint, NativeWindow> windows = [];
    private readonly Dictionary<string, Vector2> pendingPositions = new(StringComparer.Ordinal);
    private bool pendingRecovery;
    private readonly Dictionary<nint, NativeWindow> commandOwners = [];
    private readonly List<DrawRange> ranges = [];
    private readonly Queue<PointerInput> pointerActions = new();
    private Hook<AppendCommand>? append;
    private Hook<PushClipRect>? clip;
    private Hook<AtkServer.Delegates.Draw>? draw;
    private Hook<AtkModule.Delegates.HandleInput>? input;
    private Hook<InputData.Delegates.GetAxisInput>? axisInput;
    private Hook<AtkUnitManager.Delegates.GetAddonCollision>? hitTest;
    private bool listening;
    private bool viewportsEnabled;
    private bool allAddons;
    private AtkServer* commandServer;
    private Texture* scratch;
    private Texture* stencil;
    private Texture* backBuffer;
    private uint renderWidth;
    private uint renderHeight;
    private PointerInput? pointer;
    private PointerInput? chatHeaderPress;
    private NativeWindow? pressedWindow;
    private NativeWindow? movingWindow;
    private MouseButtonFlags capturedButtons;
    private Vector2 capturedInputOffset;
    private Vector2 dragOffset;

    // The native renderer consumes these markers synchronously.
    private ClipRectCommand* markers;
    private AtkServer* routeServer;
    private Context* routeContext;
    private CopyRegionCommand* pendingCopy;
    private NativeWindow? redirecting;
    private NativeWindow? scratchOwner;

    internal FreeNativeWindowService(Configuration configuration, IAddonLifecycle lifecycle)
    {
        this.configuration = configuration;
        this.lifecycle = lifecycle;
        allAddons = configuration.SaveEnabledAddonSettings && configuration.FreeNativeWindowAllAddons;
        selected = configuration.SaveEnabledAddonSettings
            ? new(configuration.EnabledNativeAddons, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);
    }

    internal bool Enabled => configuration.FreeNativeWindowEnabled;
    internal bool AllAddons => allAddons;
    internal bool Unavailable { get; private set; }

    internal static bool OwnsViewport(string? name) => name?.StartsWith(ViewportNamePrefix, StringComparison.Ordinal) == true;

    internal int CapturePositions(Dictionary<string, SavedPluginWindowPosition> positions)
    {
        lock (gate)
        {
            var monitors = WindowPlacementService.EnumerateAvailableMonitors();
            var captured = 0;
            foreach (var window in windows.Values.Where(IsPositionable))
            {
                positions[window.AddonName] = PluginWindowLayout.SaveDetached(window.DesktopPosition, window.DesktopViewportId, monitors);
                captured++;
            }
            return captured;
        }
    }

    internal int RestorePositions(IReadOnlyDictionary<string, SavedPluginWindowPosition> positions)
    {
        lock (gate)
        {
            pendingPositions.Clear();
            pendingRecovery = false;
            var monitors = WindowPlacementService.EnumerateAvailableMonitors();
            var main = ImGui.GetMainViewport();
            foreach (var (name, saved) in positions)
            {
                if (!string.IsNullOrEmpty(name) && saved != null)
                    pendingPositions[name] = PluginWindowLayout.ResolvePosition(saved, monitors, main, viewports: true).Position;
            }
            return pendingPositions.Count;
        }
    }

    internal int RecoverPositions()
    {
        lock (gate)
        {
            pendingPositions.Clear();
            pendingRecovery = true;
            var origin = ImGui.GetMainViewport().Pos + Vector2.One;
            foreach (var window in windows.Values.Where(IsPositionable))
                pendingPositions[window.AddonName] = origin;
            return pendingPositions.Count;
        }
    }

    private static bool IsPositionable(NativeWindow window)
        => window.Presented && !window.Closed && window.PopupOwner == null && !window.IsTooltip;

    internal void SetPositionInclusion(bool recovery, bool enabled)
    {
        lock (gate)
        {
            if (recovery)
                configuration.IncludeNativeWindowsInRecovery = enabled;
            else
                configuration.IncludeNativeWindowsInLayout = enabled;
            if (!enabled && pendingRecovery == recovery)
                pendingPositions.Clear();
            configuration.Save();
        }
    }

    internal void Toggle() => SetEnabled(!Enabled);

    internal void SetEnabled(bool enabled, bool save = true)
    {
        lock (gate)
        {
            if (enabled == Enabled && (enabled || !listening)) return;
            if (!enabled) Stop();
            Unavailable = false;
            configuration.FreeNativeWindowEnabled = enabled;
            if (save) configuration.Save();
        }
    }

    internal void SetAllAddons(bool enabled)
    {
        lock (gate)
        {
            allAddons = enabled;
            if (configuration.SaveEnabledAddonSettings)
            {
                configuration.FreeNativeWindowAllAddons = enabled;
                configuration.Save();
            }
        }
    }

    internal bool IsSelected(string name)
    {
        lock (gate) return selected.Contains(name);
    }

    internal void SetSelected(string name, bool enabled)
    {
        lock (gate)
        {
            if (enabled) selected.Add(name);
            else selected.Remove(name);
            if (configuration.SaveEnabledAddonSettings)
            {
                configuration.EnabledNativeAddons = new(selected, StringComparer.Ordinal);
                configuration.Save();
            }
        }
    }

    internal void SetSaveSelections(bool save)
    {
        lock (gate)
        {
            configuration.SaveEnabledAddonSettings = save;
            configuration.FreeNativeWindowAllAddons = save && allAddons;
            configuration.EnabledNativeAddons = save ? new(selected, StringComparer.Ordinal) : new(StringComparer.Ordinal);
            configuration.Save();
        }
    }

    internal List<AddonChoice> GetVisibleAddons()
    {
        lock (gate)
        {
            List<AddonChoice> choices = [];
            var module = RaptureAtkModule.Instance();
            if (module == null || module->AtkModule.AtkUnitManager == null) return choices;
            var manager = module->AtkModule.AtkUnitManager;
            var entries = manager->AllLoadedUnitsList.Entries;
            var count = Math.Min(manager->AllLoadedUnitsList.Count, entries.Length);
            for (var i = 0; i < count; i++)
            {
                AtkUnitBase* addon = entries[i];
                if (!CanDetach(addon) || IsChatLog(addon) || IsSplitChatPanel(addon)) continue;
                var name = addon->NameString;
                if (choices.Exists(choice => choice.Name == name)) continue;
                var component = (AtkComponentWindow*)addon->WindowNode->Component;
                var title = component->UldManager.SearchNodeById(component->TitleTextId);
                var label = title != null && title->Type == NodeType.Text
                    ? ((AtkTextNode*)title)->NodeText.ToString()
                    : name;
                if (string.IsNullOrWhiteSpace(label) || label == name)
                    label = name == "ContentsFinder" ? "Duty Finder" : name;
                choices.Add(new(name, label));
            }
            choices.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Label, right.Label));
            return choices;
        }
    }

    private static bool CanDraw(AtkUnitBase* addon)
        => addon != null && addon->IsReady && addon->IsVisible && addon->RootNode != null;

    private static bool IsChatLog(AtkUnitBase* addon) => addon->Name.StartsWith("ChatLog\0"u8);

    private static bool IsSplitChatPanel(AtkUnitBase* addon)
        // A popped-out tab uses its full panel for hit tests and retains the main chat's HostId.
        => addon->WindowCollisionNode != null && addon->Name.StartsWith("ChatLogPanel_"u8)
            && addon->WindowCollisionNode == ((AddonChatLogPanel*)addon)->PanelCollisionNode;

    private static bool CanDetach(AtkUnitBase* addon)
        => CanDraw(addon) && addon->WindowHeaderCollisionNode != null
            && (IsSplitChatPanel(addon) || addon->HostId == 0 && (IsChatLog(addon)
                || addon->WindowNode != null && addon->WindowNode->Component != null));

    private static AtkUnitBase* GetWindowHost(AtkUnitManager* manager, AtkUnitBase* addon)
        => addon->HostId == 0 || IsSplitChatPanel(addon) ? addon : manager->GetAddonById(addon->HostId);

    internal void Draw()
    {
        lock (gate)
        {
            if (!Enabled) return;
            viewportsEnabled = (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0;
            if (!viewportsEnabled || !AllAddons && selected.Count == 0)
            {
                if (listening) Stop();
                return;
            }
            if (!listening && !Start()) return;

            TrimWindows();
            var mouse = ImGui.GetMousePos();
            NativeWindow? hovered = null;
            foreach (var window in windows.Values)
                if (window.PopupOwner == null)
                    window.Presented = window.Captured && DrawWindow(window, mouse, ref hovered);
            foreach (var window in windows.Values)
                if (window.PopupOwner is { } owner)
                    window.Presented = window.Captured && IsPresented(owner) && DrawWindow(window, mouse, ref hovered);
            ReadPointer(mouse, hovered);
        }
    }

    private bool Start()
    {
        try
        {
            if (append == null)
            {
                var collisionTable = RaptureAtkUnitManager.StaticVirtualTablePointer;
                if (!Plugin.SigScanner.TryScanText(AppendCommandSignature, out var appendAddress)
                    || !Plugin.SigScanner.TryScanText(PushClipRectSignature, out var clipAddress)
                    || collisionTable == null || collisionTable->GetAddonCollision == null
                    || AtkServer.Addresses.Draw.Value == 0 || AtkModule.Addresses.HandleInput.Value == 0
                    || InputData.Addresses.GetAxisInput.Value == 0 || AtkResNode.Addresses.CheckCollisionAtCoords.Value == 0
                    || Context.Addresses.SetRenderTargets.Value == 0 || Context.Addresses.AllocateCommand.Value == 0
                    || Context.Addresses.PushBackCommand.Value == 0 || ThreadLocals.Addresses.NtCurrentTeb.Value == 0
                    || Device.Addresses.CreateTexture2D.Value == 0 || RenderTargetManager.Addresses.Instance.Value == 0
                    || AtkUnitManager.Addresses.GetAddonById.Value == 0
                    || AtkUnitBase.Addresses.GetScaledWidth.Value == 0 || AtkUnitBase.Addresses.GetScaledHeight.Value == 0)
                    throw new InvalidOperationException("Native window detachment bindings are unavailable.");

                append = Plugin.GameInteropProvider.HookFromAddress<AppendCommand>(appendAddress, OnAppendCommand);
                clip = Plugin.GameInteropProvider.HookFromAddress<PushClipRect>(clipAddress, OnPushClipRect);
                draw = Plugin.GameInteropProvider.HookFromAddress<AtkServer.Delegates.Draw>(AtkServer.Addresses.Draw.Value, OnNativeDraw);
                input = Plugin.GameInteropProvider.HookFromAddress<AtkModule.Delegates.HandleInput>(AtkModule.Addresses.HandleInput.Value, OnNativeInput);
                axisInput = Plugin.GameInteropProvider.HookFromAddress<InputData.Delegates.GetAxisInput>(InputData.Addresses.GetAxisInput.Value, OnAxisInput);
                hitTest = Plugin.GameInteropProvider.HookFromAddress<AtkUnitManager.Delegates.GetAddonCollision>(
                    (nint)collisionTable->GetAddonCollision, OnGetAddonCollision);
            }

            append.Enable();
            clip!.Enable();
            draw!.Enable();
            axisInput!.Enable();
            hitTest!.Enable();
            input!.Enable();
            listening = true;
            lifecycle.RegisterListener(AddonEvent.PreDraw, OnAddonDraw);
            lifecycle.RegisterListener(AddonEvent.PostDraw, OnAddonDraw);
            lifecycle.RegisterListener(AddonEvent.PreFinalize, OnAddonClosed);
            lifecycle.RegisterListener(AddonEvent.PostHide, OnAddonClosed);
            return true;
        }
        catch (Exception error)
        {
            Stop();
            DisposeHooks();
            Unavailable = true;
            configuration.FreeNativeWindowEnabled = false;
            configuration.Save();
            Plugin.Log.Error(error, "[DPS] Free Native Window could not start.");
            return false;
        }
    }

    private bool DrawWindow(NativeWindow window, Vector2 mouse, ref NativeWindow? hovered)
    {
        var start = PositionOf(window.CapturedBounds);
        var size = SizeOf(window.CapturedBounds);
        var owner = window.PopupOwner;
        var windowClass = new ImGuiWindowClass(parentViewportId: owner?.DesktopViewportId ?? 0,
            viewportFlagsOverrideSet: ImGuiViewportFlags.NoAutoMerge
            | ImGuiViewportFlags.NoDecoration | ImGuiViewportFlags.NoFocusOnAppearing | ImGuiViewportFlags.NoFocusOnClick);
        if (window.IsTooltip) windowClass.ViewportFlagsOverrideSet |= ImGuiViewportFlags.NoInputs;
        ImGui.SetNextWindowClass(new ImGuiWindowClassPtr(&windowClass));
        if (owner != null)
            ImGui.SetNextWindowPos(owner.DesktopPosition + start - PositionOf(owner.CapturedBounds), ImGuiCond.Always);
        else if (movingWindow == window && ImGui.IsMousePosValid())
            ImGui.SetNextWindowPos(mouse - dragOffset, ImGuiCond.Always);
        else if (pressedWindow == window)
            ImGui.SetNextWindowPos(start - capturedInputOffset, ImGuiCond.Always);
        else if (!window.IsTooltip && pendingPositions.Remove(window.AddonName, out var positionToApply))
            ImGui.SetNextWindowPos(positionToApply, ImGuiCond.Always);
        else
            ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + start, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollWithMouse;
        if (window.IsTooltip) flags |= ImGuiWindowFlags.NoInputs;
        var visible = ImGui.Begin(window.Key, flags);
        try
        {
            var viewport = ImGui.GetWindowViewport();
            if (!visible || viewport.ID == ImGui.GetMainViewport().ID) return false;

            var position = ImGui.GetWindowPos();
            window.DesktopPosition = position;
            window.DesktopViewportId = viewport.ID;
            var textureSize = new Vector2(window.Texture->ActualWidth, window.Texture->ActualHeight);
            ImGui.GetWindowDrawList().AddImage(new ImTextureID((nint)window.Texture->D3D11ShaderResourceView),
                position, position + size, Vector2.Zero, size / textureSize);
            var offset = mouse - position;
            if (!window.IsTooltip && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)
                && offset.X >= 0 && offset.X < size.X && offset.Y >= 0 && offset.Y < size.Y)
                hovered = window;
            return true;
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleVar(3);
        }
    }

    private void ReadPointer(Vector2 mouse, NativeWindow? hovered)
    {
        if (movingWindow != null)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) movingWindow = null;
            return;
        }

        var owner = pressedWindow ?? hovered;
        if (owner == null)
        {
            pointer = null;
            return;
        }

        // A resize can change the native origin, so keep the translation from the initial press.
        if (pressedWindow == null)
            capturedInputOffset = PositionOf(owner.CapturedBounds) - owner.DesktopPosition;
        var inside = hovered == owner;
        var held = MouseButtonFlags.None;
        var pressed = MouseButtonFlags.None;
        ReadButton(ImGuiMouseButton.Left, MouseButtonFlags.LBUTTON, inside, ref held, ref pressed);
        ReadButton(ImGuiMouseButton.Right, MouseButtonFlags.RBUTTON, inside, ref held, ref pressed);
        ReadButton(ImGuiMouseButton.Middle, MouseButtonFlags.MBUTTON, inside, ref held, ref pressed);
        var released = capturedButtons & ~held;
        capturedButtons = (capturedButtons | pressed) & held;
        pressedWindow = capturedButtons != MouseButtonFlags.None ? owner : null;
        var wheel = inside ? Math.Sign(ImGui.GetIO().MouseWheel) : 0;
        // A native drag keeps receiving desktop motion and button-up outside its viewport.
        var valid = ImGui.IsMousePosValid();
        var offset = valid ? mouse - owner.DesktopPosition : new Vector2(short.MinValue);
        var position = valid ? mouse + capturedInputOffset : new Vector2(short.MinValue);
        var sample = new PointerInput(owner, offset, position, capturedButtons, pressed, released, wheel);
        pointer = inside || pressedWindow != null
            ? sample with { Pressed = MouseButtonFlags.None, Released = MouseButtonFlags.None, Wheel = 0 }
            : null;
        // Keep both edges when ImGui presents faster than the game consumes input.
        if ((pressed | released) != MouseButtonFlags.None || wheel != 0) pointerActions.Enqueue(sample);
    }

    private static void ReadButton(ImGuiMouseButton button, MouseButtonFlags flag, bool inside,
        ref MouseButtonFlags held, ref MouseButtonFlags pressed)
    {
        if (ImGui.IsMouseDown(button)) held |= flag;
        if (inside && ImGui.IsMouseClicked(button)) pressed |= flag;
    }

    private void OnAddonDraw(AddonEvent phase, AddonArgs args)
    {
        if (phase == AddonEvent.PostDraw)
        {
            collecting = parentDraws != null && parentDraws.TryPop(out var parent) ? parent : null;
            return;
        }

        lock (gate)
        {
            // Some native windows draw children before they finish drawing their own controls.
            (parentDraws ??= new()).Push(collecting);
            collecting = null;
            var addon = args.GetAddonPointer<AtkUnitBase>();
            if (!listening || !viewportsEnabled || !CanDraw(addon)) return;

            var module = RaptureAtkModule.Instance();
            if (module == null || module->AtkModule.AtkServer == null || module->AtkModule.AtkUnitManager == null) return;
            // The game gives tab bodies and inventory grids the ID of the window that hosts them.
            var manager = module->AtkModule.AtkUnitManager;
            var host = GetWindowHost(manager, addon);
            if (host != addon && windows.TryGetValue((nint)addon, out var previous)
                && previous is { SelectionName: ChatAddonName, PopupOwner: null })
                previous.Closed = true;
            NativeWindow? popupOwner = null;
            var isTooltip = false;
            if (!CanDetach(host))
            {
                var ownerId = GetPopupOwnerId(addon, out isTooltip);
                popupOwner = FindPopupOwner(manager, ownerId);
                if (popupOwner == null) return;
                host = addon;
            }
            var address = (nint)host;
            windows.TryGetValue(address, out var window);
            if (window is { Closed: true } && window.Id != host->Id)
            {
                Release(ref window.Texture);
                windows.Remove(address);
                window = null;
            }
            var isChatLog = IsChatLog(host);
            var selectionName = popupOwner?.SelectionName ?? window?.SelectionName;
            selectionName ??= isChatLog || IsSplitChatPanel(host)
                ? ChatAddonName
                : host == addon ? args.AddonName : host->NameString;
            if (!IsSelectionEnabled(selectionName) || !UpdateRenderTarget()) return;

            var width = host->GetScaledWidth(true);
            var height = host->GetScaledHeight(true);
            var root = host->RootNode;
            if (!TryGetBounds(root->ScreenX, root->ScreenY, width, height, out var bounds)) return;
            if (isChatLog) IncludeChatControls((AddonChatLog*)host, ref bounds);

            if (window == null)
            {
                window = new(selectionName, host);
                windows.Add(address, window);
            }
            window.Closed = false;
            window.PopupOwner = popupOwner;
            window.IsTooltip = isTooltip;
            window.Bounds = bounds;
            commandServer = module->AtkModule.AtkServer;
            collecting = window;
        }
    }

    private void IncludeChatControls(AddonChatLog* chat, ref IntRectangle bounds)
    {
        // The tab bar can extend past the message area when chat is narrow.
        var controls = chat->ControlsCollisionNode;
        if (controls == null || AtkResNode.Addresses.GetBounds.Value == 0) return;
        Bounds nativeBounds = default;
        controls->GetBounds(&nativeBounds);
        if (!TryGetBounds(nativeBounds.Pos1.X, nativeBounds.Pos1.Y, nativeBounds.Width, nativeBounds.Height, out var tabs)) return;
        bounds.Left = Math.Min(bounds.Left, tabs.Left);
        bounds.Top = Math.Min(bounds.Top, tabs.Top);
        bounds.Right = Math.Max(bounds.Right, tabs.Right);
        bounds.Bottom = Math.Max(bounds.Bottom, tabs.Bottom);
    }

    private static ushort GetPopupOwnerId(AtkUnitBase* addon, out bool isTooltip)
    {
        isTooltip = false;
        if (addon->BlockedParentId != 0) return addon->BlockedParentId;
        if (addon->ParentId != 0) return addon->ParentId;

        var stage = AtkStage.Instance();
        if (stage == null || stage->TooltipManager.ParentAddonId == 0) return 0;
        var tooltip = &stage->TooltipManager;
        var interfaces = tooltip->ManagedInterfaces;
        for (var index = 0; index < interfaces.Length; index++)
        {
            if ((tooltip->TooltipType & (1 << index)) == 0) continue;
            AtkManagedInterface* managed = interfaces[index];
            if (managed == null || managed->VirtualTable == null || managed->VirtualTable->GetManagedUnitBase == null
                || managed->GetManagedUnitBase() != addon) continue;
            isTooltip = true;
            return tooltip->ParentAddonId;
        }
        return 0;
    }

    private NativeWindow? FindPopupOwner(AtkUnitManager* manager, ushort ownerId)
    {
        // Hosted tab bodies and submenu chains share the top-level window's desktop offset.
        for (var depth = 0; ownerId != 0 && depth < 8; depth++)
        {
            var addon = manager->GetAddonById(ownerId);
            if (!CanDraw(addon)) break;
            if (windows.TryGetValue((nint)addon, out var window) && window.Id == ownerId && IsPresented(window))
                return window.PopupOwner ?? window;
            if (CanDetach(addon)) break;

            ownerId = addon->HostId != 0 ? addon->HostId : GetPopupOwnerId(addon, out _);
        }
        return null;
    }

    private void OnAddonClosed(AddonEvent phase, AddonArgs args)
    {
        lock (gate)
        {
            if (!windows.TryGetValue(args.Addon.Address, out var window)) return;
            window.Closed = true;
            window.Captured = window.Presented = false;
            if (pointer?.Window == window || pressedWindow == window || movingWindow == window) ClearPointer();
            if (collecting == window) collecting = null;
        }
    }

    private bool UpdateRenderTarget()
    {
        var manager = RenderTargetManager.Instance();
        var current = manager != null ? manager->SwapChainBackBuffer : null;
        if (current == null) return false;
        if (current == backBuffer && renderWidth == current->ActualWidth && renderHeight == current->ActualHeight) return scratch != null;

        backBuffer = current;
        renderWidth = current->ActualWidth;
        renderHeight = current->ActualHeight;
        Release(ref scratch);
        Release(ref stencil);
        if (renderWidth is 0 or > MaximumTextureSize || renderHeight is 0 or > MaximumTextureSize) return false;

        scratch = Texture.CreateTexture2D((int)renderWidth, (int)renderHeight, 1, TextureFormat.B8G8R8A8_UNORM,
            TextureFlags.TextureRenderTarget | TextureFlags.TextureType2D, 0);
        if (scratch != null && scratch->MipRenderTargets != null
            && scratch->MipRenderTargets->D3D11RenderTargetViewOrDepthStencilView != null) return true;
        Release(ref scratch);
        return false;
    }

    private bool TryGetBounds(float x, float y, float width, float height, out IntRectangle bounds)
    {
        bounds = default;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(width) || !float.IsFinite(height)
            || width < 1 || height < 1) return false;
        bounds = new()
        {
            Left = (int)Math.Clamp(MathF.Floor(x), 0, renderWidth),
            Top = (int)Math.Clamp(MathF.Floor(y), 0, renderHeight),
            Right = (int)Math.Clamp(MathF.Ceiling(x + width), 0, renderWidth),
            Bottom = (int)Math.Clamp(MathF.Ceiling(y + height), 0, renderHeight),
        };
        return bounds.Left < bounds.Right && bounds.Top < bounds.Bottom;
    }

    private void OnAppendCommand(AtkContext* context, AtkUICommand* command, ushort order)
    {
        append!.Original(context, command, order);
        if (collecting is not { } window || command == null) return;
        lock (gate)
        {
            if (listening && viewportsEnabled && commandServer != null && *(AtkServer**)context == commandServer)
                commandOwners[(nint)command] = window;
        }
    }

    private void OnNativeDraw(AtkServer* server, bool flags)
    {
        lock (gate)
        {
            if (listening && server == commandServer && !server->IsRenderingToTexture)
            {
                foreach (var window in windows.Values) window.InvalidRange = window.UsesMask = window.Captured = false;
                try
                {
                    if (viewportsEnabled && scratch != null && commandOwners.Count != 0 && DrawDetached(server, flags)) return;
                }
                finally
                {
                    commandOwners.Clear();
                    ranges.Clear();
                }
            }
        }
        draw!.Original(server, flags);
    }

    private bool DrawDetached(AtkServer* server, bool flags)
    {
        var original = server->UICommandList;
        var count = server->UICommandCount;
        if (original == null || count == 0 || count > MaximumCommands) return false;
        var depth = 0;
        var masked = false;
        var first = 0;
        NativeWindow? previous = null;
        for (var index = 0; index < count; index++)
        {
            var command = original[index].Command;
            NativeWindow? owner = null;
            if (command != null) commandOwners.TryGetValue((nint)command, out owner);
            if (owner != previous)
            {
                if (previous != null)
                {
                    previous.InvalidRange |= depth != 0 || masked;
                    ranges.Add(new(previous, first, index - 1));
                }
                if (owner != null) owner.InvalidRange |= depth != 0 || masked;
                first = index;
                previous = owner;
            }

            if (command == null) continue;
            if (command->Type == AtkUICommandType.ClipRect)
                depth += ((ClipRectCommand*)command)->Push != 0 ? 1 : -1;
            if (command->Type == AtkUICommandType.ClipMask && command->Format == AtkUICommandFormat.ClipMask)
            {
                masked = (*(uint*)((byte*)command + 8) & 1) != 0;
                if (owner != null) owner.UsesMask = true;
            }
        }
        if (previous != null)
        {
            previous.InvalidRange |= depth != 0 || masked;
            ranges.Add(new(previous, first, (int)count - 1));
        }
        ranges.RemoveAll(range => range.Window.InvalidRange || range.Window.Closed || !IsWanted(range.Window)
            || !PrepareTexture(range.Window) || range.Window.UsesMask && !PrepareStencil());
        if (ranges.Count == 0) return false;

        // Balanced clip markers flush native batches around each window in a single render pass.
        var staged = ArrayPool<AtkUICommandEntry>.Shared.Rent((int)count + ranges.Count * 4);
        var clipMarkers = ArrayPool<ClipRectCommand>.Shared.Rent(ranges.Count * 2);
        var clipBounds = new IntRectangle { Right = (int)renderWidth, Bottom = (int)renderHeight };
        var pop = new ClipRectCommand { Header = new AtkUICommand { Type = AtkUICommandType.ClipRect } };
        try
        {
            fixed (AtkUICommandEntry* entries = staged)
            fixed (ClipRectCommand* markers = clipMarkers)
            {
                int source = 0, destination = 0;
                for (var index = 0; index < ranges.Count; index++)
                {
                    var range = ranges[index];
                    CopyEntries(original, entries, range.First - source, ref source, ref destination);
                    markers[index * 2] = markers[index * 2 + 1] = new() { Header = pop.Header, Push = 1, Bounds = clipBounds };
                    entries[destination++] = new() { SortKey = original[range.First].SortKey, Command = &markers[index * 2].Header };
                    entries[destination++] = new() { SortKey = original[range.First].SortKey, Command = &pop.Header };
                    CopyEntries(original, entries, range.Last - source + 1, ref source, ref destination);
                    entries[destination++] = new() { SortKey = original[range.Last].SortKey, Command = &markers[index * 2 + 1].Header };
                    entries[destination++] = new() { SortKey = original[range.Last].SortKey, Command = &pop.Header };
                }
                CopyEntries(original, entries, (int)count - source, ref source, ref destination);

                routeServer = server;
                this.markers = markers;
                server->UICommandList = entries;
                server->UICommandCount = (uint)destination;
                try { draw!.Original(server, flags); }
                finally
                {
                    if (redirecting != null) EndCapture();
                    server->UICommandList = original;
                    server->UICommandCount = count;
                    this.markers = null;
                    routeServer = null;
                    scratchOwner = null;
                }
            }
        }
        finally
        {
            ArrayPool<AtkUICommandEntry>.Shared.Return(staged);
            ArrayPool<ClipRectCommand>.Shared.Return(clipMarkers);
        }
        return true;
    }

    private static void CopyEntries(AtkUICommandEntry* original, AtkUICommandEntry* entries, int count,
        ref int source, ref int destination)
    {
        new ReadOnlySpan<AtkUICommandEntry>(original + source, count)
            .CopyTo(new Span<AtkUICommandEntry>(entries + destination, count));
        source += count;
        destination += count;
    }

    private bool PrepareTexture(NativeWindow window)
    {
        var width = window.Bounds.Right - window.Bounds.Left;
        var height = window.Bounds.Bottom - window.Bounds.Top;
        if (window.Texture != null && width <= window.Texture->ActualWidth && height <= window.Texture->ActualHeight) return true;
        Release(ref window.Texture);
        window.Texture = Texture.CreateTexture2D(width, height, 1, TextureFormat.B8G8R8A8_UNORM, TextureFlags.TextureType2D, 0);
        if (window.Texture != null && window.Texture->D3D11ShaderResourceView != null
            && window.Texture->ActualWidth >= width && window.Texture->ActualHeight >= height) return true;
        Release(ref window.Texture);
        return false;
    }

    private bool PrepareStencil()
    {
        if (stencil != null) return true;
        stencil = Texture.CreateTexture2D((int)renderWidth, (int)renderHeight, 1, TextureFormat.D24_UNORM_S8_UINT,
            TextureFlags.TextureDepthStencil | TextureFlags.TextureType2D, 0);
        if (stencil != null && stencil->MipRenderTargets != null
            && stencil->MipRenderTargets->D3D11RenderTargetViewOrDepthStencilView != null) return true;
        Release(ref stencil);
        return false;
    }

    private void OnPushClipRect(AtkServer* server, IntRectangle* rect)
    {
        if (server == routeServer && markers != null)
        {
            var distance = (byte*)rect - (byte*)&markers->Bounds;
            if (distance >= 0 && distance < ranges.Count * 2 * sizeof(ClipRectCommand) && distance % sizeof(ClipRectCommand) == 0)
            {
                var marker = (int)(distance / sizeof(ClipRectCommand));
                if ((marker & 1) == 0) BeginCapture(ranges[marker / 2].Window);
                else if (redirecting != null) EndCapture();
            }
        }
        clip!.Original(server, rect);
    }

    private void BeginCapture(NativeWindow window)
    {
        var thread = ThreadLocals.ThreadLocalInstance();
        var context = thread != null ? thread->GraphicsKernelContext : null;
        if (context == null) return;
        var copy = (CopyRegionCommand*)context->AllocateCommand((ulong)sizeof(CopyRegionCommand));
        if (copy == null) return;

        var clearFlags = window.UsesMask ? ClearFlags.Stencil : ClearFlags.None;
        if (!window.Captured) clearFlags |= ClearFlags.Color;
        var clear = clearFlags != ClearFlags.None
            ? (RenderCommandClear*)context->AllocateCommand((ulong)sizeof(RenderCommandClear))
            : null;
        if (clearFlags != ClearFlags.None && clear == null) return;

        if (scratchOwner != window && window.Captured)
        {
            // Another panel used the shared target between this window's draw batches.
            var restore = (CopyRegionCommand*)context->AllocateCommand((ulong)sizeof(CopyRegionCommand));
            if (restore == null) return;
            var bounds = window.Bounds;
            var panel = new IntRectangle { Right = bounds.Right - bounds.Left, Bottom = bounds.Bottom - bounds.Top };
            CopyRegion(context, restore, window.Texture, scratch, panel, bounds.Left, bounds.Top);
        }

        var target = scratch;
        context->SetRenderTargets(1, &target, window.UsesMask ? stencil : null, 0, 0, 0, 0);
        if (clear != null)
        {
            // Allow the desktop to show through pixels the game never paints.
            *clear = new() { Type = RenderCommandType.Clear, ClearFlags = clearFlags };
            context->PushBackCommand(clear);
        }
        pendingCopy = copy;
        routeContext = context;
        redirecting = scratchOwner = window;
    }

    private void EndCapture()
    {
        var window = redirecting!;
        var target = backBuffer;
        routeContext->SetRenderTargets(1, &target, null, 0, 0, 0, 0);
        CopyRegion(routeContext, pendingCopy, scratch, window.Texture, window.Bounds);
        window.CapturedBounds = window.Bounds;
        window.Captured = true;
        pendingCopy = null;
        redirecting = null;
        routeContext = null;
    }

    private static void CopyRegion(Context* context, CopyRegionCommand* copy, Texture* source, Texture* destination,
        IntRectangle region, int x = 0, int y = 0)
    {
        *copy = new()
        {
            Type = RenderCommandType.CopySubresourceRegion, Destination = destination, Source = source,
            Region = &copy->Bounds, Bounds = region, DestinationX = x, DestinationY = y,
        };
        context->PushBackCommand(copy);
    }

    private byte OnNativeInput(AtkModule* module, UIInputData* data, bool padMouseMode)
    {
        lock (gate)
        {
            if (!listening || !viewportsEnabled || data == null || module->AtkUnitManager == null
                || !module->EnableUiInput || padMouseMode)
            {
                ClearPointer();
                return input!.Original(module, data, padMouseMode);
            }

            var sample = pointerActions.TryDequeue(out var action) ? action : pointer;
            var cursor = data->CursorInputs;
            var filtered = data->UIFilteredCursorInputs;
            var oldPositionChanged = data->CursorPositionsChanged;
            var oldButtonsChanged = data->UIFilteredCursorInputsButtonsChanged;
            if (sample is { } routed && IsPresented(routed.Window))
            {
                var bounds = routed.Window.CapturedBounds;
                var size = SizeOf(bounds);
                var inside = routed.Offset.X >= 0 && routed.Offset.Y >= 0 && routed.Offset.X < size.X && routed.Offset.Y < size.Y;
                var x = (short)Math.Clamp(routed.GamePosition.X, short.MinValue, short.MaxValue);
                var y = (short)Math.Clamp(routed.GamePosition.Y, short.MinValue, short.MaxValue);
                if (chatHeaderPress is { } press && press.Window == routed.Window)
                {
                    if ((routed.Released & MouseButtonFlags.LBUTTON) != 0)
                    {
                        chatHeaderPress = null;
                        pointerActions.Enqueue(routed);
                        routed = press;
                        x = (short)press.GamePosition.X;
                        y = (short)press.GamePosition.Y;
                    }
                    else if (Vector2.DistanceSquared(routed.Offset, press.Offset) >= 25)
                    {
                        StartWindowDrag(routed.Window, press.Offset);
                        routed = routed with { Held = 0, Pressed = 0, Released = 0, Wheel = 0 };
                        x = y = short.MinValue;
                    }
                    else
                    {
                        routed = routed with { Held = routed.Held & ~MouseButtonFlags.LBUTTON };
                    }
                }
                else if (inside && routed.Window.PopupOwner == null && (routed.Pressed & MouseButtonFlags.LBUTTON) != 0)
                {
                    var addon = (AtkUnitBase*)routed.Window.Address;
                    AddonCollision collision = default;
                    GetFilteredCollision(module->AtkUnitManager, &collision, x, y, routed.Window);
                    if (routed.Window.SelectionName == ChatAddonName)
                    {
                        // The chat grab area is also a tab. Defer its click until we know whether the pointer moved.
                        var header = addon->WindowHeaderCollisionNode;
                        if (collision.UnitBase != null && header != null && header->CheckCollisionAtCoords(x, y, false))
                        {
                            chatHeaderPress = new(routed.Window, routed.Offset, routed.GamePosition, MouseButtonFlags.LBUTTON,
                                MouseButtonFlags.LBUTTON, MouseButtonFlags.None, 0);
                            routed = routed with { Held = routed.Held & ~MouseButtonFlags.LBUTTON,
                                Pressed = routed.Pressed & ~MouseButtonFlags.LBUTTON };
                        }
                    }
                    else if (collision.UnitBase == addon && IsHeader(addon, collision.CollisionNode, x, y))
                    {
                        StartWindowDrag(routed.Window, routed.Offset);
                        routed = routed with { Held = 0, Pressed = 0, Released = 0, Wheel = 0 };
                        x = y = short.MinValue;
                    }
                }

                data->CursorInputs = data->UIFilteredCursorInputs = new CursorInputData
                {
                    PositionX = x, PositionY = y, IsGameWindowFocused = true, MouseWheel = routed.Wheel,
                    MouseButtonHeldFlags = routed.Held, MouseButtonPressedFlags = routed.Pressed,
                    MouseButtonReleasedFlags = routed.Released, MouseButtonHeldThrottledFlags = routed.Released,
                };
                data->CursorPositionsChanged = true;
                data->UIFilteredCursorInputsButtonsChanged = (routed.Pressed | routed.Released) != MouseButtonFlags.None;
                routedInputData = &data->InputData;
                routedX = x;
                routedY = y;
                inputWindow = routed.Window;
            }

            handlingInput = true;
            try { return input!.Original(module, data, padMouseMode); }
            finally
            {
                handlingInput = false;
                if (routedInputData != null)
                {
                    routedInputData = null;
                    inputWindow = null;
                    data->CursorInputs = cursor;
                    data->UIFilteredCursorInputs = filtered;
                    data->CursorPositionsChanged = oldPositionChanged;
                    data->UIFilteredCursorInputsButtonsChanged = oldButtonsChanged;
                }
            }
        }
    }

    private int OnAxisInput(InputData* data, int axis)
    {
        // Native UI mouse position is read from these processed axes.
        if (data == routedInputData && axis is 0 or 1) return axis == 0 ? routedX : routedY;
        return axisInput!.Original(data, axis);
    }

    private void OnGetAddonCollision(AtkUnitManager* manager, AddonCollision* result, short x, short y)
    {
        if (handlingInput) GetFilteredCollision(manager, result, x, y, inputWindow);
        else hitTest!.Original(manager, result, x, y);
    }

    private void GetFilteredCollision(AtkUnitManager* manager, AddonCollision* result, short x, short y, NativeWindow? owner)
    {
        hitTest!.Original(manager, result, x, y);
        if (result == null || result->UnitBase == null || !ShouldSkip(manager, result->UnitBase, owner)) return;

        var entries = manager->AllLoadedUnitsList.Entries;
        var count = Math.Min(manager->AllLoadedUnitsList.Count, entries.Length);
        var changed = stackalloc AtkUnitBase*[count];
        var changedCount = 0;
        try
        {
            for (var index = 0; index < count; index++)
            {
                AtkUnitBase* addon = entries[index];
                if (addon == null || (addon->Flags1A3 & IgnoreMouseCollision) != 0 || !ShouldSkip(manager, addon, owner)) continue;
                addon->Flags1A3 |= IgnoreMouseCollision;
                changed[changedCount++] = addon;
            }

            // Keep native control hit tests and modal restrictions in charge.
            *result = default;
            hitTest.Original(manager, result, x, y);
            if (result->UnitBase != null && ShouldSkip(manager, result->UnitBase, owner)) *result = default;
        }
        finally
        {
            for (var index = 0; index < changedCount; index++)
                changed[index]->Flags1A3 &= unchecked((byte)~IgnoreMouseCollision);
        }
    }

    private bool ShouldSkip(AtkUnitManager* manager, AtkUnitBase* addon, NativeWindow? owner)
    {
        if (owner != null) return owner.Address != (nint)addon && (addon->HostId != owner.Id || IsSplitChatPanel(addon));
        var host = GetWindowHost(manager, addon);
        return windows.TryGetValue((nint)host, out var window) && IsPresented(window);
    }

    private static bool IsHeader(AtkUnitBase* addon, AtkCollisionNode* node, short x, short y)
    {
        var header = addon->WindowHeaderCollisionNode;
        return header != null && (node == header || (node == null || node == addon->WindowCollisionNode)
            && header->CheckCollisionAtCoords(x, y, false));
    }

    private bool IsSelectionEnabled(string name) => AllAddons && name != ChatAddonName || selected.Contains(name);

    private bool IsWanted(NativeWindow window)
        => (window.PopupOwner == null || !window.PopupOwner.Closed)
            && IsSelectionEnabled((window.PopupOwner ?? window).SelectionName);
    private bool IsPresented(NativeWindow window)
        => window.Presented && !window.Closed && IsWanted(window)
            && windows.TryGetValue(window.Address, out var current) && current == window;
    private static Vector2 PositionOf(IntRectangle bounds) => new(bounds.Left, bounds.Top);
    private static Vector2 SizeOf(IntRectangle bounds) => new(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);

    private void StartWindowDrag(NativeWindow window, Vector2 offset)
    {
        ClearPointer();
        movingWindow = window;
        dragOffset = offset;
    }

    private void ClearPointer()
    {
        pointer = null;
        chatHeaderPress = null;
        pressedWindow = movingWindow = null;
        capturedButtons = MouseButtonFlags.None;
        pointerActions.Clear();
    }

    private void TrimWindows()
    {
        foreach (var (address, window) in windows)
        {
            if (!window.Closed && IsWanted(window)) continue;
            if (pointer?.Window == window || pressedWindow == window || movingWindow == window) ClearPointer();
            Release(ref window.Texture);
            windows.Remove(address);
        }
        if (windows.Count != 0) return;
        backBuffer = null;
        Release(ref scratch);
        Release(ref stencil);
    }

    private static void Release(ref Texture* texture)
    {
        if (texture != null) texture->DecRef();
        texture = null;
    }

    private void Stop()
    {
        if (listening) lifecycle.UnregisterListener(OnAddonDraw, OnAddonClosed);
        listening = false;
        input?.Disable();
        hitTest?.Disable();
        axisInput?.Disable();
        draw?.Disable();
        clip?.Disable();
        append?.Disable();
        foreach (var window in windows.Values) Release(ref window.Texture);
        windows.Clear();
        commandOwners.Clear();
        collecting = null;
        parentDraws?.Clear();
        ranges.Clear();
        commandServer = null;
        backBuffer = null;
        Release(ref scratch);
        Release(ref stencil);
        ClearPointer();
    }

    private void DisposeHooks()
    {
        input?.Dispose();
        hitTest?.Dispose();
        axisInput?.Dispose();
        draw?.Dispose();
        clip?.Dispose();
        append?.Dispose();
        input = null;
        hitTest = null;
        axisInput = null;
        draw = null;
        clip = null;
        append = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            Stop();
            DisposeHooks();
        }
    }
}
