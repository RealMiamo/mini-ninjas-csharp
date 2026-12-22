// The snow pile's own shader (Console/SnowPile.cs, Tpf/WorldDraw.cs). Built into snow.bin by
// "assets/3d models/snow pile/pack_for_overlay.py" (fxc, vs_2_0 + ps_2_0), never compiled on a player's PC.
float4 clipRow[4]  : register(c0);   // pile space -> the screen, one output each
float4 hostRow[3]  : register(c4);   // pile space -> the space of the ground piece it lies on (the fog is measured there)
float4 eyeHost     : register(c7);
float4 fogSettings : register(c8);   // x=Far, y=1/(Far-Near), z=Min, w=Max: the game's own vFogSettings

float4 ambient  : register(c0);      // rgb
float4 light    : register(c1);      // rgb
float4 lightDir : register(c2);      // pile space
float4 fogColor : register(c3);      // a = is there fog
sampler2D tex   : register(s0);

struct V { float4 pos : POSITION; float3 n : NORMAL; float2 uv : TEXCOORD0; };
struct P { float4 pos : POSITION; float2 uv : TEXCOORD0; float3 n : TEXCOORD1; float fog : TEXCOORD2; };

P vs(V i)
{
    P o;
    float4 p = float4(i.pos.xyz, 1);
    o.pos = float4(dot(p, clipRow[0]), dot(p, clipRow[1]), dot(p, clipRow[2]), dot(p, clipRow[3]));
    float3 h = float3(dot(p, hostRow[0]), dot(p, hostRow[1]), dot(p, hostRow[2]));
    o.fog = clamp(-length(h - eyeHost.xyz) * fogSettings.y + fogSettings.x, fogSettings.z, fogSettings.w);
    o.uv = i.uv;
    o.n = i.n;
    return o;
}

float4 ps(P i) : COLOR
{
    float3 n = normalize(i.n);
    float3 t = tex2D(tex, i.uv).rgb;
    // snow lets light through: it is never as dark on the far side as stone is
    float d = saturate(dot(n, lightDir.xyz) * 0.8 + 0.2);
    float3 c = t * (ambient.rgb * (0.85 + 0.15 * n.y) + light.rgb * d) * 2;
    // in full sun it would be one flat white: the brightest part is pressed together, so its shape stays to be seen
    c = min(c, 0.72 + (c - 0.72) * 0.35);
    c = lerp(c, fogColor.rgb, saturate(1 - i.fog) * fogColor.a);
    return float4(c, 1);
}
