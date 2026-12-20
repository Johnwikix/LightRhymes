// Two BC7 slices per material. The first stores sRGB reflectance and AO,
// the second stores OpenGL normal XY, perceptual roughness and metalness.
Texture2DArray<float4> ScannedSurfaces : register(t9);
Texture2DArray<float4> ScannedProps : register(t10);
SamplerState MaterialWrap : register(s1);

// Count the used pairs before this material in the source array.
// RoadAggregate is always pair zero in arrays containing asphalt.
uint MaterialSlice(uint layers, uint index)
{
    return 2 * countbits(layers & ((1u << index) - 1));
}

float3 MaterialLinear(float3 srgb)
{
    return srgb * (srgb * (srgb * .305306 + .682171) + .012523);
}

// Explicit ray-cone footprint in the object chart. The long axis follows
// the grazing ray. Isotropic mip selection loses the grit across the lane.
void MapGradients(float3 d, float3 n, float3 gradU, float3 gradV, float pixelWidth,
                  out float2 dx, out float2 dy)
{
    float3 minor = cross(d, n);
    float magnitude = dot(minor, minor);
    minor = magnitude > 1e-7 ? minor * rsqrt(magnitude)
        : normalize(cross(abs(n.y) < .99 ? float3(0,1,0) : float3(1,0,0), n));
    float3 major = cross(n, minor) / max(.045, abs(dot(d, n)));
    dx = pixelWidth * float2(dot(gradU, minor), dot(gradV, minor));
    dy = pixelWidth * float2(dot(gradU, major), dot(gradV, major));
}

void MaterialRelief(inout Surface s, float3 offset, SceneInstance instance)
{
    // Both normals use the same local sample, including on a moving ship.
    float3 current = mul(float4(offset, 0), instance.current).xyz;
    float3 previous = mul(float4(offset, 0), instance.previous).xyz;
    s.n = normalize(s.n + current - s.n * dot(current, s.n));
    s.previousNormal = normalize(s.previousNormal + previous - s.previousNormal * dot(previous, s.previousNormal));
}

void ApplyPropMaterial(inout Surface s, float4 base, float4 detail)
{
    s.base = MaterialLinear(base.rgb) * lerp(.68, 1, base.a);
    s.metal = saturate((detail.w - .03) / .94);
    s.roughness = clamp(detail.z, .08, .96);
}

void PropSurface(inout Surface s, Vertex a, Vertex b, Vertex c, float2 uv, float3 ray,
                 float3 face, float orientation, SceneInstance instance)
{
    float3 e1 = b.positionMaterial.xyz - a.positionMaterial.xyz;
    float3 e2 = c.positionMaterial.xyz - a.positionMaterial.xyz;
    float2 q1 = float2(b.normalU.w - a.normalU.w, b.v.x - a.v.x);
    float2 q2 = float2(c.normalU.w - a.normalU.w, c.v.x - a.v.x);
    float area = max(length(face), 1e-14);
    float3 n = face / area;
    float3 r1 = cross(e2, n) / area;
    float3 r2 = cross(n, e1) / area;
    float3 gradU = q1.x * r1 + q2.x * r2;
    float3 gradV = q1.y * r1 + q2.y * r2;
    float2 dx, dy;
    MapGradients(mul((float3x3)instance.current, normalize(ray)), n, gradU, gradV,
        WorldPixelWidth(s.p), dx, dy);
    uint layer = MaterialSlice(PropLayers, s.material - 24);
    float4 base = ScannedProps.SampleGrad(MaterialWrap, float3(uv, layer), dx, dy);
    float4 detail = ScannedProps.SampleGrad(MaterialWrap, float3(uv, layer + 1), dx, dy);
    ApplyPropMaterial(s, base, detail);

    float determinant = q1.x * q2.y - q1.y * q2.x;
    if (abs(determinant) > 1e-12)
    {
        float handedness = sign(determinant);
        float3 t = normalize(e1 * q2.y - e2 * q1.y) * handedness;
        // glTF V increases down the map; the normal map's green channel is up.
        float3 bAxis = -cross(n, t) * handedness;
        float2 xy = detail.xy * 2 - 1;
        float strength = orientation / sqrt(max(.25, 1 - dot(xy, xy)));
        MaterialRelief(s, (t * xy.x + bAxis * xy.y) * strength, instance);
    }
}

// Project weathered sheet metal in the actor's rest pose, blending
// the three projections at rolled edges.
void SampleFinish(float3 position, float3 ray, float3 normal, float footprint, float3 u, float3 v,
    float weight, bool oxide, inout float3 slope, inout float3 response)
{
    if (weight < .001) return;
    float metres = oxide ? 1.25 : 1;
    float2 uv = float2(dot(position, u), -dot(position, v)) / metres;
    float2 dx, dy;
    MapGradients(ray, normal, u / metres, -v / metres, footprint, dx, dy);
    uint layer = MaterialSlice(SurfaceLayers, oxide ? 7 : 6);
    float4 albedo = ScannedSurfaces.SampleGrad(MaterialWrap, float3(uv, layer), dx, dy);
    float4 detail = ScannedSurfaces.SampleGrad(MaterialWrap, float3(uv, layer + 1), dx, dy);
    float grey = dot(MaterialLinear(albedo.rgb), float3(.2126,.7152,.0722));
    float2 xy = detail.xy * 2 - 1;
    slope += weight * (u * xy.x + v * xy.y) / sqrt(max(.25, 1 - dot(xy, xy)));
    response += weight * float3(grey / (oxide ? .0691 : .0660), detail.z, albedo.a);
}

// Sprayed lacquer and bright trim have continuous highlights. A plate scan
// would stamp its drilled holes and corrosion onto every door and fender.
void SprayedFinish(inout Surface s, float3 position, float3 weight, float footprint, float orientation,
                   float deposit, float exposure, SceneInstance instance)
{
    bool lacquer = s.material == 13;
    float soil = saturate(deposit * (lacquer ? .23 : .085));
    float3 sediment = OceanParams.z > 0 ? float3(.14, .18, .19) : float3(.11, .074, .046);
    s.base = lerp(s.base, sediment, soil);
    s.metal *= 1 - soil;
    float mottling = PuddleNoise(position.xz * 9.2 + float2(7.24, -4.17) * position.y) - .5;
    s.roughness = clamp(s.roughness + .043 * mottling + .26 * soil, .064, .89);
    if (!lacquer) return;

    // Centimetre-scale variation in the sprayed clear layer. Fold the
    // unresolved millimetre-scale orange peel into the width of the lobe.
    float resolved = 1 - smoothstep(.0013, .0055, footprint);
    s.coatRoughness = clamp(.086 + .022 * exposure + .023 * mottling +
        .018 * (1 - resolved) + .34 * soil, .071, .29);
    float3 p = position * 154;
    float3 ripples = float3(PuddleNoise(p.yz), PuddleNoise(p.zx), PuddleNoise(p.xy)) - .5;
    MaterialRelief(s, ripples * (1 - weight) * (.009 * resolved * orientation), instance);
}

void WeatherFinish(inout Surface s, float3 incident, float3 position, float3 localNormal,
    float3 face, float orientation, SceneInstance instance)
{
    bool clearCoat = s.material == 13;
    bool castMetal = s.material == 15;
    bool oxide = !clearCoat && (castMetal || s.metal > .39) && s.roughness >= .36;
    bool polished = s.metal > .55 && s.roughness < .27;
    // Generic matte colours include paper, leaves, fabric and seating.
    bool matte = s.material == 0 && s.metal < .10 && s.roughness >= .53;
    if (matte)
    {
        float grain = PuddleNoise(position.xz * 5.8 + float2(.91,-1.83) * position.y) - .5;
        s.roughness = clamp(s.roughness + .11 * grain, .36, 1);
        s.base *= 1 + .085 * grain;
        return;
    }
    float3 weight = localNormal * localNormal;
    weight *= weight;
    weight /= max(.001, dot(weight, 1.0.xxx));
    float footprint = WorldPixelWidth(s.p);
    // Dried runoff follows gravity. The last few decimetres take extra road
    // spray, or a salt line on the hull just above the loaded waterline.
    float height = position.y;
    float side = 1 - weight.y;
    float2 horizontal = position.xz;
    float exposure = PuddleNoise(horizontal * 1.39 + height * .16);
    float rainline = PuddleNoise(horizontal * 18 + float2(.28, .39) * height);
    float streak = smoothstep(.56, .98, rainline) * smoothstep(.26, .84, exposure);
    streak *= side * (1 - smoothstep(.023, .085, footprint));
    float dirt = PuddleNoise(horizontal * 5 + float2(.75, -.44) * height);
    float road = 1 - smoothstep(.08, .32 + .38 * dirt, height);
    if (OceanParams.z > 0)
        road = 1 - smoothstep(.10, .39 + .27 * dirt, abs(height - .20));
    float deposit = side * road * (.34 + .66 * dirt) + streak * .67;
    if (clearCoat || polished)
    {
        SprayedFinish(s, position, weight, footprint, orientation, deposit, exposure, instance);
        return;
    }
    float3 ray = mul((float3x3)instance.current, normalize(incident));
    float3 slope = 0, sample = 0;
    float3 x = float3(1,0,0), y = float3(0,1,0), z = float3(0,0,1);
    SampleFinish(position, ray, face, footprint, z, y, weight.x, oxide, slope, sample);
    SampleFinish(position, ray, face, footprint, x, z, weight.y, oxide, slope, sample);
    SampleFinish(position, ray, face, footprint, x, y, weight.z, oxide, slope, sample);

    float grain = clamp(sample.x, .24, 2.3) - 1;
    float finish = castMetal ? .25 : oxide ? .23 : .32;
    float3 pigment = s.base * (1 + grain * finish) * lerp(1, sample.z, .26);
    float3 dust = OceanParams.z > 0 ? float3(.14,.18,.19) : float3(.11,.074,.046);
    float soil = min(.43, deposit * .38);
    s.base = saturate(lerp(pigment, dust, soil));
    s.metal *= 1 - soil;
    float change = sample.y - (oxide ? .855 : .50);
    s.roughness = clamp(s.roughness + .58 * change + .23 * soil, .058, .97);
    float relief = castMetal ? .24 : oxide ? .19 : .17;
    MaterialRelief(s, slope * (orientation * relief), instance);
}

// Randomly orient neighbouring asphalt samples on a triangular lattice.
// Blending three corners keeps the seams continuous as the camera moves.
// Rotate the footprint into each chart and the normal slopes back out.
void RoadAggregate(float2 uv, float2 dx, float2 dy, out float4 base, out float4 detail)
{
    float2 lattice = float2(uv.x - .57735027 * uv.y, 1.15470054 * uv.y) * 1.35;
    float2 cell = floor(lattice);
    float2 f = frac(lattice);
    float side = f.x + f.y > 1 ? -1 : 1;
    if (side < 0)
    {
        cell += 1;
        f = 1 - f;
    }
    float3 bary = float3(max(0, 1 - f.x - f.y), f);
    float3 w = bary * bary * bary;
    w /= dot(w,1.0.xxx);
    base = 0;
    detail = 0;
    [unroll] for (int i = 0; i < 3; i++)
    {
        float2 id = cell + (i == 1 ? float2(side,0) : i == 2 ? float2(0,side) : 0);
        float2 offset = float2(PuddleHash(id + 37), PuddleHash(id - 19));
        float c, s;
        sincos(6.2831853 * PuddleHash(id), s, c);
        float2x2 axis = float2x2(c,-s,s,c);
        float2 coord = mul(axis, uv) + offset;
        float2 gx = mul(axis, dx), gy = mul(axis, dy);
        float4 aggregate = ScannedSurfaces.SampleGrad(MaterialWrap, float3(coord,0), gx, gy);
        float4 maps = ScannedSurfaces.SampleGrad(MaterialWrap, float3(coord,1), gx, gy);
        // Normal map green points opposite the V coordinate.
        maps.xy = mul(axis, maps.xy - .5) + .5;
        base += w[i] * aggregate;
        detail += w[i] * maps;
    }
}

// The building palettes are authored in linear light. Preserve their mean,
// letting the scans supply the local reflectance, wear and relief in metres.
// Index order and physical coverage match Build/FoliaMachi/bake_materials.py.
void SurfaceTexture(inout Surface s, float3 incident, float3 pointOnMesh, float3 faceOnMesh, SceneInstance instance)
{
    bool asphalt = TownRoad(s.material) || s.material == StreetAsphaltMaterial;
    bool pavement = s.material == 15 && abs(s.face.y) > .86;
    bool boards = s.material == 14 && OceanParams.z > 0;
    bool masonry = s.material == 14 && !boards;
    bool concrete = s.material == 9;
    uint tile = asphalt ? 0 : pavement ? 1 : masonry ? 2 : s.material == 15 ? 3 : boards ? 4 : 5;
    float metres = tile == 0 ? 3 : concrete ? 2.23 : tile == 1 || tile == 4 ? 1.8 : tile == 2 ? 1 : 2;
    float mean = tile == 0 ? .114 : tile == 1 ? .213 : tile == 2 ? .112 :
                 tile == 3 ? .172 : tile == 4 ? .061 : .095;

    float3 n = normalize(faceOnMesh);
    float3 a = abs(n);
    float3 u = a.x > max(a.y, a.z) ? float3(0,0,1) : float3(1,0,0);
    float3 v = a.y >= max(a.x, a.z) ? float3(0,0,1) : float3(0,1,0);
    float2 position = float2(dot(pointOnMesh, u), -dot(pointOnMesh, v));
    float2 dx, dy;
    MapGradients(mul((float3x3)instance.current, normalize(incident)), n, u / metres, -v / metres,
        WorldPixelWidth(s.p), dx, dy);
    float4 base, detail;
    if (asphalt)
        RoadAggregate(position / metres, dx, dy, base, detail);
    else
    {
        uint layer = MaterialSlice(SurfaceLayers, tile);
        base = ScannedSurfaces.SampleGrad(MaterialWrap, float3(position / metres, layer), dx, dy);
        detail = ScannedSurfaces.SampleGrad(MaterialWrap, float3(position / metres, layer + 1), dx, dy);
    }
    // A 2.23 m aggregate scan resolves the hairline fractures. The second
    // survey covers 5 m of spalled cement. Offset the two surveys and
    // combine their slopes so the wear crosses small tile boundaries.
    float2 xy = detail.xy * 2 - 1;
    float3 substrate = MaterialLinear(base.rgb);
    float value = dot(substrate, float3(.2126,.7152,.0722));
    float gain = clamp(value / mean, .14, 3.2) * lerp(.74, 1, base.a);
    float roughness = lerp(s.roughness, detail.z, .54);
    if (concrete)
    {
        float2 survey = position * .2 + float2(.71, .37);
        uint repairLayer = MaterialSlice(SurfaceLayers, 8);
        float4 patch = ScannedSurfaces.SampleGrad(MaterialWrap, float3(survey, repairLayer), dx * (metres * .2), dy * (metres * .2));
        float4 film = ScannedSurfaces.SampleGrad(MaterialWrap, float3(survey, repairLayer + 1), dx * (metres * .2), dy * (metres * .2));
        float3 cement = MaterialLinear(patch.rgb);
        float repair = dot(cement, float3(.2126,.7152,.0722));
        float stain = smoothstep(.27,.81,PuddleNoise(position * float2(.51,.28)));
        float wear = lerp(.51, .98, stain);
        float contrast = clamp(repair * (1 / .061), .42, 1.87);
        // Keep the scene's aggregate colour in the binder. Newly exposed
        // chips are more neutral and slightly warmer than the damp cement.
        float grey = dot(s.base, float3(.2126,.7152,.0722));
        s.base = lerp(s.base, grey * float3(1.07,1,.91), .42 + .28 * stain);
        s.base *= lerp(1,gain,1.04) * lerp(1, contrast, wear) * lerp(.65,1,patch.a);
        s.base *= lerp(.79,1.13,stain);
        xy += (film.xy * 2 - 1) * wear;
        roughness = lerp(roughness, film.z, .36) + .18 * (contrast - 1) - .11 * (1 - stain);
    }
    else
        s.base *= lerp(1, gain, asphalt ? .92 : boards ? .61 : .80);

    if (GroundMaterial(s.material))
    {
        // Weathering breaks the sheen on the dry binder. The actual layer
        // of rainwater is evaluated separately, with its own Fresnel lobe.
        float wear = PuddleNoise(position * float2(.26,.41) + 1.27);
        roughness = lerp(roughness, asphalt ? .38 : .46, .18 + .26 * wear);
        s.base *= .85 + .20 * wear;
        if (s.material == RoadPaintMaterial)
        {
            // Aggregate protrudes through the thinner, scuffed paint. Let
            // the same cracks and water continue through the lane stripe.
            float chip = smoothstep(.43, .77, PuddleNoise(position * float2(9, 15)));
            float coverage = smoothstep(.25, .88, gain + .24 - .37 * chip);
            s.base = lerp(substrate * .45, s.base, coverage * (.76 + .19 * wear));
            roughness = lerp(roughness, .43, .65 * coverage);
        }
        else if (asphalt) s.base = lerp(s.base, substrate * .57, .32);
    }
    else if (!boards)
    {
        float splash = 1 - smoothstep(.05, .44 + .23 * PuddleNoise(position * .81), pointOnMesh.y);
        s.base *= 1 - splash * (.17 + .19 * SkyWetness.w);
    }
    s.base = saturate(s.base);
    s.roughness = clamp(roughness, .065, .96);
    float strength = asphalt ? .66 : boards ? .52 : concrete ? .94 : .78;
    float3 slope = (u * xy.x + v * xy.y) * strength / sqrt(max(.25, 1 - dot(xy, xy)));
    MaterialRelief(s, slope, instance);
}
