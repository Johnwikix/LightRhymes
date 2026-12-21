# 光迹万象 DLSS Frame Generation 2×–6× · RTX 设备交接

2026-12-15。**帧生成仍为实验性功能，默认关闭，首选倍率默认 2×。** 用户已反馈初版 2× 在本机初步生效。初版为方便验证按半周期提交的两张画面，应用要求 VSync、30–120 FPS 上限和至少两倍刷新率。本轮取消这三项策略限制，沿用 WinUI 3 SwapChainPanel 和原生 Composition 链。多帧生成的实际倍率以 NGX 能力为准，屏幕显示节奏和音画延迟仍须实机验收。前期[调研稿](d3d12-frame-generation.md)只作历史参考。

初版 2× 已完成隔离目录中的 Windows x64 Release 非打包 NativeAOT 发布（退出码 0），核对了 Spectrum.exe、Spectrum.Reconstruction.dll、nvngx_dlssg.dll 的打包位置、厂商库签名和 SHA-256、DLSS.txt 以及中英资源键。发布仍报告 SharpGen.Runtime 裁剪汇总警告 IL2104、Satori GC 实验提示和缺少 win-x64.pubxml 的提示。未运行应用、GPU 或音频探针，未生成或验证 MSIX。临时发布文件不随交接保留。

本轮 FG 与夜班街口路面修复的 Windows x64 Release 非打包 NativeAOT 发布退出码为 0。已核对 99 个预编译 HLSL 入口、原生桥及第 4 节的四个导出、DLSSG 库校验值、许可证、resources.pri 新键和嵌入可执行文件的 cyberpunk.machi.br。未验证 MSIX。

本轮隔离 .NET 11 Release 计数探针覆盖了 Win2D 与 GPU 混合记录、部分提交、统计重启及 6× 模拟样本。预热后 10,000 次 `RenderDebugStatistics.Record` 当前线程分配 0 字节。该结果仅覆盖统计函数。

本机 RTX 5070 Ti 的 NGX 离屏探针报告最高 6×。2× 至 6× 各创建、销毁两轮，共 390 次 Evaluate 成功，其中 60 次重置被否决，330 次正常求值均未被否决。子帧互异且有序。**6× 首个子帧的正向运动位置误差超出探针自定阈值。** 每帧向右 16 px 时，两轮各 11 个样本均比理想位置更靠近当前帧，偏差为 2.016–2.319 px，超过 2 px。全屏等深同向对照仍可复现。反向运动的最大偏差为 1.268 px。原因待查，不能据此归因于 SDK。该测试没有调用 Present，未验证显示节奏或实机观感。

## 1. 下一位 agent 从这里开始

1. 确认工作区包含 [原生桥](../../Native/Reconstruction/DlssFrameGeneration.inl)、[呈现实现](../../Rendering/GpuGraphics.FrameGeneration.cs)、三个 dlssg 头文件、恢复清单与 DLL。若跨设备只带了补丁，务必同时传递未跟踪的新源码。SDK 文件可用恢复脚本补全。不要直接运行本机遗留的旧桥。
2. 记录 RTX 型号、实际 D3D12 适配器、驱动、系统版本、硬件加速 GPU 调度状态、主屏与目标屏刷新率。单插值以 GeForce RTX 40 系或更新为候选，RTX 20/30 可做 SR 或 RR 不表示能做 FG。以 NGX FrameGeneration 可用性和实际 Create/Evaluate 结果为准，不替用户改系统设置。
3. 在隔离目录做静态、构建与离屏检查。无需权限的离屏验证先做第 4 节。启动主程序、设置窗口、UI 自动化、真实音频、屏幕截图、切换壁纸或显示器参数及实际呈现采集仍需当次用户明确授权，默认由用户执行第 5 节。
4. 最终报告分别写明编译、NGX 执行、图像正确性、提交统计、实际显示和音画延迟。没有实测的项标未验证。不要把应用内 FPS、NGX 调用数或提交成功数当成实际显示帧率。

## 2. 版本、恢复与发布

沿用 [DLSS SDK v310.9.1](https://github.com/NVIDIA/DLSS/releases/tag/v310.9.1)，提交 `374959484e79a640feaba44c93ac8cfb0a03f5b5`，与原有 SR/RR 的静态 NGX 库一致。核对 [D3D12 helper](https://github.com/NVIDIA/DLSS/blob/v310.9.1/include/nvsdk_ngx_helpers_dlssg_d3d.h) 和 [官方指南](https://github.com/NVIDIA/DLSS/blob/v310.9.1/doc/DLSS-FG%20Programming%20Guide.pdf) 的 Evaluate、Presenting Generated Frames 和资源状态章节。正式版 `nvngx_dlssg.dll` 的文件版本为 310.9.1.0，SHA-256 为 `ff6e90eb78b827927dff5b4ecc6b1c870c2e9bca29ed9f48c7d348cc9e170b82`。不需要 Streamline 或社区 mod。

工具为 PowerShell 7、项目指定的 .NET 11、VS 2026 C++ x64 v145、Windows SDK 与项目依赖的 NuGet 源。为避免覆盖开发机自己的 bin、obj 和发行包，在仓库根建立已忽略的临时源码副本，示例包含未跟踪且未忽略的项目文件。确认副本不漏依赖，若有其他未跟踪的私有文件，按需限定复制范围。

```powershell
$ErrorActionPreference = 'Stop'
$work = Join-Path $PWD ('.tools/fg-rtx-' + [guid]::NewGuid().ToString('N'))
$src = Join-Path $work 'src'
New-Item -ItemType Directory -Path $src -Force | Out-Null
git -c core.quotepath=false ls-files --cached --others --exclude-standard | ForEach-Object {
    if (($_ -notlike "doc/*" -or $_ -like "doc/pic/*") -and (Test-Path -LiteralPath $_ -PathType Leaf)) {
        $dest = Join-Path $src $_
        New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
        Copy-Item -LiteralPath $_ -Destination $dest
    }
}
Push-Location $src
try {
    # 只有缺失 SDK 且允许联网时才先执行 ./External/Upscalers/Restore.ps1
    ./External/Upscalers/Restore.ps1 -VerifyOnly
    Get-AuthenticodeSignature ./External/Upscalers/dlss/lib/Windows_x86_64/rel/nvngx_dlssg.dll
    ./Native/Reconstruction/Build.ps1
    dotnet publish WinExSpectrumTest.csproj -c Release -r win-x64 -p:Platform=x64 -p:WindowsPackageType=None -p:GenerateAppxPackageOnBuild=false -p:AppxPackage=false -p:EnableMsixTooling=false -p:PublishReadyToRun=false -p:PublishAot=true -p:PublishTrimmed=true -o "$work/release"
    if ($LASTEXITCODE) { throw "NativeAOT publish failed" }
    Get-FileHash "$work/release/nvngx_dlssg.dll"
    Get-Item "$work/release/Spectrum.Reconstruction.dll"
} finally { Pop-Location }
```

核对 [ReconstructionAssets.targets](../../Rendering/ReconstructionAssets.targets) 的 Content 同时覆盖普通构建、非打包发布和 MSIX。另走项目正式 MSIX 流程，确认产物中的 DLL 与 Licenses，检查 Windows 打包环境下的 NGX 路径。不要用 SkipReconstructionNativeBuild 复用不明版本。启用 EnableVendorReconstruction=false 的无厂商构建不应依赖该 DLL。分发前复核 [NVIDIA 许可](../../External/Upscalers/dlss/LICENSE.txt)、AGPL 边界、项目标识、商标和商业发布前通知。未做外部上传、许可申请或商业发布。清理前确认目录归属和进程占用，只删除本次可重建产物，保留需交接的源码、用户数据和约定证据。

## 3. 已实现的调用链

- 每个窗口保存 `MachiDlssFrameGeneration` 和 `MachiDlssFrameGenerationMultiplier`。旧配置没有倍率字段时沿用 2×。AppSettings 限制首选值为 2–6，SaveSetting 经 SettingsJsonContext 和 DataJsonService 双向映射。在 WindowSettingsPage 的光迹万象画质区可预选倍率。ReconstructionStatus 经 GpuPanel 回传状态，Active 时显示使用倍率和设备上限。运行失败或能力不足时保留偏好。
- CanvasPanel 只为 rayscape 启用 FG。通用刷新率在 FG 生效时表示包含生成帧的总输出目标，沿用后台降频策略。关闭、回退或切换其他效果后，真实帧仍使用通用上限。0 继续表示不限帧。VSync 独立控制交换链呈现。要求 NVIDIA DXR、有效信号且非壁纸模式。进程内只允许一个 FG 会话。暂停、尺寸重建、换效果、关闭或退出时释放。
- [MachiDxrBackend.Record](../../Effects/Folia/MachiDxrBackend.cs) 在覆盖前一相机前提供本帧快照。NRD、RawWithMotion 取主表面对，成功的 NRD+SR、RR 取 ReconstructionDepth 与 ReconstructionMotion。纯 Raw 不写 Motion，classic、上传、加载、同帧 RR/SR 失败或无合格信号时不得插值。场景历史重置、切歌、seek、异常时间间隔或提交断序后用真实帧重建历史。运动为当前到上一帧的输入像素，桥内按追踪宽高归一。投影不含 jitter，传入 SDK 抖动而非反号的射线偏移。深度为常规 0..1。
- [RayscapeGpuEffect](../../Effects/Rayscape/RayscapeGpuEffect.cs) 将重建、蒸汽、Bloom、镜头和场内文字保留在 NGX 背景中，XAML 卡片留在系统合成层。旧版将天气粒子一并送入 NGX，粒子没有独立运动矢量。现在有有效 FG 输入且有降水时，RecordComposition 先保留不含天气和底部字幕的 RGB10 背景。每张输出重用 FP16 场景作为透明层，清空后按 index/M 插值天气时间和相机，重绘雨滴、飞溅、雪花及底部字幕，真实帧取 1。物体遮挡沿用本轮真实帧深度，运动镜头尤其要检查遮挡边缘。无降水或无有效 FG 输入时沿用原绘制路径。
- CompositeGenerationOverlay 对透明像素直接透传背景，对有覆盖的像素先将 sRGB 或 HDR10 PQ 解码，在线性光下合成预乘前景再编码。天气层切换或天气时钟回绕时重置历史。有限目标下，上一组成功提交的帧数和目标帧率用于放宽真实帧之间的时间步长限制，仍保留切镜和长停顿保护。
- 原生桥共享 NGX 锁与设备会话，使用独立 FG handle、参数表和原有 376 字节帧结构。创建时读取 `MultiFrameCountMax`，以可插入帧数加一作为倍率上限。未报告多帧能力时按 2× 处理。实际倍率 M 取首选值与设备上限中较小者。`DlssGenerationEvaluateMulti` 对同一组真实帧输入按顺序传 `multiFrameCount = M - 1` 和 `multiFrameIndex = 1…M - 1`。仅真实帧执行效果模拟和重建。
- FG 会话保留真实帧，复用一张 RGB10 生成纹理。2026-12-21 起，DXR、NGX 和各次输出在同一直接队列顺序提交，组内只重置命令列表。准备呈现的子帧等待求值围栏后读取 4 字节 OutputDisableInterpolation 的首字节，此时上一张生成帧已用完本槽的天气插值常量。重置或本组已放弃呈现时仍按顺序求值，跳过回读。SDK 否决的输出跳过提交。稳定运行时轮换两个 DXR 上传槽和命令分配器，真实帧输出围栏覆盖整组。资源变更、会话中断和退出时先等待在途工作完成。
- 先按顺序提交生成帧，最后提交真实帧。限帧时按实际输出数分配时间。以 120 FPS 目标、完整 4× 为例，每秒约渲染 30 张真实帧，加上 90 张生成帧。仅输出真实帧时按单帧限速。不限帧时跟随 GPU 和交换链就绪情况。
- 关闭 VSync 后，生成帧无需等待垂直刷新。交换链暂忙且本轮有剩余时间时，整组生成帧最多短暂等待并重试一次。若生成帧仍未提交，跳过本轮后续生成帧的提交，继续完成整组求值并优先提交真实帧。真实帧暂忙时最多再试一次。若真实帧未能提交，下轮重置历史。
- 控制唤醒打断求值序列时，释放未完成的会话，恢复后重新创建。离屏对照曾观察到中途打断后仅重置历史时，恢复首组出现较大位置偏差，重建会话后该现象消失。初始化或求值失败回到真实帧，可关再开重试。设备移除仍由原渲染器恢复。

### 垂直同步与帧率判读

FG 路径先录制 DXR 并求值，首张可提交的生成帧或真实帧再等呈现槽。有效等待句柄负责节奏，交换链暂忙时避免叠加 120 Hz 轮询等待。普通 DXR 可在暂忙时中断式重试一次。160 Hz 下完整 4× 的理想节奏是每秒 40 张真实帧。用户在不限帧时反馈，关闭垂直同步约 54 张，开启后约 31 张。若一组画面额外等待一个 6.25 ms 刷新周期，五个周期约对应每秒 32 组。这是可能的调度解释，具体原因和调整后帧率仍需用户用同场景时间线验证。

### 天气前景离屏回读

便利店夜景，1280×720、NRD、固定相机和合成音频。两次真实画面的天气时间相隔 25 ms。探针保留同一 RGB10 真实背景，分 ¼、½、¾、1 四个时刻绘制天气，读取 FP16 前景和 RGB10 合成结果。相邻 6.25 ms 内，透明度变化超过 0.001 的像素数为雨天 18,595–18,958，雪天 3,019–3,051。诊断版按粒子类型过滤后，地面飞溅为 57–72，檐滴为 10–15。重绘 ½ 时刻得到逐像素一致的前景和合成结果。底部字幕开关仅影响画面底部。

透明像素背景码值全部保留。SDR 和 HDR10（白点 200、峰值 1200 尼特）覆盖区域对比独立 CPU 合成，RGB10 每通道最大误差为 1 个码值。首次切入与时钟回绕时重置，晴天及关闭 FG 后停止分层。该探针只验证子帧绘制与合成，未经过 NGX 或 Present。动态相机遮挡、实际显示节奏和 HDR 观感留待实机验收。

## 4. RTX 离屏验证方法

HdrProbe 编译成功无法证明 FG 执行或图像正确。在 .tools 下另建最小独立入口，所有渲染探针必须使用 `new SpectrumAnalyzer(captureAudio: false)` 并注入合成数据，先检查构造链和隐式设备活动。无需为算法创建窗口或调用 Present。

1. 在真实 RTX D3D12 设备和 direct 队列初始化原生桥，验证 DlssGenerationCreate、DlssGenerationGetMaxMultiplier、DlssGenerationEvaluateMulti、ReconstructionDestroy 导出和 ABI。初始化命令执行并等待 fence 后才能执行 Evaluate。目标可用 1920×1080 SDR，先用相同追踪尺寸，创建 RGB10 输入、RG16F 运动、R32F 设备深度、同尺寸 RGB10 UAV 输出、4 字节 UAV 和 readback。输入状态 NON_PIXEL_SHADER_RESOURCE，输出 UNORDERED_ACCESS。开启 D3D12 debug layer 排查格式或状态问题，SDK 不接受格式时记录确切返回值，勿代换算法。
2. 用透视相机和已知深度画一个横向匀速运动的高对比物体。初帧 reset，连续输入至少十帧。物体每帧向右 16 像素时，对应表面速度为 (-16,0)。读回生成结果和禁用标志，检查各有效生成帧的质心按顺序接近前后位置间的 index/M 分点、静态背景不漂移、输出非空且不等于简单复制。再测相机平移、交替 jitter、遮挡、切镜和不同输入比例。报告分开列出每次 NGX 结果、veto 和图像误差。
3. 重复创建、销毁、切换尺寸和交错 SR/RR，测试失败恢复、设备释放与并发窗口抢占。记录 GPU 毫秒、显存、句柄、预热后线程分配。若失败先排查 DLL 版本与签名、所选适配器、驱动、NGX 发现路径、项目 ID、FrameGeneration.Available、RGB10 UAV 支持和矩阵布局。创建返回 -2 可能是 NGX 初始化或能力查询失败，不能只凭它认定显卡不支持。

## 5. 仅由用户或经当次明确授权后执行的实机步骤

1. 运行正式安装包或上节发布目录中的 Spectrum.exe，打开普通窗口的光迹万象，选择 konbini、固定相机、晴天、SDR、NRD、100% 追踪比例，先关闭歌词与额外镜头效果。从关闭 FG 开始，依次选择 2× 到 6×，比较首选、实际倍率和设备上限。分别检查 VSync 开关、上限 60、144 和不限帧。选超出设备上限的倍率后重启，确认仍保留偏好。每组结束后关闭 FG 以输出统计。
2. 查看设置页状态与 AppLog。打包时在应用 LocalState 下 Logs，回退位置为 `%LOCALAPPDATA%\SpectrumVisualization\Logs`。搜索 `DLSS FG initialized`、`DLSS FG evaluation failed` 和 `DLSS FG retired`。initialized 只证明创建成功。retired 中 evaluations 为 NGX 成功调用数，generatedSubmitted 为提交成功的生成帧，realSubmitted 为该路径提交的真实帧，skipped 为未交生成帧的轮数。Active 表示曾提交至少一张生成帧和真实帧，不能证明每轮都交足 M 张。连续四轮未交生成帧回到等待。缺输入、壁纸、其他窗口占用及失败各有提示。

   调试覆盖层每 500 ms 采样。渲染 FPS 按真实渲染次数计算，丢弃计数只含未提交的真实帧。请求 FG 时，真实与生成提交 FPS 分别统计成功的 Present，总提交 FPS 包含两者。即便本轮真实帧未交，之前成功的生成帧仍计入。RenderDiagnostics 和 MachiFramePresented 继续跟踪真实帧。

   调试耗时按每个真实渲染周期取均值，包含该周期内的生成帧。交换链等待汇总首槽、组内各槽和重试时的 DXGI 等待。Present 只计调用耗时，GPU 等待只计 CPU 等待 D3D12 围栏的时间，无法据此直接推算 GPU 利用率。CPU 工作从周期耗时中扣除以上三项和组内定时器等待，周期结束后的限帧休眠不在计时范围内。
3. 用可辨识运动和显示端实际时间线验证 DWM 是否合并了多次提交。不能仅看 NGX 成功、多次 Present 或计数增加。对比关闭 FG、开启 FG、原生目标上限三组。记录至少 60 秒的有效显示间隔、P95/P99、重复/丢帧、功耗和声画延迟，必要时用户以外部高速录像对照。再做 RR、各 SR、RawWithMotion、无运动 Raw、HDR、歌词切换、玻璃与湿地、巡航、雨雪、跨屏 DPI、壁纸、双窗口、最小化、关闭和启动中退出。
4. 稳定运行时可在上一组真实帧输出完成前录制和提交下一帧追踪。生成帧否决回读、交换链等待和组内限速仍在渲染线程执行，重负载下可能拖慢真实帧。没有独立呈现队列、动态倍率、Reflex 集成或自动按负载降级。若显示端长期合并帧、音画延迟明显或收益不足，关闭开关并保留证据。
