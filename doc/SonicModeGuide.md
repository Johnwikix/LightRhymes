# 音域回响社区场景与效果层

音域回响 v1 允许从空画面创建 **主场景**（`scene`），也可发布独立的 **效果层**（`layer`）。主场景能接管地形、粒子、背景、镜头和模拟。效果层可以画几何或处理前面已经画出的图像。宿主负责音频、渲染设备、资源绑定、重建和最终 SDR / HDR10 输出。

[可直接安装的示例](SonicModeSamples/) · [清单 Schema](SonicModeManifest.schema.json) · [脚本类型声明](SonicMode.d.ts) · [HLSL 宿主声明和入口包装](../Effects/Sonic/Community/SonicShaderApi.cs)

## 安装与组合

**只安装来源可信的作品。** 复制前请检查清单、HLSL 和可选的 JavaScript。应用在进程内编译着色器并运行脚本。着色器可能让显卡失去响应，甚至导致应用崩溃。已选作品更新或恢复时，使用该 ID 的窗口会自动加载新内容。

1. 在目标窗口的「音域回响 → 社区插件」点「打开目录」。目录位于「文档」下的 `LightRhymes\Plugins\SonicModes`。
2. 从示例中复制一个完整的作品文件夹，例如 `SonicModes\community.lightrhymes.tideglass\manifest.json`。多个作品应当并列。应用会自动扫描，也可点「刷新」。
3. 从「主场景」选择一个场景。若场景提供可调参数，展开「场景参数」即可调整。选择「律动山脊」可恢复默认场景并保留效果层。
4. 在「效果层」中点「添加效果层」，按绘制顺序添加最多四个不同的层。每层都可上移、下移或移除，展开该层可调整和重置其参数。窗口设置和预设会记住作品 ID、顺序和参数。

| 独立示例 | 入口与建议实验 |
| --- | --- |
| [潮汐玻璃 · Tideglass](SonicModeSamples/community.lightrhymes.tideglass/) | 主场景。月下三层玻璃浪，低音抬升中央，高音点亮两翼。调节「峰高」观察浪形与水中倒影，调节「描金」改变浪尖的亮度。 |
| [星群 · Murmuration](SonicModeSamples/community.lightrhymes.murmuration/) | 主场景。白金恒星照亮两条沿窗口长轴延伸的星河。低音扩张日冕，19 段频谱从内向外点亮星流。「离散」控制星尘散开的幅度。 |
| [星晷 · Halo](SonicModeSamples/community.lightrhymes.halo/) | 通用叠加层。128 个实例各读取四个频段，用加法混合画发光刻度。 |
| [棱镜 · Prism](SonicModeSamples/community.lightrhymes.prism/) | 通用颜色处理层。先加星晷，再加棱镜并调高「色散」，刻度也会分色。交换两层顺序后刻度保持原色。 |
| [岚影 · Mist](SonicModeSamples/community.lightrhymes.mist/) | 深度层。按相机空间距离染雾，适用于「律动山脊」和「潮汐玻璃」。切到星群时该层跳过，其他层继续。 |

## 从两个文件开始

创建 `community.example.wake` 文件夹，放入下面两个 UTF-8 文本文件。这个作品在暗蓝背景上画一条随低音抬升的亮线。发布前请替换作者名和 ID。

**`manifest.json`**

```json
{
  "formatVersion": 1,
  "id": "community.example.wake",
  "name": "微澜",
  "author": "Example",
  "version": "1.0.0",
  "kind": "scene",
  "passes": [{ "kind": "fullscreen", "file": "wave.hlsl" }]
}
```

**`wave.hlsl`**

```hlsl
float4 image(float2 uv) {
    float wave = sin(14 * uv.x - 2 * clockData.x);
    float y = 0.56 - 0.12 * saturate(feature(1)) + 0.04 * wave;
    float glow = exp(-92 * abs(uv.y - y));
    return float4(float3(0.008, 0.02, 0.055) + glow * float3(0.2, 1, 1.6), 1);
}
```

想让亮线浮在其他场景上，可以把清单顶层的 `kind` 改成 `layer`，给 `passes[0]` 增加 `"stage": "overlay", "blend": "add"`，并把返回值改为 `float4(glow * float3(0.2, 1, 1.6), 0)`。这样未发光处对底图的贡献为零。若保留两个版本，第二个包需要独立 ID 和文件夹。

要在设置页调整线条亮度，在清单顶层添加下列 `parameters` 数组，并将 HLSL 的 `glow` 乘以 `param(0)`。以后调整亮度时无需重新编译着色器。

```json
[
  { "id": "light", "label": "亮度", "min": 0, "max": 2, "step": 0.05, "default": 1 }
]
```

## 清单与文件

`manifest.json` 是严格 JSON，字段区分大小写。未知字段、重复键、注释和尾逗号都会报错。可以在编辑器里将 [Schema](SonicModeManifest.schema.json) 关联到文件名，不要给清单添加 `$schema`。Schema 辅助补全与结构校验，跨字段范围、依赖、文件和预算由[应用校验](../Service/SonicModes/SonicManifestReader.cs)。

| 顶层字段 | 约定 |
| --- | --- |
| `formatVersion`、`kind`、`id` | 必填。版本号为整数 `1`。类型为 `scene` 或 `layer`。ID 使用 `community.作者.作品`，可有更多段。前缀后的各段以小写字母或数字开头，只用小写英文字母、数字和连字符，每段 1–32 字符，总长 ≤96。所有作品共用 ID 空间。 |
| `name`、`author`、`version`、`description` | 前三项必填，均为字符串，长度上限依次为 128、128、64、1024。显示文本请避免控制字符和纯空白。 |
| `passes` | 必填。1–8 个有序步骤，至少一个绘制步骤。主场景必须在 `scene` 阶段绘制。 |
| `parameters`、`textures`、`script` | 可选。至多 16 个数值参数、8 张局部纹理、1 个 `.js` 文件。 |
| `near`、`far`、`fov`、`temporal` | 主场景相机。要求 `0.001 ≤ near < far ≤ 1000000`，垂直视场角 1–179 度，默认依次为 0.1、1000、45。`temporal` 默认 `false`。效果层使用主场景相机。 |

- 参数对象写齐 `id`、`label`、`min`、`max`、`step`、`default`。范围限于 ±1,000,000，默认值在范围内，正步长使 `(max - min) / step` 在 1–10000 内。标签最长 128 字符。参数和纹理的局部 ID 各自唯一，格式均为 `[A-Za-z_][A-Za-z0-9_-]{0,47}`。持久化按 ID，代码按声明顺序取值。发布后保持 ID 稳定，调整顺序时一并修改代码。
- 全部文件平铺于作品目录。被引用的文件名长度 ≤96，首字符限 ASCII 字母或数字，其他字符可另用 `-_.`。禁止 `..`、Windows 保留名、路径分隔符和链接跳转。扩展名用小写。正文使用 UTF-8，可带 BOM，不能含空字符。HLSL 连注释里也不能出现 `#`。每个着色器文件须自包含。
- [目录扫描器](../Service/SonicModes/SonicCatalog.cs)只读取直接子目录中的清单及其引用文件，跳过以点开头的目录。目录最多 128 个作品，读取总量 128 MiB。单个清单 ≤64 KiB，每个 `.hlsl` ≤256 KiB，脚本 ≤128 KiB。作品只提供源码和数据，不加载随包 DLL 或预编译着色器。

## 一帧如何执行

1. 宿主读取音频和参数，运行本帧各包的可选脚本。
2. `scene` 阶段先执行主场景，再按窗口列表顺序执行效果层。社区主场景从黑色和深度 1 开始，自行绘制，跳过「律动山脊」的模拟和绘制。
3. 若时域重建生效，宿主重建到输出分辨率。然后进入 `overlay` 阶段，先画主场景的叠加部分（内置场景在此画粒子），再依次执行效果层。关闭重建时仍执行该阶段一次，尺寸与场景输入一致。
4. 宿主继续完成后处理和显示编码。插件不能绘制或采样 XAML 界面和字幕。

同一包所有 `scene` 步骤必须排在 `overlay` 之前。效果层的上下移动只影响同一阶段内的顺序。比如岚影总会先于星晷执行。

### Pass 选项

每个步骤必须有 `kind` 和 `file`，可选 `stage`（默认 `scene`）和 `reads`（默认空）。所有布尔开关默认关闭。

| `kind` | 作者提供的函数 | 输出 |
| --- | --- | --- |
| `compute` | `float4 update(uint2 id, uint2 size)` | 仅 `scene` 阶段。`write` 指定一张动态纹理，每个合法整数坐标调用一次。没有图形状态或场景颜色、深度输入。 |
| `mesh` | 同一文件中的 `SonicVertex vertex(uint id, uint instance)` 和 `float4 pixel(SonicVaryings v)` | 三角形列表，无背面剔除。每实例 `vertices` 个顶点，默认 3，须是 3 的正倍数。`instances` 默认 1，最大 65536。索引都从 0 开始。 |
| `fullscreen` | `float4 image(float2 uv)` | 宿主绘制覆盖全屏的单个三角形，左上 UV 为 (0,0)，右下 (1,1)。 |

绘制步骤直接输出到当前颜色目标，不写 `write`。`blend` 默认 `replace`，覆盖目标。`alpha` 接受未预乘的 RGB，按源 alpha 混合。`add` 直接累加 RGB，保留原 alpha，亮度要乘在 RGB 上。

| 开关 | 作用与限制 |
| --- | --- |
| `color` | 把当前步骤之前的完整颜色复制到 `sceneColor`，包括先前效果层。只需透明或加法叠加时可省掉这次复制。 |
| `depth` | 采样 `sceneDepth`，不能同一步再测试或写入深度。常规透视深度可按 `near * far / (far * (1 - d) + near * d)` 还原相机空间 Z。 |
| `depthTest` | 启用“小于等于”深度测试，用于几何遮挡。 |
| `depthWrite` | 仅主场景的 `mesh` 可写深度，必须同时启用 `depthTest`。声明 `temporal: true` 时，所有写深度的步骤必须使用 `blend: "replace"`（默认值）。 |

`overlay` 禁止深度采样、测试和写入。需要深度的社区主场景必须包含写深度的网格步骤。效果层一旦需要深度而主场景不提供，宿主会跳过整个包，包括它的叠加部分。可以将依赖深度和通用的效果拆成两个包。

### 局部纹理与历史

每个纹理对象必须写 `id`、`width`、`height`，宽高各为 1–4096 的整数。格式固定为单级 RGBA32F，纹理在一个包和窗口内独立。

- 动态纹理不写 `source`，每帧由且仅由一个 `compute` 步骤写满。`history: true` 开放上一帧。首次运行和重置帧的历史读数为零。不要假设首帧已有有效位置。
- 静态纹理的 `source` 引用 `.bin`、`.f32` 或 `.rgba32f`。文件无头、无行填充，从第一行起逐行排列，每像素四个小端有限 float32，共 `width × height × 16` 字节。可存查找表、坐标或自定义索引数据。静态纹理只读，无历史。
- `reads` 按列表顺序绑定到 `input0` 至 `input7`。同帧动态输入必须已在前面写完，禁止同一步读写同一帧纹理。`"previous.ridge"` 表示上一帧的 `ridge`，只在 `scene` 阶段可用。`overlay` 可以读本帧计算结果。
- 星群的 [spiral.hlsl](SonicModeSamples/community.lightrhymes.murmuration/spiral.hlsl) 把 19 段频谱平滑到 256 个采样点，保存旋臂方向和能量。星云和 24,576 颗星粒共用这张纹理，因此同一频段会同时点亮对应的云带和星尘。
- 潮汐玻璃用 [tide.hlsl](SonicModeSamples/community.lightrhymes.tideglass/tide.hlsl) 将 512 个线性频段映射成 128 个对数频段，读取 `previous.spectrum` 平滑能量。[wave.hlsl](SonicModeSamples/community.lightrhymes.tideglass/wave.hlsl) 再根据 `spectrum` 计算三层浪峰的位置，写入 `ridge`。

## HLSL 接口

宿主为每个入口注入[公共声明](../Effects/Sonic/Community/SonicShaderApi.cs)，按 Shader Model 5.0 编译。请直接使用以下符号，省略寄存器声明、线程组、入口语义和系统输出。`SONIC_OVERLAY` 在叠加阶段为 1，其余为 0。

| 符号 | 含义 |
| --- | --- |
| `clockData` | `float4`，渲染累计秒数、帧间隔秒数（0–0.1）、帧序号、历史重置标志。累计时间与歌曲进度无关。 |
| `viewport` | `xy` 为场景输入宽高，`zw` 为叠加阶段宽高，单位为物理像素。 |
| `lens` | 主场景近面、远面、垂直 FOV **弧度**、时域重建实际生效标志。 |
| `jitter` | `xy` 为输入像素抖动，`zw` 为本帧低频脉冲和流星触发强度。未触发或重置时强度为零。 |
| `band(i)`、`feature(i)`、`param(i)` | 第 i 个线性频段（0–511）、音频特征、本包参数（0–15）。均从 0 开始。底层分别为 `audioBands[128]`、`features[16]`、`controls[4]` 的连续 `float4` 分量。 |
| `uniforms[16]`、`sceneUniforms[16]` | 本包脚本输出与社区主场景脚本输出，元素均为 `float4`。效果层若依赖后者，应与场景作者约定各槽含义。未写入的槽为零。 |
| `builtinView[4]` | 「律动山脊」的相机位置、右、上、前向量，各取 `xyz`。社区主场景下全零。 |
| `sceneColor`、`sceneDepth` | `t0` 为线性 RGBA16F 颜色副本，`t1` 为 0–1 深度。使用前必须声明相应开关。 |
| `input0` … `input7` | `t2` … `t9`，当前步骤 `reads` 声明的 `Texture2D<float4>`。 |
| `linearClamp`、`linearWrap`、`pointClamp` | `s0` … `s2`，线性边缘钳制、线性重复、最近点边缘钳制。计算与顶点着色器可用 `Load(int3(x, y, 0))` 或 `SampleLevel(linearClamp, uv, 0)`。 |

脚本与着色器共享 37 个[特征索引](../Audio/SpectrumAnalyzer.cs)。0–7 依次是 SubBass、Bass、LowMid、Mid、HighMid、Presence、Brilliance、Air，8–14 是 Warmth、Brightness、Sharpness、Smoothness、Density、SpectralCentroid、Energy，15–17 是 MotionBass、MotionMid、MotionTreble，18–36 是从低到高的 19 个分组频谱值（CruiseSpectrum）。

`SonicVertex` 有五个 `float4` 字段。`clip` 和 `previous` 存前后位置，`a`、`b`、`c` 自由传递属性。像素端 `SonicVaryings` 提供 `position`（SV_Position）、`currentClip`、`previousClip` 和透视插值后的 `a`、`b`、`c`。可以用 `SonicVertex v = (SonicVertex)0;` 初始化后逐项赋值。

输出采用线性 RGB。高光可超过 1，宿主包装器将 RGB 限在 0–64、alpha 限在 0–1，计算输出分量限在 ±10¹²。避免非有限数、自行进行 sRGB 或 PQ 编码，以及读取未声明的输入。宿主固定了资源绑定，v1 没有独立的顶点或索引缓冲绑定、任意 UAV、间接绘制或自定义渲染目标。可以按顶点号生成曲面，从局部纹理读网格数据，或用全屏函数自行光线步进。

### 写一个支持时域重建的曲面

[潮汐玻璃](SonicModeSamples/community.lightrhymes.tideglass/) 的 `ridge` 纹理有 193 × 3 个采样点，每行对应一层浪。相邻两点之间的曲面用一个实例绘制，从浪底到浪尖分成 12 格，每格两个三角形。清单中共 576 个实例，每个实例 72 个顶点。`glass.hlsl` 从 `ridge` 和 `previous.ridge` 读取相邻两帧的浪峰位置。

场景阶段的 [water.hlsl](SonicModeSamples/community.lightrhymes.tideglass/water.hlsl) 用两个三角形画近岸水面。此步骤声明 `"color": true`，用水纹偏移后的坐标采样已画好的天空和浪面。水面几何位置固定，倒影随光照和浪形变化，因此水面使用较高的反应遮罩。

叠加阶段的 [spray.hlsl](SonicModeSamples/community.lightrhymes.tideglass/spray.hlsl) 读取本帧的 `ridge`，在能量集中的浪峰上方绘制金色飞沫。用 `viewport.zw` 计算输出像素大小，避免短暂的亮点进入时域重建历史。

1. 主场景声明 `"temporal": true`，设置与投影一致的 `near`、`far`、`fov`，用 `mesh` 测试并写入常规 0–1 深度，近处为 0。`temporal` 表示具备能力，运行时以 `lens.w` 为准。
2. 在 [glass.hlsl](SonicModeSamples/community.lightrhymes.tideglass/glass.hlsl) 中，`clip` 是当前帧齐次裁剪位置，`previous` 是同一物质点在上一帧的齐次裁剪位置。两者均不带 jitter，保留原始 w。镜头若移动，上一帧位置要使用上一帧相机和投影。重置时宿主将上一帧位置替换为当前值。
3. 宿主只给场景网格的光栅位置加抖动，从未抖动的前后位置各除以 w，生成当前到上一帧的输入像素偏移。无需作者再加抖动或计算运动矢量。
4. 时域生效时，写深度的像素入口以 `1 - alpha` 表示反应遮罩。稳定表面返回 1，快速变化的高光适当降低 alpha。该步骤最终输出的颜色 alpha 为 1。只有写深度的步骤更新运动和遮罩。没有可靠对应关系的透明粒子可放到 `overlay`。

若无法提供可靠深度或前后位置，保留默认 `temporal: false`。此时用户选择时域重建会回退到 FXAA。跨帧模拟的 `history` 与时域重建相互独立，例如星群仍能在不启用时域重建时保留粒子状态。

## 可选 JavaScript

`script` 指定普通 QuickJS 脚本，使用全局同步函数。需要编辑器提示时，将 [SonicMode.d.ts](SonicMode.d.ts) 加到本地编辑工程，再标注参数。无需将声明文件放入发布包。

```js
let flash = 0;

/** @param {SonicFrame} frame @param {SonicOutput} output */
function onFrame(frame, output) {
    if (frame.layoutReset) flash = 0;
    flash = Math.max(frame.pulse, flash * Math.exp(-5 * frame.delta));
    output.uniform(0, flash, frame.feature(1), frame.time % 60, 0);
}
```

`frame` 提供 `time`、`delta`、`pulse`、`meteor`、布尔值 `layoutReset`、输入尺寸 `renderWidth` / `renderHeight` 和 `band(i)`、`feature(i)`、`param(i)`。在回调内读取即可。每个窗口的每个包有独立状态，重载后重新初始化。

`output.uniform(index, x, y, z, w)` 写入本包的 `uniforms[index]`。索引为 0–15 的整数，四个分量必须是 ±1,000,000 以内的有限数。每帧开始清零，每次写满四个分量。同帧可供 HLSL 所有步骤读取。

脚本适合平滑触发器和积累镜头相位。避免逐粒子循环或每帧构造大型数组。每个脚本运行时的内存上限为 8 MiB。帧回调的软预算是 2 毫秒，连续 5 帧超出预算或最近 120 帧内累计 20 帧超出预算会触发超时。单帧另设 5 毫秒的超时限制。超时可能导致该版本被隔离。脚本没有文件、网络或设备接口，禁用动态代码编译。GPU 工作量不受这个脚本超时保护。

## 预算与排错

| 项目 | v1 上限与计算方式 |
| --- | --- |
| 每包纹理预算 | 32 MiB。令每行 `R = 16 × width` 字节，动态纹理每行按 `2 × R` 计，静态按 `R + 向上对齐到 256 字节的 R` 计。再乘以高度，累加所有纹理。 |
| 每包调度与绘制 | 计算线程和绘制顶点各 ≤4,194,304。计算按每个输出宽高分别向上对齐到 8 后相乘再求和。顶点按 `vertices × instances` 累加，全屏绘制也算 3 个。 |
| 每窗口颜色副本 | 合计 ≤512 MiB。每个读取颜色的包在每个所需阶段各留一张副本，同阶段多个步骤复用存储，每次读取仍会复制。3840 × 2160 的 RGBA16F 单张约 63.3 MiB。 |

先用小网格和短循环调试。限制全屏采样、粒子覆盖面积和历史尺寸。窗口增加时各自占用资源。这些上限无法约束任意着色器的执行时间，请为循环设定可预测的上界。

- **保存后未切换。** 目录变化会触发重新扫描，也可点「刷新」。清单和引用文件的内容决定版本。编辑尚未完成或新版本失败时，应用可能暂用本次运行中同目录、同 ID 的可用旧版。旧版只保存在内存中。
- **作品无效。** 查看「社区插件」下方的诊断，检查目录层级、重复 ID、文件名与行号、`reads` 顺序和图形状态。渲染器只编译窗口选用的作品。若误放了同 ID 的副本，移出其中一个再刷新。
- **提示颜色副本超出预算。** 可移除读取颜色的层，或减少跨阶段的 `color` 请求。改变窗口尺寸也会触发重试。时域重建后的叠加层始终按输出尺寸申请副本，只降低输入分辨率可能无效。单个窗口超出预算不影响其他窗口。
- **已隔离。** 脚本或编译出错、上次启动作品时应用意外退出等情况可能触发隔离。修复源码并保存后，已选作品会自动尝试新版本。要重试相同内容，请先排除故障，按提示中的作品 ID 和版本确认目标，再点「解除隔离并重试」。刷新不会解除隔离，其他窗口先前显示的重试按钮也不能解除新一轮隔离。
- **同一组合反复发生 GPU 故障。** 宿主会尝试恢复设备。相同版本组合再次出错时，参与运行的作品可能一起被隔离。请核查各包的工作量和硬件环境，再逐个恢复可信版本。
- **停止运行。** 选择「律动山脊」或移除效果层只影响当前窗口。要在所有窗口停用某个作品，请将其文件夹移出 `SonicModes`。作品缺失时，主场景退回「律动山脊」，不可用的层被跳过。窗口保留所选 ID 和参数，恢复可用后会自动切回。
