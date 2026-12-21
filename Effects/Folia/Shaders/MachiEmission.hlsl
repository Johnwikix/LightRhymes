// Both path tracing and precipitation evaluate the same light animations.
static const uint NeonBandMask = 3;
static const uint NeonCoreFlag = 4;
static const float CruiseBuoyLampFixture = -1.25;
static const uint CruiseWindowMaterial = 19;
static const uint SpectrumDisplayMaterial = 20;
static const uint KowloonWindowMaterial = 21;

float3 TidegateLightEmission(float4 lampColor, float2 bandMeter, out float core)
{
    // Meter and band are discrete per triangle. Unbound lamps use band -1.
    uint meter = (uint)bandMeter.y;
    float3 color = lampColor.rgb;
    float gain = lampColor.w * Lighting.z;
    core = 0;
    if (meter == 0) return color * (.72 * gain);

    float fill, shift;
    bool blade = meter == 33 || meter == 34;
    if (meter <= 5 || blade)
    {
        uint band = (uint)clamp(bandMeter.x, 0, 18);
        float height = Spectrum[band / 4][band % 4];
        fill = saturate(blade ? height * .2 : height - (meter - 1));
        shift = meter == 33 ? CruiseNeonColorShift.x :
            meter == 34 ? CruiseNeonColorShift.z : CruiseNeonColorShift.y;
    }
    else if (meter <= 25)
    {
        uint cell = meter - 6;
        fill = saturate(CruiseEndSpectrum[cell / 5] - (cell % 5));
        shift = CruiseNeonColorShift.w;
    }
    else
    {
        fill = saturate(7 * KowloonWindowLoudness - (meter - 26));
        shift = 0;
    }

    // Cross between warm and cold at equal luminance so a transient
    // changes hue without looking like a change of meter height.
    float3 tint = color.g > color.r ? float3(1, .32, .72) : float3(.24, .78, 1);
    const float3 luma = float3(.2126, .7152, .0722);
    tint *= dot(color, luma) / dot(tint, luma);
    float3 pulse = lerp(color, tint, saturate(shift * 1.6));
    float level = fill * Spectrum[4].w;
    if (NeonPeakEnabled != 0)
        core = level * (blade ? .38 : .76) * smoothstep(.35, .85, Lighting.z);
    // The shop fascia stays lit between beats. Unlit meter cells only
    // show the dim housing, including while the audio publisher is idle.
    float baseGain = blade ? .55 : .018;
    float musicGain = blade ? .85 : 1.20;
    return gain * (color * baseGain + pulse * (musicGain * level));
}
bool OneSidedLight(uint m)
{
    return m == 2 || m == 11 || m == 12 || m == CruiseWindowMaterial
        || m == KowloonWindowMaterial || m == SpectrumDisplayMaterial;
}

static const uint CruiseWindowIdBits = 9;
static const uint SpectrumColumns = 19;
// Linear colors normalized to unit Rec.709 luminance.
static const float3 CruiseAmber = float3(1.495457, .919903, .334510);
static const float3 CruiseCoral = float3(1.832292, .728867, 1.235025);
static const float3 CruiseIce = float3(.438620, 1.060848, 2.050292);

float3 TintCruiseNeon(float3 color, float amount)
{
    if (amount <= 0) return color;
    float peak = max(color.r, max(color.g, color.b));
    // Move toward rose or violet within each existing color family. Exchange
    // channels at equal Rec.709 luminance, and keep the highlight shoulder stable
    // by limiting the new channels to the original peak.
    const float blueToGreen = .0722 / .7152;
    const float redToGreen = .2126 / .7152;
    float blue = min(.62 * peak * amount, min(peak - color.b, color.g / blueToGreen));
    float red = min(.38 * peak * amount, min(peak - color.r, color.g / redToGreen));
    float cool = smoothstep(.75, .98, color.b / max(peak, 1e-6));
    return color + lerp(float3(0, -blueToGreen * blue, blue), float3(red, -redToGreen * red, 0), cool);
}

float3 CruiseWindowEmission(float3 color, uint cell)
{
    // Artificial lighting only exceeds 1 after dusk and reaches 1.45 on a clear night.
    float3 nightReduction = color * (.10 * smoothstep(1, 1.45, Lighting.z));
    float activity = Spectrum[4].w;
    if (activity <= 0 || cell == 0) return color - nightReduction;

    const uint decks = 5;
    const uint sideCells = decks * SpectrumColumns;
    cell--;
    bool end = cell >= sideCells;
    uint columns = end ? 4 : SpectrumColumns;
    uint index = end ? cell - sideCells : cell;
    uint column = index % columns;
    uint deck = index / columns;
    float height = end ? CruiseEndSpectrum[min(column, 3u)] : Spectrum[column / 4][column % 4];
    float fill = smoothstep(0, .70, height - deck);
    float hue = column / float(columns - 1);
    float3 palette = hue <= .5 ? lerp(CruiseAmber, CruiseCoral, hue * 2)
        : lerp(CruiseCoral, CruiseIce, hue * 2 - 1);

    float level = activity * fill;
    float palettePeak = max(palette.r, max(palette.g, palette.b));
    if (NeonPeakEnabled != 0)
        return color + level * 4.2 * palette / palettePeak - nightReduction * (1 - level);

    // Bright cabins already sit on the SDR shoulder. Dim the steady light
    // while the meter is active and give the colored cells room behind glass.
    float3 lamp = (color - nightReduction) * (1 - .68 * activity);
    float3 tint = palette / palettePeak;
    float radiance = lerp(2.4, 1.65, saturate((Lighting.z - .55) / .90));
    return lamp + level * radiance * lerp(tint, tint * tint, .45);
}

float3 DisplayRadiance(uint column, uint palette, float fill)
{
    float hue = column / float(SpectrumColumns - 1);
    float3 low = float3(1, .44, .18), high = float3(.24, 1, .74);
    if (palette == 1) { low = float3(1, .71, .20); high = float3(.24, .68, 1); }
    if (palette == 2) { low = float3(1, .28, .58); high = float3(.23, .87, 1); }
    // The unlit modules keep the SDR baseline. Only filled LED segments emit extra HDR light.
    float radiance = lerp(1.55, .74, saturate((Lighting.z - .55) / .90));
    float emission = radiance * lerp(.025, 1, fill);
    if (NeonPeakEnabled != 0) emission += 2.25 * fill;
    return Spectrum[4].w * emission * lerp(low, high, hue);
}

float3 KowloonWindowEmission(float segment, float level)
{
    // Only the leading segment fades across its threshold. Hold both linear
    // luminance and the peak channel constant through SDR/HDR highlight mapping.
    float fill = smoothstep(.15, .55, level * 7 - segment);
    float3 hue = lerp(float3(1.48, .7515, 2.05), float3(.22, 1.126, 2.05), segment / 6);
    float radiance = lerp(.82, .36, saturate((Lighting.z - .55) / .90));
    return hue * (fill * Lighting.z * (radiance + (NeonPeakEnabled != 0 ? .16 : 0)));
}

float HeadlightAttenuation(float3 beamDir, float3 toSurface, uint profile)
{
    float fwd = dot(toSurface, beamDir);
    if (fwd <= .15) return 0;
    float3 right = normalize(cross(float3(0, 1, 0), beamDir));
    float3 up = cross(beamDir, right);
    float invFwd = rcp(fwd);
    float tanH = dot(toSurface, right) * invFwd;
    float tanV = dot(toSurface, up) * invFwd;

    bool scooter = profile == 2;
    float floodH = scooter ? .60 : .78;
    float floodVDown = scooter ? .62 : .68;
    float coreH = scooter ? .24 : .28;
    float coreV = scooter ? .15 : .15;

    float cutoff = 1 - smoothstep(.11, .22, tanV);
    float upper = lerp(.06 * (1 - smoothstep(.22, .55, tanV)), 1, cutoff);
    float vNorm = tanV < 0 ? (-tanV / floodVDown) : (tanV / .28);
    float floodR2 = (tanH / floodH) * (tanH / floodH) + vNorm * vNorm;
    float flood = 1 - smoothstep(.15, 1.0, floodR2);
    flood *= flood;
    float coreVOff = (tanV - .04) / coreV;
    float coreR2 = (tanH / coreH) * (tanH / coreH) + coreVOff * coreVOff;
    float core = exp(-2.4 * coreR2) * cutoff;
    float spill = .045 * smoothstep(.20, .70, fwd) * (1 - smoothstep(.35, .75, tanV)) * (1 - smoothstep(.55, 1.30, abs(tanH)));
    return (.42 * flood * upper + .58 * core + spill) * smoothstep(.15, .35, fwd);
}
