// Offline coverage estimates. Skip transmissive surfaces so shop interiors
// have an independent chance to preserve their lettering and trim.
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <vector>

namespace {
struct Point {
    float x, y, z;
    Point operator-(Point b) const { return {x - b.x, y - b.y, z - b.z}; }
    float dot(Point b) const { return x * b.x + y * b.y + z * b.z; }
    Point cross(Point b) const { return {y * b.z - z * b.y, z * b.x - x * b.z, x * b.y - y * b.x}; }
    Point unit() const {
        float k = 1.f / std::sqrt(dot(*this));
        return {x * k, y * k, z * k};
    }
};
} // namespace

extern "C" __declspec(dllexport) void estimateViewCoverage(const Point* points, uint32_t vertices,
                                                           const uint32_t* triangles, uint32_t faces,
                                                           const Point* cameras, uint32_t views,
                                                           int width, uint32_t height, float lens, uint32_t* coverage) {
    const float focal = float(height) * (lens / 24.f);
    std::vector<Point> projected(vertices);
    std::vector<float> depth(width * height);
    std::vector<uint32_t> image(width * height), hits(faces + 1);
    for (uint32_t view = 0; view < views; ++view) {
        const Point eye = cameras[2 * view];
        const Point front = (cameras[2 * view + 1] - eye).unit();
        const Point right = front.cross({0, 1, 0}).unit();
        const Point up = right.cross(front);
        for (uint32_t i = 0; i < vertices; ++i) {
            Point delta = points[i] - eye;
            const float z = delta.dot(front);
            float reciprocal = z > 0.1f ? 1.f / z : 0.f;
            projected[i] = {delta.dot(right) * reciprocal * focal + width * .5f,
                            delta.dot(up) * reciprocal * focal + height * .5f, reciprocal};
        }
        std::fill(depth.begin(), depth.end(), 0.f);
        std::fill(image.begin(), image.end(), faces);
        std::fill(hits.begin(), hits.end(), 0);
        for (uint32_t i = 0; i < faces; ++i) {
            Point a = projected[triangles[3 * i]], b = projected[triangles[3 * i + 1]],
                  c = projected[triangles[3 * i + 2]];
            if (std::min({a.z, b.z, c.z}) <= 0.f || std::max({a.z, b.z, c.z}) >= 10.f)
                continue;
            int left = std::max(0, int(std::ceil(std::min({a.x, b.x, c.x}))));
            int bottom = std::max(0, int(std::ceil(std::min({a.y, b.y, c.y}))));
            int endX = std::min(width - 1, int(std::floor(std::max({a.x, b.x, c.x}))));
            int endY = std::min(int(height) - 1, int(std::floor(std::max({a.y, b.y, c.y}))));
            if (left > endX || bottom > endY)
                continue;
            Point e = b - a, f = c - a;
            float det = e.x * f.y - e.y * f.x;
            if (std::abs(det) < 1.e-8f)
                continue;
            float s = 1.f / det;
            for (int y = bottom; y <= endY; ++y) {
                float fy = y - a.y;
                uint32_t p = uint32_t(y * width + left);
                for (int x = left; x <= endX; ++x, ++p) {
                    float fx = x - a.x;
                    float v = (fx * f.y - fy * f.x) * s, w = (fy * e.x - fx * e.y) * s;
                    if (v < 0.f || w < 0.f || v + w > 1.f)
                        continue;
                    float z = a.z + v * e.z + w * f.z;
                    if (z > depth[p]) {
                        image[p] = i;
                        depth[p] = z;
                    }
                }
            }
        }
        for (uint32_t i : image)
            hits[i]++;
        for (uint32_t i = 0; i < faces; ++i)
            coverage[i] = std::max(coverage[i], hits[i]);
    }
}
