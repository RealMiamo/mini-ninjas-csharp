// The puff of snow a snowball leaves where it lands (puff.cpp). Built by build.cmd (fxc, vs_2_0 + ps_2_0) into two headers,
// never compiled on a player's PC.
//
// It is made of lumps that are solid where they are there at all: instead of fading, grains of them go missing, first at
// the edges and then everywhere. So it can be drawn in the middle of the game's frame, before what stands behind it.
float4 clipRow[4]  : register(c0);   // puff space (the world, from the middle of the puff) -> the screen
float4 eye         : register(c4);   // puff space
float4 fogSettings : register(c5);   // x=Far, y=1/(Far-Near), z=Min, w=Max: the game's own vFogSettings

float4 ambient  : register(c0);
float4 light    : register(c1);
float4 lightDir : register(c2);
float4 fogColor : register(c3);      // a = is there fog
sampler2D grain : register(s0);

struct V { float4 pos : POSITION; float3 n : NORMAL; float4 t : TEXCOORD0; };       // t: where in the grain, how much is gone, how soft the edge is
struct P { float4 pos : POSITION; float4 t : TEXCOORD0; float3 n : TEXCOORD1; float3 toEye : TEXCOORD2; float fog : TEXCOORD3; };

P vs(V i)
{
    P o;
    float4 p = float4(i.pos.xyz, 1);
    o.pos = float4(dot(p, clipRow[0]), dot(p, clipRow[1]), dot(p, clipRow[2]), dot(p, clipRow[3]));
    o.toEye = eye.xyz - p.xyz;
    o.fog = clamp(-length(o.toEye) * fogSettings.y + fogSettings.x, fogSettings.z, fogSettings.w);
    o.t = i.t;
    o.n = i.n;
    return o;
}

float4 ps(P i) : COLOR
{
    float3 n = normalize(i.n);
    float k = tex2D(grain, i.t.xy).r;
    float edge = 1 - saturate(dot(n, normalize(i.toEye)));
    clip(k - i.t.z - edge * edge * i.t.w);
    // as the game's shaders light the snowball (Standard20.fx AmbientHQ_MPS_PS20, with the light WorldDraw.SnowLight makes):
    // the same light, the same white (its picture: 0.96), nothing else (12-21: "the hit fx dooesent quite line up with the
    // lighting of the snowball between levels")
    float3 c = 0.96 * (0.92 + 0.12 * k) * (ambient.rgb + light.rgb * saturate(dot(n, lightDir.xyz))) * 2;
    c = lerp(c, fogColor.rgb, saturate(1 - i.fog) * fogColor.a);
    return float4(c, 1);
}
