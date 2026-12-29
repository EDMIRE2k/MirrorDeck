using System;
using System.Buffers;
using System.Diagnostics;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace MirrorDeck.PreviewHost;

internal sealed class OutputFrame(int width, int height, long timestamp) : IDisposable
{
    public readonly int Width = width, Height = height;
    public readonly long Timestamp = timestamp;
    public readonly byte[] Data = ArrayPool<byte>.Shared.Rent(checked(width * height * 4));
    public int Length => Width * Height * 4;
    public void Dispose() => ArrayPool<byte>.Shared.Return(Data);

    public static unsafe void SubmitBgra(IOutputSink sink, nint pointer, int stride, int w, int h)
    {
        int bytes = checked(w*4);
        if (pointer == 0 || Math.Abs(stride) < bytes || w <= 0 || h <= 0) throw new ArgumentException("Invalid screenshot surface.");
        var frame = new OutputFrame(w, h, Stopwatch.GetTimestamp());
        try
        {
            fixed (byte* dst = frame.Data)
                for (int y = 0; y < h; ++y)
                    Buffer.MemoryCopy((byte*)pointer + y*stride, dst + y*bytes, bytes, bytes);
            sink.Submit(frame);
        }
        catch { frame.Dispose(); throw; }
    }
}

internal interface IOutputSink
{
    bool WantsFrame(long ticks);
    void Submit(OutputFrame frame);
    void Fail(string message);
}

internal sealed partial class D3D12PreviewRenderer
{
    private sealed class ReadSlot : IDisposable
    {
        public int Width, Height, Pitch;
        public long Timestamp;
        public ID3D12Resource? Buffer;
        public IOutputSink? Sink;
        public void Dispose() { Buffer?.Dispose(); Buffer = null; Sink = null; }
    }

    private readonly ReadSlot[] _reads = [new(), new(), new()];
    public IOutputSink? Output { get; set; }
    public IOutputSink? Snapshot { get; set; }

    private sealed class SharedFrame(IOutputSink output, IOutputSink snapshot) : IOutputSink
    {
        public bool WantsFrame(long ticks) => true;
        public void Fail(string message) { snapshot.Fail(message); output.Fail(message); }
        public void Submit(OutputFrame frame)
        {
            var copy = new OutputFrame(frame.Width,frame.Height,frame.Timestamp);
            frame.Data.AsSpan(0,frame.Length).CopyTo(copy.Data);
            try { snapshot.Submit(copy); }
            catch (Exception ex) { copy.Dispose(); snapshot.Fail(ex.Message); }
            output.Submit(frame);
        }
    }
    public bool Offscreen { get; }
    public int Width => _targetWidth;
    public int Height => _targetHeight;
    public string AdapterName => _gpu.Name;
    public bool Sdr => _surfaceFormat == Format.B8G8R8A8_UNorm;

    // The swap chain's existing fence guarantees this slot is ready for reuse.
    // The live render thread never waits for an encoder or its GPU copy.
    private unsafe void DeliverReadback(uint index)
    {
        var slot = _reads[index];
        var sink = slot.Sink;
        if (sink == null || slot.Buffer == null) return;
        slot.Sink = null;
        OutputFrame? frame = null;
        try
        {
            frame = new OutputFrame(slot.Width, slot.Height, slot.Timestamp);
            void* pointer = null;
            slot.Buffer.Map(0, null, &pointer).CheckError();
            try
            {
                fixed (byte* target = frame.Data)
                {
                    int bytes = slot.Width * 4;
                    if (slot.Pitch == bytes) Buffer.MemoryCopy(pointer, target, frame.Length, frame.Length);
                    else for (int y = 0; y < slot.Height; y++)
                        Buffer.MemoryCopy((byte*)pointer + slot.Pitch * y, target + bytes * y, bytes, bytes);
                }
            }
            finally { slot.Buffer.Unmap(0); }
            sink.Submit(frame);
            frame = null;
        }
        catch (Exception ex) { frame?.Dispose(); sink.Fail(ex.Message); }
    }

    private ID3D12Resource? _hdrSdrCopy;
    private ID3D12PipelineState? _copyRaw, _copyEffects;

    private ReadSlot? PrepareReadback(bool reconstruct)
    {
        long now = Stopwatch.GetTimestamp();
        var sink = Output?.WantsFrame(now) == true ? Output : null;
        // A single source frame can present several interpolated outputs.
        // Consume the request once when scheduling the copy, not at readback.
        if (Snapshot is { } snapshot)
        {
            Snapshot = null;
            sink = sink == null ? snapshot : new SharedFrame(sink,snapshot);
        }
        if (sink == null) return null;
        var slot = _reads[_backBufferIndex];
        if (slot.Buffer == null || slot.Width != _targetWidth || slot.Height != _targetHeight)
        {
            slot.Dispose();
            slot.Width = _targetWidth;
            slot.Height = _targetHeight;
            slot.Pitch = (slot.Width * 4 + 255) & ~255;
            try
            {
                slot.Buffer = _device.CreateCommittedResource(HeapType.Readback,
                    ResourceDescription.Buffer((ulong)slot.Pitch * (uint)slot.Height), ResourceStates.CopyDest);
            }
            catch (Exception ex) { sink.Fail(ex.Message); return null; }
        }
        if (!Sdr)
        {
            try
            {
                if (_hdrSdrCopy == null)
                {
                    _hdrSdrCopy = _device.CreateCommittedResource(HeapType.Default,
                        ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, (uint)slot.Width, (uint)slot.Height,
                            1, 1, 1, 0, ResourceFlags.AllowRenderTarget), ResourceStates.Common);
                    _device.CreateRenderTargetView(_hdrSdrCopy, null, GetRtvHandle(SurfaceCount));
                }
                var pipeline = reconstruct
                    ? _copyEffects ??= CreatePipelineState("HdrPreview","CaptureEffects",Format.R16G16B16A16_Float,true)
                    : _copyRaw ??= CreatePipelineState("HdrPreview","CaptureRaw",Format.R16G16B16A16_Float,true);
                _commandList.SetPipelineState(pipeline);
            }
            catch (Exception ex) { sink.Fail(ex.Message); return null; }
        }
        slot.Timestamp = now;
        slot.Sink = sink;
        return slot;
    }

    private void CopyOutput(ReadSlot slot, ID3D12Resource target)
    {
        var region = new PlacedSubresourceFootPrint
        {
            Footprint = new SubresourceFootPrint
            {
                Format = Format.B8G8R8A8_UNorm, Width = (uint)slot.Width, Height = (uint)slot.Height,
                Depth = 1, RowPitch = (uint)slot.Pitch
            }
        };
        _commandList.ResourceBarrierTransition(target, ResourceStates.RenderTarget, ResourceStates.CopySource);
        _commandList.CopyTextureRegion(new TextureCopyLocation(slot.Buffer!, region), 0, 0, 0, new TextureCopyLocation(target, 0));
        _commandList.ResourceBarrierTransition(target, ResourceStates.CopySource, ResourceStates.Common);
    }

    public void PollOutput()
    {
        for (uint i = 1; i < SurfaceCount; i++)
        {
            uint slot = (_backBufferIndex + i) % SurfaceCount;
            if (_reads[slot].Sink != null && _fence.CompletedValue >= _fenceValues[slot]) DeliverReadback(slot);
        }
    }

    public void DrainOutput()
    {
        if (_reads[0].Sink == null && _reads[1].Sink == null && _reads[2].Sink == null) return;
        WaitForGpu();
        FlushReadbacks();
    }

    private void FlushReadbacks()
    {
        for (uint i = 0; i < SurfaceCount; i++)
            DeliverReadback((_backBufferIndex+i)%SurfaceCount);
    }

    private void ReleaseOutputs()
    {
        foreach (var slot in _reads) slot.Dispose();
        _hdrSdrCopy?.Dispose();
        _hdrSdrCopy = null;
    }
}
