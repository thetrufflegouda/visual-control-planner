using System.Windows;
using System.Windows.Controls;

namespace VisualControlsBinder.Planner;

internal partial class PlanSetupWindow : Window
{
    private readonly Func<Window, BindingPlan, IReadOnlyList<string>> _browse;
    private readonly Func<BindingPlan, IReadOnlyList<string>> _detect;
    private readonly Func<BindingPlan, IReadOnlyList<string>> _detectedNames;
    private readonly List<string> _controllers = [];
    private int _step;

    internal PlanSetupWindow(Window owner, IReadOnlyList<GameTarget> games, GameTarget? current, bool firstLaunch,
        Func<Window, BindingPlan, IReadOnlyList<string>> browse, Func<BindingPlan, IReadOnlyList<string>> detect,
        Func<BindingPlan, IReadOnlyList<string>> detectedNames)
    {
        _browse = browse;
        _detect = detect;
        _detectedNames = detectedNames;
        InitializeComponent();
        Owner = owner;
        Games.ItemsSource = games;
        Games.SelectedItem = current ?? games.FirstOrDefault();
        SkipButton.Content = firstLaunch ? "Skip setup" : "Cancel";
        ShowStep();
    }

    internal BindingPlan Plan { get; } = new();
    internal GameTarget? Game => Games.SelectedItem as GameTarget;
    internal OutputMode Output => PhysicalOutput.IsChecked == true ? OutputMode.DirectToGame : OutputMode.VcpNative;

    private void GameSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Game is not { } game)
            return;
        bool custom = game.Kind == GameKind.CustomVJoy;
        PhysicalOutput.IsEnabled = game.SupportsNativeEditing;
        PhysicalOutput.Visibility = PhysicalHelp.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        PhysicalHelp.Text = game.SupportsNativeEditing
            ? "VCP writes bindings for each connected controller into the game’s settings."
            : "Choose vJoy for this game. You can still bind your physical controller inputs to it.";
        VirtualHelp.Text = custom
            ? "VCP needs to recognize the game’s binding format before it can write bindings directly. vJoy lets you start with a virtual controller that the game can bind."
            : "Combine controller inputs into virtual devices. VCP can set up the drivers when you’re ready to play.";
        PhysicalOutput.IsChecked = game.SupportsNativeEditing && game.DefaultOutput == OutputMode.DirectToGame;
        VirtualOutput.IsChecked = PhysicalOutput.IsChecked != true;
    }

    private void OutputSelected(object sender, RoutedEventArgs e)
    {
        if (NextButton is not null && _step == 1)
            NextButton.IsEnabled = PhysicalOutput.IsChecked == true || VirtualOutput.IsChecked == true;
    }

    private void Back(object sender, RoutedEventArgs e)
    {
        _step--;
        ShowStep();
    }

    private void Next(object sender, RoutedEventArgs e)
    {
        if (_step < 2)
        {
            _step++;
            ShowStep();
        }
        else if (Game is { } game)
        {
            Plan.OutputModes[game.Id] = Output;
            DialogResult = true;
        }
    }

    private void ShowStep()
    {
        StepText.Text = $"Step {_step + 1} of 3";
        StepTitle.Text = _step switch
        {
            0 => "Choose your game",
            1 when Game?.Kind == GameKind.CustomVJoy => "Controller output",
            1 => "Choose how the game sees your controls",
            _ => "Add your controllers"
        };
        GameStep.Visibility = _step == 0 ? Visibility.Visible : Visibility.Collapsed;
        OutputStep.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        ControllerStep.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        BackButton.IsEnabled = _step > 0;
        NextButton.IsEnabled = Game is not null;
        NextButton.Content = _step == 2 ? "Start binding" : "Next";
        if (_step == 2)
            RefreshControllers();
    }

    private void BrowseControllers(object sender, RoutedEventArgs e) => AddControllers(_browse(this, Plan));
    private void AddDetected(object sender, RoutedEventArgs e) => AddControllers(_detect(Plan));

    private void AddControllers(IReadOnlyList<string> added)
    {
        _controllers.AddRange(added);
        RefreshControllers();
    }

    internal void RefreshDetectedControllers()
    {
        if (_step == 2)
            RefreshControllers();
    }

    private void RefreshControllers()
    {
        var detected = _detectedNames(Plan);
        DetectButton.IsEnabled = detected.Count > 0;
        ControllerSummary.Text = detected.Count > 0 ? $"Ready to add: {string.Join(", ", detected)}"
            : _controllers.Count == 0 ? "Choose controllers from the library or start with an empty plan." : "";
        Controllers.ItemsSource = _controllers.ToArray();
        Controllers.Visibility = _controllers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
