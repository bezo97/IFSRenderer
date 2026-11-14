using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using IFSEngine.Model;
using IFSEngine.Rendering.GpuStructs;
using IFSEngine.Utility;

using Nito.AsyncEx;

using OpenTK.Graphics.OpenGL;
using OpenTK.Windowing.Common;

namespace IFSEngine.Rendering;

public sealed class RendererGL : IAsyncDisposable
{
    /// <summary>
    /// Invoked by the rendering thread. The frequency of updates is influenced by <see cref="EnablePerceptualUpdates"/>.
    /// </summary>
    public event EventHandler DisplayFramebufferUpdated;

    /// <summary>
    /// Invoked by the rendering thread when <see cref="TotalIterations"/> reaches the limit defined by <see cref="IFS.TargetIterationLevel"/>.
    /// </summary>
    public event EventHandler TargetIterationReached;

    public bool IsInitialized { get; private set; } = false;
    public bool IsRendering { get; private set; } = false;

    public bool UpdateDisplayOnRender { get; set; } = true;

    /// <summary>
    /// Enable perceptually equal difference between updates.
    /// </summary>
    public bool EnablePerceptualUpdates { get; set; } = true;

    /// <summary>
    /// Whether to enable Density Estimation.
    /// </summary>
    public bool EnableDE { get; set; } = false;

    /// <summary>
    /// Maximum kernel radius (in pixels) of the density estimation.
    /// The kernel width of a pixel is <code>de_max_radius / density^de_power</code>, so this is the width of a pixel with a density of 1 hit.
    /// 0 disables the density estimation (like flame's estimator_radius="0").
    /// </summary>
    public int DEMaxRadius { get; set; } = 20;

    /// <summary>
    /// Exponent of the kernel width decay (flame's estimator_curve, default 0.4).
    /// Higher values keep dense areas sharper.
    /// </summary>
    public double DEPower { get; set; } = 0.4;

    /// <summary>
    /// Minimum kernel radius (in pixels, flame's estimator_minimum, default 0).
    /// Forces all pixels to be blurred with at least this width, as an anti-aliasing technique.
    /// </summary>
    public double DEMinRadius { get; set; } = 0;

    public DEKernelType DEKernelType { get; set; } = DEKernelType.Gaussian;

    /// <summary>
    /// Number of dispatches since accumulation reset.
    /// This is needed for random generation.
    /// </summary>
    private int _dispatchCnt = 0;

    /// <summary> Pixel data is read back in bands of this size to support large images. </summary>
    private const long ReadbackBandBytes = 64L * 1024 * 1024;

    /// <summary> The biggest buffer size the graphics card supports in this graphics context (GL_MAX_TEXTURE_SIZE). Null: unknown before initialization. </summary>
    public int? MaxResolution { get; private set; }
    public int HistogramWidth { get; private set; } = 1920;
    public int HistogramHeight { get; private set; } = 1080;
    public int DisplayWidth { get; private set; } = 1280;
    public int DisplayHeight { get; private set; } = 720;

    private long HistogramPixels => (long)HistogramWidth * HistogramHeight;
    private long HistogramBufferBytes => HistogramPixels * 4 * sizeof(float);
    private long StagingHistogramBufferBytes => HistogramPixels * 4 * sizeof(uint);

    private string _includesSource;
    private List<TransformPlugin> _registeredTransforms;
    private List<EffectPlugin> _registeredPostfxs;

    public IFS LoadedParams { get; private set; } = new IFS();
    private bool _invalidHistogramResolution = false;
    private bool _invalidHistogramBuffer = false;
    private bool _invalidParamsBuffer = false;
    private bool _invalidPointsStateBuffer = false;

    /// <summary>
    /// Number of workgroups to be dispatched. Each workgroup consists of 64 kernel invocations. Default value is 256.
    /// </summary>
    public int WorkgroupCount { get; private set; } = 256;
    public async Task SetWorkgroupCount(int s)
    {
        WorkgroupCount = s;
        if (!IsInitialized)
            return;//May be set before buffer initialization
        await WithContext(() =>
        {
            GL.NamedBufferData(_pointsBufferHandle, InvocationCount * (4 * sizeof(float) + 2 * sizeof(float) + 2 * sizeof(int)), IntPtr.Zero, BufferUsageHint.StaticCopy);

            InvalidatePointsStateBuffer();
        });
    }

    private const int WorkgroupSize = 64;//nv:32, amd:64. Optimal is 64.

    /// <summary>
    /// Fixed-point scale used to quantize splats into the uint staging histogramData.
    /// Too high -> overflow, too low -> loss of precision, especially in HDR export.
    /// Ideal value depends on the densest bin in the histogramData, so not simple to determine.
    /// </summary>
    private const float FixedPointScale = 256.0f;

    private const ulong IterationsPerMerge = 1_000_000_000; //TODO: adjust

    private ulong _iterationsSinceLastMerge = 0;

    public int InvocationCount => WorkgroupCount * WorkgroupSize;

    /// <summary>
    /// Number of iterations a single invocation performed in the last dispatch.
    /// This value is adjusted after each dispatch in order to approach <see cref="TargetFramerate"/>
    /// </summary>
    public int InvocationIterations { get; private set; } = 500;

    /// <summary>
    /// Number of iterations the last dispatch performed.
    /// </summary>
    public ulong DispatchIterations => Convert.ToUInt64(InvocationIterations * InvocationCount);

    /// <summary>
    /// The render loop aims to reach the specified framerate by measuring compute kernel execution time and adjusting the workload size. Measured in Fps.
    /// </summary>
    public int TargetFramerate { get; set; } = 60;

    /// <summary>
    /// Total iterations since accumulation reset
    /// </summary>
    public ulong TotalIterations { get; private set; } = 0;

    public SplatMethod SplatMethod { get; set; } = SplatMethod.NearestBin;
    /// <summary>
    /// Maximum radius of the spatial filter.
    /// Higher values are slow to render.
    /// </summary>
    public double JitterMaxRadius { get; set; } = 0;//maximum jitter in pixels (0: no jitter)
    public double HistogramScale { get; private set; } = 1.0;
    /// <summary>
    /// Seed value used to generate random numbers. Recommended to change this for each animation frame.
    /// </summary>
    public uint Seed { get; set; } = 0;
    /// <summary>
    /// True when the level of <see cref="TotalIterations"/> is beyond <see cref="IFS.TargetIterationLevel"/>.
    /// Reset by <see cref="InvalidateHistogramBuffer"/>.
    /// </summary>
    public bool IsTargetIterationReached { get; private set; } = false;
    /// <summary>
    /// Whether to mark the area in focus with red. This is used as a visual aid when the user is changing the focus.
    /// Should be false when doing final render.
    /// </summary>
    public bool MarkAreaInFocus { get; set; } = false;

    private bool _updateDisplayNow = false;
    private readonly IGraphicsContext _ctx;

    private int _vertexShaderHandle;
    private int _vao;
    //compute shader handles
    private int _computeProgramHandle;
    private int _mergeProgramHandle;
    private int _histogramBufferHandle;
    private int _stagingHistogramBufferHandle;
    private int _settingsBufferHandle;
    private int _iteratorsBufferHandle;
    private int _aliasBufferHandle;
    private int _pointsBufferHandle;
    private int _paletteBufferHandle;
    private int _realParametersBufferHandle;
    private int _vec3ParametersBufferHandle;
    //fragment shader handles
    private int _tonemapProgramHandle;
    private int _deProgramHandle;
    private int _offscreenFBOHandle;
    private int _renderTextureHandle;
    //render targets for horizontal+vertical density estimation passes
    private int _deFboHorizontalPass;
    private int _deTextureHorizontalPass;
    private int _deRadiusTextureHorizontalPass;
    private int _deFboVerticalPass;
    private int _deTextureVerticalPass;
    //ping-pong FBOs for post-fx chaining
    private int _postFxFboA;
    private int _postFxTextureA;
    private int _postFxFboB;
    private int _postFxTextureB;
    private readonly List<int> _postFxProgramHandles = [];

    private readonly AsyncAutoResetEvent _stopRender = new(false);

    private readonly float[] _bufferClearColor = [0.0f, 0.0f, 0.0f, 1.0f]; //RGBA
    private readonly string _shadersPath = "IFSEngine.Rendering.Shaders.";
    private readonly bool _debugFlag = true;

    //https://gist.github.com/Vassalware/d47ff5e60580caf2cbbf0f31aa20af5d
    private static void DebugCallback(DebugSource source,
        DebugType type,
        int id,
        DebugSeverity severity,
        int length,
        IntPtr message,
        IntPtr userParam)
    {
        string messageString = Marshal.PtrToStringAnsi(message, length);

        System.Diagnostics.Debug.WriteLine($"{severity} {type} | {messageString}");

        if (type == DebugType.DebugTypeError)
        {
            throw new Exception(messageString);
        }
    }
    private static readonly DebugProc _debugProcCallback = DebugCallback;
    private static GCHandle _debugProcCallbackHandle;
    private int _timerQueryHandle;

    /// <summary>
    /// Number of iterator stucts in the buffer.
    /// </summary>
    private int _iteratorsBufferSize = 0;

    /// <summary>
    /// Number of real values in the buffer.
    /// </summary>
    private int _realParametersBufferSize = 0;

    /// <summary>
    /// Number of vec3 values in the buffer.
    /// </summary>
    private int _vec3ParametersBufferSize = 0;

    /// <summary>
    /// Number of iterators in the xaos matrix.
    /// </summary>
    private int _aliasBufferSize = 0;

    /// <summary>
    /// Number of colors in the buffer.
    /// </summary>
    private int _paletteBufferSize = 0;

    /// <summary>
    /// Creates a new renderer instance.
    /// <see cref="Initialize"/> must be called before starting the render loop.
    /// </summary>
    /// <param name="ctx"></param>
    public RendererGL(IGraphicsContext ctx)
    {
        _ctx = ctx;
    }

    public async Task Initialize(IEnumerable<string> includeSources, IEnumerable<TransformPlugin> transforms, IEnumerable<EffectPlugin> postFxs)
    {
        if (IsInitialized)
            throw new InvalidOperationException("Renderer is already initialized.");

        if (_debugFlag)
        {
            _debugProcCallbackHandle = GCHandle.Alloc(_debugProcCallback);
            GL.DebugMessageCallback(_debugProcCallback, IntPtr.Zero);
            GL.Enable(EnableCap.DebugOutput);
            GL.Enable(EnableCap.DebugOutputSynchronous);
        }

        _includesSource = string.Join(Environment.NewLine, includeSources);
        _registeredTransforms = transforms.ToList();
        _registeredPostfxs = postFxs.ToList();

        //attributeless rendering
        _vao = GL.GenVertexArray();
        GL.BindVertexArray(_vao);
        //empty vao

        InitCapabilities();
        InitBuffers();
        InitVertexShader();
        InitTonemapPass();
        InitDEPass();
        InitComputeProgram(_registeredTransforms);
        InitMergePass();
        InitPostFxPasses(_registeredPostfxs);
        InitPostFxPingPongFramebuffers();
        GL.DeleteShader(_vertexShaderHandle);

        _timerQueryHandle = GL.GenQuery();

        SetHistogramScaleToDisplay();

        IsInitialized = true;
        await SetWorkgroupCount(WorkgroupCount);

        InvalidateParamsBuffer();
    }

    public async Task LoadPlugins(IEnumerable<string> includeSources, IEnumerable<TransformPlugin> transforms, IEnumerable<EffectPlugin> postFxs)
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        await WithContext(() =>
        {
            _includesSource = string.Join(Environment.NewLine, includeSources);
            _registeredTransforms = transforms.ToList();
            _registeredPostfxs = postFxs.ToList();
            InitVertexShader();
            InitPostFxPasses(_registeredPostfxs);
            InitComputeProgram(_registeredTransforms);
            GL.DeleteShader(_vertexShaderHandle);
            InvalidateParamsBuffer();
        });
    }

    public void LoadParams(IFS p)
    {
        LoadedParams = p;
        InvocationIterations = 500;
        InvalidateParamsBuffer();
        SetHistogramScaleToDisplay();
    }

    /// <summary>
    /// Invalidates the data in the parameter buffers, which causes the render thread to update them.
    /// Also invalidates the accumulation and state buffers.
    /// Usually called whenever the loaded <see cref="IFS"/> structure or a parameter changes.
    /// </summary>
    public void InvalidateParamsBuffer()
    {
        InvalidateHistogramBuffer();
        _invalidParamsBuffer = true;
    }

    /// <summary>
    /// Invalidates the data in the histogramData buffer, which causes the render thread to empty it.
    /// Also invalidates the state buffer.
    /// Usually called whenever the <see cref="Camera"/> parameters are changed.
    /// </summary>
    public void InvalidateHistogramBuffer()
    {
        InvalidatePointsStateBuffer();
        IsTargetIterationReached = false;
        _invalidHistogramBuffer = true;
    }

    public void InvalidateDisplay() => _updateDisplayNow = true;

    private void InvalidatePointsStateBuffer() => _invalidPointsStateBuffer = true;

    public void SetHistogramScale(double scale)
    {
        HistogramScale = scale;
        int newWidth = (int)(LoadedParams.ImageResolution.Width * HistogramScale);
        int newHeight = (int)(LoadedParams.ImageResolution.Height * HistogramScale);
        if (newWidth != HistogramWidth || newHeight != HistogramHeight)
        {
            ValidateResolution(newWidth, newHeight);
            HistogramWidth = newWidth;
            HistogramHeight = newHeight;
            _invalidHistogramResolution = true;
            InvalidateHistogramBuffer();
        }
    }

    /// <exception cref="ArgumentOutOfRangeException">The resolution is empty.</exception>
    /// <exception cref="NotSupportedException">The graphics card cannot cover such a large image.</exception>
    public void ValidateResolution(int width, int height)
    {
        if (width < 1 || height < 1)
            throw new ArgumentOutOfRangeException(nameof(width), $"The resolution must be at least 1x1, but {width}x{height} was requested.");
        if (width > MaxResolution || height > MaxResolution)
            throw new NotSupportedException($"The maximum supported resolution for an image side is {MaxResolution}. Choose a smaller resolution.");
        long pixels = (long)width * height;
        if (pixels > int.MaxValue) // beyond 32 bit indexing limit
            throw new NotSupportedException($"The image is too large to index with 32 bit integers. Choose a smaller resolution.");
    }

    public void SetHistogramScaleToDisplay()
    {
        double rw = DisplayWidth / (double)LoadedParams.ImageResolution.Width;
        double rh = DisplayHeight / (double)LoadedParams.ImageResolution.Height;
        double rr = Math.Min(rw, rh) * .98;
        SetHistogramScale(rr);
    }

    private void UpdateHistogramResolution()
    {
        //resize histogramData buffers
        GL.NamedBufferData(_histogramBufferHandle, (nint)HistogramBufferBytes, IntPtr.Zero, BufferUsageHint.StaticCopy);
        GL.NamedBufferData(_stagingHistogramBufferHandle, (nint)StagingHistogramBufferBytes, IntPtr.Zero, BufferUsageHint.StaticCopy);

        GL.UseProgram(_mergeProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_mergeProgramHandle, "buffer_size"), HistogramWidth * HistogramHeight);

        // set new resolution uniforms
        GL.UseProgram(_computeProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "width"), HistogramWidth);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "height"), HistogramHeight);
        GL.UseProgram(_tonemapProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "width"), HistogramWidth);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "height"), HistogramHeight);
        GL.UseProgram(_deProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "width"), HistogramWidth);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "height"), HistogramHeight);
        foreach (var handle in _postFxProgramHandles)
        {
            GL.UseProgram(handle);
            GL.Uniform1(GL.GetUniformLocation(handle, "width"), HistogramWidth);
            GL.Uniform1(GL.GetUniformLocation(handle, "height"), HistogramHeight);
        }

        //resize post-fx pingpong textures
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _postFxTextureA);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.BindTexture(TextureTarget.Texture2D, _postFxTextureB);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        //resize density estimation pass textures
        GL.BindTexture(TextureTarget.Texture2D, _deTextureHorizontalPass);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.BindTexture(TextureTarget.Texture2D, _deTextureVerticalPass);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.BindTexture(TextureTarget.Texture2D, _deRadiusTextureHorizontalPass);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        //resize display texture
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _renderTextureHandle);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));

        GL.Viewport(0, 0, HistogramWidth, HistogramHeight);

        //must clear the display framebuffer since we're only blitting to it so garbage from previous resolution could remain visible.
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        GL.ClearBuffer(ClearBuffer.Color, 0, _bufferClearColor);
        _ctx.SwapBuffers();//clear back buffer
        GL.ClearBuffer(ClearBuffer.Color, 0, _bufferClearColor);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _offscreenFBOHandle);

        DisplayFramebufferUpdated?.Invoke(this, null);

        _invalidHistogramResolution = false;
    }

    public void SetDisplayResolution(int displayWidth, int displayHeight)
    {
        DisplayWidth = displayWidth;
        DisplayHeight = displayHeight;
        InvalidateDisplay();
    }

    public void DispatchCompute()
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        if (_invalidHistogramBuffer)
        {
            if (_invalidHistogramResolution)
            {
                UpdateHistogramResolution();
            }

            //reset accumulation
            GL.ClearNamedBufferData(_histogramBufferHandle, PixelInternalFormat.R32f, PixelFormat.Red, PixelType.Float, IntPtr.Zero);
            GL.ClearNamedBufferData(_stagingHistogramBufferHandle, PixelInternalFormat.R32ui, PixelFormat.RedInteger, PixelType.UnsignedInt, IntPtr.Zero);
            _invalidHistogramBuffer = false;
            _dispatchCnt = 0;
            TotalIterations = 0;
            _iterationsSinceLastMerge = 0;
            InvalidateDisplay();
            InvalidatePointsStateBuffer();//needed when IterationDepth is high

            //update settings struct
            var settings = new SettingsStruct
            {
                camera_params = LoadedParams.Camera.GetCameraParameters(),
                itnum = LoadedParams.Iterators.Count,
                fog_effect = (float)LoadedParams.FogEffect,
                palettecnt = LoadedParams.Palette.Colors.Count,
                entropy = (float)LoadedParams.Entropy,
                warmup = LoadedParams.Warmup,
                splat_method = (int)SplatMethod,
                jitter_max_radius = (float)JitterMaxRadius,
                mark_area_in_focus = MarkAreaInFocus ? 1 : 0
            };
            GL.NamedBufferSubData(_settingsBufferHandle, 0, Marshal.SizeOf<SettingsStruct>(), ref settings);

        }

        if (_invalidParamsBuffer)
        {
            //generate iterator and transform structs
            var its = new List<IteratorStruct>();
            var allRealParams = new List<float>();
            var allVec3Params = new List<Vector4>();
            var currentIterators = LoadedParams.Iterators.ToList();
            //start weights -> alias method tables
            double sumStartWeights = currentIterators.Sum(i => i.StartWeight);
            if (sumStartWeights == 0.0)
            {
                //TODO: throw new InvalidOperationException("Invalid params: No input iterator found.");
                return;
            }
            var normalizedStartWeights = currentIterators.Select(i => i.StartWeight / sumStartWeights).ToList();
            var aliasTables = AliasMethod.GenerateAliasTable(normalizedStartWeights).ToList();
            for (int iti = 0; iti < currentIterators.Count; iti++)
            {
                var it = currentIterators[iti];
                //iterators
                its.Add(new IteratorStruct
                {
                    tfId = _registeredTransforms.IndexOf(it.Transform),
                    real_params_index = allRealParams.Count,
                    vec3_params_index = allVec3Params.Count,
                    color_speed = (float)it.ColorSpeed,
                    color_index = (float)it.ColorIndex,
                    opacity = (float)it.Opacity,
                    shading_mode = (int)it.ShadingMode,
                    tf_mix = (float)it.Mix,
                    tf_add = (float)it.Add,
                    reset_alias = aliasTables[iti].k,
                    reset_prob = (float)aliasTables[iti].u
                });
                //collect transform params
                allRealParams.AddRange(it.RealParams.Values.Select(p => (float)p).ToList());
                allVec3Params.AddRange(it.Vec3Params.Values.Select(p => new Vector4(p, 0.0f)).ToList());
            }

            if (its.Count == _iteratorsBufferSize)
                GL.NamedBufferSubData(_iteratorsBufferHandle, 0, _iteratorsBufferSize * Marshal.SizeOf<IteratorStruct>(), its.ToArray());
            else
            {//resize buffer when number of iterators change
                _iteratorsBufferSize = its.Count;
                GL.NamedBufferData(_iteratorsBufferHandle, _iteratorsBufferSize * Marshal.SizeOf<IteratorStruct>(), its.ToArray(), BufferUsageHint.DynamicDraw);
            }

            if (allRealParams.Count == _realParametersBufferSize)
                GL.NamedBufferSubData(_realParametersBufferHandle, 0, _realParametersBufferSize * 4 * sizeof(float), allRealParams.Select(f => new Vector4(f)).ToArray());
            else
            {//resize buffer when number of real parameters change
                _realParametersBufferSize = allRealParams.Count;
                GL.NamedBufferData(_realParametersBufferHandle, _realParametersBufferSize * 4 * sizeof(float), allRealParams.Select(f => new Vector4(f)).ToArray(), BufferUsageHint.DynamicDraw);
            }

            if (allVec3Params.Count == _vec3ParametersBufferSize)
                GL.NamedBufferSubData(_vec3ParametersBufferHandle, 0, _vec3ParametersBufferSize * 4 * sizeof(float), allVec3Params.ToArray());
            else
            {//resize buffer when number of vec3 parameters change
                _vec3ParametersBufferSize = allVec3Params.Count;
                GL.NamedBufferData(_vec3ParametersBufferHandle, _vec3ParametersBufferSize * 4 * sizeof(float), allVec3Params.ToArray(), BufferUsageHint.DynamicDraw);
            }

            //normalize base weights
            double SumWeights = currentIterators.Sum(i => i.BaseWeight);
            var normalizedBaseWeights = currentIterators.ToDictionary(i => i, i => i.BaseWeight / SumWeights);
            var xaosAliasTables = new List<(double u, int k)>();
            foreach (var it in currentIterators)
            {
                var itWeights = new List<double>(currentIterators.Count);
                foreach (var toIt in currentIterators)
                {
                    if (it.WeightTo.TryGetValue(toIt, out var value))//multiply with base weights
                        itWeights.Add(value * normalizedBaseWeights[toIt]);
                    else//fill missing transitions with 0
                        itWeights.Add(0);
                }
                double sumw = itWeights.Sum();
                if (sumw > 0)
                {
                    itWeights = itWeights.Select(w => w / sumw).ToList();//normalize xaos weights
                    xaosAliasTables.AddRange(AliasMethod.GenerateAliasTable(itWeights));
                }
                else
                {//iteration resets here because there are no outgoing weights. Mark this with -1
                    xaosAliasTables.AddRange(Enumerable.Repeat((-1.0, -1), currentIterators.Count));
                }
            }

            //update xaos alias tables
            if (currentIterators.Count == _aliasBufferSize)
                GL.NamedBufferSubData(_aliasBufferHandle, 0, _aliasBufferSize * _aliasBufferSize * sizeof(float) * 4, xaosAliasTables.Select(t => new Vector4((float)t.u, t.k, 0f, 0f)).ToArray());
            else
            {//resize buffer when number of iterators change
                _aliasBufferSize = currentIterators.Count;
                GL.NamedBufferData(_aliasBufferHandle, _aliasBufferSize * _aliasBufferSize * sizeof(float) * 4, xaosAliasTables.Select(t => new Vector4((float)t.u, t.k, 0f, 0f)).ToArray(), BufferUsageHint.DynamicDraw);
            }

            //update palette
            if (LoadedParams.Palette.Colors.Count == _paletteBufferSize)
                GL.NamedBufferSubData(_paletteBufferHandle, 0, _paletteBufferSize * sizeof(float) * 4, LoadedParams.Palette.Colors.ToArray());
            else
            {//resize buffer when number of palette colors change
                _paletteBufferSize = LoadedParams.Palette.Colors.Count;
                GL.NamedBufferData(_paletteBufferHandle, _paletteBufferSize * sizeof(float) * 4, LoadedParams.Palette.Colors.ToArray(), BufferUsageHint.DynamicDraw);
            }

            _invalidParamsBuffer = false;
        }

        GL.UseProgram(_computeProgramHandle);
        //these values can change every dispatch
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "reset_points_state"), _invalidPointsStateBuffer ? 1 : 0);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "dispatch_cnt"), _dispatchCnt);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "invocation_iters"), InvocationIterations);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "seed"), Seed);

        GL.MemoryBarrier(MemoryBarrierFlags.ShaderStorageBarrierBit);
        GL.DispatchCompute(WorkgroupCount, 1, 1);
        _invalidPointsStateBuffer = false;
        _dispatchCnt++;
        TotalIterations += DispatchIterations;

        _iterationsSinceLastMerge += DispatchIterations;
        if (_iterationsSinceLastMerge >= IterationsPerMerge)
        {//staging histogramData has received enough splats, merge
            DispatchHistogramMerge();
        }

    }

    /// <summary>
    /// Dispatches a compute program that merges the staging histogramData into the master histogramData and zeroes it for reuse.
    /// </summary>
    public void DispatchHistogramMerge()
    {
        GL.UseProgram(_mergeProgramHandle);
        GL.MemoryBarrier(MemoryBarrierFlags.ShaderStorageBarrierBit);
        GL.DispatchCompute((uint)((HistogramPixels + WorkgroupSize - 1) / WorkgroupSize), 1, 1);
        _iterationsSinceLastMerge = 0;
    }

    public void RenderImage()
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        GL.MemoryBarrier(MemoryBarrierFlags.ShaderStorageBarrierBit);

        uint maxDensity = 1 + (uint)(TotalIterations / (ulong)HistogramPixels);
        bool de = EnableDE && DEMaxRadius > 0;

        if (de)
        {
            //density estimation pass 1: horizontal blur of the log-scaled accumulation
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _deFboHorizontalPass);
            GL.UseProgram(_deProgramHandle);
            GL.BindVertexArray(_vao);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "de_pass"), 0);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "de_max_radius"), (float)DEMaxRadius);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "de_min_radius"), (float)DEMinRadius);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "de_power"), (float)DEPower);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "de_kernel"), (int)DEKernelType);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "brightness"), (float)LoadedParams.Brightness);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "max_density"), maxDensity);
            GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);

            //density estimation pass 2: vertical blur
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _deFboVerticalPass);
            GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "de_pass"), 1);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, _deTextureHorizontalPass);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, _deRadiusTextureHorizontalPass);
            GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        }

        //tonemapping
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _offscreenFBOHandle);
        GL.UseProgram(_tonemapProgramHandle);
        GL.BindVertexArray(_vao);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "de_enabled"), de ? 1 : 0);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "max_density"), maxDensity);//apo:*0.001//draw quad
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "brightness"), (float)LoadedParams.Brightness);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "inv_gamma"), (float)(1.0f / LoadedParams.Gamma));
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "gamma_threshold"), (float)LoadedParams.GammaThreshold);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "vibrancy"), (float)LoadedParams.Vibrancy);
        GL.Uniform3(GL.GetUniformLocation(_tonemapProgramHandle, "bg_color"), LoadedParams.BackgroundColor.R / 255.0f, LoadedParams.BackgroundColor.G / 255.0f, LoadedParams.BackgroundColor.B / 255.0f);
        if (de)
        {
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, _deTextureVerticalPass);
        }
        GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);

        ApplyPostFxPasses();

    }

    /// <summary>
    /// Fast write finished image from offscreen framebuffer to the center of the display framebuffer (0) with a small margin.
    /// </summary>
    private void BlitToDisplayFramebuffer()
    {
        float rw = DisplayWidth / (float)HistogramWidth;
        float rh = DisplayHeight / (float)HistogramHeight;
        float rr = (rw < rh ? rw : rh) * .98f;//
        GL.BlitNamedFramebuffer(_offscreenFBOHandle,
            0, 0, 0, HistogramWidth, HistogramHeight,
            (int)(DisplayWidth / 2 - HistogramWidth / 2 * rr),
            (int)(DisplayHeight / 2 - HistogramHeight / 2 * rr),
            (int)(DisplayWidth / 2 + HistogramWidth / 2 * rr),
            (int)(DisplayHeight / 2 + HistogramHeight / 2 * rr),
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        // Workaround: On AMD the AlphaBits=0 is ignored for some reason,
        // so we need to clear the alpha channel before diplaying to avoid "white" background problem.
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, 0);
        GL.ColorMask(false, false, false, true);
        GL.ClearBuffer(ClearBuffer.Color, 0, _bufferClearColor);
        GL.ColorMask(true, true, true, true);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _offscreenFBOHandle);
    }

    private void AdjustWorkloadSize()
    {
        GL.GetQueryObject(_timerQueryHandle, GetQueryObjectParam.QueryResult, out int timerQueryResultNs); //blocking call
        int actualMs = timerQueryResultNs / 1000000;//ns to ms
        int targetMs = 1000 / TargetFramerate;
        double adjustment = (actualMs > targetMs) ? 0.66 : 1.1;
        int adjustedInvocationIters = (int)(InvocationIterations * adjustment);
        InvocationIterations = Math.Clamp(adjustedInvocationIters, 50, 20000);
    }

    public void StartRenderLoop()
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        if (!IsRendering)
        {
            IsRendering = true;

            if (_ctx.IsCurrent)
                _ctx.MakeNoneCurrent();

            ThreadPool.QueueUserWorkItem((_) =>
            {
                _ctx.MakeCurrent();
                while (IsRendering)
                {
                    GL.BeginQuery(QueryTarget.TimeElapsed, _timerQueryHandle);
                    DispatchCompute();//compute the histogramData
                    GL.EndQuery(QueryTarget.TimeElapsed);

                    AdjustWorkloadSize();

                    bool target = BitOperations.Log2(1 + TotalIterations / (ulong)HistogramPixels) >= LoadedParams.TargetIterationLevel;
                    bool isTargetIterationReachedByCurrentDispatch = !IsTargetIterationReached && target;
                    IsTargetIterationReached = target;

                    bool isPerceptuallyEqualFrame = BitOperations.IsPow2(_dispatchCnt);

                    if (_updateDisplayNow || isTargetIterationReachedByCurrentDispatch || (UpdateDisplayOnRender && (!EnablePerceptualUpdates || (EnablePerceptualUpdates && isPerceptuallyEqualFrame))))
                    {
                        //render image from histogramData
                        RenderImage();
                        //display the image
                        BlitToDisplayFramebuffer();
                        _ctx.SwapBuffers();
                        _updateDisplayNow = false;
                        DisplayFramebufferUpdated?.Invoke(this, null);
                    }

                    if (isTargetIterationReachedByCurrentDispatch)
                        TargetIterationReached?.Invoke(this, null);
                }
                GL.Finish();
                _ctx.MakeNoneCurrent();
                _stopRender.Set();
            });
        }
    }

    /// <summary>
    /// Wait for the render thread to stop.
    /// </summary>
    public async Task StopRenderLoop()
    {
        if (!IsRendering)
            throw new InvalidOperationException("The render loop is not running.");
        IsRendering = false;
        await _stopRender.WaitAsync();
    }

    /// <summary>
    /// Helper to call opengl from current thread with context. Stops the render thread if context is not current.
    /// </summary>
    /// <param name="action"></param>
    /// <returns></returns>
    private async Task WithContext(Action action)
    {
        bool renderingPaused = IsRendering && !_ctx.IsCurrent;
        if (renderingPaused)
            await StopRenderLoop();
        bool wasCurrentContext = _ctx.IsCurrent;
        if (!_ctx.IsCurrent)
            _ctx.MakeCurrent();//acquire
        action();
        if (!wasCurrentContext)
            _ctx.MakeNoneCurrent();//release
        if (renderingPaused)
            StartRenderLoop();//restart render thread if it was running
    }

    /// <summary>
    /// Writes the pixel data to the specified pointer.
    /// The format is ubyte, bgra, which is ideal for filling a bitmap buffer quickly.
    /// </summary>
    /// <param name="ptr">BitmapData.Scan0 or WriteableBitmap.BackBuffer</param>
    /// <remarks>        
    /// The resulting bitmap requires further transformations: 
    /// <list type="bullet">
    /// <item> Image must be flipped vertically </item>
    /// <item> Alpha channel may be removed </item>
    /// </list>
    /// </remarks>
    public async Task CopyPixelDataToBitmap(IntPtr ptr)
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        InvalidateDisplay();
        await WithContext(() =>
        {
            ReadPixelsInBands(ptr, PixelFormat.Bgra, PixelType.UnsignedByte, 4);
        });
    }

    /// <summary>
    /// Format: float[y, x, rgba]
    /// </summary>
    /// 
    /// <remarks>
    /// For large images, GC configuration is required in App.config to avoid <see cref="OutOfMemoryException"/>:
    /// <code>gcAllowVeryLargeObjects</code>
    /// The LargeObjectHeap may be collected manually:
    /// <code>
    /// GCSettings.LargeObjectHeapCompactionMode = CompactOnce;
    /// GC.Collect();
    /// </code>
    /// 
    /// The resulting bitmap requires further transformations: 
    /// <list type="bullet">
    /// <item> Image must be flipped vertically </item>
    /// <item> Alpha channel may be removed </item>
    /// </list>
    /// </remarks>
    public async Task<float[,,]> ReadPixelData()
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        InvalidateDisplay();
        float[,,] o = new float[HistogramHeight, HistogramWidth, 4];
        var handle = GCHandle.Alloc(o, GCHandleType.Pinned);
        try
        {
            await WithContext(() =>
            {
                ReadPixelsInBands(handle.AddrOfPinnedObject(), PixelFormat.Rgba, PixelType.Float, 4);
            });
        }
        finally
        {
            handle.Free();
        }

        return o;
    }

    /// <summary>
    /// Copies the display framebuffer to <paramref name="target"/> in bands to support large images.
    /// Traget size must be <see cref="HistogramWidth"/> x <see cref="HistogramHeight"/> x <paramref name="bytesPerPixel"/>.
    /// </summary>
    private void ReadPixelsInBands(IntPtr target, PixelFormat format, PixelType pixelType, int bytesPerPixel)
    {
        long rowBytes = (long)HistogramWidth * bytesPerPixel;
        int bandHeight = (int)Math.Max(1, ReadbackBandBytes / rowBytes);
        for (int y = 0; y < HistogramHeight; y += bandHeight)
        {
            int rows = Math.Min(bandHeight, HistogramHeight - y);
            GL.ReadPixels(0, y, HistogramWidth, rows, format, pixelType, new IntPtr(target.ToInt64() + y * rowBytes));
        }
    }

    public async Task<float[][][]> ReadHistogramData()
    {
        if (!IsInitialized)
            throw NewNotInitializedException();

        InvalidateDisplay();
        int bufferLength = (int)HistogramPixels * 4;
        var bufferData = new float[bufferLength];
        var stagingBufferData = new uint[bufferLength];
        await WithContext(() =>
        {
            GL.GetNamedBufferSubData<float>(_histogramBufferHandle, IntPtr.Zero, (nint)HistogramBufferBytes, bufferData);
            GL.GetNamedBufferSubData<uint>(_stagingHistogramBufferHandle, IntPtr.Zero, (nint)StagingHistogramBufferBytes, stagingBufferData);
        });

        var div = LoadedParams.Brightness * (1 + (TotalIterations / (ulong)HistogramPixels));
        var histogramData = new float[HistogramHeight][][];
        for (int py = 0; py < HistogramHeight; py++)
        {
            histogramData[py] = new float[HistogramWidth][];
            for (int px = 0; px < HistogramWidth; px++)
            {
                int idx = (py * HistogramWidth + px) * 4;
                histogramData[py][px] =
                [
                    (float)((bufferData[idx + 0] + stagingBufferData[idx + 0] / FixedPointScale) / div),
                    (float)((bufferData[idx + 1] + stagingBufferData[idx + 1] / FixedPointScale) / div),
                    (float)((bufferData[idx + 2] + stagingBufferData[idx + 2] / FixedPointScale) / div),
                    (float)((bufferData[idx + 3] + stagingBufferData[idx + 3] / FixedPointScale) / div)
                ];
            }
        }

        //flip vertically (GL origin is bottom-left)
        Array.Reverse(histogramData);

        return histogramData;
    }

    private void InitDEPass()
    {
        var resource = typeof(RendererGL).GetTypeInfo().Assembly.GetManifestResourceStream(_shadersPath + "de.frag.shader");
        string deShaderSource = new StreamReader(resource).ReadToEnd();
        //compile de shader
        int deShaderH = GL.CreateShader(ShaderType.FragmentShader);
        GL.ShaderSource(deShaderH, deShaderSource);
        GL.CompileShader(deShaderH);
        GL.GetShader(deShaderH, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error compiling {0} shader: {1}", ShaderType.FragmentShader.ToString(), GL.GetShaderInfoLog(deShaderH)));
        }

        _deProgramHandle = GL.CreateProgram();
        GL.AttachShader(_deProgramHandle, _vertexShaderHandle);
        GL.AttachShader(_deProgramHandle, deShaderH);
        GL.LinkProgram(_deProgramHandle);
        GL.GetProgram(_deProgramHandle, GetProgramParameterName.LinkStatus, out status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error linking de program: {0}", GL.GetProgramInfoLog(_deProgramHandle)));
        }

        GL.DetachShader(_deProgramHandle, _vertexShaderHandle);
        GL.DetachShader(_deProgramHandle, deShaderH);
        GL.DeleteShader(deShaderH);

        //render targets for the two de passes (textures resized in UpdateHistogramResolution)
        //horizontal pass: log-scaled value plus a second attachment carrying the kernel radius for the vertical pass
        _deFboHorizontalPass = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _deFboHorizontalPass);
        _deTextureHorizontalPass = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _deTextureHorizontalPass);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _deTextureHorizontalPass, 0);
        _deRadiusTextureHorizontalPass = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _deRadiusTextureHorizontalPass);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1, TextureTarget.Texture2D, _deRadiusTextureHorizontalPass, 0);
        //explicitly set both draw buffers (some drivers do not draw to the second attachment by default)
        GL.DrawBuffers(2, [DrawBuffersEnum.ColorAttachment0, DrawBuffersEnum.ColorAttachment1]);
        if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
            throw new Exception("DE Frame Buffer Error");

        //vertical pass: final color, single attachment
        _deFboVerticalPass = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _deFboVerticalPass);
        _deTextureVerticalPass = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _deTextureVerticalPass);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _deTextureVerticalPass, 0);
        GL.DrawBuffers(1, [DrawBuffersEnum.ColorAttachment0]);
        if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
            throw new Exception("DE Frame Buffer Error");
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _offscreenFBOHandle);

        GL.UseProgram(_deProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "pass_0_output_color"), 0);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "pass_0_output_radius"), 1);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "fixed_point_scale"), FixedPointScale);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "width"), HistogramWidth);
        GL.Uniform1(GL.GetUniformLocation(_deProgramHandle, "height"), HistogramHeight);
    }

    private void InitVertexShader()
    {
        var assembly = typeof(RendererGL).GetTypeInfo().Assembly;

        _vertexShaderHandle = GL.CreateShader(ShaderType.VertexShader);
        GL.ShaderSource(_vertexShaderHandle, new StreamReader(assembly.GetManifestResourceStream(_shadersPath + "quad.vert.shader")).ReadToEnd());
        GL.CompileShader(_vertexShaderHandle);
        GL.GetShader(_vertexShaderHandle, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error compiling {0} shader: {1}", ShaderType.VertexShader.ToString(), GL.GetShaderInfoLog(_vertexShaderHandle)));
        }
    }

    private void InitTonemapPass()
    {
        var assembly = typeof(RendererGL).GetTypeInfo().Assembly;

        var fragmentShader = GL.CreateShader(ShaderType.FragmentShader);
        GL.ShaderSource(fragmentShader, new StreamReader(assembly.GetManifestResourceStream(_shadersPath + "tonemap.frag.shader")).ReadToEnd());
        GL.CompileShader(fragmentShader);
        GL.GetShader(fragmentShader, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error compiling {0} shader: {1}", ShaderType.FragmentShader.ToString(), GL.GetShaderInfoLog(fragmentShader)));
        }

        //init display image texture
        _renderTextureHandle = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _renderTextureHandle);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, _bufferClearColor);
        //TODO: display resolution?
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));

        _offscreenFBOHandle = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _offscreenFBOHandle);//offscreen
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _renderTextureHandle, 0);
        if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
            throw new Exception("Frame Buffer Error");

        _tonemapProgramHandle = GL.CreateProgram();
        GL.AttachShader(_tonemapProgramHandle, _vertexShaderHandle);
        GL.AttachShader(_tonemapProgramHandle, fragmentShader);
        GL.LinkProgram(_tonemapProgramHandle);
        GL.GetProgram(_tonemapProgramHandle, GetProgramParameterName.LinkStatus, out status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error linking program: {0}", GL.GetProgramInfoLog(_tonemapProgramHandle)));
        }

        GL.DetachShader(_tonemapProgramHandle, _vertexShaderHandle);
        GL.DetachShader(_tonemapProgramHandle, fragmentShader);
        GL.DeleteShader(fragmentShader);

        GL.UseProgram(_tonemapProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "fixed_point_scale"), FixedPointScale);
        GL.Uniform1(GL.GetUniformLocation(_tonemapProgramHandle, "de_result"), 0);
    }

    /// <summary>
    /// Creates ping-pong framebuffers and textures for post-fx chaining.
    /// </summary>
    private void InitPostFxPingPongFramebuffers()
    {
        _postFxFboA = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _postFxFboA);
        _postFxTextureA = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _postFxTextureA);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, _bufferClearColor);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _postFxTextureA, 0);

        _postFxFboB = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _postFxFboB);
        _postFxTextureB = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _postFxTextureB);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, _bufferClearColor);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, HistogramWidth, HistogramHeight, 0, PixelFormat.Rgba, PixelType.Float, new IntPtr(0));
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _postFxTextureB, 0);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _offscreenFBOHandle);
    }

    /// <summary>
    /// Creates/recreates opengl programs for all registered postfx plugins.
    /// </summary>
    private void InitPostFxPasses(IEnumerable<EffectPlugin> postFxs)
    {
        //delete old programs
        foreach (var handle in _postFxProgramHandles)
            if (handle != 0)
                GL.DeleteProgram(handle);
        _postFxProgramHandles.Clear();

        foreach (var postfx in postFxs)
            _postFxProgramHandles.Add(InitPostFxPass(postfx));
    }

    /// <summary>
    /// Creates the opengl program for the specified post-processing effect.
    /// </summary>
    /// <returns>The handle of the created program.</returns>
    private int InitPostFxPass(EffectPlugin postfx)
    {
        var assembly = typeof(RendererGL).GetTypeInfo().Assembly;
        string shaderTemplate = new StreamReader(assembly.GetManifestResourceStream(_shadersPath + "postfx.frag.shader")).ReadToEnd();
        //insert includes
        string shaderSource = shaderTemplate.Replace("@includes", _includesSource);
        //replace the snippet placeholder with the plugin's source code
        shaderSource = shaderSource.Replace("@PostFxSnippet", postfx.SourceCode);

        int fragmentShader = GL.CreateShader(ShaderType.FragmentShader);
        GL.ShaderSource(fragmentShader, shaderSource);
        GL.CompileShader(fragmentShader);
        GL.GetShader(fragmentShader, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error compiling postfx '{0}' shader: {1}", postfx.Name, GL.GetShaderInfoLog(fragmentShader)));
        }

        int programHandle = GL.CreateProgram();
        GL.AttachShader(programHandle, _vertexShaderHandle);
        GL.AttachShader(programHandle, fragmentShader);
        GL.LinkProgram(programHandle);
        GL.GetProgram(programHandle, GetProgramParameterName.LinkStatus, out status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error linking postfx '{0}' program: {1}", postfx.Name, GL.GetProgramInfoLog(programHandle)));
        }

        GL.DetachShader(programHandle, _vertexShaderHandle);
        GL.DetachShader(programHandle, fragmentShader);
        GL.DeleteShader(fragmentShader);

        GL.UseProgram(programHandle);
        GL.Uniform1(GL.GetUniformLocation(programHandle, "width"), HistogramWidth);
        GL.Uniform1(GL.GetUniformLocation(programHandle, "height"), HistogramHeight);

        return programHandle;
    }

    /// <summary>
    /// Applies each enabled post-processing effect, chaining them via ping-pong textures.
    /// </summary>
    private void ApplyPostFxPasses()
    {
        var enabledLayers = LoadedParams.PostEffects.Where(i => i.Enabled).ToList();
        if (enabledLayers.Count == 0)
            return;

        //blit the tonemap/DE result into the first ping-pong texture
        GL.BlitNamedFramebuffer(_offscreenFBOHandle, _postFxFboA,
            0, 0, HistogramWidth, HistogramHeight,
            0, 0, HistogramWidth, HistogramHeight,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);

        //apply each layer in order
        for (int i = 0; i < enabledLayers.Count; i++)
        {
            var layer = enabledLayers[i];
            int programIndex = _registeredPostfxs.IndexOf(layer.Effect);
            if (programIndex < 0 || programIndex >= _postFxProgramHandles.Count)
                throw new Exception($"Postfx program not found for effect '{layer.Effect.Name}'.");

            int programHandle = _postFxProgramHandles[programIndex];
            GL.UseProgram(programHandle);

            //bind the source texture
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, (i % 2 == 0) ? _postFxTextureA : _postFxTextureB);
            GL.Uniform1(GL.GetUniformLocation(programHandle, "tex"), 0);
            GL.Uniform1(GL.GetUniformLocation(programHandle, "palette_colors_count"), LoadedParams.Palette.Colors.Count);

            //set up param arrays for this postfx
            float[] realParams = layer.RealParams.Values.Select(v => (float)v).ToArray();
            if (realParams.Length > 0)
                GL.Uniform1(GL.GetUniformLocation(programHandle, "postfx_real_params"), realParams.Length, ref realParams[0]);
            float[] vec3Data = layer.Vec3Params.Values.SelectMany(v => new float[] { v.X, v.Y, v.Z }).ToArray();
            if (vec3Data.Length > 0)
                GL.Uniform3(GL.GetUniformLocation(programHandle, "postfx_vec3_params"), vec3Data.Length / 3, ref vec3Data[0]);

            //render to the other FBO
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, (i % 2 == 0) ? _postFxFboB : _postFxFboA);
            GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        }

        //copy final result back to the offscreen FBO
        int finalFbo = (enabledLayers.Count % 2 == 0) ? _postFxFboA : _postFxFboB;
        GL.BlitNamedFramebuffer(finalFbo, _offscreenFBOHandle,
            0, 0, HistogramWidth, HistogramHeight,
            0, 0, HistogramWidth, HistogramHeight,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);

        //restore offscreen FBO as active
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _offscreenFBOHandle);
    }

    private void InitComputeProgram(IEnumerable<TransformPlugin> transforms)
    {
        //load functions
        string transformsSource = "";
        for (int tfIndex = 0; tfIndex < transforms.Count(); tfIndex++)
        {
            var tf = transforms.ElementAt(tfIndex);
            transformsSource += $@"
if (iter.tfId == {tfIndex})
{{
{tf.SourceCode}
}}
";
        }

        //assemble source string
        var resource = typeof(RendererGL).GetTypeInfo().Assembly.GetManifestResourceStream(_shadersPath + "ifs_kernel.comp.shader");
        string computeShaderSource = new StreamReader(resource).ReadToEnd();

        //insert includes
        computeShaderSource = computeShaderSource.Replace("@includes", _includesSource);
        //insert transforms
        computeShaderSource = computeShaderSource.Replace("@transforms", transformsSource);

        //compile compute shader
        int computeShaderH = GL.CreateShader(ShaderType.ComputeShader);
        GL.ShaderSource(computeShaderH, computeShaderSource);
        GL.CompileShader(computeShaderH);
        GL.GetShader(computeShaderH, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error compiling {0} shader: {1}", ShaderType.ComputeShader.ToString(), GL.GetShaderInfoLog(computeShaderH)));
        }

        //free previous resources
        if (_computeProgramHandle != 0)
            GL.DeleteProgram(_computeProgramHandle);
        //build shader program
        _computeProgramHandle = GL.CreateProgram();
        GL.AttachShader(_computeProgramHandle, computeShaderH);
        GL.LinkProgram(_computeProgramHandle);
        GL.GetProgram(_computeProgramHandle, GetProgramParameterName.LinkStatus, out status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error linking de program: {0}", GL.GetProgramInfoLog(_computeProgramHandle)));
        }
        GL.DetachShader(_computeProgramHandle, computeShaderH);
        GL.DeleteShader(computeShaderH);

        GL.UseProgram(_computeProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "width"), HistogramWidth);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "height"), HistogramHeight);
        GL.Uniform1(GL.GetUniformLocation(_computeProgramHandle, "fixed_point_scale"), FixedPointScale);

    }

    private void InitMergePass()
    {
        var assembly = typeof(RendererGL).GetTypeInfo().Assembly;
        var resource = assembly.GetManifestResourceStream(_shadersPath + "histogram_merge.comp.shader");
        if (resource == null)
            throw new InvalidOperationException("histogram_merge.comp.shader embedded resource not found.");

        int mergeShaderH = GL.CreateShader(ShaderType.ComputeShader);
        GL.ShaderSource(mergeShaderH, new StreamReader(resource).ReadToEnd());
        GL.CompileShader(mergeShaderH);
        GL.GetShader(mergeShaderH, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error compiling {0} shader: {1}", ShaderType.ComputeShader.ToString(), GL.GetShaderInfoLog(mergeShaderH)));
        }

        _mergeProgramHandle = GL.CreateProgram();
        GL.AttachShader(_mergeProgramHandle, mergeShaderH);
        GL.LinkProgram(_mergeProgramHandle);
        GL.GetProgram(_mergeProgramHandle, GetProgramParameterName.LinkStatus, out status);
        if (status == 0)
        {
            throw new Exception(
                string.Format("Error linking merge program: {0}", GL.GetProgramInfoLog(_mergeProgramHandle)));
        }

        GL.DetachShader(_mergeProgramHandle, mergeShaderH);
        GL.DeleteShader(mergeShaderH);

        GL.UseProgram(_mergeProgramHandle);
        GL.Uniform1(GL.GetUniformLocation(_mergeProgramHandle, "fixed_point_scale"), FixedPointScale);
    }

    private void InitCapabilities()
    {
        var viewport = new int[2];
        GL.GetInteger(GetPName.MaxViewportDims, viewport);
        MaxResolution = Math.Min(GL.GetInteger(GetPName.MaxTextureSize), Math.Min(viewport[0], viewport[1]));
    }

    private void InitBuffers()
    {
        //create buffers
        _settingsBufferHandle = GL.GenBuffer();
        _pointsBufferHandle = GL.GenBuffer();
        _histogramBufferHandle = GL.GenBuffer();
        _stagingHistogramBufferHandle = GL.GenBuffer();
        _iteratorsBufferHandle = GL.GenBuffer();
        _aliasBufferHandle = GL.GenBuffer();
        _paletteBufferHandle = GL.GenBuffer();
        _realParametersBufferHandle = GL.GenBuffer();
        _vec3ParametersBufferHandle = GL.GenBuffer();

        //bind and allocate fixed-size buffers
        GL.BindBuffer(BufferTarget.UniformBuffer, _settingsBufferHandle);
        GL.BufferData(BufferTarget.UniformBuffer, Marshal.SizeOf<SettingsStruct>(), IntPtr.Zero, BufferUsageHint.StreamDraw);

        //bind varying-size buffers to targets, without allocation
        GL.BindBuffer(BufferTarget.ShaderStorageBuffer, _pointsBufferHandle);
        GL.BindBuffer(BufferTarget.ShaderStorageBuffer, _histogramBufferHandle);
        GL.BindBuffer(BufferTarget.ShaderStorageBuffer, _stagingHistogramBufferHandle);
        GL.BindBuffer(BufferTarget.UniformBuffer, _iteratorsBufferHandle);
        GL.BindBuffer(BufferTarget.UniformBuffer, _aliasBufferHandle);
        GL.BindBuffer(BufferTarget.UniformBuffer, _paletteBufferHandle);
        GL.BindBuffer(BufferTarget.UniformBuffer, _realParametersBufferHandle);
        GL.BindBuffer(BufferTarget.UniformBuffer, _vec3ParametersBufferHandle);

        //bind buffers to layout:
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 0, _pointsBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 1, _stagingHistogramBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 2, _histogramBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.UniformBuffer, 2, _settingsBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.UniformBuffer, 3, _iteratorsBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.UniformBuffer, 4, _aliasBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.UniformBuffer, 5, _paletteBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.UniformBuffer, 6, _realParametersBufferHandle);
        GL.BindBufferBase(BufferRangeTarget.UniformBuffer, 7, _vec3ParametersBufferHandle);

    }

    private static InvalidOperationException NewNotInitializedException() => new("Renderer is not initialized.");

    public async ValueTask DisposeAsync()
    {
        DisplayFramebufferUpdated = null;
        if (IsInitialized)
        {
            if (IsRendering)
                await StopRenderLoop();
            if (_debugFlag)
                _debugProcCallbackHandle.Free();
            //dispose programs
            if (_computeProgramHandle != 0)
                GL.DeleteProgram(_computeProgramHandle);
            if (_mergeProgramHandle != 0)
                GL.DeleteProgram(_mergeProgramHandle);
            //dispose buffers
            GL.DeleteBuffer(_settingsBufferHandle);
            GL.DeleteBuffer(_histogramBufferHandle);
            GL.DeleteBuffer(_stagingHistogramBufferHandle);
            GL.DeleteBuffer(_pointsBufferHandle);
            GL.DeleteBuffer(_iteratorsBufferHandle);
            GL.DeleteBuffer(_aliasBufferHandle);
            GL.DeleteBuffer(_paletteBufferHandle);
            GL.DeleteBuffer(_realParametersBufferHandle);
            GL.DeleteBuffer(_vec3ParametersBufferHandle);
            GL.DeleteVertexArray(_vao);

            GL.DeleteQuery(_timerQueryHandle);
        }
        IsInitialized = false;
    }

}
