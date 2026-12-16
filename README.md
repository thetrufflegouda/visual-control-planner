# Visual Control Planner

[![Download for Windows](docs/downloads/windows.svg)](https://github.com/thetrufflegouda/visual-control-planner/releases/download/v1.5/VCP-1.5-Windows-x64.zip)

Visual Control Planner is an open source Windows app for mapping flight and space sim controls. Choose your devices, select controls on their photos, and assign game actions. Use physical controllers, a virtual joystick (vJoy), or an emulated Xbox 360 gamepad.

[Screenshots](#screenshots) · [Light mode](#light-mode) · [vJoy editors](#editing-vjoy-controls) · [Features](#features) · [Supported games](#supported-games) · [Download and install](#download-and-install) · [Changelog](CHANGELOG.md)

## Screenshots

### Main planner in dark mode

![Visual Control Planner with a Star Citizen plan loaded and a VKB Gunfighter control selected](media/screenshots/main-planner.png)

In this Star Citizen plan, pressing the red A2 button sends vJoy button 8 to request landing.

### Light mode

Use the sun or moon in the lower left to switch themes. Here’s the same Star Citizen plan in light mode, with A2 still selected.

![Light mode in Visual Control Planner showing the VKB A2 button assigned to Request Landing through vJoy button 8](media/screenshots/main-planner-light.png)

### Moving bindings to another controller

Add the new device to your plan, select the old one and click **Migrate controls…**. Choose the source and destination layers, drag controls between the photos, then choose **Move bindings**. The original device keeps any bindings you leave behind.

![Migrate controls from a VKB Gunfighter to a VIRPIL Constellation, with a separate shift layer selector for each grip](media/screenshots/migrate-controls.png)

### Binding diagram

![VKB Gunfighter binding diagram showing the grip face and side views with their assigned actions](media/screenshots/binding-diagram.png)

Keep **Binding diagram…** open beside your game. Switch controllers using the photo strip, search for an action, or click a number on a busy layout to highlight its assignment. The diagram updates as you edit the plan. Use **Export to PDF** to print every controller in plan order, with all its views on one page.

### Device library

![Manufacturer and model browser](media/screenshots/device-library.png)

You can browse a large library of flight sim gear by manufacturer, save the devices you own to **My Devices**, and create, save, and load plans that include whichever hardware you use for that game.

### My Devices

![My Devices displaying saved controller layouts](media/screenshots/my-devices.png)

Open **My Devices** to find the gear you've saved and add it to another plan.

### Custom controller editor

![The custom controller editor showing a button box with rotary and toggle controls](media/screenshots/custom-controller-editor.png)

VCP also supports creating custom devices in an editor for anyone with homebrewed controller hardware. Lay out the controls on a snap grid, resize or rotate them, and duplicate parts to match the device you built.

### Editing vJoy controls

In **vJoy Settings**, pick a controller tab and select an input to see where it goes. In this example, tapping and holding the same button send different vJoy buttons.

![vJoy Settings showing stick axes, a tap and hold mapping, and the Edit button](media/screenshots/vjoy-settings.png)

**Combine steps.** Drag steps into the order you want. This throttle uses a response curve before checking whether to hold button 31 or 32.

![VIRPIL throttle remapping with a response curve followed by high and low button holds](media/screenshots/vjoy-remapping.png)

**Tune the curve.** Drag points on the graph and watch the live marker as you move the control. Keep **Symmetric** checked to mirror your edits around the center.

![Symmetric response curve with seven points, a center dead zone, and a live input marker](media/screenshots/vjoy-curve.png)

**Turn one axis into two buttons.** Set separate press and release points so small movements near the threshold won't repeatedly trigger a button. Leave the low thresholds blank to use the same values on both sides.

![High and low button holds with a press threshold of 0.68 and a release threshold of 0.55](media/screenshots/vjoy-thresholds.png)

### vJoy patch bay

![Physical inputs wired to vJoy outputs](media/screenshots/vjoy-patch-bay.png)

The patch bay shows which physical controls route to each vJoy button or axis. You can wire controls individually or start with **Auto-map**.

### Xbox gamepad output

Select **Xbox gamepad** to map your controllers to one virtual Xbox 360 pad. Click a physical control and choose its destination on the right. **ACTIVATE** connects the pad and **DEACTIVATE** disconnects it. VCP leaves game files alone in this mode.

![VCP in light mode with a VKB A2 face button mapped to Xbox A](media/screenshots/xbox-gamepad.png)

## Features

### Creating and sharing plans

Use **Plan → Save shareable copy…** to save a `.vbind` with your assignments, learned inputs, and vJoy routes. VCP omits game file paths and Windows device pairings. Script code and settings travel with the plan, so check them for personal details before sharing. Use **Save plan…** to keep your working copy. You can add devices from the library and plan bindings offline.

Replacing a device with the same model? Use **Plan → Reassign controllers across plans…** to update Windows pairings across your saved plans. For a different model, [move the bindings between controller photos](#moving-bindings-to-another-controller).

### Learning your controls

Click a control on the device photo to see its assignments, or use **Select by input** on a connected controller. The action list keeps your place and dims incompatible actions. Learn a single input or step through a hardware layer. VCP can also read mappings from supported VKB Gunfighter SCG and VIRPIL CM3 configurations.

### Writing bindings to a game

VCP looks for your game and its control profiles. Use **Binding location…** to choose a different installation or file. **Apply to game** writes supported assignments. In vJoy mode, **Activate** starts live remapping and applies supported bindings when the game is ready for updates.

For **Microsoft Flight Simulator 2024**, close the simulator and let it finish syncing before writing bindings. If a controller needs setup, VCP shows which presets to select in the simulator and how to apply them across aircraft. This works for physical controllers and vJoy.

Keep your plan open while playing. When a supported game saves its controls, VCP refreshes the assignments. Changes that match a known physical controller or vJoy route can update the current plan. Use **Save plan…** to keep them.

To bring existing game assignments into a plan, choose **Binding location → Read and apply from binding file**. Fill empty controls or replace assignments on all matched controls. The game file stays unchanged.

**Upgrading from an older plan?** VCP still opens .vbind.json files. Earlier versions could leave applied assignments only in the game. For DCS physical controllers, use **Fill in the blanks** before applying if you want to keep those assignments. Apply clears plain DCS bindings on learned controls that are blank in the plan.

### Live remapping

Use **Auto-map…** to reserve vJoy outputs or map known inputs, including supported hardware-shifted buttons. Edit response curves, axis splits and merges, thresholds, relative axes, pulsed on/off axes, and keyboard outputs in **vJoy settings…**. **Live monitor…** shows physical input and virtual output. You can import compatible mappings from an existing Joystick Gremlin profile.

In vJoy mode you can use **Macro…** for a sequence of keystrokes or **Modes…** to switch between sets of assignments. **Python scripts…** in vJoy settings supports plan scripts and compatible Gremlin plugins. Use **Add Python…** in a route to transform one input. [Read the scripting guide](docs/usage.md#python-scripts) before running a script. Python runs with your Windows permissions. Only run code you trust.

### Custom games

Choose **Custom controls** and point VCP at a game executable or binding file to find actions. You can edit the action list, compare saved files to identify a binding format, or use vJoy in the game’s own binding screen. Direct writes depend on the format VCP can identify.

## Supported games

- DCS World
- Elite Dangerous
- IL-2 Sturmovik Great Battles
- IL-2 Sturmovik Cliffs of Dover Blitz
- Kerbal Space Program
- Microsoft Flight Simulator 2020 and 2024
- Star Citizen
- Star Wars: X-Wing, TIE Fighter, X-Wing vs. TIE Fighter, and X-Wing Alliance (supported Steam and GOG editions)
- Star Wars: Squadrons
- SWG Legends and SWG Restoration
- War Thunder

Profile formats, device setup, and export options vary by game. See [Using VCP](docs/usage.md) for the details and the [hardware inventory](HARDWARE-INVENTORY.md) for model references.

## Download and install

1. Download `VCP-1.5-Windows-x64.zip` using the Windows button at the top of this page.
2. Extract the ZIP and run `VisualControlPlanner.exe`.
3. Keep `Support` and `Install-Drivers.ps1` beside the EXE. The package includes the .NET Desktop Runtime and Python.
4. VCP offers to download and install missing drivers for the output you choose. Virtual joystick uses vJoy and HidHide. Xbox gamepad uses ViGEmBus. Physical controllers need no extra drivers from VCP.

### Checking for updates

VCP checks GitHub at startup and shows a prompt when a newer version is available. Choose **Open GitHub** to see the release and download the ZIP. Choose **Not now** to keep working. You can reopen the release page from **Update available** beside **Binding diagram…**.

Use **Plan → Check for updates…** to check anytime. The prompt below uses 1.6 as an example.

<img src="media/screenshots/plan-menu.png" alt="Plan menu with Check for updates at the bottom" width="228"> <img src="media/screenshots/update-available.png" alt="Example update prompt with Not now and Open GitHub" width="485">

Extract the new ZIP into its own folder and run the new EXE. VCP reopens your working plan from your Windows account. If your Plan menu has no update check, use the Windows download at the top of this page.

## Build from source

Build on Windows with the .NET 8 SDK. Use PowerShell 7 to create the portable ZIP. The packaging step downloads the embedded Windows Python runtime from python.org and verifies its SHA-256 hash. Run the portable build to use Python scripts.

```powershell
dotnet build -c Release
./Publish-Portable.ps1 -Destination dist/VCP-1.5-Windows-x64
```

## License

VCP's source code is licensed under the [MIT License](LICENSE). Product photos, manufacturer marks, and bundled dependencies retain their own terms. See the [third-party notices](THIRD_PARTY_NOTICES.md).
