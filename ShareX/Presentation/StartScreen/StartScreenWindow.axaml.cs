#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

#nullable enable

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using ShareX.AvaloniaUI.Theming;
using ShareX.HelpersLib;
using System;
using System.IO;
using System.Threading.Tasks;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using DrawingBitmap = SkiaSharp.SKBitmap;

namespace ShareX;

public partial class StartScreenWindow : Window
{
    private const double EstimatedFrameWidth = 16;
    private const double EstimatedFrameHeight = 40;
    private const double WorkingAreaMargin = 24;
    private const double MinimumMaxWidth = 320;
    private const double MinimumMaxHeight = 200;

    private readonly StartScreenViewModel _viewModel;
    private readonly AvaloniaBitmap _logoBitmap;
    private bool _closed;

    public StartScreenWindow()
    {
        InitializeComponent();
        RequestedThemeVariant = ThemeManager.GetCurrentTheme();

        using DrawingBitmap logo = ShareXResources.Logo;
        using Stream logoStream = logo.GetStream();
        logoStream.Position = 0;
        _logoBitmap = new AvaloniaBitmap(logoStream);
        LogoImage.Source = _logoBitmap;

        _viewModel = new StartScreenViewModel();
        DataContext = _viewModel;

        // Apply an initial working-area cap before Show() so CenterScreen and the first layout pass do not
        // size the window past the screen or let Win32 clamp ClientSize below ScrollViewer's measured viewport.
        FitToWorkingArea();

        Opened += (_, _) =>
        {
            FitToWorkingArea(centerVertically: true);
            Dispatcher.UIThread.Post(() => FitToWorkingArea(centerVertically: true), DispatcherPriority.Loaded);
            Activate();
        };
        ScalingChanged += (_, _) => FitToWorkingArea();
        PropertyChanged += OnWindowPropertyChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += OnClosed;
    }

    // The window sizes to its content and cannot be resized, so keep MaxWidth/MaxHeight capped to the current
    // screen's working area and clamp Position inside it; content then scrolls cleanly above the footer.
    private void FitToWorkingArea(bool centerVertically = false)
    {
        if (_closed || WindowState == Avalonia.Controls.WindowState.Minimized)
        {
            return;
        }

        Screen? screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;

        if (screen == null)
        {
            return;
        }

        double scaling = screen.Scaling > 0 ? screen.Scaling : (RenderScaling > 0 ? RenderScaling : 1.0);
        PixelRect work = screen.WorkingArea;

        double frameWidth = FrameSize is Size frameW && frameW.Width > ClientSize.Width
            ? frameW.Width - ClientSize.Width
            : EstimatedFrameWidth;
        double frameHeight = FrameSize is Size frameH && frameH.Height > ClientSize.Height
            ? frameH.Height - ClientSize.Height
            : EstimatedFrameHeight;

        double workWidth = work.Width / scaling;
        double workHeight = work.Height / scaling;
        double verticalMargin = Math.Min(WorkingAreaMargin, Math.Max(0, workHeight * 0.05));

        double availableWidth = Math.Max(MinimumMaxWidth, workWidth - frameWidth);
        double availableHeight = Math.Max(MinimumMaxHeight, workHeight - frameHeight - verticalMargin);

        MaxWidth = availableWidth;
        MaxHeight = availableHeight;

        if (!IsVisible)
        {
            return;
        }

        double clientWidth = ClientSize.Width > 0 ? Math.Min(ClientSize.Width, availableWidth) : Math.Min(Width, availableWidth);
        double clientHeight = ClientSize.Height > 0 ? Math.Min(ClientSize.Height, availableHeight) : availableHeight;

        int outerWidthPx = (int)Math.Ceiling((clientWidth + frameWidth) * scaling);
        int outerHeightPx = (int)Math.Ceiling((clientHeight + frameHeight) * scaling);

        int maxX = Math.Max(work.X, work.Right - outerWidthPx);
        int maxY = Math.Max(work.Y, work.Bottom - outerHeightPx);

        int x = Math.Clamp(Position.X, work.X, maxX);
        int y = centerVertically
            ? work.Y + Math.Max(0, (work.Height - outerHeightPx) / 2)
            : Math.Clamp(Position.Y, work.Y, maxY);

        PixelPoint clamped = new(x, y);

        if (Position != clamped)
        {
            Position = clamped;
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty && WindowState == Avalonia.Controls.WindowState.Normal)
        {
            FitToWorkingArea();
        }
    }

    public Task ShowAsync()
    {
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed += (_, _) => completion.TrySetResult(true);
        Show();
        return completion.Task;
    }

    private void OnThemeChanged(object? sender, Avalonia.Styling.ThemeVariant theme) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed)
            {
                RequestedThemeVariant = theme;
            }
        });

    private void OnGetStartedClick(object? sender, RoutedEventArgs e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        PropertyChanged -= OnWindowPropertyChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _logoBitmap.Dispose();
        ApplicationState.Settings.ShowStartScreen = false;
        // The start screen has its own icon pack choice, so the update prompt is not needed.
        ApplicationState.Settings.ShowIconPackPrompt = false;
        SettingManager.SaveApplicationConfigAsync();
    }
}
