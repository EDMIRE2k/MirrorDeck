#include <streams.h>
#include <ks.h>
#include <ksmedia.h>
#include <array>
#include <new>
#include <cstdint>

namespace {
const CLSID CameraId = {0xe144f0bf,0x29b3,0x46b7,{0xa7,0xd7,0x58,0x38,0x6d,0xff,0x28,0x30}};
const wchar_t* Channel = L"Local\\MirrorDeck.Camera.1";
constexpr int W = 1920, H = 1080, Plane = W * H * 4;
struct Header {
    volatile LONG sequence;
    LONG width, height;
    volatile LONG live;
    volatile ULONGLONG updated;
    BYTE padding[40];
};
static_assert(sizeof(Header)==64);
struct Mode { LONG w,h; REFERENCE_TIME step; };
constexpr std::array<Mode,4> modes = {{{1920,1080,166667},{1920,1080,333333},{1280,720,166667},{1280,720,333333}}};

class CameraPin final : public CSourceStream, public IAMStreamConfig, public IKsPropertySet {
    int selected=0, locked=-1;
    HANDLE channel=nullptr;
    const Header* header=nullptr;
    REFERENCE_TIME stamp=0;
    LONGLONG anchor=0, frequency=0;
    ULONGLONG lastOpen=0;
    void DisconnectChannel() {
        if (header) UnmapViewOfFile(header);
        if (channel) CloseHandle(channel);
        header=nullptr;
        channel=nullptr;
    }
    bool Fetch(BYTE* buffer, const Mode& mode) {
        auto now=GetTickCount64();
        if (!header && (!lastOpen || now-lastOpen>=300)) {
            lastOpen=now;
            channel=OpenFileMappingW(FILE_MAP_READ,FALSE,Channel);
            if (channel) header=static_cast<const Header*>(MapViewOfFile(channel,FILE_MAP_READ,0,0,sizeof(Header)+2*Plane));
            if (!header) DisconnectChannel();
        }
        if (!header) return false;
        const auto stamp=header->updated;
        if (!header->live || header->width!=W || header->height!=H || (now>stamp && now-stamp>1500)) return false;
        LONG seq=header->sequence;
        MemoryBarrier();
        const BYTE* src=reinterpret_cast<const BYTE*>(header+1)+(seq&1)*Plane;
        for (int y=0;y<mode.h;++y) {
            const auto* row=src+(y*H/mode.h)*W*4;
            BYTE* out=buffer+(mode.h-1-y)*mode.w*4;
            if (mode.w==W) memcpy(out,row,W*4);
            else {
                auto dst=reinterpret_cast<DWORD*>(out);
                auto pixels=reinterpret_cast<const DWORD*>(row);
                for(int x=0;x<mode.w;++x) dst[x]=pixels[x*3/2];
            }
        }
        MemoryBarrier();
        return header->live && (unsigned(header->sequence)-unsigned(seq)) < 2;
    }

    int Identify(const CMediaType* mt) const {
        if (!mt || mt->majortype!=MEDIATYPE_Video || mt->subtype!=MEDIASUBTYPE_RGB32 || mt->formattype!=FORMAT_VideoInfo ||
            mt->cbFormat<sizeof(VIDEOINFOHEADER) || !mt->pbFormat) return -1;
        auto vi=reinterpret_cast<const VIDEOINFOHEADER*>(mt->pbFormat);
        if (vi->bmiHeader.biBitCount!=32 || vi->bmiHeader.biCompression!=BI_RGB) return -1;
        for(int i=0;i<int(modes.size());++i) {
            auto m=modes[i];
            if(vi->bmiHeader.biWidth==m.w && vi->bmiHeader.biHeight==m.h &&
               (vi->AvgTimePerFrame==0 || (vi->AvgTimePerFrame>=m.step-1 && vi->AvgTimePerFrame<=m.step+1))) return i;
        }
        return -1;
    }

    static HRESULT FormatOf(int index, CMediaType* mt) {
        if (!mt) return E_POINTER;
        if (index<0) return E_INVALIDARG;
        if (index>=int(modes.size())) return VFW_S_NO_MORE_ITEMS;
        auto mode=modes[index];
        mt->SetType(&MEDIATYPE_Video);
        mt->SetSubtype(&MEDIASUBTYPE_RGB32);
        mt->SetFormatType(&FORMAT_VideoInfo);
        mt->SetTemporalCompression(FALSE);
        mt->SetSampleSize(mode.w*mode.h*4);
        auto vi=reinterpret_cast<VIDEOINFOHEADER*>(mt->AllocFormatBuffer(sizeof(VIDEOINFOHEADER)));
        if (!vi) return E_OUTOFMEMORY;
        ZeroMemory(vi,sizeof(*vi));
        vi->AvgTimePerFrame=mode.step;
        auto& b=vi->bmiHeader;
        b.biSize=sizeof(b); b.biWidth=mode.w; b.biHeight=mode.h;
        b.biPlanes=1; b.biBitCount=32; b.biCompression=BI_RGB;
        b.biSizeImage=mode.w*mode.h*4;
        vi->dwBitRate=DWORD(LONGLONG(b.biSizeImage)*8*10000000/mode.step);
        return S_OK;
    }

public:
    CameraPin(HRESULT* result,CSource* parent) : CSourceStream(NAME("MirrorDeck camera output"),result,parent,L"Capture") {}
    ~CameraPin() override { DisconnectChannel(); }
    DECLARE_IUNKNOWN
    STDMETHODIMP NonDelegatingQueryInterface(REFIID riid, void** out) override {
        if(riid==IID_IAMStreamConfig) return GetInterface(static_cast<IAMStreamConfig*>(this),out);
        if(riid==IID_IKsPropertySet) return GetInterface(static_cast<IKsPropertySet*>(this),out);
        return CSourceStream::NonDelegatingQueryInterface(riid,out);
    }
    HRESULT GetMediaType(int index, CMediaType* mt) override {
        if (locked>=0 && index>0) return VFW_S_NO_MORE_ITEMS;
        return FormatOf(locked>=0 ? locked : index,mt);
    }
    HRESULT CheckMediaType(const CMediaType* mt) override {
        int i=Identify(mt);
        return i>=0 && (locked<0 || i==locked) ? S_OK : VFW_E_TYPE_NOT_ACCEPTED;
    }
    HRESULT SetMediaType(const CMediaType* mt) override {
        int i=Identify(mt);
        if (i<0 || (locked>=0 && i!=locked)) return VFW_E_TYPE_NOT_ACCEPTED;
        selected=i;
        return CSourceStream::SetMediaType(mt);
    }
    HRESULT DecideBufferSize(IMemAllocator* allocator,ALLOCATOR_PROPERTIES* p) override {
        if (!allocator || !p) return E_POINTER;
        auto mode=modes[selected];
        p->cbBuffer=mode.w*mode.h*4;
        if (p->cBuffers<2) p->cBuffers=2;
        ALLOCATOR_PROPERTIES actual{};
        HRESULT hr=allocator->SetProperties(p,&actual);
        if (FAILED(hr)) return hr;
        return actual.cbBuffer>=p->cbBuffer ? S_OK : E_FAIL;
    }
    HRESULT OnThreadCreate() override {
        LARGE_INTEGER counter{};
        QueryPerformanceFrequency(&counter); frequency=counter.QuadPart;
        QueryPerformanceCounter(&counter); anchor=counter.QuadPart;
        stamp=0; lastOpen=0;
        return S_OK;
    }
    HRESULT OnThreadDestroy() override { DisconnectChannel(); return S_OK; }
    HRESULT FillBuffer(IMediaSample* sample) override {
        if (!sample) return E_POINTER;
        auto mode=modes[selected];
        auto bytes=mode.w*mode.h*4;
        if (sample->GetSize()<bytes) return E_FAIL;
        BYTE* output=nullptr;
        HRESULT hr=sample->GetPointer(&output);
        if (FAILED(hr)) return hr;
        LARGE_INTEGER counter{};
        for (;;) {
            QueryPerformanceCounter(&counter);
            auto elapsed=LONGLONG((counter.QuadPart-anchor)*(10000000.0/frequency));
            if (elapsed>=stamp) {
                if (elapsed-stamp>mode.step*2) stamp=elapsed;
                break;
            }
            Sleep(1);
        }
        if (!Fetch(output,mode)) ZeroMemory(output,bytes);
        auto end=stamp+mode.step;
        sample->SetTime(&stamp,&end);
        sample->SetSyncPoint(TRUE);
        sample->SetDiscontinuity(stamp==0);
        sample->SetActualDataLength(bytes);
        stamp=end;
        return S_OK;
    }
    STDMETHODIMP SetFormat(AM_MEDIA_TYPE* mt) override {
        CAutoLock lock(m_pFilter->pStateLock());
        if (IsConnected()) return VFW_E_ALREADY_CONNECTED;
        if (!mt) { locked=-1; selected=0; return S_OK; }
        CMediaType type(*mt);
        int i=Identify(&type);
        if (i<0) return VFW_E_INVALIDMEDIATYPE;
        locked=selected=i;
        return S_OK;
    }
    STDMETHODIMP GetFormat(AM_MEDIA_TYPE** mt) override {
        if (!mt) return E_POINTER;
        CMediaType type;
        HRESULT hr=FormatOf(selected,&type);
        if (FAILED(hr)) return hr;
        *mt=CreateMediaType(&type);
        return *mt ? S_OK : E_OUTOFMEMORY;
    }
    STDMETHODIMP GetNumberOfCapabilities(int* count,int* size) override {
        if (!count || !size) return E_POINTER;
        *count=int(modes.size()); *size=sizeof(VIDEO_STREAM_CONFIG_CAPS); return S_OK;
    }
    STDMETHODIMP GetStreamCaps(int index,AM_MEDIA_TYPE** mt,BYTE* bytes) override {
        if (!mt || !bytes) return E_POINTER;
        if (index<0 || index>=int(modes.size())) return S_FALSE;
        CMediaType type;
        HRESULT hr=FormatOf(index,&type);
        if (FAILED(hr)) return hr;
        auto mode=modes[index];
        VIDEO_STREAM_CONFIG_CAPS caps{};
        caps.guid=FORMAT_VideoInfo;
        caps.InputSize={mode.w,mode.h};
        caps.MinCroppingSize=caps.MaxCroppingSize=caps.MinOutputSize=caps.MaxOutputSize=caps.InputSize;
        caps.CropGranularityX=caps.CropGranularityY=caps.OutputGranularityX=caps.OutputGranularityY=1;
        caps.MinFrameInterval=caps.MaxFrameInterval=mode.step;
        auto rate=LONGLONG(mode.w)*mode.h*32*10000000/mode.step;
        caps.MinBitsPerSecond=caps.MaxBitsPerSecond=rate>LONG_MAX ? LONG_MAX : LONG(rate);
        memcpy(bytes,&caps,sizeof(caps));
        *mt=CreateMediaType(&type);
        return *mt ? S_OK : E_OUTOFMEMORY;
    }
    STDMETHODIMP Set(REFGUID,DWORD,LPVOID,DWORD,LPVOID,DWORD) override { return E_NOTIMPL; }
    STDMETHODIMP Get(REFGUID set,DWORD id,LPVOID,DWORD,LPVOID value,DWORD length,DWORD* written) override {
        if(set!=AMPROPSETID_Pin || id!=AMPROPERTY_PIN_CATEGORY) return E_PROP_SET_UNSUPPORTED;
        if(!value && !written) return E_POINTER;
        if(written) *written=sizeof(GUID);
        if(!value) return S_OK;
        if(length<sizeof(GUID)) return E_UNEXPECTED;
        memcpy(value,&PIN_CATEGORY_CAPTURE,sizeof(GUID)); return S_OK;
    }
    STDMETHODIMP QuerySupported(REFGUID set,DWORD id,DWORD* flags) override {
        if(set!=AMPROPSETID_Pin || id!=AMPROPERTY_PIN_CATEGORY) return E_PROP_SET_UNSUPPORTED;
        if(!flags) return E_POINTER;
        *flags=KSPROPERTY_SUPPORT_GET; return S_OK;
    }
};

class Camera final : public CSource {
public:
    Camera(IUnknown* outer,HRESULT* hr) : CSource(NAME("MirrorDeck Camera"),outer,CameraId,hr) {
        if (!new(std::nothrow) CameraPin(hr,this)) *hr=E_OUTOFMEMORY;
    }
    static CUnknown* WINAPI Create(IUnknown* outer,HRESULT* hr) { return new(std::nothrow) Camera(outer,hr); }
};
}
CFactoryTemplate g_Templates[]={{L"MirrorDeck Camera",&CameraId,Camera::Create,nullptr,nullptr}};
int g_cTemplates=1;
extern "C" BOOL WINAPI DllEntryPoint(HINSTANCE,ULONG,LPVOID);
BOOL WINAPI DllMain(HINSTANCE instance,ULONG reason,LPVOID reserved) { return DllEntryPoint(instance,reason,reserved); }


// Ask the system Filter Mapper to serialize our advertised format. The settings
// app writes this metadata only after the user opts into per-user registration.
struct __declspec(uuid("97f7c4d4-547b-4a5f-8332-536430ad2e4d")) IFilterMetadata : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE ParseFilterData(BYTE*,ULONG,BYTE**)=0;
    virtual HRESULT STDMETHODCALLTYPE CreateFilterData(REGFILTER2*,BYTE**,ULONG*)=0;
};
extern "C" __declspec(dllexport) HRESULT WINAPI MdCameraMetadata(BYTE** data,ULONG* size) {
    if (!data || !size) return E_POINTER;
    *data=nullptr; *size=0;
    IFilterMetadata* mapper=nullptr;
    HRESULT hr=CoCreateInstance(CLSID_FilterMapper2,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&mapper));
    if (FAILED(hr)) return hr;
    REGPINTYPES type={&MEDIATYPE_Video,&MEDIASUBTYPE_RGB32};
    REGFILTERPINS2 pin{};
    pin.dwFlags=REG_PINFLAG_B_OUTPUT;
    pin.cInstances=1; pin.nMediaTypes=1; pin.lpMediaType=&type;
    pin.clsPinCategory=&PIN_CATEGORY_CAPTURE;
    REGFILTER2 filter{};
    filter.dwVersion=2; filter.dwMerit=MERIT_DO_NOT_USE;
    filter.cPins2=1; filter.rgPins2=&pin;
    hr=mapper->CreateFilterData(&filter,data,size);
    mapper->Release();
    return hr;
}
