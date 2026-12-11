# Using Visual Control Planner

## Start a plan

1. Setup opens on first launch. You can also use **Plan → New plan…**. Choose your game and select **Physical controllers** or **Virtual joystick (vJoy)**. VCP offers driver setup if you choose vJoy and the drivers are missing.
2. Add detected controllers during setup or use **Add controllers…** to open the library. You can add multiple copies of a model and choose the grip, base, or panels when prompted. VCP pairs unambiguous matches automatically. Use **Pair…** on a controller card to pick a device yourself.
3. Select a control in the hardware viewer, then choose a game action and click **Assign selected action**. Use **Detect input** to learn one input, **Learn all inputs** to step through the controller, or **…** for manual entry. Drag the background sideways to change viewing angles.
4. For physical controllers, connect the devices and choose **Apply to game**. For vJoy, use **Auto-map…** above **vJoy settings…** to set up outputs, then select **ACTIVATE** to start remapping and apply supported game bindings. Use **Apply to game** to write separately or **Binding location…** to check the destination.

**Save plan** writes a `.vbind.json` file with local paths and controller pairings. VCP resumes your last working plan at startup, including unsaved edits.

Use **Plan → Save shareable copy…** to make a copy for someone else. It keeps your planned assignments, learned inputs, custom action names, and vJoy routes. The recipient can pair their controllers and choose their own profiles. Bindings that exist only in game files and custom hardware layouts live in separate files.

When opening a plan that contains network-share or Windows device paths, VCP asks whether to open a copy without saved paths or allow Windows to access those paths.

## vJoy

- **Auto-map…** maps available axes, buttons, and detected hardware-shifted inputs. It keeps existing routes and reserves outputs when inputs still need learning. Use **vJoy settings… → Import Gremlin…** to bring routes from an existing Gremlin profile into the plan.
- Use the vJoy selectors for one control, or open **Patch Bay** to wire inputs to outputs. Physical inputs use learned or reference numbers for sorting. Click a wire or input to select it, hold **Shift** to select a range or **Ctrl** to select individual items, and use **Delete** or **Remove route** to disconnect.
- **Binding location…** shows where VCP will write assignments. **Apply to game** writes them separately from starting remapping. Use **Hide controllers** to choose which physical devices HidHide will hide while remapping.
- To reserve an input as a modifier, choose **Hold to shift** or **Toggle shift**. **Gremlin Shift** shows the software layer and dims routes inherited from its base mode. **Hardware Shift** shows the layer reported by the controller. Give the software Shift control a separate output to override an inherited route.
- **Custom controls** lets you find controls from the game executable, compare binding files, or edit the action list. The actions are saved with the plan.

## Diagrams and custom hardware

**Binding Diagram** stays open and updates as you edit. The hardware views start expanded. Hats use directional callouts and layers have distinct colors. Select a controller or search for an action. **Unplaced inputs** shows saved inputs whose location VCP cannot identify.

Use **Controller tools → Custom controllers…** to lay out a device on a fine grid. Drag a panel or part edge to resize it, use **Rotate 90°** for adjustable parts, and copy and paste to retain size and rotation. Press **Delete** or **Backspace** to remove the selected part. Saved layouts appear in the local device library.

**My Devices** is shared between plans for the current Windows user. The library includes common PlayStation and Xbox controllers. Use **Detect input** for driver-dependent reports. The standard Microsoft XUSB DirectInput driver reports Xbox triggers on one shared axis.

## Game profiles

| Game | Profile notes |
| --- | --- |
| DCS World | VCP scans installed aircraft, including mods, and finds the active Saved Games `.diff.lua` for each paired controller. Choose a different file per device or create one. VCP resolves commands from the install and saved profiles with DCS closed. DCS’s **Make HTML** report can supply identifiers for additional commands. |
| Elite Dangerous | Select the `.binds` preset that contains the controller you want to edit. |
| IL-2 Great Battles | VCP can update the Global `.actions` and `current.map` pair or an aircraft profile already assigned in IL-2. Create and assign new aircraft profiles in IL-2 first. |
| IL-2 Cliffs of Dover Blitz | VCP edits `confUser.ini` or a saved control preset. Confirm the in-game joystick slot for presets that use numbered slots. |
| Kerbal Space Program | Use the game’s settings file to discover actions and available bindings. |
| Microsoft Flight Simulator | Direct edits use compatible controller XML profiles. Microsoft Store and Xbox profiles require Microsoft’s signed `xgamesaveutil.exe` from the Windows PC Game Development Kit. VCP backs up the save, updates the selected containers, and verifies the result with the simulator closed. |
| Star Citizen | Select an exported controls XML. **Default**, **Tap**, **Double Tap**, and **Hold** are available for supported button actions. |
| Star Wars: Squadrons | Select `ProfileOptions_profile_synced`. Register the physical device in the game first so the file contains the HOTAS slot. |
| Star Wars: X-Wing and TIE Fighter series | VCP selects the writer for the Steam edition. Available mappings and button counts depend on the edition. |
| SWG Legends and Restoration | VCP writes flight controls to the character’s `_space.inp`. Select the corresponding joystick in the SWG launcher. |
| War Thunder | Use an exported `.blk` or the active `machine.blk` if it matches the game’s `last` copy. The preset needs a recognized device map. **Tap**, **Double Tap**, and **Hold** are available for button assignments. |

## Portable folder

Open `VisualControlPlanner.exe` and keep `Support` and `Install-Drivers.ps1` beside it. The Windows package includes the .NET Desktop Runtime. Use the optional driver setup for vJoy remapping and HidHide.

## Privacy

VCP has no telemetry or analytics. It stores your working plan, device library preferences, and custom layouts under `%LOCALAPPDATA%\VisualControlsBinder`. Native game profiles, Gremlin profiles, and recovery backups can contain account, character, or controller details. Keep those files private when sharing a plan.

Microsoft Store and Xbox Flight Simulator exports invoke the installed Microsoft `xgamesaveutil.exe` tool when you choose that export. VCP stores the recovery copies under `%LOCALAPPDATA%\VisualControlsBinder\Backups`.
