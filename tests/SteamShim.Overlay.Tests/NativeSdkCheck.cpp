// Isolated Steamworks graphics sample. Only the test process owns the window and API.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d9.h>
#include <d3d10_1.h>
#include <d3d11.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <gl/GL.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstring>
#include <vector>
#include "OverlayRuntimeTest.h"

#pragma comment(lib, "d3d9.lib")
#pragma comment(lib, "d3d10.lib")
#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "opengl32.lib")
#pragma comment(lib, "gdi32.lib")
using Microsoft::WRL::ComPtr;
using Callbacks = void (*)();
static const float color[] = {0.05f, 0.1f, 0.12f, 1.0f};

static int Failure(int code, const char* stage, long result)
{
    printf("ERROR: stage=%s, result=0x%08lx\n", stage, static_cast<unsigned long>(result));
    return code;
}

template <typename Draw>
static int CheckFrames(const char* api, Callbacks callbacks, Draw draw)
{
    const ULONGLONG start = GetTickCount64();
    int state = OverlayRuntime_Ok;
    unsigned frames = 0;
    do
    {
        MSG msg;
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_QUIT) return 14;
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        callbacks();
        const int error = draw();
        if (error) return error;
        ++frames;
        state = OverlayRuntime_IsEnabled();
        if (state < 0 || (state == OverlayRuntime_Enabled && frames >= 3)) break;
        Sleep(25);
    } while (GetTickCount64() - start < 8000);
    printf("SDK: %s, init=0, status=%d, ms=%llu, frames=%u\n", api, state, GetTickCount64()-start, frames);
    return state == OverlayRuntime_Enabled && frames >= 3 ? 0 : 13;
}

static int Run9(HWND window, Callbacks callbacks, UINT index)
{
    ComPtr<IDirect3D9> api;
    api.Attach(Direct3DCreate9(D3D_SDK_VERSION));
    if (!api) return 10;
    D3DADAPTER_IDENTIFIER9 info{};
    if (FAILED(api->GetAdapterIdentifier(index, 0, &info))) return 15;
    printf("GPU: %s\n", info.Description);
    D3DPRESENT_PARAMETERS pp{};
    pp.BackBufferWidth=640;
    pp.BackBufferHeight=360;
    pp.Windowed=TRUE;
    pp.hDeviceWindow=window;
    pp.SwapEffect=D3DSWAPEFFECT_DISCARD;
    pp.PresentationInterval=D3DPRESENT_INTERVAL_IMMEDIATE;
    ComPtr<IDirect3DDevice9> device;
    HRESULT hr=api->CreateDevice(index,D3DDEVTYPE_HAL,window,D3DCREATE_HARDWARE_VERTEXPROCESSING,&pp,&device);
    if (FAILED(hr)) return Failure(10,"CreateDevice9",hr);
    return CheckFrames("D3D9",callbacks,[&](){
        HRESULT frame=device->Clear(0,nullptr,D3DCLEAR_TARGET,0xff0c191f,1.0f,0);
        if (SUCCEEDED(frame)) frame=device->BeginScene();
        if (SUCCEEDED(frame)) frame=device->EndScene();
        if (SUCCEEDED(frame)) frame=device->Present(nullptr,nullptr,nullptr,nullptr);
        return FAILED(frame) ? Failure(12,"Present9",frame) : 0;
    });
}

static int RunGL(HWND window, Callbacks callbacks)
{
    HDC dc=GetDC(window);
    if (!dc) return 10;
    PIXELFORMATDESCRIPTOR descriptor{};
    descriptor.nSize=sizeof(descriptor);
    descriptor.nVersion=1;
    descriptor.dwFlags=PFD_DRAW_TO_WINDOW|PFD_SUPPORT_OPENGL|PFD_DOUBLEBUFFER;
    descriptor.iPixelType=PFD_TYPE_RGBA;
    descriptor.cColorBits=32;
    int pixel=ChoosePixelFormat(dc,&descriptor);
    HGLRC gl = pixel && SetPixelFormat(dc,pixel,&descriptor) ? wglCreateContext(dc) : nullptr;
    int result=10;
    if (gl && wglMakeCurrent(dc,gl))
    {
        printf("GPU: %s\n",reinterpret_cast<const char*>(glGetString(GL_RENDERER)));
        result=CheckFrames("OpenGL",callbacks,[&](){
            glClearColor(color[0],color[1],color[2],1.0f);
            glClear(GL_COLOR_BUFFER_BIT);
            return glGetError()==GL_NO_ERROR && SwapBuffers(dc) ? 0 : 12;
        });
        wglMakeCurrent(nullptr,nullptr);
    }
    if (gl) wglDeleteContext(gl);
    ReleaseDC(window,dc);
    return result;
}

static int Run12(IDXGIFactory1* factory, IDXGIAdapter* adapter, DXGI_SWAP_CHAIN_DESC desc, Callbacks callbacks)
{
    ComPtr<ID3D12Device> device;
    HRESULT hr=D3D12CreateDevice(adapter,D3D_FEATURE_LEVEL_11_0,IID_PPV_ARGS(&device));
    if (FAILED(hr)) return Failure(10,"CreateDevice12",hr);
    D3D12_COMMAND_QUEUE_DESC q{};
    ComPtr<ID3D12CommandQueue> queue;
    if (FAILED(device->CreateCommandQueue(&q,IID_PPV_ARGS(&queue)))) return 11;
    desc.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD;
    ComPtr<IDXGISwapChain> swap;
    ComPtr<IDXGISwapChain3> chain;
    if (FAILED(factory->CreateSwapChain(queue.Get(),&desc,&swap)) || FAILED(swap.As(&chain))) return 11;
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> list;
    ComPtr<ID3D12Fence> fence;
    ComPtr<ID3D12DescriptorHeap> heap;
    D3D12_DESCRIPTOR_HEAP_DESC hd{};
    hd.Type=D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
    hd.NumDescriptors=2;
    if (FAILED(device->CreateCommandAllocator(q.Type,IID_PPV_ARGS(&allocator))) ||
        FAILED(device->CreateCommandList(0,q.Type,allocator.Get(),nullptr,IID_PPV_ARGS(&list))) ||
        FAILED(list->Close()) || FAILED(device->CreateFence(0,D3D12_FENCE_FLAG_NONE,IID_PPV_ARGS(&fence))) ||
        FAILED(device->CreateDescriptorHeap(&hd,IID_PPV_ARGS(&heap)))) return 11;
    ComPtr<ID3D12Resource> buffers[2];
    D3D12_CPU_DESCRIPTOR_HANDLE views[2]={heap->GetCPUDescriptorHandleForHeapStart(),heap->GetCPUDescriptorHandleForHeapStart()};
    views[1].ptr+=device->GetDescriptorHandleIncrementSize(hd.Type);
    for (UINT i=0;i<2;++i)
    {
        if (FAILED(chain->GetBuffer(i,IID_PPV_ARGS(&buffers[i])))) return 11;
        device->CreateRenderTargetView(buffers[i].Get(),nullptr,views[i]);
    }
    UINT64 id=0;
    HANDLE completed=CreateEventW(nullptr,FALSE,FALSE,nullptr);
    if (!completed) return 11;
    int result=CheckFrames("D3D12",callbacks,[&](){
        UINT i=chain->GetCurrentBackBufferIndex();
        if (i>=2 || FAILED(allocator->Reset()) || FAILED(list->Reset(allocator.Get(),nullptr))) return 12;
        D3D12_RESOURCE_BARRIER b{};
        b.Transition.pResource=buffers[i].Get();
        b.Transition.Subresource=D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore=D3D12_RESOURCE_STATE_PRESENT;
        b.Transition.StateAfter=D3D12_RESOURCE_STATE_RENDER_TARGET;
        list->ResourceBarrier(1,&b);
        list->ClearRenderTargetView(views[i],color,0,nullptr);
        b.Transition.StateBefore=D3D12_RESOURCE_STATE_RENDER_TARGET;
        b.Transition.StateAfter=D3D12_RESOURCE_STATE_PRESENT;
        list->ResourceBarrier(1,&b);
        if (FAILED(list->Close())) return 12;
        ID3D12CommandList* batch[]={list.Get()};
        queue->ExecuteCommandLists(1,batch);
        HRESULT presented=chain->Present(0,0);
        if (FAILED(queue->Signal(fence.Get(),++id)) || FAILED(fence->SetEventOnCompletion(id,completed)) ||
            WaitForSingleObject(completed,3000)!=WAIT_OBJECT_0) return 16;
        return FAILED(presented) ? Failure(12,"Present12",presented) : 0;
    });
    CloseHandle(completed);
    return result;
}

static int RunDXGI(int version, HWND window, Callbacks callbacks, int index)
{
    ComPtr<IDXGIFactory1> factory;
    ComPtr<IDXGIAdapter1> adapter;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) ||
        FAILED(factory->EnumAdapters1(index,&adapter))) return 15;
    DXGI_ADAPTER_DESC1 info{};
    if (FAILED(adapter->GetDesc1(&info)) || (info.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)) return 15;
    printf("GPU: %ls\n",info.Description);
    DXGI_SWAP_CHAIN_DESC desc{};
    desc.BufferCount=2;
    desc.BufferDesc.Width=640;
    desc.BufferDesc.Height=360;
    desc.BufferDesc.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.OutputWindow=window;
    desc.SampleDesc.Count=1;
    desc.Windowed=TRUE;
    desc.SwapEffect=DXGI_SWAP_EFFECT_DISCARD;
    if (version==12) return Run12(factory.Get(),adapter.Get(),desc,callbacks);
    ComPtr<IDXGISwapChain> swap;
    if (version==10)
    {
        ComPtr<ID3D10Device> device;
        HRESULT hr=D3D10CreateDeviceAndSwapChain(adapter.Get(),D3D10_DRIVER_TYPE_HARDWARE,nullptr,0,
                                                  D3D10_SDK_VERSION,&desc,&swap,&device);
        if (FAILED(hr)) return Failure(10,"CreateDevice10",hr);
        ComPtr<ID3D10Texture2D> buffer;
        ComPtr<ID3D10RenderTargetView> view;
        if (FAILED(swap->GetBuffer(0,IID_PPV_ARGS(&buffer))) ||
            FAILED(device->CreateRenderTargetView(buffer.Get(),nullptr,&view))) return 11;
        return CheckFrames("D3D10",callbacks,[&](){
            device->ClearRenderTargetView(view.Get(),color);
            return FAILED(swap->Present(0,0)) ? 12 : 0;
        });
    }
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    HRESULT hr=D3D11CreateDeviceAndSwapChain(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,0,nullptr,0,
                                              D3D11_SDK_VERSION,&desc,&swap,&device,nullptr,&context);
    if (FAILED(hr)) return Failure(10,"CreateDevice11",hr);
    ComPtr<ID3D11Texture2D> buffer;
    ComPtr<ID3D11RenderTargetView> view;
    if (FAILED(swap->GetBuffer(0,IID_PPV_ARGS(&buffer))) ||
        FAILED(device->CreateRenderTargetView(buffer.Get(),nullptr,&view))) return 11;
    return CheckFrames("D3D11",callbacks,[&](){
        context->ClearRenderTargetView(view.Get(),color);
        return FAILED(swap->Present(0,0)) ? 12 : 0;
    });
}

#ifdef CHECK_VULKAN
#include "VulkanCheck.h"
#endif

static int RunGraphics(HWND window, Callbacks callbacks, const wchar_t* name, int index)
{
    if (!wcscmp(name,L"D3D9")) return Run9(window,callbacks,index);
    if (!wcscmp(name,L"OpenGL")) return index ? 15 : RunGL(window,callbacks);
    if (!wcscmp(name,L"D3D10")) return RunDXGI(10,window,callbacks,index);
    if (!wcscmp(name,L"D3D11")) return RunDXGI(11,window,callbacks,index);
    if (!wcscmp(name,L"D3D12")) return RunDXGI(12,window,callbacks,index);
#ifdef CHECK_VULKAN
    if (!wcscmp(name,L"Vulkan")) return RunVulkan(window,callbacks,index);
#endif
    return 17;
}

int wmain(int argc, wchar_t **argv)
{
    if (argc<2 || argc>4 || GetModuleHandleW(L"steam_api64.dll")) return 1;
    if (!OverlayRuntimeLoad()) return 16;
    const auto api=LoadLibraryExW(argv[1],nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!api) return Failure(2,"load",GetLastError());
    const auto callbacks=reinterpret_cast<Callbacks>(GetProcAddress(api,"SteamAPI_RunCallbacks"));
    if (!callbacks || OverlayRuntime_IsEnabled()!=OverlayRuntime_NotInitialized) return 3;
    int init=OverlayRuntime_Initialize();
    if (init!=OverlayRuntime_Ok) return Failure(4,"initialize",init);
    HWND window=CreateWindowExW(0,L"STATIC",L"Steamworks SDK check",WS_OVERLAPPEDWINDOW,
                                 0,0,640,360,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
    int result=window ? RunGraphics(window,callbacks,argc>=3?argv[2]:L"D3D11",argc==4?_wtoi(argv[3]):0) : 5;
    if (window) DestroyWindow(window);
    if (OverlayRuntime_Shutdown()!=OverlayRuntime_Ok || OverlayRuntime_IsEnabled()!=OverlayRuntime_NotInitialized) return 6;
    return result;
}
