using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace DisplayLullaby;

internal sealed record HelpDisplayRow(string DeviceName, string Description, string Role);

internal sealed record HelpHotkeyRow(string Key, string Description, TrayAction? Action = null, string Target = "");

internal sealed record HelpPopupContent(IReadOnlyList<HelpDisplayRow> Displays, IReadOnlyList<HelpHotkeyRow> Hotkeys);

internal sealed class HelpPopupWindow
{
    private const int DesignDpi = 96;
    private const int MinWidthDips = 330;
    private const int MaxWidthDips = 640;
    internal const string DescriptionText =
        "F9 sends every monitor to Windows standby. F10 and F11 use DDC/CI to put one selected external display in temporary standby. Because DDC/CI can become unreliable after long standby periods, DisplayLullaby hands off to Windows standby after inactivity.";
    private readonly Action<TrayAction, string> _executeCommand;
    private AvaloniaHelpPopupWindow? _window;
    private int _isVisible;

    public HelpPopupWindow(Action<TrayAction, string> executeCommand)
    {
        _executeCommand = executeCommand;
    }

    public bool IsVisible => Volatile.Read(ref _isVisible) != 0;

    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    public void Show(IntPtr owner, HelpPopupContent content)
    {
        AvaloniaUiHost.Invoke(() =>
        {
            AvaloniaUiHost.ApplySystemTheme();
            _window ??= new AvaloniaHelpPopupWindow(MarkHidden, _executeCommand);
            _window.UpdateContent(content);
            _window.PrepareToShow();

            var widthDips = CalculateWidthDips(content);
            var heightDips = CalculateHeightDips(content, widthDips);
            var scale = GetCursorScale();
            var widthPixels = Scale(widthDips, scale);
            var heightPixels = Scale(heightDips, scale);
            var position = CalculatePosition(widthPixels, heightPixels);

            _window.Width = widthDips;
            _window.Height = heightDips;
            _window.Position = new PixelPoint(position.X, position.Y);

            Volatile.Write(ref _isVisible, 1);
            if (!_window.IsVisible)
            {
                _window.Show();
            }

            _window.Activate();
        });
    }

    public void Hide()
    {
        if (!IsVisible && _window is null)
        {
            return;
        }

        AvaloniaUiHost.Invoke(() =>
        {
            if (_window is { } window && window.IsVisible)
            {
                window.HidePopup();
            }
            else
            {
                MarkHidden();
            }
        });
    }

    public void Destroy()
    {
        AvaloniaUiHost.Invoke(() =>
        {
            _window?.Close();
            _window = null;
            MarkHidden();
        });
    }

    private static int CalculateWidthDips(HelpPopupContent content)
    {
        var hotkeyWidth = content.Hotkeys.Count == 0
            ? ActionRowWidth("-", "No hotkeys configured")
            : content.Hotkeys.Max(row => ActionRowWidth(row.Key, row.Description));

        var displayWidth = content.Displays.Count == 0
            ? DisplayRowWidth("-", "No displays are visible right now", string.Empty)
            : content.Displays.Max(row => DisplayRowWidth(row.DeviceName, row.Description, row.Role));

        var contentWidth = Math.Max(260, Math.Max(hotkeyWidth, displayWidth));
        return Math.Clamp(contentWidth + 32, MinWidthDips, MaxWidthDips);
    }

    private void MarkHidden()
    {
        Volatile.Write(ref _isVisible, 0);
        LastHiddenUtc = DateTime.UtcNow;
    }

    private static int CalculateHeightDips(HelpPopupContent content, int widthDips)
    {
        var displayRows = Math.Max(1, content.Displays.Count);
        var hotkeyRows = Math.Max(1, content.Hotkeys.Count);
        const int layoutBufferDips = 12;
        return 100 + CalculateDescriptionHeight(widthDips) + (hotkeyRows * 40) + (displayRows * 32) + layoutBufferDips;
    }

    private static int CalculateDescriptionHeight(int widthDips)
    {
        var availableWidth = Math.Max(180, widthDips - 82);
        var descriptionWidth = EstimateTextWidth(DescriptionText, 12, bold: false);
        var lines = Math.Clamp((int)Math.Ceiling(descriptionWidth / (double)availableWidth), 1, 7);
        return 8 + (lines * 17);
    }

    private static int ActionRowWidth(string key, string description) =>
        30 + Math.Max(54, EstimateTextWidth(key, 13, bold: true) + 18) + EstimateTextWidth(description, 14, bold: false);

    private static int DisplayRowWidth(string deviceName, string description, string role) =>
        44 + 76 + 16 + EstimateTextWidth(description, 13, bold: false) + RoleWidth(role);

    private static int RoleWidth(string role) =>
        string.IsNullOrWhiteSpace(role) ? 0 : 8 + EstimateTextWidth(role, 13, bold: false);

    private static int EstimateTextWidth(string text, int fontSize, bool bold)
    {
        var factor = bold ? 0.62 : 0.57;
        return (int)Math.Ceiling(text.Length * fontSize * factor);
    }

    private static NativeMethods.Point CalculatePosition(int width, int height)
    {
        if (!NativeMethods.GetCursorPos(out var point))
        {
            point = new NativeMethods.Point { X = 0, Y = 0 };
        }

        var work = GetWorkArea(point);
        var x = point.X - width + 24;
        var y = point.Y - height - 14;

        if (y < work.Top + 8)
        {
            y = point.Y + 14;
        }

        var minX = work.Left + 8;
        var minY = work.Top + 8;
        var maxX = Math.Max(minX, work.Right - width - 8);
        var maxY = Math.Max(minY, work.Bottom - height - 8);

        return new NativeMethods.Point
        {
            X = Math.Clamp(x, minX, maxX),
            Y = Math.Clamp(y, minY, maxY)
        };
    }

    private static NativeMethods.Rect GetWorkArea(NativeMethods.Point point)
    {
        var monitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfoEx
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MonitorInfoEx>()
        };

        return monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info)
            ? info.rcWork
            : new NativeMethods.Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
    }

    private static double GetCursorScale()
    {
        var dpi = TryGetCursorMonitorDpi();
        if (dpi < 72 || dpi > 768)
        {
            dpi = DesignDpi;
        }

        return dpi / (double)DesignDpi;
    }

    private static uint TryGetCursorMonitorDpi()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var point))
            {
                return DesignDpi;
            }

            var monitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
            return monitor != IntPtr.Zero
                && NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MdtEffectiveDpi, out var dpiX, out _) == 0
                    ? dpiX
                    : DesignDpi;
        }
        catch (DllNotFoundException)
        {
            return DesignDpi;
        }
        catch (EntryPointNotFoundException)
        {
            return DesignDpi;
        }
    }

    private static int Scale(int dips, double scale) => Math.Max(1, (int)Math.Round(dips * scale));
}

internal sealed class AvaloniaHelpPopupWindow : Window
{
    private readonly Action _onHidden;
    private readonly Action<TrayAction, string> _executeCommand;
    private DateTime _shownUtc = DateTime.MinValue;
    private bool _hiding;

    public AvaloniaHelpPopupWindow(Action onHidden, Action<TrayAction, string> executeCommand)
    {
        _onHidden = onHidden;
        _executeCommand = executeCommand;

        Title = "DisplayLullaby";
        CanResize = false;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        Topmost = true;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Inter, Segoe UI");
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HidePopup();
            }
        };
        PointerPressed += (_, _) =>
        {
            if (!IsOpeningGracePeriod())
            {
                HidePopup();
            }
        };
        Closed += (_, _) => _onHidden();
    }

    public void PrepareToShow()
    {
        _shownUtc = DateTime.UtcNow;
    }

    public void UpdateContent(HelpPopupContent content)
    {
        Content = BuildContent(content);
    }

    public void HidePopup()
    {
        if (_hiding)
        {
            return;
        }

        _hiding = true;
        try
        {
            Hide();
            _onHidden();
        }
        finally
        {
            _hiding = false;
        }
    }

    private Control BuildContent(HelpPopupContent content)
    {
        var stack = new StackPanel
        {
            Spacing = 10
        };
        stack.Children.Add(BuildHeader());
        stack.Children.Add(BuildHotkeys(content.Hotkeys));
        stack.Children.Add(BuildDisplays(content.Displays));

        return new Border
        {
            Padding = new Thickness(16),
            Background = Palette.SurfaceBackground,
            BorderBrush = Palette.SurfaceBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = stack
        };
    }

    private static Control BuildHeader()
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            },
            ColumnSpacing = 12,
            RowSpacing = 2
        };

        var icon = new Image
        {
            Source = LoadBitmapAsset("avares://DisplayLullaby/Assets/DisplayLullaby.png"),
            Width = 38,
            Height = 38,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };

        var title = new TextBlock
        {
            Text = "DisplayLullaby",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };
        var subtitle = new TextBlock
        {
            Text = "Monitor standby shortcuts",
            FontSize = 13,
            Foreground = Palette.MutedText
        };
        var description = new TextBlock
        {
            Text = HelpPopupWindow.DescriptionText,
            FontSize = 12,
            Foreground = Palette.MutedText,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0)
        };
        var closeButton = new Button
        {
            Content = new TextBlock
            {
                Text = "×",
                FontSize = 21,
                Foreground = Palette.MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, -3, 0, 0)
            },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(closeButton, "Close");
        closeButton.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(closeButton) is AvaloniaHelpPopupWindow window)
            {
                window.HidePopup();
            }
        };

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(title, 1);
        Grid.SetColumn(subtitle, 1);
        Grid.SetRow(subtitle, 1);
        Grid.SetColumn(description, 1);
        Grid.SetRow(description, 2);
        Grid.SetColumn(closeButton, 2);
        grid.Children.Add(icon);
        grid.Children.Add(title);
        grid.Children.Add(subtitle);
        grid.Children.Add(description);
        grid.Children.Add(closeButton);
        return grid;
    }

    private Control BuildHotkeys(IReadOnlyList<HelpHotkeyRow> hotkeys)
    {
        var stack = new StackPanel
        {
            Spacing = 6
        };

        if (hotkeys.Count == 0)
        {
            stack.Children.Add(BuildActionRow(new HelpHotkeyRow("-", "No hotkeys configured")));
            return stack;
        }

        foreach (var hotkey in hotkeys)
        {
            stack.Children.Add(BuildActionRow(hotkey));
        }

        return stack;
    }

    private Control BuildActionRow(HelpHotkeyRow hotkey)
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(54, GridUnitType.Pixel),
                new ColumnDefinition(GridLength.Star)
            },
            ColumnSpacing = 10
        };

        var keyPill = new Border
        {
            Width = 48,
            Height = 22,
            Background = Palette.SurfaceBackground,
            BorderBrush = Palette.HelpActionBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = hotkey.Key,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette.AccentText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center
            }
        };

        var text = new TextBlock
        {
            Text = hotkey.Description,
            FontSize = 14,
            Foreground = Palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        Grid.SetColumn(keyPill, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(keyPill);
        grid.Children.Add(text);

        if (hotkey.Action is not { } action)
        {
            return new Border
            {
                Height = 34,
                Background = Palette.HelpActionBackground,
                BorderBrush = Palette.HelpActionBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 5),
                Child = grid
            };
        }

        var button = new Button
        {
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Palette.HelpActionBackground,
            BorderBrush = Palette.HelpActionBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 5),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = grid
        };
        button.Resources["ButtonBackground"] = Palette.HelpActionBackground;
        button.Resources["ButtonBorderBrush"] = Palette.HelpActionBorder;
        button.Resources["ButtonBackgroundPointerOver"] = Palette.HelpActionHoverBackground;
        button.Resources["ButtonBorderBrushPointerOver"] = Palette.HelpActionHoverBorder;
        button.Resources["ButtonBackgroundPressed"] = Palette.StatusBackground;
        button.Resources["ButtonBorderBrushPressed"] = Palette.AccentBorder;

        var target = hotkey.Target;
        button.Click += (_, _) =>
        {
            if (IsOpeningGracePeriod())
            {
                return;
            }

            HidePopup();
            _executeCommand(action, target);
        };

        return button;
    }

    private static Control BuildDisplays(IReadOnlyList<HelpDisplayRow> displays)
    {
        var stack = new StackPanel
        {
            Spacing = 6
        };
        stack.Children.Add(new TextBlock
        {
            Text = "DISPLAYS",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.MutedText,
            Margin = new Thickness(0, 2, 0, 0)
        });

        if (displays.Count == 0)
        {
            stack.Children.Add(BuildDisplayRow("-", "No displays are visible right now", string.Empty));
            return stack;
        }

        foreach (var display in displays)
        {
            stack.Children.Add(BuildDisplayRow(display.DeviceName, display.Description, display.Role));
        }

        return stack;
    }

    private static Control BuildDisplayRow(string deviceName, string description, string role)
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(76, GridUnitType.Pixel),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 8
        };

        var device = new TextBlock
        {
            Text = deviceName,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var descriptionText = new TextBlock
        {
            Text = description,
            FontSize = 13,
            Foreground = Palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };
        var roleText = new TextBlock
        {
            Text = role,
            FontSize = 13,
            Foreground = Palette.MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = !string.IsNullOrWhiteSpace(role)
        };

        Grid.SetColumn(device, 0);
        Grid.SetColumn(descriptionText, 1);
        Grid.SetColumn(roleText, 2);
        grid.Children.Add(device);
        grid.Children.Add(descriptionText);
        grid.Children.Add(roleText);

        return new Border
        {
            Height = 26,
            Background = Palette.HelpRowBackground,
            BorderBrush = Palette.HelpRowBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 3),
            Child = grid
        };
    }

    private static Bitmap LoadBitmapAsset(string assetUri)
    {
        using var stream = AssetLoader.Open(new Uri(assetUri));
        return new Bitmap(stream);
    }

    private static DisplayLullabyPalette Palette => DisplayLullabyTheme.Current;

    private bool IsOpeningGracePeriod() => (DateTime.UtcNow - _shownUtc).TotalMilliseconds < 300;
}
