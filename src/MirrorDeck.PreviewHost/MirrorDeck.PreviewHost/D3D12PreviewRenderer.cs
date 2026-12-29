using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using MirrorDeck.Core.Models;
using MirrorDeck.Rendering.Layout;
using MirrorDeck.Rendering;
using SharpGen.Runtime;
using Vortice.DXGI;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace MirrorDeck.PreviewHost;

internal sealed partial class D3D12PreviewRenderer : IPreviewRenderer, IDisposable
{
    private NativeDlss? _dlss;
    private bool _dlssFailed, _nativeLastFrame;
    private string _dlssStatus = "";
    private readonly PreviewGpuInfo _gpu;
    private ScalingFilter _lastFilter;
    private readonly nint _referenceWindow;
    private PresentationWait? _presentationWait;
    private bool _twoPresents;
    public bool RecoveringPace { get; set; }
    public bool LoadingModel => _loader?.Loading == true;
    public bool WaitForPresentation(CancellationToken token) => _presentationWait?.Wait(token) ?? true;
    public bool TryGetDisplayStatistics(out DisplayedFrameStatistics statistics)
    {
        if (Offscreen) { statistics = default; return false; }
        bool valid = _swapChain.GetFrameStatistics(out var value).Success && value.PresentCount > 0;
        statistics = new(value.PresentCount, value.PresentRefreshCount);
        return valid;
    }
	private struct ShaderConstants
	{
		public float SourceWidth;

		public float SourceHeight;

		public float TargetWidth;

		public float TargetHeight;

		public float ViewportX;

		public float ViewportY;

		public float ViewportWidth;

		public float ViewportHeight;

		public float Brightness;

		public float Contrast;

		public float Saturation;

		public float Gamma;

		public float HueSin;

		public float HueCos;

		public float Sharpness;

		public float CleanStrength;

		public float Denoise;

		public float EdgeRestore;

		public float LimitedRange;

		public float BottomUp;

		public float Filter;

		public float Debanding;

		public float DisableProcessing;

		public float UpscaleStrength;
        public float HdrInput;
        public float HdrOutput;
        public float PaperWhite;
        public float P010Signal;
        public PictureConstants Picture;
	}

    // One surface for composition plus up to two presents. The layer
    // renderers never present, so their history remains double buffered.
    private const int FrameCount = 3;
    private uint SurfaceCount => Offscreen ? 2u : FrameCount;
    internal uint PresentedBuffer { get; private set; }
    private const int ViewsPerFrame = 3;
    private readonly PreviewLut _lut;
    private ID3D12Resource? _lutTexture, _lutUpload;

	private const int ConstantBufferSize = 256;

	private readonly Action<string> _log;

	private readonly IDXGIFactory4 _factory;

	private readonly ID3D12Device2 _device;

	private readonly ID3D12CommandQueue _commandQueue;

	private readonly ID3D12DescriptorHeap _rtvHeap;

	private readonly ID3D12DescriptorHeap _srvHeap;

	private readonly ID3D12CommandAllocator[] _commandAllocators = new ID3D12CommandAllocator[FrameCount];

	private readonly ID3D12Resource[] _renderTargets = new ID3D12Resource[FrameCount];

	private readonly ulong[] _fenceValues = new ulong[FrameCount];

	private readonly ID3D12GraphicsCommandList _commandList;

	private readonly ID3D12Fence _fence;

	private readonly AutoResetEvent _fenceEvent = new AutoResetEvent(initialState: false);

	private readonly int _rtvDescriptorSize;

	private readonly ID3D12RootSignature _rootSignature;

	private readonly ID3D12PipelineState _pipelineState;

	private readonly ID3D12Resource _constantBuffer;

	private unsafe readonly void* _constantBufferData;

	private readonly bool _tearingSupported;

	private IDXGISwapChain3 _swapChain;

	private ID3D12Resource? _sourceTexture;

	private readonly ID3D12Resource?[] _sourceUploads = new ID3D12Resource[FrameCount];

	private int _processingMaxHeight;

	private int _sourceWidth;

	private int _sourceHeight;

	private int _targetWidth;

	private int _targetHeight;

	private uint _backBufferIndex;

	private bool _disposed;

	public string BackendName => "D3D12" + _hdrStatus + (_processed?._dlssStatus ?? _dlssStatus) + _smoothingStatus +
        ((_processed ?? this)._lut.Missing ? " / LUT bypassed (missing or invalid)" : "");

	public bool IsActive => !_disposed;
    public DisplayRect Viewport { get; private set; }

	public unsafe D3D12PreviewRenderer(nint windowHandle, System.Drawing.Size initialSize, Action<string> log, D3D12PreviewRenderer? owner = null, DlssLoader? loader = null, string? adapterId = null)
	{
        var startTime = System.Diagnostics.Stopwatch.GetTimestamp();
        _shared = owner != null;
        _loader = owner?._loader ?? loader;
        _lut = new(_loader?.Redraw);
		_log = log;
        _referenceWindow = owner?._referenceWindow ?? windowHandle;
        Offscreen = windowHandle == 0;
		_targetWidth = Math.Max(1, initialSize.Width);
		_targetHeight = Math.Max(1, initialSize.Height);
        if (owner == null)
        {
    		_factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(debug: false);
    		using var factory5 = _factory.QueryInterfaceOrNull<IDXGIFactory5>();
            _tearingSupported = factory5?.PresentAllowTearing == true;
    		_device = PreviewGpu.CreateDevice(_factory, out _gpu, probeRuntimes: false, adapterId: adapterId);
            _log("Processing adapter: " + _gpu.Name + (!string.IsNullOrEmpty(adapterId) && _gpu.Id!=adapterId ? " (saved GPU unavailable; automatic selection)" : ""));
    
    		_commandQueue = _device.CreateCommandQueue(CommandListType.Direct);
        }
        else
        {
            _factory = owner._factory;
            _device = owner._device;
            _gpu = owner._gpu;
            _commandQueue = owner._commandQueue;
        }
        if (!Offscreen)
        {
    		using IDXGISwapChain1 iDXGISwapChain = _factory.CreateSwapChainForHwnd(_commandQueue, windowHandle, CreateSwapChainDescription(), new SwapChainFullscreenDescription
    		{
    			Windowed = true
    		});
    		_swapChain = iDXGISwapChain.QueryInterface<IDXGISwapChain3>();
            _presentationWait = new PresentationWait(_swapChain);
    		_factory.MakeWindowAssociation(windowHandle, WindowAssociationFlags.IgnoreAltEnter);
        }
		_rtvHeap = _device.CreateDescriptorHeap(new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, SurfaceCount + 1));
		_srvHeap = _device.CreateDescriptorHeap(new DescriptorHeapDescription(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, FrameCount * ViewsPerFrame, DescriptorHeapFlags.ShaderVisible));
		_rtvDescriptorSize = (int)_device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
		CreateRenderTargets();
		for (int i = 0; i < SurfaceCount; i++)
		{
			_commandAllocators[i] = _device.CreateCommandAllocator(CommandListType.Direct);
		}
		_commandList = _device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, _commandAllocators[0]);
		_commandList.Close();
		_fence = _device.CreateFence(0uL);
		_constantBuffer = _device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(ConstantBufferSize * (ulong)SurfaceCount, ResourceFlags.None, 0uL), ResourceStates.GenericRead);
		void* constantBufferData = default;
		_constantBuffer.Map(0u, null, &constantBufferData).CheckError();
		_constantBufferData = constantBufferData;
		_fenceValues[_backBufferIndex] = 1uL;
		_rootSignature = owner?._rootSignature ?? CreateRootSignature();
		_pipelineState = owner?._pipelineState ?? CreatePipelineState();
		_log($"D3D12 GPU preview renderer initialized. target={_targetWidth}x{_targetHeight}, tearing={_tearingSupported}, embedded shaders={PreviewShaders.Precompiled}, setup={System.Diagnostics.Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:0}ms.");
	}

	public void Resize(System.Drawing.Size size)
	{
		var (num, num2) = OutputSettings.GetProcessingSize(size.Width, size.Height, _processingMaxHeight);
		if (num != _targetWidth || num2 != _targetHeight)
		{
			WaitForGpu();
            FlushReadbacks();
            ReleaseOutputs();
			_targetWidth = num;
			_targetHeight = num2;
			for (int i = 0; i < SurfaceCount; i++)
			{
				_renderTargets[i]?.Dispose();
				_renderTargets[i] = null;
				_fenceValues[i] = _fenceValues[_backBufferIndex];
			}
			if (!Offscreen) _swapChain.ResizeBuffers(SurfaceCount, (uint)_targetWidth, (uint)_targetHeight, _surfaceFormat, (SwapChainFlags)(0x40 | (_tearingSupported ? 2048 : 0))).CheckError();
			CreateRenderTargets();
		}
	}

	public unsafe void Render(byte[] frame, int sourceWidth, int sourceHeight, int sourceStride, bool sourceBottomUp, System.Drawing.Size targetSize, PreviewRenderSettings settings)
        => RenderCore(frame, sourceWidth, sourceHeight, sourceStride, sourceBottomUp, targetSize, settings, CapturePixelFormat.Bgra8);

    private GpuCaptureBridge? _bridge;
    private ID3D12Resource? _externalInput;

    internal GpuCaptureBridge Transfer(Action<GpuCaptureBridge.Slot,double> deliver)
        => _bridge ??= new(_device,_fence,deliver,_log);

    public void RenderCaptured(CapturedFrame frame, System.Drawing.Size size, PreviewRenderSettings settings)
    {
        if (frame.Gpu is { } slot)
        {
            if (slot.Owner!=_bridge) throw new InvalidOperationException("Capture device changed.");
            _bridge.Acquire(slot,_commandQueue);
            _externalInput = slot.Input;
        }
        try
        {
            RenderCore(frame.Pixels, frame.Width, frame.Height, frame.Stride, frame.BottomUp, size, settings, frame.PixelFormat);
            // MoveToNextFrame signals before advancing the back buffer. The
            // previous value also covers every intermediate pass on this queue.
            if (frame.Gpu != null) frame.Gpu.Retired = _fenceValues[_backBufferIndex] - 1;
        }
        finally { _externalInput = null; }
    }

    private unsafe void RenderCore(byte[] frame, int sourceWidth, int sourceHeight, int sourceStride, bool sourceBottomUp, System.Drawing.Size targetSize, PreviewRenderSettings settings, CapturePixelFormat pixelFormat, ID3D12Resource? layerInput = null, bool originalBottomUp = false)
	{
		ThrowIfDisposed();
        if ((!_shared || _processFullPicture) && layerInput == null && settings != _finish)
        {
            if (settings.Chain.Enabled && !settings.DisableProcessing && pixelFormat == CapturePixelFormat.Bgra8 && settings.Chain.Layers.Count != 0)
            {
                if (RenderChain(frame,sourceWidth,sourceHeight,sourceStride,sourceBottomUp,targetSize,settings,_externalInput)) return;
            }
            else if (_layers != null) { WaitForGpu(); ReleaseLayers(); }
        }
        bool composite = layerInput != null && (!_shared || _processFullPicture);
        layerInput ??= _externalInput;
        if (_sourceTexture!=null && (_externalInput!=null || layerInput!=null && _shared && !composite))
            TrimUploads();
        int inputWidth = composite ? _inputW : sourceWidth, inputHeight = composite ? _inputH : sourceHeight;
        bool inputBottomUp = sourceBottomUp;
        bool hdr = pixelFormat != CapturePixelFormat.Bgra8;
        ConfigureHdr(hdr, settings);
        if ((_hdrGuide != null || _hdrEffectsFailed) && (!hdr || !settings.Output.HdrEffects || settings.DisableProcessing))
        {
            WaitForGpu();
            ReleaseHdrEffects();
            _hdrEffectsFailed=false;
        }
        bool nativeRequested = !hdr && !settings.DisableProcessing && PreviewGpu.IsDlss(settings.Scaling.Filter) && _gpu.SupportsDlss;
        bool neural = settings.Scaling.Filter == ScalingFilter.Dlss5;
        bool compareScale = !hdr && (settings.Bypassed & PictureStages.Scale) != 0;
        if (_lastFilter != settings.Scaling.Filter) { _dlssFailed = false; _fsrFailed = false; }
        _lastFilter = settings.Scaling.Filter;
        // Native upscaling must reach the physical presentation surface. The
        // processing cap remains available for spatial filters and ReShade.
        _processingMaxHeight = (nativeRequested && !ReShadeBootstrapper.LocalProxyLoaded && !_dlssFailed) || (!hdr && SupportsTemporal(settings.Scaling.Filter)) ||
            (compareScale && (_dlss != null || _loading != null || _fsrContext != 0))
            ? 0 : settings.Output.ProcessingMaxHeight;
		Resize(targetSize);
        var constants = CreateConstants(sourceWidth, sourceHeight, sourceBottomUp, settings);
        constants.HdrInput = (float)pixelFormat;
        constants.HdrOutput = _hdrDisplay && !settings.Output.HdrToneMapToSdr ? 1 : 0;
        constants.PaperWhite = double.IsFinite(settings.Output.HdrPaperWhiteNits) ? (float)Math.Clamp(settings.Output.HdrPaperWhiteNits, 80, 400) : 203;
        if (pixelFormat == CapturePixelFormat.P010Hdr10)
            constants.P010Signal = (settings.Output.FullRangeP010 ? 4 : 0) +
                (settings.Output.InputTransfer switch { CardTransfer.Hlg => 1, CardTransfer.Bt709 => 2, _ => 0 });
        if (hdr && !Offscreen && settings.Output.HdrEffects && !settings.DisableProcessing &&
            RenderHdrEffects(frame,sourceStride,pixelFormat,settings,constants)) return;
        if (PreviewGpu.IsDlss(settings.Scaling.Filter) && !_gpu.SupportsDlss) constants.Filter = (float)ScalingFilter.FsrEasu;
        ID3D12Resource? nativeOutput = null;
        if (nativeRequested && ReShadeBootstrapper.LocalProxyLoaded)
        {
            if (!_nativeLastFrame) _log("Native DLSS bypassed: ReShade owns NGX in this session. Uninstall ReShade to use native DLSS 4.5; add-ons and presets are retained.");
            _dlssStatus = " / ReShade active; native DLSS bypassed";
        }
        else if (nativeRequested && !_dlssFailed)
        {
            try
            {
                var monitor = settings.Scaling.DlssOutputResolution == DlssOutputResolution.CurrentMonitor
                    ? System.Windows.Forms.Screen.FromHandle(_referenceWindow).Bounds.Size : targetSize;
                var (width, height) = DlssOutputSizing.Resolve(settings.Scaling.DlssOutputResolution, sourceWidth, sourceHeight,
                    (int)Math.Round(constants.ViewportWidth), (int)Math.Round(constants.ViewportHeight), monitor.Width, monitor.Height);
                if (neural) { width = sourceWidth; height = sourceHeight; }
                if (width < sourceWidth || height < sourceHeight)
                {
                    SuspendDlss();
                    _dlssStatus = " / DLSS bypass (downscaling)";
                }
                else if (GetDlss(NativeDlss.Shape.From(sourceWidth,sourceHeight,width,height,settings.Scaling)) is { } dlss)
                {
                    nativeOutput = layerInput != null ? dlss.ProcessTexture(layerInput,width,height,settings.Scaling) : dlss.Process(frame, sourceStride, sourceBottomUp, sourceWidth, sourceHeight, width, height, settings.Scaling);
                    sourceWidth = width; sourceHeight = height; sourceBottomUp = false;
                    constants.SourceWidth = width; constants.SourceHeight = height; constants.BottomUp = 0;
                    constants.Sharpness = double.IsFinite(settings.Scaling.DlssSharpness) ? (float)Math.Clamp(settings.Scaling.DlssSharpness, 0, 1) : 0;
                    if (neural)
                    {
                        constants.Filter = (float)ScalingFilter.FsrEasu;
                        constants.UpscaleStrength = (float)Math.Clamp(settings.Scaling.UpscaleStrength, 0, 1);
                        constants.Sharpness = (float)Math.Clamp(settings.Scaling.Sharpness, 0, 1);
                    }
                    _dlssStatus = " / native " + dlss.Status + $"; surface={_targetWidth}x{_targetHeight}";
                }
                else
                {
                    constants.Filter = (float)ScalingFilter.FsrEasu;
                    _dlssStatus = neural ? " / Loading DLSS 5" : " / Loading DLSS 4.5";
                }
            }
            catch (Exception ex)
            {
                _dlssFailed = true;
                _dlssStatus = " / DLSS unavailable: bilinear fallback";
                _log("Native DLSS unavailable; continuing with bilinear. " + ex.Message);
                ReleaseDlss();
            }
        }
        else if (!nativeRequested)
        {
            if (compareScale) _dlss?.InvalidateHistory();
            else SuspendDlss();
            _dlssStatus = "";
            // An explicit off/on selection retries a failed native initialization.
            if (_nativeLastFrame) _dlssFailed = false;
        }
        _nativeLastFrame = nativeRequested;
        if (hdr && PreviewGpu.IsDlss(settings.Scaling.Filter)) _dlssStatus = " / DLSS bypassed (HDR preservation)";
        bool fsr = PrepareFsr(sourceWidth, sourceHeight, targetSize, settings, hdr, ref constants);
        using var nativeFrame = nativeOutput;
        Format inputFormat = pixelFormat == CapturePixelFormat.P010Hdr10 ? Format.R16_UNorm
            : pixelFormat == CapturePixelFormat.ScRgbFloat16 ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;
        int uploadHeight = pixelFormat == CapturePixelFormat.P010Hdr10 ? inputHeight * 3 / 2 : inputHeight;
        // A mask on an intermediate layer restores the input to that layer,
        // not the original capture (which can have a different row pitch).
        bool usePrior = settings.Picture.NeedsOriginal && layerInput != null && !composite;
        bool upload = (layerInput == null && nativeOutput == null) || settings.Picture.NeedsOriginal && !usePrior && _externalInput==null;
        var boundLayer = nativeOutput == null || usePrior ? layerInput : null;
        var compareInput = composite && settings.Picture.NeedsOriginal && _externalInput != boundLayer ? _externalInput : null;
        if (upload) EnsureSourceTexture(inputWidth, uploadHeight, inputFormat);
        var lut = hdr ? null : _lut.LoadIfChanged(settings, _log);
        if (lut != null) AllocateLut(lut);
        constants.Picture = PictureConstants.Create(settings, layerInput == null ? inputBottomUp : originalBottomUp, _lut.Size);
		ID3D12CommandAllocator iD3D12CommandAllocator = _commandAllocators[_backBufferIndex];
		iD3D12CommandAllocator.Reset();
		_commandList.Reset(iD3D12CommandAllocator, hdr ? _hdrPipeline : _pipelineState);
        if (upload) UploadInput(frame,sourceStride,uploadHeight);
        if (boundLayer != null) _commandList.ResourceBarrierTransition(boundLayer, ResourceStates.Common, ResourceStates.PixelShaderResource);
        if (compareInput != null) _commandList.ResourceBarrierTransition(compareInput, ResourceStates.Common, ResourceStates.PixelShaderResource);
        if (fsr)
        {
            var fsrInput = boundLayer ?? _sourceTexture!;
            _commandList.ResourceBarrierTransition(fsrInput, ResourceStates.PixelShaderResource, ResourceStates.NonPixelShaderResource);
            nint result;
            try
            {
                result = Fsr41Api.Dispatch(_fsrContext, _commandList.NativePointer, fsrInput.NativePointer, _backBufferIndex, sourceBottomUp,
                    double.IsFinite(settings.Scaling.FsrSharpness) ? (float)Math.Clamp(settings.Scaling.FsrSharpness, 0, 1) : 0);
            }
            catch (Exception ex)
            {
                // The command list has not been submitted: discard its partial
                // transitions, drain prior frames, then redraw using the GPU
                // spatial path instead of demoting the whole preview to CPU.
                _commandList.Close();
                WaitForGpu();
                _failedSize = _fsrSize;
                ReleaseFsr();
                _fsrFailed = true;
                _log(settings.Scaling.Filter + " dispatch failed; GPU spatial rendering retained: " + ex.Message);
                RenderCore(frame, sourceWidth, sourceHeight, sourceStride, sourceBottomUp, targetSize, settings, pixelFormat,
                    !composite && layerInput==_externalInput ? null : layerInput, originalBottomUp);
                return;
            }
            if (_fsrOutput == null) { Marshal.AddRef(result); _fsrOutput = new ID3D12Resource(result); }
            _commandList.ResourceBarrierTransition(fsrInput, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
            _commandList.SetPipelineState(_pipelineState);
        }
        if (lut != null) UploadLut(lut);
        var enhanced = fsr ? _fsrOutput! : nativeOutput ?? boundLayer ?? _sourceTexture!;
        var enhancedFormat = fsr || nativeOutput != null ? Format.R16G16B16A16_Float : inputFormat;
        BindSource(enhanced, enhancedFormat, 0);
        var reference = upload ? _sourceTexture! : usePrior ? layerInput! : compareInput ?? enhanced;
        BindSource(reference, upload || usePrior || compareInput!=null ? inputFormat : enhancedFormat, 1);
        BindSource(_lutTexture ?? enhanced, _lutTexture != null ? Format.R16G16B16A16_Float : enhancedFormat, 2);
        DrawToTarget(constants);
        if (boundLayer != null) _commandList.ResourceBarrierTransition(boundLayer, ResourceStates.PixelShaderResource, ResourceStates.Common);
        if (compareInput != null) _commandList.ResourceBarrierTransition(compareInput, ResourceStates.PixelShaderResource, ResourceStates.Common);
        if (upload) _commandList.ResourceBarrierTransition(_sourceTexture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        SubmitTarget(settings.VSyncEnabled);
    }

    private unsafe void UploadInput(byte[] frame,int sourceStride,int uploadHeight)
    {
        if (sourceStride<=0 || uploadHeight<=0 || (long)sourceStride*uploadHeight > frame.Length)
            throw new ArgumentException("Incomplete capture frame.");
        fixed (byte* pData = frame)
        {
            SubresourceData data = new() { pData=pData, RowPitch=sourceStride, SlicePitch=sourceStride*uploadHeight };
            _commandList.UpdateSubresources(_sourceTexture, _sourceUploads[_backBufferIndex], 0uL, 0u, 1u, &data);
        }
        _commandList.ResourceBarrierTransition(_sourceTexture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
    }

    private unsafe void DrawToTarget<T>(T constants, bool reconstruct = false) where T : unmanaged
    {
        if (sizeof(T) > ConstantBufferSize) throw new InvalidOperationException("Shader data exceeds the constant buffer slot.");
		_commandList.ResourceBarrierTransition(_renderTargets[_backBufferIndex], ResourceStates.Common, ResourceStates.RenderTarget);
		*(T*)((byte*)_constantBufferData + _backBufferIndex * ConstantBufferSize) = constants;
		CpuDescriptorHandle rtvHandle = GetRtvHandle(_backBufferIndex);
		_commandList.ClearRenderTargetView(rtvHandle, new Color4(0f, 0f, 0f));
        var slot = Output != null || Snapshot != null ? PrepareReadback(reconstruct) : null;
        bool dualTarget = slot != null && !Sdr;
        if (dualTarget)
        {
            _commandList.ResourceBarrierTransition(_hdrSdrCopy!, ResourceStates.Common, ResourceStates.RenderTarget);
            ReadOnlySpan<CpuDescriptorHandle> targets = [rtvHandle, GetRtvHandle(SurfaceCount)];
            _commandList.OMSetRenderTargets(targets);
        }
        else _commandList.OMSetRenderTargets(rtvHandle);
		_commandList.RSSetViewport(new Viewport(0f, 0f, _targetWidth, _targetHeight));
		_commandList.RSSetScissorRect(_targetWidth, _targetHeight);
		ReadOnlySpan<ID3D12DescriptorHeap> descriptorHeaps = new ReadOnlySpan<ID3D12DescriptorHeap>(_srvHeap);
		_commandList.SetDescriptorHeaps(1, descriptorHeaps);
		_commandList.SetGraphicsRootSignature(_rootSignature);
		_commandList.SetGraphicsRootConstantBufferView(0u, _constantBuffer.GPUVirtualAddress + _backBufferIndex * 256);
		_commandList.SetGraphicsRootDescriptorTable(1u, _srvHeap.GetGPUDescriptorHandleForHeapStart() + (int)_backBufferIndex * ViewsPerFrame * (int)_device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView));
		_commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
		_commandList.DrawInstanced(3u, 1u, 0u, 0u);
        if (slot != null) CopyOutput(slot, dualTarget ? _hdrSdrCopy! : _renderTargets[_backBufferIndex]);
        if (slot == null || dualTarget)
            _commandList.ResourceBarrierTransition(_renderTargets[_backBufferIndex], ResourceStates.RenderTarget, ResourceStates.Common);
    }

    private void SubmitTarget(bool vsync)
    {
        _timer?.End(_commandList,_fenceValues[_backBufferIndex]);
		_commandList.Close();
		_commandQueue.ExecuteCommandList(_commandList);
		PresentFlags flags = ((!vsync && _tearingSupported) ? PresentFlags.AllowTearing : PresentFlags.None);
        if (!Offscreen)
        {
            bool two = vsync && (LoadingModel || RecoveringPace);
            if (_twoPresents != two)
            {
                _swapChain.MaximumFrameLatency = two ? 2u : 1u;
                _twoPresents = two;
            }
            _swapChain.Present(vsync ? 1u : 0u, flags).CheckError();
        }
		MoveToNextFrame();
        if (_reads[_backBufferIndex].Sink != null) DeliverReadback(_backBufferIndex);
        // A third display surface can leave a completed readback between the
        // one just presented and the slot returned by DXGI.
        if (!Offscreen)
        {
            uint previous = (PresentedBuffer + FrameCount - 1) % FrameCount;
            if (_reads[previous].Sink != null && _fence.CompletedValue >= _fenceValues[previous])
                DeliverReadback(previous);
        }
        if (Output == null) _reads[_backBufferIndex].Dispose();
	}

	public void Dispose()
	{
        _presentationWait?.Dispose();
        _presentationWait = null;
		if (!_disposed)
		{
			_disposed = true;
			try
			{
				WaitForGpu();
                FlushReadbacks();
			}
			catch (Exception ex)
			{
				_log("GPU shutdown wait failed: " + ex.Message);
			}
            _bridge?.Dispose();
            _timer?.Dispose();
            ReleaseHdrEffects();
            ReleaseMotion();
            ReleaseLayers();
            ReleaseOutputs();
            _lut.Dispose();
            _lutTexture?.Dispose();
            _lutUpload?.Dispose();
            ReleaseDlss();
            ReleaseFsr();
			_constantBuffer.Unmap(0u);
            ReleaseUploads();
			_constantBuffer.Dispose();
			if (!_shared) _pipelineState.Dispose();
            _hdrPipeline?.Dispose();
            _copyRaw?.Dispose();
            _copyEffects?.Dispose();
			if (!_shared) _rootSignature.Dispose();
			_fence.Dispose();
			_commandList.Dispose();
			ID3D12CommandAllocator[] commandAllocators = _commandAllocators;
			for (int i = 0; i < commandAllocators.Length; i++)
			{
				commandAllocators[i]?.Dispose();
			}
            foreach (var target in _renderTargets) target?.Dispose();
			_srvHeap.Dispose();
			_rtvHeap.Dispose();
			_swapChain?.Dispose();
            if (!_shared)
            {
                _commandQueue.Dispose();
                _device.Dispose();
                _factory.Dispose();
            }
			_fenceEvent.Dispose();
		}
	}

	private SwapChainDescription1 CreateSwapChainDescription()
	{
		return new SwapChainDescription1
		{
			Width = (uint)_targetWidth,
			Height = (uint)_targetHeight,
			Format = Format.B8G8R8A8_UNorm,
			BufferCount = SurfaceCount,
			BufferUsage = Usage.RenderTargetOutput,
			SampleDescription = SampleDescription.Default,
			Scaling = Scaling.Stretch,
			SwapEffect = SwapEffect.FlipDiscard,
			AlphaMode = AlphaMode.Ignore,
			Flags = (SwapChainFlags)(0x40 | (_tearingSupported ? 2048 : 0))
		};
	}

	private ID3D12Device2 CreateHardwareDevice()
	{
		using IDXGIFactory6 iDXGIFactory = _factory.QueryInterfaceOrNull<IDXGIFactory6>();
		if ((object)iDXGIFactory != null)
		{
			IDXGIAdapter1 adapter;
			for (uint num = 0u; iDXGIFactory.EnumAdapterByGpuPreference<IDXGIAdapter1>(num, GpuPreference.HighPerformance, out adapter).Success; num++)
			{
				using (adapter)
				{
					if ((object)adapter == null || (adapter.Description1.Flags & AdapterFlags.Software) != 0 || !D3D12.D3D12CreateDevice<ID3D12Device2>(adapter, FeatureLevel.Level_11_0, out ID3D12Device2 device).Success || (object)device == null)
					{
						continue;
					}
					return device;
				}
			}
		}
		IDXGIAdapter1 adapterOut;
		for (uint num2 = 0u; _factory.EnumAdapters1(num2, out adapterOut).Success; num2++)
		{
			using (adapterOut)
			{
				if ((object)adapterOut == null || (adapterOut.Description1.Flags & AdapterFlags.Software) != 0 || !D3D12.D3D12CreateDevice<ID3D12Device2>(adapterOut, FeatureLevel.Level_11_0, out ID3D12Device2 device2).Success || (object)device2 == null)
				{
					continue;
				}
				return device2;
			}
		}
		throw new InvalidOperationException("No hardware Direct3D 12 device is available.");
	}

	private ID3D12RootSignature CreateRootSignature()
	{
		RootSignatureFlags flags = RootSignatureFlags.AllowInputAssemblerInputLayout | RootSignatureFlags.DenyHullShaderRootAccess | RootSignatureFlags.DenyDomainShaderRootAccess | RootSignatureFlags.DenyGeometryShaderRootAccess;
		RootDescriptor1 rootDescriptor = new RootDescriptor1(0u, 0u, RootDescriptorFlags.DataStaticWhileSetAtExecute);
		DescriptorRange1 descriptorRange = new DescriptorRange1(DescriptorRangeType.ShaderResourceView, ViewsPerFrame, 0u, 0u, uint.MaxValue, DescriptorRangeFlags.DataStaticWhileSetAtExecute);
		return _device.CreateRootSignature(new RootSignatureDescription1(flags, new RootParameter1[2]
		{
			new RootParameter1(RootParameterType.ConstantBufferView, rootDescriptor, ShaderVisibility.Pixel),
			new RootParameter1(new RootDescriptorTable1(descriptorRange), ShaderVisibility.Pixel)
		}, new StaticSamplerDescription[2]
		{
			new StaticSamplerDescription(SamplerDescription.PointClamp, ShaderVisibility.Pixel, 0u, 0u),
			new StaticSamplerDescription(SamplerDescription.LinearClamp, ShaderVisibility.Pixel, 1u, 0u)
		}));
	}

	private ID3D12PipelineState CreatePipelineState(string source = "Preview", string pixelEntry = "PSMain", Format targetFormat = Format.B8G8R8A8_UNorm, bool dualTarget = false)
	{
        byte[] array = PreviewShaders.Load(source,"VSMain");
        byte[] array2 = PreviewShaders.Load(source,pixelEntry);
		return _device.CreateGraphicsPipelineState<ID3D12PipelineState>(new GraphicsPipelineStateDescription
		{
			RootSignature = _rootSignature,
			VertexShader = array,
			PixelShader = array2,
			PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
			RasterizerState = RasterizerDescription.CullNone,
			BlendState = BlendDescription.Opaque,
			DepthStencilState = DepthStencilDescription.None,
			RenderTargetFormats = dualTarget ? [targetFormat, Format.B8G8R8A8_UNorm] : [targetFormat],
			SampleDescription = SampleDescription.Default
		});
	}

	private void CreateRenderTargets()
	{
		_backBufferIndex = Offscreen ? 0u : _swapChain.CurrentBackBufferIndex;
		for (uint num = 0u; num < SurfaceCount; num++)
		{
			_renderTargets[num] = Offscreen
                ? _device.CreateCommittedResource(HeapType.Default, ResourceDescription.Texture2D(_surfaceFormat,
                    (uint)_targetWidth, (uint)_targetHeight, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget), ResourceStates.Common)
                : _swapChain.GetBuffer<ID3D12Resource>(num);
			_device.CreateRenderTargetView(_renderTargets[num], null, GetRtvHandle(num));
		}
	}

	private CpuDescriptorHandle GetRtvHandle(uint index)
	{
		return _rtvHeap.GetCPUDescriptorHandleForHeapStart() + (int)index * _rtvDescriptorSize;
	}

    private int _unusedUploads;
    private ulong _retireUploads;

    private void TrimUploads()
    {
        // Allow short-lived source changes to settle before trimming staging
        // resources. The last submitted fence covers all previous uploads.
        if (_unusedUploads++==0) _retireUploads = _fenceValues[_backBufferIndex] - 1;
        if (_unusedUploads>=30 && _fence.CompletedValue>=_retireUploads) ReleaseUploads();
    }

    private void ReleaseUploads()
    {
        foreach (var staging in _sourceUploads) staging?.Dispose();
        Array.Clear(_sourceUploads);
        _sourceTexture?.Dispose();
        _sourceTexture = null;
        _unusedUploads = 0;
    }

	private void EnsureSourceTexture(int width, int height, Format format = Format.B8G8R8A8_UNorm)
	{
        _unusedUploads = 0;
		if ((object)_sourceTexture == null || width != _sourceWidth || height != _sourceHeight || _sourceFormat != format)
		{
			WaitForGpu();
            ReleaseUploads();
			_sourceWidth = width;
			_sourceHeight = height;
            _sourceFormat = format;
			_sourceTexture = _device.CreateCommittedResource(HeapType.Default, ResourceDescription.Texture2D(format, (uint)Math.Max(1, width), (uint)Math.Max(1, height), 1, 1, 1u, 0u, ResourceFlags.None, TextureLayout.Unknown, 0uL), ResourceStates.CopyDest);
			ulong requiredIntermediateSize = _device.GetRequiredIntermediateSize(_sourceTexture, 0u, 1u);
			for (int j = 0; j < SurfaceCount; j++)
			{
				_sourceUploads[j] = _device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(requiredIntermediateSize, ResourceFlags.None, 0uL), ResourceStates.GenericRead);
			}
			_device.CreateShaderResourceView(_sourceTexture, new ShaderResourceViewDescription
			{
				Shader4ComponentMapping = ShaderComponentMapping.Default,
				Format = format,
				ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
				Texture2D = new Texture2DShaderResourceView
				{
					MipLevels = 1u
				}
			}, _srvHeap.GetCPUDescriptorHandleForHeapStart());
			_log($"D3D12 source texture ready: {width}x{height}, uploadBytes={requiredIntermediateSize}.");
		}
	}

    private void AllocateLut(CubeLut table)
    {
        WaitForGpu();
        _lutTexture?.Dispose();
        _lutUpload?.Dispose();
        _lutTexture = _device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)(table.Size * table.Size), (uint)table.Size, 1, 1),
            ResourceStates.CopyDest);
        _lutUpload = _device.CreateCommittedResource(HeapType.Upload,
            ResourceDescription.Buffer(_device.GetRequiredIntermediateSize(_lutTexture, 0, 1)), ResourceStates.GenericRead);
    }

    private unsafe void UploadLut(CubeLut table)
    {
        fixed (Half* rgba = table.Rgba)
        {
            var data = new SubresourceData { pData = rgba, RowPitch = table.Size * table.Size * 8, SlicePitch = table.Rgba.Length * 2 };
            _commandList.UpdateSubresources(_lutTexture!, _lutUpload!, 0, 0, 1, &data);
        }
        _commandList.ResourceBarrierTransition(_lutTexture!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
    }

    private void BindSource(ID3D12Resource texture, Format format, int slot)
    {
        _device.CreateShaderResourceView(texture, new ShaderResourceViewDescription
        {
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        }, _srvHeap.GetCPUDescriptorHandleForHeapStart() + ((int)_backBufferIndex * ViewsPerFrame + slot) * (int)_device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView));
    }

	private ShaderConstants CreateConstants(int sourceWidth, int sourceHeight, bool sourceBottomUp, PreviewRenderSettings settings)
	{
		OutputSettings outputSettings = settings.Output;
		ScalingSettings scalingSettings = settings.Scaling;
		DisplayRect displayRect = ViewportCalculator.CalculateViewport(new DisplaySize(_targetWidth, _targetHeight), new DisplaySize(sourceWidth, sourceHeight), outputSettings, scalingSettings);
        Viewport = new(displayRect.X/_targetWidth,displayRect.Y/_targetHeight,displayRect.Width/_targetWidth,displayRect.Height/_targetHeight);
		ColorSettings color = settings.Color;
		double num = color.Hue * Math.PI / 180.0;
		return new ShaderConstants
		{
			SourceWidth = Math.Max(1, sourceWidth),
			SourceHeight = Math.Max(1, sourceHeight),
			TargetWidth = Math.Max(1, _targetWidth),
			TargetHeight = Math.Max(1, _targetHeight),
			ViewportX = (float)displayRect.X,
			ViewportY = (float)displayRect.Y,
			ViewportWidth = (float)Math.Max(1.0, displayRect.Width),
			ViewportHeight = (float)Math.Max(1.0, displayRect.Height),
			Brightness = (float)color.Brightness,
			Contrast = (float)Math.Clamp(color.Contrast, 0.0, 3.0),
			Saturation = (float)Math.Clamp(color.Saturation, 0.0, 3.0),
			Gamma = (float)Math.Clamp(color.Gamma, 0.05, 6.0),
			HueSin = (float)Math.Sin(num),
			HueCos = (float)Math.Cos(num),
			Sharpness = (float)Math.Clamp(scalingSettings.Sharpness, 0.0, 1.0),
			CleanStrength = (settings.Enhancement.CleanUpscalingEnabled ? ((float)Math.Clamp(settings.Enhancement.CleanUpscalingStrength, 0.0, 1.0)) : 0f),
			Denoise = (float)Math.Clamp(settings.Enhancement.Denoise, 0.0, 1.0),
			EdgeRestore = (float)Math.Clamp(settings.Enhancement.EdgeRestore, 0.0, 1.0),
			LimitedRange = ((color.RgbRange == RgbRangeMode.Limited) ? 1f : 0f),
			BottomUp = (sourceBottomUp ? 1f : 0f),
			Filter = (settings.DisableProcessing ? 1f : ((float)scalingSettings.Filter)),
			Debanding = ((!settings.DisableProcessing && scalingSettings.Debanding) ? 1f : 0f),
			DisableProcessing = (settings.DisableProcessing ? 1f : 0f),
			UpscaleStrength = double.IsFinite(scalingSettings.UpscaleStrength) ? (float)Math.Clamp(scalingSettings.UpscaleStrength, 0, 1) : 1f
		};
	}

	private void WaitForGpu()
	{
		ulong value = _fenceValues[_backBufferIndex];
		_commandQueue.Signal(_fence, value).CheckError();
		_fence.SetEventOnCompletion(value, _fenceEvent).CheckError();
		if (!_fenceEvent.WaitOne(TimeSpan.FromSeconds(5.0)))
		{
			throw new TimeoutException("The preview GPU did not finish within five seconds.");
		}
		_fenceValues[_backBufferIndex]++;
	}

	private void MoveToNextFrame()
	{
		ulong num = _fenceValues[_backBufferIndex];
		_commandQueue.Signal(_fence, num).CheckError();
        PresentedBuffer = _backBufferIndex;
        _backBufferIndex = Offscreen ? 1u - _backBufferIndex : _swapChain.CurrentBackBufferIndex;
		if (_fence.CompletedValue < _fenceValues[_backBufferIndex])
		{
			_fence.SetEventOnCompletion(_fenceValues[_backBufferIndex], _fenceEvent).CheckError();
			if (!_fenceEvent.WaitOne(TimeSpan.FromSeconds(5.0)))
			{
				throw new TimeoutException("The preview GPU did not finish within five seconds.");
			}
		}
		_fenceValues[_backBufferIndex] = num + 1;
	}

	private void ThrowIfDisposed()
	{
		if (_disposed)
		{
			throw new ObjectDisposedException("D3D12PreviewRenderer");
		}
	}
}
