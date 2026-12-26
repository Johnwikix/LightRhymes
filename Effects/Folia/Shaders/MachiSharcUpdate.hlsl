// Reset on a history cut, including scene replacement. All three buffers are shared in queue order.
[numthreads(64, 1, 1)]
void ClearSharc(uint index : SV_DispatchThreadID)
{
    if (index >= SharcCapacity) return;
    GridKeys[index] = 0;
    GridAccumulation[index] = (SharcAccumulationData)0;
    GridResolved[index] = (SharcPackedData)0;
}

[numthreads(8, 8, 1)]
void UpdateSharc(uint2 cell : SV_DispatchThreadID)
{
    uint2 corner = cell * SharcCellSize;
    if (any(corner >= (uint2)SizeJitter.xy)) return;
    uint3 path = uint3(cell, (uint)SunDirectionFrame.w + 1234);
    uint2 extent = min(SharcCellSize, (uint2)SizeJitter.xy - corner);
    path.xy = corner + min(extent - 1, (uint2)(extent * PathSample(path, 517, 1).xy));

    float3 origin, direction;
    float limit;
    CameraRay(path.xy, origin, direction, limit);
    SharcParameters grid = MachiGrid();
    SharcState state;
    SharcInit(state);
    float pdf = 0;
    // Keep updates bounded even for the 32-bounce path tracer. The final ray can still see emission.
    uint boundary = min(4u, MaxBounces);
    [loop] for (uint step = 0; step <= boundary; step++)
    {
        uint vertex = 512 + step;
        Hit hit = Trace(origin, direction, limit);
        if (hit.primitive == 0xffffffff)
        {
            float3 sky = ReflectedEnvironment(origin, direction, 0);
            if (pdf == 0) sky += CelestialDisk(direction);
            SharcUpdateMiss(grid, state, sky);
            break;
        }
        Surface s = Evaluate(hit, origin);
        float3 emission = s.emission;
        if (any(emission > 0) && pdf > 0)
        {
            float emitterPdf = EmissionPdf(hit) * hit.t * hit.t / max(1e-6, abs(dot(s.face, direction)));
            emission *= PowerHeuristic(pdf, emitterPdf);
        }
        if (step == boundary)
        {
            SharcUpdateMiss(grid, state, emission);
            break;
        }

        float3 d = 0, r = 0, sunD = 0, sunR = 0, unused, momentD, momentS;
        if (!IsOpticalMaterial(s.material))
        {
            DirectEmitters(s, -direction, PathSample(path, vertex, 3), false, 0, false, d, r, unused, 1, false);
            DirectCelestialLighting(s, -direction, PathSample(path, vertex, 4).xy, false, 1, 1,
                sunD, sunR, momentD, momentS);
        }
        if (!SharcUpdateHit(grid, state, GridSurface(s, emission), d + r + sunD + sunR, PathSample(path, vertex, 6).x)) break;
        float3 weight = 1;
        if (!Scatter(s, PathSample(path, vertex, 1), direction, weight, pdf)) break;
        SharcSetThroughput(state, weight);
        origin = Offset(s, direction);
        limit = SunRadianceFar.w;
    }
}

[numthreads(64, 1, 1)]
void ResolveSharc(uint index : SV_DispatchThreadID)
{
    if (index >= SharcCapacity) return;
    SharcResolveParameters parameters;
    parameters.cameraPositionPrev = SharcPreviousEye;
    parameters.accumulationFrameNum = 32;
    parameters.responsiveFrameNum = 4;
    parameters.staleFrameNumMax = 32;
    parameters.frameIndex = (uint)SunDirectionFrame.w;
    SharcResolveEntry(index, MachiGrid(), parameters);
}
