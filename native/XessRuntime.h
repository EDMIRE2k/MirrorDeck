#pragma once
#include <xess/xess_d3d12.h>
#include <cmath>

class XessRuntime {
    HMODULE module{};
    xess_context_handle_t handle{};
    decltype(&xessDestroyContext) destroy{};
    decltype(&xessD3D12Execute) execute{};

    template<typename T> T Fetch(const char* name) {
        auto proc = GetProcAddress(module,name);
        if (!proc) throw std::runtime_error(std::string("XeSS runtime is missing ") + name);
        return reinterpret_cast<T>(proc);
    }
    static void Check(xess_result_t status) {
        if (status<0) throw std::runtime_error("XeSS-SR error: "+std::to_string(int(status)));
    }
public:
    XessRuntime() = default;
    XessRuntime(const XessRuntime&) = delete;
    ~XessRuntime() {
        if (handle && destroy) destroy(handle);
        if (module) FreeLibrary(module);
    }
    void Open(ID3D12Device* device,const wchar_t* path) {
        module=LoadLibraryExW(path,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!module) throw std::runtime_error("XeSS-SR runtime not found");
        destroy=Fetch<decltype(destroy)>("xessDestroyContext");
        execute=Fetch<decltype(execute)>("xessD3D12Execute");
        Check(Fetch<decltype(&xessD3D12CreateContext)>("xessD3D12CreateContext")(device,&handle));
    }
    void Initialize(UINT w,UINT h,UINT ow,UINT oh) {
        auto query=Fetch<decltype(&xessGetOptimalInputResolution)>("xessGetOptimalInputResolution");
        xess_d3d12_init_params_t config{};
        config.outputResolution={ow,oh};
        config.initFlags=XESS_INIT_FLAG_LDR_INPUT_COLOR|XESS_INIT_FLAG_RESPONSIVE_PIXEL_MASK;
        double distance=1e10;
        // Pick the closest quality range that actually accepts these dimensions.
        for (int q=XESS_QUALITY_SETTING_AA;q>=XESS_QUALITY_SETTING_ULTRA_PERFORMANCE;--q) {
            auto preset=static_cast<xess_quality_settings_t>(q);
            xess_2d_t ideal{},lo{},hi{};
            if (query(handle,&config.outputResolution,preset,&ideal,&lo,&hi)<0) continue;
            if (w<lo.x || h<lo.y || w>hi.x || h>hi.y) continue;
            double delta=std::abs(double(w)-ideal.x)+std::abs(double(h)-ideal.y);
            if (delta<distance) { distance=delta; config.qualitySetting=preset; }
        }
        if (distance==1e10) throw std::runtime_error("XeSS-SR cannot represent this input/output ratio");
        Check(Fetch<decltype(&xessD3D12Init)>("xessD3D12Init")(handle,&config));
    }
    void Dispatch(ID3D12GraphicsCommandList* list, ID3D12Resource* color,ID3D12Resource* velocity,
        ID3D12Resource* depth, ID3D12Resource* responsive, ID3D12Resource* output, bool reset) {
        auto desc=color->GetDesc();
        xess_d3d12_execute_params_t pass{};
        pass.pColorTexture=color;
        pass.pVelocityTexture=velocity;
        pass.pDepthTexture=depth;
        pass.pResponsivePixelMaskTexture=responsive;
        pass.pOutputTexture=output;
        pass.exposureScale=1;
        pass.resetHistory=reset ? 1 : 0;
        pass.inputWidth=static_cast<UINT>(desc.Width); pass.inputHeight=desc.Height;
        Check(execute(handle,list,&pass));
    }
};
