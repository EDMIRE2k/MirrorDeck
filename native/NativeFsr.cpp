#include <windows.h>
#include <d3d12.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <ffx_api_loader.h>
#include <dx12/ffx_api_dx12.h>
#include <ffx_upscale.h>
#include <algorithm>
#include <filesystem>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>
#ifdef MIRRORDECK_XESS
#include "XessRuntime.h"
#endif
using Microsoft::WRL::ComPtr;
namespace {
thread_local std::string error;
void Hr(HRESULT r) { if (FAILED(r)) throw std::runtime_error("FSR GPU resource operation failed: " + std::to_string(r)); }
void Ffx(ffxReturnCode_t r) { if (r != FFX_API_RETURN_OK) throw std::runtime_error("AMD FSR runtime error: " + std::to_string(r)); }
struct Runtime {
    HMODULE module{};
    ffxFunctions f{};
#ifdef MIRRORDECK_XESS
    std::unique_ptr<XessRuntime> intel;
#endif
    explicit Runtime(const wchar_t* path) {
#ifdef MIRRORDECK_XESS
        if (std::filesystem::path(path).filename()==L"libxess.dll") {
            intel=std::make_unique<XessRuntime>();
            return;
        }
#endif
        module=LoadLibraryExW(path,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!module) throw std::runtime_error("AMD FSR 4.1 runtime could not be loaded");
        ffxLoadFunctions(&f,module);
        if (!f.Query || !f.CreateContext || !f.DestroyContext || !f.Dispatch) {
            FreeLibrary(module); module=nullptr;
            throw std::runtime_error("Invalid AMD FSR runtime exports");
        }
    }
    ~Runtime() { if (module) FreeLibrary(module); }
    uint64_t Version(ID3D12Device* device) {
#ifdef MIRRORDECK_XESS
        if (intel) return 0;
#endif
        uint64_t count=0;
        ffxQueryDescGetVersions q{};
        q.header.type=FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
        q.createDescType=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
        q.device=device; q.outputCount=&count;
        Ffx(f.Query(nullptr,&q.header));
        if (!count || count>64) throw std::runtime_error("No compatible AMD upscaler provider");
        std::vector<uint64_t> ids(count);
        std::vector<const char*> names(count);
        q.versionIds=ids.data(); q.versionNames=names.data();
        Ffx(f.Query(nullptr,&q.header));
        for (size_t i=0;i<ids.size() && i<count;i++)
            if (names[i] && std::string(names[i]).find("4.1.2")!=std::string::npos) return ids[i];
        throw std::runtime_error("FSR 4.1.2 is not supported by this GPU/driver; older providers are not substituted");
    }
};
constexpr auto Read=D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
constexpr auto Uav=D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
void Barrier(ID3D12GraphicsCommandList* list, ID3D12Resource* r,D3D12_RESOURCE_STATES before,D3D12_RESOURCE_STATES after) {
    D3D12_RESOURCE_BARRIER b{}; b.Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition={r,D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,before,after}; list->ResourceBarrier(1,&b);
}
struct Context {
    Runtime runtime;
    ffxContext effect{};
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12Resource> previous,color,motion,depth,reactive,output;
    // One per presentation surface. The host fence releases each slot
    // before we overwrite its input SRV; offscreen stages use slots 0 and 1.
    ComPtr<ID3D12DescriptorHeap> heaps[3];
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> pipeline;
    UINT w,h,ow,oh,increment;
    bool first=true, readable=false;
    LARGE_INTEGER last{},frequency{};
    Context(ID3D12Device* d, const wchar_t* dll, const wchar_t* shader,UINT iw,UINT ih,UINT outw,UINT outh)
        : runtime(dll),device(d),w(iw),h(ih),ow(outw),oh(outh) {
#ifdef MIRRORDECK_XESS
        if (runtime.intel) runtime.intel->Open(device.Get(),dll);
#endif
        uint64_t version=runtime.Version(d);
        increment=device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        previous=Texture(w,h,DXGI_FORMAT_R16G16B16A16_FLOAT,false,Read);
        color=Texture(w,h,DXGI_FORMAT_R16G16B16A16_FLOAT,true,Uav);
        motion=Texture(w,h,DXGI_FORMAT_R16G16_FLOAT,true,Uav);
        depth=Texture(w,h,DXGI_FORMAT_R32_FLOAT,true,Uav);
        reactive=Texture(w,h,DXGI_FORMAT_R8_UNORM,true,Uav);
        output=Texture(ow,oh,DXGI_FORMAT_R16G16B16A16_FLOAT,true,Uav);
        D3D12_DESCRIPTOR_RANGE ranges[2]{};
        ranges[0]={D3D12_DESCRIPTOR_RANGE_TYPE_SRV,2,0,0,0};
        ranges[1]={D3D12_DESCRIPTOR_RANGE_TYPE_UAV,4,0,0,2};
        D3D12_ROOT_PARAMETER params[2]{};
        params[0].ParameterType=D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        params[0].DescriptorTable={2,ranges};
        params[1].ParameterType=D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        params[1].Constants={0,0,4};
        D3D12_ROOT_SIGNATURE_DESC rd{}; rd.NumParameters=2; rd.pParameters=params;
        ComPtr<ID3DBlob> bytes,errors;
        Hr(D3D12SerializeRootSignature(&rd,D3D_ROOT_SIGNATURE_VERSION_1,&bytes,&errors));
        Hr(device->CreateRootSignature(0,bytes->GetBufferPointer(),bytes->GetBufferSize(),IID_PPV_ARGS(&root)));
        const auto compiled = std::filesystem::path(shader).replace_extension(L"CSMain.cso");
        HRESULT compile=D3DReadFileToBlob(compiled.c_str(), &bytes);
        if (FAILED(compile)) compile=D3DCompileFromFile(shader,nullptr,nullptr,"CSMain","cs_5_0",D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&bytes,&errors);
        if (FAILED(compile)) throw std::runtime_error(errors ? std::string((char*)errors->GetBufferPointer(),errors->GetBufferSize()) : "Capture motion shader missing");
        D3D12_COMPUTE_PIPELINE_STATE_DESC pd{}; pd.pRootSignature=root.Get(); pd.CS={bytes->GetBufferPointer(),bytes->GetBufferSize()};
        Hr(device->CreateComputePipelineState(&pd,IID_PPV_ARGS(&pipeline)));
        for (auto& heap:heaps) {
            D3D12_DESCRIPTOR_HEAP_DESC hd{}; hd.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors=6; hd.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
            Hr(device->CreateDescriptorHeap(&hd,IID_PPV_ARGS(&heap)));
            auto handle=heap->GetCPUDescriptorHandleForHeapStart(); handle.ptr+=increment;
            Srv(previous.Get(),DXGI_FORMAT_R16G16B16A16_FLOAT,handle);
            ID3D12Resource* resources[]={color.Get(),motion.Get(),depth.Get(),reactive.Get()};
            for (auto r:resources) {
                handle.ptr+=increment;
                D3D12_UNORDERED_ACCESS_VIEW_DESC u{}; u.ViewDimension=D3D12_UAV_DIMENSION_TEXTURE2D; u.Format=r->GetDesc().Format;
                device->CreateUnorderedAccessView(r,nullptr,&u,handle);
            }
        }
        QueryPerformanceFrequency(&frequency);
#ifdef MIRRORDECK_XESS
        if (runtime.intel) {
            runtime.intel->Initialize(w,h,ow,oh);
            return;
        }
#endif
        ffxCreateBackendDX12Desc backend{}; backend.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12; backend.device=d;
        ffxOverrideVersion override{}; override.header={FFX_API_DESC_TYPE_OVERRIDE_VERSION,&backend.header}; override.versionId=version;
        ffxCreateContextDescUpscaleVersion api{}; api.header={FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION,&override.header}; api.version=FFX_UPSCALER_VERSION;
        ffxCreateContextDescUpscale create{}; create.header={FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE,&api.header};
        create.flags=FFX_UPSCALE_ENABLE_AUTO_EXPOSURE|FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE;
        create.maxRenderSize={w,h}; create.maxUpscaleSize={ow,oh};
        Ffx(runtime.f.CreateContext(&effect,&create.header,nullptr));
    }
    ~Context() {
        runtime.intel.reset();
        if (effect) runtime.f.DestroyContext(&effect,nullptr);
    }
    ComPtr<ID3D12Resource> Texture(UINT width,UINT height,DXGI_FORMAT format,bool uav,D3D12_RESOURCE_STATES state) {
        D3D12_HEAP_PROPERTIES hp{}; hp.Type=D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC desc{}; desc.Dimension=D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width=width;desc.Height=height;desc.DepthOrArraySize=1;desc.MipLevels=1;desc.Format=format;desc.SampleDesc.Count=1;
        if(uav) desc.Flags=D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        ComPtr<ID3D12Resource> r; Hr(device->CreateCommittedResource(&hp,D3D12_HEAP_FLAG_NONE,&desc,state,nullptr,IID_PPV_ARGS(&r))); return r;
    }
    void Srv(ID3D12Resource* r,DXGI_FORMAT format,D3D12_CPU_DESCRIPTOR_HANDLE handle) {
        D3D12_SHADER_RESOURCE_VIEW_DESC s{};s.Format=format;s.ViewDimension=D3D12_SRV_DIMENSION_TEXTURE2D;
        s.Shader4ComponentMapping=D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;s.Texture2D.MipLevels=1;
        device->CreateShaderResourceView(r,&s,handle);
    }
    void Dispatch(ID3D12GraphicsCommandList* list,ID3D12Resource* input,UINT slot,bool bottom,float sharpness) {
        LARGE_INTEGER now{}; QueryPerformanceCounter(&now);
        double delta=last.QuadPart ? (now.QuadPart-last.QuadPart)*1000.0/frequency.QuadPart : 16.667;
        bool reset=first || delta>250;
        if (slot >= _countof(heaps)) throw std::invalid_argument("Invalid presentation slot");
        auto heap=heaps[slot].Get();
        Srv(input,input->GetDesc().Format,heap->GetCPUDescriptorHandleForHeapStart());
        list->SetDescriptorHeaps(1,&heap);list->SetComputeRootSignature(root.Get());list->SetPipelineState(pipeline.Get());
        list->SetComputeRootDescriptorTable(0,heap->GetGPUDescriptorHandleForHeapStart());
        UINT constants[]={w,h,bottom?1u:0u,reset?1u:0u};
        list->SetComputeRoot32BitConstants(1,4,constants,0);
        list->Dispatch((w+63)/64,(h+63)/64,1);
        for(auto r:{color.Get(),motion.Get(),depth.Get(),reactive.Get()}) Barrier(list,r,Uav,Read);
        if(readable) Barrier(list,output.Get(),D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE,Uav);
#ifdef MIRRORDECK_XESS
        if (runtime.intel)
            runtime.intel->Dispatch(list,color.Get(),motion.Get(),depth.Get(),reactive.Get(),output.Get(),reset);
        else
#endif
        DispatchAmd(list,sharpness,reset,delta);
        Barrier(list,output.Get(),Uav,D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
        Barrier(list,color.Get(),Read,D3D12_RESOURCE_STATE_COPY_SOURCE);
        Barrier(list,previous.Get(),Read,D3D12_RESOURCE_STATE_COPY_DEST);
        list->CopyResource(previous.Get(),color.Get());
        Barrier(list,previous.Get(),D3D12_RESOURCE_STATE_COPY_DEST,Read);
        Barrier(list,color.Get(),D3D12_RESOURCE_STATE_COPY_SOURCE,Uav);
        for(auto r:{motion.Get(),depth.Get(),reactive.Get()}) Barrier(list,r,Read,Uav);
        first=false;readable=true;last=now;
    }
    void DispatchAmd(ID3D12GraphicsCommandList* list,float sharpness,bool reset,double delta) {
        ffxDispatchDescUpscale dispatch{}; dispatch.header.type=FFX_API_DISPATCH_DESC_TYPE_UPSCALE; dispatch.commandList=list;
        dispatch.color=ffxApiGetResourceDX12(color.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.depth=ffxApiGetResourceDX12(depth.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.motionVectors=ffxApiGetResourceDX12(motion.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.reactive=ffxApiGetResourceDX12(reactive.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.output=ffxApiGetResourceDX12(output.Get(),FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
        dispatch.renderSize={w,h};dispatch.upscaleSize={ow,oh};dispatch.motionVectorScale={1,1};
        dispatch.jitterOffset={0,0}; // Captured frames are not camera-jittered; do not invent sample positions.
        dispatch.reset=reset;dispatch.preExposure=1;dispatch.frameTimeDelta=(float)std::clamp(delta,1.0,250.0);
        dispatch.cameraNear=.1f;dispatch.cameraFar=1000;dispatch.cameraFovAngleVertical=1.0472f;dispatch.viewSpaceToMetersFactor=1;
        dispatch.flags=FFX_UPSCALE_FLAG_NON_LINEAR_COLOR_SRGB;
        dispatch.sharpness=std::clamp(sharpness,0.f,1.f);dispatch.enableSharpening=dispatch.sharpness>0;
        Ffx(runtime.f.Dispatch(&effect,&dispatch.header));
    }
};
}
extern "C" __declspec(dllexport) const char* MdFsrError() { return error.c_str(); }
extern "C" __declspec(dllexport) int MdFsrProbe(ID3D12Device* device,const wchar_t* dll) {
    try {
        Runtime runtime(dll);
#ifdef MIRRORDECK_XESS
        if (runtime.intel) runtime.intel->Open(device,dll);
#endif
        runtime.Version(device);return 1;
    }
    catch(const std::exception& e) { error=e.what();return 0; }
}
extern "C" __declspec(dllexport) void* MdFsrCreate(ID3D12Device* device,const wchar_t* dll,const wchar_t* shader,UINT w,UINT h,UINT ow,UINT oh) {
    try { return new Context(device,dll,shader,w,h,ow,oh); }
    catch(const std::exception& e) { error=e.what();return nullptr; }
}
extern "C" __declspec(dllexport) void MdFsrDestroy(void* context) { delete static_cast<Context*>(context); }
extern "C" __declspec(dllexport) void MdFsrResetHistory(void* context) {
    if (context) static_cast<Context*>(context)->first = true;
}
extern "C" __declspec(dllexport) ID3D12Resource* MdFsrDispatch(void* context,ID3D12GraphicsCommandList* list,ID3D12Resource* input,UINT slot,int bottom,float sharpness) {
    try { auto c=static_cast<Context*>(context);c->Dispatch(list,input,slot,bottom!=0,sharpness);return c->output.Get(); }
    catch(const std::exception& e) { error=e.what();return nullptr; }
}
