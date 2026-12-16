# Using Visual Control Planner

## Start a plan

1. Setup opens on first launch. You can also use **Plan → New plan…**. Choose your game and select **Physical controllers**, **Virtual joystick (vJoy)**, or **Xbox gamepad**. VCP offers driver setup for the selected virtual output when a required driver is missing.
2. Add detected controllers during setup or use **Add controllers…** to open the library. You can add multiple copies of a model and choose the grip, base, or panels when prompted. VCP pairs unambiguous matches automatically. Use **Pair…** on a controller card to pick a device yourself.
3. Select a control in the hardware viewer, then choose a game action and click **Assign selected action**. Use **Detect input** to learn one input, **Learn all inputs** to step through the controller, or **…** for manual entry. Dimmed actions need a different input or output. Switching controls keeps your place in the list. Drag the background sideways to change viewing angles.
4. For physical controllers, connect the devices and choose **Apply to game**. For vJoy, use **Auto-map…** above **vJoy settings…** to set up outputs, then select **ACTIVATE** to start remapping and apply supported game bindings. Use **Apply to game** to write separately or **Binding location…** to check the destination.

For **Xbox gamepad**, select a physical control and click a destination on the gamepad panel. Activate before starting your game. Choose **Set up ViGEmBus…** to install the Xbox driver if needed. **Deactivate** disconnects the emulated Xbox controller and leaves vJoy alone. VCP leaves game files alone in this mode.

Select the original device, click **Migrate controls…**, and pick a second controller already in the plan. Choose layers independently on each side. Drag a control to a free destination. Click a hat to choose an individual direction. Review the moves and choose **Move bindings**. The original device keeps the controls you leave behind. For a replacement of the same model across saved plans, choose **Plan → Reassign controllers across plans…** to change Windows pairings.

The sun or moon at the lower left switches themes. New installations start in dark mode.

Select controllers and use **Add to My Devices** to remember their bases and panels. VCP asks once for each saved setup. Changing tabs or manufacturers drops selections that are no longer visible.

**Save plan** writes a `.vbind` file with local paths and controller pairings. Older `.vbind.json` plans still open. VCP resumes your last working plan at startup, including unsaved edits.

Use **Plan → Save shareable copy…** to make a copy for someone else. It keeps your planned assignments, learned inputs, custom action names, and vJoy routes. The recipient can pair their controllers and choose their own profiles. Applying bindings keeps the assignments in the plan. The copy includes Python source and script settings. Check them for private information before sharing. Custom controller layouts are separate files.

When opening a plan that contains network-share or Windows device paths, VCP asks whether to open a copy without saved paths or allow Windows to access those paths.

On supported VKB Gunfighter SCG grips, VCP reads the button assigned to Shift1 on connection or when you click **Read selected controller mapping**. It marks that control as a hardware shift modifier even when the button sends no separate Windows input.

## Checking for updates

VCP checks GitHub at startup. When a newer version is available, choose **Open GitHub** to see the release page or **Not now** to keep working. The **Update available** button beside **Binding diagram…** opens the same page later.

Use **Plan → Check for updates…** to check manually. If GitHub is unreachable, you can keep planning offline and choose **Retry update check** when you reconnect. To upgrade, download the ZIP from GitHub, extract it into a new folder and run the new EXE.

## vJoy

- **Auto-map…** maps available axes, buttons, and detected hardware-shifted inputs. It keeps existing routes and reserves outputs when inputs still need learning. Use **vJoy settings… → Import Gremlin…** to bring routes from an existing Gremlin profile into the plan.
- Use the vJoy selectors for one control, or open **Patch Bay** to wire inputs to outputs. Physical inputs use learned or reference numbers for sorting. Click a wire or input to select it, hold **Shift** to select a range or **Ctrl** to select individual items, and use **Delete** or **Remove route** to disconnect.
- **Binding location…** shows where VCP will write assignments. **Apply to game** writes them separately from starting remapping. Use **Hide controllers** to choose which physical devices HidHide will hide while remapping. VCP finds the game clients in the selected installation automatically. Use **Override…** for a specific executable or **Choose executable…** if detection fails.
- To reserve an input as a modifier, choose **Hold to shift** or **Toggle shift**. **Software Shift** shows the software layer and dims routes inherited from its base mode. **Hardware Shift** shows the layer reported by the controller. Give the software Shift control a separate output to override an inherited route.
- **Custom controls** lets you find controls from the game executable, compare binding files, or edit the action list. The actions are saved with the plan.

For multiple layouts, use **Modes…** to define a mode and select the mode to edit above the action list. Select a learned button or hat direction and choose **Macro…** to set up keystrokes, hold times, pauses and repeats.

### SpaceMouse

Pair a 3Dconnexion SpaceMouse with its library layout and route the cap through vJoy. VCP reads the six cap axes from the device itself, because games and Joystick Gremlin get them as an ever-growing total. Cap axes can't be assigned with **Physical controllers** as the output. The cap springs back to centre, so use it for rate controls such as look, strafe or throttle changes. VCP warns when a cap axis drives an action that usually holds a setting, such as a throttle; use a **Relative axis** route for those. While a plan is active, VCP hides the SpaceMouse from the game through HidHide when it is installed, and closes 3DxWare so its keyboard and mouse emulation stays out of the game. **Deactivate** starts 3DxWare again. To keep 3DxWare running, untick **Close 3DxWare while this plan is active** in **Hide controllers**. The SpaceMouse Pro layout is checked on a wired Pro.

### Python scripts

In **vJoy Settings → Python scripts**, choose **New or import**. Use the example or import a trusted Python file. **Check settings** reads literal declarations without executing the code. Choose the input devices, buttons, axes or hats and vJoy destinations. **Test** runs one simulated frame after approval. Save the script, save to the plan and save the plan file. Reactivate after changing a script.

For one input, open its route stack and choose **Add Python**. Drag the step before or after other steps. A step returns a new value from `transform(value, ctx)`. Axes range from −1 to 1, buttons use 0 or 1, and hats use hundredths of a degree clockwise from up or −1 for neutral. Curve previews skip Python steps. Check the final output in Live Monitor.

Plan scripts can use multiple devices. Declare ports at the top of the file with `vcp.input("Name", "axis")` and `vcp.output("Target", "button")`. Read the input’s `.value` and call the output’s `.remap(value)` in `on_frame(ctx)`. Plan hats use (x, y) pairs with up equal to (0, 1). Declare settings with `vcp.setting("Gain", 1.0)`. Both callbacks receive `ctx.mode`, `ctx.settings` and elapsed seconds in `ctx.dt`. Keep callbacks short. Use `print()` for the latest message in **Python scripts**. An error or timeout stops remapping.

Gremlin compatibility covers configurable physical inputs, modes, simple settings and declared vJoy destinations using the user_plugin or user_script conventions. Import the Python file separately from profile XML. Scripts that need Gremlin internals, UI tools, keyboard hooks or extra Python packages may require changes. Check optional inputs and test the script before use.

**Only run trusted scripts.** Scripts run with your Windows permissions and can change files, including during a test. Review the code before approving it. Plans include the script source and settings when shared.

## Diagrams and custom hardware

**Binding Diagram** stays open and updates as you edit. Choose a controller from the photo strip or search for an action. On busy layouts, click a number on the photo to highlight its card. Hover over the number or card for full names and assignments. Hats use directional callouts and layers have distinct colors. **Unplaced inputs** shows saved inputs whose location VCP cannot identify.

Choose **Export to PDF** beside **Close** to save every device in plan order, one page per controller with all its views. The PDF includes bindings hidden by the search filter.

Use **Controller tools → Custom controllers…** to lay out a device on a fine grid. Drag a panel or part edge to resize it, use **Rotate 90°** for adjustable parts, and copy and paste to retain size and rotation. Press **Delete** or **Backspace** to remove the selected part. Saved layouts appear in the local device library.

**My Devices** is shared between plans for the current Windows user. The library includes common PlayStation and Xbox controllers. Use **Detect input** for driver-dependent reports. The standard Microsoft XUSB DirectInput driver reports Xbox triggers on one shared axis.

## Game profiles

VCP looks for supported games in Steam libraries, registered installations and common game folders on local drives. It also checks Microsoft Store and Xbox app locations, EA and Origin folders, Epic manifests and GOG records for games available there. **Binding location…** lets you choose a different install or save. If you have more than one copy or account, check that the displayed preset belongs to the one you play.

Keep the plan open while you play. VCP follows changes saved to supported binding files when it can match each changed input to a control. Some games save only when you exit. Use **Save plan** to keep the updates.

Opening or creating a plan leaves existing game assignments out of it. To bring in earlier assignments for physical controllers or vJoy, choose **Binding location → Read and apply from binding file**. **Fill in the blanks** keeps occupied controls. **Overwrite all controls** replaces matched controls, including clearing assignments that are empty in the game. Both choices update the open plan and leave the game file alone.

You can deactivate and reactivate vJoy routes while a game is running. A route can send a button or axis the game already recognizes. To change a Flight Simulator preset from VCP, exit the simulator and wait for sync before applying your bindings.

### Match controller presets in Flight Simulator 2024

Connect your physical controllers and select **Apply to game**. In vJoy mode, **Activate** also writes your bindings. VCP shows a setup guide the first time a preset needs matching. You can reopen it from **Binding location → Match presets**.

1. In MSFS, select an airplane and open **Settings → Controls**. Select each device listed in the guide and choose the **General** and **Airplanes** presets shown for that device. If the guide says **Leave unchanged**, skip that category.
2. Open the gear beside each preset you selected. For General, choose **Apply to all aircraft**. For Airplanes, choose **Apply to all airplanes**. Confirm each change.
3. Leave **Specific** unchanged. After matching all controllers, choose **Save and Back**.

VCP reuses these presets for later writes. If you change presets in MSFS or Windows identifies a controller as a new device, check the selections again. For Microsoft Store saves, VCP checks the saved selections and can give same-named vJoy presets distinct names while preserving their file IDs.

VCP checks installed add-ons when loading the game catalog. Flight Simulator, DCS and IL-2 can supply additional controls through readable profiles and input definitions. Some add-ons expose their actions only in saved presets. Custom game catalogs can include readable definitions from mods and DLC. A listed action needs a matching writable binding in the game to support direct updates.

| Game | Profile notes |
| --- | --- |
| DCS World | VCP scans installed aircraft, including mods, and finds the active Saved Games `.diff.lua` for each paired controller. Choose a different file per device or create one. Exit the simulator before applying. The DCS Launcher can stay open. For physical controllers, Apply clears plain assignments on learned inputs left blank in the plan, including recognized defaults. Unlearned controls and modifier combinations stay untouched. DCS’s **Make HTML** report can supply identifiers for additional commands. |
| Elite Dangerous | VCP follows the active preset version. If different control sections use different presets, choose the `.binds` file for the section you want to update. |
| IL-2 Great Battles | VCP reads `global.actions` without requiring the generated runtime map. It updates Global bindings or the profile assigned to the selected aircraft. Additional profiles can supply action names without importing their assignments. For an installed aircraft that inherits Global, VCP can copy Global into a separate profile and assign it to that aircraft. |
| IL-2 Cliffs of Dover Blitz | VCP updates or creates `confUser.ini` and can edit a saved control preset. Confirm the in-game joystick slot for presets that use numbered slots. |
| Kerbal Space Program | Use the game’s settings file. Joystick buttons 1–20 are supported. For identical device names or unusual axis layouts, use **Learn game bindings** with a sample from the game. |
| Microsoft Flight Simulator | Close the simulator and let saves finish syncing. **Apply to game** matches each physical controller or vJoy by device ID. VCP can create missing presets in a Microsoft Store player save. With an existing Steam player save, select a saved preset for each device and category. If one is missing, save it in the sim first. In 2024, VCP writes General and aircraft category presets, such as Airplane. It leaves individual aircraft presets alone. Use **Landing Gear** for gear up and down. **Input Events (aircraft dependent)** save to General and work on aircraft that provide the event. Use **Binding location…** to choose between existing presets or accounts. If 2024 has a packages folder but no player save, VCP can install defaults for distinct product IDs. Multiple units of one model, including two vJoys, need a player save folder. Check the selected presets when you next launch the simulator. |
| Star Citizen | Use the active controls file or select an exported controls XML. VCP can add new vJoy slots to the active file. Confirm existing slots if the game lists several identical devices. **Default**, **Tap**, **Double Tap**, and **Hold** are available for supported button actions. |
| Star Wars: Squadrons | VCP looks in the Steam or EA settings folder in Documents. It updates or creates `ProfileOptions_profile_synced` and adds controllers to free HOTAS slots. Use one vJoy for game assignments. |
| Star Wars: X-Wing and TIE Fighter series | VCP checks the selected edition in a Steam bundle or an individual GOG installation. In vJoy mode, opening a classic plan configures one vJoy with 28 buttons and a four-way POV. Select **Flight axes** in the Windows editions to route yaw, pitch and throttle, plus roll in Alliance. The DOS editions list turn and pitch under **Flight**. Use the **JOYSTICK / KEYBOARD** switch in the action header to send the game’s keyboard shortcut instead. Keep VCP active for shortcuts. When native slots run out, VCP uses a known shortcut if available. |
| SWG Legends and Restoration | VCP writes flight controls to the character’s `_space.inp`. If it is missing, VCP looks for the same character’s map or a readable default in the installation. Select the corresponding joystick in the SWG launcher. Ground controls use keyboard and mouse bindings. |
| War Thunder | VCP can add devices and controls to an exported `.blk` or a compatible active `machine.blk`. The active file must match the game’s `last` copy. **Tap**, **Double Tap**, and **Hold** are available for button assignments. |

## Portable folder

Open `VisualControlPlanner.exe` and keep `Support` and `Install-Drivers.ps1` beside it. The Windows package includes the .NET Desktop Runtime and embedded Python under `Support/Python`. The optional installer downloads the selected drivers and checks their signatures and file hashes. You can also run `Install-Drivers.ps1 -Driver ViGEmBus` for Xbox output alone. The [final ViGEmBus release](https://github.com/nefarius/ViGEmBus/releases/tag/v1.22.0) is archived and no longer maintained.

## Privacy

VCP has no telemetry or analytics. It stores your working plan, device library preferences, and custom layouts under `%LOCALAPPDATA%\VisualControlsBinder`. Native game profiles, Gremlin profiles, and recovery backups can contain account, character, or controller details. Keep those files private when sharing a plan.

VCP marks updated Microsoft Store Flight Simulator presets for the next game sync. It keeps local recovery copies under `%LOCALAPPDATA%\VisualControlsBinder\Backups`.
