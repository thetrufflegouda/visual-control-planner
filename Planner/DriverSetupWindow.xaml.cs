using System.ComponentModel;
using System.Windows;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

public partial class DriverSetupWindow : Window
{
    private bool _installing;

    internal DriverSetupWindow(Window owner, IReadOnlyList<string> missing, bool resume)
    {
        InitializeComponent();
        Owner = owner;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        Description.Text = "VCP can plan and write bindings directly to supported game files for each physical controller.\n\n" +
            "With vJoy, you can combine several controllers into one virtual joystick. HidHide can hide the physical controllers so a game sees just the virtual joystick.\n\n" +
            $"VCP can download and run setup for {string.Join(" and ", missing)} now.";
        if (resume)
            ContentRendered += Resume;
    }

    private void Resume(object? sender, EventArgs e)
    {
        ContentRendered -= Resume;
        Install(InstallButton, new RoutedEventArgs());
    }

    private async void Install(object sender, RoutedEventArgs e)
    {
        _installing = true;
        InstallButton.IsEnabled = false;
        ContinueButton.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        SetupProgress.Value = 0;
        SetupProgress.IsIndeterminate = true;
        SetupStatus.Text = "Starting driver setup…";
        var completed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            bool restartRequired = await DriverInstallation.InstallAsync(new Progress<(string Stage, string Driver)>(update =>
            {
                if (!_installing)
                    return;
                if (update.Stage == "Installed" && completed.Add(update.Driver))
                    SetupProgress.Value = completed.Count;
                SetupStatus.Text = update.Stage switch
                {
                    "Downloading" => $"Downloading {update.Driver}…",
                    "Installing" => $"Installing {update.Driver}. Complete the Windows setup window.",
                    "Installed" => $"{update.Driver} is installed.",
                    "Restart" => "Windows requires a restart.",
                    _ => SetupStatus.Text
                };
            }));
            Heading.Text = restartRequired ? "Restart required" : "Game controller drivers are ready";
            Description.Text = restartRequired
                ? "Restart Windows to finish setup. Reopen VCP to install any remaining driver."
                : "You can use vJoy as a game output and configure device hiding in VCP.";
            SetupStatus.Text = restartRequired ? "Waiting for Windows restart" : "Setup complete";
            if (!restartRequired)
                SetupProgress.Value = SetupProgress.Maximum;
            InstallButton.Visibility = Visibility.Collapsed;
            ContinueButton.Content = "Done";
        }
        catch (Exception error)
        {
            Heading.Text = "Driver setup needs attention";
            SetupStatus.Text = error.Message;
            InstallButton.Content = "Retry";
            InstallButton.IsEnabled = true;
        }
        finally
        {
            _installing = false;
            SetupProgress.IsIndeterminate = false;
            ContinueButton.IsEnabled = true;
        }
    }

    private void KeepOpenWhileInstalling(object? sender, CancelEventArgs e) => e.Cancel = _installing;
}
