Shader "S2Source/cs2_water"
{
    // CS2 water — procedural Gerstner-ish wave normals + fresnel + fog/shallow
    // body color. Mirrors Adenex's parity model: in the UE pipeline, Adenex
    // assigns Datasmith's prebuilt M_Water as the parent material and passes
    // ZERO water-specific vmat parameters. M_Water animates because it bundles
    // its own normal textures and scroll math internally.
    //
    // We do the same here, but procedurally — two sin-based normal layers
    // generated in the fragment shader, no texture asset required. That way
    // the surface always animates the moment cs2_water is applied, with no
    // dependency on per-vmat texture wiring.
    //
    // The g_tNormal1/2 sampler slots are kept as OPTIONAL overrides for later
    // when we want true wave-detail textures from the source vmat.
    Properties
    {
        [Header(Body Color)]
        // Defaults tuned for a Mediterranean / Anubis canal — bright teal
        // shallows, deep cyan-blue fog. Earlier (0.05, 0.18, 0.20) read as
        // near-black under any lighting because the values were already at
        // diffuse-floor before PBR even applied.
        g_vWaterColor           ("Shallow Color (RGB)",     Color)            = (0.36, 0.65, 0.66, 1)
        g_vWaterFogColor        ("Fog / Deep Color  (RGB)", Color)            = (0.10, 0.30, 0.38, 1)
        g_flWaterFogDensity     ("Fog Density",             Range(0,4))       = 0.5
        // Constant emissive lift — keeps the water from rendering pitch-black
        // when the sun is occluded (e.g. canal in shadow). Reads as the
        // colour of the bounced light from the sand floor in CS2.
        g_flWaterMinBrightness  ("Min Brightness",          Range(0,1))       = 0.18

        [Header(Reflection)]
        // Higher F0 + slight roughness so the sky still reflects but the
        // water doesn't read as a perfect mirror that exposes the procedural
        // sky's lack of clouds.
        g_flWaterReflectivity   ("Reflectivity (F0)",       Range(0,1))       = 0.08
        g_flWaterRoughness      ("Roughness",               Range(0,1))       = 0.12
        g_flFresnelPower        ("Fresnel Power",           Range(0.5,8))     = 5.0

        [Header(Procedural Waves)]
        g_flWaveAmplitude       ("Wave Amplitude",          Range(0,1))       = 0.18
        g_flWaveFrequency       ("Wave Frequency",          Range(0.1,16))    = 4.0
        g_flWaveSpeed           ("Wave Speed",              Range(0,4))       = 0.6
        g_flWaveDirectionalBias ("Wave Directional Bias",   Range(-1,1))      = 0.6

        [Header(Override Textures)]
        g_tNormal1              ("Normal Layer 1  (optional)", 2D)            = "bump" {}
        g_tNormal2              ("Normal Layer 2  (optional)", 2D)            = "bump" {}
        g_flNormalTextureWeight ("Override Normal Weight",  Range(0,1))       = 0.0
        g_vNormal1Velocity      ("Override Layer 1 Scroll", Vector)           = (0.04, 0.02, 0, 0)
        g_vNormal2Velocity      ("Override Layer 2 Scroll", Vector)           = (-0.03, 0.05, 0, 0)
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "RenderPipeline"="UniversalPipeline" "IgnoreProjector"="True" }
        LOD 200

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Back

            HLSLPROGRAM
            #pragma vertex   WaterVert
            #pragma fragment WaterFrag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS _ADDITIONAL_LIGHTS_VERTEX
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            // URP 17 reflection-probe keywords are now runtime if-checks
            // gated by sentinel macros. Declare them so blending+box
            // projection actually fire. See feedback_urp17_reflection_probe_keywords.
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ REFLECTION_PROBE_ROTATION
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 g_tNormal1_ST;
                float4 g_tNormal2_ST;
                float4 g_vWaterColor;
                float4 g_vWaterFogColor;
                float  g_flWaterFogDensity;
                float  g_flWaterMinBrightness;
                float  g_flWaterReflectivity;
                float  g_flWaterRoughness;
                float  g_flFresnelPower;
                float  g_flWaveAmplitude;
                float  g_flWaveFrequency;
                float  g_flWaveSpeed;
                float  g_flWaveDirectionalBias;
                float4 g_vNormal1Velocity;
                float4 g_vNormal2Velocity;
                float  g_flNormalTextureWeight;
            CBUFFER_END

            TEXTURE2D(g_tNormal1); SAMPLER(sampler_g_tNormal1);
            TEXTURE2D(g_tNormal2); SAMPLER(sampler_g_tNormal2);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 tangentWS  : TEXCOORD2;
                float2 uv         : TEXCOORD3;
            };

            Varyings WaterVert(Attributes IN)
            {
                Varyings OUT;
                VertexPositionInputs vp = GetVertexPositionInputs(IN.positionOS.xyz);
                VertexNormalInputs   vn = GetVertexNormalInputs(IN.normalOS, IN.tangentOS);
                OUT.positionCS = vp.positionCS;
                OUT.positionWS = vp.positionWS;
                OUT.normalWS   = vn.normalWS;
                OUT.tangentWS  = float4(vn.tangentWS, IN.tangentOS.w * GetOddNegativeScale());
                OUT.uv         = IN.uv;
                return OUT;
            }

            // Procedural wave normal: two sin-based wave fronts moving in
            // skewed directions. Returns a tangent-space normal that's
            // continuous and ANIMATES from _Time alone — needs no texture.
            half3 ProceduralWaveNormal(float2 uv, float t)
            {
                // Two interfering wave directions; bias controls how much they
                // diverge (0 = same direction → boring, ±1 = perpendicular).
                float2 dir1 = normalize(float2(1.0, g_flWaveDirectionalBias));
                float2 dir2 = normalize(float2(-g_flWaveDirectionalBias, 1.0));

                float w1 = sin(dot(uv, dir1) * g_flWaveFrequency + t * g_flWaveSpeed);
                float w2 = sin(dot(uv, dir2) * g_flWaveFrequency * 1.3 + t * g_flWaveSpeed * 0.85);

                // Treat (w1, w2) as the X/Y derivatives of the height field.
                // Strong amplitude, capped Z so the result is a unit normal.
                float2 deriv = float2(w1, w2) * g_flWaveAmplitude;
                return normalize(half3(deriv.x, deriv.y, 1.0));
            }

            half4 WaterFrag(Varyings IN) : SV_Target
            {
                float t = _Time.y;

                // Procedural waves (always on, animates without textures).
                half3 normalTS = ProceduralWaveNormal(IN.uv, t);

                // Optional texture-driven detail mixed in via g_flNormalTextureWeight.
                if (g_flNormalTextureWeight > 0.001)
                {
                    float2 uv1 = IN.uv + t * g_vNormal1Velocity.xy;
                    float2 uv2 = IN.uv + t * g_vNormal2Velocity.xy;
                    half3 n1 = UnpackNormal(SAMPLE_TEXTURE2D(g_tNormal1, sampler_g_tNormal1, uv1));
                    half3 n2 = UnpackNormal(SAMPLE_TEXTURE2D(g_tNormal2, sampler_g_tNormal2, uv2));
                    half3 nTex = normalize(half3(n1.xy + n2.xy, n1.z * n2.z));
                    normalTS = normalize(lerp(normalTS, nTex, g_flNormalTextureWeight));
                }

                float sgn = IN.tangentWS.w;
                float3 bitangent = sgn * cross(IN.normalWS, IN.tangentWS.xyz);
                float3 normalWS  = normalize(TransformTangentToWorld(normalTS,
                    half3x3(IN.tangentWS.xyz, bitangent, IN.normalWS)));

                float3 viewDirWS = SafeNormalize(GetWorldSpaceViewDir(IN.positionWS));
                float NdotV   = saturate(dot(normalWS, viewDirWS));
                float fresnel = pow(1.0 - NdotV, g_flFresnelPower);

                half3 albedo = lerp(g_vWaterFogColor.rgb, g_vWaterColor.rgb, exp(-g_flWaterFogDensity));

                SurfaceData s = (SurfaceData)0;
                s.albedo     = albedo;
                s.metallic   = 0.0;
                s.smoothness = 1.0 - g_flWaterRoughness;
                s.specular   = float3(g_flWaterReflectivity, g_flWaterReflectivity, g_flWaterReflectivity);
                s.normalTS   = normalTS;
                // Alpha ramp 0.45 → 0.80 by view angle. Looking straight down
                // (fresnel ≈ 0) the water is 45% opaque so submerged props
                // read through; looking at a grazing angle (fresnel ≈ 1) it
                // climbs to 80% so the sky reflection still dominates.
                s.alpha      = lerp(0.45, 0.80, fresnel);

                InputData inputData = (InputData)0;
                inputData.positionWS = IN.positionWS;
                inputData.normalWS   = normalWS;
                inputData.viewDirectionWS = viewDirWS;
                inputData.shadowCoord     = TransformWorldToShadowCoord(IN.positionWS);
                inputData.bakedGI         = SampleSH(normalWS);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(IN.positionCS);

                half4 col = UniversalFragmentPBR(inputData, s);
                // Constant emission floor so the canal doesn't render pitch
                // black when occluded from the sun. Mixes the deep-fog colour
                // back in proportional to g_flWaterMinBrightness — reads as
                // bounced light from the sand floor.
                col.rgb = max(col.rgb, g_vWaterFogColor.rgb * g_flWaterMinBrightness * 3.0);
                col.a = s.alpha;
                return col;
            }
            ENDHLSL
        }
    }
    FallBack Off
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
