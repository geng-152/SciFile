#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dxgi1_4.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <d2d1.h>
#include <dwrite.h>
#include <wrl/client.h>
#include <array>
#include <string>
#include <memory>
#include <algorithm>
#include <cstdio>
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
static void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
#define CATCH_HR catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }


struct Renderer {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<IDXGIAdapter3> adapter;
    ComPtr<IDXGISwapChain2> chain;
    ComPtr<ID3D11Texture2D> buffer;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11BlendState> lineBlend, lightBlend, nodeBlend;
    ComPtr<ID3D11Buffer> constants;
    std::array<ComPtr<ID3D11Buffer>, 4> data;
    std::array<ComPtr<ID3D11ShaderResourceView>, 4> views;
    std::array<UINT, 4> limits;
    ComPtr<ID2D1Factory> d2d;
    ComPtr<ID2D1RenderTarget> overlay;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<IDWriteFactory> dw;
    ComPtr<IDWriteTextFormat> format;
    float lastSize = 0;
    HANDLE available = nullptr;
    UINT width, height;
    float dpi;
    ~Renderer() {
        if (ctx) { ctx->ClearState(); ctx->Flush(); }
        if (available) CloseHandle(available);
    }

    void init(HWND hwnd, UINT w, UINT h, float scale, UINT count, UINT segments, const wchar_t* shader) {
        width = w; height = h; dpi = scale * 96;
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &ctx));
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> gpu;
        ComPtr<IDXGIFactory2> factory;
        check(device.As(&dxgi)); check(dxgi->GetAdapter(&gpu));
        gpu.As(&adapter);
        check(gpu->GetParent(IID_PPV_ARGS(&factory)));
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = w; desc.Height = h;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1; desc.BufferCount = 2;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        desc.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
        ComPtr<IDXGISwapChain1> swap;
        check(factory->CreateSwapChainForHwnd(device.Get(), hwnd, &desc, nullptr, nullptr, &swap));
        check(factory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_ALT_ENTER));
        check(swap.As(&chain));
        check(chain->SetMaximumFrameLatency(1));
        available = chain->GetFrameLatencyWaitableObject();
        if (!available) throw E_FAIL;
        check(chain->GetBuffer(0, IID_PPV_ARGS(&buffer)));
        check(device->CreateRenderTargetView(buffer.Get(), nullptr, &target));
        auto compile = [&](const char* entry, const char* model) {
            ComPtr<ID3DBlob> blob, error;
            HRESULT hr = D3DCompileFromFile(shader, nullptr, nullptr, entry, model, 0, 0, &blob, &error);
            if (FAILED(hr) && error) fprintf(stderr, "%s\n", (char*)error->GetBufferPointer());
            check(hr);
            return blob;
        };
        auto v = compile("vsMain", "vs_5_0"), p = compile("psMain", "ps_5_0");
        check(device->CreateVertexShader(v->GetBufferPointer(), v->GetBufferSize(), nullptr, &vs));
        check(device->CreatePixelShader(p->GetBufferPointer(), p->GetBufferSize(), nullptr, &ps));
        D3D11_BLEND_DESC blend{};
        auto& b = blend.RenderTarget[0];
        b = { TRUE, D3D11_BLEND_SRC_ALPHA, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD,
            D3D11_BLEND_ONE, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD, D3D11_COLOR_WRITE_ENABLE_ALL };
        check(device->CreateBlendState(&blend, &nodeBlend));
        b.BlendOp = D3D11_BLEND_OP_MAX;
        check(device->CreateBlendState(&blend, &lineBlend));
        b.BlendOp = D3D11_BLEND_OP_MIN;
        check(device->CreateBlendState(&blend, &lightBlend));
        D3D11_BUFFER_DESC cb{};
        cb.ByteWidth = 96; cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        check(device->CreateBuffer(&cb, nullptr, &constants));
        limits = {count, segments, count, count};
        for (int i = 0; i < 4; i++) {
            D3D11_BUFFER_DESC d{};
            d.ByteWidth = limits[i] * 16; d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            check(device->CreateBuffer(&d, nullptr, &data[i]));
            D3D11_SHADER_RESOURCE_VIEW_DESC srv{};
            srv.Format = DXGI_FORMAT_R32G32B32A32_FLOAT;
            srv.ViewDimension = D3D11_SRV_DIMENSION_BUFFER;
            srv.Buffer.NumElements = limits[i];
            check(device->CreateShaderResourceView(data[i].Get(), &srv, &views[i]));
        }
    }

    void beginOverlay() {
        if (!overlay) {
            check(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, d2d.GetAddressOf()));
            check(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
                reinterpret_cast<IUnknown**>(dw.GetAddressOf())));
            ComPtr<IDXGISurface> surface;
            check(buffer.As(&surface));
            auto props = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_HARDWARE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), dpi, dpi);
            check(d2d->CreateDxgiSurfaceRenderTarget(surface.Get(), &props, &overlay));
            check(overlay->CreateSolidColorBrush(D2D1::ColorF(0xD4D4D4), &brush));
            overlay->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        }
        overlay->BeginDraw();
    }
};

API HRESULT createFlip(HWND hwnd, UINT w, UINT h, float dpi, UINT count, UINT segments, const wchar_t* shader, Renderer** out) try {
    auto r = std::make_unique<Renderer>();
    r->init(hwnd, w, h, dpi, count, segments, shader);
    *out = r.release();
    return S_OK;
} CATCH_HR
API void destroyFlip(Renderer* r) { delete r; }
API HRESULT ready(Renderer* r) {
    auto result = WaitForSingleObject(r->available, 2000);
    return result == WAIT_OBJECT_0 ? S_OK : HRESULT_FROM_WIN32(ERROR_TIMEOUT);
}
API HRESULT upload(Renderer* r, UINT slot, const void* src, UINT n) {
    if (slot >= 4 || n > r->limits[slot]) return E_INVALIDARG;
    D3D11_BOX region{0,0,0,n * 16,1,1};
    if (n) r->ctx->UpdateSubresource(r->data[slot].Get(), 0, &region, src, 0, 0);
    return S_OK;
}
API HRESULT draw(Renderer* r, const float* frame, UINT segments, bool withOverlay) try {
    auto c = r->ctx.Get();
    D3D11_VIEWPORT vp{0,0,(float)r->width,(float)r->height,0,1};
    c->RSSetViewports(1,&vp);
    c->OMSetRenderTargets(1, r->target.GetAddressOf(), nullptr);
    c->ClearRenderTargetView(r->target.Get(), frame + 16);
    c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    c->VSSetShader(r->vs.Get(), nullptr, 0);
    c->PSSetShader(r->ps.Get(), nullptr, 0);
    c->UpdateSubresource(r->constants.Get(), 0, nullptr, frame, 0, 0);
    c->VSSetConstantBuffers(0, 1, r->constants.GetAddressOf());
    c->PSSetConstantBuffers(0, 1, r->constants.GetAddressOf());
    for (int i=0;i<4;i++) c->VSSetShaderResources(i,1,r->views[i].GetAddressOf());
    c->OMSetBlendState(frame[17] > .5f ? r->lightBlend.Get() : r->lineBlend.Get(), nullptr, UINT_MAX);
    if (segments) c->Draw(segments * 6, 0);
    c->OMSetBlendState(r->nodeBlend.Get(), nullptr, UINT_MAX);
    // SV_VertexID may restart at zero for the second draw. Give each pass its own origin.
    float nodes[24];
    memcpy(nodes, frame, sizeof(nodes));
    nodes[7] = 0;
    c->UpdateSubresource(r->constants.Get(), 0, nullptr, nodes, 0, 0);
    if (!(frame[23] > 0 && frame[23] <= r->limits[0])) return E_INVALIDARG;
    c->Draw((UINT)frame[23] * 6, 0);
    if (withOverlay) { c->OMSetRenderTargets(0, nullptr, nullptr); r->beginOverlay(); }
    return S_OK;
} CATCH_HR
API HRESULT endOverlay(Renderer* r) { return r->overlay->EndDraw(); }
API HRESULT present(Renderer* r) {
    return r->chain->Present(1,0);
}

