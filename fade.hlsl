// Blurs the apps at the top and bottom of a list and lets them fade out, so none is cut off. Compiled when the app starts.
sampler2D Apps : register(s0);
float4 Area : register(c0); // width and height of the list, and how strong the blur is at the top and at the bottom (0 to 1)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float y = uv.y * Area.y;
    float depth = max(saturate(1 - y / 40) * Area.z, saturate(1 - (Area.y - y) / 64) * Area.w); // FadeTop and FadeBottom in cupid-picker.cs
    float4 sum = 0;
    [unroll] for (int i = 0; i < 24; i++)
    {
        float2 around = float2(cos(i * 2.4), sin(i * 2.4)) * 9 * depth * sqrt(i / 24.0);
        sum += tex2Dlod(Apps, float4(uv + around / Area.xy, 0, 0));
    }
    return sum / 24 * (1 - smoothstep(0.35, 1, depth));
}
