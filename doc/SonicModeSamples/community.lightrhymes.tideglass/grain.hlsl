// The sky, glass and water use different scales of the same filtered noise table.
float4 update(uint2 id, uint2 size) {
    uint4 h = (id.x + size.x * id.y) * 4 + uint4(1, 2, 3, 4);
    h ^= h >> 16;
    h *= 0x7feb352du;
    h ^= h >> 15;
    h *= 0x846ca68bu;
    h ^= h >> 16;
    return (h >> 8) * (1.0 / 16777216.0);
}
