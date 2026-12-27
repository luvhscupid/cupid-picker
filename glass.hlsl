// Draws the glass panel, its rim and its shadow. Compiled when the app starts.
sampler2D Behind : register(s1); // still picture of the screen behind the window
float4 Panel : register(c0);     // left, top, right, bottom
float4 Tint : register(c1);      // rgb, and 1 in w for light glass
float4 Size : register(c2);      // window width and height; how strong the tint is at the rim, and behind text

float Edge(float2 p) // distance to the rounded panel, negative inside
{
    float2 half2 = (Panel.zw - Panel.xy) / 2;
    float r = min(30, min(half2.x, half2.y));
    float2 q = abs(p - (Panel.xy + Panel.zw) / 2) - half2 + r;
    return length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
}

float3 Blurred(float2 p)
{
    float3 sum = tex2Dlod(Behind, float4(p / Size.xy, 0, 0)).rgb;
    [unroll] for (int i = 1; i < 9; i++)
    {
        float2 around = float2(cos(i * 2.4), sin(i * 2.4)) * 3.1 * sqrt(i / 8.0);
        sum += tex2Dlod(Behind, float4((p + around) / Size.xy, 0, 0)).rgb;
    }
    return sum / 9;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = uv * Size.xy;
    float d = Edge(p);
    float2 n = float2(Edge(p + float2(1, 0)) - Edge(p - float2(1, 0)), Edge(p + float2(0, 1)) - Edge(p - float2(0, 1)));
    n /= max(length(n), 0.001);

    // The rim bends what is behind, red less and blue more, like thick glass.
    float inside = saturate(-d / 30);
    float2 bend = n * pow(1 - inside, 2.4) * 62;
    float3 glass = float3(Blurred(p - bend * 0.86).r, Blurred(p - bend).g, Blurred(p - bend * 1.14).b);
    glass = lerp(dot(glass, float3(0.299, 0.587, 0.114)), glass, 1.35);
    glass = lerp(saturate(glass), Tint.rgb, lerp(Size.z, Size.w, smoothstep(0, 1, inside))); // darker behind text

    float towardLight = saturate(dot(n, float2(-0.6, -0.8)));
    glass += smoothstep(2.2, 0.4, -d) * (0.14 + 0.5 * towardLight);

    float there = saturate((Panel.w - Panel.y) / 4);
    float cover = saturate(0.5 - d) * there;
    float shadow = 0.34 * smoothstep(20, -20, Edge(p - float2(0, 12))) * there;
    return float4(saturate(glass) * cover, cover + shadow * (1 - cover));
}
