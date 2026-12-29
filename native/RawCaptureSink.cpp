#include <streams.h>
#include <dvdmedia.h>
#include <new>
HINSTANCE g_hInst = nullptr;
using FrameCallback = void (__stdcall*)(BYTE*, int, double);
namespace {
const GUID P010 = {0x30313050,0,0x0010,{0x80,0,0,0xaa,0,0x38,0x9b,0x71}};
const GUID SinkId = {0x62b5ad04,0xf9e1,0x49cb,{0x9b,0x55,0x81,0x5c,0xd5,0xfa,0x11,0x35}};
class HdrSink final : public CBaseRenderer {
    FrameCallback callback;
public:
    HdrSink(FrameCallback cb,HRESULT* hr) : CBaseRenderer(SinkId,NAME("MirrorDeck HDR Capture Sink"),nullptr,hr),callback(cb) {}
    HRESULT CheckMediaType(const CMediaType* type) override {
        if (type->majortype!=MEDIATYPE_Video || type->subtype!=P010) return VFW_E_TYPE_NOT_ACCEPTED;
        if (type->formattype==FORMAT_VideoInfo && type->cbFormat>=sizeof(VIDEOINFOHEADER)) return S_OK;
        if (type->formattype==FORMAT_VideoInfo2 && type->cbFormat>=sizeof(VIDEOINFOHEADER2)) return S_OK;
        return VFW_E_TYPE_NOT_ACCEPTED;
    }
    HRESULT ShouldDrawSampleNow(IMediaSample*,REFERENCE_TIME*,REFERENCE_TIME*) override { return S_OK; }
    HRESULT DoRenderSample(IMediaSample* sample) override {
        // MirrorDeck's presentation worker owns pacing. Never clock-wait in
        // this sink or introduce a second capture-side frame queue.
        BYTE* bytes=nullptr;
        HRESULT hr=sample->GetPointer(&bytes); if(FAILED(hr)) return hr;
        REFERENCE_TIME start=0,end=0;
        double time=SUCCEEDED(sample->GetTime(&start,&end)) ? start/10000000.0 : -1.0;
        callback(bytes,sample->GetActualDataLength(),time);
        return S_OK;
    }
};
}
extern "C" __declspec(dllexport) HRESULT __stdcall MdCreateHdrSink(FrameCallback callback,IBaseFilter** result) {
    if(!callback || !result) return E_POINTER;
    *result=nullptr; HRESULT hr=S_OK;
    auto sink=new(std::nothrow) HdrSink(callback,&hr);
    if(!sink) return E_OUTOFMEMORY;
    if(FAILED(hr)) {delete sink; return hr;}
    hr=sink->NonDelegatingQueryInterface(IID_IBaseFilter,reinterpret_cast<void**>(result));
    if(FAILED(hr)) delete sink;
    return hr;
}
