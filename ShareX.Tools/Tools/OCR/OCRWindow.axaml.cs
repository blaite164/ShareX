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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShareX.AvaloniaUI.Theming;
using ShareX.OCR;
using ShareX.Tools.Controls;
using ShareX.Tools.Infrastructure;

namespace ShareX.Tools;

public partial class OCRWindow : Window
{
    private const double MinResultPanelWidth = 300;

    private readonly OCRViewModel _viewModel;
    private readonly OCRRegionCaptureHandler _selectRegion;
    private readonly OCROptions _options;
    private readonly Action<OCROptions>? _optionsChanged;
    private bool _windowPlacementApplied;
    private bool _isClosed;

    public string Result => _viewModel.Result;

    public OCRWindow()
        : this([], new OCROptions(), _ => Task.FromResult(new OCRResult([])), () => Task.FromResult<byte[]?>(null))
    {
    }

    public OCRWindow(
        byte[] imageData,
        OCROptions options,
        OCRRecognitionHandler recognize,
        OCRRegionCaptureHandler selectRegion,
        Action<OCROptions>? optionsChanged = null,
        AIOptions? aiOptions = null)
    {
        _selectRegion = selectRegion;
        _options = options;
        _optionsChanged = optionsChanged;
        _viewModel = new OCRViewModel(imageData, options, recognize, optionsChanged, aiOptions);
        DataContext = _viewModel;
        InitializeComponent();
        RequestedThemeVariant = ThemeManager.GetCurrentTheme();

        _viewModel.SelectRegionRequested = SelectRegionAsync;
        _viewModel.SelectImageRequested = SelectImageAsync;
        _viewModel.CopyTextRequested = CopyTextAsync;

        if (this.FindControl<OCRPreview>("ImagePreview") is { } preview)
        {
            preview.RegionClicked += async (_, region) => await CopyTextAsync(region.Text);
            preview.OverlayClicked += async (_, overlay) => await CopyTextAsync(overlay.TranslatedText);
        }

        ApplySavedWindowState();
        Opened += OnOpened;
        Closing += (_, _) => SaveWindowState();
        Closed += (_, _) =>
        {
            _isClosed = true;
            _viewModel.SelectRegionRequested = null;
            _viewModel.SelectImageRequested = null;
            _viewModel.CopyTextRequested = null;
            _viewModel.Dispose();
        };
        Resized += (_, _) => SaveNormalWindowBounds();
        PositionChanged += (_, _) => SaveNormalWindowBounds();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // Controls that use Escape themselves, such as an open drop-down, mark it handled first.
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        e.Handled = true;

        // Escape backs out of an open modal editor before it closes the window.
        if (_viewModel.IsEditingTranslation)
        {
            _viewModel.CloseTranslationEditorCommand.Execute(null);
        }
        else
        {
            Close();
        }
    }

    private ColumnDefinition ResultPanelColumn => this.FindControl<Grid>("ContentGrid")!.ColumnDefinitions[2];

    private ShareX.HelpersLib.WindowState SavedWindowState => _options.WindowState ??= new ShareX.HelpersLib.WindowState();

    private void ApplySavedWindowState()
    {
        ShareX.HelpersLib.WindowState savedState = SavedWindowState;

        if (!savedState.Size.IsEmpty)
        {
            Width = Math.Max(savedState.Size.Width, MinWidth);
            Height = Math.Max(savedState.Size.Height, MinHeight);
        }

        if (!savedState.Location.IsEmpty)
        {
            PixelPoint savedPosition = new(savedState.Location.X, savedState.Location.Y);

            // Only restore a position that is still on a connected screen.
            if (Screens.ScreenFromPoint(savedPosition) != null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = savedPosition;
            }
        }

        if (_options.ResultPanelWidth > 0)
        {
            ResultPanelColumn.Width = new GridLength(Math.Max(_options.ResultPanelWidth, MinResultPanelWidth));
        }

        WindowState = savedState.IsMaximized ? Avalonia.Controls.WindowState.Maximized : Avalonia.Controls.WindowState.Normal;
    }

    private void SaveWindowState()
    {
        SaveNormalWindowBounds();
        SavedWindowState.IsMaximized = WindowState == Avalonia.Controls.WindowState.Maximized;

        double resultPanelWidth = ResultPanelColumn.ActualWidth;

        if (resultPanelWidth > 0)
        {
            _options.ResultPanelWidth = Math.Round(resultPanelWidth);
        }

        _optionsChanged?.Invoke(_options);
    }

    // The normal size and position are kept while the window moves, so a maximized window restores to them next time.
    private void SaveNormalWindowBounds()
    {
        if (!_windowPlacementApplied || !IsVisible || WindowState != Avalonia.Controls.WindowState.Normal || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        SavedWindowState.Size = new System.Drawing.Size((int)Math.Round(Bounds.Width), (int)Math.Round(Bounds.Height));
        SavedWindowState.Location = new System.Drawing.Point(Position.X, Position.Y);
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        _windowPlacementApplied = true;
        Opened -= OnOpened;
        try
        {
            await _viewModel.StartAsync();
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(OCRWindow), "Failed to start OCR window.", ex);
        }
    }

    private async Task<byte[]?> SelectRegionAsync()
    {
        WindowState previousState = WindowState;
        double previousOpacity = Opacity;

        try
        {
            // Hide completely instead of minimizing so Windows DWM does not keep a shrinking animation frame during capture.
            Opacity = 0;
            Hide();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Task.Delay(120);
            return await _selectRegion();
        }
        finally
        {
            if (!_isClosed)
            {
                Opacity = previousOpacity;
                Show();
                WindowState = previousState == WindowState.Minimized ? WindowState.Normal : previousState;
                Activate();
            }
        }
    }

    private async Task CopyTextAsync(string text)
    {
        if (Clipboard == null)
        {
            return;
        }

        // The clipboard can be held open by another application, which must not crash the window.
        try
        {
            await Clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(OCRWindow), "Failed to copy OCR text to the clipboard.", ex);
        }
    }

    private async Task<byte[]?> SelectImageAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localization.Strings.OCRWindow_Select_image_dialog,
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.ImageAll]
        });

        if (files.Count == 0)
        {
            return null;
        }

        await using Stream stream = await files[0].OpenReadAsync();
        using MemoryStream memoryStream = new();
        await stream.CopyToAsync(memoryStream);
        return memoryStream.ToArray();
    }
}
