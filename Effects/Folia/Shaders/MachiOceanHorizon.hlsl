static const float OceanCurvature = 1.0 / 6371000.0;
static const float OceanDetailStart = 92.0;
static const float OceanDetailEnd = 148.0;

float OceanCurvedHeight(float2 horizontalPosition)
{
    return -.5 * OceanCurvature * dot(horizontalPosition, horizontalPosition);
}

float OceanDistanceBlend(float radius)
{
    return smoothstep(OceanDetailStart, OceanDetailEnd, radius);
}

// WindSea distributes each band's normal energy between resolved slopes and this variance.
float OceanWindSlopeVariance(float seaStrength)
{
    // Sum of .29 * (2*pi*amplitude / wavelength)^2 over the eight wind bands.
    return .05143329 * seaStrength * seaStrength;
}

float OceanRoughness(float windSlopeVariance, float rain)
{
    float base = .105 + .045 * saturate(rain);
    float alpha = base * base;
    return sqrt(sqrt(alpha * alpha + max(0, windSlopeVariance)));
}

float OceanWaveFootprint(float2 waveVector, float3 direction, float3 meanNormal, float pixelWidth)
{
    float3 gradient = float3(waveVector.x, 0, waveVector.y);
    // Differentiate the phase after projecting the ray cone onto the water.
    // Waves across the line of sight can still be resolved at grazing angles.
    float3 projected = gradient - meanNormal * (dot(gradient, -direction) / max(.0001, dot(meanNormal, -direction)));
    return pixelWidth * length(projected) / 6.2831853;
}

// A wave train has finite width. Cross waves travelling at the group velocity
// bend its crests. Propagate their derivatives through the footprint filter so
// the long grazing footprint does not erase every transverse detail.
float3 OceanTrain(float2 sea, float time, float4 band, float seed, float3 direction,
    float3 normal, float pixelWidth)
{
    float k = 6.2831853 / band.z;
    float omega = sqrt(4.9 * k);
    float2 along = band.xy * k;
    float2 across = float2(-along.y, along.x);
    float2 u = .26 * across + .17 * along;
    float2 v = .43 * across - .12 * along;
    float a = dot(sea, u) - .085 * omega * time + seed * 3.3;
    float b = dot(sea, v) + .06 * omega * time - seed * 1.7;
    float2 gradient = along + 2.2 * cos(a) * u + 1.1 * cos(b) * v;
    float footprint = OceanWaveFootprint(gradient, direction, normal, pixelWidth);
    float weight = 1 - smoothstep(.14, .47, footprint);
    float phase = dot(sea, along) - omega * time + seed + 2.2 * sin(a) + 1.1 * sin(b);
    float envelope = .8 + .24 * sin(a - .35 * b);
    float amplitude = band.w * envelope / k;
    float2 slope = amplitude * cos(phase) * gradient;
    float lost = .234 * band.w * band.w * (1 - weight*weight);
    return float3(slope * weight, lost);
}

// Directions, wavelength and steepness of the short waves below the mesh
// cutoff. Packets cross the prevailing wind rather than lining up with the hull.
static const float4 OceanRipples[] = {
    float4(-.735,  .678, .443, .049), float4(-.078, -.997, .368, .045),
    float4(-.982, -.189, .282, .044), float4(-.442, -.897, .253, .042),
    float4(-.965,  .262, .211, .039), float4(-.789, -.614, .173, .036),
    float4(-.392,  .920, .146, .033), float4(-.991,  .134, .118, .032),
    float4(-.661, -.750, .098, .030), float4( .206, -.979, .081, .028),
    float4(-.960, -.280, .062, .024), float4(-.279, -.960, .039, .021)
};

float3 OceanShortWaves(float2 sea, float time, float strength, float3 ray, float3 normal, float pixelWidth)
{
    float3 waves = 0;
    [loop] for (uint i = 0; i < 12; i++)
        waves += OceanTrain(sea, time, OceanRipples[i], i * 3.41 + .721, ray, normal, pixelWidth);
    return waves * float3(strength, strength, strength * strength);
}

float3 OceanFacingNormal(float3 n, float3 direction)
{
    // A crest facing away from the camera is masked by its neighbour. Give
    // the visible slope a continuous grazing limit, avoiding BRDF cutouts.
    float nv = -dot(n, direction);
    float visible = .5 * (nv + sqrt(nv * nv + .0004));
    return normalize(n + (nv - visible) * direction);
}

// The first four bands carry directional swell. The next eight are the
// offshore equivalents of the displacement shader's wind spectrum, with
// amplitudes normalized to the slope variance of an OceanTrain packet.
static const float4 OceanLongWaves[] = {
    float4(-.820, -.572, 31.0, .078), float4(-.965,  .262, 16.7, .066),
    float4(-.691,  .723, 20.6, .053), float4(-.271, -.963, 13.4, .034),
    float4(-.740, -.673, 8.10, .125), float4(-.957, -.290, 4.65, .156),
    float4(-.570, -.822, 2.68, .191), float4(-.982,  .189, 1.59, .193),
    float4(-.848, -.530, 1.04, .195), float4(-.480, -.877, .76, .166),
    float4(-.968, -.251,  .52, .148), float4(-.367, -.930, .36, .136)
};

float4 OceanDistanceWaves(float2 position, float3 direction, float distance, float pixelAngle,
    float time, float seaStrength, float speed)
{
    float3 mean = normalize(float3(OceanCurvature * position.x, 1, OceanCurvature * position.y));
    float2 sea = position + float2(speed * time, 0);
    float3 waves = 0;
    [loop] for (uint i = 0; i < 12; i++)
        waves += OceanTrain(sea, time, OceanLongWaves[i], i * 1.644 + .75,
            direction, mean, distance * pixelAngle);
    float3 normal = mean - float3(waves.x, 0, waves.y) * seaStrength;
    // Do not integrate resolved slopes a second time into the GGX lobe.
    return float4(OceanFacingNormal(normal, direction), waves.z * seaStrength * seaStrength);
}

// The local parabola matches the ocean's Earth-scale curvature without
// subtracting two squared planet radii near the tangent.
float OceanHorizonMargin(float3 eye, float3 ray)
{
    float height = eye.y - OceanCurvedHeight(eye.xz);
    float fall = -ray.y - OceanCurvature * dot(eye.xz, ray.xz);
    return fall - sqrt(2 * OceanCurvature * dot(ray.xz, ray.xz) * max(0, height));
}

bool IntersectDistantOcean(float3 eye, float3 ray, out float distance)
{
    distance = 0;
    float height = eye.y - OceanCurvedHeight(eye.xz);
    float fall = -ray.y - OceanCurvature * dot(eye.xz, ray.xz);
    float tangent = sqrt(2 * OceanCurvature * dot(ray.xz, ray.xz) * max(0, height));
    if (height <= 0 || fall <= 0 || fall < tangent) return false;
    float discriminant = (fall - tangent) * (fall + tangent);
    // Use the near root in rationalized form. It also works for a vertical ray.
    distance = 2 * height / (fall + sqrt(discriminant));
    return true;
}

float OceanAirTransmittance(float distance, float haze)
{
    // Light accumulates over the entire path through the marine boundary layer.
    // The clear marine air preset corresponds to about 8 km meteorological visibility.
    return exp(-distance * (.00048 + .0012 * haze));
}

float3 OceanAirRadiance(float3 horizon, float haze, float daylight)
{
    return horizon * lerp(1, 1.35 - .4 * daylight, smoothstep(.08, .42, haze));
}
