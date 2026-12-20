# 赛博朋克场景的 DXR 接入契约

本文记录接入前的四场景基线和第五场景的实现约束。路径相对仓库根目录。视觉目标和几何参数见[《赛博朋克场景创意与视觉规格书》](CyberpunkVisualSpec.md)。

## 接入边界

光迹万象是独立 GPU 效果。四个场景共用一套追踪器、字形管线和后处理，旧的 `machi` 名称仍用于内部请求和设置。新场景保留 `VisualEffect = "rayscape"`，子选项取 `FoliaMachiScene = "cyberpunk"`。

| 边界 | 现有入口与接入要求 |
| --- | --- |
| 效果注册 | `Effects/IVisualizerEffect.cs` 的 `EffectRegistry` 使用 `RayscapeGpuEffect.EffectId` 和 GPU 工厂。`Canvas/CanvasPanel.xaml.cs` 管理宿主与可用性。沿用原注册、硬件检测、字幕及窗口设置。 |
| 运行时及存档 | 在 `Model/AppSettings.cs` 的场景白名单接受新值。未知值仍归一到 `auto`。`Model/SaveSetting.cs` 已有同名字符串，默认 `auto`。`Service/DataJsonService.cs` 已双向映射并迁移旧 Folia 的 machi 模式。沿用 `Manager/SettingsJsonContext.cs`，无需新增字段。 |
| 设置和托盘 | `ViewModel/SettingViewModel.Folia.cs` 与 `ViewModel/SettingViewModel.TrayMenu.cs` 共用 `FoliaMachiScenes`。`View/WindowSettingsPage.xaml` 的 ComboBox 依相同顺序追加选项。在 `Strings/zh-CN/Resources.resw` 与 `Strings/en-us/Resources.resw` 同步加 `MachiSceneCyberpunk.Content` 及独立键 `MachiSceneName_cyberpunk`。托盘用后者。 |
| 选景 | `Effects/Folia/FoliaScenePreparation.cs` 的 `FoliaSceneRequest.ResolveMachiScene` 优先使用空闲场景，再调用 `FoliaMachi.Assets.cs` 的 `ResolveSceneId`。后者须识别新 ID，同时在 `Load` 的便利店兜底前分流。建议仅手选进入，保留曲名、艺人哈希模 4 的原有自动分配，以及 `MainWindow.xaml.cs` 和 `Service/ScenePresets.cs` 的已有默认值。 |

## 从歌曲到场景

`Effects/Rayscape/RayscapeGpuEffect.cs` 实现 `IGpuVisualizerEffect`、`IMachiRenderEffect` 和 `IBottomInsetAwareGpuEffect`。接口见 `Rendering/IGpuVisualizerEffect.cs`。由 `Rendering/GpuGraphics.cs` 在 D3D12 工作线程调用 `PrepareFrame` 和 `RecordScene`。重建由 Machi 自管，避免再走一遍通用时域重建。

1. `DesiredScene` 读取歌曲、字体、DPI、尺寸与场景，`RequestScene` 提交准备请求。后台 `FoliaScenePreparation` 先加载几何，再准备 `FoliaTextAtlas` 和 `FoliaModePlan`。检查取消和请求匹配，允许几何先到、占位计划先显示。不要把旧歌或已取消请求的结果装入新场景。
2. `UpdatePreparedScene` 接管匹配的 `FoliaSceneUpload`。字形准备依赖 `FoliaGpuGlyphAtlas.cs` 等公共路径。`PrepareMachiTargets` 根据当前资产安装后端。几何和字形计划的更新频率不同，换歌、字体变化或逐字高亮均不应重新构造同场景几何。
3. `FoliaLyricLayout.FindLine` → `Timeline.FindActive` → `Plan.LyricTarget` 确定目标。无有效歌词时旧计划可通过 `WriteCard` 显示曲名与艺人。新场景须区分无歌、等待和有歌无词，等待期间清空不匹配的字形。底部字幕是用户控制的独立叠加层，不能用它替代世界空间文字。
4. `FoliaMachi.Plan.cs` 的 `WritePanel` 向复用的 `Span<FoliaInstance>` 写入绘制实例。旧路径首先画不透明背景，再排版文字。主区按实物宽高比排版后缩至 320 行。逐字进度、字色和 MSDF 覆盖率由 `Effects/Folia/Shaders/Stage.hlsl` 的 `MachiPanelVS/PS` 处理。

### 四个场景的显示差异

主区共用材质 2。下表尺寸为 `FoliaMachi.Plan.cs` 的布局比例依据。UV 映射见 `Build/FoliaMachi/TownPacker.cs`、`TownSignAtlas.cs` 和 `CruisePacker.cs`。

| ID | 主区宽 × 高 | 其他文字 |
| --- | --- | --- |
| `konbini` 便利店街角 | 5.46 × 2.18 | 译文按 5.20 × 0.44 排版，店招使用曲名、艺人分区。 |
| `station` 加油站停车场 | 4.79 × 2.02 | 译文按 1.22 × 0.37 排版，末区另绘 `WriteStationPylon`。 |
| `kowloon` 九龙城寨酒吧 | 4.20 × 1.80 | 主区仍是实体屏。译文按 3 × 1.1 绘入末区，独立全息几何按笔画透明度测试。 |
| `cruise` 海上邮轮 | 5.40 × 2.15 | 译文按 5.20 × 0.34 排版，艺人单独拉伸适配。船体运动和海面变形各有历史数据。 |

逻辑坐标为 1024 × 560，实际共用纹理为 2048 × 2240、`R16G16B16A16_Float`。`Stage.hlsl` 在光栅化时将横纵坐标分别放大 2 倍和 4 倍。按逻辑半开行区间依次为主区 [0,320)、译文 [320,400)、曲名 [400,440)、艺人 [440,480)、特殊区 [480,560)。`GlyphData.W` 选择分区。主区字形输出预乘 RGB 和覆盖率 alpha。

`RecordMachi` 将 `_panelTexture` 从 PixelShaderResource 转至 RenderTarget、清为透明黑、绘制，再转 NonPixelShaderResource。将 `_textures[3]` 转至 UAV，调用 `MachiDxrBackend.Record(commands, output, lyrics, 0, in frame, actorTransforms, timing)`。随后恢复这两张纹理为 PixelShaderResource，重新绑定图形堆，执行大气、蒸汽、可选 Bloom、镜头与天气。深度与 NeonPeak 在后处理结束时还原为非像素着色器读取状态。

`MachiTrace.hlsl` 中材质 2 正面采样 Lyrics，按 LED 点阵、白色辐亮度基准 24 和日夜光照发光。材质 6 用于副屏，7 将字形叠到 Sign，8 用于全息字形。旧主板参与追踪及间接路径。稳定文字还会限制追踪中的亮度，再由 `FoliaMachi.BoardFaces.cs` 提供最多三个平面投影，`Machi.hlsl` 的 `LensPS` 通过 `BoardRadiance` 补回高光。这部分只影响最终视图，不能作为真实反射证据。

## 新场景的无实体文字

推荐在独立场景文件中构建静态环境和一段带 UV 的弯曲三角网格。曲面只提供射线求交坐标，不绘制底色、边框、灯箱、玻璃背板或屏幕矩形。复用九龙全息路径时应满足以下条件。

- 在独立排版分支写透明底字形，跳过 `WritePanel` 的背景 `painter.Shape`。仅清空 RTV 不够，旧背景会再次填满主区。保留 MSDF、逐字进度和翻译可见性判断。曲面实际宽高比决定排版。主区的 V 应按 `(0.5 + v * 319) / 560` 映射，v 从上到下。旧城镇导出器会把材质 8 自动映到末区，不能直接沿用该映射。
- 让曲面独占 `Actor.Kind == 6` 的连续索引段，三角形材质为 8。现有 `FoliaMachi.Actors.cs` 对其默认返回单位矩阵，保持可见。顶点 UV 为 `NormalUvX.W` 与 `UvY.X`。现有材质 8 的发光为采样 RGB 乘 `float3(.28,1.05,1.27) * 2.8`，底色为零。若需独立调色，优先在新场景字形输入端调整，避免改变九龙。
- `MachiDxrBackend.Geometry.cs` 将 kind 6 的 BLAS 设为非不透明。九龙的曲面使用掩码 1，夜班街口两条字带使用掩码 4，避免强制不透明。不要将曲面混进全城的静态 BLAS，否则会扩大候选命中检查范围。换字只更新纹理。
- `MachiTrace.hlsl::IsTransparentLyric` 用实例首索引、图元序号及重心坐标恢复 UV，材质 8 的 alpha 小于 0.04 时穿透。DispatchRays 由 `AnyHit` 调用 `IgnoreHit`。内联 `Trace` 与 `Occluded` 的 RayQuery 只对通过测试的候选执行 `CommitNonOpaqueTriangleHit`。非时域主射线、反射和阴影都要保留这个判断。夜班街口的时域主射线另见下文。若另设材质编号，须同步以上识别、几何标志和表面求值。
- 新场景关闭 `steadyBoardText`，面数和 `SteadyBoardDiffuseLimit` 均清零。禁用主板亮度补偿，不用镜头贴字或屏幕空间倒影。前景物体应能遮挡笔画，透明空隙能看到背景，反射路径应能再次命中字形。此方案是裁切式发光曲面，不能据此宣称实现了体积散射或连续透明介质。
- `FoliaMachi.Assets.cs` 现有取景会从材质 2 提取主板包围盒。给新场景独立取景锚点、相机和环境参数，避免沿用便利店构图、车灯、天气遮蔽、频谱塔或错误的空闲动作。沿用近远面 0.1 和 200 时需确认新环境没有被裁掉。

## DXR 资源与绑定

下列文件位于 `Effects/Folia/`。五个场景包来自 `External/Folia/Machi/*.machi.br`，由主项目嵌入、Brotli 解压、弱引用缓存。`FoliaMachi.Assets.cs` 读取 MCH4，压缩包内顶点步长 32 字节，索引数须为三的倍数，加载时按追加几何后的顶点和索引缓冲区字节数检查可寻址范围，打包 actor 最多 16 个。静态段在前，actor 段连续覆盖剩余索引。常规类型为 1 至 7，便利店和加油站还支持类型 9 的车轴。车轴段紧跟类型 5 的车身或同车前一根车轴，采用模型空间的轴心和以米为单位的滚动半径 `Axis.Z`。列车仍是独立的类型 5。运行时可将陆地场景的静态玻璃分入类型 0 的独立实例，类型 8 留给邮轮浮标。也可在冷路径构造同等内存对象，保持 `Mesh`、`Indices`、`StaticIndexCount`、`Actors`、灯光、构图点和有效 Sign 纹理契约。

`FoliaMachi.cs` 的 CPU Vertex 顺序存放四个 Vector4，共 64 字节。位置 xyz、材质 w，颜色与增益，法线与 U，V 与材质辅助数据。准备线程在写入车灯参数后通过 `FoliaMachi.VertexLayout.cs` 按位合并相同的颜色、增益、V 和辅助数据，保留浮点位模式。GPU 的 t1 依次存放 PointData、独占的水面 FinishData、共用的 FinishData，每项两个 uint4。PointData 首个 uint4 存位置 xyz 和标记，标记低 6 位为材质号，高 26 位为 FinishData 在整个缓冲区中的绝对序号，第二个 uint4 存法线和 U。玻璃三角形记录用最高位加属性序号直接读取透射颜色。`MachiOcean.hlsl` 只写海面前缀及对应的独占属性。BLAS 按 32 字节步长取 R32G32B32_Float 位置及 R32_UInt 索引。

`MachiDxrBackend.Geometry.cs` 首次录制上传并建立静态及各 actor 的 BLAS，写 UAV 屏障后构建 TLAS。可见性、变换或 BLAS 地址变化时按需更新 TLAS，邮轮海面还需更新变形 BLAS。实例描述每项 64 字节，着色器实例数据另存当前与前一变换、首索引、可见性和运动包围盒。首次提交所在槽安全复用后才释放上传与可回收的 scratch。`MachiDxrBackend.Compaction.cs` 在显存预算充足时按 GPU 回报的尺寸压缩大型刚性 BLAS，更新实例地址并在复制所在槽完成后释放原结构。

### 模型与射线可见性

- 五景按场景 ID 异步加载原始 MCH4，弱缓存按场景共享。旧存档的模型档位和光追代理字段在加载时忽略，重新保存后移除。
- TLAS 的常规模型、水面和夜班街口字带分别使用掩码 1、2、4。相机、反射、反弹、阴影和雾光均可访问完整几何。字带按输出分辨率单独合成时，相机与雾光相机射线排除位 4。陆地雾光缓存另用位 16 查询动态遮挡物。

### 根签名与描述符

`MachiDxrBackend.Pipelines.cs` 的 TraceRoot 和 `MachiDxrBackend.cs` 的 RecordTrace 必须配对。

| 根参数 | 绑定 |
| --- | --- |
| 0 | b0，Camera 常量 |
| 1 至 3 | t0 TLAS、t1 顶点、t2 索引，均为根 SRV |
| 4 | u0 至 u30，追踪信号表，顺序和分量由 `MachiDxrShaders.cs` 校验 |
| 5 | t3 Lyrics、t4 Sign 纹理表，静态 s0 线性钳位采样 |
| 6 至 9 | t5 实例、t6 发光三角形、t7 三角形采样 PDF 或玻璃标记、t8 解析光源 |
| 10 至 12 | u31 内联 PrimaryHits、u32 ReSTIR 储存区、u33 光学像素队列 |
| 13 | t9 表面和 t10 道具的 BC7 纹理数组，静态 s1 重复寻址、最大 8 倍各向异性过滤 |
| 14 | t11 灯面三角形的采样数据，与 t6 共用缓冲的独立区间 |

后端可见堆分两个帧槽，每槽 54 项。相对偏移 0 至 30 为信号 UAV（含雾光），31、32 为歌词和标牌 SRV，33、34 为表面和道具 SRV，35 至 49 为降噪合成输入，50、51 为缩放及原始输入，52、53 为中间与最终 UAV。Resolve 根参数 0 至 4 依次为 t0 至 t14 表、t15 表、t16 表、u0 表、b0。两个常规槽之后另有 31 项光线重建专用追踪 UAV 表，避免回退降噪时覆盖在途描述符。串行渲染选择第 0 槽，缓冲路径按宿主已回收的槽录制。`SurfaceLayers` 和 `PropLayers` 对应场景实际装入的 BC7 材质，数组按掩码中置位的原始层号升序排列，每层保留两张切片和完整的 mip 链。

图形阶段在 `RayscapeGpuEffect.Initialize` 建独立 36 项可见堆，每表 9 项，根参数依次为 b0、像素 SRV 表、b1、b2 实例偏移和 t5 实例缓冲。光照常量起始偏移 768 字节。`MachiPost` 中每个蒸汽源占 11 个 float4，包含位置和流动参数、四组灯光辐亮度及四组平均方向，和 `MachiSteamStride` 配对。切换堆后重绑根签名及表，禁止把图形侧槽号当 DXR 的 t3。

### 常量与编译

- `MachiDxrFrame` 是 CPU 输入，上传布局由 `MachiDxrBackend.Constants` 和 `Shaders/MachiDxrCamera.hlsl` 配对，每槽预留两段，步长由结构体大小向上对齐到 256 字节。保持 row_major 射线基、当前及前一视投影、世界到观察矩阵、内部尺寸、抖动、天光、采样数、反弹数、重建模式及历史标记一致。当前每像素采样默认 1、范围 1 至 16，反弹默认 8、范围 1 至 32。
- DXR 1.1 且 SM 6.5 优先内联，`TracePrimary`、`ShadeSolid`、`ShadeOptical`、`ShadeOcean`、`ShadeResampled` 和 `TraceFog` 使用 cs_6_5。光线重建在 1 spp 且日月两项实际直射辐照度均为零时可用专用内核，保留天空、闪电、局部光和海面。陆地静态玻璃的专用雾光管线可回退到通用 `TraceFog`。低一级能力或通用内联管线不可用时走 lib_6_3，RayGen、Miss、MachiTriangles、FogRayGen 在 SBT 的字节偏移为 0、64、128、192。命中组含 ClosestHit 和 AnyHit，最大递归深度 1，负载 20 字节、属性 8 字节。多次反弹由着色器循环负责。
- `MachiDxrBackend.Fog.cs` 和 `MachiFog.hlsl` 在有独立玻璃、无静态裁切且活动实例数可表示的陆地场景按追踪尺寸每 4×4 像素保留一格。每格 160 字节，含静态散射和深度、128 光源掩码，以及最多 16 组固定位置光源的 24 层遮挡和透射标记。它们附在 `PrimaryHits` 尾部。切换海陆时重算容量，海面不分配该缓存。
- 内联 `TraceFog` 的每个 8 × 8 线程组按棋盘格相位排列。1 SPP 时每格每盏局部灯取 3 层，权重乘 8。每个 4 × 2 邻域覆盖 24 层，每层取一个灯面相位。`FogScatter` 用 5 × 3 点插值，在等深处给八种组合相同权重，避免四列周期的条纹。预采样和缓存仍用原始层号。更高 SPP 恢复每格 24 层，切换 SPP 必须清除缓存。
- 机位、焦距、雾密度、光照条件或动态遮挡范围变化时作废缓存。固定机位也要逐格匹配深度。完全静态的散射合并复用，可能经过活动物体的光路按需重测，带颜色的玻璃透射、变化的发光文字及移动光源保留实时求值。超过槽位的光源仍完整计算。移动镜头与普通雾光回退路径不读缓存。
- `Rendering/ShaderCatalog.cs` 收录图形、双追踪路径及 cs_6_0 的 Resolve、ResolveRaw、ResolveScale 等入口。`WinExSpectrumTest.csproj` 引入 `Rendering/ShaderAssets.targets`，`Build/ShaderPrecompiler/ShaderPrecompiler.csproj` 与运行时共用 `ShaderCompiler`、拼接源码和嵌入资源。新增入口须同步目录及两边资源，若改根签名、资源布局或固定状态，要更新相应 `GpuPipelineCache` 版本键。复用材质 8 无需新增入口。

### 1 SPP 的采样约定

- `Sampling()` 集中设置采样预算。输出的深度、运动和降噪信号仍由 `TraceGuideMode` 决定。多采样保留原有预算，1 SPP 的次级命中使用预滤材质和海面法线，海水体散射评估两个光盘位置，远海高光仍用八个。相机与玻璃光路首个可见表面使用完整材质。
- 陆地内核要求没有海面材质且 `OceanParams` 全零。透明裁切检查覆盖所有几何，包含主相机排除的字带。RR、NRD 超分和无降噪超分只在日月两项直射辐照度均为零时使用省去光盘的内核。无 ReSTIR 储存区时 NRD 的实体着色必须走普通管线。
- 内联 `TracePrimary` 预计算当前帧的发光三角形样本。无降噪模式的实体主表面和玻璃端点保留逐像素直接抽样。车厢局部灯在所有模式下都逐像素抽样。仅 ReSTIR 重建上一帧的候选。表长为零或走 DXR 1.0 时直接采样。RR 失败重录时清零表长，雾光表读写偏移必须一起切换。
- 先记录次级命中、自发光与水体散射，再独立抽样非玻璃表面的剩余光照。散射后终止使用独立的逐像素随机数。提前排除必然终止的路径和散射后判断共用这次随机数并按存活率补偿。
- RR 与 NRD 用 2 × 2 分层抽样湿面波瓣，光源与 BSDF 的多重重要性权重必须计入选择概率。NRD 保留湿面反射命中距离引导。无降噪分别采样湿面的漫反射和镜面反射。玻璃两侧的运动、天空和自发光都保留，只有 RR 按权重抽取一个端点继续估算光照。

| 模式 | 局部射灯样本 | 玻璃端点光源样本 | 次级光照最低保留概率 | 后续反弹存活上限 |
|---|---:|---:|---:|---:|
| RR | 2 | 2 | 25% | 24% |
| NRD | 2 | 2 | 40% | 32% |
| 无降噪配时域超分 | 4 | 4 | 85% | 52% |
| 无降噪且无时域超分 | 8 | 4 | 100% | 52% |

- 启用景深和时域重建时，`CenterPostDepth` 让后处理使用像素中心的可见表面深度。内联路径在 `TracePrimary` 写入，DXR 1.0 在着色时写入。雾光和降水复用此深度。灯光遮罩仍按抖动偏移采样。RR、NRD 超分和未降噪超分都用带抖动的 `ReconstructionDepth` 配对各自的运动向量，未降噪路径保留真实表面深度。
- 低采样率会增加间接光的方差。运镜验证重点看湿路小字的倒影、车灯半影、橱窗内的高光和船舷亮窗。另查前景轮廓穿过焦平面时，景深在半径 3、6 和 12 个输出像素处切换采样量的过渡。

## 夜班街口的实现边界

- [Blender 建模与导出脚本](../Build/FoliaMachi/cyberpunk.py)写出 1,189,303 个静态三角形，以及排风扇、列车和字形三个连续区间，共 1,260,315 个三角形。[打包与复现步骤](../External/Folia/Machi/README.md)使用 `pack-cyberpunk`。运行时读取嵌入的 MCH4 场景与 PBR1 材质数组，无需安装 Blender 或 MCP。
- `FoliaMachi.Cyberpunk.cs` 定义取景、列车时序和雨檐。`FoliaMachi.SteamData.cs` 保存各高度的蒸汽光照。`FoliaMachi.Actors.cs` 更新排风扇、列车和字带的实例变换。两条字带共用一个允许透明测试的 BLAS。进退场由播放时钟控制 TLAS 实例，词级回弹与扫色写入同帧字图，不重建 BLAS。跳播直接取目标姿态，暂停时冻结歌词动画。
- `Plan.WritePanel` 只写主区和译文区，前奏使用主区显示曲名和艺人。切歌时清空旧字，同一歌曲的视口改变时沿用现有排版直至新计划就绪。主区与译文共用材质 8，由辅助坐标 `UvY.Z = 6` 区分本景。字隙在主射线、遮挡和反射中都可穿透。此景不启用主板平面补光。
- 超分或光线重建时，主射线与雾光相机射线排除字带实例掩码 4。反射、间接光和阴影继续读取同一张字图。`TidegateLyricsVS/PS` 在大气合成后、蒸汽和泛光前以输出分辨率绘制两条曲面，按场景深度遮挡，覆盖率供景深和降水使用。表 2 的 t6 绑定字图，`BoardFaces[0].Plane` 保存字带平移与灯光强度。修改建模脚本 `lyrics()` 的几何或图集布局时同步这两个入口和 `WeatherPS`。
- `MachiTrace.hlsl` 中材质 22 使用 `MachiMaterials.hlsl` 中以米为单位采样的沥青扫描纹理，车辙与路缘汇水后走湿面反射，材质 23 读取现有频谱的 19 个频带。`BoardLighting.w` 标记本景的焦内笔画保护。追踪管线键使用 `root-v26/materials-v4/area-lights-v3/optical-queue-v2/triangle-info-v4`，SBT 和最大递归深度保持不变。

### 四景的音乐映射与街口接入

基线取自 `FoliaMachi.SpectrumDisplay.cs`、`MachiSpectrumMotion.cs`、`MachiNeonMotion.cs` 和 `MachiTrace.hlsl`。四景都用空间位置表示频率、亮起的范围表示幅度，附加通道各有区别。

| 场景 | 可观察的频谱 | 附加映射 |
| --- | --- | --- |
| 便利店 | 三面塔顶，材质 20，19 列连续填充高度，七行灯缝 | 琥珀至青绿的固定频率配色 |
| 加油站 | 雨棚前沿，同一材质与列高算法 | 琥珀至蓝的固定配色，立柱灯芯另有 HDR 高光 |
| 九龙 | 女儿墙，同一材质，粉至青 | 材质 21 的七扇窗按 19 带幅值平方之和做对数映射，依次亮起 |
| 邮轮 | 舷侧 19 列、五层舱窗，从底层向上点亮 | 首尾各四列取分组最大高度。另有低、中、高及地标四路瞬态色移 |

夜班街口将 19 列五层主表、两侧四列峰值和七格总电平排在轻轨桥的外侧检修槽上。夜宵铺与换电柜的檐灯分别绑定 19 带，使用低频与高频瞬态。内部保留原有的 Tidegate 接口名和场景 ID。静态霓虹、文字和相机不受全局音量驱动。

- **列高**　`RayscapeGpuEffect` 每帧复用同一份特征和发布序号。`MachiSpectrumMotion.Update` 将 `CruiseSpectrumStart` 起的 19 带乘以 `FoliaMachiNeonStrength` 后对数压缩、平滑为 0–5。第 i 列使用 `Spectrum[i / 4][i % 4]`，连续填充时除以 5，分层时与该层起点比较。`Spectrum[4].w` 是整组活动度，仅调制音乐增量。
- **分组峰值与响度**　次级灯组可复用 `CruiseEndSpectrum` 的四个最大列高，依次覆盖 [0,4)、[4,9)、[9,14)、[14,19)。独立的连续灯段用 `KowloonWindowLoudness` 的 0–1 总能量读数。两者分别表达频段峰值和全带功率，不能互换。
- **色移**　选定灯组可读取 `CruiseNeonColorShift`。`MachiNeonMotion` 跟踪 `MotionBass/Mid/Treble` 相对基线的突增和综合地标响应。恒定输入时颜色应回落，即使频谱柱仍亮着。按通道需求启用上述计算，复用现有 b0，保持邮轮海面、九龙窗户和本景几何分支独立。切景重置包络，禁止沿用上一景的峰值。
- **发光与辉光**　材质 23 保留 MCH4 的 `OverlayU = 频带号 + 1`，0 表示无单带绑定。新增灯组或段号时，在导出、`ReadVertices` 和着色器中统一编码，同一三角形的离散标签一致。核对 `InitializeEmitters` 的平均权重，实际命中按当前帧求值。HDR 的 `NeonPeak.x` 表示灯芯覆盖，Bloom 扩散高亮，二者都不提供音频峰值。关闭 Bloom、使用 SDR 时也必须看清柱高变化。

### 音乐映射离屏验收

固定时间、相机、曝光、天气、随机种子和历史起点，使用下节约定的无采集探针。每次对照只改变合成特征，持续递增发布序号至包络稳定。先在 Bloom 前回读灯组区域，再单独检查最终合成。记录实际覆盖的镜位、灯组和追踪路径。

1. 强度为 1，依次仅激励第 0、9、18 带，比较幅值 .002 和 .065。主灯列的响应位置应分离，强输入点亮范围更长。检查运镜两端与中段，确保频率顺序可辨且高亮不遮字。
2. 用 3/4、8/9、13/14 跨组单带验证四组峰值边界。保持单带最大值 .01，从一带扩展到同组四带，组峰值应不变，总功率表应上升。保持列高输入不变，分别注入低、中、高瞬态，核对指定灯组颜色的变化与回落。
3. 静音、停止发布至少 .25 秒、强度归零和切景分别验证。超时后柱高与活动度逐渐衰减，色移复位。强度为零时音乐贡献立即归零，基础照明保留。固定相位比较灯面及路面积水中的倒影，排除慢波和镜头移动造成的误判。

## 切换、释放和验证

- `RayscapeGpuEffect.Resize` 按 `MachiTraceSize` 更新追踪尺寸和重建，按目标尺寸重建阶段纹理与 Bloom。固定歌词纹理独立于窗口尺寸。切换几何时由 `ReplaceScene` 处理场景资源，复用可用管线。相机跳变、切换或重建时重置历史，保留无抖动的当前到上一帧运动向量。降噪、RR 与原始路径均要能处理新场景，沿用失败后 classic 回退与重新请求逻辑。
- 仅渲染线程在队列安全边界替换或销毁 GPU 资源。`DisposeMachiPipeline` 还处理迟到的准备任务。`MachiDxrBackend.Dispose` 依赖调用方排空队列，再释放尺寸资源、映射、场景、命令列表引用、持有对象和设备引用。暂停和取消均不能充当栅栏。UI 不等待 GPU 或同步 Join。
- `GpuDeviceLease` 管理共享 NGX 会话。`Native/Reconstruction/Reconstruction.cpp` 为 DLSS 光线重建开启 `FreeMemOnReleaseFeature`，让 `DisposeRayReconstruction` 销毁特定尺寸的实例时释放对应显存。其他窗口可以继续使用同一设备。核对这一行为时要重建原生桥，并分别测试重复尺寸、连续新尺寸和最后一个窗口退出。
- 在加载或调整尺寸时准备几何、排版缓存、实例和光照数组。每帧复用 32768 个实例的容量与映射缓冲，预留字幕空间。只读已有音频快照，避免闭包、装箱、字符串、LINQ、集合复制、磁盘读写及建管线。分配结论需预热后测量。
- 静态核对设置、托盘顺序、两套资源与旧存档。验证 x64 构建及正式预编译，触及序列化、反射或原生封送时执行 Release NativeAOT 发布。`doc/verification/HdrProbe` 的 `--machi-astronomy` 仅检查天文逻辑，不能证明场景光追正确。
- 独立离屏探针放在已忽略的 `.tools/` 专属目录，使用 `new SpectrumAnalyzer(captureAudio: false)` 和合成输入。固定相机与采样，比较空纹理、笔画和遮挡三组，在镜头阶段前回读主视图及反射区域。验证空隙穿透、反射随字形变化、前景遮挡、无矩形底板，并记录实际执行的追踪分支。再测换歌、跳播、无词、窗口尺寸、快速切换回四个旧景、准备中退出、重复释放与稳态分配。记录结果后清理可重建产物。
- 离屏耗时不代表实际呈现帧率。实机显示、HDR 观感、运动清晰度、DPI、设置与托盘交互交由用户验收。
