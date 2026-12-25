"""LightRhymes Rayscape v1. Install this file as a Blender add-on."""

bl_info = {
    "name": "LightRhymes · 光迹万象",
    "author": "LightRhymes",
    "version": (1, 0, 0),
    "blender": (4, 3, 0),
    "location": "3D View > Sidebar > 映律, File > Export",
    "description": "导出映律光迹万象的社区场景目录",
    "category": "Import-Export",
}

import gzip
import json
import math
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import unicodedata

import bpy
from bpy.props import (
    CollectionProperty, EnumProperty, FloatProperty, FloatVectorProperty,
    IntProperty, PointerProperty, StringProperty,
)
from bpy.types import Operator, Panel, PropertyGroup
from mathutils import Vector
import numpy as np  # Shipped with Blender.


class RayscapeParameter(PropertyGroup):
    key: StringProperty(name="参数 ID", default="speed")
    label: StringProperty(name="显示名称", default="速度")
    minimum: FloatProperty(name="下限", default=0, min=-1e6, max=1e6)
    maximum: FloatProperty(name="上限", default=2, min=-1e6, max=1e6)
    step_size: FloatProperty(name="步长", default=0.05, precision=5, min=0)
    initial: FloatProperty(name="默认值", default=1, min=-1e6, max=1e6)


class RayscapeScene(PropertyGroup):
    identifier: StringProperty(name="作品 ID", default="community.author.scene")
    title: StringProperty(name="场景名称", default="新场景")
    author: StringProperty(name="作者")
    version: StringProperty(name="版本", default="1.0.0")
    preview: PointerProperty(type=bpy.types.Image, name="预览 PNG")
    distance: FloatProperty(name="视线目标距离 (m)", min=0.01, max=2000, default=10)
    sweep: FloatProperty(name="摆幅 (°)", default=6, min=-360, max=360)
    period: FloatProperty(name="周期 (s)", default=32, min=0.1, max=86400)
    board: FloatProperty(name="歌词板宽高比", default=2.5, min=0.01, max=100)
    translation: FloatProperty(name="译文板宽高比", default=10, min=0.01, max=100)
    extent: FloatProperty(name="天气半宽 (m)", default=18, min=0.1, max=10000)
    ground: FloatProperty(name="地面高度 (m)", min=-1000, max=1000)
    yaw: FloatProperty(name="风向 (rad)", min=-360, max=360, default=0.15)
    slant: FloatProperty(name="风倾斜量", min=-10, max=10, default=0.15)
    script: PointerProperty(type=bpy.types.Text, name="scene.js")
    parameters: CollectionProperty(type=RayscapeParameter)


class RayscapeObject(PropertyGroup):
    role: EnumProperty(name="用途", items=[
        ("SCENE", "场景", "静态几何、灯光或活动对象的子级"),
        ("ACTOR", "活动对象", "同组网格绕本对象原点运动，可使用空物体分组"),
        ("ROOF", "屋檐", "导出几何，同时取世界包围盒顶面遮挡降水"),
        ("STEAM", "蒸汽源", "在对象原点生成蒸汽，不导出对象本身的几何"),
        ("IGNORE", "忽略", "跳过此对象及子级"),
    ])
    order: IntProperty(name="脚本顺序", min=0, max=15)
    axis: FloatVectorProperty(name="局部运动轴", size=3, default=(0, 0, 1))
    speed: FloatProperty(name="转速 (rad/s)", min=-1000, max=1000)
    amplitude: FloatProperty(name="往返幅度 (m)", min=-10000, max=10000)
    band: IntProperty(name="频段 (-1 关闭)", default=-1, min=-1, max=511)
    height: FloatProperty(name="蒸汽高度 (m)", default=2, min=0.001, max=1000)
    radius: FloatProperty(name="蒸汽半径 (m)", default=0.25, min=0.001, max=1000)


class RayscapeMaterial(PropertyGroup):
    kind: EnumProperty(name="表面", items=[
        ("0", "常规", "基础色、金属度、粗糙度"),
        ("1", "玻璃", "薄玻璃透射"),
        ("2", "歌词屏", "UV 0–1，正面显示歌词"),
        ("3", "发光", "双面发光"),
        ("4", "道路", "可积水的路面"),
        ("5", "图像", "基础色连接一张图像纹理"),
        ("6", "译文屏", "UV 0–1，显示译文"),
        ("7", "媒体", "在底图上叠加曲名、歌手或封面"),
        ("8", "全息歌词", "青色全息屏"),
        ("9", "混凝土", "可积水的混凝土"),
        ("11", "定向发光面", "仅正面发光"),
        ("13", "清漆", "带清漆的亮面涂装"),
        ("14", "砌体", "砖墙或金属板"),
        ("15", "铸件", "铸件或铺装"),
        ("16", "金属板", "金属薄板"),
        ("18", "水面", "静态折射表面"),
        ("20", "频谱屏", "19 列 LED，使用完整矩形 UV"),
        ("22", "沥青", "可积水的沥青"),
        ("23", "随音乐发光", "绑定一列频谱"),
    ])
    overlay: EnumProperty(name="媒体", items=[
        ("TITLE", "曲名", ""), ("ARTIST", "歌手", ""), ("COVER", "封面", ""),
    ])
    palette: EnumProperty(name="配色", items=[
        ("0", "橙绿", ""), ("1", "金蓝", ""), ("2", "粉青", ""),
    ])
    column: IntProperty(name="频谱列", min=1, max=19, default=1)
    gain: FloatProperty(name="发光增益", min=0, max=255 / 16, default=1)


def require(check, message):
    if not check:
        raise ValueError(message)


def label(value, field, limit=128):
    require(value.strip() and len(value.encode("utf-16-le")) <= limit * 2
            and all(unicodedata.category(c) != "Cc" for c in value),
            f"{field} 不能为空、含控制字符或超过 {limit} 个 UTF-16 单元")
    return value


def xyz(v):
    return (v.x, v.z, -v.y)


def position(v, name):
    require(all(abs(x) <= 1000 for x in v), f"{name} 超出 ±1000 m")
    return xyz(v)


def direction(v, name):
    n = v.normalized()
    require(v.length_squared > 1e-16 and abs(n.length_squared - 1) <= 0.002, f"{name} 方向无效")
    return xyz(n)


def camera(scene, graph):
    settings = scene.rayscape
    require(scene.camera is not None, "请设置活动相机")
    cam = scene.camera.evaluated_get(graph)
    data = cam.data
    require(cam.type == "CAMERA" and data.type == "PERSP" and 1 <= data.lens <= 1000,
            "需使用 1–1000 mm 的透视相机")
    eye = cam.matrix_world.translation
    view = -cam.matrix_world.col[2].xyz.normalized()
    target = eye + settings.distance * view
    require(np.float32((target - eye).xy.length_squared) >= np.float32(0.0001),
            "相机与目标的水平距离须至少 1 cm")
    return dict(eye=position(eye, cam.name), target=position(target, cam.name),
                sweep=settings.sweep, period=settings.period, lens=data.lens)


def parameters(settings):
    require(len(settings.parameters) <= 16, "至多 16 个脚本参数")
    result = []
    keys = set()
    for p in settings.parameters:
        require(re.fullmatch(r"[A-Za-z_][A-Za-z0-9_-]{0,47}", p.key) and p.key not in keys,
                f"参数 ID 无效或重复：{p.key}")
        keys.add(p.key)
        # The reader computes both the width and interval count in binary32.
        span = float(np.float32(p.maximum - p.minimum))
        require(0 < p.step_size <= span and np.float32(span / p.step_size) <= 10000
                and p.minimum <= p.initial <= p.maximum, f"{p.key} 范围、步长或默认值无效")
        result.append(dict(id=p.key, label=label(p.label, p.key), min=p.minimum,
                           max=p.maximum, step=p.step_size, default=p.initial))
    return result


def light(obj, world):
    lamp = obj.data
    require(lamp.type in {"POINT", "SPOT"}, f"{obj.name} 仅支持点光和聚光灯，请排除其他灯光")
    inner = outer = -1
    if lamp.type == "SPOT":
        angle = lamp.spot_size / 2
        outer = np.float32(max(0, math.cos(angle)))
        inner = np.float32(math.cos(angle * (1 - max(0.01, lamp.spot_blend))))
        require(outer < inner <= 1 and inner - outer >= np.finfo(np.float32).tiny,
                f"{obj.name} 聚光角差过小")
    intensity = np.float32(lamp.energy / (4 * math.pi))
    radius = lamp.cutoff_distance if lamp.use_custom_distance else 25
    require(0 <= intensity <= 100000 and np.float32(0.01) <= radius <= 1000
            and all(0 <= x <= 1 for x in lamp.color), f"{obj.name} 光源能量、范围或颜色越界")
    luma = np.dot(np.array(lamp.color, dtype=np.float32), np.array([0.2126, 0.7152, 0.0722], dtype=np.float32))
    weight = luma * intensity * np.float32(4 if outer < 0 else 2 * (1 - outer))
    require(weight == 0 or weight >= np.finfo(np.float32).tiny, f"{obj.name} 光源权重过小")
    return struct.pack("<13f", *position(world.translation, obj.name),
                       *direction(-world.col[2].xyz, obj.name), *lamp.color, intensity, radius, inner, outer)


def srgb(linear):
    linear = min(1, max(0, linear))
    value = 12.92 * linear if linear < 0.0031308 else 1.055 * linear ** (1 / 2.4) - 0.055
    return round(255 * value)


def pixels(image, dest):
    # Image.pixels starts at the bottom. Convert Blender linear RGB in strips
    # to bound scratch space, leaving alpha linear and unassociated.
    w, h = image.size
    data = np.empty(w * h * 4, dtype=np.float32)
    image.pixels.foreach_get(data)
    data = data.reshape(h, w, 4)[::-1]
    for start in range(0, h, 128):
        block = data[start:start + 128]
        require(np.isfinite(block).all(), f"{image.name} 纹理含无效值")
        rgb = block[:, :, :3]
        if image.alpha_mode == "PREMUL":
            np.divide(rgb, block[:, :, 3:], out=rgb, where=block[:, :, 3:] > 0)
        np.clip(block, 0, 1, out=block)
        rgb[:] = np.where(rgb < 0.0031308, 12.92 * rgb, 1.055 * rgb ** (1 / 2.4) - 0.055)
        dest[start:start + 128] = np.rint(block * 255)


class Atlas:
    def __init__(self, images):
        # UV endpoints address texel centers. A single transparent texel
        # provides a background for metadata panels without a base image.
        sizes = {}
        for im in images:
            if im is None:
                sizes[None] = (1, 1)
                continue
            w, h = im.size
            require(0 < w <= 4096 and 0 < h <= 4096 and im.channels == 4,
                    f"{im.name} 需是可读取的 RGBA 纹理，单边不超过 4096")
            sizes[im] = (w, h)
        if not sizes:
            sizes[None] = (1, 1)
        self.tiles = {}
        x = y = row = width = height = 0
        for im, (w, h) in sorted(sizes.items(), key=lambda item: -item[1][1]):
            if x + w > 4096:
                x = row = 0
                y = height
            row = max(row, h)
            height = y + row
            require(height <= 4096, "图集超出 4096×4096，请缩小贴图或减少数量")
            self.tiles[im] = (x, y, w, h)
            x += w
            width = max(width, x)
        self.width, self.height = width, height
        self.rgba = np.zeros((height, width, 4), dtype=np.uint8)
        for im, (x, y, w, h) in self.tiles.items():
            if im is not None:
                pixels(im, self.rgba[y:y + h, x:x + w])

    def sample(self, image, u, v):
        x, y, w, h = self.tiles[image]
        return ((x + 0.5 + u * (w - 1)) / self.width, (y + 0.5 + v * (h - 1)) / self.height)


def half(x):
    return struct.unpack("<H", struct.pack("<e", x))[0]


def unorm(x):
    return round(65535 * min(1, max(0, x)))


class Finish:
    def __init__(self, mat):
        self.image = None
        self.kind = 0
        self.gain = 0
        self.aux = (16384, 16384)  # -1, -1
        if not mat:
            self.rgb = (180, 180, 180)
            self.surface = 176
            return
        # Custom RNA edits do not necessarily invalidate the dependency
        # graph. Read author settings from the original datablock, while
        # keeping animated shader values and geometry from this frame.
        props = mat.original.rayscape
        self.kind = int(props.kind)
        color, roughness, metallic = mat.diffuse_color[:3], mat.roughness, mat.metallic
        if mat.node_tree:
            output = next((n for n in mat.node_tree.nodes
                           if n.type == "OUTPUT_MATERIAL" and n.is_active_output), None)
            links = output.inputs["Surface"].links if output else ()
            if links and links[0].from_node.type == "BSDF_PRINCIPLED":
                inputs = links[0].from_node.inputs
                base = inputs["Base Color"]
                color = base.default_value[:3]
                roughness, metallic = inputs["Roughness"].default_value, inputs["Metallic"].default_value
                if base.is_linked:
                    source = base.links[0].from_node
                    require(source.type == "TEX_IMAGE" and source.image and not source.inputs["Vector"].is_linked,
                            f"{mat.name} 请将单张图像直接连接到基础色，用活动 UV 而非节点变换")
                    require(self.kind in (0, 5, 7), f"{mat.name} 该表面不支持纹理")
                    self.image = source.image
                    if self.kind == 0:
                        self.kind = 5
        self.rgb = tuple(srgb(x) for x in color)
        self.surface = (round(roughness * 15) << 4) | round(metallic * 15)
        if not self.surface:
            self.surface = 16  # zero denotes the engine's fallback finish
        if self.kind in (3, 7, 11, 23) or props.kind == "5":
            self.gain = round(props.gain * 16)
        if self.kind == 5:
            require(self.image, f"{mat.name} 图像材质缺少基础色贴图")
        elif self.kind == 7:
            self.band = {"TITLE": (401, 38), "ARTIST": (441, 38), "COVER": (480.5, 79)}[props.overlay]
        elif self.kind == 11:
            require(all(0 <= x * props.gain <= 1024 for x in color), f"{mat.name} 发光强度越界")
            self.light = tuple(half(x * props.gain) for x in color)
        elif self.kind == 20:
            self.gain = 16 * int(props.palette)
        elif self.kind == 23:
            self.aux = (props.column, 0)

    def encode(self, atlas, uv, size):
        u, v = uv
        aux = self.aux
        if self.kind == 11:
            r, g, b = self.light
            return r, g, b, 0
        if self.kind == 20:
            # The spectrum shader counts segments from the bottom.
            return unorm(u), unorm(v), *size
        v = 1 - v
        if self.kind in (2, 6, 8):
            start, span = (320.5, 79) if self.kind == 6 else (0.5, 319)
            u, v = (0.5 + 1023 * u) / 1024, (start + v * span) / 560
        elif self.kind in (5, 7):
            if self.kind == 7:
                start, span = self.band
                aux = (unorm(0.5 + (0.5 + 1023 * u) / 4096),
                       unorm(0.5 + (start + v * span) / 2240))
            u, v = atlas.sample(self.image, u, v)
        return unorm(u), unorm(v), *aux


def mesh_group(obj):
    root = None
    while obj:
        role = obj.original.rayscape.role
        if obj.original.hide_render or role == "IGNORE":
            return False
        if role == "ACTOR":
            require(root is None, f"{obj.name} 活动对象不支持嵌套")
            root = obj
        obj = obj.parent
    return root


def collect(graph, weather):
    batches = {None: []}
    lights = []
    finishes = {}
    for instance in graph.object_instances:
        obj = instance.object
        if not instance.show_self:
            continue
        # Blender 5 exposes a second, temporary mesh for curves and text.
        # Skip it before touching RNA properties. The evaluated parent
        # already includes the tessellation in to_mesh().
        original = obj.original
        if (instance.is_instance and instance.parent and original and original == instance.parent.original
                and original.type in {"CURVE", "FONT", "SURFACE"}):
            continue
        # Instance proxies expire as soon as the iterator advances. Queue
        # only graph-owned evaluated objects, never a transient node output.
        evaluated = original.evaluated_get(graph) if original else None
        require(evaluated == obj, f"{obj.name} 请先在几何节点中实现实例")
        obj = evaluated
        root = mesh_group(obj)
        if root is False:
            continue
        if instance.is_instance and instance.parent:
            parent = mesh_group(instance.parent)
            if parent is False:
                continue
            require(root is None, f"{obj.name} 请在实例的父级标记运动")
            root = parent
        world = instance.matrix_world.copy()
        opts = original.rayscape
        role = opts.role
        if role == "STEAM":
            require(root is None, f"{obj.name} 蒸汽源不能跟随活动对象")
            weather["steam"].append([*position(world.translation, obj.name),
                                     opts.height, opts.radius])
        elif obj.type == "LIGHT":
            require(root is None, f"{obj.name} 灯光不能跟随活动对象，请用发光面")
            lights.append(light(obj, world))
        elif obj.type in {"MESH", "CURVE", "FONT", "SURFACE"}:
            if role == "ROOF":
                require(root is None, f"{obj.name} 屋檐不能跟随活动对象")
                corners = [position(world @ Vector(p), obj.name) for p in obj.bound_box]
                x, y, z = zip(*corners)
                require(max(x) > min(x) and max(z) > min(z), f"{obj.name} 屋檐面积无效")
                weather["roofs"].append([min(x), min(z), max(x), max(z), max(y)])
            mats = []
            for slot in obj.material_slots:
                mat = slot.material
                if mat not in finishes:
                    finishes[mat] = Finish(mat)
                mats.append(finishes[mat])
            batches.setdefault(root, []).append((obj, world, mats))
    require(len(lights) <= 128 and len(batches) <= 17, "至多 128 盏灯、16 个活动对象")
    require(len(weather["steam"]) <= 2 and len(weather["roofs"]) <= 4, "至多 2 个蒸汽源、4 个屋檐")
    images = dict.fromkeys(f.image for f in finishes.values() if f.kind in (5, 7))
    return batches, lights, Atlas(images)


def panel_size(points, uv, name, kind):
    require(all(-1e-6 <= x <= 1.000001 for p in uv for x in p),
            f"{name} 贴图和面板需活动 UV，范围为 0–1")
    if kind == 5:
        return None
    a, b = uv[1] - uv[0], uv[2] - uv[0]
    det = a.x * b.y - a.y * b.x
    require(abs(det) > 1e-12, f"{name} 面板的 UV 面积为零")
    if kind == 20:
        # The physical U/V lengths survive mesh rotation and nonuniform scale.
        p, q = points[1] - points[0], points[2] - points[0]
        w = (b.y * p - a.y * q).length / abs(det)
        h = (a.x * q - b.x * p).length / abs(det)
        require(0.001 <= min(w, h) and max(w, h) <= 1000, f"{name} 频谱宽高越界")
        return half(w), half(h)


def check_normals(packed, name):
    # Interpolating valid corner normals can still give a zero vector at a
    # hit. Match the reader's test on normals decoded from the packed bytes.
    a, b, c = (Vector(n) / 32767 for n in packed)
    if a.dot(b) > 0 and a.dot(c) > 0:
        return
    for x, y in ((a, b), (a, c), (b, c)):
        require(x.dot(y) >= 0 or x.cross(y).length_squared >= 1e-8, f"{name} 三角形的顶点法线相反")
    plane = (b - a).cross(c - a)
    if plane.length_squared and plane.dot(a) ** 2 <= plane.length_squared * 1e-12:
        require(any(x.cross(y).dot(plane) < 0 for x, y in ((a, b), (b, c), (c, a))),
                f"{name} 三角形的顶点法线会相互抵消")


class Geometry:
    vertex = struct.Struct("<3f3h2H6B2H")
    index = struct.Struct("<I")

    def __init__(self, atlas):
        self.atlas = atlas
        self.vertices = bytearray()
        self.indices = bytearray()
        self.default = Finish(None)
        self.luminous = 0

    def append(self, obj, world, mats):
        mesh = obj.to_mesh()
        try:
            self.triangulate(mesh, obj.name, world, mats)
        finally:
            obj.to_mesh_clear()

    def triangulate(self, mesh, name, world, mats):
        mesh.calc_loop_triangles()
        basis = world.to_3x3()
        require(basis.determinant() != 0, f"{name} 缩放为零")
        flipped = basis.determinant() < 0
        normal_matrix = basis.inverted().transposed()
        uv_layer = mesh.uv_layers.active
        normals = mesh.corner_normals
        # Deduplicate split vertices per object. Distinct UVs, smooth normals
        # and material seams remain distinct even for a shared mesh point.
        table = {}
        for tri in mesh.loop_triangles:
            corners = list(tri.loops)
            if flipped:
                corners.reverse()
            points = [world @ mesh.vertices[mesh.loops[i].vertex_index].co for i in corners]
            if (points[1] - points[0]).cross(points[2] - points[0]).length <= 1e-9:
                continue
            surface = mats[tri.material_index] if tri.material_index < len(mats) else self.default
            if (surface.kind in (2, 6, 8, 11, 20, 23)
                    or surface.kind in (3, 5, 7) and surface.gain):
                self.luminous += 1
                require(self.luminous <= 250000, "发光三角形超过 25 万")
            size = None
            if surface.kind in (2, 5, 6, 7, 8, 20):
                require(uv_layer, f"{name} 需要 UV 映射")
                uv = [uv_layer.uv[i].vector for i in corners]
                size = panel_size(points, uv, name, surface.kind)
            else:
                uv = ((0, 0),) * 3
            encoded = [surface.encode(self.atlas, p, size) for p in uv]
            if surface.kind in (2, 6, 7, 8, 20):
                a, b, c = (p[2:] if surface.kind == 7 else p for p in encoded)
                require((b[0] - a[0]) * (c[1] - a[1]) != (b[1] - a[1]) * (c[0] - a[0]),
                        f"{name} 屏幕 UV 在 16 位量化后退化")
            packed = [tuple(round(x * 32767) for x in direction(normal_matrix @ normals[i].vector, name))
                      for i in corners]
            check_normals(packed, name)
            for n, point, (u, v, ou, ov) in zip(packed, points, encoded):
                data = self.vertex.pack(*position(point, name), *n,
                                        u, v, surface.kind, surface.gain, *surface.rgb, surface.surface, ou, ov)
                index = table.get(data)
                if index is None:
                    index = len(self.vertices) // 32
                    table[data] = index
                    self.vertices.extend(data)
                self.indices.extend(self.index.pack(index))
            require(len(self.vertices) <= 4000000 * 32 and len(self.indices) <= 4000000 * 12,
                    "顶点或三角形超过 400 万")

    def build(self, batches, actors):
        for item in batches[None]:
            self.append(*item)
        self.static = len(self.indices) // 4
        require(self.static >= 3, "需至少一个有效的静态三角形")
        self.ranges = []
        roots = sorted((obj for obj in batches if obj), key=lambda obj: (obj.original.rayscape.order, obj.name))
        for root in roots:
            opts = root.original.rayscape
            start = len(self.indices) // 4
            for item in batches[root]:
                self.append(*item)
            count = len(self.indices) // 4 - start
            require(count, f"{root.name} 活动对象没有有效三角形")
            pivot = position(root.matrix_world.translation, root.name)
            axis = direction(root.matrix_world.to_3x3() @ Vector(opts.axis), root.name)
            self.ranges.append(struct.pack("<3I6f", 3, start, count, *pivot, *axis))
            require(not any(a["name"] == root.name for a in actors), f"活动对象重名：{root.name}")
            actors.append(dict(name=label(root.name, "活动对象"), speed=opts.speed,
                               amplitude=opts.amplitude, band=opts.band))

    def write(self, path, manifest, lights):
        header = struct.pack("<4s5I4f3I", b"MCH4", len(self.vertices) // 32, len(self.indices) // 4,
                             self.atlas.width, self.atlas.height, 1, 0, 0, 1, manifest["weather"]["half"],
                             len(self.ranges), self.static, len(lights))
        point = struct.pack("<3f", *manifest["camera"]["target"])
        parts = (header, point, *self.ranges, *lights, self.vertices, self.indices, memoryview(self.atlas.rgba).cast("B"))
        require(sum(map(len, parts)) <= 256 * 1024**2, "模型解压后超过 256 MiB")
        with path.open("wb") as dst, gzip.GzipFile(fileobj=dst, filename="", mode="wb",
                                                   compresslevel=6, mtime=0) as stream:
            for part in parts:
                stream.write(part)
        require(path.stat().st_size <= 128 * 1024**2, "模型压缩后超过 128 MiB")


def preview_bytes(image):
    if image.packed_file:
        data = image.packed_file.data
    else:
        path = Path(bpy.path.abspath(image.filepath, library=image.library))
        with path.open("rb") as stream:
            data = stream.read(8 * 1024**2 + 1)
    require(33 <= len(data) <= 8 * 1024**2
            and data.startswith(b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR")
            and all(0 < n <= 4096 for n in struct.unpack_from(">2I", data, 16)),
            "预览图需使用已保存或打包的 PNG，单边不超过 4096，文件不超过 8 MiB")
    return data


PACKAGE_FILES = ("manifest.json", "scene.machi.gz", "scene.js", "preview.png")


def path_exists(path, *, directory=False):
    # lstat also sees dangling links, which exists() would mistake for unused names.
    try:
        info = path.lstat()
    except FileNotFoundError:
        return False
    linked = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    expected = stat.S_ISDIR if directory else stat.S_ISREG
    require(not linked and expected(info.st_mode), f"路径类型无效或包含链接：{path}")
    if not directory:
        require(info.st_mode & stat.S_IWRITE, f"目标为只读文件：{path}")
    return True


def output_parent(path):
    parent = Path(os.path.abspath(path))
    for part in (*reversed(parent.parents), parent):
        if not path_exists(part, directory=True):
            part.mkdir()
    return parent


def unique_fields(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "目标清单含重复字段，请检查原文件")
    return result


def check_destination(folder, identifier):
    # Removing an optional resource must not remove an external Blender source,
    # even after the author deselects that resource in the exporter.
    resolved = folder.resolve()
    targets = {resolved / name for name in PACKAGE_FILES}
    for path in [bpy.data.filepath, *bpy.utils.blend_paths(absolute=True, packed=False)]:
        if path and Path(path).name.lower() in PACKAGE_FILES:
            require(Path(path).resolve() not in targets, f"导出路径与工程源文件冲突：{path}")
    existing = [name for name in PACKAGE_FILES if path_exists(folder / name)]
    if existing:
        require("manifest.json" in existing, "目标已有未托管的模型或脚本，请换目录")
        with (folder / "manifest.json").open("rb") as stream:
            raw = stream.read(65537)
        require(len(raw) <= 65536, "目标清单超过 64 KiB，请检查原文件")
        previous = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=unique_fields)
        require(isinstance(previous, dict) and previous.get("id") == identifier
                and type(previous.get("formatVersion")) is int and previous["formatVersion"] == 1,
                "目标目录已有其他作品或版本")
    return existing


def restore_package(folder, backup, existing, installed):
    failures = []
    for name in installed:
        if name not in existing:
            try:
                (folder / name).unlink(missing_ok=True)
            except OSError as exc:
                failures.append(str(exc))
    for name in reversed(existing):
        # Only make the old package visible again if every resource is back.
        if failures and name == "manifest.json":
            break
        try:
            if path_exists(backup / name):
                if name in installed:
                    os.replace(backup / name, folder / name)
                else:
                    (backup / name).rename(folder / name)
        except (OSError, ValueError) as exc:
            failures.append(str(exc))
    return failures


def publish(folder, manifest, geometry, lights, settings):
    # A fixed, hidden sibling serializes exports of this ID, stays on the
    # same volume and keeps partially written packages out of discovery.
    work = folder.with_name(f".{folder.name}.export")
    try:
        work.mkdir()
    except FileExistsError:
        raise ValueError(f"该作品正在导出或上次导出未完成，请检查：{work}") from None
    keep_backup = False
    try:
        stage = work / "new"
        stage.mkdir()
        content = json.dumps(manifest, allow_nan=False, ensure_ascii=False, indent=2).encode("utf-8")
        require(len(content) <= 65536, "清单超过 64 KiB")
        (stage / "manifest.json").write_bytes(content)
        if settings.preview:
            (stage / "preview.png").write_bytes(preview_bytes(settings.preview))
        if settings.script:
            source = settings.script.as_string().encode("utf-8")
            require(source.strip() and b"\0" not in source and len(source) <= 128 * 1024,
                    "scene.js 为空、含 NUL 或超过 128 KiB")
            (stage / "scene.js").write_bytes(source)
        geometry.write(stage / "scene.machi.gz", manifest, lights)
        exists = path_exists(folder, directory=True)
        existing = check_destination(folder, manifest["id"])
        if not exists:
            stage.rename(folder)
            return

        # Withdraw the old manifest first and publish the new one last. The
        # scanner cannot accept an old manifest paired with new resources.
        backup = work / "old"
        backup.mkdir()
        staged = [name for name in reversed(PACKAGE_FILES) if (stage / name).exists()]
        keep_backup = True
        try:
            for name in existing:
                (folder / name).rename(backup / name)
            for name in staged:
                os.replace(stage / name, folder / name)
        except BaseException as error:
            installed = [name for name in staged if not (stage / name).exists()]
            failures = restore_package(folder, backup, existing, installed)
            if failures:
                raise OSError(f"导出失败：{error}。部分文件未恢复，请检查 {backup}：{' / '.join(failures)}") from error
            keep_backup = False
            raise
        keep_backup = False
    finally:
        if not keep_backup:
            shutil.rmtree(work)


def export_scene(context, parent):
    scene = context.scene
    settings = scene.rayscape
    identifier = settings.identifier
    require(len(identifier) <= 96 and re.fullmatch(
        r"community\.[a-z0-9][a-z0-9-]{0,31}(?:\.[a-z0-9][a-z0-9-]{0,31})+", identifier),
        "请使用 community.作者.作品 格式的 ID，分段使用小写英文字母、数字和连字符")
    graph = context.evaluated_depsgraph_get()
    weather = dict(half=settings.extent, groundY=settings.ground, windYaw=settings.yaw,
                   windSlant=settings.slant, roofs=[], steam=[])
    manifest = dict(formatVersion=1, id=identifier, name=label(settings.title, "名称"),
                    author=label(settings.author, "作者"), version=label(settings.version, "版本", 64),
                    camera=camera(scene, graph), weather=weather, boardAspect=settings.board,
                    translationAspect=settings.translation, actors=[], parameters=parameters(settings))
    batches, lights, atlas = collect(graph, weather)
    geometry = Geometry(atlas)
    geometry.build(batches, manifest["actors"])
    folder = output_parent(parent) / identifier
    publish(folder, manifest, geometry, lights, settings)
    return folder, len(geometry.vertices) // 32, len(geometry.indices) // 12


class RAYSCAPE_OT_export(Operator):
    bl_idname = "export_scene.rayscape"
    bl_label = "映律 · 光迹万象（选择父目录）"
    bl_description = "选择父目录，按作品 ID 覆盖模型、脚本、预览和清单。清空脚本或预览会删除包中对应文件"
    directory: StringProperty(name="父目录", subtype="DIR_PATH")

    def invoke(self, context, event):
        context.window_manager.fileselect_add(self)
        return {"RUNNING_MODAL"}

    def execute(self, context):
        try:
            require(self.directory, "请选择父目录")
            folder, vertices, triangles = export_scene(context, bpy.path.abspath(self.directory))
        except (OSError, ValueError, TypeError, RuntimeError, OverflowError, struct.error) as exc:
            self.report({"ERROR"}, str(exc))
            return {"CANCELLED"}
        self.report({"INFO"}, f"{vertices} 顶点 · {triangles} 三角形 · {folder}")
        return {"FINISHED"}


class RAYSCAPE_OT_parameter(Operator):
    bl_idname = "rayscape.parameter"
    bl_label = "修改脚本参数"
    bl_options = {"UNDO"}
    index: IntProperty(default=-1)

    def execute(self, context):
        params = context.scene.rayscape.parameters
        if 0 <= self.index < len(params):
            params.remove(self.index)
        elif self.index < 0 and len(params) < 16:
            keys = {p.key for p in params}
            item = params.add()
            item.key = next(f"param{i}" for i in range(16) if f"param{i}" not in keys)
            item.label = item.key
        else:
            return {"CANCELLED"}
        return {"FINISHED"}


class RAYSCAPE_OT_panel(Operator):
    bl_idname = "rayscape.add_panel"
    bl_label = "在 3D 游标处添加面板"
    bl_description = "创建带活动 UV 和独立映律材质的竖直面板，正面朝向世界 -Y"
    bl_options = {"REGISTER", "UNDO"}
    panel: EnumProperty(name="面板", items=[
        ("LYRICS", "歌词", ""), ("TRANSLATION", "译文", ""), ("SPECTRUM", "频谱", ""),
        ("COVER", "封面", ""), ("TITLE", "曲名", ""), ("ARTIST", "歌手", ""),
    ])
    width: FloatProperty(name="宽度 (m)", min=0.1, max=100, default=2)

    @classmethod
    def poll(cls, context):
        return context.mode == "OBJECT"

    def execute(self, context):
        settings = context.scene.rayscape
        kind, aspect = {
            "LYRICS": ("2", settings.board), "TRANSLATION": ("6", settings.translation),
            "SPECTRUM": ("20", 4.8), "COVER": ("7", 1), "TITLE": ("7", 7.23), "ARTIST": ("7", 7.11),
        }[self.panel]
        name = "Rayscape " + self.panel.title()
        mat = bpy.data.materials.new(name)
        mat.diffuse_color = (0.023, 0.06, 0.1, 1)
        mat.rayscape.kind = kind
        if kind == "7":
            mat.rayscape.overlay = self.panel
            mat.rayscape.gain = 1.75
        mesh = bpy.data.meshes.new(name)
        w, h = self.width / 2, self.width / (2 * aspect)
        mesh.from_pydata([(-w, 0, -h), (w, 0, -h), (w, 0, h), (-w, 0, h)], [], [(0, 1, 2, 3)])
        layer = mesh.uv_layers.new(name="Display")
        for loop, point in zip(layer.uv, [(0, 0), (1, 0), (1, 1), (0, 1)]):
            loop.vector = point
        mesh.materials.append(mat)
        obj = bpy.data.objects.new(name, mesh)
        obj.location = context.scene.cursor.location
        context.collection.objects.link(obj)
        for other in context.selected_objects:
            other.select_set(False)
        obj.select_set(True)
        context.view_layer.objects.active = obj
        return {"FINISHED"}


class RayscapePanel:
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "映律"


class RAYSCAPE_PT_scene(RayscapePanel, Panel):
    bl_label = "光迹万象 · 场景"

    def draw(self, context):
        layout = self.layout
        scene = context.scene
        for key in ("identifier", "title", "author", "version"):
            layout.prop(scene.rayscape, key)
        layout.label(text="预览 PNG（可选）")
        layout.template_ID(scene.rayscape, "preview", open="image.open")
        layout.prop(scene, "camera")
        for key in ("distance", "sweep", "period", "board", "translation"):
            layout.prop(scene.rayscape, key)
        layout.operator_menu_enum("rayscape.add_panel", "panel", text="添加面板", icon="ADD")
        layout.operator(RAYSCAPE_OT_export.bl_idname, text="导出场景包…", icon="EXPORT")


class RAYSCAPE_PT_object(RayscapePanel, Panel):
    bl_label = "对象与材质"

    @classmethod
    def poll(cls, context):
        return context.object is not None

    def draw(self, context):
        layout = self.layout
        obj = context.object
        layout.label(text=obj.name)
        settings = obj.rayscape
        layout.prop(settings, "role")
        if settings.role == "ACTOR":
            for key in ("order", "axis", "speed", "amplitude", "band"):
                layout.prop(settings, key)
        elif settings.role == "STEAM":
            layout.prop(settings, "height")
            layout.prop(settings, "radius")
        mat = obj.active_material
        if mat:
            layout.label(text=mat.name, icon="MATERIAL")
            props = mat.rayscape
            layout.prop(props, "kind")
            if props.kind == "7":
                layout.prop(props, "overlay")
            if props.kind == "20":
                layout.prop(props, "palette")
            if props.kind == "23":
                layout.prop(props, "column")
            if props.kind in {"3", "5", "7", "11", "23"}:
                layout.prop(props, "gain")


class RAYSCAPE_PT_weather(RayscapePanel, Panel):
    bl_label = "天气"
    bl_options = {"DEFAULT_CLOSED"}

    def draw(self, context):
        for key in ("extent", "ground", "yaw", "slant"):
            self.layout.prop(context.scene.rayscape, key)


class RAYSCAPE_PT_script(RayscapePanel, Panel):
    bl_label = "脚本与参数"
    bl_options = {"DEFAULT_CLOSED"}

    def draw(self, context):
        settings = context.scene.rayscape
        self.layout.label(text="scene.js 文本（可选）")
        self.layout.template_ID(settings, "script", new="text.new")
        for i, p in enumerate(settings.parameters):
            box = self.layout.box()
            row = box.row()
            row.label(text=f"frame.param({i})")
            row.operator("rayscape.parameter", text="", icon="X").index = i
            for key in ("key", "label", "minimum", "maximum", "step_size", "initial"):
                box.prop(p, key)
        if len(settings.parameters) < 16:
            self.layout.operator("rayscape.parameter", text="添加参数", icon="ADD")


def menu_export(self, context):
    self.layout.operator(RAYSCAPE_OT_export.bl_idname)


_classes = (RayscapeParameter, RayscapeScene, RayscapeObject, RayscapeMaterial, RAYSCAPE_OT_export,
            RAYSCAPE_OT_parameter, RAYSCAPE_OT_panel, RAYSCAPE_PT_scene, RAYSCAPE_PT_object,
            RAYSCAPE_PT_weather, RAYSCAPE_PT_script)


def register():
    for cls in _classes:
        bpy.utils.register_class(cls)
    bpy.types.Scene.rayscape = PointerProperty(type=RayscapeScene)
    bpy.types.Object.rayscape = PointerProperty(type=RayscapeObject)
    bpy.types.Material.rayscape = PointerProperty(type=RayscapeMaterial)
    bpy.types.TOPBAR_MT_file_export.append(menu_export)


def unregister():
    bpy.types.TOPBAR_MT_file_export.remove(menu_export)
    del bpy.types.Material.rayscape
    del bpy.types.Object.rayscape
    del bpy.types.Scene.rayscape
    for cls in reversed(_classes):
        bpy.utils.unregister_class(cls)


if __name__ == "__main__":
    register()
