# Dhog Potato System

**Hide the crowd. Gate rendering. Keep the party.**

An experimental Dalamud utility for weak machines. Toggle foreground or background no-render modes, bind safety and mode hotkeys, and save or restore the game window position and size. Debug mode offers crowd suppression for non-party players, pets, chocobos, and minions. Use All Off to restore normal rendering and visibility.

## Principal features

- Debug-only crowd suppression for non-party players, pets, chocobos, and minions, with optional current-target visibility.
- Foreground and background no-render modes with recovery controls.
- Local RenderTrim controls with individually selected operations and optional hotkeys; all start off.
- Configurable safety and mode hotkeys plus DTR status/actions.
- Resolution controls through optional XA Slave IPC or first-party Custom Resolution's native Display, Gameplay, and Common settings, with provider install buttons and a toggle hotkey.
- Display-change recovery and saved game-window position, display, and size controls.
- Guided setup for the All Off hotkey and exact window X/Y placement.

The main and Advanced titlebars have Language, Compact, Transparency and Color
shortcuts beside the packaged DPS icon. The main window's **Appearance** tab
also contains these settings and the **C** compact-mode checkbox. Status and
detailed status are independently saved, both on by default; turning status
off retains the detailed choice. Window opacity defaults to 100%.
English, German, French, Spanish,
Italian, Russian, Japanese, Korean and Simplified Chinese are available across
DPS controls, diagnostics and guided setup. Teal, blue, pink and custom RGB
colours apply to the interface; rendering and recovery status colours retain
their meanings. These preferences use the existing configuration save path.
Compact mode reduces spacing while retaining the same controls and saved choices.
Custom Resolution's embedded settings remain owned by that provider.

## Quick start

1. Enter `/dps` to open the plugin window.
2. Use the **Render** tab only after reading its mode descriptions and safety notes.
3. Open **Hotkeys** and check **All Off** to enable Ctrl+Shift+X, or select **Set Up All Off Hotkey** to choose another shortcut. This safety binding restores rendering and visible actors.
4. Open **Window XY** and select **Set Up Window Position** to detect the FFXIV window, enter an exact X/Y (including negative monitor coordinates), apply it, verify the readback, and choose whether to save position/display auto-load.

Use `/dps debug` to show the **Crowd** tab, its hotkey, and its DTR click action. Crowd Suppression starts off when debug mode opens. Use `/dps debug off` to stop suppression and restore actors hidden by DPS.

In **Hotkeys**, **Window + Size Load** restores the saved size and position each time. Set FFXIV to Windowed to use the separate **Borderless Fullscreen** hotkey on the current monitor. Press **Window + Size Load** to return to the saved placement. The **Window XY** tab shows current and saved placement and has expandable position, size, and saved-monitor editors.

**FNW (Free Native Window)** starts off. Enable it to choose which on-screen game windows detach, or check **All addons** to detach eligible windows as they open. Drag a detached window by its title bar to move it on the desktop. **Save enabled addon settings** remembers your choices between sessions. Bind **Toggle FNW** in **Hotkeys** for quick access.

Check **Detach chat** separately for the main chat window and split chat tabs. Drag the chat tab name itself, such as **General** or **Battle**, to move the panel outside the game window. Use windowed or borderless mode with Dalamud viewports enabled.

Open **Resolution**, select **XA Slave** or **Custom Resolution**, and install the selected provider if needed. XA Slave has its own scale and enable/disable buttons. Its toggle follows successful DPS requests in the current session; changes made directly in XA Slave are not reflected in that toggle state.

Custom Resolution embeds the installed plugin's **Display**, **Gameplay**, and **Common** settings, including **Save and apply**. The first **Enable gameplay scaling** action (or hotkey toggle to on) applies the DPS preset once: display disabled at 1.0x in scale mode; gameplay enabled at 0.05x in scale mode; both stored sizes 1024x1024; Point graphics upscaling; WindowSize display mode; DXVK workaround Off; minimum window size Unchanged; fullscreen fixes and auto-disable on lag enabled; both native hotkeys unbound with no modifier. DPS records completion only after the provider saves successfully. These values are embedded in DPS; no other account's files are read at runtime. Later enables and provider switches preserve saved settings.

Bind **Resolution** in **Hotkeys** for the DPS gameplay toggle. With Custom Resolution, Off sets gameplay to 1.0x and keeps native gameplay scaling enabled so that value takes effect. On restores the last saved gameplay scale remembered during this session. If a new session starts at 1.0x, On uses 0.05x. Display settings stay untouched by the toggle after the initial preset. Use the native **Save and apply** button to commit edits before toggling.

**Advanced options** at the top reveals the non-default foreground frozen-frame choice without changing your saved render mode.

Open **RenderTrim**, select the individual operations you want, then use **Activate selected trims** while DPS is running. Its master, selections, startup restoration/diagnostics and hotkeys are off or unbound by default. Saved selections remain inactive after reload unless you explicitly enable startup restoration. **Revert all trims** preserves selections; **All Off** and **Stop** clear activation requests and release DPS-owned changes. Configure the master, individual-option and revert hotkeys in the tab or **Hotkeys**.

The fourteen-control catalogue shows requested and actual state, availability and failure reasons. Eight native contracts are unverified and remain unavailable: animation, model, VFX, terrain, water, lights, geometry and camera. Supported native operations still require activation checks. Main-view suppression offers **BytePatch** and **DirectFieldWrite**; the separate post-effect patch is redundant under DirectFieldWrite. Suppressive trims pause for the enabled transition/logged-out exceptions, safety frames and recovery pulses. External RenderTrim blocks activation; legacy foreground black-screen mode blocks suppressive trims.

**Working-set eviction** is separately opt-in. It evicts pages immediately and every sixty seconds without freeing allocations; returning pages can hitch, and switching it off cannot reverse an eviction. The upstream Safe/Tradeoff/Risky labels and claimed savings have not been measured on this client. Native visual recovery and performance require user-controlled game acceptance.

Suggestion by **Montigrom**; independently implemented behavior inspired by [thesupporthero/Rendertrim](https://github.com/thesupporthero/Rendertrim). This feature operates only in the current DPS/game process.

## Safety

- Configure **All Off** before relying on no-render modes. It restores normal rendering and shows actors hidden by crowd suppression.
- Foreground and background no-render behavior is experimental. Results and performance impact vary by system.
- Display recovery can pause unsafe foreground state when the display topology changes.
- The window-position wizard never resizes the game window and never changes the size auto-load setting.
- Under **Window XY**, choose a monitor directly from the saved-window dropdown to move the live window and preserve that physical target even if Windows renumbers `DISPLAY` devices.
- Window placement auto-load uses the existing delayed startup safety gate; use **Window XY > Reset This Tab** or `/dps wreset` to clear saved placement and disable both placement and size auto-load.

## Commands

- `/dps` — toggle the main window.
- `/dps roff` — arm background no-render.
- `/dps ron` — disable background no-render.
- `/dps foff` — arm foreground no-render.
- `/dps fon` — disable foreground no-render.
- `/dps debug` — enable session debug mode and open the window.
- `/dps debug off` or `/dps nodebug` — disable session debug mode.
- `/dps ws` — move the plugin window to the top-left.
- `/dps j` — randomize the plugin window within the viewport.
- `/dps wsave` — save the current game-window position, size, and monitor.
- `/dps wload` — restore the saved game-window position/display while preserving current size.
- `/dps wloadall` — restore the saved game-window position/display and size.
- `/dps wreset` — clear saved placement/size and disable placement and size auto-load.

## Install, repository, and support

Dalamud custom repository URL:

```text
https://aethertek.io/x.json
```

- [Dhog Potato System source repository](https://github.com/McVaxius/DPS)
- [Aethertek plugins and guides](https://aethertek.io/)
- [Support development on Ko-fi](https://ko-fi.com/mcvaxius)
