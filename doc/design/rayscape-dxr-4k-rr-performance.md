# 光迹万象 DXR 性能改造计划 · RTX 5070 Ti，4K，DLSS RR 50%，关闭 FG

2026-12-15 · 源码基线 `398ac62` · 本文保留实施前的设计与基线分析。实际改动、离屏数据及待验收项见[执行交接](rayscape-rr-handoff.md)。

**先查相邻帧间 GPU 是否在等 CPU，再优化耗时最长的 GPU 阶段。** 当前真实帧路径在 Present 后等本帧 GPU 完成，下一帧才开始准备。若时间线证实这段串行执行让 GPU 等 CPU，首选在同一条 Direct 队列上提前提交下一帧追踪，把 CPU 等待移到调用 RR 之前。若 GPU 已连续工作，优先改追踪或 4K 后处理。双队列留给确有并行余量的场景。

## 1. 本机目标和验收口径

| 项目 | 固定条件或读数 |
| --- | --- |
| 本机 | GeForce RTX 5070 Ti，驱动 617.14，驱动报告显存 16,303 MiB，Core i5-13600KF，Windows 26H2 构建 26300.10251。正式测量用 D3D12 设备 LUID 核实适配器，记录本地显存预算和其他 GPU 负载。 |
| 功率 | 本机 `nvidia-smi` 报告默认、请求、实际生效上限均为 **300 W**。350 W 是可设置上界。保持现有功率、频率、驱动和散热设置。将用户所说的满 TDP 按整卡功耗达到生效上限统计。 |
| 分辨率 | 单窗口 `rayscape`。输出物理像素 **3840×2160**，光迹万象有效缩放 **50%**，追踪输入 **1920×1080**，共 2,073,600 像素。单独核对交换链、RR 创建尺寸和 Evaluate 子矩形。 |
| 重建与调度 | 显式 `FoliaMachiDenoiser = "dlss-rr"`，`MachiDlssFrameGeneration = false`，`RefreshRate = 0`。为测极限吞吐，主测假设关闭 VSync，节能、静音降频和遮挡暂停均未触发。保留用户策略和原有开关。 |
| 画质对照 | 未指定参数按 1 SPP、最多 8 次反弹、55 mm、景深/色散/泛光开启。固定输入和镜头轨迹。先测 SDR，HDR 单列。禁止通过改变射线预算、缩放、模型、特效或增加无效工作获得成绩。 |

目标是同画质下尽可能多地完成和提交真实帧，同时争取 **100% GPU 利用率和 300 W**。按 [NVIDIA 的指标定义](https://docs.nvidia.com/deploy/nvidia-smi/index.html)，利用率反映采样窗口内 GPU 有工作执行的时间占比，平均功耗反映过去一秒的整卡功率。两者均为设备级指标，不能据此推断 RT、SM、Tensor 同时饱和。

- **原始目标单列**。逐场景报告利用率均值、P5、100% 样本占比，平均板功耗、P95、最大值，以及同一采样点 `U = 100% 且 Pavg ≥ 300 W` 的占比和最长连续时间。对齐采样时刻仍有窗口差异。单点峰值不能证明持续满载。
- **工程判断**。建议把连续 60 秒平均利用率 ≥98%、平均功耗 ≥285 W 标为接近满载，原始目标未达到的部分照实列出。另报功率限制与温度限制的触发比例、频率及温度走势。若 GPU 连续执行且功耗较低，优先检查分支发散、访存延迟和可重叠的计算。若先触发功率限制，比较每张完成帧消耗的能量和真实吞吐。
- **吞吐分三列**。离屏完成量按已结束的真实帧数除以含末尾排空的墙钟时间计算。应用成功提交量只计 `Present == S_OK`。实际显示量、重复、丢弃和显示延迟由用户用显示时间线验收。三者独立报告。

## 2. 当前管线和证据

| 位置 | 当前行为与影响 |
| --- | --- |
| [CanvasPanel](../../Canvas/CanvasPanel.xaml.cs#L454)、[设置](../../Model/AppSettings.cs#L335)、[策略](../../VisualizerWindowManager.Policies.cs#L109) | 窗口尺寸乘 DPI 后向上取整。光迹万象默认启用独立画质，默认比例为 67%，仅改全局比例可能无效。节能、电池策略或启用静音降频后无信号超过 15 秒，都可能使无限档变成 30。检查传给工作线程的 `EffectiveRate`。 |
| [GpuRenderer.Run](../../Rendering/GpuRenderer.cs#L294)、[GpuFramePacer.Wait](../../Rendering/GpuFramePacer.cs#L58) | 正常无限档无需定时等待。未出画面等情况下的 120 Hz 轮询用于等待准备完成。关闭 VSync 的正常真实帧也会跳过交换链槽位预等待。 |
| [GpuGraphics](../../Rendering/GpuGraphics.cs#L334)、[通用流水线](../../Rendering/GpuGraphics.Pipeline.cs#L18) | Rayscape 自管重建，通用双帧路径要求 `_temporal != null` 且效果实现 `IBufferedGpuEffect`，此处均不满足。直接接入通用 SR 会混淆抖动、尺寸和历史所有权。 |
| [RayscapeGpuEffect.RecordMachi](../../Effects/Rayscape/RayscapeGpuEffect.cs#L988)、[MachiDxrBackend.Record](../../Effects/Folia/MachiDxrBackend.cs#L553) | 上传与 1024×560 歌词面板 → 几何、灯光 → 路径追踪及按需 480×270 雾光 → DLSS RR → 4K 大气、世界歌词、蒸汽、泛光、镜头、雨雪 → SDR 肩部映射或 HDR 复制、底部字幕 → 宿主 RGB10 编码。 |
| [追踪管线选择](../../Effects/Folia/MachiDxrBackend.Pipelines.cs#L48)、[实际派发](../../Effects/Folia/MachiDxrBackend.cs#L772) | 优先 DXR 1.1 + `cs_6_5` 内联查询，创建失败可走 `lib_6_3` 的 DispatchRays。RR 成功时 `resample = false`，不执行 NRD 专用 ReSTIR、SIGMA、常规 SR 或宿主 FXAA。 |
| [RR 桥接](../../Native/Reconstruction/Reconstruction.cpp#L447)、[Evaluate](../../Native/Reconstruction/Reconstruction.cpp#L541) | 随库 `nvngx_dlssd.dll` 为 310.9.1.0。模式 6 在 0.5 比例下选 MaxPerf，RR preset 为 Default。沿用低分辨率运动、硬件深度、线性 HDR 和打包粗糙度。普通 DLSS SR 的 J/K/L/M 选择不能证明 RR 使用了哪个模型。 |
| [提交](../../Rendering/GpuGraphics.cs#L594)、[录制入口](../../Rendering/GpuGraphics.cs#L698) | `RecordComposition → Submit → SignalGpu → PresentSynchronizedRealFrame → WaitForGpu(rendered)`。下一帧 `PrepareFrame` 后，`BeginCommands` 还会检查最近 fence，再复用唯一 allocator。第二次通常已经满足。只删帧尾等待既不能解除所有串行点，还会让 CPU 提前覆盖上传区。 |
| [交换链](../../Rendering/GpuGraphics.Presentation.cs#L12)、[返回值](../../Rendering/GpuGraphics.cs#L670) | Composition + FlipSequential，双背缓冲，最大帧延迟 2。VSync 关时使用间隔 0、DoNotWait，支持时加 AllowTearing。普通 DXR 的一次重试依赖 VSync 节流，目标工况不走该重试。`WAS_STILL_DRAWING` 和其他状态码分别统计，见 [DXGI 呈现标志](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-present)。 |

**尚无当前工况的性能基线。** [早期町景记录](folia-four-scenes-and-machi-dxr.md#L21)的 RR 时间只覆盖旧场景 1080p 追踪与降噪。[已有 4K 分段测试](../verification/reconstruction.md#L155)测的是音域回响。现有 [AA 计时](../../Rendering/GpuGraphics.Timing.cs#L120)约每 250 ms 抽样一次，调试层的 GPU 等待记录 CPU 等 fence 的时间。长等待可能恰好说明 GPU 正忙。

## 3. P0 先测出性能损失发生在哪里

**先测现有离屏路径。** 复用正式的场景、录制、原生桥和最终编码路径，输出到同格式的离屏 RGB10 目标，跳过窗口绑定和 Present。串行基准仍保留原帧尾等待。探针以首张成功完成的 RR 帧作为预热起点，单独提供就绪信号，避免依赖真实交换链回调。每次实验在独立的 `.tools/` 目录中执行，使用 `new SpectrumAnalyzer(captureAudio: false)`、合成特征、固定歌曲/歌词、固定环境时钟与随机序列。禁止在测量循环内逐帧等待回读、写日志或创建对象。

1. **核验路径**。每段记录构建、适配器、实际尺寸、`UsesInlineTraversal`、SPP、反弹、场景时间、HDR、`MachiStatus` 和 FG 状态。进入稳态后，每张有效帧要求 [RR 成功计数](../../Effects/Folia/MachiDxrBackend.RayReconstruction.cs#L82)递增一次，返回值为 0，FG 求值为 0。RR 成功时宿主 `Reconstruction.Active` 可为 Off。出现回退、SDK 上下文重建或意外历史重置时，保留失败记录并单独复测。
2. **CPU 时间线**。用同一个时钟记录帧开始、读音频与准备、追踪录制与提交、进入 NGX 锁前后和 Evaluate 返回、后处理录制与提交、等帧槽、等 SDK、重建资源。呈现版另记限速、等交换链槽、Present 耗时和 HRESULT。等 fence 前后均采时间，避免把等待计入 CPU 工作。
3. **GPU 时间线**。按帧槽预分配 timestamp 和 readback 区，fence 完成后再消费。分别标记面板与上传、海面位移/BLAS、TLAS、TracePrimary、Solid、Optical、Ocean、Fog、RR、Atmosphere/歌词/蒸汽、Bloom、Lens、天气、字幕与输出编码。额外标记每批命令的首末时间。按队列取频率并周期性校准 CPU/GPU 时钟，方法见 [D3D12 时间戳](https://learn.microsoft.com/en-us/windows/win32/direct3d12/timing)。用无插桩版本复核总耗时。
4. **负载与功率**。独立采样器每秒记录 `utilization.gpu`、`power.draw.average`、`enforced.power.limit`、图形/显存时钟、温度、显存和 `clocks_event_reasons` 的功率与热限制。保留不支持字段的 N/A。用 PIX 或 Nsight Graphics 时间线归因应用队列、驱动调度和外部负载。着色器另看有效线程比例、寄存器与溢出、缓存命中、显存吞吐和 RT/SM 活动，计数器采集与吞吐测量分开。
5. **配对实验**。先测夜班街口雨夜运镜、邮轮白天运镜、便利店晴夜固定镜头，再覆盖加油站、九龙及雾、雪。固定步长对照同一段输入，先预热至 RR 稳定且至少 120 帧，按 A/B/B/A 交替，先试跑选定帧数，使每段帧数相同且至少持续 60 秒，末尾排空。另做 10 分钟热稳态复测。首帧、切景和失败恢复单列。报告各场景配对差、波动、完成间隔 P50/P95/P99，不把不同场景混成一个均值。

### 用数据选择下一步

| 观察结果 | 后续行动 |
| --- | --- |
| 队列在相邻帧间停顿，且下一批命令尚未提交 | 做 P1。若确认可消除的空档占总时长比例为 g，其他成本不变时，仅消除空档的理论吞吐增幅上界为 `g / (1 − g)`。例如 g 为 3% 时约为 3.1%。 |
| 队列连续，某段追踪或 4K 后期占用显著 | 直接做 P2 对应项。若 RR 独占大头，测其输入输出屏障与实际 Evaluate，再判断 P3 能否重叠。 |
| 队列有工作，执行却停滞 | 结合队列依赖、资源屏障、背缓冲可用时刻和其他进程占用查因。跨队列以校准后的重叠区间和完成节拍为准，不能相加各段耗时。 |
| 离屏快，应用提交或显示偏低 | 走 P4。先核实策略限速和 DXGI 返回码，再判断是否受桌面合成节奏限制。 |

## 4. P1 让 CPU 提前准备下一帧，保留 RR 同步

[同机普通 DLSS 的历史回归](../verification/reconstruction.md#L340)曾在下一次 CPU Evaluate 与上次 GPU dispatch 重叠时出现闪烁，仅加队列间等待仍有差异。这份证据针对 SR，尚未证明 RR 有相同行为。首版保留单个有序 RR 上下文、渲染线程调用和 [NGX 全局锁](../../Native/Reconstruction/Reconstruction.cpp#L86)。同一上下文再次 Evaluate 之前确认前次 GPU 求值已完成，等待放在锁外。

### 两个槽，一条 Direct 队列，每帧两批命令

仅在 **稳定的 Rayscape、RR 已成功、FG 未请求、无限档且 VSync 关闭** 时试用。首次创建、资源上传、首帧 Ready、回退和切换期间沿用原串行路径。新增独立的 Rayscape 录制入口，宿主控制提交与 fence，效果控制场景和重建。保留原 `RecordScene` 复用相同阶段作为对照和回退。

```text
当前 CPU    准备并提交 N → Present → 等 N 完成 ───────────→ 准备 N+1
当前 GPU               追踪 N → RR N → 后期 N → 空档？ → 追踪 N+1

计划 CPU    提交 B(N) → Present → 准备并提交 A(N+1) → 等 B(N) 完成 → 录制提交 B(N+1)
计划 GPU    B(N) [RR → 后期 → 编码] → A(N+1) [面板 → AS → 追踪] → B(N+1)
```

1. 将 [RecordMachi](../../Effects/Rayscape/RayscapeGpuEffect.cs#L988) 和 [Record](../../Effects/Folia/MachiDxrBackend.cs#L553) 在 `RecordTrace` 结束、`TryRayReconstruction` 之前拆分。A 包含面板、几何、灯光、追踪和雾光。B 包含 RR、必要回退、后期、字幕及最终编码。A 结束时导引资源处于可读状态，B 重新绑定所需管线和描述符。将输出 UAV 的切换推迟到 B。
2. 在 `PrepareFrame` **之前**获取可写帧槽，只等本槽退役值。先提交 A 并记录覆盖 A 的 fence，再在工作线程等上一帧 B 的 fence，随后调用本帧 RR。此时 GPU 可执行已排队的 A。首版不再细拆 RR 和后期，只有证实等待影响吞吐时再测单独的 RR 完成信号。
3. B 提交后 Signal，保存本槽退役值，再执行 Present。稳态移除帧尾 CPU 等待。新路径使用各槽独立的命令分配器与列表，避开会等最新 fence 的 `BeginCommands`。维护、尺寸变化和读回保留完整排空。遵守 [命令分配器复用条件](https://learn.microsoft.com/en-us/windows/win32/api/d3d12/nf-d3d12-id3d12commandallocator-reset)。
4. 槽号、采样序号和 `CurrentBackBufferIndex` 独立。B 提交时按顺序推进一次相机、演员前帧变换、采样序列和 jitter。Present 暂忙时不重复追踪或二次推进。A 已提交而 B 未提交时，按 A 的 fence 收尾，废弃未提交的历史并在恢复时 reset。暂停、退出、设备丢失和取消都要覆盖这个中间状态。

### 资源改造清单

| 资源与代码位置 | 首版处理 |
| --- | --- |
| [后端帧槽](../../Effects/Folia/MachiDxrBackend.cs#L57)、[调用处](../../Effects/Rayscape/RayscapeGpuEffect.cs#L998) | 后端已有两槽，调用处写死 0。贯通槽号到 CBV、描述符、实例描述、变换、灯表、查询区和命令列表。保留每槽两份追踪常量供失败重追。按槽和阶段缓存命令列表接口，避免 A/B 切换反复 QueryInterface。 |
| [效果上传区](../../Effects/Rayscape/RayscapeGpuEffect.cs#L215)、[绑定](../../Effects/Rayscape/RayscapeGpuEffect.cs#L1139) | 为 `_constants`、`_instances` 分槽，CPU 写指针和 GPU 地址同步偏移。实例每槽上限为 32,768 × 112 B，即 3.5 MiB。灯光常量现有第二段供 FG 天气使用。静态天气布局只在切景时写，预先初始化两槽或从 CPU 模板复制。RR 后才确定的深度偏移和天气标记放在 B 独享的常量区，不能改写 A 已提交的 CBV。 |
| [后端几何](../../Effects/Folia/MachiDxrBackend.Geometry.cs#L393)、导引纹理和后处理 | 同队列按顺序使用的 GPU 专有资源先共享，保留必要的状态转换、TLAS/BLAS 与 UAV 屏障。初始上传和 scratch 依据实际完成值释放。宿主场景仍可用单份，独立维护 DXR 槽号，避免误选 [音域回响的第二张场景纹理](../../Rendering/GpuGraphics.cs#L42)。 |
| [图像分块与字形批次](../../Effects/Folia/FoliaSceneUpload.cs#L25)、[场景安装](../../Effects/Rayscape/RayscapeGpuEffect.cs#L555) | `Advance` 复用映射上传区，`CompleteAfterFence`、图集扩容、旧纹理释放和 SRV 重写都依赖前帧完成。将资源安装与稳态准备分开，后台结果到达时先暂存，工作线程排空后再安装。上传结束后恢复双槽。 |
| [后端替换](../../Effects/Folia/MachiDxrBackend.Geometry.cs#L69)、[失败恢复](../../Effects/Folia/MachiDxrBackend.cs#L666) | 切景、切比例、暂停、HDR/FG 切换、泛光启停、重建缓存、销毁都在安全边界处理。RR 失败保留原有重追与 NRD/ResolveScale 回退，保护失败命令引用的资源到 fence 完成，退出双槽，下一帧重置历史。首帧成功提交并完成后才发布 Ready，忽略过期请求。 |

P1 只重叠 CPU 准备与 GPU 执行。同一队列上的追踪、RR 和后期仍有序。若额外提交成本抵消空档收益，保留串行路径。

## 5. P2 按 GPU 分段成本优化

### 五景可直接验证的派发浪费

按 [MCH4 格式](../../Effects/Folia/FoliaMachi.Assets.cs#L30)只读解压仓库中的五份 [场景包](../../External/Folia/Machi/README.md)，校验长度和索引范围，按每个三角形首顶点的材质统计，与 [TracePrimary 的分类](../../Effects/Folia/Shaders/MachiTrace.hlsl#L1958)一致。下表不含运行时追加的频谱结构和浮标。三角形数无法预测屏幕覆盖率或射线成本。

| 场景 | 包内三角形 | 玻璃/池水 1、18 | 海面 17 | 镂空歌词 8 |
| --- | ---: | ---: | ---: | ---: |
| 便利店街角 | 338,862 | 1,860 | 0 | 0 |
| 加油站停车场 | 387,212 | 8,568 | 0 | 0 |
| 九龙城寨酒吧 | 333,894 | 36 | 0 | 2 |
| 夜班街口 | 514,835 | 432 | 0 | 128 |
| 海上邮轮 | 558,974 | 20,292 | 131,072 | 0 |

[内联循环](../../Effects/Folia/MachiDxrBackend.cs#L792)在 1 SPP 时对 Solid、Optical、Ocean 各派发 240×135 组。每组 64 个线程。[ShadeScene](../../Effects/Folia/Shaders/MachiTrace.hlsl#L1980) 先读 16 B 的 `PrimaryHits`，分类不符再退出。因此陆地四景的 Ocean 每帧有 **32,400 个组、2,073,600 次分类检查，全部退出**。按源码计一次全屏命中记录读取约 31.6 MiB，实际显存流量受编译和缓存影响。

**第一项独立实验**。在场景装入或替换时，按全部有效三角形预计算材质类别存在位。缺少 17 时仅跳过内联 `ShadeOcean`，确保未命中天空仍交给 Solid，保留邮轮海平线及解析远海。用五景含来回切换的导引和颜色回读验证。各景均有光学材质，仍需保留 Optical。现有镂空歌词只在演员内，五包的静态几何已可标记 Opaque，暂不重拆静态 BLAS。

### 再按实测排序，每项单独 A/B

| 触发证据 | 改造和否决条件 |
| --- | --- |
| Optical/Ocean 空组比例高，分类耗时明显 | 在 TracePrimary 按 8×8 生成材质位掩码。先试每组一次掩码查询，再试 GPU 紧凑 tile 列表和间接派发。混合 tile 可进入多个列表，仍按逐像素分类唯一写回。预分配最坏容量，处理边缘线程、计数清零、UAV 屏障和参数状态。列表与同步开销超过收益就撤回。保留 4 SPP 以上的 4×4 光学分组逻辑。 |
| Solid 或 Optical 寄存器压力、分支发散或长尾明显 | 试编译 RR + 1 SPP 专用入口，固定导引模式、禁用 ReSTIR 分支、简化采样循环，保留动态反弹上限。对照反汇编、寄存器、溢出和阶段时间。保留 [湿地双波瓣](../../Effects/Folia/Shaders/MachiTrace.hlsl#L2283)、[玻璃反射与透射](../../Effects/Folia/Shaders/MachiTrace.hlsl#L2054)、随机序列、MIS、俄罗斯轮盘和光学运动。若长路径仍主导，再试仅压紧活跃二次射线，计入队列读写成本。 |
| 遍历或几何成本高 | 分开测海面位移、131,072 面水体 BLAS 更新、TLAS 和后续射线。现有 [几何实现](../../Effects/Folia/MachiDxrBackend.Geometry.cs#L448)已复用静态 BLAS，并原地更新水面。仅在长轨迹出现退化时比较定期重建与持续更新的总成本和尾延迟。保留歌词透明度测试及阴影首命中退出。参考 [NVIDIA 光追优化建议](https://developer.nvidia.com/blog/best-practices-for-using-nvidia-rtx-ray-tracing-updated/)。 |
| 4K 后处理耗时高 | [LensPS](../../Effects/Folia/Shaders/Machi.hlsl#L309) 开景深时每像素中心加六对采样，共 13 次深度 Gather 和 12 次邻域颜色采样。先测含邻域扩张的保守全焦 tile 跳过，不能仅看中心深度。再测 [Bloom](../../Effects/Folia/FoliaBloom.cs#L168) 六次下采样、五次上采样与合成。HDR 无底部字幕时，可试将最终镜头和天气直接画入宿主 FP16 目标，省去复制。保留霓虹 alpha、世界歌词、蒸汽、天气、SDR 映射与字幕次序。 |
| 显存预算或驻留压力高 | [Resize](../../Effects/Folia/MachiDxrBackend.cs#L296) 会为回退预建多种 NRD 信号，宿主也可能保留 FXAA 中间纹理。先量驻留、切换峰值和缺页。需要时再改成按需分配，验证 RR 失败当帧仍能安全重追或缩放。禁止更新正在使用的描述符表。 |

所有着色器变体经 `ShaderCompiler` 和 [ShaderCatalog](../../Rendering/ShaderCatalog.cs#L29) 预编译。区分新旧入口，根签名、资源契约或固定状态变化时更新管线缓存版本键。保留原有通用和 DXR 1.0 路径，不在帧循环中建 PSO。

## 6. P3 有并行余量再试双队列

若 P1 后 CPU 已及时提交，追踪和 RR/后期各有明显耗时且 GPU 分析显示可重叠，才做这一版。参照 [宿主双队列](../../Rendering/GpuGraphics.Pipeline.cs#L78) 的依赖管理，采用两条 Direct 队列，保持图形面板和后期绘制能力。两个逻辑队列能否在这张卡上并行由时间线确认。

- 追踪队列按序提交 A(N)，Signal `traceReady[N]`。交换链所在的队列 GPU Wait 该值后执行 B(N)，Signal `retired[N]`。下一帧 A(N+1) 可与 B(N) 重叠。CPU 仍在提交 A(N+1) 后、调用下一次 Evaluate 前等 B(N)。禁止形成两队列互等未来信号的环。
- 每槽独立保留 RR 输入、真实表面深度、霓虹、雾光、歌词面板和对应 SRV/UAV。追踪独占的主命中、几何与加速结构可留在 A 队列。B 独占的 RR 上下文、4K 输出和泛光链保持单份。若 Evaluate 失败，停止提交下一帧 A，等待当前 A 完成，按原路径恢复。失败命令若已引用目标资源，必须等相关命令退役才能释放或重绑。
- 按 [信号格式](../../Effects/Folia/MachiDxrShaders.cs#L29)估算，额外一套 1080p 信号为 4 张 RGBA16F、3 张 RG16F、3 张 R32F，共 56 B/像素，约 110.7 MiB。加雾光和歌词面板后约 **116.1 MiB**。每多一张 4K RGBA16F 另加 63.3 MiB。此为纹理净尺寸，另测分配对齐、驱动、SDK、上传区及多窗口实际峰值。
- 只在重叠缩短稳态完成间隔、提交吞吐同步改善且无延迟或历史回归时保留。若争用 SM、带宽或功率预算造成负收益，撤回第二队列和额外纹理。

## 7. P4 呈现与最终验收

**呈现端由用户实机验证。** 同一配置记录应用提交与显示端时间线，按窗口和交换链关联 Present、实际显示、丢弃及重复。若 `WAS_STILL_DRAWING` 多或在背缓冲首写处停顿，先测延后获取背缓冲、仅在编码阶段接触交换链。再独立比较 2 与 3 个背缓冲，先保持最大帧延迟为 2。同步审计创建、ResizeBuffers、数组、循环及与场景共用的 RTV 槽位。若仅增加排队或丢弃，保留原交换链。

| 验收项 | 通过条件 |
| --- | --- |
| 调度正确 | 同一序列串行参考与候选分别跑 255、256、1024 帧，独立重复，仅在每段末尾读回。先做参考对参考建立噪声底。纯调度和空派发裁剪以逐通道一致为目标，出现不可解释差异即停。人工阻塞后处理，验证忙槽不被写、下一帧追踪已提交、前次 RR 完成前不调用 Evaluate。 |
| 画质与时域 | 单独测试真实表面深度与反射/透射导引，保留 [无 jitter 的当前到上一帧输入像素偏移](../../Effects/Folia/Shaders/MachiTrace.hlsl#L1884)。检查玻璃后方、湿路、车灯、海平线、细线、歌词边缘、霓虹和景深。报告有限值、线性 RGB 差值、局部极值及运动段帧间差。实屏运动、HDR 观感、字幕同步和 DPI 留给用户。 |
| 生命周期 | 注入 RR 创建和求值失败、先行提交后退出、换歌及字形扩容、切景、缩放、暂停恢复、改 FG、缓存重建、多窗口及设备丢失。确认无悬挂等待、串帧、旧请求覆盖和提前释放。UI 不等 GPU。调试层检查与正式测速分开。 |
| 工程与性能 | x64 Release 构建、着色器预编译、NativeAOT 发布。对照空探针开销，测量稳态渲染线程托管分配、显存峰值和反复切换后的驻留。建议主测吞吐改善超过重复测量噪声，复杂调度改造另要求至少 3% 增益，各景 P95/P99 回退超过 2% 时复查，未解决前不默认启用。 |
| 最终报告 | 每个场景并排列出原版和候选的完成间隔、有效提交、实际显示、利用率、功耗、同时达标比例、功率/温度限制、显存、延迟及回退次数。缺少实屏数据时标明待验收。记录结果后清理本轮临时产物。 |

**建议首轮实施范围**为 P0 和陆地四景的 Ocean 派发裁剪，分别保留对照。依据空档占比和分段排名选择 P1 或 P2。每项改动独立回退，只有证据支持时再扩大到 P3 和 P4。
