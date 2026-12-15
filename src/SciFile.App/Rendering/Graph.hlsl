// 点、按端点索引的可见边和移动点。覆盖率按物理像素计算。
Buffer<float4> nodes : register(t0);
Buffer<float4> links : register(t1);
Buffer<float4> moving : register(t2);
Buffer<float4> weights : register(t3); // x 为节点及直邻权重，y 为悬停中心权重
cbuffer Frame : register(b0)
{
    float4 viewport; // 像素宽高、DPI 比例、缩放
    float4 camera;   // 平移 DIP、箭头渐显、边图元数
    float4 ordinary;
    float4 source;
    float4 background;
    float4 hover; // 总权重、其余节点与边的目标透明度
};
struct Vertex
{
    float4 position : SV_POSITION;
    float2 local : TEXCOORD0;
    nointerpolation float3 style : TEXCOORD1;
    nointerpolation float4 color : COLOR0;
};
float4 getNode(uint index)
{
    float4 p = nodes[index];
    [branch] if (p.z < 0) p = moving[(uint)(-p.z - 1)];
    p.xy = (p.xy * viewport.w + camera.xy) * viewport.z;
    p.z *= viewport.w * viewport.z;
    return p;
}
float2 curve(float2 a, float2 b, float2 offset, float t)
{
    return lerp(a, b, t) + 2 * offset * t * (1 - t);
}
Vertex vsMain(uint vertex : SV_VertexID)
{
    uint i = vertex / 6, corner = vertex % 6;
    float2 uv = float2(corner == 1 || corner == 3 || corner == 4, corner == 2 || corner >= 4);
    float2 xy;
    Vertex o;
    if (i < (uint)camera.w)
    {
        float4 edge = links[i];
        float4 a = getNode((uint)edge.x), b = getNode((uint)edge.y);
        float2 v = b.xy - a.xy;
        float len = max(0.0001, length(v));
        float2 axis = v / len;
        float2 normal = float2(-axis.y, axis.x);
        float2 start = a.xy + axis * a.z, end = b.xy - axis * b.z;
        uint segment = (uint)edge.w >> 1;
        bool directed = ((uint)edge.w & 1) != 0;
        if (edge.z != 0)
        {
            float2 original = start, offset = normal * edge.z * viewport.z;
            start = curve(original, end, offset, segment / 8.0);
            end = curve(original, end, offset, (segment + 1) / 8.0);
            axis = (end - start) / max(0.0001, length(end - start));
            normal = float2(-axis.y, axis.x);
        }
        float d = length(end - start);
        float arrow = directed && (edge.z == 0 || segment == 7) ? min(d, 7 * viewport.z * camera.z) : 0;
        // 线宽与软件画布一致，保持一个物理像素，边缘按覆盖度混合。
        float halfWidth = 0.5;
        o.local = float2(uv.x * d, (uv.y * 2 - 1) * (max(halfWidth, arrow * 0.45) + 0.5));
        xy = start + axis * o.local.x + normal * o.local.y;
        o.style = float3(d, halfWidth, arrow);
        o.color = directed ? source : ordinary;
        if (hover.x > 0)
        {
            float direct = weights[(uint)edge.x].y + weights[(uint)edge.y].y;
            o.color.a *= lerp(1, hover.z, saturate(hover.x - direct));
        }
        if (len <= a.z + b.z) o.color.a = 0;
    }
    else
    {
        // While dragging, hover.y encodes -(root slot + 1). Exchange the
        // two draw slots only. Endpoint indices and buffer order stay stable.
        uint slot = i - (uint)camera.w;
        if (hover.y < 0)
        {
            uint last = (uint)hover.w - 1, root = (uint)(-hover.y - 1);
            slot = slot == last ? root : slot == root ? last : slot;
        }
        float4 p = getNode(slot);
        uint rgb = (uint)p.w;
        o.local = (uv * 2 - 1) * (p.z + 1);
        xy = p.xy + o.local;
        o.style = float3(-1, p.z, 0);
        o.color = float4(float3(rgb >> 16, (rgb >> 8) & 255, rgb & 255) / 255.0, 1);
        if (hover.x > 0)
            o.color.a = lerp(1, hover.y < 0 ? .20 : hover.y, saturate(hover.x - weights[slot].x));
    }
    o.position = float4(xy / viewport.xy * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
float4 psMain(Vertex input) : SV_TARGET
{
    float4 color = input.color;
    if (input.style.x < 0)
    {
        float r = input.style.y;
        color.a *= saturate(max(0.42, r) + 0.5 - length(input.local)) * saturate(max(0.28, r * 2));
    }
    else
    {
        float toTip = input.style.x - input.local.x;
        float width = max(input.style.y, toTip < input.style.z ? toTip * 0.45 : 0);
        color.a *= saturate(width + 0.5 - abs(input.local.y));
        // 同一像素上千条重叠边也只铺一层，避免枢纽周围堆成白块。
        clip(color.a - 0.01);
        color = lerp(background, float4(color.rgb, 1), color.a);
    }
    return color;
}
