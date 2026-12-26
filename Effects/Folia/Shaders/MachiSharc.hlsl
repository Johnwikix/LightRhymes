// This software contains source code provided by NVIDIA Corporation.
#define SHARC_ENABLE_CACHE_RESAMPLING 0
#define SHARC_ENABLE_RESPONSIVE_LIGHTING 0
#define SHARC_SEPARATE_EMISSIVE 1
#define SHARC_MATERIAL_DEMODULATION 1
#include "SharcCommon.h"

RWStructuredBuffer<HashGridKey> GridKeys : register(u40);
RWStructuredBuffer<SharcAccumulationData> GridAccumulation : register(u41);
RWStructuredBuffer<SharcPackedData> GridResolved : register(u42);

SharcParameters MachiGrid()
{
    SharcParameters grid;
    grid.hashGridParameters.cameraPosition = RayBasis[3].xyz;
    grid.hashGridParameters.logarithmBase = 2;
    grid.hashGridParameters.sceneScale = 80;
    grid.hashGridParameters.levelBias = 0;
    grid.hashGridData.capacity = SharcCapacity;
    grid.hashGridData.hashEntriesBuffer = GridKeys;
    grid.radianceScale = 1000;
    grid.accumulationBuffer = GridAccumulation;
    grid.resolvedBuffer = GridResolved;
    return grid;
}

SharcHitData GridSurface(Surface s, float3 emission)
{
    SharcHitData hit = (SharcHitData)0;
    hit.positionWorld = s.p;
    hit.normalWorld = s.face;
    hit.emissive = emission;
    hit.materialDemodulation = max(.04, s.base);
    return hit;
}
