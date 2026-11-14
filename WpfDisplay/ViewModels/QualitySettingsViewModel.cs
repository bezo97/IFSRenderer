using System;
using System.Collections.Generic;
using System.Windows;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using IFSEngine.Model;
using IFSEngine.Rendering;

using WpfDisplay.Models;

namespace WpfDisplay.ViewModels;

public partial class QualitySettingsViewModel : ObservableObject
{
    private readonly Workspace _workspace;
    public RendererGL Renderer => _workspace.Renderer;
    public IFS Ifs => _workspace.Ifs;
    public IReadOnlyDictionary<string, int[]> ResolutionPresets => _workspace.ResolutionPresets;

    [ObservableProperty] private bool _isResolutionLinked;
    public string JitterRadiusLabel => "Jitter" + (_workspace.Renderer.JitterMaxRadius > 0 ? "" : " (Off)");
    public bool IsFinalRenderingMode
    {
        get => _workspace.IsFinalRenderingMode;
        set
        {
            if (value)
                SetFinalRenderSettings();
            else
                SetPreviewRenderSettings();
            SetProperty(ref _workspace.IsFinalRenderingMode, value);
        }
    }

    public QualitySettingsViewModel(Workspace workspace)
    {
        _workspace = workspace;
        _workspace.PropertyChanged += (s, e) => OnPropertyChanged(string.Empty);
    }

    public bool EnableDE
    {
        get => _workspace.Renderer.EnableDE;
        set
        {
            _workspace.Renderer.EnableDE = value;
            OnPropertyChanged(nameof(EnableDE));
            OnPropertyChanged(nameof(DEPanelVisibility));
            _workspace.Renderer.InvalidateDisplay();
        }
    }
    public Visibility DEPanelVisibility => EnableDE ? Visibility.Visible : Visibility.Collapsed;

    public string PreviewResolutionText
    {
        get
        {
            if (_workspace.Ifs.ImageResolution.Width == _workspace.Renderer.HistogramWidth)
                return null;
            else
                return $"{_workspace.Renderer.HistogramWidth} x {_workspace.Renderer.HistogramHeight}";
        }
    }

    private ValueSliderSettings _targetIterationLevel;
    public ValueSliderSettings TargetIterationLevelSlider => _targetIterationLevel ??= new()
    {
        Label = "🎌 Target Iteration Level",
        ToolTip = $"The image is considered finished when the rendering progress reaches this level. It is recommended to animate this value when rendering animations, since certain frames may require a lot more iterations than others. Default value is {IFS.Default.TargetIterationLevel}.",
        AnimationPath = "TargetIterationLevel",
        DefaultValue = IFS.Default.TargetIterationLevel,
        MinValue = 1,
        MaxValue = 50,
        Increment = 1,
        ValueWillChange = _workspace.TakeSnapshot,
    };

    private ValueSliderSettings _deMaxRadius;
    public ValueSliderSettings DEMaxRadiusSlider => _deMaxRadius ??= new()
    {
        Label = "Radius",
        ToolTip = "Maximum kernel radius of the density estimation (in pixels). 0 disables the density estimation.",
        DefaultValue = 9,
        MinValue = 0,
        MaxValue = 20,
        Increment = 1,
        ValueChanged = (v) => _workspace.Renderer.InvalidateDisplay()
    };

    private ValueSliderSettings _dePower;
    public ValueSliderSettings DEPowerSlider => _dePower ??= new()
    {
        Label = "Power",
        ToolTip = "Decay exponent of the kernel width (aka. estimator_curve in flame, default 0.4). Higher values keep dense areas sharper.",
        DefaultValue = 0.4,
        MinValue = 0,
        MaxValue = 1,
        Increment = 0.01,
        ValueChanged = (v) => _workspace.Renderer.InvalidateDisplay()
    };

    private ValueSliderSettings _deMinRadius;
    public ValueSliderSettings DEMinRadiusSlider => _deMinRadius ??= new()
    {
        Label = "Min Radius",
        ToolTip = "Minimum kernel radius (aka. estimator_minimum in flame, default 0). Forces every pixel to be blurred with at least this width.",
        DefaultValue = 0,
        MinValue = 0,
        MaxValue = 5,
        Increment = 0.1,
        ValueChanged = (v) => _workspace.Renderer.InvalidateDisplay()
    };

    public int Syntropy
    {
        get => (int)(1.0 / _workspace.Ifs.Entropy);
        set => _workspace.Ifs.Entropy = 1.0 / value;
    }

    private ValueSliderSettings _syntropy;
    public ValueSliderSettings SyntropySlider => _syntropy ??= new()
    {
        Label = "🧵 Syntropy",
        ToolTip = $"Syntropy represents the tendency of the system to move towards more structure. High syntropy lets the system iterate deeper before the state resets. Syntropy is the inverse of entropy, which is the chance to reset state in each iteration. This replaces the constant 10 000 iteration depth in Flame. Default value is {(int)(1.0 / IFS.Default.Entropy)}.",
        DefaultValue = (int)(1.0 / IFS.Default.Entropy),
        MinValue = 10,
        MaxValue = 1000000,
        Increment = 10,
        ValueWillChange = _workspace.TakeSnapshot,
        ValueChanged = (v) => _workspace.Renderer.InvalidateHistogramBuffer()
    };

    private ValueSliderSettings _warmup;
    public ValueSliderSettings WarmupSlider => _warmup ??= new()
    {
        Label = "🌡 Warmup",
        ToolTip = $"A.k.a. 'fuse count', the number of iterations before plotting starts. Default is {IFS.Default.Warmup}.",
        DefaultValue = IFS.Default.Warmup,
        MinValue = 0,
        Increment = 10,
        ValueWillChange = _workspace.TakeSnapshot,
        ValueChanged = (v) => _workspace.Renderer.InvalidateHistogramBuffer()
    };

    private ValueSliderSettings _jitter;
    public ValueSliderSettings JitterRadiusSlider => _jitter ??= new()
    {
        Label = "Jitter",
        DefaultValue = 0,
        MinValue = 0,
        MaxValue = 300,
        Increment = 50,
        ValueChanged = (v) =>
        {
            _workspace.Renderer.InvalidateHistogramBuffer();
            OnPropertyChanged(nameof(JitterRadiusLabel));
        }
    };

    private bool IsResolutionAccepted(System.Drawing.Size size)
    {
        try
        {
            _workspace.Renderer.ValidateResolution(size.Width, size.Height);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or NotSupportedException)
        {
            MessageBox.Show(ex.Message, "Resolution", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    public int ImageWidth
    {
        get => _workspace.Ifs.ImageResolution.Width;
        set
        {
            double ratio = _workspace.Ifs.ImageResolution.Width / (double)_workspace.Ifs.ImageResolution.Height;
            var size = IsResolutionLinked
                ? new System.Drawing.Size(value, (int)(value / ratio))
                : new System.Drawing.Size(value, _workspace.Ifs.ImageResolution.Height);
            if (!IsResolutionAccepted(size))
                return;

            _workspace.TakeSnapshot();
            _workspace.Ifs.ImageResolution = size;
            _workspace.Renderer.SetHistogramScale(1.0);
            OnPropertyChanged(nameof(ImageWidth));
            OnPropertyChanged(nameof(ImageHeight));
        }
    }

    public int ImageHeight
    {
        get => _workspace.Ifs.ImageResolution.Height;
        set
        {
            double ratio = _workspace.Ifs.ImageResolution.Width / (double)_workspace.Ifs.ImageResolution.Height;
            var size = IsResolutionLinked
                ? new System.Drawing.Size((int)(value * ratio), value)
                : new System.Drawing.Size(_workspace.Ifs.ImageResolution.Width, value);
            if (!IsResolutionAccepted(size))
                return;

            _workspace.TakeSnapshot();
            _workspace.Ifs.ImageResolution = size;
            _workspace.Renderer.SetHistogramScale(1.0);
            OnPropertyChanged(nameof(ImageWidth));
            OnPropertyChanged(nameof(ImageHeight));
        }
    }

    [RelayCommand]
    private void ApplyResolutionPreset(int[] dims)
    {
        var size = new System.Drawing.Size(dims[0], dims[1]);
        if (!IsResolutionAccepted(size))
            return;

        _workspace.Ifs.ImageResolution = size;
        _workspace.Renderer.SetHistogramScale(1.0);
        OnPropertyChanged(nameof(ImageWidth));
        OnPropertyChanged(nameof(ImageHeight));
    }

    public void UpdatePreviewRenderSettings()
    {
        if (!IsFinalRenderingMode)
            SetPreviewRenderSettings();
    }

    private void SetPreviewRenderSettings()
    {
        Renderer.JitterMaxRadius = 0;
        Renderer.SplatMethod = SplatMethod.NearestBin;
        _workspace.Renderer.SetHistogramScaleToDisplay();
        OnPropertyChanged(nameof(Renderer));
        OnPropertyChanged(nameof(PreviewResolutionText));
    }

    private void SetFinalRenderSettings()
    {
        Renderer.SplatMethod = SplatMethod.Bilinear;
        _workspace.Renderer.SetHistogramScale(1.0);
        OnPropertyChanged(nameof(Renderer));
        OnPropertyChanged(nameof(PreviewResolutionText));
        OnPropertyChanged(nameof(JitterRadiusLabel));
    }
}
