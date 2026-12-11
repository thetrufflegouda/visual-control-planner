using System.Windows;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    internal void EditNativeModes(Window owner)
    {
        if (_startingNative || SelectedGame is not { } game)
            return;
        var settings = NativeSettings(game);
        if (NativeModesEditor.Edit(owner, settings.Profile, NativeDeviceNames(game), NativeShiftMode) is { } profile)
            ApplyNativeEditorChanges(game, settings with { Profile = profile });
    }
}
