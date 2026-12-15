# 光迹万象 · 在现有 WinUI 3 面板内接入 D3D12 帧生成

> 本文保留前期调研和备选方案。当前光迹万象支持 **DLSS FG 2×–6× 首选倍率**，实际倍率受 NGX 报告的设备能力限制。启用后通用刷新率为插帧后目标，支持无限帧率和关闭垂直同步。下文的真实帧上限和刷新率门槛仅供查阅初期方案。开关、依赖及后续验证以 [RTX 交接文档](rayscape-dlss-fg-handoff.md) 为准。AMD 和 Intel FG 均未接入。

2026-12-15 · 初始设计提案。仅面向 EffectId 为 rayscape 的光迹万象，保留 GpuPanel、SwapChainPanel、现有 Composition 交换链和 XAML 层级。其他效果、窗口形态、现有持久化字段及重建选项不变。

## 1. 建议与支持边界

**两条值得验证的路线是 NVIDIA DLSS FG 直接调用 NGX，以及 AMD FSR FG 手动调度。由选中的算法输出一张中间纹理，应用仍向原链分时提交两张图。** 首个实验选择 konbini、固定相机、晴天、关闭歌词和镜头特效、纯 NRD、100% 追踪尺寸、单窗口 SDR，加入可控的移动几何与合成频谱。先用确定性的场景验证，再逐步恢复复杂效果。此处“2×”表示每对连续真实帧最多多出一张图，不承诺显示帧率翻倍。保持默认关闭。

| 厂商 | 保留原链的判断 | 对产品的处理 |
|---|---|---|
| AMD FSR FG | 有公开手动 dispatch API，仍需证明所选运行库不依赖代理链、现有面板可稳定显示交错帧 | 条件可行，先做两道验证，过关才开放 |
| Intel XeSS-FG | 已公开 D3D12 接口要求代理管理呈现，未找到向应用纹理独立输出中间帧的受支持入口 | 本方案不可用，不打包 XeFG/XeLL，不给可选开关 |
| NVIDIA DLSS FG | 官方 NGX D3D12 接口可写出插值纹理，应用负责呈现，与 Streamline 代理路径分开评估 | RTX 40 系及以上可优先做直接 NGX 原型，面板节奏和发行条件待验 |

第一道验证是 **真实算法输出**，用锁定 SDK 从两帧生成可回读的中间图，验证各自创建、调度、格式、状态及输入约定。第二道是 **实际显示**，用同一面板分时显示已知不同的图，验证 DWM 没有持续合并提交、图像次序正确、响应延迟可接受。两项可独立做。两家算法都未通过第一道时可研究项目自有的深度重投影；第二道失败应停止所有基于双提交的方案。单纯提高提交次数不会改善观感。

### 官方证据与尚未确认的部分

- [微软 DXGI 文档](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgifactory2-createswapchainforcomposition) 明确该链不适用 GetHwnd、GetContainingOutput 等方法。WinUI 顶层窗口有 HWND 不会改变链的类型。代理实现 IDXGISwapChain4 也不足以证明可被面板绑定。刷新率和目标输出需由窗口所在监视器确定。


- [FSR SDK 2.4.0](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/releases/tag/v2.4.0) 区分 [分析式 FG 3.1.6](https://gpuopen.com/manuals/fsr_sdk/techniques/frame-interpolation/) 与 [ML FG 4.0.2](https://gpuopen.com/manuals/fsr_sdk/techniques/frame-interpolation-ml/)。前者作为跨厂商候选，核查 CS 6.2 及部分硬件 CS 6.6，按实际 provider 创建结果放行。后者要求 Windows 11、RX 9000 系或更新、D3D12 Agility SDK ≥ 1.4.9，另查进程级 SDK 选择与打包。不从现有 FSR SR 3.1 能力推导 FG。

- [AMD FG API 的 Dispatch frame generation](https://gpuopen.com/manuals/fsr_sdk/techniques/frame-interpolation-api/) 明确允许但强烈不推荐手动调度，给出了 presentColor、outputs、numGeneratedFrames 等参数。[AMD 交换链说明](https://gpuopen.com/manuals/fsr_sdk/techniques/frame-interpolation-swap-chain/) 也说明自行调度与呈现的集成不会获得驱动辅助节奏。前者不是对任意链的保证，尤其 Configure 仍有 swapChain 字段。须以选定版本实际核实其契约，不能假定传空值或普通链必定可行。禁用代理回调和异步队列，不使用 Wrap 替换原链。
- [Intel XeSS SDK 3.0.2](https://github.com/intel/xess/releases/tag/v3.0.2) 的 [XeSS-FG 指南](https://github.com/intel/xess/blob/main/doc/xess_fg_developer_guide_english.md) 要求 XeLL 和代理。InitFromSwapChainDesc 需要 HWND；InitFromSwapChain 需要引用计数为 1，会释放原链并按窗口重建，不能保持当前面板链身份。即使在绑定面板前调用，也解决不了原链没有对应 HWND 的问题。Intel 支持部分其他品牌 GPU 并不解除这些要求。
- **仅针对 Streamline 路径**。[Streamline 2.14.16](https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16) 的 [DLSS-G 指南](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideDLSS_G.md) 要求 Reflex、HAGS、资源标签和交换链拦截，最终颜色经交换链接收。[手动 hook 指南](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideManualHooking.md) 和 [sl_hooks.h](https://github.com/NVIDIA-RTX/Streamline/blob/main/include/sl_hooks.h) 列出普通、ForHwnd、ForCoreWindow，未列 ForComposition。手动 hook 不是手动生成。不能把代理支持 IDXGISwapChain4 视为面板能绑定的依据。
- **勘误（2026-12-15）**。此前仅审查 Streamline，遗漏了 [NVIDIA DLSS SDK v310.9.16](https://github.com/NVIDIA/DLSS/releases/tag/v310.9.16) 中独立的 [NGX D3D12 帧生成接口](https://github.com/NVIDIA/DLSS/blob/v310.9.16/include/nvsdk_ngx_helpers_dlssg_d3d.h#L32-L82)。随包 [DLSS-FG 指南](https://github.com/NVIDIA/DLSS/blob/v310.9.16/doc/DLSS-FG%20Programming%20Guide.pdf) 内标 310.7.0，PDF 第 3 页推荐 Streamline，第 23 页给出直接 NGX 示例，第 24 页第 7 节明确由应用保留并分时呈现中间帧与真实帧。直接路径有官方依据，尚未证明 WinUI 面板能够均匀显示。Intel 的判断仍限于已查公开 D3D12 接口。
- [OptiScaler v10 夜版](https://github.com/optiscaler/OptiScaler/releases/tag/nightly) 已列出真正的 DLSS-G 输出，OptiFG 也可从超分输入获得 XeFG 所需的部分资源。但其 [DLSSG_Dx12](https://github.com/optiscaler/OptiScaler/blob/master/OptiScaler/framegen/dlssg/DLSSG_Dx12.cpp) 与 [XeFG_Dx12](https://github.com/optiscaler/OptiScaler/blob/master/OptiScaler/framegen/xefg/XeFG_Dx12.cpp) 使用常规窗口建链。未找到保留原 Composition 链的成功实例。本方案直接从光迹万象供给资源，不引入注入软件。

## 2. 光迹万象的真实调用链

- [GpuPanel](../../Rendering/GpuPanel.cs) → [GpuRenderer](../../Rendering/GpuRenderer.cs) 的工作线程 → [GpuGraphics](../../Rendering/GpuGraphics.cs)。GpuDeviceLease 与预热、其他窗口共享 ComputeSharp 设备。GpuFramePacer 和 WaitForPresentationSlot 在真实帧前节流，PrepareFrame、RecordScene 后可能只有上传而不能呈现。普通路径可经 RecordReconstruction、RecordOverlay，Machi 自管重建。RecordComposition 负责最终输出，PresentFrame 成功提交首张完整画面或尺寸变化后才调用 BindFromWorker，在 UI 回调同步逆 DPI 与 SetSwapChain。
- [当前交换链](../../Rendering/GpuGraphics.Presentation.cs) 由 CreateSwapChainForComposition 创建，FlipSequential、Stretch、Alpha Ignore、双缓冲、RGB10、帧延迟等待对象，可选 tearing，Present 使用 DO_NOT_WAIT。ResizeBuffers 也写死 2。现有 LastFrameRendered 在 WAS_STILL_DRAWING 时仍可为真，不能用它推算显示帧数。MachiFramePresented 目前仅在成功提交后执行。

[GpuGraphics.cs](../../Rendering/GpuGraphics.cs) 第 322 行附近按 ForMachi 计算内部追踪尺寸，外层场景强制为输出尺寸。光迹万象实现 IMachiRenderEffect，跳过普通时域重建路径。**不能从外层 _temporal、_activeMode 或场景尺寸猜测有效运动缓冲。** 应在 [RayscapeGpuEffect.RecordScene](../../Effects/Rayscape/RayscapeGpuEffect.cs) 内随有效的 RecordMachi 调用向外借出本帧实际输入，在共享 RecordComposition 完成最终颜色后生成。

1. PrepareFrame 内准备相机、光照、天气、频谱、演员变换和场内歌词。RecordScene 即使只处理字形和图片上传也可能返回。只对 CanPresentMachi 成立、实际 DXR 场景匹配且没有中途异常的帧设置有效标识。classic 回退即使 CanPresentFrame 为真也不能进入 FG。
2. RecordMachi 先把场内屏幕绘到 _panelTexture，再由 [MachiDxrBackend.Record](../../Effects/Folia/MachiDxrBackend.cs) 以 frameSlot 0 追踪、降噪或重建至 _textures[3]。其后还有大气、特定歌词、蒸汽、Bloom、镜头和天气。RecordScene 再做 SDR 输出或 HDR 复制及前景 DrawRange。此处 _panelTexture 是场景纹理，与 WinUI 面板无关。
3. 宿主 RecordComposition 可能再执行 FXAA、SMAA，处理 HasMachiNeonPeak 与最终颜色编码。首版把该方法的最后一个 RTV 改为可指定目标，FG 开时写输出尺寸的独立真实颜色纹理，Off 时仍直接写原背缓冲。不得在 DXR 刚返回时截取尚无后处理的颜色。生成图不得再走一遍 AA 或亮度变换。

### 2.1 按最后一次成功写入选取成对输入

依据 [WritesTraceSignal](../../Effects/Folia/MachiDxrBackend.cs)、[MachiTrace.hlsl 第 1846、1959、2423–2452 行](../../Effects/Folia/Shaders/MachiTrace.hlsl) 和 [重建输入选择](../../Effects/Folia/MachiDxrBackend.RayReconstruction.cs)。下表以实际分支为准。

| TraceGuides | 已写资源 | 处理 |
|---|---|---|
| Nrd | Depth + Motion，主表面，正常无抖动 | 首选。取 SurfaceDepth 与 Motion，无须开启 SR 或额外发射射线 |
| NrdWithSuperResolution | 主表面对及 ReconstructionDepth + ReconstructionMotion | 第二批，先用和 SR 一致的重建对，另做主表面对照，按场景评估玻璃与湿地 |
| RayReconstruction | Depth 有写，主 Motion 不写；重建对有写 | 仅 RR 确实成功时试用完整重建对。不得配上旧 Motion |
| RawWithMotion | Depth + Motion | 原始颜色噪声可能被当作运动，待独立验证 |
| Raw | Depth，无 Motion | 首版禁用。若要扩展，独立请求 RawWithMotion，同步资源分配、描述符、WritesTraceSignal 和实际 shader 模式，不强制开启 SR |
| RR 失败后二次追踪、SR 失败转 ResolveScale、降噪不可用、场景切换 | 同一帧可能改写 guides、jitter 或颜色来源，旧资源仍非空 | 只提交真实帧，清空 FG 历史，连续稳定后再准入 |

主表面写入在反射/折射选择之前。玻璃像素可能按 Fresnel 选择另一条光路改写重建对，因此禁止 SurfaceDepth 配 ReconstructionMotion，也不能只用 ReflectionMotion。MotionFromClip 以无抖动前后投影差乘追踪尺寸，单位为当前到上一帧输入像素，Y 已翻转。眼平面外值有特殊位移，应构造离屏边缘测试。深度取常规设备深度，不用 NRD 的视空间距离。核对 [信号格式](../../Effects/Folia/MachiDxrShaders.cs) 与运行时资源描述。

### 2.2 输入传递和有效期

- 增加仅光迹万象实现的可选接口 TryGetMachiFrameGenerationInputs，输出只读值类型。每次 RecordScene 入口失效，后端在 Record 尾部覆盖 _previous、_previousJitter 前抓取当前/上一相机和实际 jitter，经效果完成后标记有效。包含设备/窗口/场景代次、追踪与输出尺寸、实际分支、真实帧序号、时间间隔、reset、深度和速度借用视图及状态。
- 从 MachiCamera 补齐位置、右/上/前单位向量、视投影、近远面、垂直 FOV、世界单位换算。检查右手系和矩阵布局。SizeJitter 写入的是负投影偏移，_previousJitter 保存射线偏移，SurfaceDepthUvOffset 已归一化；提交给 SDK 的是其约定的像素抖动。用静止相机交替 jitter 验证不产生虚假位移。运动已是输入像素时从比例 (1,1) 开始核对，避免再乘屏幕宽高。
- 只在 RecordMachi 将 SurfaceDepth 从 PixelShaderResource 恢复到 NonPixelShaderResource 后借用，核对另一张纹理也处于有效状态。首版以同一 direct 队列按序完成 Prepare、生成，再允许下一次追踪覆盖。不能把 frameSlot 0、_textures[3] 或单份 DXR 信号交给延迟读取的任务。若运行库延迟访问，复制必要信号至带 fence 的独立槽，或禁用该路径。
- 同步后端已有 reset 来源，包括时间跳变、观察者或投影变更、输出变化、采样数、反弹数、频谱启停、历史无效及异常间隔。额外以真实提交断序、场景/歌曲切换、尺寸、HDR、模式、暂停恢复和大幅闪光重置 FG。FG 自身失效不应无条件销毁 NRD、RR、ReSTIR 或 SR 历史。

## 3. 原链上的实现

### 3.1 计算与呈现分离

- 新增 Native/FrameGeneration 的 x64 C ABI 和 Rendering/MachiFrameGenerationSession。前者负责版本、显存查询，创建、配置、调度及销毁 按厂商隔离的 FG 上下文，后者由 GpuGraphics 渲染线程独占，持有中间资源和状态机。SDK 不拥有交换链、效果、音频或 UI。结构带版本和大小，LibraryImport、固定布局与原生指针，返回错误码，异常不得跨 ABI。TemporalReconstruction 不新增插帧模式。
- NVIDIA 原型按官方 NGX 能力查询结果放行。在 Native/Reconstruction 已有设备级 NGX 初始化、锁与租约边界内创建独立 FG handle 和参数表，勿由两个静态库实例各自初始化或关闭同一设备。用 NGX_D3D12_CREATE_DLSSG 创建，NGX_D3D12_EVALUATE_DLSSG 传最终颜色、成对深度与速度、无抖动矩阵、按 NGX 约定换算的速度比例、reset。首版 multiFrameCount 和 multiFrameIndex 均为 1。pOutputInterpFrame 为与输入颜色格式匹配的输出尺寸 UAV，pOutputRealFrame 可选，或保活真实帧至提交。遵守 [禁用插值提示](https://github.com/NVIDIA/DLSS/blob/v310.9.16/include/nvsdk_ngx_defs_dlssg.h#L118-L123)，在不阻塞热路径的前提下处理无效输出。先验证 NRD，再覆盖 SR/RR 并存。低延迟策略、驱动、HAGS 与实际节奏单独核实。
- 按 [FG API](https://gpuopen.com/manuals/fsr_sdk/techniques/frame-interpolation-api/) 枚举版本和显存，显式选择通过测试的实现，链接版本描述符，创建独立 FG context。每个有效真实帧 Configure，frameID 逐次加一，PrepareV2 写入深度、速度及比例、镜头基向量与位置、抖动、真实帧间隔（毫秒）、reset。按版本要求填齐相机精度和单位。再以输出尺寸的 presentColor、传递函数、亮度范围和独立 UAV 目标 dispatch 生成一帧。首版同一 direct 队列，关异步计算。

- AMD 路径明确设置 numGeneratedFrames = 1，outputs[0] 指向独立纹理。首次或重置帧按 SDK 要求初始化历史，忽略无效的中间结果。进入原型先核实 Configure 所需 swapChain、无回调调用顺序与格式支持。如只支持厂商代理，停止该 AMD 集成。不得将可能释放链的初始化 API 用于探测。
- 为真实输出、生成输出和待呈现帧预建独立纹理与指令槽，分别追踪算法消费和最后一次拷贝的 fence。首版验证 RGB10 SRV/UAV 与厂商格式支持，匹配时用 CopyResource，源为 COPY_SOURCE、背缓冲从 PRESENT 到 COPY_DEST 再回 PRESENT。若需中间 FP16，必须使用 SDK 支持的色域和传递函数，最后以全屏 pass 一次编码，不能把线性场景与显示端颜色混用。SDK 调用后重设描述符堆和管线。着色器统一走 ShaderCompiler、ShaderCatalog、正式预编译，资源契约变化更新 PSO 版本。
- HDR10 单独验收。检查 Machi SDR 与 HDR 分支、霓虹峰值、纸白、PQ、BT.2020 和亮度范围。保留原链色彩空间管理。未认证时停 FG，保留用户已有 HDR。XAML 卡片不参与插值，保持原有逆 DPI 和底部安全区。
- 场内屏幕、cyberpunk 场景中由 _tidegateLyrics 绘制的歌词、玻璃反射、蒸汽和天气没有统一的可见表面运动。首版不调整其顺序，禁用未认证场景组合。后续对歌词切换、频谱突变、闪电使用真实帧直通，若频繁直通则整段停用。雨雪可研究抽出 RecordMachiWeather，按中点时间和真实时间分别绘制，需保留遮挡深度、相机和亮度，避免把场内文字当作 XAML。最终 DrawRange 仅在确认是纯屏幕叠层后才可延后。

### 3.2 节奏与线程

当前 ComposeAndPresent 为 Submit → SignalGpu → PresentFrame → WaitForGpu，真实帧完成前同步等待。若在这里连续调用两次 Present，第一张可能被合并；若在第二次调用前直接睡半帧，会侵占下一次 DXR 时间。建议用以下局部改造，不并行录制两次 Machi 场景。

1. GpuRenderer 保留唯一工作线程与现有唤醒事件，FG 活动时改为等待下一个真实帧启动、输出截止时间或控制请求中最早者。GpuFramePacer 只控制真实节奏，移除该路径循环尾的重复限速。WaitForPresentationSlot 移至每次实际输出前，控制唤醒优先，超时后不忙等。
2. 第一张 R0 沿原逻辑提交、绑定完整画面并预热。R1 到来时仅一次读已发布的音频数据、更新模拟、追踪、降噪与重建。生成 G0.5。对应的显示时间为 (t0+t1)/2 + D 和 t1 + D，D 为固定延迟预算。初始可用额外一段时间建立缓冲，过期 G 直接舍弃。以 60→120 为例，等待后一张的半间隔约 8.33 ms，另计渲染、生成、合成与排队；这不是对总延迟的承诺。
3. 给输出拷贝配独立 command allocator、list 和 fence，真实场景仍遵守现有单槽完成屏障。先提交 G，再按截止时间提交 R1。R1 已存入独立槽后可开始下一真实帧 CPU 准备。若下一次不可中断的 DXR 录制或队列执行会挡住 R1，优先交 R1，必要时降低准入范围。以实测 P95 耗时判断，首版不为追赶引入并发 DXR。每次输出重新查询 CurrentBackBufferIndex，双缓冲不能预先假定索引。
4. 将 PresentFrame 返回值细分为已提交、暂忙、不可见和失败。WAS_STILL_DRAWING 时丢过期 G，R 保留至有界重试结束，未交付 R 则断开 FG 历史。严禁用 LastFrameRendered 判成功。MachiFramePresented、首帧绑定、尺寸发布仅在真实帧提交成功后触发。G 不得推进音频、歌词、相机、随机序列、降噪、ReSTIR 或重建。
5. 保留 [RefreshRate](../../Model/FrameRateSettings.cs) 为真实帧上限，0 仍表示不做应用限速。首批仅验证设置为 60 且屏幕 120 Hz、72 且屏幕 144 Hz 的 VSync 组合。屏幕刷新率取窗口所在监视器，不调用链的 GetContainingOutput。无限制、刷新不足、混合输出未知、VRR 或 tearing 未验证时暂停 FG，不擅改设置。建议连续 2 秒不达预算即降级，稳定 5 秒才重试，重复失败等待显式重试。真实帧无法稳定达到 60 时，先评估已有渲染比例与 SR；不自动降画质。
6. 统计真实帧就绪、算法输出、交错提交、丢帧及故障原因。独立计时，不污染已有 AA 测量。显示帧数只能由用户实机测量。插帧不能预知节拍，不修改系统音频播放或歌词时钟。

### 3.3 生命周期与设置

- 状态为 Off → Probing → Priming → Active，暂停或不合格转 Suspended，重建或退出转 Draining，故障转 Fallback。工作线程只在安全点切换，UI 只写最新请求与代次。保留用户中途的关闭、重试或换效果意图，旧异步结果不得覆盖新请求。暂停、最小化、不可见、加载时停生成与唤醒定时器。时间跳变、seek、切歌、镜头切换、重建回退、链重建与恢复后从首帧开始。
- 预分配颜色、导引纹理、描述符、命令分配器与读写槽。分别跟踪模拟、真实帧、SDK 内部读取和背缓冲完成条件，不能以双缓冲下标推断可复用。1920×1080 的一个 FP16 RGBA 面约 15.8 MiB，3840×2160 约 63.3 MiB，另计 SDK、深度速度和输出缓存。按可用本地显存、峰值与跨窗口预算准入。每帧不建对象、不分配委托或日志字符串，不同步回读 GPU。

- 关闭时停止排入新帧，取消未提交的 G，等待已提交指令和 SDK 使用结束，再释放上下文、纹理与槽。普通停用 FG 无须解绑面板。ResizeBuffers 前清除旧背缓冲引用，建立新尺寸后只用完整 R 重新绑定。设备移除中止无期限等待，走原有设备恢复。退出时保留 GpuPanel.BindFromWorker、StopAsync 的 UI 解绑与工作线程结束屏障，UI 不等待 GPU。失败回退尽量使用新录制的直通指令，不继续提交被失败 dispatch 污染的列表。
- 每窗口持有独立历史，首版只允许一个窗口启用，其他窗口继续原生，禁止跨窗口复用资源或抢占。壁纸默认停用，切回后重新评估。不可见时停计算与定时器。切换到其他效果前排空，迟到回调按代次拒绝。缺库、格式不符、显存不足、SDK 错误均只关闭 FG，保留选项与原 SR/RR。
- 仅在光迹万象 SettingsExpander 中增加 MachiFrameGenerationMode（off / dlss / fsr），AppSettings 和 SaveSetting 默认 off，DataJsonService 双向、SettingsJsonContext、SettingViewModel、SettingWindow.xaml、中英 resw 同步。显示请求与实际状态、暂不可用原因、延迟提示和重试；命令与执行守卫一致。正式实现再更新 doc/Changelog.md。
- External/FrameGeneration 固定兼容的头文件、loader、FG 二进制和许可证，记录 tag、提交、SHA-256 和签名。复用现有校验流程，普通构建不联网。现有 [ReconstructionAssets.targets](../../Rendering/ReconstructionAssets.targets) 通配复制 FSR DLL，统一同名 loader 的 ABI 并回归旧 3.1 SR，不能靠复制顺序解决。单独构建开关，覆盖 MSIX、非打包、NativeAOT 与完全关闭。按 [AMD 许可](https://gpuopen.com/manuals/fsr_sdk/license/) 区分源码、二进制和声明要求，审核 AGPL、发行渠道与 About/Licenses，未通过不分发。
- 当前项目只带 NVIDIA 超分和光线重建文件。直接 FG 须另核验 [正式运行库 nvngx_dlssg.dll](https://github.com/NVIDIA/DLSS/tree/v310.9.16/lib/Windows_x86_64/rel)、匹配头文件与 NGX 库、签名、项目标识和打包清单。按 [NVIDIA 许可](https://github.com/NVIDIA/DLSS/blob/v310.9.16/LICENSE.txt) 审查再分发、开源许可边界、声明与商业发布前通知。公开接口不表示本项目已获准分发。

## 4. 分期与验证

| 阶段 | 交付 | 放行条件 |
|---|---|---|
| P0a 算法 | 独立离屏合成两帧及导引，分别核实直接 NGX 与 AMD 手动接口 | 真正生成中间纹理、可重置与释放。若必须传真实原链，相关验证交用户实机执行 |
| P0b 呈现 | 仅在现有面板用预制 R/G 编号图验证交错节奏，无 SDK 干扰 | 用户确认持续等间隔、无大规模合并，失败则停止双提交 |
| P1 输入 | 仅导出 Nrd 分支，Off 与无效分支走原路径 | 离屏运动方向、单位、遮挡和 reset 正确，关闭无图像回归 |
| P2 集成 | konbini 纯 NRD，单窗口 SDR，真实 FG；先无前景再加频谱、镜头移动 | 显示、音画延迟、画质、资源及开销通过，才进入下一阶段 |
| P3 扩展 | 降追踪比例，依次 NrdWithSuperResolution、RR、RawWithMotion。station 测列车与招牌，kowloon 测霓虹，cruise 测海面与镜头，cyberpunk 测玻璃、蒸汽和歌词 | 每个场景和重建组合单独验收，auto 按实际解析场景判断，未通过保持原生 |
| P4 发布 | HDR、天气、壁纸和多窗口逐项评估，打包与回滚 | 只启用已验证组合，不强求全部开放 |

**后续代理可执行**。临时探针集中到已忽略的 .tools 独立目录，检查构造链，仅用 new SpectrumAnalyzer(captureAudio: false) 与合成数据，结束清理可重建产物。比较已知中点真值、静止区、运动边缘、抖动、切歌、遮挡、异常时间和 HDR 梯度。注入上传空帧、RR 二次追踪、SR 失败、暂忙、设备移除、关闭中重建。核对帧槽 fence、资源状态、无旧帧重入、真实帧计数、显存与句柄趋势，预热后测每帧托管分配和离屏毫秒。运行 x64 Debug、Release、dotnet publish NativeAOT，干净目录覆盖有无 SDK、旧配置往返、双语键、ABI 和 MSIX 内容。

**仅用户实机验收**。同场景比较原生目标帧率、原生半速、半速加 FG。建议稳定 60 秒内有效显示帧数达到目标的 95%，显示间隔 P95 不高于目标间隔的 1.5 倍，脉冲至画面响应 P95 相对同基频原生增加不超过一真实帧周期。记录 P99、重复帧、GPU 时间、功耗及显存。工具无法区分 DWM 合并时用外部高速录像对照编号与移动标记。核对节拍、歌词、反射、高亮、窗口拖动、跨屏 DPI、卡片、壁纸进出和停用恢复。这些是建议门槛，实际节奏拖后或比直接渲染更差时不开放。

**若两条厂商路径均不可用**，只有 P0b 已通过才值得另立自研实验。可在原链使用当前深度和运动把当前颜色反向投影至中点，与上帧颜色做一致性检查，遮挡和强闪光区回退真实帧。需额外解决空洞、越界、双向可见性与反射，效果未经验证，不能标注为三家任一厂商 FG。若不值得投入，保留原有重建与真实呈现。

本次只核查仓库源码及上述公开文档，未实现、构建、加载 SDK、执行离屏生成或实机测试。
