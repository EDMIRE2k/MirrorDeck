#include <windows.h>
#include <d3d12.h>
#include <d3d12sdklayers.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <array>
#include <cmath>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>
using Microsoft::WRL::ComPtr;
constexpr UINT W = 32, H = 16;
struct Pixel { float r, g, b, a; };
using Image = std::array<Pixel, W * H>;
void Hr(HRESULT hr) { if (FAILED(hr)) throw std::runtime_error("DirectX failure: " + std::to_string(hr)); }
struct Fixture {
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> list;
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> pipeline;
    ComPtr<ID3D12DescriptorHeap> heap;
    ComPtr<ID3D12Fence> fence;
    std::array<ComPtr<ID3D12Resource>, 6> inputs, uploads;
    ComPtr<ID3D12Resource> output, readback;
    D3D12_PLACED_SUBRESOURCE_FOOTPRINT footprint{};
    UINT step = 0; UINT64 serial = 0; bool initialized = false;
    HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    ~Fixture() { CloseHandle(event); }
    ComPtr<ID3D12Resource> Make(bool buffer, D3D12_HEAP_TYPE heapType, UINT64 bytes = 0, bool uav = false) {
        D3D12_HEAP_PROPERTIES hp{}; hp.Type = heapType;
        D3D12_RESOURCE_DESC d{}; d.Dimension = buffer ? D3D12_RESOURCE_DIMENSION_BUFFER : D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        d.Width = buffer ? bytes : W; d.Height = buffer ? 1 : H; d.DepthOrArraySize = 1; d.MipLevels = 1; d.SampleDesc.Count = 1;
        d.Format = buffer ? DXGI_FORMAT_UNKNOWN : DXGI_FORMAT_R32G32B32A32_FLOAT;
        d.Layout = buffer ? D3D12_TEXTURE_LAYOUT_ROW_MAJOR : D3D12_TEXTURE_LAYOUT_UNKNOWN;
        d.Flags = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
        auto state = heapType == D3D12_HEAP_TYPE_UPLOAD ? D3D12_RESOURCE_STATE_GENERIC_READ :
            heapType == D3D12_HEAP_TYPE_READBACK ? D3D12_RESOURCE_STATE_COPY_DEST : D3D12_RESOURCE_STATE_COMMON;
        ComPtr<ID3D12Resource> r; Hr(device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, state, nullptr, IID_PPV_ARGS(&r))); return r;
    }
    void Barrier(ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to) {
        D3D12_RESOURCE_BARRIER b{}; b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition = {r, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, from, to}; list->ResourceBarrier(1, &b);
    }
    explicit Fixture(const wchar_t* shaderFile) {
        ComPtr<ID3D12Debug> debug; Hr(D3D12GetDebugInterface(IID_PPV_ARGS(&debug))); debug->EnableDebugLayer();
        Hr(D3D12CreateDevice(nullptr, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device)));
        D3D12_COMMAND_QUEUE_DESC q{}; Hr(device->CreateCommandQueue(&q, IID_PPV_ARGS(&queue)));
        Hr(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator)));
        Hr(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator.Get(), nullptr, IID_PPV_ARGS(&list))); Hr(list->Close());
        Hr(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)));
        D3D12_DESCRIPTOR_HEAP_DESC hd{}; hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors = 7; hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        Hr(device->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&heap))); step = device->GetDescriptorHandleIncrementSize(hd.Type);
        D3D12_DESCRIPTOR_RANGE ranges[2] = {{D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 6, 0, 0, 0}, {D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 0, 0, 0}};
        D3D12_ROOT_PARAMETER parameters[3]{};
        for (int i = 0; i < 2; i++) { parameters[i].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE; parameters[i].DescriptorTable = {1, &ranges[i]}; }
        parameters[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS; parameters[2].Constants = {0, 0, 8};
        D3D12_STATIC_SAMPLER_DESC s{}; s.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
        s.AddressU = s.AddressV = s.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP; s.MaxLOD = D3D12_FLOAT32_MAX;
        s.ComparisonFunc = D3D12_COMPARISON_FUNC_ALWAYS; s.MaxAnisotropy = 1;
        D3D12_ROOT_SIGNATURE_DESC rd{}; rd.NumParameters = 3; rd.pParameters = parameters; rd.NumStaticSamplers = 1; rd.pStaticSamplers = &s;
        ComPtr<ID3DBlob> blob, errors;
        Hr(D3D12SerializeRootSignature(&rd, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &errors));
        Hr(device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&root)));
        HRESULT compiled = D3DCompileFromFile(shaderFile, nullptr, D3D_COMPILE_STANDARD_FILE_INCLUDE, "Temporal", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &blob, &errors);
        if (FAILED(compiled) && errors) throw std::runtime_error(static_cast<char*>(errors->GetBufferPointer()));
        Hr(compiled);
        D3D12_COMPUTE_PIPELINE_STATE_DESC pd{}; pd.pRootSignature = root.Get(); pd.CS = {blob->GetBufferPointer(), blob->GetBufferSize()};
        Hr(device->CreateComputePipelineState(&pd, IID_PPV_ARGS(&pipeline)));
        output = Make(false, D3D12_HEAP_TYPE_DEFAULT, 0, true);
        auto desc = output->GetDesc(); UINT64 bytes;
        device->GetCopyableFootprints(&desc, 0, 1, 0, &footprint, nullptr, nullptr, &bytes);
        readback = Make(true, D3D12_HEAP_TYPE_READBACK, bytes);
        auto cpu = heap->GetCPUDescriptorHandleForHeapStart();
        for (int i = 0; i < 6; i++) {
            inputs[i] = Make(false, D3D12_HEAP_TYPE_DEFAULT); uploads[i] = Make(true, D3D12_HEAP_TYPE_UPLOAD, bytes);
            D3D12_SHADER_RESOURCE_VIEW_DESC sd{}; sd.Format = desc.Format; sd.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            sd.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING; sd.Texture2D.MipLevels = 1;
            device->CreateShaderResourceView(inputs[i].Get(), &sd, cpu); cpu.ptr += step;
        }
        D3D12_UNORDERED_ACCESS_VIEW_DESC ud{}; ud.Format = desc.Format; ud.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
        device->CreateUnorderedAccessView(output.Get(), nullptr, &ud, cpu);
    }
    Image Run(const std::array<Image,6>& data, bool reset = false, bool enabled = true) {
        Hr(allocator->Reset()); Hr(list->Reset(allocator.Get(), pipeline.Get()));
        for (int i = 0; i < 6; i++) {
            BYTE* mapped; D3D12_RANGE empty{}; Hr(uploads[i]->Map(0, &empty, reinterpret_cast<void**>(&mapped)));
            for (UINT y = 0; y < H; y++) memcpy(mapped + y * footprint.Footprint.RowPitch, data[i].data() + y * W, W * sizeof(Pixel));
            uploads[i]->Unmap(0, nullptr);
            Barrier(inputs[i].Get(), initialized ? D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE : D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
            D3D12_TEXTURE_COPY_LOCATION src{}; src.pResource = uploads[i].Get(); src.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; src.PlacedFootprint = footprint;
            D3D12_TEXTURE_COPY_LOCATION dst{}; dst.pResource = inputs[i].Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            list->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
            Barrier(inputs[i].Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        }
        Barrier(output.Get(), initialized ? D3D12_RESOURCE_STATE_COPY_SOURCE : D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        ID3D12DescriptorHeap* heaps[] = {heap.Get()}; list->SetDescriptorHeaps(1, heaps); list->SetComputeRootSignature(root.Get());
        auto gpu = heap->GetGPUDescriptorHandleForHeapStart(); list->SetComputeRootDescriptorTable(0, gpu); gpu.ptr += 6 * step; list->SetComputeRootDescriptorTable(1, gpu);
        float constants[] = {float(W), float(H), 0, 0, reset ? 1.f : 0.f, enabled ? 1.f : 0.f, 0, 0};
        list->SetComputeRoot32BitConstants(2, 8, constants, 0); list->Dispatch(W/8, H/8, 1);
        Barrier(output.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
        D3D12_TEXTURE_COPY_LOCATION src{}; src.pResource = output.Get(); src.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        D3D12_TEXTURE_COPY_LOCATION dst{}; dst.pResource = readback.Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; dst.PlacedFootprint = footprint;
        list->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr); Hr(list->Close());
        ID3D12CommandList* lists[] = {list.Get()}; queue->ExecuteCommandLists(1, lists);
        Hr(queue->Signal(fence.Get(), ++serial)); Hr(fence->SetEventOnCompletion(serial, event));
        if (WaitForSingleObject(event, 10000) != WAIT_OBJECT_0) throw std::runtime_error("GPU wait timed out");
        Image result; BYTE* mapped; Hr(readback->Map(0, nullptr, reinterpret_cast<void**>(&mapped)));
        for (UINT y = 0; y < H; y++) memcpy(result.data() + y * W, mapped + y * footprint.Footprint.RowPitch, W * sizeof(Pixel));
        readback->Unmap(0, nullptr); initialized = true; return result;
    }
    void Validate() {
        ComPtr<ID3D12InfoQueue> info; Hr(device.As(&info));
        for (UINT64 i = 0; i < info->GetNumStoredMessages(); i++) {
            SIZE_T size = 0; info->GetMessage(i, nullptr, &size); std::vector<BYTE> bytes(size);
            auto* message = reinterpret_cast<D3D12_MESSAGE*>(bytes.data()); Hr(info->GetMessage(i, message, &size));
            if (message->Severity <= D3D12_MESSAGE_SEVERITY_ERROR) throw std::runtime_error(message->pDescription);
        }
    }
};
std::array<Image,6> Flat() {
    std::array<Image,6> data{};
    data[0].fill({.3f,.3f,.3f,1}); data[1].fill({.4f,.4f,.4f,1});
    data[3].fill({.12f,.12f,.12f,.3f}); data[4] = data[0]; return data;
}
int wmain(int argc, wchar_t** argv) {
    try {
        if (argc < 2) throw std::runtime_error("Pass NrTemporal.hlsl path; optional --baseline reports without asserting");
        Fixture gpu(argv[1]); bool baseline = argc > 2; int count = 0;
        auto check = [&](const char* name, float actual, float expected, float tolerance) {
            std::cout << name << ": actual=" << actual << "; expected=" << expected << '\n';
            if (!baseline && std::abs(actual - expected) > tolerance) throw std::runtime_error(name); count++;
        };
        constexpr UINT center = 8 * W + 16;
        auto d = Flat(); check("Static detail retains flicker suppression", gpu.Run(d)[center].r, .115f, .0001f);
        check("Reset discards all prior edit", gpu.Run(d, true)[center].r, .1f, .0001f);
        check("Disabled emits no neural edit", gpu.Run(d, false, false)[center].r, 0, .0001f);
        d = Flat(); d[4].fill({.6f, .2107953f, .3f, 1});
        check("Same-brightness different-color surface rejects history", gpu.Run(d)[center].r, .1f, .0001f);
        d = Flat(); d[5].fill({1,1,1,1});
        check("Unreliable optical flow rejects history", gpu.Run(d)[center].r, .1f, .0001f);
        d = Flat(); d[2].fill({2,0,0,0});
        check("Tracked movement uses shorter history", gpu.Run(d)[center].r, .102f, .0001f);
        d[2][center+1] = {-2,0,0,0};
        check("Crossing motion boundary discards history", gpu.Run(d)[center].r, .1f, .0001f);
        d = Flat(); d[2].fill({100,0,0,0});
        check("Off-screen reprojection discards history", gpu.Run(d)[center].r, .1f, .0001f);
        d = Flat(); d[0].fill({.01f,.01f,.01f,1}); d[1].fill({.03f,.03f,.03f,1});
        check("Scene cut discards history", gpu.Run(d)[center].r, .02f, .0001f);
        // A high-contrast edge makes the old brightness range permissive even
        // though the center has changed. Validate the center RGB, not that range.
        d = Flat(); d[0][center+1] = {.8f,.8f,.8f,1}; d[1][center+1] = {.95f,.95f,.95f,1};
        d[3].fill({.2f,.2f,.2f,.7f}); d[4].fill({.7f,.7f,.7f,1});
        check("Disocclusion beside bright edge rejects history", gpu.Run(d)[center].r, .1f, .0001f);
        gpu.Validate(); std::cout << (baseline ? "BASELINE" : "PASS") << ": " << count << " GPU shader cases; debug layer clean\n";
        return 0;
    } catch (const std::exception& e) { std::cerr << e.what() << '\n'; return 1; }
}
