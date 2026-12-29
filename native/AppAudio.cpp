#include <windows.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <mmdeviceapi.h>
#include <wrl.h>
#include <algorithm>
#include <memory>
#include <vector>

using namespace Microsoft::WRL;
namespace {
constexpr unsigned Rate = 48000;
void Check(HRESULT hr) { if (FAILED(hr)) throw hr; }
struct Activation final : RuntimeClass<RuntimeClassFlags<ClassicCom>, IActivateAudioInterfaceCompletionHandler, FtmBase> {
    HANDLE ready = CreateEventW(nullptr,TRUE,FALSE,nullptr);
    ComPtr<IAudioClient> client;
    HRESULT result = E_PENDING;
    ~Activation() { if (ready) CloseHandle(ready); }
    STDMETHOD(ActivateCompleted)(IActivateAudioInterfaceAsyncOperation* operation) override {
        ComPtr<IUnknown> unknown;
        HRESULT status = E_FAIL;
        result = operation->GetActivateResult(&status,&unknown);
        if (SUCCEEDED(result)) result = status;
        if (SUCCEEDED(result)) result = unknown ? unknown.As(&client) : E_POINTER;
        SetEvent(ready);
        return S_OK;
    }
};

struct Reader {
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> capture;
    std::vector<short> buffer;
    bool initialized = false, playing = false;
    void Start(DWORD pid) {
        if (pid==0) throw E_INVALIDARG;
        Check(CoInitializeEx(nullptr,COINIT_MULTITHREADED));
        initialized=true;
        auto callback=Make<Activation>();
        if (!callback || !callback->ready) throw E_OUTOFMEMORY;
        AUDIOCLIENT_ACTIVATION_PARAMS target{};
        target.ActivationType=AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
        target.ProcessLoopbackParams.TargetProcessId=pid;
        target.ProcessLoopbackParams.ProcessLoopbackMode=PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE;
        PROPVARIANT args{};
        args.vt=VT_BLOB;
        args.blob.cbSize=sizeof(target);
        args.blob.pBlobData=reinterpret_cast<BYTE*>(&target);
        ComPtr<IActivateAudioInterfaceAsyncOperation> operation;
        Check(ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,__uuidof(IAudioClient),&args,callback.Get(),&operation));
        if (WaitForSingleObject(callback->ready,4000)!=WAIT_OBJECT_0) throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        Check(callback->result);
        client=callback->client;
        WAVEFORMATEX wave{WAVE_FORMAT_PCM,2,Rate,Rate*4,4,16,0};
        Check(client->Initialize(AUDCLNT_SHAREMODE_SHARED,AUDCLNT_STREAMFLAGS_LOOPBACK|AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,2000000,0,&wave,nullptr));
        Check(client->GetService(IID_PPV_ARGS(&capture)));
        buffer.reserve(Rate);
        Check(client->Start());
        playing=true;
    }
    ~Reader() {
        if (playing) client->Stop();
        capture.Reset(); client.Reset();
        if (initialized) CoUninitialize();
    }
    HRESULT Read(short* dst, unsigned samples, bool reset) {
        if (!dst || samples>Rate || samples%2) return E_INVALIDARG;
        if (reset) buffer.clear();
        for (int packet=0;packet<48;++packet) {
            UINT32 frames=0;
            Check(capture->GetNextPacketSize(&frames));
            if (!frames) break;
            BYTE* data=nullptr;
            DWORD flags=0;
            HRESULT hr=capture->GetBuffer(&data,&frames,&flags,nullptr,nullptr);
            if (hr==AUDCLNT_S_BUFFER_EMPTY) break;
            Check(hr);
            if (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) buffer.clear();
            if (!reset && frames<=Rate/6) {
                unsigned size=2*frames;
                if (buffer.size()+size>Rate/3) buffer.clear();
                if (flags & AUDCLNT_BUFFERFLAGS_SILENT || !data) buffer.insert(buffer.end(),size,0);
                else {
                    auto pcm=reinterpret_cast<const short*>(data);
                    buffer.insert(buffer.end(),pcm,pcm+size);
                }
            }
            Check(capture->ReleaseBuffer(frames));
        }
        auto count=std::min(size_t(samples),buffer.size());
        std::copy_n(buffer.begin(),count,dst);
        std::fill(dst+count,dst+samples,short(0));
        buffer.erase(buffer.begin(),buffer.begin()+count);
        return S_OK;
    }
};
}

#define API extern "C" __declspec(dllexport)
API HRESULT MdApplicationAudioStart(DWORD processId, Reader** result) {
    if (!result) return E_POINTER;
    *result=nullptr;
    try {
        auto reader=std::make_unique<Reader>();
        reader->Start(processId);
        *result=reader.release();
        return S_OK;
    } catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}

API HRESULT MdApplicationAudioRead(Reader* reader, short* pcm, UINT samples, int reset) {
    if (!reader) return E_POINTER;
    try { return reader->Read(pcm,samples,reset!=0); }
    catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}

API void MdApplicationAudioStop(Reader* reader) { delete reader; }
