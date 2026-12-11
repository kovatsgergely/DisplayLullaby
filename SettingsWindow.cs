using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace DisplayLullaby;

internal sealed class SettingsWindow
{
    private readonly AppSettings _settings;
    private readonly Action _onSaved;
    private readonly Action<TrayAction, string> _executeCommand;
    private readonly Action _onCaptureStarted;
    private readonly Action _onCaptureEnded;
    private readonly Action _onClosed;
    private AvaloniaSettingsWindow? _window;
    private int _isOpen;

    public SettingsWindow(
        IntPtr owner,
        AppSettings settings,
        Action onSaved,
        Action<TrayAction, string> executeCommand,
        Action onCaptureStarted,
        Action onCaptureEnded,
        Action onClosed)
    {
        _settings = settings;
        _onSaved = onSaved;
        _executeCommand = executeCommand;
        _onCaptureStarted = onCaptureStarted;
        _onCaptureEnded = onCaptureEnded;
        _onClosed = onClosed;
    }

    public bool IsOpen => Volatile.Read(ref _isOpen) != 0;

    public void Show()
    {
        AvaloniaUiHost.Invoke(() =>
        {
            AvaloniaUiHost.ApplySystemTheme();
            if (_window is { } existing)
            {
                if (!existing.IsVisible)
                {
                    existing.Show();
                }

                existing.Activate();
                return;
            }

            _window = new AvaloniaSettingsWindow(
                _settings,
                _onSaved,
                _executeCommand,
                _onCaptureStarted,
                _onCaptureEnded,
                () =>
                {
                    Volatile.Write(ref _isOpen, 0);
                    _window = null;
                    _onClosed();
                });

            Volatile.Write(ref _isOpen, 1);
            _window.Show();
            _window.Activate();
        });
    }

    public void Close()
    {
        AvaloniaUiHost.Invoke(() => _window?.Close());
    }
}

internal sealed class AvaloniaSettingsWindow : Window
{
    private const string StandbyMethodTooltip = "Blackout (OLED): covers this monitor in pure black (turns OLED pixels off with instant wake) while you keep working on another monitor. Press the hotkey again or click the black screen to wake.\n\nDDC/CI standby: puts this monitor into hardware standby until keyboard or mouse input.";
    private const string DdcModeTooltip = "DDC/CI power command used for DDC/CI standby (monitor support varies).";
    private const string WakeDelayTooltip = "Wait this long after waking a DDC-standby display before turning all monitors off (on F9 or Idle monitors off).";
    private const string IdleOffTooltip = "Turn all monitors off with the Windows monitor-off command after this long without keyboard or mouse input. If a display is in temporary DDC standby, wakes it first and hands off cleanly. Skipped while video, a presentation, or a full-screen app keeps the display on. Any input wakes them.";
    private const string StartupTooltip = "Launch DisplayLullaby automatically after you sign in to Windows.";

    private readonly Action _onSaved;
    private readonly Action<TrayAction, string> _executeCommand;
    private readonly Action _onCaptureStarted;
    private readonly Action _onCaptureEnded;
    private readonly Action _onClosed;
    private readonly TextBlock _statusText;
    private readonly Border _statusBox;
    private readonly Button _globalHotkeyButton;
    private readonly Button _primaryHotkeyButton;
    private readonly Button _secondaryHotkeyButton;
    private readonly ComboBox _primaryMethodCombo;
    private readonly ComboBox _secondaryMethodCombo;
    private readonly ComboBox _primaryTargetCombo;
    private readonly ComboBox _secondaryTargetCombo;
    private readonly ComboBox _powerModeCombo;
    private readonly TextBox _wakeDelayTextBox;
    private readonly CheckBox _startupCheckBox;
    private readonly CheckBox _idleOffCheckBox;
    private readonly TextBox _idleOffMinutesTextBox;
    private readonly TargetOption[] _targetOptions;
    private readonly bool _secondaryControlsEnabled;
    private AppSettings _settings;
    private CaptureTarget _captureTarget;
    private Button? _captureTooltipButton;
    private Button? _secondaryTestButton;
    private DateTime _captureStartedUtc;
    private bool _syncingTargetCombos;

    public AvaloniaSettingsWindow(
        AppSettings settings,
        Action onSaved,
        Action<TrayAction, string> executeCommand,
        Action onCaptureStarted,
        Action onCaptureEnded,
        Action onClosed)
    {
        _settings = settings;
        _onSaved = onSaved;
        _executeCommand = executeCommand;
        _onCaptureStarted = onCaptureStarted;
        _onCaptureEnded = onCaptureEnded;
        _onClosed = onClosed;

        Title = "DisplayLullaby settings";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Inter, Segoe UI");
        Background = Palette.WindowBackground;

        _statusText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.StatusText,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        _statusBox = new Border
        {
            IsVisible = false,
            MinHeight = 36,
            Background = Palette.StatusBackground,
            BorderBrush = Palette.StatusBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 7),
            Margin = new Thickness(0, 0, 0, 7),
            Child = _statusText
        };

        _globalHotkeyButton = HotkeyButton(settings.GlobalOffHotkey, () => StartCapture(CaptureTarget.Global));
        _primaryHotkeyButton = HotkeyButton(settings.PrimaryStandbyHotkey, () => StartCapture(CaptureTarget.Primary));
        _secondaryHotkeyButton = HotkeyButton(settings.SecondaryStandbyHotkey, () => StartCapture(CaptureTarget.Secondary));

        var targetOptions = BuildTargetOptions(settings.PrimaryStandbyTarget, settings.SecondaryStandbyTarget);
        _targetOptions = targetOptions;
        _secondaryControlsEnabled = targetOptions.Count(static option => option.IsDetected) != 1;
        _primaryMethodCombo = WithTooltip(Combo(["Blackout (OLED)", "DDC/CI standby"], SerializeStandbyMethod(settings.PrimaryStandbyMethod)), StandbyMethodTooltip);
        _secondaryMethodCombo = WithTooltip(Combo(["Blackout (OLED)", "DDC/CI standby"], SerializeStandbyMethod(settings.SecondaryStandbyMethod)), StandbyMethodTooltip);
        _primaryTargetCombo = TargetCombo(targetOptions, settings.PrimaryStandbyTarget);
        _secondaryTargetCombo = TargetCombo(targetOptions, settings.SecondaryStandbyTarget);
        _powerModeCombo = Combo(["Standby", "Suspend", "PowerOff", "SoftOff"], SerializePowerMode(settings.PowerMode));

        _wakeDelayTextBox = NumberBox(settings.TemporaryStandbyWakeDelaySeconds.ToString(), 52);
        _startupCheckBox = StartupCheckBox();
        _idleOffCheckBox = IdleOffCheckBox(settings.IdleDisplaysOffEnabled);
        _idleOffMinutesTextBox = NumberBox(settings.IdleDisplaysOffMinutes.ToString(), 52);
        _idleOffMinutesTextBox.IsEnabled = settings.IdleDisplaysOffEnabled;
        _idleOffCheckBox.IsCheckedChanged += (_, _) => _idleOffMinutesTextBox.IsEnabled = _idleOffCheckBox.IsChecked == true;

        Content = BuildContent();
        ApplyTargetAvailability();
        EnsureDistinctTargets(primaryChanged: true, showStatus: false);
        _primaryTargetCombo.SelectionChanged += (_, _) => HandleTargetSelectionChanged(primaryChanged: true);
        _secondaryTargetCombo.SelectionChanged += (_, _) => HandleTargetSelectionChanged(primaryChanged: false);
        _startupCheckBox.IsCheckedChanged += (_, _) => ToggleStartupRegistration();
        KeyDown += HandleKeyDown;
        PointerPressed += HandlePointerPressed;
        Deactivated += HandleDeactivated;
        Closed += (_, _) =>
        {
            EndCapture(resumeHotkeys: true);
            _onClosed();
        };
    }

    private Control BuildContent()
    {
        var root = new DockPanel
        {
            LastChildFill = true
        };

        var header = BuildHeader();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var body = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(10, 10, 10, 0)
        };
        body.Children.Add(BuildHotkeyCard());
        body.Children.Add(BuildBehaviorCard());
        body.Children.Add(BuildIdleOffCard());
        body.Children.Add(BuildStartupCard());
        body.Children.Add(BuildDisplaysCard());

        DockPanel.SetDock(body, Dock.Top);
        root.Children.Add(body);

        var footer = BuildFooter();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        return root;
    }

    private Control BuildHeader()
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star)
            },
            Margin = new Thickness(0)
        };

        var icon = new Image
        {
            Width = 44,
            Height = 44,
            Source = LoadBitmapAsset("avares://DisplayLullaby/Assets/settings.png"),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var text = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Children.Add(new TextBlock
        {
            Text = "DisplayLullaby settings",
            FontSize = 21,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.PrimaryText
        });
        text.Children.Add(new TextBlock
        {
            Text = "Hotkeys, standby behavior, and display targets",
            FontSize = 12,
            Foreground = Palette.SecondaryText
        });

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        return new Border
        {
            Background = Palette.HeaderBackground,
            Padding = new Thickness(16, 12, 16, 12),
            Child = grid
        };
    }

    internal static Bitmap LoadBitmapAsset(string assetUri)
    {
        using var stream = AssetLoader.Open(new Uri(assetUri));
        return new Bitmap(stream);
    }

    private Control BuildHotkeyCard()
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(120, GridUnitType.Pixel),
                new ColumnDefinition(74, GridUnitType.Pixel),
                new ColumnDefinition(140, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star)
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            },
            ColumnSpacing = 8,
            RowSpacing = 6
        };

        AddCell(grid, HeaderText("Command"), 0, 0);
        AddCell(grid, HeaderText("Hotkey"), 0, 1);
        AddCell(grid, HeaderText("Mode"), 0, 2);
        AddCell(grid, HeaderText("Target"), 0, 3);
        AddHotkeyRow(grid, 1, "All monitors off", _globalHotkeyButton, null, null);
        AddHotkeyRow(grid, 2, "Primary standby", _primaryHotkeyButton, _primaryMethodCombo, _primaryTargetCombo);
        AddHotkeyRow(grid, 3, "Secondary standby", _secondaryHotkeyButton, _secondaryMethodCombo, _secondaryTargetCombo);

        return Card("Hotkeys", grid);
    }

    private Control BuildBehaviorCard()
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(82, GridUnitType.Pixel),
                new ColumnDefinition(124, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 6
        };

        AddCell(grid, Label("DDC mode", DdcModeTooltip), 0, 0);
        AddCell(grid, WithTooltip(_powerModeCombo, DdcModeTooltip), 0, 1);
        AddCell(grid, WakeDelayGroup(), 0, 3);

        return Card("Standby behavior", grid);
    }

    private Control BuildIdleOffCard()
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(1, GridUnitType.Star)
            },
            ColumnSpacing = 8
        };

        AddCell(grid, WithTooltip(_idleOffCheckBox, IdleOffTooltip), 0, 0);
        AddCell(grid, ValueWithUnit(WithTooltip(_idleOffMinutesTextBox, IdleOffTooltip), "min"), 0, 1);

        return Card("Idle monitors off", grid);
    }

    private Control BuildDisplaysCard()
    {
        var stack = new StackPanel
        {
            Spacing = 4
        };

        foreach (var row in BuildDisplayRows())
        {
            stack.Children.Add(new TextBlock
            {
                Text = row,
                FontSize = 12,
                Foreground = Palette.PrimaryText
            });
        }

        return Card("Detected displays", stack);
    }

    private Control BuildStartupCard()
    {
        return Card("Windows startup", WithTooltip(_startupCheckBox, StartupTooltip));
    }

    private Control BuildFooter()
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(1, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 5,
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            },
            Margin = new Thickness(10, 7, 10, 10)
        };

        AddCell(grid, _statusBox, 0, 0, columnSpan: 6);

        var testPrimary = SecondaryButton("Test primary", () => TestTemporaryStandby(primary: true), 100);
        var testSecondary = SecondaryButton("Test secondary", () => TestTemporaryStandby(primary: false), 118);
        _secondaryTestButton = testSecondary;
        var allOff = SecondaryButton("All off", TurnAllMonitorsOff, 64);
        allOff.Foreground = Palette.WarningText;
        allOff.BorderBrush = Palette.WarningBorder;
        allOff.Background = Palette.WarningBackground;
        var save = PrimaryButton("Save", Save, 68);
        var cancel = SecondaryButton("Cancel", Close, 70);

        AddCell(grid, testPrimary, 1, 0);
        AddCell(grid, testSecondary, 1, 1);
        AddCell(grid, allOff, 1, 2);
        AddCell(grid, save, 1, 4);
        AddCell(grid, cancel, 1, 5);

        return grid;
    }

    internal static Border Card(string title, Control content)
    {
        var stack = new StackPanel
        {
            Spacing = 8
        };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.CardTitleText
        });
        stack.Children.Add(content);

        return new Border
        {
            Background = Palette.SurfaceBackground,
            BorderBrush = Palette.SurfaceBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Child = stack
        };
    }

    internal static TextBlock HeaderText(string text) =>
        new()
        {
            Text = text,
            FontSize = 11,
            Foreground = Palette.PrimaryText
        };

    internal static TextBlock Label(string text) =>
        new()
        {
            Text = text,
            FontSize = 13,
            Foreground = Palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };

    internal static TextBlock Label(string text, string tooltip)
    {
        var label = Label(text);
        return WithTooltip(label, tooltip);
    }

    internal static T WithTooltip<T>(T control, string tooltip)
        where T : Control
    {
        ToolTip.SetTip(control, new TextBlock
        {
            Text = tooltip,
            FontSize = 12,
            Foreground = Palette.PrimaryText,
            MaxWidth = 280,
            TextWrapping = TextWrapping.Wrap
        });
        ToolTip.SetPlacement(control, PlacementMode.Right);
        return control;
    }

    internal static TextBlock Unit(string text) =>
        new()
        {
            Text = text,
            FontSize = 11,
            Foreground = Palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };

    private StackPanel WakeDelayGroup()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(Label("Wake", WakeDelayTooltip));
        panel.Children.Add(WithTooltip(_wakeDelayTextBox, WakeDelayTooltip));
        panel.Children.Add(Unit("sec"));
        return panel;
    }

    internal static StackPanel ValueWithUnit(Control value, string unit)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(value);
        panel.Children.Add(Unit(unit));
        return panel;
    }

    private static Button HotkeyButton(string text, Action click)
    {
        var button = SecondaryButton(text, click, 78);
        button.Foreground = Palette.AccentText;
        button.Background = Palette.AccentBackground;
        button.BorderBrush = Palette.AccentBorder;
        ToolTip.SetPlacement(button, PlacementMode.Right);
        return button;
    }

    internal static Button PrimaryButton(string text, Action click, double minWidth)
    {
        var button = Button(text, click, minWidth);
        button.Background = Palette.PrimaryButtonBackground;
        button.Foreground = Palette.PrimaryButtonText;
        button.BorderBrush = Palette.PrimaryButtonBorder;
        return button;
    }

    internal static Button SecondaryButton(string text, Action click, double minWidth) => Button(text, click, minWidth);

    internal static Button Button(string text, Action click, double minWidth)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = minWidth,
            MinHeight = 30,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 4),
            FontSize = 12
        };
        button.Click += (_, _) => click();
        return button;
    }

    private static ComboBox Combo(string[] items, string selected)
    {
        var combo = new ComboBox
        {
            ItemsSource = items,
            SelectedItem = items.FirstOrDefault(item => item.Equals(selected, StringComparison.OrdinalIgnoreCase)) ?? selected,
            MinHeight = 30,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        return combo;
    }

    private static ComboBox TargetCombo(TargetOption[] items, string selected)
    {
        var combo = new ComboBox
        {
            ItemsSource = items,
            SelectedItem = items.FirstOrDefault(item => item.Value.Equals(selected, StringComparison.OrdinalIgnoreCase)) ?? items.FirstOrDefault(),
            MinHeight = 30,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        return combo;
    }

    internal static TextBox NumberBox(string text, double width) =>
        new()
        {
            Text = text,
            Width = width,
            MinHeight = 30,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4)
        };

    private static CheckBox StartupCheckBox() =>
        new()
        {
            Content = new TextBlock
            {
                Text = "Start DisplayLullaby when I sign in to Windows",
                FontSize = 13,
                Foreground = Palette.PrimaryText,
                VerticalAlignment = VerticalAlignment.Center
            },
            IsChecked = StartupRegistration.IsEnabled,
            VerticalAlignment = VerticalAlignment.Center
        };

    private static CheckBox IdleOffCheckBox(bool isChecked) =>
        new()
        {
            Content = new TextBlock
            {
                Text = "Turn all monitors off after no input for",
                FontSize = 13,
                Foreground = Palette.PrimaryText,
                VerticalAlignment = VerticalAlignment.Center
            },
            IsChecked = isChecked,
            VerticalAlignment = VerticalAlignment.Center
        };

    private static void AddHotkeyRow(Grid grid, int row, string label, Button hotkey, ComboBox? method, ComboBox? target)
    {
        AddCell(grid, Label(label), row, 0);
        AddCell(grid, hotkey, row, 1);
        if (method is not null)
        {
            AddCell(grid, method, row, 2);
        }

        if (target is not null)
        {
            AddCell(grid, target, row, 3);
        }
    }

    internal static void AddCell(Grid grid, Control control, int row, int column, int columnSpan = 1)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        if (columnSpan > 1)
        {
            Grid.SetColumnSpan(control, columnSpan);
        }

        grid.Children.Add(control);
    }

    private void StartCapture(CaptureTarget target)
    {
        _captureTarget = target;
        _captureStartedUtc = DateTime.UtcNow;
        _onCaptureStarted();
        UpdateHotkeyButtons();
        SetStatus(string.Empty);
        ShowCaptureTooltip(target, target switch
        {
            CaptureTarget.Global => "Press a key for all monitors off.",
            CaptureTarget.Primary => "Press a key for primary standby.",
            CaptureTarget.Secondary => "Press a key for secondary standby.",
            _ => "Press a key."
        });
        Focus();
    }

    private void EndCapture(bool resumeHotkeys)
    {
        if (_captureTarget == CaptureTarget.None)
        {
            return;
        }

        HideCaptureTooltip();
        _captureTarget = CaptureTarget.None;
        UpdateHotkeyButtons();
        if (resumeHotkeys)
        {
            _onCaptureEnded();
        }
    }

    private void ShowCaptureTooltip(CaptureTarget target, string message)
    {
        HideCaptureTooltip();
        var button = CaptureButton(target);
        if (button is null)
        {
            return;
        }

        ToolTip.SetTip(button, message);
        ToolTip.SetIsOpen(button, true);
        _captureTooltipButton = button;
    }

    private void HideCaptureTooltip()
    {
        if (_captureTooltipButton is null)
        {
            return;
        }

        ToolTip.SetIsOpen(_captureTooltipButton, false);
        ToolTip.SetTip(_captureTooltipButton, null);
        _captureTooltipButton = null;
    }

    private Button? CaptureButton(CaptureTarget target) =>
        target switch
        {
            CaptureTarget.Global => _globalHotkeyButton,
            CaptureTarget.Primary => _primaryHotkeyButton,
            CaptureTarget.Secondary => _secondaryHotkeyButton,
            _ => null
        };

    private void UpdateHotkeyButtons()
    {
        _globalHotkeyButton.Content = _captureTarget == CaptureTarget.Global ? "Press key" : _settings.GlobalOffHotkey;
        _primaryHotkeyButton.Content = _captureTarget == CaptureTarget.Primary ? "Press key" : _settings.PrimaryStandbyHotkey;
        _secondaryHotkeyButton.Content = _captureTarget == CaptureTarget.Secondary ? "Press key" : _settings.SecondaryStandbyHotkey;
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (_captureTarget != CaptureTarget.None)
        {
            e.Handled = true;
            CaptureKey(e);
            return;
        }

        if (e.Key == Key.Escape)
        {
            Close();
        }
    }

    private void HandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_captureTarget == CaptureTarget.None)
        {
            return;
        }

        EndCapture(resumeHotkeys: true);
        e.Handled = true;
    }

    private void HandleDeactivated(object? sender, EventArgs e)
    {
        if (_captureTarget == CaptureTarget.None ||
            (DateTime.UtcNow - _captureStartedUtc).TotalMilliseconds < 300)
        {
            return;
        }

        EndCapture(resumeHotkeys: true);
    }

    private void CaptureKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SetStatus("Hotkey capture canceled.");
            EndCapture(resumeHotkeys: true);
            return;
        }

        if (IsModifierKey(e.Key))
        {
            return;
        }

        var chord = FormatChord(e);
        if (chord.Length == 0)
        {
            SetStatus("That key cannot be used as a hotkey.");
            return;
        }

        if (!AppConfig.TryValidateHotkeyText(chord, out var warning))
        {
            SetStatus(warning);
            return;
        }

        _settings = _captureTarget switch
        {
            CaptureTarget.Global => _settings with { GlobalOffHotkey = chord },
            CaptureTarget.Primary => _settings with { PrimaryStandbyHotkey = chord },
            CaptureTarget.Secondary => _settings with { SecondaryStandbyHotkey = chord },
            _ => _settings
        };

        EndCapture(resumeHotkeys: true);
        SetStatus($"Hotkey set to {chord}.");
    }

    private void ApplyTargetAvailability()
    {
        _secondaryHotkeyButton.IsEnabled = _secondaryControlsEnabled;
        _secondaryMethodCombo.IsEnabled = _secondaryControlsEnabled;
        _secondaryTargetCombo.IsEnabled = _secondaryControlsEnabled;
        if (_secondaryTestButton is not null)
        {
            _secondaryTestButton.IsEnabled = _secondaryControlsEnabled;
        }
    }

    private void HandleTargetSelectionChanged(bool primaryChanged)
    {
        if (_syncingTargetCombos)
        {
            return;
        }

        EnsureDistinctTargets(primaryChanged, showStatus: true);
    }

    private void EnsureDistinctTargets(bool primaryChanged, bool showStatus)
    {
        if (!_secondaryControlsEnabled || _targetOptions.Length < 2)
        {
            return;
        }

        var primaryTarget = SelectedTargetValue(_primaryTargetCombo, _settings.PrimaryStandbyTarget);
        var secondaryTarget = SelectedTargetValue(_secondaryTargetCombo, _settings.SecondaryStandbyTarget);
        if (!primaryTarget.Equals(secondaryTarget, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var selectedTarget = primaryChanged ? primaryTarget : secondaryTarget;
        var replacement = _targetOptions.FirstOrDefault(option =>
            !option.Value.Equals(selectedTarget, StringComparison.OrdinalIgnoreCase));
        if (replacement is null)
        {
            return;
        }

        if (primaryChanged)
        {
            SetSelectedTarget(_secondaryTargetCombo, replacement.Value);
        }
        else
        {
            SetSelectedTarget(_primaryTargetCombo, replacement.Value);
        }

        if (showStatus)
        {
            var slotName = primaryChanged ? "Secondary" : "Primary";
            SetStatus($"{slotName} standby moved to {replacement.Value} to keep targets distinct.");
        }
    }

    private void SetSelectedTarget(ComboBox combo, string value)
    {
        var option = _targetOptions.FirstOrDefault(candidate =>
            candidate.Value.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (option is null)
        {
            return;
        }

        _syncingTargetCombos = true;
        combo.SelectedItem = option;
        _syncingTargetCombos = false;
    }

    private void Save()
    {
        EndCapture(resumeHotkeys: true);
        if (!TryReadSettings(out var settings, out var warning))
        {
            SetStatus(warning);
            return;
        }

        if (!AppConfig.TryValidateSettings(settings, out warning))
        {
            SetStatus(warning);
            return;
        }

        AppConfig.SaveSettings(settings);
        _settings = settings;
        _onSaved();
        SetStatus("Saved. Hotkeys applied.");
    }

    private bool TryReadSettings(out AppSettings settings, out string warning)
    {
        settings = _settings;
        warning = string.Empty;

        if (!int.TryParse((_wakeDelayTextBox.Text ?? string.Empty).Trim(), out var wakeDelaySeconds))
        {
            warning = "Wake delay seconds must be a number.";
            return false;
        }

        if (!int.TryParse((_idleOffMinutesTextBox.Text ?? string.Empty).Trim(), out var idleOffMinutes))
        {
            warning = "Idle monitors-off minutes must be a number.";
            return false;
        }

        var primaryTarget = SelectedTargetValue(_primaryTargetCombo, _settings.PrimaryStandbyTarget);
        var secondaryTarget = SelectedTargetValue(_secondaryTargetCombo, _settings.SecondaryStandbyTarget);
        var primaryMethod = ParseStandbyMethod(_primaryMethodCombo.SelectedItem as string);
        var secondaryMethod = ParseStandbyMethod(_secondaryMethodCombo.SelectedItem as string);
        var primaryMonitorId = SelectedTargetMonitorId(_primaryTargetCombo, primaryTarget, _settings.PrimaryStandbyTarget, _settings.PrimaryStandbyMonitorId);
        var secondaryMonitorId = SelectedTargetMonitorId(_secondaryTargetCombo, secondaryTarget, _settings.SecondaryStandbyTarget, _settings.SecondaryStandbyMonitorId);
        var powerMode = ParsePowerMode(_powerModeCombo.SelectedItem as string ?? SerializePowerMode(_settings.PowerMode));

        settings = _settings with
        {
            PrimaryStandbyTarget = primaryTarget,
            SecondaryStandbyTarget = secondaryTarget,
            PrimaryStandbyMethod = primaryMethod,
            SecondaryStandbyMethod = secondaryMethod,
            PrimaryStandbyMonitorId = primaryMonitorId,
            SecondaryStandbyMonitorId = secondaryMonitorId,
            PowerMode = powerMode,
            TemporaryStandbyWakeDelaySeconds = wakeDelaySeconds,
            IdleDisplaysOffEnabled = _idleOffCheckBox.IsChecked == true,
            IdleDisplaysOffMinutes = idleOffMinutes
        };

        return true;
    }

    private void TestTemporaryStandby(bool primary)
    {
        EndCapture(resumeHotkeys: true);
        var target = primary
            ? SelectedTargetValue(_primaryTargetCombo, _settings.PrimaryStandbyTarget)
            : SelectedTargetValue(_secondaryTargetCombo, _settings.SecondaryStandbyTarget);

        if (target.Length == 0)
        {
            target = primary ? "DISPLAY1" : "DISPLAY2";
        }

        var method = ParseStandbyMethod((primary ? _primaryMethodCombo : _secondaryMethodCombo).SelectedItem as string);
        var action = method == DisplayStandbyMethod.Blackout ? TrayAction.Blackout : TrayAction.TemporaryStandby;
        _executeCommand(action, target);
        SetStatus(method == DisplayStandbyMethod.Blackout
            ? (primary ? "Primary blackout toggled." : "Secondary blackout toggled.")
            : (primary ? "Primary standby command sent." : "Secondary standby command sent."));
    }

    private void TurnAllMonitorsOff()
    {
        EndCapture(resumeHotkeys: true);
        _executeCommand(TrayAction.GlobalOff, "all");
        SetStatus("Global monitor-off command sent.");
    }

    private void ToggleStartupRegistration()
    {
        try
        {
            var enabled = _startupCheckBox.IsChecked == true;
            StartupRegistration.SetEnabled(enabled);
            SetStatus(enabled ? "Windows startup enabled." : "Windows startup disabled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not update Windows startup: {ex.Message}");
            _startupCheckBox.IsChecked = StartupRegistration.IsEnabled;
        }
    }

    private static TargetOption[] BuildTargetOptions(params string[] currentValues)
    {
        var options = new List<TargetOption>();

        try
        {
            using var session = MonitorController.OpenSession();
            foreach (var target in session.Targets
                         .OrderBy(static target => MonitorController.GetDisplayNumber(target.DeviceName))
                         .ThenBy(static target => MonitorController.TrimDeviceName(target.DeviceName), StringComparer.OrdinalIgnoreCase))
            {
                var value = MonitorController.TrimDeviceName(target.DeviceName);
                AddOption(options, value, $"{value} - {target.Description}", isDetected: true, target.MonitorId);
            }
        }
        catch
        {
            // The settings UI can still edit existing DISPLAY targets if DDC/CI enumeration fails.
        }

        foreach (var value in currentValues)
        {
            AddOption(options, value, value, isDetected: false, string.Empty);
        }

        if (options.Count == 0)
        {
            AddOption(options, "DISPLAY1", "DISPLAY1", isDetected: false, string.Empty);
            AddOption(options, "DISPLAY2", "DISPLAY2", isDetected: false, string.Empty);
        }

        return options
            .OrderBy(static option => MonitorController.GetDisplayNumber(option.Value))
            .ThenBy(static option => option.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<string> BuildDisplayRows()
    {
        try
        {
            using var session = MonitorController.OpenSession();
            if (session.Targets.Count == 0)
            {
                return ["No DDC/CI displays detected."];
            }

            return session.Targets
                .OrderBy(static target => MonitorController.GetDisplayNumber(target.DeviceName))
                .ThenBy(static target => MonitorController.TrimDeviceName(target.DeviceName), StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .Select(target =>
                {
                    var deviceName = MonitorController.TrimDeviceName(target.DeviceName);
                    return $"{deviceName}  {target.Description}";
                })
                .ToArray();
        }
        catch
        {
            return ["Could not read displays."];
        }
    }

    private static void AddOption(List<TargetOption> options, string value, string label, bool isDetected, string monitorId)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > 0 && !options.Any(option => option.Value.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            options.Add(new TargetOption(trimmed, label.Trim(), isDetected, monitorId));
        }
    }

    private static string SelectedTargetValue(ComboBox combo, string fallback) =>
        combo.SelectedItem switch
        {
            TargetOption option => option.Value.Trim(),
            string text => text.Trim(),
            _ => fallback.Trim()
        };

    private static string SelectedTargetMonitorId(ComboBox combo, string selectedTarget, string previousTarget, string previousMonitorId)
    {
        if (combo.SelectedItem is TargetOption option && option.IsDetected)
        {
            return option.MonitorId;
        }

        return selectedTarget.Equals(previousTarget, StringComparison.OrdinalIgnoreCase)
            ? previousMonitorId
            : string.Empty;
    }

    private static string SerializeStandbyMethod(DisplayStandbyMethod method) =>
        method == DisplayStandbyMethod.Blackout ? "Blackout (OLED)" : "DDC/CI standby";

    private static DisplayStandbyMethod ParseStandbyMethod(string? text) =>
        text is not null && text.StartsWith("Blackout", StringComparison.OrdinalIgnoreCase)
            ? DisplayStandbyMethod.Blackout
            : DisplayStandbyMethod.DdcStandby;

    private static string SerializePowerMode(MonitorPowerMode mode) =>
        mode switch
        {
            MonitorPowerMode.Suspend => "Suspend",
            MonitorPowerMode.PowerOff => "PowerOff",
            MonitorPowerMode.SoftOff => "SoftOff",
            _ => "Standby"
        };

    private static MonitorPowerMode ParsePowerMode(string text) =>
        text switch
        {
            "Suspend" => MonitorPowerMode.Suspend,
            "PowerOff" => MonitorPowerMode.PowerOff,
            "SoftOff" => MonitorPowerMode.SoftOff,
            _ => MonitorPowerMode.Standby
        };

    private static string FormatChord(KeyEventArgs e)
    {
        var key = FormatKey(e.Key);
        if (key.Length == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            parts.Add("Ctrl");
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            parts.Add("Win");
        }

        parts.Add(key);
        return string.Join("+", parts);
    }

    private static string FormatKey(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return key.ToString();
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((int)(key - Key.D0)).ToString();
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            return key.ToString();
        }

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            return "NumPad" + (int)(key - Key.NumPad0);
        }

        return key switch
        {
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Return => "Enter",
            Key.Back => "Backspace",
            Key.Escape => "Esc",
            Key.Pause => "Pause",
            Key.Insert => "Insert",
            Key.Delete => "Delete",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Left => "Left",
            Key.Up => "Up",
            Key.Right => "Right",
            Key.Down => "Down",
            _ => string.Empty
        };
    }

    private static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin;

    private void SetStatus(string text)
    {
        _statusText.Text = text;
        _statusBox.IsVisible = text.Length > 0;
    }

    internal static DisplayLullabyPalette Palette => DisplayLullabyTheme.Current;

    private enum CaptureTarget
    {
        None,
        Global,
        Primary,
        Secondary
    }

    private sealed record TargetOption(string Value, string Label, bool IsDetected, string MonitorId)
    {
        public override string ToString() => Label;
    }
}
