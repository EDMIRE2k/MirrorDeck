using System;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;
using ResourceFlags = Vortice.Direct3D12.ResourceFlags;
using FenceFlags = Vortice.Direct3D12.FenceFlags;

namespace MirrorDeck.PreviewHost;

// One capture device, one presentation queue. The producer writes and signals
// on D3D11; the D3D12 queue waits on the GPU, never on the capture thread.
internal sealed class GpuCaptureBridge : IDisposable
{
    internal sealed class Slot : IDisposable
    {
        public readonly GpuCaptureBridge Owner;
        public readonly ID3D12Resource Input;
        public readonly ID3D11Texture2D Copy;
        public readonly int Width, Height, Stride;
        public readonly Format Format;
        public ulong Ready, Retired;
        public volatile bool Held;

        public Slot(GpuCaptureBridge owner, Texture2DDescription desc)
        {
            Owner = owner;
            Width = checked((int)desc.Width);
            Height = checked((int)desc.Height);
            Format = desc.Format;
            Stride = checked(Width * (Format == Format.R16G16B16A16_Float ? 8 : 4));
            // D3D11 needs the render-target binding even though we only copy to this texture.
            var texture = ResourceDescription.Texture2D(Format,desc.Width,desc.Height,1,1,1,0,
                ResourceFlags.AllowSimultaneousAccess | ResourceFlags.AllowRenderTarget);
            Input = owner._device.CreateCommittedResource(new HeapProperties(HeapType.Default),HeapFlags.Shared,texture,ResourceStates.Common);
            try
            {
                using var handle = owner.Share(Input);
                Copy = owner._capture!.OpenSharedResource1<ID3D11Texture2D>(handle.DangerousGetHandle());
            }
            catch { Input.Dispose(); throw; }
        }

        public void Release() => Held = false;
        public void Dispose() { Copy.Dispose(); Input.Dispose(); }
    }

    private readonly ID3D12Device _device;
    private readonly ID3D12Fence _presented;
    private readonly Action<Slot,double> _deliver;
    private readonly Action<string> _log;
    private readonly Slot?[] _slots = new Slot[5];
    private ID3D11Device5? _capture;
    private ID3D11DeviceContext4? _writer;
    private ID3D11Fence? _signal;
    private ID3D12Fence? _ready;
    private ulong _next;
    private bool _disabled;

    public GpuCaptureBridge(ID3D12Device device,ID3D12Fence presented,Action<Slot,double> deliver,Action<string> log)
    {
        _device = device;
        _presented = presented;
        _deliver = deliver;
        _log = log;
    }

    private SafeFileHandle Share(ID3D12DeviceChild resource)
        => new(_device.CreateSharedHandle(resource,null,null),true);

    private void Initialize(ID3D11Device device,ID3D11DeviceContext context)
    {
        _capture = device.QueryInterface<ID3D11Device5>();
        _writer = context.QueryInterface<ID3D11DeviceContext4>();
        _ready = _device.CreateFence(0,FenceFlags.Shared);
        using var handle = Share(_ready);
        _signal = _capture.OpenSharedFence(handle.DangerousGetHandle());
    }

    private Slot? Rent(Texture2DDescription desc)
    {
        // A queued or frozen image is still owned by the render loop. A returned
        // image can also be in flight; wait for neither. Allocate only on demand.
        ulong completed = _presented.CompletedValue;
        for (int i=0;i<_slots.Length;i++)
        {
            var slot = _slots[i];
            if (slot != null)
            {
                if (slot.Held || slot.Retired > completed) continue;
                if (slot.Width == desc.Width && slot.Height == desc.Height && slot.Format == desc.Format)
                    return slot;
                slot.Dispose();
                _slots[i] = null;
            }
            return _slots[i] = new Slot(this,desc);
        }
        return null;
    }

    public bool TrySend(ID3D11Device device,ID3D11DeviceContext context,ID3D11Texture2D source,double timestamp)
    {
        lock (_slots)
        {
            if (_disabled) return false;
            Slot? slot;
            try
            {
                var desc = source.Description;
                if (desc.Format is not (Format.B8G8R8A8_UNorm or Format.R16G16B16A16_Float) ||
                    desc.MipLevels!=1 || desc.ArraySize!=1 || desc.SampleDescription.Count!=1) return false;
                if (_ready == null) Initialize(device,context);
                slot = Rent(desc);
                if (slot == null) return false;
                _writer!.CopyResource(slot.Copy,source);
                slot.Ready = ++_next;
                _writer.Signal(_signal!,slot.Ready);
                _writer.Flush();
            }
            catch (Exception ex)
            {
                _disabled = true;
                _log("Shared capture unavailable; keeping buffered transfer: " + ex.Message);
                return false;
            }
            if (_next == 1) _log("Direct GPU transfer active: D3D11 to D3D12, " + slot.Format);
            slot.Held = true;
            try { _deliver(slot,timestamp); }
            catch { slot.Release(); throw; }
            return true;
        }
    }

    public void Acquire(Slot slot,ID3D12CommandQueue queue)
    {
        if (slot.Owner!=this || !slot.Held) throw new InvalidOperationException("Expired capture frame.");
        if (_ready!.CompletedValue < slot.Ready) queue.Wait(_ready,slot.Ready).CheckError();
    }

    public void Dispose()
    {
        lock (_slots)
        {
            _disabled = true;
            foreach (var slot in _slots) slot?.Dispose();
            _signal?.Dispose();
            _writer?.Dispose();
            _capture?.Dispose();
            _ready?.Dispose();
        }
    }
}
