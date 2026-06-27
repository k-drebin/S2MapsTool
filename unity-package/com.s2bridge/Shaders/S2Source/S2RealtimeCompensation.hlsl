#ifndef S2_REALTIME_COMPENSATION_INCLUDED
#define S2_REALTIME_COMPENSATION_INCLUDED

float _S2RealtimeCompensation;
float _S2RealtimeMinGI;
float _S2RealtimeAlbedoGamma;
float _S2RealtimeAlbedoBoost;
float _S2RealtimeAOInfluence;
float _S2RealtimeEmission;

half S2_RealtimeAmount()
{
    return saturate((half)_S2RealtimeCompensation);
}

half3 S2_RealtimeCompensateBakedGI(half3 bakedGI)
{
    half amount = S2_RealtimeAmount();
    half minGI = max((half)_S2RealtimeMinGI, 0.0h);
    half3 shapedGI = max(bakedGI * 0.78h, half3(minGI, minGI, minGI));
    return lerp(bakedGI, shapedGI, amount);
}

half3 S2_RealtimeCompensateAlbedo(half3 albedo)
{
    half amount = S2_RealtimeAmount();
    half gamma = max((half)_S2RealtimeAlbedoGamma, 0.05h);
    half boost = max((half)_S2RealtimeAlbedoBoost, 0.0h);
    half3 lifted = saturate(pow(saturate(albedo), gamma) * boost);
    return lerp(albedo, lifted, amount);
}

half S2_RealtimeCompensateAO(half ao)
{
    half amount = S2_RealtimeAmount();
    half influence = saturate((half)_S2RealtimeAOInfluence);
    half softened = lerp(1.0h, saturate(ao), influence);
    return lerp(ao, softened, amount);
}

half3 S2_RealtimeCompensateEmission(half3 emission, half3 albedo)
{
    half amount = S2_RealtimeAmount();
    half fill = max((half)_S2RealtimeEmission, 0.0h);
    return emission + saturate(albedo) * fill * amount;
}

#endif
