#define SCIFILE_WORKSPACE
#include "Flip.cpp"

// A transparent hit test keeps WPF mouse capture, wheel routing and tooltips on the canvas.
static LRESULT CALLBACK graphProc(HWND h, UINT msg, WPARAM w, LPARAM l) {
    if (msg == WM_NCHITTEST) return HTTRANSPARENT;
    if (msg == WM_ERASEBKGND) return 1;
    return DefWindowProcW(h, msg, w, l);
}
API HWND createChild(HWND parent) {
    WNDCLASSW wc{};
    wc.lpfnWndProc = graphProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"SciFile.GraphSwap";
    if (!RegisterClassW(&wc) && GetLastError()!=ERROR_CLASS_ALREADY_EXISTS) return nullptr;
    return CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TRANSPARENT, wc.lpszClassName, L"",
        WS_CHILD | WS_CLIPSIBLINGS, 0,0,1,1,parent,nullptr,wc.hInstance,nullptr);
}

// Commands are in DIPs. All overlay primitives go into the same swap-chain buffer as the graph.
struct Ink {
    float x,y,x2,y2,x3,y3,size;
    UINT rgb;
    float alpha;
    int kind;
};
API HRESULT shape(Renderer* r, const Ink* p, const wchar_t* text) try {
    auto d = r->overlay.Get();
    auto brush = r->brush.Get();
    brush->SetColor(D2D1::ColorF(p->rgb, p->alpha));
    auto a = D2D1::Point2F(p->x,p->y);
    auto b = D2D1::Point2F(p->x2,p->y2);
    auto c = D2D1::Point2F(p->x3,p->y3);
    auto rect = D2D1::RectF(a.x,a.y,b.x,b.y);
    if (p->kind == 0) {
        d->DrawEllipse(D2D1::Ellipse(a,p->x2,p->x2), brush, p->size);
    } else if (p->kind == 1) {
        d->FillRoundedRectangle(D2D1::RoundedRect(rect,p->size,p->size),brush);
    } else if (p->kind == 2 || p->kind == 3) {
        bool fill = p->kind == 2;
        ComPtr<ID2D1PathGeometry> path;
        ComPtr<ID2D1GeometrySink> sink;
        check(r->d2d->CreatePathGeometry(&path));
        check(path->Open(&sink));
        sink->BeginFigure(a,fill ? D2D1_FIGURE_BEGIN_FILLED : D2D1_FIGURE_BEGIN_HOLLOW);
        if (fill) { sink->AddLine(b); sink->AddLine(c); }
        else sink->AddQuadraticBezier(D2D1::QuadraticBezierSegment(b,c));
        sink->EndFigure(fill ? D2D1_FIGURE_END_CLOSED : D2D1_FIGURE_END_OPEN);
        check(sink->Close());
        if (fill) d->FillGeometry(path.Get(),brush);
        else d->DrawGeometry(path.Get(),brush,p->size);
    } else if (text) {
        float key = p->kind == 5 ? -p->size : p->size;
        if (r->lastSize != key) {
            r->format.Reset();
            check(r->dw->CreateTextFormat(L"Segoe UI",nullptr,
                key < 0 ? DWRITE_FONT_WEIGHT_SEMI_BOLD : DWRITE_FONT_WEIGHT_NORMAL,
                DWRITE_FONT_STYLE_NORMAL,DWRITE_FONT_STRETCH_NORMAL,p->size,L"zh-cn",&r->format));
            check(r->format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP));
            ComPtr<IDWriteInlineObject> dots;
            check(r->dw->CreateEllipsisTrimmingSign(r->format.Get(),&dots));
            DWRITE_TRIMMING trim{DWRITE_TRIMMING_GRANULARITY_CHARACTER,0,0};
            check(r->format->SetTrimming(&trim,dots.Get()));
            r->lastSize = key;
        }
        d->DrawText(text,(UINT)wcslen(text),r->format.Get(),rect,brush,D2D1_DRAW_TEXT_OPTIONS_CLIP);
    }
    return S_OK;
} CATCH_HR
