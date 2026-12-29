using System;
using System.Diagnostics;
using Vortice.Direct3D12;

namespace MirrorDeck.PreviewHost;

internal sealed partial class D3D12PreviewRenderer
{
    // A sparse pair spans the shared graphics queue, including native stages
    // and inter-pass dependencies. Read only after the normal present fence;
    // never wait for, or reuse, an unfinished query.
    private sealed class QueueTimer : IDisposable
    {
        private ID3D12QueryHeap? _queries;
        private ID3D12Resource? _readback;
        private ID3D12CommandAllocator? _allocator;
        private ID3D12GraphicsCommandList? _start;
        private ulong _frequency, _fence;
        private long _next;
        private bool _open;
        internal bool Failed;

        internal unsafe double Start(ID3D12Device device,ID3D12CommandQueue queue,ID3D12Fence fence)
        {
            if (Failed || _open || Stopwatch.GetTimestamp() < _next) return 0;
            _next = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 8;
            if (_queries == null)
            {
                queue.GetTimestampFrequency(out _frequency).CheckError();
                if (_frequency == 0) { Failed = true; return 0; }
                _queries = device.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp,2,0));
                _readback = device.CreateCommittedResource(HeapType.Readback,ResourceDescription.Buffer(16),ResourceStates.CopyDest);
                _allocator = device.CreateCommandAllocator(CommandListType.Direct);
                _start = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct,_allocator);
                _start.Close();
            }
            double value = 0;
            if (_fence != 0)
            {
                if (fence.CompletedValue < _fence) return 0;
                ulong* ticks = null;
                _readback!.Map(0,null,(void**)&ticks).CheckError();
                if (ticks[1] > ticks[0]) value = (ticks[1]-ticks[0])*1000d/_frequency;
                _readback.Unmap(0);
            }
            _allocator!.Reset();
            _start!.Reset(_allocator,null);
            _start.EndQuery(_queries,QueryType.Timestamp,0);
            _start.Close();
            queue.ExecuteCommandList(_start);
            _open = true;
            return value;
        }

        internal void End(ID3D12GraphicsCommandList list,ulong signal)
        {
            if (!_open) return;
            list.EndQuery(_queries!,QueryType.Timestamp,1);
            list.ResolveQueryData(_queries!,QueryType.Timestamp,0,2,_readback!,0);
            _fence = signal;
            _open = false;
        }

        public void Dispose()
        {
            _start?.Dispose();
            _allocator?.Dispose();
            _readback?.Dispose();
            _queries?.Dispose();
        }
    }

    private QueueTimer? _timer;
    internal double SampleQueue()
    {
        _timer ??= new QueueTimer();
        try { return _timer.Start(_device,_commandQueue,_fence); }
        catch (Exception ex)
        {
            _timer.Failed = true;
            _log("GPU timing unavailable. " + ex.Message);
            return 0;
        }
    }
}
