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

using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShareX.HelpersLib;
using ShareX.OCR;
using SkiaSharp;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;

namespace ShareX.Tools;

public delegate Task<OCRResult> OCRRecognitionHandler(byte[] imageData);
public delegate Task<byte[]?> OCRRegionCaptureHandler();

public sealed partial class OCRViewModel : ViewModelBase, IDisposable
{
    private sealed record CachedTranslation(
        IReadOnlyList<OCRTranslationBlock> Blocks,
        IReadOnlyList<string> TranslatedSegments,
        IReadOnlyList<OCRTranslatedOverlay> Overlays);

    private readonly OCROptions _options;
    private readonly OCRRecognitionHandler _recognize;
    private readonly Action<OCROptions>? _optionsChanged;
    private readonly AIOptions? _aiOptions;
    private readonly Dictionary<string, CachedTranslation> _translationCache = [];
    private readonly Dictionary<OCRAIProvider, IReadOnlyList<OCRAIModelOption>> _sessionAIModels = [];
    private readonly Dictionary<OCRAIProvider, string> _aiApiKeys = [];
    private readonly Dictionary<OCRAIProvider, string> _aiModels = [];

    private byte[] _sourceImageData;
    private SKBitmap? _sourceSkBitmap;
    private Bitmap? _rotatedSourceImage;
    private OCRResult? _lastResult;
    private int _recognitionVersion;
    private CancellationTokenSource? _translationCts;
    private string _deepLAPIKey = string.Empty;
    private OCRAIProvider _selectedAIProvider;
    private bool _isUpdatingModels;

    public IReadOnlyList<OCRTranslationLanguage> TargetLanguages => OCRTranslationService.SupportedLanguages;
    public IReadOnlyList<OCRTranslationProvider> TranslationProviders { get; } = Enum.GetValues<OCRTranslationProvider>();
    public IReadOnlyList<OCRAIProviderOption> AIProviders => OCRTranslationService.SupportedAIProviders;
    public ObservableCollection<OCRAIModelOption> AvailableAIModels { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewImage))]
    private Bitmap? _sourceImage;

    [ObservableProperty]
    private IReadOnlyList<OCRTextRegion>? _textRegions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTranslatedOverlay))]
    [NotifyPropertyChangedFor(nameof(PreviewImage))]
    private IReadOnlyList<OCRTranslatedOverlay>? _translatedOverlays;

    [ObservableProperty]
    private bool _noTextFound;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSeparateParagraphs))]
    private bool _singleLine;

    [ObservableProperty]
    private bool _separateParagraphs;

    [ObservableProperty]
    private bool _autoCopy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTranslatedOverlay))]
    [NotifyPropertyChangedFor(nameof(PreviewImage))]
    private bool _translateEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTranslatedOverlay))]
    [NotifyPropertyChangedFor(nameof(PreviewImage))]
    private bool _overlayTranslationOnImage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsAPIKey))]
    [NotifyPropertyChangedFor(nameof(IsAIProvider))]
    [NotifyPropertyChangedFor(nameof(ActiveAPIKey))]
    [NotifyPropertyChangedFor(nameof(CanRefreshModels))]
    private OCRTranslationProvider _selectedProvider;

    [ObservableProperty]
    private OCRAIProviderOption _selectedAIProviderOption;

    [ObservableProperty]
    private OCRAIModelOption? _selectedAIModelOption;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TranslateToggleLabel))]
    private OCRTranslationLanguage _selectedTargetLanguage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(APIKeyVisibilityTooltip))]
    private bool _isAPIKeyVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshModels))]
    private bool _isRefreshingModels;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModelRefreshStatus))]
    private string _modelRefreshStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSearchImage))]
    private bool _isSearchingGoogleLens;

    [ObservableProperty]
    private bool _isEditingTranslation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseResult))]
    private bool _isTranslating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(CanUseResult))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseResult))]
    private string _resultText = string.Empty;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    public Func<Task<byte[]?>>? SelectRegionRequested { get; set; }
    public Func<Task<byte[]?>>? SelectImageRequested { get; set; }
    public Func<string, Task>? CopyTextRequested { get; set; }

    public bool IsIdle => !IsBusy;
    public bool CanSeparateParagraphs => !SingleLine;
    public bool CanUseResult => !IsBusy && !IsTranslating && !string.IsNullOrWhiteSpace(ResultText);
    public bool CanSearchImage => !IsSearchingGoogleLens && _sourceImageData is { Length: > 0 };
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool ShowTranslatedOverlay => TranslateEnabled && OverlayTranslationOnImage && TranslatedOverlays is { Count: > 0 };
    public Bitmap? PreviewImage => ShowTranslatedOverlay && TranslatedOverlays?.Any(overlay => overlay.RotateImage && !overlay.SkipOverlay) == true
        ? _rotatedSourceImage ?? SourceImage
        : SourceImage;
    public bool NeedsAPIKey => SelectedProvider is OCRTranslationProvider.DeepL or OCRTranslationProvider.AI;
    public bool IsAIProvider => SelectedProvider == OCRTranslationProvider.AI;
    public bool CanRefreshModels => !IsRefreshingModels && IsAIProvider;
    public bool HasModelRefreshStatus => !string.IsNullOrWhiteSpace(ModelRefreshStatus);
    public string APIKeyVisibilityTooltip => IsAPIKeyVisible
        ? Localization.Strings.OCRWindow_Hide_API_key
        : Localization.Strings.OCRWindow_Show_API_key;
    public string TranslateToggleLabel => string.Format(
        Localization.Strings.OCRWindow_Translate_to_0,
        SelectedTargetLanguage.GetLabelDisplayName());
    public string Result => ResultText.Trim();

    public string ActiveAPIKey
    {
        get => SelectedProvider switch
        {
            OCRTranslationProvider.DeepL => _deepLAPIKey,
            OCRTranslationProvider.AI => GetActiveAIKey(),
            _ => string.Empty
        };
        set
        {
            string next = value ?? string.Empty;
            if (SelectedProvider == OCRTranslationProvider.DeepL)
            {
                if (string.Equals(_deepLAPIKey, next, StringComparison.Ordinal))
                {
                    return;
                }

                _deepLAPIKey = next;
            }
            else if (SelectedProvider == OCRTranslationProvider.AI)
            {
                if (string.Equals(GetActiveAIKey(), next, StringComparison.Ordinal))
                {
                    return;
                }

                _aiApiKeys[_selectedAIProvider] = next;
            }
            else
            {
                return;
            }

            OnPropertyChanged();
            SaveOptions();
        }
    }

    public OCRViewModel(
        byte[] sourceImageData,
        OCROptions options,
        OCRRecognitionHandler recognize,
        Action<OCROptions>? optionsChanged = null,
        AIOptions? aiOptions = null)
    {
        _sourceImageData = sourceImageData;
        _options = options;
        _recognize = recognize;
        _optionsChanged = optionsChanged;
        _aiOptions = aiOptions;

        _singleLine = options.SingleLine;
        _separateParagraphs = options.SeparateParagraphs;
        _autoCopy = options.AutoCopy;
        _translateEnabled = options.AutoTranslate;
        _overlayTranslationOnImage = options.OverlayTranslationOnImage;
        _selectedProvider = options.TranslationProvider;
        _selectedTargetLanguage = OCRTranslationService.ResolveLanguage(options.TranslationTargetLanguage);
        _deepLAPIKey = options.DeepLAPIKey ?? string.Empty;

        _selectedAIProvider = Enum.IsDefined(options.TranslationAIProvider)
            ? options.TranslationAIProvider
            : OCRAIProvider.Gemini;
        _selectedAIProviderOption = ResolveAIProviderOption(_selectedAIProvider);

        _aiApiKeys[OCRAIProvider.Gemini] = !string.IsNullOrWhiteSpace(options.OCRAIGeminiAPIKey)
            ? options.OCRAIGeminiAPIKey
            : (aiOptions?.GeminiAPIKey ?? string.Empty);
        _aiApiKeys[OCRAIProvider.OpenAI] = !string.IsNullOrWhiteSpace(options.OCRAIOpenAIAPIKey)
            ? options.OCRAIOpenAIAPIKey
            : (aiOptions?.OpenAIAPIKey ?? string.Empty);
        _aiApiKeys[OCRAIProvider.OpenRouter] = !string.IsNullOrWhiteSpace(options.OCRAIOpenRouterAPIKey)
            ? options.OCRAIOpenRouterAPIKey
            : (aiOptions?.OpenRouterAPIKey ?? string.Empty);
        _aiApiKeys[OCRAIProvider.DeepSeek] = options.OCRAIDeepSeekAPIKey ?? string.Empty;
        _aiApiKeys[OCRAIProvider.Zai] = options.OCRAIZaiAPIKey ?? string.Empty;

        _aiModels[OCRAIProvider.Gemini] = ResolveModelId(OCRAIProvider.Gemini, options.OCRAIGeminiModel);
        _aiModels[OCRAIProvider.OpenAI] = ResolveModelId(OCRAIProvider.OpenAI, options.OCRAIOpenAIModel);
        _aiModels[OCRAIProvider.OpenRouter] = ResolveModelId(OCRAIProvider.OpenRouter, options.OCRAIOpenRouterModel);
        _aiModels[OCRAIProvider.DeepSeek] = ResolveModelId(OCRAIProvider.DeepSeek, options.OCRAIDeepSeekModel);
        _aiModels[OCRAIProvider.Zai] = ResolveModelId(OCRAIProvider.Zai, options.OCRAIZaiModel);

        LoadAvailableAIModelsForCurrentProvider();
        ReplaceSourcePreview(sourceImageData);
    }

    public async Task StartAsync()
    {
        SaveOptions();
        await RecognizeAsync();
    }

    // The recognized lines are kept, so changing how they are joined only reformats them.
    partial void OnSingleLineChanged(bool value) => ReformatResult();
    partial void OnSeparateParagraphsChanged(bool value) => ReformatResult();

    private void ReformatResult()
    {
        if (_lastResult != null && !IsBusy)
        {
            if (TranslateEnabled && _translationCache.TryGetValue(GetTranslationCacheKey(), out CachedTranslation? cached))
            {
                ResultText = OCRTranslationOverlayBuilder.BuildTextFromBlocks(
                    cached.Blocks, cached.TranslatedSegments, SingleLine, SeparateParagraphs);
            }
            else if (!TranslateEnabled)
            {
                ResultText = GetResultText(_lastResult);
            }
        }

        SaveOptions();
    }

    private string GetResultText(OCRResult result) => result.GetText(SingleLine, SeparateParagraphs);

    partial void OnAutoCopyChanged(bool value) => SaveOptions();
    partial void OnOverlayTranslationOnImageChanged(bool value) => SaveOptions();

    partial void OnTranslateEnabledChanged(bool value)
    {
        SaveOptions();
        if (_lastResult == null || IsBusy)
        {
            return;
        }

        if (!value)
        {
            CancelTranslation();
            ErrorMessage = string.Empty;
            OnPropertyChanged(nameof(HasError));
            ResultText = GetResultText(_lastResult);
        }
        else
        {
            _ = ApplyTranslationAsync(copyIfAutoCopy: false);
        }
    }

    partial void OnSelectedProviderChanged(OCRTranslationProvider value)
    {
        IsAPIKeyVisible = false;
        ModelRefreshStatus = string.Empty;
        SaveOptions();
        if (TranslateEnabled && !IsEditingTranslation && _lastResult != null && !IsBusy)
        {
            _ = ApplyTranslationAsync(copyIfAutoCopy: false);
        }
    }

    partial void OnSelectedAIProviderOptionChanged(OCRAIProviderOption value)
    {
        if (value == null || _selectedAIProvider == value.Provider)
        {
            return;
        }

        _selectedAIProvider = value.Provider;
        IsAPIKeyVisible = false;
        ModelRefreshStatus = string.Empty;
        OnPropertyChanged(nameof(ActiveAPIKey));
        LoadAvailableAIModelsForCurrentProvider();
        SaveOptions();

        if (TranslateEnabled && !IsEditingTranslation && _lastResult != null && !IsBusy)
        {
            _ = ApplyTranslationAsync(copyIfAutoCopy: false);
        }
    }

    partial void OnSelectedAIModelOptionChanged(OCRAIModelOption? value)
    {
        if (_isUpdatingModels || value == null)
        {
            return;
        }

        _aiModels[_selectedAIProvider] = value.Id;
        SaveOptions();

        if (TranslateEnabled && !IsEditingTranslation && _lastResult != null && !IsBusy)
        {
            _ = ApplyTranslationAsync(copyIfAutoCopy: false);
        }
    }

    partial void OnSelectedTargetLanguageChanged(OCRTranslationLanguage value)
    {
        SaveOptions();
        if (TranslateEnabled && !IsEditingTranslation && _lastResult != null && !IsBusy)
        {
            _ = ApplyTranslationAsync(copyIfAutoCopy: false);
        }
    }

    partial void OnResultTextChanged(string value)
    {
        ErrorMessage = string.Empty;
        OnPropertyChanged(nameof(HasError));
    }

    [RelayCommand]
    private async Task SelectRegionAsync()
    {
        if (IsBusy || SelectRegionRequested == null)
        {
            return;
        }

        await ReplaceSourceAsync(await SelectRegionRequested());
    }

    [RelayCommand]
    private async Task SelectImageAsync()
    {
        if (IsBusy || SelectImageRequested == null)
        {
            return;
        }

        await ReplaceSourceAsync(await SelectImageRequested());
    }

    [RelayCommand]
    private async Task SearchImageWithGoogleLensAsync()
    {
        if (!CanSearchImage)
        {
            return;
        }

        byte[] data = _sourceImageData;
        IsSearchingGoogleLens = true;
        ErrorMessage = string.Empty;
        OnPropertyChanged(nameof(HasError));

        try
        {
            await Task.Run(() => OCRTranslationService.OpenImageInGoogleLens(data));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            OnPropertyChanged(nameof(HasError));
            ToolsDiagnostics.ReportWarning(nameof(OCRViewModel), "Google Lens search failed.", ex);
        }
        finally
        {
            IsSearchingGoogleLens = false;
        }
    }

    [RelayCommand]
    private async Task CopyAllAsync()
    {
        if (CanUseResult && CopyTextRequested != null)
        {
            await CopyTextRequested(ResultText);
        }
    }

    [RelayCommand]
    private void EditTranslation()
    {
        IsAPIKeyVisible = false;
        ModelRefreshStatus = string.Empty;
        IsEditingTranslation = true;
    }

    [RelayCommand]
    private void CloseTranslationEditor()
    {
        IsAPIKeyVisible = false;
        ModelRefreshStatus = string.Empty;
        IsEditingTranslation = false;
        SaveOptions();
        if (TranslateEnabled && _lastResult != null && !IsBusy)
        {
            _ = ApplyTranslationAsync(copyIfAutoCopy: false);
        }
    }

    [RelayCommand]
    private void ToggleAPIKeyVisibility()
    {
        IsAPIKeyVisible = !IsAPIKeyVisible;
    }

    [RelayCommand]
    private async Task RefreshAIModelsAsync()
    {
        if (!CanRefreshModels)
        {
            return;
        }

        OCRAIProvider provider = _selectedAIProvider;
        string apiKey = GetActiveAIKey(provider);

        IsRefreshingModels = true;
        ModelRefreshStatus = string.Empty;

        try
        {
            IReadOnlyList<OCRAIModelOption> fetched = await OCRTranslationService.FetchAIModelsAsync(provider, apiKey);
            _sessionAIModels[provider] = fetched;

            if (_selectedAIProvider == provider)
            {
                LoadAvailableAIModelsForCurrentProvider();
            }
        }
        catch (Exception ex)
        {
            if (_selectedAIProvider == provider)
            {
                ModelRefreshStatus = ex.Message;
            }
        }
        finally
        {
            IsRefreshingModels = false;
        }
    }

    private async Task RecognizeAsync()
    {
        if (_sourceImageData.Length == 0)
        {
            return;
        }

        CancelTranslation();
        _translationCache.Clear();

        int version = ++_recognitionVersion;
        IsBusy = true;
        ErrorMessage = string.Empty;
        ResultText = string.Empty;
        _lastResult = null;
        TextRegions = null;
        TranslatedOverlays = null;
        NoTextFound = false;

        try
        {
            OCRResult result = await _recognize(_sourceImageData);
            if (version == _recognitionVersion)
            {
                _lastResult = result;
                TextRegions = result.Regions;
                NoTextFound = result.Regions.Count == 0;
                ResultText = GetResultText(result);

                if (TranslateEnabled && result.Regions.Count > 0)
                {
                    await ApplyTranslationAsync(copyIfAutoCopy: AutoCopy, expectedVersion: version);
                }
                else if (AutoCopy && !string.IsNullOrWhiteSpace(ResultText) && CopyTextRequested != null)
                {
                    await CopyTextRequested(ResultText);
                }
            }
        }
        catch (Exception ex)
        {
            if (version == _recognitionVersion)
            {
                ErrorMessage = ex.Message;
                OnPropertyChanged(nameof(HasError));
                ToolsDiagnostics.ReportWarning(nameof(OCRViewModel), "OCR failed.", ex);
            }
        }
        finally
        {
            if (version == _recognitionVersion)
            {
                IsBusy = false;
            }
        }
    }

    private async Task ApplyTranslationAsync(bool copyIfAutoCopy, int? expectedVersion = null)
    {
        if (_lastResult == null || _lastResult.Regions.Count == 0)
        {
            return;
        }

        int version = expectedVersion ?? _recognitionVersion;
        string cacheKey = GetTranslationCacheKey();

        CancelTranslation();

        if (_translationCache.TryGetValue(cacheKey, out CachedTranslation? cached))
        {
            TranslatedOverlays = cached.Overlays;
            ResultText = OCRTranslationOverlayBuilder.BuildTextFromBlocks(
                cached.Blocks, cached.TranslatedSegments, SingleLine, SeparateParagraphs);
            if (copyIfAutoCopy && AutoCopy && !string.IsNullOrWhiteSpace(ResultText) && CopyTextRequested != null)
            {
                await CopyTextRequested(ResultText);
            }
            return;
        }

        CancellationTokenSource cts = new();
        _translationCts = cts;
        IsTranslating = true;
        ErrorMessage = string.Empty;
        OnPropertyChanged(nameof(HasError));

        OCRTranslationRequest? request = null;

        try
        {
            request = new OCRTranslationRequest(
                SelectedProvider,
                SelectedTargetLanguage.Code,
                _deepLAPIKey,
                _options.DeepLCustomURL,
                _selectedAIProvider,
                GetActiveAIKey(),
                GetActiveAIModelId(),
                _aiOptions);

            if (_sourceSkBitmap == null && _sourceImageData.Length > 0)
            {
                byte[] snapshot = _sourceImageData;
                SKBitmap? decoded = await Task.Run(() => SKBitmap.Decode(snapshot), cts.Token);
                if (cts.IsCancellationRequested || version != _recognitionVersion || !TranslateEnabled)
                {
                    decoded?.Dispose();
                    return;
                }
                _sourceSkBitmap?.Dispose();
                _sourceSkBitmap = decoded;
            }

            IReadOnlyList<OCRTranslationBlock> blocks = OCRTranslationOverlayBuilder.BuildBlocks(
                _lastResult,
                _sourceSkBitmap,
                SelectedTargetLanguage.Code);
            if (blocks.Count == 0)
            {
                return;
            }

            IReadOnlyList<string> translatedSegments = await OCRTranslationService.TranslateContextualBatchAsync(
                [.. blocks.Select(b => b.OriginalText)],
                [.. blocks.Select(b => b.StartsParagraph)],
                [.. blocks.Select(b => b.Bounds.Width)],
                [.. blocks.Select(b => b.SameVisualRowAsPrevious)],
                [.. blocks.Select(b => b.IsMultiColumnRow)],
                request,
                cts.Token);

            if (cts.IsCancellationRequested || version != _recognitionVersion || !TranslateEnabled)
            {
                return;
            }

            List<OCRTranslatedOverlay> overlays = new(blocks.Count);
            for (int i = 0; i < blocks.Count; i++)
            {
                OCRTranslationBlock b = blocks[i];
                string translated = OCRTranslationOverlayBuilder.NormalizeRepeatedDashes(
                    i < translatedSegments.Count ? translatedSegments[i] : b.OriginalText);
                float translationFontScale = OCRTranslationOverlayBuilder.GetTranslationFontScale(b.OriginalText, translated);
                bool rotateImage = b.RotateImage && _rotatedSourceImage != null && _sourceSkBitmap != null;
                float imageWidth = _sourceSkBitmap?.Width ?? 0;
                float rotatedImageWidth = _sourceSkBitmap?.Height ?? 0;
                SKRect bounds = rotateImage ? RotateRectCounterClockwise(b.Bounds, imageWidth) : b.Bounds;
                SKRect? gradientBounds = rotateImage && b.BackgroundGradientBounds is SKRect originalGradientBounds
                    ? RotateRectCounterClockwise(originalGradientBounds, imageWidth)
                    : b.BackgroundGradientBounds;
                SKPoint? gradientStart = rotateImage && b.BackgroundGradientStart is SKPoint originalGradientStart
                    ? RotatePointCounterClockwise(originalGradientStart, imageWidth)
                    : b.BackgroundGradientStart;
                SKPoint? gradientEnd = rotateImage && b.BackgroundGradientEnd is SKPoint originalGradientEnd
                    ? RotatePointCounterClockwise(originalGradientEnd, imageWidth)
                    : b.BackgroundGradientEnd;
                IReadOnlyList<SKPoint[]>? selectionPolygons = rotateImage && b.SelectionPolygons != null
                    ? b.SelectionPolygons.Select(polygon => polygon.Select(point => RotatePointCounterClockwise(point, imageWidth)).ToArray()).ToArray()
                    : b.SelectionPolygons;
                overlays.Add(new OCRTranslatedOverlay(
                    bounds,
                    b.OriginalText,
                    translated,
                    b.BackgroundColor,
                    b.ForegroundColor,
                    b.BaseFontSize * translationFontScale,
                    b.Alignment,
                    b.IsRightToLeft,
                    b.IsBold,
                    b.IsSingleLine,
                    rotateImage ? 0 : b.SafeLeft,
                    rotateImage ? rotatedImageWidth : b.SafeRight,
                    b.BackgroundGradient,
                    gradientBounds,
                    rotateImage ? null : b.LetterContours,
                    gradientStart,
                    gradientEnd,
                    b.SkipOverlay || (b.RotateImage && !rotateImage),
                    rotateImage ? 0 : b.RotationAngle,
                    selectionPolygons,
                    b.IsVerticalText,
                    rotateImage,
                    rotateImage ? null : b.RotationFitBounds,
                    b.OutlineColor,
                    rotateImage ? null : b.BackgroundPatch));
            }

            CachedTranslation entry = new(blocks, translatedSegments, overlays);
            _translationCache[cacheKey] = entry;

            TranslatedOverlays = entry.Overlays;
            ResultText = OCRTranslationOverlayBuilder.BuildTextFromBlocks(
                entry.Blocks, entry.TranslatedSegments, SingleLine, SeparateParagraphs);

            if (copyIfAutoCopy && AutoCopy && !string.IsNullOrWhiteSpace(ResultText) && CopyTextRequested != null)
            {
                await CopyTextRequested(ResultText);
            }
        }
        catch (OperationCanceledException ex)
        {
            if (!cts.IsCancellationRequested && version == _recognitionVersion)
            {
                ErrorMessage = request == null ? ex.Message : OCRTranslationService.FormatTranslationError(ex, request);
                OnPropertyChanged(nameof(HasError));
                ToolsDiagnostics.ReportWarning(nameof(OCRViewModel), "OCR translation timed out.", ex);
            }
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && version == _recognitionVersion)
            {
                ErrorMessage = request == null ? ex.Message : OCRTranslationService.FormatTranslationError(ex, request);
                OnPropertyChanged(nameof(HasError));
                ToolsDiagnostics.ReportWarning(nameof(OCRViewModel), "OCR translation failed.", ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_translationCts, cts))
            {
                _translationCts = null;
                IsTranslating = false;
            }
            cts.Dispose();
        }
    }

    private string GetTranslationCacheKey()
    {
        string providerExtra = SelectedProvider switch
        {
            OCRTranslationProvider.DeepL => ComputeKeyFingerprint(_deepLAPIKey),
            OCRTranslationProvider.AI => $"{_selectedAIProvider}|{GetActiveAIModelId()}|{ComputeKeyFingerprint(GetActiveAIKey())}",
            _ => string.Empty
        };

        return $"{SelectedProvider}|{SelectedTargetLanguage.Code}|{providerExtra}";
    }

    private static string ComputeKeyFingerprint(string? key) =>
        string.IsNullOrEmpty(key)
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

    private OCRAIProviderOption ResolveAIProviderOption(OCRAIProvider provider)
    {
        foreach (OCRAIProviderOption option in AIProviders)
        {
            if (option.Provider == provider)
            {
                return option;
            }
        }

        return AIProviders[0];
    }

    private string GetActiveAIKey(OCRAIProvider? provider = null) =>
        _aiApiKeys.TryGetValue(provider ?? _selectedAIProvider, out string? key) ? key : string.Empty;

    private string GetActiveAIModelId(OCRAIProvider? provider = null)
    {
        OCRAIProvider target = provider ?? _selectedAIProvider;
        return _aiModels.TryGetValue(target, out string? model) && !string.IsNullOrWhiteSpace(model)
            ? model
            : OCRTranslationService.GetDefaultAIModelId(target);
    }

    private static string ResolveModelId(OCRAIProvider provider, string? saved) =>
        string.IsNullOrWhiteSpace(saved) ? OCRTranslationService.GetDefaultAIModelId(provider) : saved.Trim();

    private void LoadAvailableAIModelsForCurrentProvider()
    {
        _isUpdatingModels = true;
        try
        {
            IReadOnlyList<OCRAIModelOption> source = _sessionAIModels.TryGetValue(_selectedAIProvider, out IReadOnlyList<OCRAIModelOption>? cached)
                ? cached
                : OCRTranslationService.GetDefaultAIModels(_selectedAIProvider);

            string desiredId = GetActiveAIModelId(_selectedAIProvider);
            AvailableAIModels.Clear();
            OCRAIModelOption? matched = null;

            foreach (OCRAIModelOption option in source)
            {
                AvailableAIModels.Add(option);
                if (matched == null && string.Equals(option.Id, desiredId, StringComparison.OrdinalIgnoreCase))
                {
                    matched = option;
                }
            }

            if (matched == null && !string.IsNullOrWhiteSpace(desiredId))
            {
                matched = new OCRAIModelOption(desiredId, desiredId);
                AvailableAIModels.Add(matched);
            }

            SelectedAIModelOption = matched ?? AvailableAIModels.FirstOrDefault();
            if (SelectedAIModelOption != null)
            {
                _aiModels[_selectedAIProvider] = SelectedAIModelOption.Id;
            }
        }
        finally
        {
            _isUpdatingModels = false;
        }
    }

    private void CancelTranslation()
    {
        CancellationTokenSource? cts = _translationCts;
        _translationCts = null;
        IsTranslating = false;
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task ReplaceSourceAsync(byte[]? imageData)
    {
        if (imageData is { Length: > 0 })
        {
            _sourceImageData = imageData;
            ReplaceSourcePreview(imageData);
            await RecognizeAsync();
        }
    }

    private void SaveOptions()
    {
        _options.SingleLine = SingleLine;
        _options.SeparateParagraphs = SeparateParagraphs;
        _options.AutoCopy = AutoCopy;
        _options.AutoTranslate = TranslateEnabled;
        _options.OverlayTranslationOnImage = OverlayTranslationOnImage;
        _options.TranslationProvider = SelectedProvider;
        _options.TranslationTargetLanguage = SelectedTargetLanguage.Code;
        _options.DeepLAPIKey = _deepLAPIKey;
        _options.TranslationAIProvider = _selectedAIProvider;
        _options.OCRAIGeminiAPIKey = GetActiveAIKey(OCRAIProvider.Gemini);
        _options.OCRAIOpenAIAPIKey = GetActiveAIKey(OCRAIProvider.OpenAI);
        _options.OCRAIOpenRouterAPIKey = GetActiveAIKey(OCRAIProvider.OpenRouter);
        _options.OCRAIDeepSeekAPIKey = GetActiveAIKey(OCRAIProvider.DeepSeek);
        _options.OCRAIZaiAPIKey = GetActiveAIKey(OCRAIProvider.Zai);
        _options.OCRAIGeminiModel = GetActiveAIModelId(OCRAIProvider.Gemini);
        _options.OCRAIOpenAIModel = GetActiveAIModelId(OCRAIProvider.OpenAI);
        _options.OCRAIOpenRouterModel = GetActiveAIModelId(OCRAIProvider.OpenRouter);
        _options.OCRAIDeepSeekModel = GetActiveAIModelId(OCRAIProvider.DeepSeek);
        _options.OCRAIZaiModel = GetActiveAIModelId(OCRAIProvider.Zai);
        _optionsChanged?.Invoke(_options);
    }

    private void ReplaceSourcePreview(byte[] imageData)
    {
        try
        {
            using MemoryStream stream = new(imageData, writable: false);
            Bitmap preview = new(stream);
            SourceImage?.Dispose();
            _rotatedSourceImage?.Dispose();
            _rotatedSourceImage = null;
            SourceImage = preview;
            _rotatedSourceImage = CreateCounterClockwiseRotatedPreview(imageData);
            OnPropertyChanged(nameof(PreviewImage));

            // Skia bitmap is decoded lazily off the UI thread only if translation overlays are needed.
            _sourceSkBitmap?.Dispose();
            _sourceSkBitmap = null;
            OnPropertyChanged(nameof(CanSearchImage));
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(OCRViewModel), "Failed to load OCR source preview.", ex);
        }
    }

    private static Bitmap? CreateCounterClockwiseRotatedPreview(byte[] imageData)
    {
        using SKBitmap? source = SKBitmap.Decode(imageData);
        if (source == null || source.Width <= 0 || source.Height <= 0)
        {
            return null;
        }

        using SKBitmap rotated = new(new SKImageInfo(source.Height, source.Width, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (SKCanvas canvas = new(rotated))
        {
            canvas.Translate(0, source.Width);
            canvas.RotateDegrees(-90);
            canvas.DrawBitmap(source, 0, 0);
            canvas.Flush();
        }

        using SKImage image = SKImage.FromBitmap(rotated);
        using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using MemoryStream rotatedStream = new(encoded.ToArray(), writable: false);
        return new Bitmap(rotatedStream);
    }

    private static SKRect RotateRectCounterClockwise(SKRect bounds, float imageWidth) =>
        new(bounds.Top, imageWidth - bounds.Right, bounds.Bottom, imageWidth - bounds.Left);

    private static SKPoint RotatePointCounterClockwise(SKPoint point, float imageWidth) =>
        new(point.Y, imageWidth - point.X);

    public void Dispose()
    {
        ++_recognitionVersion;
        CancelTranslation();
        SourceImage?.Dispose();
        _rotatedSourceImage?.Dispose();
        _sourceSkBitmap?.Dispose();
        _sourceSkBitmap = null;
    }
}
