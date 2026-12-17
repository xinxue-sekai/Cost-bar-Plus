// A small CPU-only CTC recognizer for the model supplied with ACBR-MAA.
// One worker owns the session. No changes to the ruler process or its DLLs.
#define NOMINMAX
#include <windows.h>
#include "onnxruntime_c_api.h"
#include <algorithm>
#include <vector>
#include <string>
#include <cmath>
#include <stdexcept>

static const OrtApi *a;
static OrtEnv *env;
static OrtSession *session;
static OrtMemoryInfo *cpu;
static std::string input, output, error;
static void check(OrtStatus* s) {
    if(!s) return;
    error=a->GetErrorMessage(s); a->ReleaseStatus(s);
    throw std::runtime_error(error);
}
#define API extern "C" __declspec(dllexport)
API const char* rec_error() { return error.c_str(); }
API int rec_init(const wchar_t *dll, const wchar_t *model) {
    if (session) return 1;
    auto lib=LoadLibraryExW(dll,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
    if(!lib){error="onnxruntime_maa.dll"; return 0;}
    auto get=reinterpret_cast<decltype(&OrtGetApiBase)>(GetProcAddress(lib,"OrtGetApiBase"));
    if (!get || !(a=get()->GetApi(ORT_API_VERSION))) {error="ORT 1.19";return 0;}
    OrtSessionOptions *opt=nullptr;
    OrtSession *pending=nullptr;
    try {
        check(a->CreateEnv(ORT_LOGGING_LEVEL_ERROR,"ACBR-Rec",&env));
        check(a->CreateSessionOptions(&opt));
        check(a->SetIntraOpNumThreads(opt,2));
        check(a->SetInterOpNumThreads(opt,1));
        check(a->AddSessionConfigEntry(opt,"session.intra_op.allow_spinning","0"));
        check(a->SetSessionGraphOptimizationLevel(opt,ORT_ENABLE_ALL));
        check(a->CreateSession(env,model,opt,&pending));
        a->ReleaseSessionOptions(opt); opt=nullptr;
        OrtAllocator *alloc=nullptr;
        check(a->GetAllocatorWithDefaultOptions(&alloc));
        char *name=nullptr;
        check(a->SessionGetInputName(pending,0,alloc,&name)); input=name; alloc->Free(alloc,name);
        check(a->SessionGetOutputName(pending,0,alloc,&name)); output=name; alloc->Free(alloc,name);
        check(a->CreateCpuMemoryInfo(OrtArenaAllocator,OrtMemTypeDefault,&cpu));
        session=pending; return 1;
    } catch(...) {
        if(opt) a->ReleaseSessionOptions(opt);
        if(pending) a->ReleaseSession(pending);
        if(env) a->ReleaseEnv(env);
        return 0;
    }
}
// The input is a tightly packed BGR text crop. Return collapsed character IDs.
API int rec_run(const unsigned char *p,int w,int h,int *ids,float *score,int cap) {
    if(!session||!p||w<2||h<2||w>4096||h>2048||cap<1) return -1;
    OrtValue *x=nullptr, *y=nullptr; OrtTensorTypeAndShapeInfo *si=nullptr;
    int n=0;
    try {
        int width=std::clamp(int(std::round(48.0*w/h)),24,512);
        int W=(width+31)/32*32;
        std::vector<float> t(3*48*W);
        for(int j=0;j<48;j++){
            float fy=std::clamp((j+0.5f)*h/48-0.5f,0.f,float(h-1));
            int y0=int(fy),y1=std::min(h-1,y0+1);fy-=y0;
            for(int i=0;i<width;i++){
                float fx=std::clamp((i+0.5f)*w/width-0.5f,0.f,float(w-1));
                int x0=int(fx),x1=std::min(w-1,x0+1);fx-=x0;
                for(int k=0;k<3;k++) {
                    auto line=[&](int row){return (1-fx)*p[(row*w+x0)*3+k]+fx*p[(row*w+x1)*3+k];};
                    t[(k*48+j)*W+i]=((1-fy)*line(y0)+fy*line(y1))/127.5f-1;
                }
            }
        }
        int64_t dims[]={1,3,48,W};
        check(a->CreateTensorWithDataAsOrtValue(cpu,t.data(),t.size()*sizeof(float),dims,4,ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT,&x));
        const char *in=input.c_str(),*out=output.c_str();
        const OrtValue* ins[]={x};
        check(a->Run(session,nullptr,&in,ins,1,&out,1,&y));
        check(a->GetTensorTypeAndShape(y,&si));
        size_t rank=0; check(a->GetDimensionsCount(si,&rank));
        if(rank!=3) throw std::runtime_error("rec output rank");
        int64_t d[3]; check(a->GetDimensions(si,d,3));
        ONNXTensorElementDataType type; check(a->GetTensorElementType(si,&type));
        if(type!=ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT||d[0]!=1||d[1]<1||d[1]>1024||d[2]<2||d[2]>65536)
            throw std::runtime_error("rec output shape");
        float *probs; check(a->GetTensorMutableData(y,reinterpret_cast<void**>(&probs)));
        int prev=0; float sum=0;
        for(int i=0;i<d[1]&&n<cap;i++){
            auto row=probs+i*d[2];int id=int(std::max_element(row,row+d[2])-row);
            if(id!=0&&id!=prev){ids[n++]=id;sum+=row[id];}
            prev=id;
        }
        *score=n?sum/n:0.f;
    } catch(const std::exception &e) {error=e.what();n=-1;} catch(...){n=-1;}
    if(si)a->ReleaseTensorTypeAndShapeInfo(si);
    if(y)a->ReleaseValue(y);
    if(x)a->ReleaseValue(x);
    return n;
}
