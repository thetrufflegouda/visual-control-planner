# Visual Control Planner

[![Download for Windows](docs/downloads/windows.svg)](https://github.com/thetrufflegouda/visual-control-planner/releases/download/v1.1/VCP-1.1-Windows-x64.zip)

Visual Control Planner is an open source Windows app for mapping flight and space sim controls. Choose your devices, select controls on their photos, and assign game actions. Use your physical devices directly or route them through vJoy.

[Screenshots](#screenshots) · [Features](#features) · [Supported games](#supported-games) · [Download and install](#download-and-install) · [Changelog](CHANGELOG.md)

## Screenshots

### Main planner

![Visual Control Planner with a Star Citizen plan loaded and a VKB Gunfighter control selected](media/screenshots/main-planner.png)

A sample plan shows how a physical control routes to vJoy and which game action it sends.

### Binding diagram

![VKB Gunfighter binding diagram showing the grip face and side views with their assigned actions](media/screenshots/binding-diagram.png)

The binding diagram opens in a separate window with all its views expanded, so you can keep it on screen as a visual reference for your devices. It lets you see where your bindings live at a glance, whether you're keeping track of complicated controls or hopping back into a game after an extended break. It also updates in real time as you make changes to your plan.

### Device library

![Manufacturer and model browser](media/screenshots/device-library.png)

You can browse a large library of flight sim gear by manufacturer, save the devices you own to **My Devices**, and create, save, and load plans that include whichever hardware you use for that game.

### My Devices

![My Devices displaying saved controller layouts](media/screenshots/my-devices.png)

Open **My Devices** to find the gear you've saved and add it to another plan.

### Custom controller editor

![The custom controller editor showing a button box with rotary and toggle controls](media/screenshots/custom-controller-editor.png)

VCP also supports creating custom devices in an editor for anyone with homebrewed controller hardware. Lay out the controls on a snap grid, resize or rotate them, and duplicate parts to match the device you built.

### vJoy patch bay

![Physical inputs wired to vJoy outputs](media/screenshots/vjoy-patch-bay.png)

The patch bay shows which physical controls route to each vJoy button or axis. You can wire controls individually or start with **Auto-map**.

## Features

### Creating and sharing plans

Use **Plan → Save shareable copy…** to save a `.vbind.json` with your assignments, learned inputs, and vJoy routes. VCP omits local paths and controller pairings so the recipient can match their own devices and game files. Use **Save plan…** to keep your working copy. You can add devices from the library and plan bindings offline.

### Learning your controls

Click a control on the device photo to see its assignments, or use **Select by input** on a connected controller. Learn a single input or step through a hardware layer. VCP can also read mappings from supported VKB Gunfighter SCG and VIRPIL CM3 configurations.

### Writing bindings to a game

Use **Binding location…** to select the game or binding file. **Apply to game** writes supported assignments. In vJoy mode, **Activate** starts live remapping and applies supported bindings when the game is ready for updates.

### Live remapping

Use **Auto-map…** to reserve vJoy outputs or map known inputs, including supported hardware-shifted buttons. Edit response curves, axis splits and merges, thresholds, relative axes, and keyboard outputs in **vJoy settings…**. **Live monitor…** shows physical input and virtual output. You can import compatible mappings from an existing Joystick Gremlin profile.

### Custom games

Choose **Custom controls** and point VCP at a game executable or binding file to find actions. You can edit the action list, compare saved files to identify a binding format, or use vJoy in the game’s own binding screen. Direct writes depend on the format VCP can identify.

## Supported games

- DCS World
- Elite Dangerous
- IL-2 Sturmovik Great Battles
- IL-2 Sturmovik Cliffs of Dover Blitz
- Microsoft Flight Simulator 2020 and 2024
- Star Citizen
- Star Wars: X-Wing, TIE Fighter, X-Wing vs. TIE Fighter, and X-Wing Alliance (supported Steam editions)
- Star Wars: Squadrons
- SWG Legends and SWG Restoration
- War Thunder

Profile formats, device setup, and export options vary by game. See [Using VCP](docs/usage.md) for the details and the [hardware inventory](HARDWARE-INVENTORY.md) for model references.

## Download and install

1. Download `VCP-1.1-Windows-x64.zip` using the Windows button at the top of this page.
2. Extract the ZIP and run `VisualControlPlanner.exe`.
3. Keep `Support` and `Install-Drivers.ps1` beside the EXE. The package includes the .NET Desktop Runtime.
4. If you choose vJoy and the drivers are missing, VCP offers to install vJoy and HidHide. You can also run the included driver setup script.

## Build from source

Build on Windows with the .NET 8 SDK. Use PowerShell 7 to create the portable ZIP.

```powershell
dotnet build -c Release
./Publish-Portable.ps1 -Destination dist/VCP-Windows-x64
```

To upgrade, extract the new release into its own folder. VCP reopens the working plan from the Windows user’s app data.

## License

VCP's source code is licensed under the [MIT License](LICENSE). Product photos, manufacturer marks, and bundled dependencies retain their own terms. See the [third-party notices](THIRD_PARTY_NOTICES.md).
