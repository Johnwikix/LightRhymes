# 光迹万象 DLSS Frame Generation 2× · RTX 设备交接

2026-12-15。**本次交付的是默认关闭的实验性代码，尚无 RTX 实机或离屏运行结果。** 请先读取仓库根 AGENTS.md。本轮用户仅要求接入 DLSS FG，继续使用 WinUI 3 SwapChainPanel 和原生 Composition 链。不要加入其他厂商 FG、替代算法、注入器或独立 HWND。前期 [调研稿](d3d12-frame-generation.md) 中的备选方案和建议门槛不代表本次实现。

本次已完成隔离目录中的 Windows x64 Release 非打包 NativeAOT 发布（退出码 0），核对了 Spectrum.exe、Spectrum.Reconstruction.dll、nvngx_dlssg.dll 的打包位置、厂商库签名和 SHA-256、DLSS.txt 以及中英资源键。发布仍报告 SharpGen.Runtime 裁剪汇总警告 IL2104、Satori GC 实验提示和缺少 win-x64.pubxml 的提示。未运行应用、GPU 或音频探针，未生成或验证 MSIX。临时发布文件不随交接保留。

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

- 每个窗口的 `MachiDlssFrameGeneration` 在 AppSettings、SaveSetting 默认 false，DataJsonService 双向映射，SettingsJsonContext 已涵盖 SaveSetting。开关在 WindowSettingsPage 光迹万象画质区域，状态经 ReconstructionStatus 和 GpuPanel 回 UI。存储用户请求，运行失败不改设置。
- CanvasPanel 只为 rayscape 传递请求。GpuRenderer 使用真实帧上限（含后台降频）、VSync、壁纸与尺寸调整状态。GpuGraphics 要求当前为 NVIDIA DXR、非壁纸、VSync 开启、30–120 的非零真实帧上限，目标显示刷新率至少为其两倍，整数报告允许约 1 Hz 容差。刷新率来自显式窗口对应的监视器，每秒复查。进程内只允许一个 FG 会话。关闭、暂停、尺寸重建、换效果和退出时释放；切回稳定场景后重新申请。
- [MachiDxrBackend.Record](../../Effects/Folia/MachiDxrBackend.cs) 在覆盖前一相机前提供本帧快照。NRD、RawWithMotion 取主表面对，成功的 NRD+SR、RR 取 ReconstructionDepth 与 ReconstructionMotion。纯 Raw 不写 Motion，classic、上传、加载、同帧 RR/SR 失败或无合格信号时不得插值。场景历史重置、切歌、seek、异常时间间隔或提交断序后用真实帧重建历史。运动为当前到上一帧的输入像素，桥内按追踪宽高归一。投影不含 jitter，传入 SDK 抖动而非反号的射线偏移。深度为常规 0..1。
- [RayscapeGpuEffect](../../Effects/Rayscape/RayscapeGpuEffect.cs) 保留现有重建、蒸汽、Bloom、镜头、天气和场内文字。宿主最终输出经 RecordComposition 写独立 RGB10 真实纹理，XAML 卡片留在系统合成层。场景内文字和雨雪仍一起插值，须特别看重影。HDR 路径传入实际输出标志，未单独认证。
- 原生桥共享现有 NGX 锁、设备会话和销毁机制。独立的 FG handle 与参数表、固定 376 字节 C ABI、D3D12 命令列表和 RGB10 UAV。单次 Evaluate 的 multiFrameCount 和 multiFrameIndex 均为 1。插值结果直接来自 NVIDIA。重建组件和效果模拟都只处理真实帧。
- FG 会话保留真实帧，分开提交场景和 NGX，读取 4 字节 OutputDisableInterpolation 的首字节。首帧、重置、SDK 否决时只交真实帧。其余先提交 G，再等半个真实帧周期并检查可用槽，交 R。每次重取背缓冲索引，真实帧暂忙最多再试一次。初始化、调度失败回到原始真实帧路径，关再开重试。设备移除仍由原渲染器恢复。

## 4. RTX 离屏第一轮

本次未提供运行结果。现有 HdrProbe 仅同步了新 partial 的编译依赖，**不能直接视为已覆盖 FG**。在 .tools 下另建最小独立入口，所有渲染探针必须使用 `new SpectrumAnalyzer(captureAudio: false)` 并注入合成数据，先检查构造链和隐式设备活动。无需为算法创建窗口或调用 Present。

1. 在真实 RTX D3D12 设备和 direct 队列初始化原生桥，验证 DlssGenerationCreate、DlssGenerationEvaluate、ReconstructionDestroy 导出和 ABI。初始化命令执行并等待 fence 后才能执行 Evaluate。目标可用 1920×1080 SDR，先用相同追踪尺寸，创建 RGB10 输入、RG16F 运动、R32F 设备深度、同尺寸 RGB10 UAV 输出、4 字节 UAV 和 readback。输入状态 NON_PIXEL_SHADER_RESOURCE，输出 UNORDERED_ACCESS。开启 D3D12 debug layer 排查格式或状态问题，SDK 不接受格式时记录确切返回值，勿代换算法。
2. 用透视相机和已知深度画一个横向匀速运动的高对比物体。初帧 reset，连续输入至少十帧。物体每帧向右 16 像素时，对应表面速度为 (-16,0)。读回生成结果和禁用标志，检查有效帧的质心接近前后中点、静态背景不漂移、输出非空且不等于简单复制。再测相机平移、交替 jitter、遮挡、切镜和不同输入比例。报告分开列出每次 NGX 结果、veto 和图像误差。
3. 重复创建、销毁、切换尺寸和交错 SR/RR，测试失败恢复、设备释放与并发窗口抢占。记录 GPU 毫秒、显存、句柄、预热后线程分配。若失败先排查 DLL 版本与签名、所选适配器、驱动、NGX 发现路径、项目 ID、FrameGeneration.Available、RGB10 UAV 支持和矩阵布局。创建返回 -2 可能是 NGX 初始化或能力查询失败，不能只凭它认定显卡不支持。

## 5. 仅由用户或经当次明确授权后执行的实机步骤

1. 在 120 Hz 屏先用 60 上限，或 144 Hz 屏用 72。运行正式安装包或上节发布目录中的 Spectrum.exe，打开普通窗口的光迹万象，选 konbini、固定相机、晴天、SDR、NRD、100% 追踪比例，先关闭歌词与额外镜头效果，开启垂直同步。确认关闭 FG 时画面正常，再开启 DLSS 帧生成 2×。第一组完成后关掉 FG 以输出统计。
2. 查看设置页状态与 AppLog。打包时在应用 LocalState 下 Logs，回退位置为 `%LOCALAPPDATA%\SpectrumVisualization\Logs`。搜索 `DLSS FG initialized`、`DLSS FG evaluation failed` 和 `DLSS FG retired`。initialized 只证明创建成功。retired 中 evaluations 为 NGX 成功调用数，generatedSubmitted 为提交成功的生成帧，realSubmitted 为该路径提交的真实帧，skipped 为未交生成帧的轮数。状态 Active 仅表示曾成功交出成对画面，连跳四次会回到等待。缺输入、壁纸、刷新不足、其他窗口占用及失败各有提示。普通 FPS/诊断与 MachiFramePresented 仍按真实帧更新。
3. 用可辨识运动和显示端实际时间线验证 DWM 是否合并了两次提交。不能仅看 NGX 成功、两个 Present 或计数翻倍。对比关闭 FG、开启 FG、原生目标上限三组。记录至少 60 秒的有效显示间隔、P95/P99、重复/丢帧、功耗和声画延迟，必要时用户以外部高速录像对照。再做 RR、各 SR、RawWithMotion、无运动 Raw、HDR、歌词切换、玻璃与湿地、巡航、雨雪、跨屏 DPI、壁纸、双窗口、最小化、关闭和启动中退出。
4. 当前实现优先保守同步，单槽真实帧、NGX、禁用标志回读、两次拷贝之间有 GPU 等待。生成帧提交后在渲染线程等待半周期，重负载下可能拖慢真实帧。没有异步独立呈现队列、动态倍率、Reflex 集成或自动按负载降级。请先验证视觉正确性和节奏，再根据实际耗时决定是否拆分提交槽和排队。若显示端长期合并帧、音画延迟明显或收益不足，关闭开关并保留证据。不要把这一版本当成已经通过 RTX 验收的发行版。
