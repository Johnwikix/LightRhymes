# Changelog

功能变更记录，最新在前；格式约定见根目录 AGENTS.md。

## 2027-01-01 改进 Scene 材质、子发射器、克隆事件和动态雾

- `WallpaperSceneKernelVariants.cs`、`WallpaperSceneGpuEffect.Graph.cs` 和 `WallpaperSceneGpuEffect.Host.cs` 在完成图层分配后重试项目着色器，按实际中间纹理尺寸预留额外采样，保留高分辨率模糊的双轴回退。
- `WallpaperParticleChildren.cs`、`WallpaperSceneParticlePools.cs` 和 `WallpaperSceneGpuEffect.Particles.cs` 利用设备剩余资源补入或扩充子发射器，保持父子关联和原有发射器的绘制顺序。
- `WallpaperParticleControls.cs`、`WallpaperSceneMaterials.cs` 和 `WallpaperSceneSkin.cs` 按实际绑定检查粒子控制及材质轨道，让隐藏和零权重的平面骨骼保留绑定姿势。
- `WallpaperSceneWorker`、`WallpaperScriptSession.cs` 和 `WallpaperSceneGpuEffect.Dynamic.cs` 将脚本协议升级至 v7，支持图像克隆独立响应指针、时间线和销毁回调。
- `WallpaperSceneSpatialVolumes.cs`、`WallpaperSceneGpuEffect.MeshVolumes.cs` 和 `WallpaperSceneMeshShader.cs` 让体积光跟随用户属性、动画和脚本改变距离雾及高度雾。

## 2027-01-01 改进 Scene 加载、音频响应、克隆脚本和体积光

- `WallpaperScene.cs`、`WallpaperSceneDeclarations.cs` 和 `WallpaperSceneParticlePools.cs` 在完整图层分配完成后重试可选滤镜，按最终接纳情况报告预算，允许静态粒子使用设备剩余槽位。
- `WallpaperSceneGpuEffect.Particles.cs` 和 `WallpaperSceneGpuEffect.ParticleSpace.cs` 允许固定顺序的最后一个发射器回收闲置覆盖额度，保留原有实例和整帧上限。
- `WallpaperScriptModules.cs`、`WallpaperScriptInputs.cs` 和 `CanvasPanel.SceneInputs.cs` 区分隔离执行与兼容性缺口，向当前窗口反馈实际脚本错误和绘制回退。
- `SpectrumAnalyzer.cs`、`WallpaperSceneAudioAnalysis.cs` 和 `WallpaperSceneSpectrum.cs` 按需从现有音频流分析双声道频谱，材质、粒子和脚本共享同帧数据。
- `WallpaperScriptClone.cs`、`WallpaperSceneWorker` 和 `WallpaperSceneGpuEffect.Dialect.cs` 支持更多克隆脚本语法、独立定时器和最多六个数值分量，创建时同步已授权的媒体状态。
- `WallpaperScriptHints.cs`、`WallpaperSceneFont*.cs` 和 `WallpaperSceneTextLayout.cs` 预载脚本转义字符和常用连字，支持自动折行的两端对齐。
- `WallpaperSceneSpatialVolumes.cs`、`WallpaperSceneGpuEffect.MeshVolumes.cs`、`WallpaperSceneMeshShader.cs` 和 `ShaderCatalog.cs` 按质量档分配体积光目标、采样与模糊，接入静态距离雾和高度雾。
- `WallpaperSceneImageProducers.cs` 和 `WallpaperSceneLayerInputs.cs` 保留滤镜输入的来源颜色，检查用户贴图覆盖及静态链接的透明度和尺寸。

## 2026-12-31 补全 Scene 局部滤镜、三维投影和克隆材质

- `WallpaperSceneGpuEffect.Captures.cs`、`WallpaperSceneGpuEffect.Heightfields.cs` 和 `WallpaperSceneDialectShader.cs` 在设备余量允许时使用原尺寸局部捕获、完整视差搜索和七点模糊，分开记录单通道高度图读取开销。
- `WallpaperSceneSpatial*.cs`、`WallpaperSceneGpuEffect.Mesh*.cs`、`WallpaperSceneMeshShader.cs` 和 `ShaderCatalog.cs` 为三维体积光添加阴影和投影纹理，实体材质可接收聚光投影。
- `WallpaperSceneFont.cs` 和 `WallpaperSceneFontShaping.cs` 按完整字形簇选择备用字体，补齐主字体已有基字符但缺少附标的组合。
- `WallpaperScriptClone.cs`、`WallpaperSceneWorker` 和 `WallpaperSceneGpuEffect.Dialect.cs` 为符合条件的动态克隆隔离材质脚本、定时器和着色器参数。
- `WallpaperScriptTargets.cs`、`WallpaperSceneMaterials.cs` 和 `WallpaperSceneDialectBinding.cs` 在可确定脚本写入对象时，保留其他图层同名参数的用户属性绑定。

## 2026-12-31 扩展 Scene 粒子、复杂文字和三维体积光

- `WallpaperSceneParticlePools.cs`、`WallpaperSceneGpuEffect.Host.cs` 和粒子绘制按设备余量扩大独立发射器的模拟与可见容量，保留基础方案和覆盖面积保护。
- `WallpaperFontWorker/Shaping.inl`、`WallpaperSceneGlyphRuns.cs`、`WallpaperSceneTextLayout.cs` 等改进连写、双向文本和组合字符，文字末步旋转同步绘制与命中区域。
- `WallpaperSceneSpatial*.cs`、`WallpaperSceneMeshShader.cs`、`WallpaperSceneGpuEffect.MeshVolumes.cs` 和 `ShaderCatalog.cs` 为三维场景接入点光、聚光和方向光的体积散射及深度遮挡。
- `WallpaperSceneDynamic.cs` 在已有管线中合并短着色器变体，保留更多可动态创建的图层模板。
- `WallpaperSceneLayerInputs.cs`、`WallpaperSceneImageProducers.cs` 和 `WallpaperSceneGraph.cs` 支持更多跨层背景和独立图片输入，并验证可省略的零强度折射。
- `WallpaperPropertyBindings.cs`、`WallpaperSceneDialectExpressions.cs` 和 `WallpaperSceneMaterials.cs` 把场景滑块应用到声明双轴联动的二维参数，统一原生和译制的高斯模糊缩放。

## 2026-12-31 扩展 Scene 滤镜、粒子容量和自选纹理

- `WallpaperSceneDialect*.cs`、`WallpaperTexture.cs`、`WallpaperSceneBudget.cs`、`WallpaperSceneImageExtensions.cs` 补齐径向模糊、单级纹理和降采样光束变体，优先保留已有滤镜。
- `WallpaperParticles.cs`、`WallpaperSceneGpuEffect.Particle*.cs` 在子发射器等资源分配后复用剩余容量，紧凑存储简单粒子，按当前视口核算覆盖面积。
- `WindowSettingsPage.xaml`、`SettingViewModel.SceneProperties.cs`、`WallpaperSceneTextures.cs` 和八种语言资源支持为场景图片属性选择 PNG 或 JPEG、恢复原图并提示文件失效。
- `WallpaperSceneFont*.cs` 按原程序的候选字体顺序核对缺字和脚本预载字符，保留实际字宽。
- `WallpaperSceneSpatial*.cs`、`WallpaperSceneGpuEffect.Graph.cs`、`WallpaperSceneGpuEffect.Text.cs` 区分体积光参数与启用开关，按实际投影面积复核受光图片预算。
- `WallpaperScriptTargets.cs` 识别通过数组元素修改当前图层缩放的脚本，恢复初始缩放为零的频谱柱。

## 2026-12-31 修复壁纸图库闪退，扩展 Scene 材质、事件粒子与动态文字

- `WindowSettingsPage.Video.cs`、`WindowSettingsPage.xaml.cs` 延后缩略图解码，在后台打开文件，避免图库布局时重入 XAML。控件复用、卸载及页面断开后丢弃旧请求。
- `WallpaperSceneImageDefaults.cs`、`WallpaperShaderSource.cs` 等补齐图片默认状态和滚动叠加材质，更新直绘与蒙皮管线缓存键。
- `WallpaperSceneDialectReader.cs`、`WallpaperSceneDialectFixedImage.cs` 等兼容可无歧义恢复的声明、带类型的辅助过程及固定图片表达式，图片着色器协议升至 20。
- `WallpaperSceneDialectBinding.cs`、`WallpaperSceneImagePrograms.cs` 在加载末段重新利用程序槽，保留受脚本和动画控制的参数、投影采样余量及既有资源上限。
- `WallpaperBuiltinTextures.cs`、`WallpaperSceneDialectBinding.cs` 允许辅助采样器引用本机已安装的静态精灵纹理，作品内同名文件优先。
- `WallpaperParticleChildren.cs`、`WallpaperSceneGpuEffect.Children.cs` 等让出生、跟随和死亡触发的子发射器独立计时，支持预热、延迟、路径发射、移动及受力。
- `WallpaperSceneGlyphRuns.cs`、`WallpaperSceneGlyphShaping.cs` 等在后台为脚本产生的未预载文本塑形，成组发布字形并同步绘制、命中和特效布局。

## 2026-12-31 Scene 支持动态粒子路径和复杂文字塑形，补全一批材质变体

- `WallpaperSceneDialectBinding.cs`、`WallpaperSceneImageExtensions.cs`、`WallpaperScenePrograms.cs` 等扩展作品着色器、蒙皮和光照变体，保留脚本参数并核验运动模糊历史输入。详细档覆盖本机上轮待确认的 33 处差异。
- `WallpaperSceneImageDefaults.cs`、`WallpaperSceneDeclarations.cs` 核验默认常量及未启用的法线、反射和雾效输入，减少图片材质回退。
- `WallpaperSceneBudget.cs`、`WallpaperSceneGpuEffect.Graph.cs` 等按互斥方案计算执行成本，允许大尺寸中间目标使用已获批的扩展额度。
- `WallpaperParticlePathAnimation.cs`、`WallpaperSceneGpuEffect.ParticlePaths.cs`、`GpuRenderer.cs` 等让粒子跟随父层、脚本与关键帧驱动的曲线，支持延迟发射，修正路径恢复、低帧率移动、释放和删除。
- `WallpaperFontWorker/Shaping.inl`、`WallpaperSceneFontShaping.cs`、`WallpaperSceneTextLayout.cs` 等通过 DirectWrite 预制上下文字形，按字形簇和双向级别排版、命中与绘制。
- `WallpaperScriptModules.cs`、`SceneGraph.js`、`WallpaperScriptStorage.cs` 等修正视差默认值、动态图层改名后的初始配置、跨窗口合并和 UTF-8 存储配额处理。

## 2026-12-31 Scene 支持路径粒子和脚本存储，改进材质变体与混排

- `WallpaperScenePrograms.cs`、`WallpaperSceneDialectBinding.cs`、`WallpaperSceneDialectVariants.cs` 区分编辑器标签与实际材质差异，按剩余预算编译混合、渐变和可共用的变体，保留媒体输入与动态参数。
- `WallpaperParticlePath.cs`、`WallpaperSceneGpuEffect.ParticlePaths.cs` 支持在静态三维曲线上发射、移动粒子和施加路径力，按弧长处理区间、方向与终点行为。
- `WallpaperSceneFont.cs`、`WallpaperFontWorker/Worker.cpp`、`WallpaperSceneGpuEffect.Text.cs` 对齐混排基线，改进字形边缘采样与模板、跨层和动态文字的预载。
- `WallpaperScriptHints.cs`、`WallpaperSceneWorker/Storage.js`、`WallpaperScriptStorage.cs` 增加方括号属性访问识别，按作品保存窗口内及跨窗口的脚本数据。
- `WindowSettingsPage.Video.cs`、`SettingViewModel.SceneProperties.cs`、`Resources.resw` 在重置作品参数前提示将同时清除当前窗口与该作品的共享脚本数据。

## 2026-12-31 Scene 支持多区域木偶、散景和文字锚点，改进图层交互与高分辨率合成

- `WallpaperSceneIslandRig.cs`、`WallpaperSceneSkin.cs`、`WallpaperSceneGpuEffect.Skin.cs` 读取部分 MDLV0026 木偶，按骨骼权重和外观轨切换网格与 UV 区域。
- `WallpaperSceneDialect*.cs` 支持有界采样表、散景循环和静态小数 LOD，缺少目标纹理级别时保留回退。
- `WallpaperSceneImageExtensions.cs`、`WallpaperSceneCapacity.cs`、`WallpaperSceneGpuEffect*.cs` 按设备余量补回完整合成层和图片滤镜，优先保留后续图层所需的背景采样。
- `WallpaperSceneText.cs`、`WallpaperScript*.cs`、`Host.js`、`SceneGraph.js` 让文字锚点同时影响绘制与命中，并按图层顺序处理点击阻断和拖动释放。
- `WallpaperParticle*.cs`、`WallpaperSceneGpuEffect.Particles.cs`、`WallpaperSceneGpuEffect.Ropes.cs` 修正运动顺序、重力、限速、阻尼、寿命混合和拖尾长度。

## 2026-12-30 Scene 改进频谱特效、动态文字与高分辨率合成

- `WallpaperSceneDialect*.cs`、`WallpaperSceneImagePrograms.cs` 支持更多频谱条、示波器、点阵、镜头光晕和指针透视效果，相容的图片程序可共用着色器。
- `SceneGraph.js`、`WallpaperSceneFont.cs`、`WallpaperScriptHints.cs` 让脚本新增文字复用预载项目字体，并预备部分脚本用字。
- `WallpaperSceneBudget.cs`、`WallpaperScenePatches.cs`、`WallpaperParticles.cs` 复用局部背景并按遮罩和可见范围计算开销，减少合成、波浪、模糊和粒子被跳过的情况。
- `WallpaperSceneGpuEffect.Host.cs`、`WallpaperSceneCapacity.cs` 按分辨率、显卡能力、显存和系统内存余量自动追加预算。同一显卡限一个窗口使用，条件不足或扩展资源准备失败时保留原方案。

## 2026-12-29 Scene 支持独立音轨、实时封面、项目字体与更多合成效果

- `WallpaperAudioClip.cs`、`WallpaperAudioOutput.cs` 和 `WallpaperScriptSounds.cs` 支持独立音轨、音量动画与脚本控制，静止时等待唤醒，视频仍静音。
- `WindowSettingsPage.xaml`、`DataJsonService.cs` 和八份 `Resources.resw` 新增每窗口声音开关和 0–100% 音量。默认关闭、音量 100%，调至零停止输出，应用效果预设不改变两项设置。
- `WallpaperMediaSource.cs`、`WallpaperSceneMedia.cs` 和 `WallpaperSceneGpuEffect.Media.cs` 支持在图层和材质中显示当前及上一张系统媒体封面。
- `WallpaperFontWorker` 和 `WallpaperSceneText*.cs` 隔离读取项目字体，按字形宽度布局，补充缺字并让更多文字层参与绘制。
- `WallpaperSceneGroups.cs`、`WallpaperSceneComposition.cs` 和 `WallpaperSceneGpuEffect.Backdrop.cs` 支持透明子画布、纯色层多步效果与部分背景直读。
- `WallpaperSceneLayerInputs.cs` 和 `WallpaperSceneGpuEffect.Graph.cs` 支持遮罩读取同帧较早捕获的背景，并按绘制顺序解析部分图层自身的纹理引用。
- `WallpaperSceneDialectMacros.cs`、`WallpaperSceneDialectMatrix.cs` 和 `WallpaperSceneDialectQuad.cs` 扩展表达式宏、常量矩阵和四角插值，支持更多透视、点阵和 CRT 效果。
- `WallpaperSceneDialect*.cs`、`WallpaperSceneBudget.cs` 和 `WallpaperSceneGpuEffect.Graph.cs` 扩展混色、遮罩与材质函数，恢复部分 VHS、脉冲与水波组合，按当帧投影复核采样预算。
- `WallpaperSceneBloom.cs` 和 `WallpaperSceneGpuEffect.Bloom.cs` 分别处理普通与 HDR 泛光，按分辨率调整滤波层级。
- `WallpaperSceneDenseRig.cs`、`WallpaperSceneSkin.cs`、`WallpaperSceneTypes.cs` 和 `Host.js` 支持密集平面骨架关键帧、逐骨骼透明度及更多属性曲线。
- `WallpaperTextureStream.cs` 和 `WallpaperParticles.cs` 支持两套流式动画图集、精灵与拖尾同时绘制。
- `WallpaperSceneSpectrum.cs` 和 `WallpaperParticleTypes.cs` 让材质、脚本和粒子共享按采样率估算的频谱，支持更多发射器、涡旋与湍流随声音变化。

## 2026-12-28 Scene 优化材质和文字特效预算，支持半透明阴影并扩展脚本兼容范围

- `WallpaperSceneDialectBinding.cs`、`WallpaperSceneBudget.cs` 和 `WallpaperSceneGpuEffect.Graph.cs` 让更多水波、抖动和闪光效果使用作品材质，按投影面积分配采样额度，保留原生回退。
- `WallpaperSceneDialectHlsl.cs` 和 `WallpaperSceneGpuEffect.Graph.cs` 利用空闲采样额度改善部分多层深度视差，超限时减少采样或保留原图。
- `WallpaperSceneText*.cs`、`WallpaperSceneDialectReader.cs` 和 `WallpaperSceneGpuEffect.Text.cs` 支持更多鱼眼、VHS 和透视模糊组合，减少高分辨率下文字特效回退。
- `WallpaperSceneGpuEffect.MeshShadows.cs` 和 `WallpaperSceneMeshShader.cs` 支持刚性模型投射半透明阴影，按遮挡距离调整阴影边缘，可选阴影资源创建失败时保留常规绘制。
- `Compatibility.js`、`Host.js` 和 `WallpaperScriptSession.cs` 兼容部分无父层、空可见组、位置拖动和精灵点击脚本，分别记录兼容处理与脚本错误。
- `Host.js`、`Tween.js` 和 `WallpaperScriptModules.cs` 扩展补间动画的延时、完成与取消回调，提供材质状态和字体的只读查询。

## 2026-12-28 Scene 扩展复杂材质、动态阴影、文字特效与脚本交互

- `WallpaperSceneDialect*.cs` 和 `WallpaperSceneMaterials.cs` 支持更多混合与合成方式、闪光和多次采样，修正旧版脉冲、水波、抖动及部分材质误报。
- `WallpaperSceneComposition.cs` 和 `WallpaperScene.cs` 支持脚本或动画控制的纯色图层和单步透明度遮罩，优先保留已有图层。
- `WallpaperSceneSpatial*.cs`、`WallpaperSceneMesh*.cs` 和 `WallpaperSceneGpuEffect.MeshShadows.cs` 为部分刚性模型加入聚光灯、点光源和平行光的动态阴影。
- `WallpaperSceneText*.cs` 和 `WallpaperSceneGpuEffect.Text.cs` 支持文字分色、模糊、投影与染色等特效，按字号和布局预留空间，预算不足时回退到原字。
- `Host.js`、`SceneGraph.js` 和 `WallpaperScript*.cs` 支持按 ID 查层、枚举直接子层、控制指针命中和读取渲染区坐标，区分会话内的两种存储范围。
- `WallpaperSceneAnimation.cs`、`WallpaperScriptBindings.cs` 和 `Host.js` 修正属性动画初始暂停时的取值，让首帧绘制、指针命中和脚本初始化使用同一组关键帧数据。

## 2026-12-27 Scene 支持三维相机、模型、光照与多层视频纹理

- `WallpaperSceneCamera*.cs`、`WallpaperSceneProjection.cs` 和 `WallpaperScriptPose.cs` 支持镜头路径、相机抖动、静态自动画布和图片 X/Y 倾斜，保留自动居中图层的脚本绑定，修正多级父子变换、挂点偏移与近面裁剪。
- `WallpaperSceneMesh*.cs`、`WallpaperSceneDepth.cs` 和 `WallpaperSceneGpuEffect.Mesh*.cs` 绘制部分 MDL 刚性模型、灯光和镜面反射，支持与图片、粒子共享深度及多轴零缩放恢复。
- `WallpaperSceneGpuEffect.Billboards.cs` 和 `WallpaperSceneGpuEffect.cs` 按遮挡结果绘制相机相对精灵，按项目底色清屏并保留适配画面的黑边。
- `WallpaperSceneComposition.cs`、`WallpaperSceneImage*.cs` 和 `WallpaperSceneGpuEffect.Image*.cs` 扩展受光图片、屏幕反射、背景混合、直接四边形与全屏合成。
- `WallpaperSceneDialect*.cs`、`WallpaperShaderWorker` 和 `ShaderCatalog.cs` 支持受限模型程序、图片与克隆材质和混合深度变体，按阶段校验指令与编译结果。
- `WallpaperSceneAnimation.cs` 和 `WallpaperBuiltinTextures.cs` 支持反向脉冲区间，项目缺少指定渐变遮罩时可读取安装版资源。
- `WallpaperSceneTargetPlan.cs` 和 `WallpaperSceneGpuEffect.Targets.cs` 按图层复用不同尺寸临时目标的显存，保留原预算，分配失败时回退。
- `WallpaperScript*.cs`、`Camera.js`、`Host.js` 和 `SceneGraph.js` 接入相机、灯光、模型材质及部分动画控制，修正全屏叠加层的指针命中，销毁控制器时清理监听与定时器。
- `WallpaperTexture.Video*.cs` 和 `WallpaperSceneGpuEffect.Video.cs` 异步解码包内静音 H.264 纹理，支持脚本调速和定位，保留单层全屏视频入口。
- `WallpaperParticles.cs` 和 `WallpaperSceneGpuEffect.Particle*.cs` 对齐粒子与相机投影，修正发射上限和位置摆动，支持更多长寿命定点粒子。
- 八份 `Resources.resw`、中英文 README 和[兼容性说明](design/wallpaper-scene-compatibility.md)同步实验范围与离屏验收边界。

## 2026-12-27 Scene 接入隔离脚本、作品参数与动态渲染

- `WallpaperScript*.cs`、`Build/WallpaperSceneWorker` 和 `App.xaml.cs` 通过 IPC v5 异步运行隔离的 QuickJS 模块，支持跨层控制、矩阵、定时器、`engine.animate` 与时间轴事件，退出时等待会话收尾。
- `AppSettings.cs`、`SaveSetting.cs`、`DataJsonService.cs` 和 `SettingsJsonContext.cs` 按窗口及作品保存参数覆盖，旧配置沿用项目默认值。
- `WallpaperProperty*.cs`、`SettingViewModel.SceneProperties.cs`、`WindowSettingsPage*` 和八份 `Resources.resw` 增加作品参数与恢复默认，动态项分批送入脚本，静态项合并后重载。
- `CanvasPanel.SceneInputs.cs`、`WallpaperMediaSource.cs` 和 `WallpaperSoundDuration.cs` 按需提供媒体信息及封面配色，仅解锁小组件接收左键事件，声音层只模拟静音播放状态。
- `WallpaperSceneProjection.cs`、`WallpaperScriptPose.cs` 和 `WallpaperSceneDynamic.cs` 统一图片与克隆的局部尺寸和正面透视，修正父子剪切、零缩放恢复与命中偏差。
- `WallpaperSceneRig.cs`、`WallpaperSceneSkin.cs` 和 `WallpaperSceneGpuEffect.Skin.cs` 按平面骨骼姿态放置附件并执行加权蒙皮，支持剪辑暂停、调速和混合。
- `WallpaperScriptModules.cs`、`Host.js` 和 `SceneGraph.js` 支持按当前姿态查询附件，按图层来源区分静态图片、图集动画与未知纹理，修正脚本的空值判断。
- `WallpaperSceneMaterialBindings.cs`、`WallpaperSceneAnimation.cs` 和 `SpectrumAnalyzer.cs` 接入动态材质、分量轨道、效果显隐及同帧立体声频谱。
- `WallpaperSceneDialect*.cs`、`WallpaperSceneBudget.cs` 和 `WallpaperSceneGpuEffect*.cs` 扩展着色器方言，按窗口预算优先执行完整滤镜，再用余量近似部分深度交点。
- `WallpaperSceneDialectReader.cs`、`WallpaperTexture.cs` 和 `WallpaperSceneGpuEffect.Dialect.cs` 支持静态材质按显式整数 LOD 选取 TEX 内嵌的指定纹理级别。
- `WallpaperSceneTextLayout.cs`、`WallpaperSceneGlyphs.cs` 和 `WallpaperSceneGpuEffect.Text.cs` 支持动态字号、限宽换行与多行命中，按需缓存系统字形。
- `WallpaperParticleControls.cs`、`WallpaperParticleMaterials.cs` 和 `WallpaperSceneGpuEffect*.cs` 支持发射器实时位姿、模板实例、出生属性与旧式双色粒子，区分发射量与模拟倍速。
- `WallpaperSceneBloom.cs`、`WallpaperSceneGpuEffect.Bloom.cs` 和 `WallpaperShaderSource.cs` 按作品的 SDR 或 HDR 参数渲染场景泛光。

## 2026-12-27 Scene 接入受限着色器转译、条件和跨帧资源

- `WallpaperSceneDialect*.cs`、`WallpaperSceneMaterials.cs` 和 `WallpaperSceneAnimation.cs` 校验顶点与片元程序、材质开关和输入，将受限指令转为 HLSL。超出能力时报告限制。
- `Build/WallpaperShaderWorker`、`WallpaperShaderWorker.targets`、`ShaderCompiler.cs` 和 `ShaderCatalog.cs` 隔离加载期编译，仅传输受控指令，限制进程内字节码缓存并随手动重建失效。
- `WallpaperSceneGraph.cs`、`WallpaperSceneFeedback.cs` 和 `WallpaperSceneIr.cs` 按实例条件筛选目标、操作与绑定，保留覆盖序号。支持版本交换和共享历史，拒绝同一输出的颜色与数据用途冲突。
- `WallpaperSceneGpuEffect*.cs` 和 `GpuGraphics.cs` 在 D3D12 上执行方言与跨帧写回。方言内部数据和反馈保留四个独立通道，图像交界使用预乘 sRGB。暂停时可保留已完成的场景。
- `WallpaperSceneBudget.cs` 和 `WallpaperSceneUpload.cs` 计入采样、上传、投影和反馈成本，支持单通道及双通道半浮点目标。
- `WallpaperTexture.cs`、`WallpaperScene.cs` 和 `WallpaperBuiltinTextures.cs` 支持受限的单页恒色 TEXB0001，并在指定纹理槽缺失时查找内置常量贴图，项目资源优先。
- `WallpaperBitmapDecoder.cs` 和 `WallpaperSceneGpuEffect.Dialect.cs` 在初始化时预检管线。设备不支持 SM6 或管线创建失败时，尝试重新加载原生计划。
- `WallpaperSceneDialectCompiler.cs`、`WallpaperBitmapDecoder.cs` 和 `IVisualizerEffect.cs` 在加载期间遇到缓存重建时重试一次，首次使用场景前检查编译代际。

## 2026-12-27 扩展 Scene 渲染图的目标规格与采样

- `WallpaperSceneIr.cs` 和 `WallpaperSceneGraph.cs` 统一解析固定尺寸、等比限幅和相对缩放，区分图层颜色与命名目标，校验复制和独占历史的尺寸与格式。
- `WallpaperSceneBudget.cs` 和 `WallpaperSceneGpuEffect*.cs` 共用实际目标规格，按尺寸与格式复用纹理，增加 R8、RG8 管线及按输入槽选择的重复采样。
- `WallpaperSceneMaterials.cs`、`WallpaperSceneAnimation.cs`、`WallpaperScenePrograms.cs` 和 `WallpaperShaderSource.cs` 验证单通道与双通道输入，接入闪光纹理生成与合成。

## 2026-12-27 Scene 加载与 D3D12 绘制改用通用场景声明和渲染图

- `WallpaperScene*.cs`、`WallpaperBuiltinTextures.cs` 统一解析项目与内置资源、模型、材质和效果实例，按声明编排输入槽、局部合成、复制和目标生存期，保留按层和操作定位的加载诊断。
- `WallpaperPropertyBindings.cs`、`WallpaperSceneMaterials.cs`、`WallpaperScenePrograms.cs` 和 `WallpaperScript*.cs` 共用项目默认值，按步骤解析参数、程序别名和受限标量轨道。普通图像和混合效果中的动态媒体或用户纹理只能用静态输入近似。
- `WallpaperSceneAnimation.cs` 在必要透明度或材质声明缺失时跳过依赖层，避免画出未遮罩的前景。
- `WallpaperSceneMaterials.cs` 和 `WallpaperScenePackage.cs` 在显式关闭遮罩时忽略残留贴图，图层加载回滚后允许其他图层复用同一流式图集。
- `WallpaperSceneBudget.cs` 和 `WallpaperSceneLayerInputs.cs` 支持静态隐藏层供图，拒绝图层时回滚绘制与纹理预算，保留基础链后再试排可选滤镜。
- `WallpaperSceneUpload.cs`、`WallpaperBitmapDecoder.cs` 和 `WallpaperSceneGpuEffect.cs` 共用纹理上传布局，按实际行对齐和共享纹理预检预算，避免超限场景反复重建设备。
- `WallpaperSceneGpuEffect*.cs`、`WallpaperShaderSource.cs` 和 `ShaderCatalog.cs` 按图复用目标，接入背景快照、模糊、混合与独占的上一帧历史，按物理投影限制末步滤镜，更新管线缓存版本。
- [兼容性设计与验证边界](design/wallpaper-scene-compatibility.md)记录支持范围和静态互操作依据。未知程序仍需补充受控实现，未验证原版逐像素一致性。

## 2026-12-26 修复复杂 Scene 图层丢失，扩展粒子材质、空间运动和文字脚本

- `WallpaperTexture*.cs`、`WallpaperScene*.cs`、`WallpaperBitmapDecoder.cs` 和 `WallpaperSceneGpuEffect.cs` 逐张解码并裁去静态主图的全透明边缘，紧凑存储 R8、RG88 遮罩并直接上传部分 BC1 图集，保留逻辑尺寸和采样边界，修复工坊 2825644221 等场景因贴图预算丢失前景的问题。
- `WallpaperScene.cs` 和 `WallpaperScenePackage.cs` 支持部分内置纯色层，区分特殊合成图层与资源缺失。
- `WallpaperParticle*.cs` 和 `WallpaperSceneGpuEffect*.cs` 支持部分三维朝向、世界空间轨迹、折射材质及粒子间深度读写。
- `GpuGraphics.cs`、`IGpuVisualizerEffect.cs`、`WallpaperShaderSource.cs` 和 `ShaderCatalog.cs` 为折射粒子提供前序画面快照及预编译着色器。
- `WallpaperScript*.cs`、`WallpaperSceneText.cs` 和 `WallpaperSceneGpuEffect.cs` 通过受限表达式计算时钟与日期，使用系统字体离屏生成字形，支持短 ASCII 文字和换行。
- 八份 `Resources.resw` 和中英文 README 更新兼容范围与字体替代说明。

## 2026-12-26 扩展 Scene 的绳索、子发射器、透视粒子及脚本交互

- `WallpaperParticle*.cs`、`WallpaperScene*.cs` 和 `WallpaperSceneGpuEffect*.cs` 解析并绘制部分 Rope、RopeTrail 和透视粒子，增加静态、跟随、出生及消亡触发的子发射器。
- `WallpaperShaderSource.cs` 和 `ShaderCatalog.cs` 增加绳带渲染与正式预编译入口。
- `WallpaperScript*.cs`、`WallpaperPointerSource.cs` 和 `WallpaperParallax.cs` 支持部分跨图层引用、父级变换、颜色、日期、共享变量及图像区域的指针进入和离开事件。缺少依赖或出现循环时保留原属性值。
- 八份 `Resources.resw` 和中英文 README 更新兼容范围和限制。

## 2026-12-26 扩展 Scene 二维粒子并支持部分 SceneScript 属性脚本

- `WallpaperParticle*.cs`、`WallpaperScene*.cs`、`WallpaperTexture.cs`、`WallpaperBitmapDecoder.cs` 和 `WallpaperBuiltinTextures.cs` 按项目配置解析发射器、粒子初始值、运动和材质，支持部分非整数分格图集及本机内置贴图。
- `WallpaperSceneGpuEffect*.cs`、`WallpaperShaderSource.cs` 和 `ShaderCatalog.cs` 增加精灵和拖尾绘制，按存活数和绘制面积限制开销。
- `WallpaperScript*.cs`、`IVisualizerEffect.cs` 和 `CanvasPanel.xaml.cs` 支持部分属性脚本，按时间、项目属性、指针和频谱更新图层及粒子发射速率。仅活动且绑定音频脚本的场景请求本机频谱。
- 八份 `Resources.resw` 和中英文 README 更新兼容范围和使用说明。

## 2026-12-26 扩展 Scene 的视差、图层特效和动画资源支持

- `WallpaperPropertyBindings.cs`、`WallpaperParallax.cs`、`WallpaperPointerSource.cs` 解析部分项目属性默认值，并按正交相机参数、指针和图层深度计算视差。
- `WallpaperScene*.cs`、`WallpaperSceneGpuEffect*.cs`、`WallpaperShaderSource.cs` 和 `ShaderCatalog.cs` 增加透明度、着色、水流、涟漪、虹膜、旋转、树叶摆动和光束等效果的部分配置。
- `WallpaperLibrary.cs`、`WallpaperBuiltinTextures.cs` 按需从本机安装目录读取噪声、云纹和雾贴图，未找到时跳过依赖的效果。
- `WallpaperFog.cs`、`WallpaperSceneGpuEffect.Fog.cs` 支持 fog1、fog2 雾粒子预设的部分配置，按生命周期混合相邻帧。
- `WallpaperTexture*.cs` 和 GPU 宿主扩展图集解码与多页动画播放。
- `CanvasPanel.xaml.cs`、`VideoWallpaperHost.cs`、`VideoLoopPlayer.cs` 让符合条件的单图层全画幅内嵌 MP4 使用静音循环，保留原场景路径和兼容性提示。
- 八份 `Resources.resw` 和中英文 README 更新支持范围，脚本、其他粒子和复杂相机仍有限制。

## 2026-12-26 动态壁纸原生渲染部分 Scene 项目，改善视频循环和图库滚动

- `WallpaperScene*.cs`、`WallpaperTexture.cs`、`WallpaperBitmapDecoder.cs` 和 `WallpaperSceneGpuEffect.cs` 读取项目原始资源，用 D3D12 绘制二维图层、部分关键帧动画、单页图集和部分水波、抖动、脉冲效果。脚本、交互及部分特效尚未支持。
- `SettingViewModel.Video.cs`、`AppSettings.cs` 和八份 `Resources.resw` 在选择项目后显示实际加载结果，遇到兼容性限制时标为“部分加载”，支持点击原项目重试。
- `WallpaperLibrary.cs`、`ScenePresets.cs`、`DataJsonService.cs` 仅接受本机视频及 Video、Scene 项目，Scene 沿用 `VideoPath` 保存 `project.json`，预览图仅用于缩略图。
- `CanvasPanel.xaml.cs`、`IVisualizerEffect.cs` 在窗口切换时取消旧场景加载并等待渲染线程退出。场景与视频沿用同一个效果 ID。
- `VideoLoopPlayer.cs`、`VideoWallpaperHost.cs` 通过播放列表预取下一轮视频，并校正部分 MP4 文件的起始延迟。
- `WindowSettingsPage.xaml`、`WindowSettingsPage.Video.cs` 让鼠标滚轮优先滚动图库，到达边界时滚动设置页。

## 2026-12-26 视频壁纸与 Wallpaper Engine 本地资源库

- `CanvasPanel.xaml.cs`、`VideoWallpaperHost.cs` 新增静音循环的视频场景，跟随窗口暂停与恢复，切换时释放播放器及本窗口的音频采集租约。
- `WallpaperLibrary.cs`、`WindowSettingsPage.xaml`、`SettingViewModel.Video.cs` 自动扫描各 Steam 库的工坊订阅、自建、备份和内置项目，支持按标题或 ID 搜索。视频直接播放，场景、网页和工坊预设仅显示预览图或 GIF，不执行应用程序。
- `AppSettings.cs`、`SaveSetting.cs`、`DataJsonService.cs`、`ScenePresets.cs` 按窗口保存媒体路径和画面适配方式，导出视频预设前提示将包含本机路径。原有窗口的效果不变。

## 2026-12-26 光迹万象新增 REBLUR 降噪和 SHaRC 辐射缓存

- `WindowSettingsPage.xaml`、`SettingViewModel.Folia.cs`、`RayscapeGpuEffect.cs` 将 NRD REBLUR 和 NRD RELAX 分列，旧版手选 NRD 继续使用 RELAX，自动模式依次尝试 DLSS RR、REBLUR、RELAX。
- `Nrd.cpp`、`MachiDxrBackend*.cs`、`MachiTrace.hlsl`、`MachiResolve.hlsl` 接入 REBLUR 的普通和球谐信号，保留玻璃反射与透射的 RELAX 处理。
- `AppSettings.cs`、`SaveSetting.cs`、`DataJsonService.cs` 新增默认开启的独立 SHaRC 开关，`MachiSharc*.hlsl` 在支持的显卡上复用间接光照，关闭时释放约 40 MiB 缓存。

## 2026-12-26 光迹万象默认最大反弹次数调整为 4

- `AppSettings.cs`、`SaveSetting.cs`、`MachiDxrBackend.cs`、`SettingViewModel.Experience.cs` 同步调整新窗口、缺失字段和均衡预设的默认值，保留已保存的反弹次数。中英文 README 同步更新。

## 2026-12-26 补齐辞曲新境的社区歌词模式列表，统一三个社区展开区

- `View/WindowSettingsPage.xaml`、`ViewModel/CommunityPackageInfo.cs`、`SettingViewModel.*.cs` 统一目录按钮、作品信息、参数间距和诊断布局，选中的歌词模式和光迹万象场景各只显示一次。
- `SettingViewModel*.cs` 在页面绑定前初始化歌词模式列表，展示扫描状态、空目录和未选中模式的异常，支持单独解除隔离。
- `FoliaModePluginService.cs`、`VisualizerWindowManager.cs` 在目录错误变化时同步更新，忽略已过期的扫描结果。
- `View/WindowSettingsPage.Experience.cs`、`Strings/*/Resources.resw` 支持搜索社区歌词模式设置，补齐八种语言的提示和重试文案。

## 2026-12-26 修复光迹万象和音域回响的社区设置展开内容与间距

- `View/WindowSettingsPage.xaml` 将社区插件恢复为折叠组，两页展开后列出社区作品，折叠时提示加载异常。隐藏空效果层列表，统一卡片间距。
- `ViewModel/SettingViewModel*.cs`、`CommunityPackageInfo.cs` 按目录更新作品信息，保留所选场景的预览、参数和插件故障重试入口。
- `Service/SonicModes/SonicModeService.cs`、`Strings/*/Resources.resw` 区分首次扫描和空目录，补齐八种语言的状态提示。

## 2026-12-26 补齐夜班街口、海上邮轮和社区场景的动态云层反射

- `MachiDxrBackend*.cs`、`RayscapeGpuEffect.cs`、`MachiDxrCamera.hlsl`、`ShaderCatalog.cs` 按场景材质启用共享云图，移除街景名称限制，仅海面构建额外的过滤层级。
- `MachiResolve.hlsl`、`MachiSky.hlsl`、`MachiTrace.hlsl` 让近远海面、池水、玻璃和光滑表面采样主天空的动态云层，分通道计算有色地面的水膜反射。
- `External/Folia/Machi/README.md`、`doc/RayscapeSceneGuide.md` 说明材质适用范围和反射路径，已有社区场景无需重新导出。

## 2026-12-26 修复加油站、便利店和九龙雨天积水与透明玻璃的天空反射

- `MachiTrace.hlsl` 让水膜、积水和车窗、橱窗的首跳镜面反射采样动态云层，保留干路面、涟漪、沿途遮挡和透过玻璃看到的景物。
- `MachiDxrBackend*.cs`、`MachiDxrCamera.hlsl`、`MachiResolve.hlsl`、`RayscapeGpuEffect.cs`、`ShaderCatalog.cs` 将楼窗云图改名为 `StreetSky`，三类反射共用一次更新。

## 2026-12-26 让加油站、便利店和九龙的高楼窗户反射动态云层

- `RayscapeGpuEffect.cs`、`MachiTrace.hlsl` 按楼窗反射方向采样天空，保留沿途建筑遮挡与室内亮灯。
- `MachiResolve.hlsl`、`MachiSky.hlsl` 复用主天空的体积云、天气和光照，闪电与当前帧同步。
- `MachiDxrBackend*.cs`、`MachiDxrCamera.hlsl`、`ShaderCatalog.cs` 让楼窗共享分帧更新的半球贴图，切换场景或时间跳变时整张刷新。

## 2026-12-26 修复加油站与便利店背景楼窗反射

- `city_blocks.py`、`frontages.py`、`districts.py` 让两处街景的写字楼和住宅楼共用九龙的反射玻璃，减弱亮窗的自发光，保留原有亮灯分布。
- `station.machi.br`、`konbini.machi.br` 更新内置场景，模型几何与招牌图集保持不变。

## 2026-12-26 修平九龙前场并恢复住宅楼窗反射

- `wide_streets.py`、`neighborhood.py`、`kowloon_depth.py` 移除市场前场的两块加高铺面，让桌凳、货盘和排水沟落在同一片可积水的路面上。
- `frontages.py`、`districts.py`、`city_blocks.py`、`kowloon_depth.py` 为九龙住宅楼窗换用不透光的反射玻璃，调低室内灯光亮度，保留夜间冷暖色差。
- `External/Folia/Machi/kowloon.machi.br` 重新导出九龙场景。

## 2026-12-26 重绘加油站与九龙的街道前景

- `Build/FoliaMachi/forecourts.py`、`neighborhood.py` 在加油站对面加入斜列车位、轮挡、绿化岛和警示锥，在九龙补上排水沟、果筐和夜宵桌。低矮陈设分布在两侧，保留中央视线。
- `station.machi.br`、`kowloon.machi.br` 更新内置场景，两处前场和停车位改用可积水的室外铺地材质，雨天可见倒影和涟漪。

## 2026-12-26 重制光迹万象社区样例「星轨观测站」

- `Build/RayscapeBlender/observatory.py` 重建黄道仪、开缝穹顶和折射望远镜，加入分层雪山、山谷灯火与镶嵌罗盘的观测平台。
- `doc/RayscapeSceneSamples` 更新 2.0.0 场景包、预览和可编辑工程，把歌词、译文、封面、曲名、歌手和频谱整合到三联控制台。保留场景 ID、公转速度和星核浮动参数。
- `doc/RayscapeBlender.md`、`doc/RayscapeSceneGuide.md` 补充旧版替换方法、工程对象和动画脚本索引说明。

## 2026-12-26 重绘星群与潮汐玻璃

- `doc/SonicModeSamples/community.lightrhymes.murmuration` 用白金恒星替换日蚀，两条旋臂随窗口长宽比转向，竖屏星流延伸到上下边缘。
- `doc/SonicModeSamples/community.lightrhymes.tideglass` 将彩晶琴管重绘为月下三层玻璃浪，按频段抬升浪峰，水面映出随浪形变化的倒影。
- `doc/SonicModeGuide.md` 更新频谱、历史纹理和时域重建示例。两个场景的 ID 和参数保持兼容。

## 2026-12-26 社区场景与远景雾效

- doc/SonicModeSamples、doc/SonicModeGuide.md：星群按 19 段频谱驱动四臂星系，潮汐玻璃按频率驱动 128 根彩晶琴管及倒影。
- mist/mist.hlsl：律动山脊远处与背景共用雾量，消除网格边缘的硬切。

## 2026-12-26 修复音域回响热重载、暂停与多窗口重试问题

- `Service/SonicModes` 按故障实例处理重试，接收旧版迟到的健康确认，隔离文件暂时被占用时自动重试读取。
- `Effects/Sonic/Community`、`Rendering/GpuGraphics*`、`Rendering/GpuRenderer.cs` 按程序和帧槽确认激活，暂停时清理未完成的准备任务和探测，回退时同步仍在运行的参数。
- `Model/AppSettings.SonicModes.cs`、`ViewModel/SettingViewModel.SonicModes.cs` 将资源诊断限定在出错窗口和组合，保留仍有效的选择，标明重试目标与旧版回退状态。
- `View/WindowSettingsPage*`、`Strings` 调整参数绑定容器，降低展开时误写数值的风险，修正场景参数、嵌套效果和热重载后的搜索定位。

## 2026-12-26 简化音域回响的场景选择与效果层管理

- `Service/SonicModes`、`Effects/Sonic/Community` 移除逐版本授权，已选作品自动重载，保留故障隔离、重试和可用旧版回退。
- `View/WindowSettingsPage.xaml`、`ViewModel/SettingViewModel.SonicModes.cs` 分开主场景和效果层选择，按当前作品展示参数，社区插件区仅保留目录操作与异常提示。
- `View/WindowSettingsPage.Experience.cs` 将搜索结果分别定位到主场景、效果层和插件诊断。
- `Strings`、`README*.md`、`doc/SonicModeGuide.md` 同步八种语言的界面文案、安装步骤和自动重载说明。

## 2026-12-26 修复社区设置展开闪退，命名默认场景「律动山脊」

- `View/WindowSettingsPage.xaml` 将音域回响、辞曲新境和光迹万象的社区列表、提示和预览移至展开区页脚，避免将设置卡片样式应用到其他控件。
- `Strings/*/Resources.resw`、`View/WindowSettingsPage.Experience.cs` 和文档同步场景名「律动山脊」（Rhythm Ridge），可按名称搜索，已有场景选择和预设不变。

## 2026-12-25 音域回响社区场景和特效

- `Service/SonicModes` 按内容版本授权、监视和隔离 `Plugins/SonicModes` 下的场景与图层。
- `Effects/Sonic/Community`、`Rendering`、`Native/FoliaScript` 支持自定义 HLSL 网格、全屏和计算通道、历史纹理、可选脚本及重建前后叠加。未选择插件时沿用内置渲染。
- `Model`、`Service/DataJsonService.cs`、`View`、`ViewModel` 和本地化资源支持按窗口选择、排序、调参、保存与预设，预设不携带授权。
- `doc/SonicModeGuide.md`、`doc/SonicModeSamples` 提供开发指南、清单 Schema、类型声明、两个主场景和三个特效。

## 2026-12-25 统一社区插件目录

- `Service/UserDataPaths.cs` 将歌词模式和 DXR 场景分别放入 `Plugins/FoliaModes` 和 `Plugins/RayscapeScenes`。本轮未发布，应用不扫描或迁移旧目录。
- `Service/FoliaPlugins/`、`Service/RayscapeScenes/` 保持分目录监听，校验新增的共享父目录。同步更新中英文 README、开发指南和示例安装说明。

## 2026-12-25 修复光迹万象社区场景更新与切换

- `Service/RayscapeScenes/`、`App.xaml.cs` 校验文件句柄及父目录，修复更新被无关写入延迟、替换文件误隔离、取消等待与快速重启的探针清理问题。清单参数的四个数值字段均须填写。
- `Effects/Rayscape/`、`Effects/Folia/FoliaScenePreparation.cs` 修复快速切回时管线尚未就绪、旧脚本续持及宿主故障误隔离。
- `Effects/Folia/` 校验发光面、法线和量化 UV，修复全息歌词透明区域误发光，预备社区场景的降噪回退管线。
- `Native/FoliaScript/` 限制异常文本解析，入口读取和顶层求值共享编译预算，补齐缺参和超时诊断。
- `Model/`、`Service/ScenePresets.cs`、`View/`、`ViewModel/` 修复缺包参数保存、预设导入反馈及热更新后的过期选择、快捷键和参数回写。
- `Build/RayscapeBlender/`、`doc/Rayscape*.md` 防止误覆盖工程源文件，更新失败时恢复旧包或保留备份，同步导出校验和脚本接口说明。

## 2026-12-25 光迹万象支持 Blender 社区 DXR 场景

- `Build/RayscapeBlender/`、`doc/RayscapeSceneSamples/`、`doc/RayscapeBlender.md`、`doc/RayscapeSceneGuide.md` 新增导出插件、星轨观测站工程和场景包、制作教程与格式参考。
- `Service/RayscapeScenes/`、`App.xaml.cs`、`VisualizerWindowManager.cs` 增加目录监听、版本校验、失败隔离和重试。缺包时暂用便利店，保留原选择。
- `Effects/Folia/`、`Effects/Rayscape/`、`Native/FoliaScript/` 支持独立网格、材质、灯光、媒体屏、天气与音频驱动的刚体动画，沿用五景 ID 和四景自动选择规则。
- `Rendering/ShaderCatalog.cs` 分别预编译内置与社区场景的追踪管线，保留内置五景原有的追踪着色器字节码。
- `Model/`、`Manager/SettingsJsonContext.cs`、`Service/DataJsonService.cs`、`Service/ScenePresets.cs` 按窗口和作品保存参数，预设仅带当前作品的设置。
- `View/`、`ViewModel/`、`Control/NotifyIconControl.xaml.cs`、`Strings/` 接入场景选择、预览、参数、诊断、托盘和快捷键。

## 2026-12-24 优化托盘/场景菜单惰性构建、资源加载复用与壁纸启动首帧布局

- `Extensions/MenuFlyoutExtensions.cs`、`ViewModel/SettingViewModel.TrayMenu.cs`、`MainWindow.xaml` 新增 `ItemsSourceProvider` 并仅在菜单打开或子菜单加载时构建条目，将主窗口 `SceneSwitcher` 切换为两层惰性构建；目录变更在菜单尚未展开时仅清空缓存而不提前重建。
- `ViewModel/SettingViewModel.TrayMenu.cs`、`SettingViewModel.Windows.cs`、`SettingViewModel.cs`、`SettingViewModel.Folia.cs`、`Canvas/CanvasPanel.xaml.cs`、`VisualizerWindowManager.cs`、`View/SettingsWindow.xaml.cs` 复用 UI 线程 `ResourceLoader` 实例（`CanvasPanel` 与 `VisualizerWindowManager` 按需惰性创建），避免高频读取或批量标题刷新时重复创建资源加载器。
- `VisualizerWindowManager.cs` 在 `RestoreAsync` 恢复多窗口期间延迟批量刷新窗口标题与 `WindowsChanged` 通知，并在多窗口间 `Task.Yield()` 让出首窗口布局调度。
- `Canvas/CanvasPanel.xaml.cs`、`MainWindow.xaml.cs`、`MainWindow.Wallpaper.cs` 新增正交的 `StartupPlacementPending` 状态：壁纸模式启动在 `RestoreStartupWallpaper` 完成前暂缓 `CanRender`（并在关闭、入队失败或提前切回小组件时清除），避免首帧按小组件尺寸误启动渲染。

## 2026-12-24 新增辞曲新境核心渲染与字形管线后台定向预热

- `Effects/Folia/FoliaGpuEffect.cs` 抽取 `CreateStageRootSignature` 与静态 `CreatePipeline`（与运行期共用完全一致的管线描述与缓存键），新增 `BeginStartupWarmup` / `WarmupCorePipelines` 在后台限并发预热 5 个核心 `Stage` 图形 PSO（不阻塞 `IsReady`）。
- `Effects/Folia/FoliaGpuGlyphAtlas.cs` 抽取 `SupportsGpuGlyphFormats`、`CreateRootSignature` 与静态 `CreatePipeline`，新增 `WarmupPipelines` 在格式支持时预热 4 个字形计算 PSO。
- `Rendering/GpuShaderWarmup.cs`、`App.xaml.cs` 当启动窗口包含辞曲新境时将上述后台预热接入统一任务集合与退出排空流程。

## 2026-12-24 统一启动预热后台任务收尾与光迹万象场景单飞预加载

- `Rendering/GpuShaderWarmup.cs`、`Effects/Folia/MachiDxrBackend.Pipelines.cs` 将光追管线/加速结构预热纳入统一的后台任务集合与取消令牌管理（不阻塞 `IsReady`），在 `StopAsync()` 中等待所有后台预热任务完成后再释放设备租约并销毁取消令牌，同时在 `RunStartupWarmup` 各条目检查取消状态。
- `Effects/Folia/FoliaMachi.Assets.cs`、`App.xaml.cs` 将 `Preload` 与 `Load` 统一至 `InFlightPreloads` 单飞表（单个调用方取消不中止共享解压），切换预加载目标时立即清空旧强引用；`ResolveSceneId` 新增 `(requested, title, artist)` 重载并在启动时非阻塞读取当前 `MediaInfoService.CurrentTrack` 快照作为 `auto` 场景种子。

## 2026-12-24 超分辨率能力按需掩码探测与设置页懒补全

- `Native/Reconstruction/Reconstruction.cpp` 新增 `ReconstructionCapabilitiesMasked(device, probeMask)` 按需加载/探测 XeSS、FSR、DLSS（`probeMask == 0` 立即返回 0 不加载任何厂商 DLL），保留原 `ReconstructionCapabilities(device)` 转发全量掩码以维持兼容，并重编 `Spectrum.Reconstruction.dll`。
- `Rendering/TemporalReconstruction.cs`、`Rendering/GpuDeviceLease.cs`、`Rendering/ReconstructionAvailability.cs` 将能力缓存拆为原子打包的 `(KnownMask, SupportedMask)`，保持 `HardwareRaytracing` 独立上报，新增 `IsKnown(mode)` / `AllCapabilitiesKnown` 与增量合并 `GetReconstructionCapabilities(device, requiredMask)`。
- `Rendering/GpuGraphics.cs`、`Rendering/GpuShaderWarmup.cs`、`App.xaml.cs` 启动时仅探测当前配置实际需要的超分后端（辞曲新境与空间抗锯齿路径掩码为 0，光迹万象 `Auto` 按 `DLSS → Intel XeSS → FSR → XeSS` 顺序短路探测）；切换至未探测后端时按需补探测。
- `Rendering/GpuRenderer.cs`、`Rendering/GpuPanel.cs`、`Canvas/CanvasPanel.xaml.cs`、`MainWindow.xaml.cs`、`View/SettingsWindow.xaml.cs`、`ViewModel/SettingViewModel.cs` 在打开设置窗口且存在未探测后端时后台异步补齐全部能力，未探测项保持可选避免误禁用。

## 2026-12-24 外置光迹万象 226 MB 场景与材质资源以缩小主程序体积

- `WinExSpectrumTest.csproj` 将 `External/Folia/Machi/*.bc7` 与 `*.machi.br`（共 7 个文件、226.05 MB）由 `<EmbeddedResource>` 迁至 `<Content>` 并映射至 `Assets/Machi/`（`CopyToOutputDirectory`/`CopyToPublishDirectory="PreserveNewest"`、`ExcludeFromSingleFile="true"`）。
- `Effects/Folia/FoliaMachi.Assets.cs`、`Effects/Folia/MachiDxrBackend.Materials.cs` 新增白名单流式读取入口 `OpenMachiAssetStream`（`.machi.br` 使用 `SequentialScan`，`.bc7` 使用 `RandomAccess`），按需从 `AppContext.BaseDirectory/Assets/Machi/` 打开。

## 2026-12-24 辞曲新境社区插件后台初始化与两阶段纹理懒解码

- `Service/FoliaPlugins/FoliaModePluginService.cs`、`Service/FoliaPlugins/FoliaPluginProbeCoordinator.cs` 将目录创建、上次崩溃恢复（`LoadAndCheckPreviousCrash`）与 `FileSystemWatcher` 启动移至后台线程并增加 `EnsureBootstrappedAsync` 屏障（写入新探针前强制等待恢复完成）；`InitializeAsync` 不再把调用方令牌链接到服务生命周期令牌；`RefreshAsync`/`RetryAsync` 改为通过后台工作队列执行并立即打断防抖等待，避免 UI 线程同步扫描目录或丢弃显式刷新。
- `Service/FoliaPlugins/FoliaPluginTextureDecoder.cs`、`Service/FoliaPlugins/FoliaPluginCatalog.cs`、`Service/FoliaPlugins/FoliaPluginDirectoryScanner.cs` 拆分两阶段纹理校验：扫描期仅经 `ValidateHeaderAsync` 校验帧数、尺寸与 decoded 总容量而不解码像素，完整 RGBA8 解码改为带单飞去重的 `DecodeAsync`（单窗口取消不中止其他等待方），同时优化 `TryReadFileBounded` 在已知文件长度且未增长时直接读取以消除双倍拷贝。
- `Effects/Folia/FoliaGpuEffect.cs`、`Effects/Folia/FoliaPluginGpuResources.cs` 在场景准备后台线程按需解码插件纹理并在拷贝至 upload heap 后立即释放 CPU 租约；移除 `tex.Decoded is null` 静默跳过逻辑（改为抛出 `InvalidDataException` 并触发既有运行时故障诊断与回退），修复 `StageTexture` 异常路径未释放 `upload`/`tex` 资源的泄漏。

## 2026-12-24 新增冷启动阶段耗时遥测并优化首帧关键路径

- `Service/StartupTiming.cs`、`Program.cs`、`App.xaml.cs`、`VisualizerWindowManager.cs`、`Canvas/CanvasPanel.xaml.cs`、`Rendering/GpuPanel.cs`、`Rendering/GpuRenderer.cs`、`Rendering/GpuGraphics.cs` 新增 Release/NativeAOT 可用的单次冷启动里程碑日志（进程入口、设置目录/配置加载、社区插件等待、窗口恢复、首帧提交与交换链绑定），稳态帧零分配。
- `Program.cs`、`Service/DataJsonService.cs` 将 `SettingManager` 与目录迁移初始化移至后台单飞任务并在设置目录解析完成后再异步迁移旧日志，消除启动时与 `MigrationGate` 的锁竞争，并合并启动期窗口配置与快捷键预加载。
- `App.xaml.cs` 在应用 `Preview` 覆盖后扫描全部窗口配置以尽早启动所需的 GPU/Machi 预热，仅在存在社区歌词模式窗口时以外部 2 秒超时等待插件首轮扫描（不再把超时令牌传入插件生命周期），极光之环启动改为延迟 4 秒执行后台 GPU 扫描。
- `Rendering/GpuShaderWarmup.cs` 引入显式状态机（`Idle`/`Scheduled`/`Running`/`HandingOff`/`HandedOff`/`Stopped`）与 `ScheduleDelayedSweep`，在 `GpuDeviceLease.Acquire()` 前将扫描线程设为 `BelowNormal`，确保切入 GPU 渲染或退出时延迟扫描立即取消且不阻塞。
- `Effects/Folia/FoliaAssets.cs` 为 `Noise()` 增加纯托管 8 位 PNG 解码与只读缓存，消除辞曲新境与光迹万象初始化时创建的临时 Win2D `CanvasDevice`。
- `Effects/Folia/FoliaShaderLibrary.cs` 为内置 HLSL 读取与拼接结果增加线程安全惰性缓存，减少启动建管线时的重复流读取与字符串拼接。

## 2026-12-24 移除光迹万象夜间自动生成的地面露水积水

- `Effects/Folia/Shaders/MachiTrace.hlsl` 在 `WetGround` 中移除与 `Lighting.z` 绑定的夜间 `dew` 湿润/积水下限，使城镇道路与地面（材质 4、9、39）严格按天气湿度与积水量（`SkyWetness.w` / `Puddles.w`）生成水膜和积水，修复无雨入夜后地面凭空出现积水的问题；保留赛博朋克场景主沥青路面（`StreetAsphaltMaterial`，材质 22）原有的常驻湿路与车辙积水表现。

## 2026-12-24 提升辞曲新境社区插件着色器与频谱丝带音频动效平滑度

- `Effects/Folia/FoliaGpuEffect.Plugins.cs`、`Effects/Folia/FoliaGpuEffect.cs` 为社区插件着色器常量缓冲（`energy`、`bass`、`bands[512]`、`features[18]`）新增零分配渲染帧率两级指数平滑（攻击 35 ms / 释放 200 ms / 跟随 45 ms，同插件热重载或缩放不复位），并保留 JS `onFrame` 原始频谱输入不变。
- `doc/FoliaModeSamples/spectral-ribbons/mode.js` 将 24 根单箱采样频谱柱升级为 32 根对数分带池化（`0..240`、`avg * 0.65 + peak * 0.35` + 高频倾角 + `pow(0.78)`）、三点空间平滑与帧率无关两级包络平滑（攻击 32 ms / 释放 200 ms / 跟随 42 ms），光环与 Bloom 强度同步使用两级平滑能量（攻击 40 ms / 释放 240 ms / 跟随 50 ms），零每帧分配。
- `doc/FoliaModeSamples/spectral-ribbons/bg.hlsl` 将丝带波幅调制从单箱 `FoliaBand(12/64/180)` 改为宽带特征 `FoliaFeature(0/1, 2/3, 5/6)` 均值。

## 2026-12-24 修复辞曲新境社区插件 Bloom 背景清空与频谱丝带歌词换行

- `Effects/Folia/FoliaGpuEffect.Plugins.cs` 在 `RecordCommunityPluginStage` 的 Bloom 分支补齐 `CopyScratch(commands, 3, 4, ResourceStates.PixelShaderResource)` 与 `SetFoliaState(commands)`，并将 `FoliaBloom.Apply` 参数由 `linearHdr: _hdrOutput` 改为 `preserveHighlights: _hdrOutput`（与内置 `RenderLumiere`/`Hanabi` 一致），修复开启 Bloom 且处于 SDR/HDR 时背景着色器与频谱柱被清空为纯黑的问题。
- `doc/FoliaModeSamples/spectral-ribbons/mode.js` 新增带缓存的英文按词 / CJK 按字换行与行尾标点避头排版（按 `0.86` 宽、`0.56` 可用高自适应换行并在必要时缩字，垂直居中于 `usableHeight * 0.46`），解决长歌词横向溢出窗口的问题。

## 2026-12-24 修复辞曲新境社区插件共享背景、着色器隔离与线性色域

- `Effects/Folia/FoliaPluginGpuResources.cs`、`Effects/Folia/FoliaScenePreparation.cs`、`Effects/Folia/FoliaGpuEffect.Preparation.cs`、`Effects/Folia/FoliaGpuEffect.Plugins.cs` 将插件编译着色器与静态纹理拆为不可变 `FoliaPluginGpuPackage`（后台线程创建、渲染线程在帧屏障后原子切换并释放旧包），修复切回无着色器插件（如 `tilt`）时残留旧插件 `bg.hlsl`/`post.hlsl` 覆盖共享背景的问题及跨线程提前 `Dispose` 隐患；`RecordCommunityPluginStage` 校对 `ActiveContentHash` 并为纯后处理插件补齐 `_scratch` 的 `Resize`。
- `Effects/Folia/FoliaGpuEffect.cs` 移除社区插件 `PrepareFrame` 早返回分支，使其与内置模式共用 `_data[0..25]`、`ResizeLatent()`、`_latent.Update()`、`_geometry.ClearLegacyAudio()/SampleLegacyAudio()`、`WriteTuning()`（`_data[30..37]`）以及 `_data[26,28,29,38,39]` 清零路径，修复 `latent` 缺参数/空目标、`nomand` 参数全零、`wenflash` `NativeLyric.x == 5` 残留与运行时故障后的空引用风险；`Dispose()` 先停止准备线程再释放 `_pluginGpu`。
- `Effects/Folia/FoliaGpuEffect.NativeStages.cs`、`Effects/Folia/FoliaGpuEffect.Transition.cs` 新增按 `FoliaSceneRequest` 判断的 `UsesSharedBackground` 重载，避免 `backgroundMode: "replace"` 插件在切换或切歌时误置 `_captureBackground` 导致场景提交死锁。
- `Effects/Folia/FoliaPluginGpuResources.cs`、`Effects/Folia/Shaders/PluginApi.hlsl`、`Rendering/ShaderCompiler.Plugin.cs` 将传给插件着色器的 `_fpPalette` 与 `FoliaCover(uv)` 统一解码至线性 Rec.709，并在 `ShaderCompiler.Plugin` 缓存键中纳入 `PluginApi.hlsl` 哈希与 `v2` 版本号（PSO 缓存键同步升至 `v2`）。
- 恢复误删的样例目录 `doc/FoliaModeSamples/`。
- `Service/FoliaPlugins/FoliaModePluginService.cs`、`App.xaml.cs`、`VisualizerWindowManager.cs`、`ViewModel/SettingViewModel.TrayMenu.cs`、`Control/NotifyIconControl.xaml.cs` 修复重启时已选社区模式/着色器回退到文闪的问题：`InitializeAsync()` 等待首轮目录扫描完成（启动侧限 2 秒超时保护），启动恢复、窗口打开及目录变更（热重载）时统一重新解析 `ResolveFoliaSelection`，托盘菜单订阅 `CatalogChanged` 与 `EffectiveFoliaSelection`。
- `ViewModel/SettingViewModel.TrayMenu.cs`、`Control/NotifyIconControl.xaml.cs` 修复社区模式回退时快捷菜单单选项选中态、子菜单标题及子模式快捷键循环未跟随回退目标（`EffectiveFoliaSelection.EffectiveId`）的问题（设置页选择器仍保留原请求以展示诊断与重试）；托盘展开前统一刷新菜单并在两阶段同步 `RadioMenuFlyoutItem`，避免打开期间目录重建导致错位或互斥冲突。

## 2026-12-24 辞曲新境社区歌词模式插件系统与倾斜模式样例化

- 新增基于 **QuickJS-ng v0.19.0**（纯 C 沙箱，无 `eval`/`Function`/WASM/异步/IO）的原生桥接 `Native/FoliaScript/`（`Spectrum.FoliaScript.dll`）与托管封装 `Effects/Folia/Scripting/`，固定依赖与校验锁位于 `External/Folia/quickjs-ng/`；每帧经单次 `FoliaScript_Frame` 调用在 C 侧直接写入 112 字节 `FoliaInstance`，支持软预算（2 ms）/硬超时（8 ms）与取消隔离。
- 新增社区插件目录与安全加载管线 `Service/FoliaPlugins/`（Manifest v1 校验、重复键/符号链接/越界路径拦截、单层嵌套发现、重复 ID 冲突保护、内容哈希隔离与崩溃/TDR 探针 `active-probe.json`/`quarantine.json`、`FileSystemWatcher` 防抖热重载）。
- 新增隔离 HLSL 插件管线 `Rendering/ShaderCompiler.Plugin.cs`、`Rendering/ShaderIncludeSandbox.cs`（2 槽 `ID3DInclude` 内存快照沙箱与 `D3DReflect` 寄存器白名单）、`Effects/Folia/Shaders/PluginFullscreen.hlsl`、`PluginApi.hlsl`、`Effects/Folia/FoliaPluginGpuResources.cs`；修复 `Effects/Folia/FoliaBloom.cs` 图形模式背景权重默认 0.25 导致插件背景变暗的问题（社区模式显式传 `backgroundWeight: 1f`）；通过 `IGpuFrameCompletionObserver` 与 `GpuGraphics.cs` 在 10 帧健康完成后清除 GPU 探针。
- 新增设置持久化与动态 UI：`Model/FoliaModeId.cs`、`SaveSetting.FoliaPlugins.cs`、`AppSettings.FoliaPlugins.cs`、`Manager/SettingsJsonContext.cs`、`Service/DataJsonService.cs`、`Service/ScenePresets.cs`、`ViewModel/FoliaPluginParameterViewModel.cs`、`ViewModel/SettingViewModel.FoliaPlugins.cs`、`View/WindowSettingsPage.xaml(.cs)` 及全部 8 种语言 `Resources.resw`（`RequestedId` 与 `EffectiveId` 分离、OneWay `ItemsSource`/`SelectedIndex` 防栈溢出、动态托盘子菜单与可运行模式快捷键循环）。
- 抽离原生倾斜（`tilt`）为官方样例模板 `doc/FoliaModeSamples/tilt/`（`community.lightrhymes.tilt`），移除 `FoliaTilt*.cs`、`FoliaModeId.LegacyTilt`（保留槽位 `5` 永久禁用）及 8 份 resw 中的旧 `tilt` 键；新增全功能参考插件 `doc/FoliaModeSamples/spectral-ribbons/` 及文档 `doc/FoliaModePlugin.d.ts`、`doc/FoliaModeManifest.schema.json`、`doc/FoliaModePluginGuide.md`。
- 兼容与迁移：存量用户配置的 `FoliaLyricMode = "tilt"` 在 `FoliaSettings.NormalizeLyricMode` 中自动映射为 `"community.lightrhymes.tilt"`；若用户未安装该社区插件，界面保留原请求并回退至默认 `"wenflash"` 渲染；内置歌词模式精简为 17 个。

## 2026-12-24 持久化用户数据与日志迁移至文档目录

- 新增 `Service/UserDataPaths.cs` 统一管理 `Documents\LightRhymes\` 下的 `Settings\`、`Presets\`、`MyLyrics\`、`Logs\` 路径与一次性幂等迁移；迁移按不覆盖、跳过 `.tmp`、`session.json` 后置提交、保留源副本及 `.storage-migration` 完成标记执行，避免卸载重装后丢失或复活已删除文件。
- `Service/DataJsonService.cs` 将窗口设置与快捷键存储切换至 `Documents\LightRhymes\Settings\`（预览模式仍隔离在 `AppContext.BaseDirectory`）；迁移失败或目标不可写时回退原包目录，避免丢失存量配置。
- `Service/ScenePresets.cs`、`Services/Lyrics/SongLyrics.cs` 将收藏场景预设与手动歌词切换至 `Documents\LightRhymes\Presets\` 和 `MyLyrics\`，并避开 MSIX 对 `%LOCALAPPDATA%` 的虚拟化重定向。
- `Program.cs`、`Service/AppLog.cs` 将日志目录切换至 `Documents\LightRhymes\Logs\`（启动后异步迁移旧日志并保留原修改时间戳），在目标不可写时自动回退至包 `LocalState\Logs` 或 `%LOCALAPPDATA%\SpectrumVisualization\Logs`。
- 兼容与范围：`PipelineCache`、`ShaderCache`、`GlyphCache` 与默认 `LyricsCache` 保持原位；若 `Documents\LightRhymes\Settings\Windows\session.json` 已存在则优先保留文档目录数据，不与旧包目录混并。

## 2026-12-24 修复退出等待、共享设备恢复与歌词缓存误删

- `App.xaml.cs`、`Helper/SingleInstance.cs`、`VisualizerWindowManager.cs`、`MainWindow.xaml.cs` 在等待会话操作前记住位置、停渲染并隐藏窗口，重启等待旧实例完成设置保存与窗口交接。
- `Rendering/GpuPipelineCache.cs` 仅在进程确定退出后将光追管线的缓存引用保留到系统回收，避免驱动在最后一次释放时长时间阻塞。普通关窗、重建与设备恢复保留显式释放。
- `Rendering/GpuDeviceLease.cs` 区分普通渲染异常与设备失效，防止不同租约组重复管理同一个设备。
- `Services/Lyrics/LyricsDiskCache.cs` 覆盖、清空和自动淘汰前验证缓存归属，非缓存文件不占配额。`SongLyrics.cs` 统一导入歌词的序列化读写大小限制。
- `External/Lyricify.Lyrics.Helper/Parsers/LrcParser.cs` 两个入口共用逐行解析，保留时间戳后的方括号歌词，隔离未闭合的坏行。
- `Services/MediaInfoService.cs` 按快照发布顺序在锁外分发事件，避免旧标题和封面回流。
- `Backdrop/WallpaperBackdropSurface.cs` 协调取消和后台任务结束后的释放。`VisualizerWindowManager.cs` 排队处理壁纸冲突并重新核对显示器占用。
- `Audio/LoopbackWaveFormat.cs`、`doc/verification/AudioProbe.cs.txt` 校验多声道转立体声标记。`View/WindowSettingsPage.xaml(.cs)`、`doc/verification/ui-test.ps1` 按窗口和控件标识定位，测试后恢复原效果和封面律动设置。

## 2026-12-24 退出时立即隐藏可视化窗口并记录 GPU 管线释放与退出分段耗时

- `MainWindow.xaml.cs`、`Helper/DesktopWallpaperHost.cs`、`VisualizerWindowManager.cs` 在保存窗口位置与调用 `PrepareToClose()` 并启动 `StopRenderingAsync()` 后，立即通过 `HideForClose()` 隐藏小组件或壁纸子窗口（壁纸恢复时 `showWindow: false` 清除 `WS_VISIBLE` 避免销毁前闪窗），在 `await Task.Yield()` 退回托盘菜单点击回调后先行释放托盘图标与宿主窗口，同时保持原有异步 GPU 队列排空与在途帧退出屏障。
- `Rendering/GpuPipelineCache.cs`、`Rendering/GpuDeviceLease.cs`、`Rendering/GpuGraphics.cs`、`App.xaml.cs` 保持既有磁盘缓存键格式与释放顺序不变，将管线对象释放移出 `Gate` 锁并逐项计时（记录可读 GPU/驱动版本、总耗时、最大单项及 ≥100ms 的慢管线），补齐设备租约、`GpuGraphics.Dispose` 及应用退出各阶段耗时日志。

## 2026-12-23 修复第二轮 review 发现的混合模式、LRC 解析、并发竞态与探针问题

- `Effects/Folia/Shaders/Machi.hlsl`、`Effects/Rayscape/RayscapeGpuEffect.cs` 将 `TidegateLyricsPS` 改为双源输出（`SV_Target0` 携带 `1.0 + ink.a` alpha 哨兵，`SV_Target1` 携带覆盖度 `ink.a`），RGB 改用 `Blend.InverseSource1Alpha`（PSO 版本键 `v6` → `v7`），修复 FP16 目标上 `1 - (1 + ink.a) = -ink.a` 负向混合破坏文字背景的问题。
- `Effects/Folia/Shaders/MachiTrace.hlsl` 对非玻璃高光 `ReflectionMotion` 按 `(s.p, s.n)` / `(s.previousP, s.previousNormal)` 镜像反射点并校验 `SignedViewZ` 范围，越界回退主表面运动矢量。
- `External/Lyricify.Lyrics.Helper/Parsers/LrcParser.cs` 在全部 6 处 `AttributeContent` 回退分支补齐 `currentTimestampPosition = 0`，修复非法时间戳标签导致后续整首歌词被吞掉的问题。
- `Services/MediaInfoService.cs` 释放 `_gate` 并先派发 `EmptyTrack` 清空通知，再发起新会话属性读取或时间线刷新，防止清空事件晚于新曲目到达。
- `Backdrop/WallpaperBackdropSurface.cs`、`View/SettingsWindow.xaml.cs`、`Rendering/GpuPanel.cs`、`Effects/Folia/FoliaMachi.Assets.cs` 在 `StartBake` 替换 `_renderCts` 时同步清空 `_inFlightSpec`；`OnClosing` 失败提示回到 UI 线程调用 `ShowTrayWarning`；`BindFromWorker` 取消时通过 `canceled` 标志拦截迟到回调；`Preload` 将 `InFlightPreloads.GetOrAdd` 移入 `PreloadGate` 锁内。
- `Effects/Folia/FoliaSong.cs`、`Effects/Folia/FoliaGpuEffect.Textures.cs`、`Effects/Folia/Shaders/GlyphCorrection.hlsl`、`Effects/AnimatedTrackText.cs`、`Services/Lyrics/LyricsDiskCache.cs` 补齐索引并列稳定排序、`SetImage` 同步复位 `_pending[slot] = false`、`DiagonalArtifact` 的 `NaN` 比较、`ResetLayout()` 置空 `_effect` 及 `ClearAsync` 内捕获 `File.GetAttributes` 异常。

## 2026-12-23 修复光迹万象预加载与预热竞态、雾光海面边界及 DXR 着色器精度问题

- `Effects/Folia/FoliaMachi.Assets.cs` 使用 `PreloadGate` 与代际计数协调 `_preloadedScene` 的写入、消费与清理，避免并发 `Load`/`ClearPreload` 钉住过期场景；`Preload` 异常改为记录并返回 `null`，不再产生未观察的失败 `Task`。
- `Effects/Folia/MachiDxrBackend.Pipelines.cs`、`Effects/Rayscape/RayscapeGpuEffect.cs` 在 `TryCreateInlinePasses` 回填 `passes[fallback]`；在 `RunStartupWarmup` 与 `WarmupGraphicsPipelines` 中检查 `GpuPipelineCache.Generation`；在 `EnsureInlinePass` 锁内 `QueryInterface` 持有设备与根签名 COM 引用并释放，消除并发 `Dispose` 竞态。
- `Effects/Rayscape/RayscapeGpuEffect.cs`、`Effects/Folia/Shaders/Machi.hlsl` 为蒸汽绘制增加 `_machiSteamCount > 0` 守卫并将 `fogLight`/`beamFogLight` 状态转换移至绘制之后；`TidegateLyricsPS` 改用 `BlendOperation.Max` 并输出 `ink.a > .001 ? 1.0 + ink.a : 0.0`（同步升级 PSO 版本键 `v5` → `v6`），避免与 `NeonPeak` 小于 1 的目标 alpha 冲突。
- `Effects/Folia/MachiDxrBackend.cs` 在 RR 失败回退且 `FogReuse = FogMode.Full` 时重置 `_fogStored = false`。
- `Effects/Folia/Shaders/MachiFog.hlsl`、`Effects/Folia/Shaders/Machi.hlsl` 在 `SkyHalfPixel > 0 && CenterPostDepth == 0` 路径改用 `TracePrimarySurface` + `IntersectDistantOcean` 消除游轮远海雾接缝，并对齐 `IntegrateBeamFog`（`min(cell * 2 + 1, size - 1)`）与 `BeamFogScatter`（`cellPos = (uv * float2(w, h) - 1.5) * .5`）采样中心。
- `Effects/Folia/Shaders/MachiTrace.hlsl` 在 `FollowOptical` 累加 `traveled += hit.t` 并修正水体全反射 `inWater` 判定；为 `ContinueOpticalPath`、`Scatter` 与主光学分支补齐 `refract` 零向量回退反射；将低粗糙度非玻璃高光命中（`roughness < .35`）接入 `ReflectionMotion`。
- `Effects/Folia/Shaders/MachiRestir.hlsl` 仅在零辐射累计或 `Reconnect` 成功分支递增 `age`；`Effects/Folia/Shaders/MachiSky.hlsl` 在 `CloudBank` 中依据 `weather`、`mass`、`lobes` 上界提前返回，跳过无效的 `rolls`/`wisps` 噪声采样。

## 2026-12-23 修复 D3D12 TDR 恢复、MSIX 着色器缓存路径、硬件遥测与原生 C++ 桥接问题

- `Rendering/GpuDeviceLease.cs`、`Rendering/GpuGraphics.cs`、`Rendering/GpuRenderer.cs` 将设备租约改为按实例引用计数（`SharedDevice`），在 `Acquire()` 锁内检查 `Invalidated` 与 `DeviceRemovedReason`；在 `pauseRequest`、非活跃分支与主循环异常中统一失效并释放旧设备，避免 TDR 后工作线程永久退出或已挂起窗口钉住失活设备。
- `Rendering/ShaderCompiler.cs`、`Rendering/RenderCacheFile.cs`、`Rendering/GpuPipelineCache.cs`、`App.xaml.cs` 在应用启动时将运行时着色器缓存切换至可写 `LocalCacheFolder\ShaderCache` 并保留打包目录作只读回退；编译失败时移除 `Lazy` 缓存项，`CompileToDirectory` 写入失败抛异常；`ClearForRebuild`/`Save` 将磁盘 I/O 移出 `Gate`（改用独立 `DiskGate`），按设备指针释放失效 PSO，`RenderCacheFile.Clear` 改为逐文件容错清理。
- `Rendering/GpuPanel.cs` 在 `BindFromWorker` 订阅 `DispatcherQueue.ShutdownStarting` 取消等待并先检查 `_stopping`，防止 UI 消息循环关闭时渲染工作线程死锁。
- `Rendering/HardwareTelemetrySampler.cs`、`Rendering/HardwareTelemetrySampler.Intel.cs` 将 `SamplerSession` 移入 `try` 并在构造函数失败时释放已初始化探针；`DxgiAdapterProbe` 优先经 `IDXGIFactory6.EnumAdapterByGpuPreference(HighPerformance)` 选卡并回退 `EnumAdapters1`；`IgclProbe` 夹紧二次枚举数量并按 100 字节上限解码 UTF-8 设备名。
- `Native/FoliaText/FoliaText.cpp`、`Native/FoliaText/FoliaGlyphOutline.h` 补齐 `Make<OutlineReceiver>()` 空指针检查与 `<algorithm>`/`<cmath>`；GPU 字形极性探测改在形状包围盒外部配合 `OverlappingContourCombiner<TrueDistanceSelector>` 与 `FillContainsPoint` 校验，避免同向重叠轮廓翻转极性。
- `Native/Reconstruction/Reconstruction.cpp`、`Native/Reconstruction/DlssFrameGeneration.inl`、`Native/Reconstruction/Nrd.cpp`、`Rendering/GpuGraphics.FrameGeneration.cs` 将 `NgxSession::retained` 改为引用计数 `retainers`；为 DLSS-SR 设置 `FreeMemOnReleaseFeature`，补齐 `mode == 5`/`7` 与必需纹理/尺寸校验；`NrdAvailable` 增加 `catch (...)`；`GenerationSession.Dispose` 幂等并对齐 `uint` P/Invoke 签名。
- `External/Upscalers/Restore.ps1`、`External/NRD/Rebuild.ps1`、`WinExSpectrumTest.csproj`、`Rendering/FoliaTextAssets.targets` 移除 PS 7 专属 `-AsHashtable` 以兼容 Windows PowerShell 5.1，下载校验改用 `try/finally` 清理 `.download` 临时文件，`FoliaTextAssets.targets` 改用 `$(PkgMicrosoft_Graphics_Win2D)` 定位 Win2D 头文件。

## 2026-12-23 修复窗口与壁纸生命周期、并发弹窗、无障碍键及多语言本地化缺失

- `MainWindow.xaml.cs`、`MainWindow.Wallpaper.cs` 统一使用 `_appWindow.TitleBar.ExtendsContentIntoTitleBar`，修复退出全屏或壁纸模式后自定义标题栏拖拽区失效；启动恢复壁纸失败且 `IsLocked` 为真时补调 `ApplyLock()` 与全屏恢复，避免“僵尸锁定态”；锁定态跳过全屏遮挡暂停、禁用最小化/最大化命令与全屏无边框样式快照、悬停期间暂停 `_idleTimer`；关闭壁纸宿主时不传入 `SwpShowWindow` 防止闪窗并解绑 `_settingsKey`。
- `Backdrop/CustomMicaSystemBackdrop.cs`、`Backdrop/CustomAcrylicSystemBackdrop.cs`、`Backdrop/ThemeStyleHelper.cs` 检查 `IsSupported()` 并回退，连接失败与关闭时完整解绑并释放控制器；浅/深色跟随窗口 `ActualTheme` 而非启动快照，`SetAppTheme` 调整顺序避免重复烘焙。
- `Backdrop/WallpaperBackdropSurface.cs`、`Helper/DesktopWallpaperReader.cs` 将跨进程 `IDesktopWallpaper` 读取移出 UI 线程至后台防抖任务，在工作线程 `finally` 中释放 `CancellationTokenSource` 并在写缓存前复核有效状态；修复 `bestOverlap = 0` 避免零重叠误选首屏。
- `Helper/WallpaperOcclusionDetector.cs` 为 `IsForegroundFullscreen()` 补齐可见性、最小化、透明/穿透、Cloaked 与扩展边框过滤。
- `Helper/ScreenLuminanceSampler.cs`、`Effects/AuroraRingEffect.cs` 采样带全部在虚拟屏外时提前退出不创建 GDI 对象，改用 `[ThreadStatic]` 缓冲并将采样移至后台单飞执行。
- `App.xaml.cs` 在 `ExitAsync` 开头提前释放单实例互斥量，避免退出窗口期内再次启动被误吞。
- `VisualizerWindowManager.cs`、`VisualizerWindowManager.Policies.cs`、`View/SettingsWindow.xaml.cs`、`View/WindowSettingsPage.Presets.cs`、`View/WindowSettingsPage.xaml.cs` 为 `ResolveWallpaperConflict` 增加单飞守卫并按原 `target` 回滚，等待 `PageHost.Loaded` 并取消同页旧弹窗；`ShowDialogAsync`/`SaveScene`/`Favorites` 统一守卫 `_dialog` 与 `XamlRoot`；快捷键警告标题改走本地化 `AppMainTitle`；关闭设置页改为异步落盘不再阻塞 UI 线程。
- `View/WelcomeDialog.xaml.cs` 按 `MachiAvailable` 禁用光迹万象选项；`ViewModel/MainViewModel.cs` 锁定态同步禁用窗口按钮；`ViewModel/SettingViewModel*.cs`、`Service/ScenePresets.cs` 停止重置后的多余防抖落盘、补齐定时器异常捕获与异步后 `_disposed` 保护、安全清理 `.tmp` 文件。
- 移除未引用的 `Service/DataService.cs`、`Converters/RadioButtonTagToBoolConverter.cs`、`Style/ConverterDictionary.xaml` 及 `App.xaml`/`.csproj` 引用。
- 八种语言 `Strings/*/Resources.resw` 修复 5 个无障碍键缺失的 `[using:Microsoft.UI.Xaml.Automation]` 前缀，并为 `de-DE`/`es-ES`/`fr-FR`/`ja-JP`/`pt-BR`/`ru-RU` 补齐缺失的 13 个帧生成与调试覆盖层词条（全部 8 份 772 键完全对齐）。

## 2026-12-23 修复音频重连与多声道采集、SMTC 会话状态、歌词解析及定位刷新问题

- `Audio/SpectrumAnalyzer.cs`、`Audio/LoopbackWaveFormat.cs` 为每次采集尝试分配独立的 `captureStop` 并在重启前在 `_pcmGate` 下调用 `ResetCaptureAnalysis()`（避免断连期间特征冻结、重连后混入旧帧）；`AppendStereo` 过滤 `NaN`/`Infinity` 采样；`OnDefaultChanged` 仅响应 `AudioDeviceRole.Default`；超过 2 声道的共享模式输出设备改按双声道 float 配合 `AutoConvertPcm | SrcDefaultQuality` 采集，兼容多声道声卡并保持 NativeAOT 安全。
- `Services/MediaInfoService.cs` 切换会话时立即清空上一会话曲目快照，在释放 `_gate` 后发起属性读取并给 `TryGetMediaPropertiesAsync()` 增加 5 秒超时，将事件派发移出 `_snapshotGate` 并逐项隔离异常；`IsPlaying`/`Position`/`Duration` 改为不可变原子快照；`async void` WinRT 回调补充顶层异常保护，并在 `StopAsync` 末尾释放 `_lifetime`。
- `Services/FoliaPlaybackService.cs` 在 `RespectExifOrientation` 后针对 90°/270° 旋转封面交换返回宽高。
- `Services/Lyrics/SongLyrics.cs` 重置手动歌词时先判 `File.Exists`，`File.Move` 成功后置空临时路径并保护清理，`ReadAsync` 使用共享读写模式并限制文件大小。
- `Services/Lyrics/LyricsDiskCache.cs` `ClearAsync` 按 `IsCacheFailure` 跳过异常条目并补充写入时的 256 个 / 64 MiB 淘汰上限。
- `Services/Lyrics/LyricsOnlineSearch.Providers.cs` `LookupLrcLibAsync` 改用 `TryGetProperty` 与类型检查处理 `null`/缺失字段。
- `Services/MachiLocationService.cs` 定期刷新遇临时超时不再清空已获取的有效坐标，仅在权限被拒或暂停时清空。
- `External/Lyricify.Lyrics.Helper/` `Searcher` 去重并按序查询且不重复首轮请求；`Qrc/Decrypter` 增加解压上限、十六进制偶长度、8 字节对齐与 BOM 越界校验；`Qrc/XmlUtils` 为正则加超时并使用禁 DTD `XmlReader`；`LrcParser` 在 `finally` 归还 `ArrayPool`、过滤非数字时间戳标签并安全截断 `>3` 位小数；`BaseApi`/`Proxy`/`Kugou`/`Netease`/`QQMusic` 配置 `SocketsHttpHandler` 连接生命周期、升级 HTTPS 并将未使用的匿名对象 JSON 改为 `JsonObject` 以兼容 NativeAOT。

## 2026-12-23 修复极光之环曲目动画、进度环竞态与热路径绘制分配

- `Effects/AnimatedTrackText.cs`、`External/AnimatedTextBlock/ITextEffect.cs`、`External/AnimatedTextBlock/Effects/TextFadeEffect.cs`、`External/AnimatedTextBlock/Effects/TextWipeEffect.cs` 新增 `IWholeLayoutTextEffect` 接口统一驱动 `"fade"` 与 `"wipe"` 整块过渡动画并跳过字素级 diff，修复 `"fade"` 动画失效并持续 1 秒空耗重绘的问题。
- `Effects/AuroraRingEffect.cs` 移除跨 UI/渲染线程读写的 `Stopwatch` 与 `_timelineBase`，改为直接零分配读取 `MediaInfoService.Clock`（修复暂停倒跳与线程竞态）；将封面裁剪圆固定为 `_albumRadius` 并通过变换矩阵施加脉冲、移除外层冗余 `CreateLayer`；修正进度环末尾漏画 1 段的越界索引。
- `External/AnimatedTextBlock/Effects/{TextWipeEffect,TextBlurEffect,TextMotionBlurEffect,TextPivotEffect}.cs` 复用渐变遮罩画刷与 D2D 效果实例并在模糊/旋转近似为零时跳过离屏 `CanvasCommandList`，随 `AnimatedTrackText` 切换或设备重建释放。
- `Canvas/CanvasPanel.xaml.cs` 调试覆盖层改为上报极光之环降帧后的实际 `EffectiveRate`。

## 2026-12-23 修复辞曲新境核心、字形纠错着色器及多歌词场景缺陷

- `Effects/Folia/Shaders/GlyphCorrection.hlsl` 修复 `DiagonalArtifact` 中 `0 / 0` `NaN` 绕过极值范围检查并误覆写 MSDF 边角的问题。
- `Effects/Folia/FoliaGlyphStore.cs`、`Effects/Folia/FoliaGpuGlyphAtlas.cs` 将 `FoliaCachedGlyph.CpuTile` 设为 `volatile` 并经 `StateGate` 与 `Resident` 原子交接，避免渲染线程完成上传后后台回写造成永久滞留；`FoliaGlyphBatch.Buffer<T>` 补充 `Map` 异常资源释放。
- `Effects/Folia/FoliaSong.cs` 改为先按时间戳稳定排序再计算行尾 `End` 与词级估计结束时间，并在 `FullSyllableInfo` 子项为空回退行级切词时重置 `WordSynced = false`。
- `Effects/Folia/FoliaGpuEffect*.cs`、`Effects/Folia/FoliaBloom.cs` 释放旧 D3D12 资源后立即置空避免失败保留悬空引用；`FoliaGpuEffect.Pipeline` 缓存键纳入 `target` RTV 格式。
- `Effects/Folia/FoliaEarcut.cs` 避免已清空分块反复全环扫描；`Effects/Folia/FoliaThemeResolver.cs` 修正 `Source` 缓存判断不对称及空 `_settings` 检查。
- `Effects/Folia/FoliaDiorama.cs` 补上 `(li - index) switch` 括号，修复第 0 行不可见与整曲景深淡出失效。
- `Effects/Folia/FoliaLumiere*.cs` 对齐字形与轨迹/爆闪/回声索引边界并修正 `_trailPoints` 容量，预分配 `_windowCache` 消除 3 层绘制的重复姿态与光照计算，钳位极窄竖屏 `MaxWidth`，线条循环空路径改 `continue`。
- `Effects/Folia/FoliaNebbia.cs` 在重叠让行判定后将 `Gone` 延长至 `FogAt + 16`（无呼吸让行不超过 `YieldAt + 0.4`），让湿墨珠完成 12 秒淡出。
- `Effects/Folia/FoliaHanabiCollage.cs` 移除将窗口栏像素高度 `item.Bar` 误转为 RGB 颜色的回退，恢复粉色默认标题栏；`Effects/Folia/FoliaHanabi.cs` 修正空段落跳过时的 `_paragraph` 索引。
- `Effects/Folia/FoliaTiltSentences.cs` 阻止 `SplitByPairs` 匹配左括号前的右括号并保护中点回退不劈开 UTF-16 代理对；`Effects/Folia/WenflashLyricStage.cs` 改用 `Rune.TryGetRuneAt` 防止孤立代理码点抛异常。

## 2026-12-23 全局快捷键改为切换当前效果子模式

- `ViewModel/SettingViewModel.TrayMenu.cs`、`VisualizerWindowManager.Policies.cs`、`Model/ShortcutSettings.cs` 将原「光迹万象上一个/下一个场景」快捷键命令改为 `PreviousSubMode` / `NextSubMode`，按当前活动效果循环切换其子模式（辞曲新境切换 `FoliaSettings.LyricModes`，光迹万象切换 `FoliaMachiScenes`，极光之环与音域回响无子模式时不操作；保留枚举名 `PreviousRayscapeScene` / `NextRayscapeScene` 以兼容既有 `shortcuts.json`）。
- 八种语言 `Resources.resw` 同步更新 `ShortcutPreviousRayscapeScene` / `ShortcutNextRayscapeScene` 为「上一个/下一个子模式」对应文案。

## 2026-12-23 光迹万象改善车灯体积雾与夜间远景亮度

- `Effects/Folia/MachiDxrShaders.cs`、`Effects/Folia/Shaders/MachiTrace.hlsl`、`Effects/Folia/Shaders/MachiRestir.hlsl`、`Effects/Folia/Shaders/MachiFog.hlsl`、`Effects/Folia/MachiDxrBackend.cs`、`Effects/Folia/MachiDxrBackend.Lighting.cs`、`Effects/Folia/MachiDxrBackend.Geometry.cs`、`Effects/Folia/MachiDxrBackend.RayReconstruction.cs`、`Effects/Folia/MachiDxrBackend.Pipelines.cs`、`Effects/Rayscape/RayscapeGpuEffect.cs`、`Effects/Folia/Shaders/Machi.hlsl` 将定向车头灯（`profile != 0`）从 1/4 分辨率 `4×2` 交错采样的 `FogLight` 拆分至独立 1/2 追踪分辨率 `BeamFogLight`（含保守 5 平面视锥裁剪、完整 24 层角积分、近灯奇点钳位与静态 16 字节/格缓存），同步补齐 DXR 1.0 `BeamFogRayGen`、后处理 `2×2` 深度双边上采样及管线缓存版本键，消除雨雾天车头灯丁达尔光束的方块网格伪影；无活动车灯或晴天跳过该通道。
- `Effects/Folia/Shaders/MachiSky.hlsl`、`Effects/Folia/FoliaMachi.Environment.cs`、`Effects/Folia/MachiDxrBackend.cs` 移除 `MachiMist` 夜间固定偏亮底色与 `1.32×` 倍增并改按地平线色随雾度缩放（`0.48–0.68`），下调夜间 `urbanHaze`（`0.0115 → 0.0052`），并将霓虹潮闸 `CityGlow` 倍率由 `MathF.PI` 回调至 `0.28f`，改善陆地场景夜间远景建筑发灰偏亮的问题（保持白天与邮轮大气参数不变）。

## 2026-12-23 修复从壁纸模式切回小组件窗口时标题栏按钮空白

- `MainWindow.xaml.cs` 在 `InitializeWindow` 末尾显式调用 `Bindings?.Initialize()`，避免以壁纸模式、锁定态或副窗口无激活启动后（以及 `SWP_NOACTIVATE` 恢复时）在首次 `Window.Activated` 之前悬停标题栏导致 `{x:Bind}` 图标、场景名与命令未初始化。
- `MainWindow.xaml.cs`、`MainWindow.Wallpaper.cs` 新增 `StopRevealTimer()` 并在进出壁纸模式时停止启动显示定时器、重置标题栏悬停与焦点标记（`_pointerInTitle` / `_titleFocused`）。

## 2026-12-22 光迹万象提升各场景车灯投影强度

- `Effects/Folia/FoliaMachi.Headlights.cs` 提高按真实灯面面积缩放的 `projectorGain`（保留灯罩发光亮度 `lensEmission` 与面积比例关系不变）：动态过路车 `44 → 480`（`konbini`、`station`，单灯强度 `8.06 → 88.0`）、广告卡车 `26 → 260`（`station`，`8.63 → 86.3`）、停靠轿车/出租车 `17.5 → 360`（`station`，`1.79–1.82 → 36.9–37.5`）、踏板车 `32 → 760`（`kowloon`，`1.68 → 39.9`）；`cruise` 无车辆，`cyberpunk` 现有车辆无发光车头灯。

## 2026-12-22 全局快捷键、托盘菜单与设置页调整

- `Model/ShortcutSettings.cs`、`ViewModel/SettingViewModel.TrayMenu.cs`、`VisualizerWindowManager.Policies.cs` 新增「光迹万象上一个/下一个场景」全局快捷键（默认 `Ctrl+Alt+Shift+Up` / `Down`，与既有绑定冲突时保留原绑定并置空新项）。
- `Control/TrayMenuHost.cs`、`Control/NotifyIconControl.xaml.cs`、`Style/ComboBoxNMenuFlyoutStyle.xaml` 在首次打开托盘菜单时等待宿主窗口完成首帧激活与 DPI/布局后再弹出并在 `ShowAt` 之前完成动态项与快捷键文案填充；同时将四类 `MenuFlyout` 项默认 `Padding` 由 `MenuFlyoutItemThemePadding`（触控高行）改为 `MenuFlyoutItemThemePaddingNarrow`（桌面紧凑行），避免冷启动首次打开时每项高度异常偏高。
- `View/AboutPage.xaml`、`ViewModel/AboutViewModel.cs`、`View/WindowSettingsPage.xaml`、`ViewModel/SettingViewModel.Diagnostics.cs` 将诊断日志入口及路径移至「关于」页，并将「关于」页卡片间距统一为 `4`、折叠空反馈文本以对齐其他页面。
- `View/WindowSettingsPage.xaml`、`View/WindowSettingsPage.xaml.cs`、`View/WindowSettingsPage.Experience.cs`、`ViewModel/SettingViewModel.cs` 将「使用精准地理位置」移至「光迹万象」页并同步定位激活判定与搜索入口；开启时描述与定位状态拼为一行显示。
- 八种语言 `Resources.resw` 同步新增光迹万象切换快捷键词条，并移除「在线匹配歌词」的描述文案。

## 2026-12-22 光迹万象移除便利店招牌竖条接缝

- `Build/FoliaMachi/frontages.py`、`External/Folia/Machi/konbini.machi.br` 移除便利店正面店招前方的 4 条深色竖向压条接缝（`u = -5.33 / -4.49 / 0.07 / 0.81`，共减少 112 个静态三角形），并保留原有贴图图集、动态对象及其他场景资源不变。

## 2026-12-22 光迹万象优化冷启动与启动并行度

- `Native/Reconstruction/Reconstruction.cpp` 在 `SupportsNgxFeature` 中对已保留的设备会话直接复用 `InitNgx`，消除首次能力探测与创建 DLSS-RR 之间的重复 NGX 初始化。
- `Rendering/GpuPipelineCache.cs` 缓存后台路径的驱动标识并增加按 `(device, key, generation)` 的信号单飞去重（不共享 COM 引用），避免并发预热与首帧重复编译同一 PSO。
- `Effects/Folia/FoliaMachi.Assets.cs`、`App.xaml.cs` 在启动设置读取完成后立即单飞预加载目标场景，并向 `GpuShaderWarmup` 传入 `MachiStartupHint`（退出时清理预加载引用）。
- `Effects/Folia/MachiDxrBackend.Pipelines.cs`、`Effects/Folia/MachiDxrBackend.cs`、`Effects/Folia/MachiDxrBackend.Geometry.cs` 将 `TracePipeline` 拆为首帧必需优先变体与后台低并发补齐两阶段（保持热路径 `GetInlinePass` 零分配及回退语义一致），新增 `BeginStartupWarmup` 并行预热优先 DXR、Resolve、海面、舞台图形及泛光 PSO，并为 `MachiDxrBackend` 增加 `deferVendorInitialization`。
- `Rendering/IGpuVisualizerEffect.cs`、`Rendering/GpuGraphics.cs`、`Rendering/GpuShaderWarmup.cs`、`Effects/Rayscape/RayscapeGpuEffect.cs` 传递适配器厂商标识，非 sweep 预热不再降级线程优先级，等待厂商初始化期间同步推进场景上传、BLAS/TLAS 构建与舞台图形 PSO 准备；所有视觉、相机、着色器及回退行为保持不变。

## 2026-12-22 光迹万象修复竖屏下广告牌横向裁切与广角失效

- `FoliaMachi.Assets.cs`、`FoliaMachi.ClassicCamera.cs` 预计算街景招牌、歌词/译文/标题板与频谱屏（含加高后的便利店塔顶标志）的 3D 边界点，电影与经典机位在窄画幅下按静态朝向居中对齐招牌中点，并以 3D 深度敏感、随焦距缩放的包络约束替代固定宽度下限（广角 28 mm 真正放宽视野，长焦 105 mm 保留核心屏幕）；经典机位覆盖全部三个街景且默认 55 mm 不再偏拉向单侧歌词板；邮轮竖屏横向填充率改为随焦距过渡以保留船体标题/歌手牌。
- `FoliaMachi.Cyberpunk.cs` 为霓虹潮闸在窄画幅下收窄水平偏置，并加入前景店招灯带（`Z=+3.82/+2.49`）与歌词条的三维深度包络及焦距缩放。
- `FoliaMachi.SpectrumDisplay.cs` 提取 `KowloonCenter`、`KowloonSize` 常量供网格生成与机位包络共用。

## 2026-12-22 光迹万象镜头焦距改为 35 mm 全画幅对角线换算

- `FoliaMachi.Assets.cs`、`FoliaMachi.ClassicCamera.cs`、`FoliaMachi.Cyberpunk.cs` 将固定 24 mm 成像高度替换为恒定 43.27 mm 对角线（`HalfDiagonalMm = 21.633308f`）的 `TanHalfVerticalFov`，横竖屏对称、任意窗口比例平滑过渡，并避免竖屏窄视野迫使机位大幅拉远。经典机位的广角仰角补偿与取景基准同步按当前画幅计算。
- `Machi.hlsl` 的 `InfinityRadius`、`LensLimit` 改为按对角线斜率与像素长度换算，新增 `MaxLensRadius` 并同步 `WeatherVS` 视锥裁剪边距，保持景深强度和天气裁剪一致（未改动常量缓冲结构）。
- 八种语言 `Resources.resw` 同步更新 `FoliaMachiFocalLength.Description` 说明。

## 2026-12-21 光迹万象增强邮轮 SDR 频谱并减少 DLSS 插帧等待

- `MachiEmission.hlsl` 在频谱活跃时压低邮轮舷窗底光，按昼夜增强亮格的颜色和亮度，保留原有 HDR、静音和未参与频谱的窗光。
- `GpuGraphics.FrameGeneration.cs`、`GpuGraphics.Machi.cs`、`GpuGraphics.cs` 让各 DXR 场景复用双帧缓冲，在同一 D3D12 队列连续提交真实帧、NGX 求值和输出，保留插帧否决检查与资源回收围栏。
- `RayscapeGpuEffect.cs` 按当前帧槽绑定雨雪和船首浪花的插值常量。

## 2026-12-21 光迹万象雨雪跟随场景灯光

- `MachiDxrBackend.Weather.cs`、`MachiEmission.hlsl` 按场景发光面和灯具建立局部灯光网格，五个场景的雨雪复用频谱屏、舷窗、霓虹和音量窗的实时发光参数，便利店与加油站还会受驶过车辆的前灯照亮。
- `MachiWeather.hlsl`、`Machi.hlsl`、`RayscapeGpuEffect.cs` 为雨丝、滴水、溅雨和雪花加入环境光、日月光、闪电与阴影，插帧同步频谱变化。DXR 1.1 使用场景几何查询遮挡，兼容路径使用屋檐投影。

## 2026-12-21 光迹万象移除海上邮轮窗帘

- `marine.py`、`cruise.py` 和 `cruise.machi.br` 移除客舱、餐厅及船首船尾窗前的帘布与折帘，避免遮挡频谱窗光，保留玻璃、窗框及原有灯光映射。

## 2026-12-20 辞曲新境加入自动分离歌词翻译行逻辑

- `Services/Lyrics/MixedTranslationSeparator.cs` 移植自 `music_player` 的混排翻译分离规则，仅作展示投影，不改写原始文件、数据库或手动选择。
- `Services/Lyrics/OriginalSoundLyricsSource.cs`、`Services/FoliaPlaybackService.cs`、`App.xaml.cs` 按系统首选语言仅对手动导入/选择及播放器本地文件、数据库歌词启用自动分离；自动在线结果与缓存保持原样。
- `External/Lyricify.Lyrics.Helper/Parsers/LrcParser.cs` 修复 `[offset:]` 负值及大小写解析，避免分离后的增强 LRC 与纯文本译轨时间戳错位。
- `Model/AppSettings.cs`、`Model/SaveSetting.cs`、`Service/DataJsonService.cs`、`ViewModel/SettingViewModel*.cs`、`View/WindowSettingsPage.xaml` 及八种语言资源新增「自动分离歌词翻译」开关（默认开启，切换后即时重新投影）。

## 2026-12-20 光迹万象优化 NRD 和无降噪运镜

- `MachiTrace.hlsl` 将 1 SPP 的间接光优化扩展到 NRD 和无降噪模式。NRD 保留玻璃反射与透射两路光照，无降噪额外保留湿面双路反射采样。
- `MachiDxrBackend.cs`、`MachiDxrShaders.cs` 复用当帧灯光样本，按超分模式、海面和实际日月直射选择着色器。
- `GpuGraphics.Pipeline.cs`、`RayscapeGpuEffect.cs` 在支持双帧缓冲的 NVIDIA 设备上允许无降噪模式连续提交，沿用垂直同步、限帧和插帧限制。

## 2026-12-20 光迹万象修复雾光竖纹并优化运镜

- `MachiFog.hlsl`、`Machi.hlsl` 按雾光采样的完整周期重建灯光，消除霓虹招牌附近的重复竖纹。1 SPP 下相邻格子分摊局部灯的遮挡查询。
- `MachiTrace.hlsl` 在 1 SPP 光线重建下保留玻璃两侧的可见光和引导数据，按权重抽样后续光照，提前筛除不会继续反弹的路径。
- `Machi.hlsl` 减少小光斑的重复采样，保留原有景深半径与大光斑采样数。

## 2026-12-20 光迹万象降低 1 SPP 光线重建的运镜开销

- `MachiDxrBackend.cs`、`MachiDxrShaders.cs` 按海面、透明裁切和日月直射条件选择着色器，保留通用回退。
- `MachiDxrBackend.Pipelines.cs` 限制单次创建追踪管线的并发数，降低缓存缺失时的着色器编译内存峰值。
- `MachiTrace.hlsl`、`MachiMaterials.hlsl` 简化间接命中的细小纹理与涟漪，减少海水体散射的阴影射线，对弱光路径独立采样并补偿能量。保留镜头和玻璃后的首个表面材质、景深与反弹上限。

## 2026-12-20 光迹万象修复表面闪烁、便利店路口和景深

- `MachiTrace.hlsl` 恢复逐像素独立的路径终止采样，消除固定镜头和运镜时整块表面同步明暗跳变。
- `districts.py`、`city_blocks.py`、`konbini.machi.br`、`FoliaMachi.SteamData.cs` 调整便利店后方楼体与窗灯，避开路口和沿街商铺，重烘蒸汽光照。
- `MachiDxrBackend`、`RayscapeGpuEffect.cs`、`Machi.hlsl` 分离镜头与时域重建的深度采样，增强远近景虚化，雨丝、雪花、檐滴和溅水按自身深度散焦。
- `WindowSettingsPage.xaml`、`SettingViewModel.Folia.cs`、设置读写链和八种语言资源增加景深模糊程度。范围 0%–200%，新旧存档默认 100%，关闭景深保留滑块数值。

## 2026-12-20 光迹万象优化运镜时的追踪与景深，移除模型档位和光追代理

- `FoliaMachi.Assets.cs`、`MachiDxrBackend.Geometry.cs`、`Build/FoliaMachi`、`External/Folia/Machi` 统一使用五景原始模型，移除简化网格、生成工具和代理加速结构。
- `WindowSettingsPage.xaml`、`SettingViewModel`、八种语言资源与设置读写链移除两项选择。旧存档加载时忽略这两个字段，其他画质设置沿用原值。
- `MachiTrace.hlsl`、`MachiDxrBackend.cs` 在 1 SPP 光线重建下复用本帧灯面采样，按概率选择漫反射或镜面反射，分组终止次级路径。玻璃的首层反射与透射、追踪分辨率和反弹上限保留。
- `MachiFog.hlsl` 在 1 SPP 时由相邻雾格分摊局部灯采样。`Machi.hlsl` 按弥散圆半径调整景深采样，大光斑保留 96 次采样。

## 2026-12-20 光迹万象五景增加模型细节与光追代理设置

- `Build/FoliaMachi`、`External/Folia/Machi` 增加精细、均衡、精简三档离线网格，按两套镜头的广角、长焦及竖屏取景保护招牌、灯面、车轮、炊具反光和近船波浪。
- `TownAdjustments.cs`、`station.machi.br` 将加油站重合的六罐机油分成两排，四档均保留罐底与货架的接触面。
- `wide_streets.py`、`neighborhood.py`、`marine.py`、`cyberpunk.py` 错开路缘、隧道、外墙、舱室和斑马线重叠的表面，避免重新构建加速结构后材质交替闪烁。
- `FoliaMachi.Lod.cs`、`FoliaScenePreparation.cs`、`RayscapeGpuEffect.cs` 按场景与档位异步加载，在渲染线程安全切换，丢弃过时请求。
- `FoliaMachi.VertexLayout.cs`、`MachiDxrBackend.Geometry.cs`、`MachiTrace.hlsl`、`MachiOcean.hlsl` 合并重复的顶点材质属性，保留水面独立的波浪与运动数据。
- `FoliaMachi.Bvh.cs`、`MachiDxrBackend.Geometry.cs`、`MachiTrace.hlsl` 将主体与细节放入互补的加速结构，部分阴影和后续反弹可选用三档代理。相机和首层镜面连接保留所选模型的完整细节。
- `MachiDxrShaders.cs`、`MachiFog.hlsl`、`Machi.hlsl` 为无日月直射的画面精简着色计算，按采样相位安排雾光计算，固定镜头复用静态雾光，保留运动光源、动态遮挡和景深采样。
- `AppSettings`、`SaveSetting`、`DataJsonService`、`SettingViewModel`、`WindowSettingsPage.xaml`、八份资源增加独立下拉框。旧配置默认精细模型、关闭代理，选择原始模型并关闭代理可恢复完整几何。
- `MachiDxrShaders.cs`、`MachiTrace.hlsl`、`Machi.hlsl` 按灯面包围球排除光锥外的采样点，可见时才计算所选发光面的辐射，给日月直射均为零的光线重建帧增加专用着色器，景深复用互斥的背景累加器，第三维 Sobol 采样按位分组计算。

## 2026-12-19 光迹万象修复车轮、棕榈与五景远景，降低光追耗时和显存占用

- `Build/FoliaMachi/wheels.py`、`TownPacker.cs`、`FoliaMachi.Actors.cs` 让便利店和加油站的过路车按行驶距离和轮胎半径滚动，卡钳随车身固定，四条行驶方向和前后轴共用车辆进出场时序。
- `districts.py`、`frontages.py`、`city_blocks.py`、`cyberpunk.py`、`External/Folia/Machi` 调整加油站树池与棕榈间距，补齐街区窗洞和楼顶设施，修复夜班街口桥下的透天亮缝。
- `FoliaMachi.Environment.cs`、`MachiSky.hlsl`、`MachiTrace.hlsl` 调整五景的云层、空气透视及海面天光，邮轮继续保留无岛海平线。
- `FoliaMachi.Assets.cs`、`MachiDxrBackend.Apertures.cs`、`MachiDxrBackend.Fog.cs`、`MachiTrace.hlsl` 分开处理街区玻璃，复用灯面采样与固定视角下不受运动影响的雾光，运镜、动态遮挡与发光变化保留实时求值。
- `MachiDxrBackend.Compaction.cs`、`MachiDxrBackend.Materials.cs`、`MachiDxrBackend.RayReconstruction.cs`、`RayscapeGpuEffect.cs` 按显存预算压缩刚性加速结构，按场景加载材质层，按降噪路径分配中间纹理。
- `Machi.hlsl` 简化景深的前景轮廓判断，保持 96 次光圈采样。现有画质设置、镜头选择和模型精度不变。

## 2026-12-19 光迹万象细化五景、面光源与镜头选择

- `Build/FoliaMachi`、`External/Folia/Machi` 重建街角店铺、加油站车辆与灯具、九龙档口、邮轮甲板和夜班车厢，引入 Poly Haven 的 15 件道具和 9 组 CC0 材质。
- `frontages.py`、`cyberpunk.py` 等保持五景无人，`streetlife.py` 与 `MachiTrace.hlsl` 细化纸灯笼和布旗透光。
- `MachiDxrBackend.Materials.cs`、`MachiMaterials.hlsl` 分离标牌与 BC7 材质，按模型 UV 和实际尺度采样表面，修正沥青重复、车漆、金属与潮湿反光。
- `MachiDxrBackend.Apertures.cs`、`FoliaMachi.Headlights.cs`、`MachiTrace.hlsl` 按发光网格采样灯罩、车灯及雾光，调整日月半影，`bake_steam.py` 烘焙蒸汽附近的灯面照明。
- `MachiSeaSurface.hlsl`、`MachiOcean.hlsl` 和 `Machi.hlsl` 让船首飞沫随波面起落，细化海浪、泡沫和雨丝。
- `cruise.py` 调整烟囱两侧徽牌与支座，修复翼根穿模。`MachiSky.hlsl`、`MachiTrace.hlsl` 移除远岛、岸灯及其反光，保留开阔海天线。
- `FoliaBloom.cs`、`Bloom.hlsl`、`Machi.hlsl` 调整 HDR 泛光和前后景分层景深，`Stage.hlsl` 提高动态字图分辨率。
- `FoliaMachi.ClassicCamera.cs`、`RayscapeGpuEffect.cs`、`WindowSettingsPage.xaml` 与设置读写链新增电影机位和经典机位下拉框，切换时清空时域历史。未保存镜头选择的窗口沿用电影机位，保留原有焦距与缓慢运镜设置。

## 2026-12-19 光迹万象重构五个 DXR 场景

- `Build/FoliaMachi/`、`External/Folia/Machi/` 重建便利店街角、加油站停车场、九龙城寨酒吧、海上邮轮与夜班街口，更新五个内嵌模型，保留原场景 ID。
- `MachiFile.cs`、`FoliaMachi.Assets.cs` 取消每景 60 万三角形限制，保留数据布局、索引范围及上传缓冲区大小检查。
- `FoliaMachi.*.cs` 重设各景构图和运镜，调整车灯、雨檐、歌词屏、译文和艺人招牌排版。
- `MachiDxrBackend.Geometry.cs`、`Shaders/Machi*.hlsl` 调整远近灯光采样、路面水膜、立面风化、海浪、月光与景深。

## 2026-12-16 调试覆盖层支持 Intel / AMD 硬件遥测

- `Rendering/HardwareTelemetrySampler.cs`、`HardwareTelemetrySampler.Intel.cs`、`HardwareTelemetrySampler.Amd.cs`：按 DXGI 厂商分发 GPU 遥测，新增 Intel IGCL（`ControlLib.dll`）与 AMD ADLX（`amdadlx64.dll`）动态采样后端以读取频率、功耗、温度与显存；扩展 Windows EMI CPU 封装功耗通道解析（支持 >64 通道及多封装汇总）并增加 PDH `\Energy Meter(*)\Power` 封装功耗回退，改善 AMD/Intel 多核平台兼容性。

## 2026-12-15 光迹万象优化玻璃、海面和 NRD 的渲染吞吐

- `Effects/Folia/MachiDxrBackend*.cs`、`MachiDxrShaders.cs`、`Shaders/MachiTrace.hlsl`、`Rendering/ShaderCatalog.cs` 在 1 SPP 内联追踪时集中处理玻璃和池水像素，为无需镂空测试的场景预编译 RR 和 NRD 超分着色器。保留原焦距、采样、反弹和高采样率路径。
- `Effects/Folia/Shaders/MachiResolve.hlsl` 在有效主表面跳过虚拟反射和透射深度读取。海面着色提前计算水体和折射。
- `Effects/Rayscape/RayscapeGpuEffect.cs`、`Rendering/GpuGraphics.Machi.cs`、`GpuGraphics.Pipeline.cs`、`IGpuVisualizerEffect.cs` 将 NVIDIA 无限帧双槽提交扩展到显式 NRD，关闭垂直同步和帧生成时生效。降噪、阴影或超分失败时先等待在途工作完成。

## 2026-12-15 光迹万象减少无限帧 DLSS RR 的帧间等待

- `Rendering/GpuGraphics.Machi.cs`、`GpuGraphics.Pipeline.cs`、`GpuGraphics.cs`、`GpuRenderer.cs`、`IGpuVisualizerEffect.cs` 在关闭垂直同步和插帧、无限帧且 RR 稳定生效时，提前提交下一帧追踪，保留重建和资源切换的完成等待。
- `Effects/Rayscape/RayscapeGpuEffect.cs`、`Effects/Folia/MachiDxrBackend*.cs`、`MachiDxrShaders.cs` 分槽复用上传数据和命令列表，场景无海面材质时跳过海面着色，保留邮轮海面。
- `Effects/Folia/Shaders/MachiTrace.hlsl`、`Rendering/ShaderCatalog.cs` 为 1 SPP 的内联 DLSS RR 增加实体着色入口，提前写出主表面引导并准备湿地双波瓣射线。采样数和反弹上限保持不变。

## 2026-12-15 光迹万象调整帧生成限速、垂直同步和雨雪绘制

- GpuRenderer、GpuGraphics 在帧生成生效时将通用刷新率作为总输出目标。关闭或回退后及其他模式仍用原帧率上限，无限帧率保持不变。
- GpuGraphics.FrameGeneration、GpuGraphics.Presentation 将垂直同步等待推迟到首张可提交画面，减少帧生成前的空等。交换链暂忙时，普通 DXR 可重试一次。
- RayscapeGpuEffect、ColorOutputShaderSource 按各输出时刻重绘雨滴、飞溅和雪花，天气层与底部字幕在线性光下合成到 SDR 或 HDR 背景。
- RenderDebugViewModel 和中英文资源区分输出目标与成功提交帧率。沿用现有设置，不改写已保存的刷新率。
- GpuGraphics、RenderDebugStatistics 和调试覆盖层单列交换链等待。GPU 等待只计围栏，限帧等待从 CPU 工作中扣除。

## 2026-12-15 光迹万象支持多帧生成，修复雪地硬影和夜班街口路面接缝

- GpuGraphics、GpuRenderer 和 Native/Reconstruction 移除 FG 对垂直同步、30–120 FPS 和显示器刷新率的限制，按 NGX 报告的能力调度多帧生成。
- WindowSettingsPage、AppSettings、SaveSetting 和 DataJsonService 按窗口保存 2×–6× 首选倍率，超出设备上限时降低实际倍率。旧配置沿用 2×，开关默认关闭。
- RenderDebugStatistics、RenderDebugViewModel 分列真实帧、生成帧和总提交速率，屏幕实际显示帧率仍需独立验证。详见[交接文档](design/rayscape-dlss-fg-handoff.md)。
- MachiTrace.hlsl 在各 DXR 场景按屋檐范围和近处遮挡距离平滑调整积雪，避免电线、招牌等高处物体在雪地留下硬边剪影。
- RayscapeGpuEffect、MachiDxrBackend 和 MachiDxrCamera.hlsl 区分夜班街口高架与九龙摊棚的遮雪范围，保留棚下少雪区域。
- Build/FoliaMachi/cyberpunk.py、cyberpunk.machi.br 将夜班街口的三块沥青补丁嵌平路面，消除左侧地面接缝处的高度差。

## 2026-12-15 光迹万象实验性 DLSS 帧生成

- MachiDxrBackend、RayscapeGpuEffect 提供实际追踪分支的深度、运动、相机和历史重置状态。
- Native/Reconstruction、External/Upscalers 沿用固定的 NVIDIA NGX 版本，加入 DLSS FG 运行库、签名来源和校验值。
- GpuGraphics、GpuRenderer 在现有 WinUI 面板上分时提交一张生成帧和一张真实帧，缺少有效输入或 NGX 失败时回到真实帧。
- WindowSettingsPage 和窗口设置新增独立的 2× 开关及状态，默认关闭，壁纸模式暂停。RTX 实机验证见 [交接文档](design/rayscape-dlss-fg-handoff.md)。

## 2026-12-15 光迹万象稳定超分雾光与动态歌词，自动天气加入雾雨和雾雪

- MachiTrace.hlsl、Machi.hlsl 将超分后的雾光固定在无抖动相机网格，三盏邻近灯共享六次局部可见性采样，减轻灯带闪动与交界处暗斑。
- MachiDxrBackend、MachiResolve.hlsl 在超分执行失败的回退帧校正采样偏移，使场景与后期深度重新对齐。
- RayscapeGpuEffect.cs、MachiDxrBackend.Geometry.cs、Machi.hlsl、ShaderCatalog.cs 在超分后按原曲面绘制夜班街口主歌词与译文，保留反射、投影与雾光。
- FoliaMachi.Environment.cs 保留按曲目选择的主天气，自动模式中约四成雨雪伴随薄雾，手动天气不变。
- cyberpunk.py、cyberpunk.machi.br 抬高换电柜招牌以避开广角下的雨棚遮挡，修补缝改用可覆雪的平面沥青条。

## 2026-12-15 光迹万象修正雾光描边与超分细线闪烁，细化路面和船浪

- MachiTrace.hlsl、Machi.hlsl 交错采样体积光，按深度和重叠光程归一化滤波，减少遮挡边缘失光和运镜时的明暗跳变。
- MachiDxrBackend、RayscapeGpuEffect.cs、MachiSky.hlsl、MachiResolve.hlsl 让天空和街景空气透视随场景一起重建，避免抖动的低分辨率深度反复覆盖电线。
- Machi.hlsl、MachiTrace.hlsl 收窄近景虚化，减轻路面斑驳，按像素覆盖范围过滤积水细节，用连续积雪和深浅变化的车辙替代粗大雪粒。
- MachiOcean.hlsl、MachiTrace.hlsl 沿邮轮吃水线补充碎浪，区分含气水、白色浪尖和船尾双股尾流。

## 2026-12-14 修复光迹万象在 Visual Studio 构建后渲染失败

- WinExSpectrumTest.csproj 移除针对本机路径的排除项，恢复随构建和发布输出复制 Spectrum.FoliaText.dll 和 Spectrum.Reconstruction.dll，修复字形生成和 NRD 初始化失败。

## 2026-12-14 光迹万象更新五景模型、镜头与雨雪雾

- Build/FoliaMachi、External/Folia/Machi 重建三处街景的店铺陈设、灯具和邮轮细节。夜班街口列车改用有厚度的玻璃窗，能透过车窗看到顶灯、吊环和乘客。
- FoliaMachi.Assets.cs、FoliaMachi.Cyberpunk.cs 调整五景机位、运镜轨迹和对焦，让街边店铺与桥上列车更清晰。
- MachiDxrBackend、MachiTrace.hlsl、MachiOcean.hlsl 调整车厢随车照明、街面反射和海面波浪。
- FoliaMachi.Environment.cs、Machi.hlsl、RayscapeGpuEffect.cs 更新雨丝、积水、飘雪和路面积雪，修正雾天海面的斜向接缝。
- MachiDxrShaders.cs、MachiDxrBackend、MachiTrace.hlsl 在雾天追踪光源与遮挡，按场景深度合成体积光，覆盖内联光追和 DispatchRays 两条路径。

## 2026-12-13 光迹万象重制赛博朋克场景「夜班街口」

- Build/FoliaMachi、External/Folia/Machi：重建夜宵铺、换电柜、街边车辆、旧楼、换乘连廊和高架列车。整景含动态物体与歌词共 542,181 个三角形。
- FoliaMachi.Cyberpunk.cs、FoliaMachi.Actors.cs、MachiTrace.hlsl：采用行人视角和路面局部积水反射，桥侧频谱及两店檐灯沿用音乐映射，保留逐字悬空歌词。
- Machi.hlsl、RayscapeGpuEffect.cs：收窄本景景深模糊半径，保留车窗、灯格和前景路面细节。
- Strings、README：同步八种语言的设置与托盘名称，保留原场景 ID 和存档选择。

## 2026-12-13 补全全局快捷键、调整设置页与辞曲默认模式，新增六种界面语言

- Model/ShortcutSettings.cs：Ctrl+Alt+Shift 搭配 E、S、左右方向键分别切换节能、打开设置和切换效果。保留已保存的绑定和清空记录。
- View/WindowSettingsPage.xaml：搜索框移到窗口名右侧，移除逐项入场动画，保留整页过渡和滚动位置。
- Model/AppSettings.cs、SaveSetting.cs、FoliaSettings.cs：新建、重置或缺少有效歌词模式时默认使用文闪，已有有效选择不变。
- App.xaml.cs、Strings、README.md、README.en.md：按系统语言偏好匹配界面，新增西班牙语、法语、德语、俄语、巴西葡萄牙语、日语，更新操作说明。

## 2026-12-13 托盘支持锁定窗口，菜单随模式更新

- Control/NotifyIconControl、Converters/MenuModeConverter、Strings：暂停、节能、壁纸和锁定项显示下一步操作，托盘可分别锁定和解锁各小组件。

## 2026-12-13 去除霓虹潮闸歌词边缘的细线

- `Machi.hlsl`、`RayscapeGpuEffect.cs` 在景深采样时排除焦内笔画及其重建边缘，消除超分辨率下悬空歌词和译文周围的重复轮廓。

## 2026-12-13 霓虹潮闸逐字动画跟随字时

- `FoliaMachi.Plan.cs`、`FoliaMachi.TidegateLyrics.cs` 让逐字歌词的起落、缩放与扫色共用字形时间，短音唱完即落，长音随尾音回落。普通行保留整句入场。

## 2026-12-13 霓虹潮闸增强运镜、频谱与悬空歌词

- `cyberpunk.py`、`cyberpunk.machi.br`、`FoliaMachi.Cyberpunk.cs` 丰富城市建筑和霓虹细节，镜头沿水道推拉、横移，靠岸时降低视点。
- `MachiSpectrumMotion.cs`、`RayscapeGpuEffect.cs`、`MachiTrace.hlsl`、中英文 `Resources.resw` 将 19 个频段映射到拱灯、闸轮和塔灯，另以四组峰值灯和七级总电平灯显示音乐起伏，沿用频谱响应强度设置。
- `FoliaMachi.Plan.cs`、`FoliaMachi.TidegateLyrics.cs`、`FoliaMachi.Actors.cs` 从封面提取歌词配色并突出重音，参考文闪让词语错落升降，整句随播放进度在场景中前后移动。

## 2026-12-13 光迹万象新增赛博朋克场景「霓虹潮闸」

- `Build/FoliaMachi`、`External/Folia/Machi`、`FoliaMachi.*.cs` 新增潮闸几何、旋转叶轮、悬轨列车、运镜与昼夜天气。
- `FoliaMachi.Plan.cs`、`RayscapeGpuEffect.cs`、`MachiDxrBackend.Geometry.cs`、`MachiTrace.hlsl`、`Machi.hlsl` 在曲面上只显示歌词与译文笔画，沿用 DXR 追踪水面倒影，闸轮与百叶灯随频谱变化。
- `AppSettings.cs`、`SettingViewModel.*.cs`、`WindowSettingsPage.xaml`、中英文 `Resources.resw` 在设置与托盘追加手选项，沿用原存档字段，按歌曲自动选择仍限原四景。
- `Effects/Folia/Shaders`、`SonicTerrainSource.cs`、`ColorOutputShaderSource.cs` 清理既有 HLSL 编译告警。
- `Native/Reconstruction/Reconstruction.cpp` 在释放 DLSS 光线重建实例时回收旧分辨率占用的显存，保留设备共享的 NGX 会话。

## 2026-12-12 独立配置全局快捷键，精简托盘菜单

- `SettingsWindow`、`ShortcutsPage`、`ShortcutsViewModel` 新增全局快捷键页，支持录制、清除、重置、冲突提示和重试。总开关默认关闭，暂停和壁纸预设为 Ctrl+Alt+Shift+P / W，避开 Sincerus 的 13 组默认键。
- `VisualizerWindowManager`、`ShortcutSettings`、`SettingManager` 按动作注册和注销，配置单独保存在 Windows/shortcuts.json。改键失败保留原组合，单项冲突不影响其他功能。
- `NotifyIconControl` 补齐暂停、节能和快捷键图标，直接进入快捷键设置，并在对应菜单项旁显示已生效的组合。
- `WelcomeDialog`、`WindowSettingsPage`、`SpectrumAnalyzer`、`MediaInfoService`、`FoliaPlaybackService` 移除离线演示及合成音频与示例媒体切换，保留独立的开发预览。

## 2026-12-12 精简音频状态、歌词缓存和字幕设置

- `SpectrumAnalyzer`、`WindowSettingsPage`、`SettingViewModel` 用双声道原始音量驱动左端固定的电平条，音频卡滚出视口后降频，播放器名称移至「播放器来源」。
- `WindowSettingsPage` 将生效的缓存路径收进「管理歌词缓存」描述，长路径可悬停查看和选中复制。
- `CanvasPanel`、`AuroraRingEffect`、`FoliaPlaybackService`、设置模型与读写映射移除极光之环和音域回响的独立字幕开关。旧配置忽略这两个开关，统一遵循当前窗口的「通用 → 底部字幕」。

## 2026-12-12 改进首次使用、窗口管理、歌词校正与关于页购买

- `AboutPage`、`AboutViewModel`、`SettingsWindow` 接入官网、使用指南、常见问题、反馈和诊断摘要。检查映律的 Microsoft Store 许可，已拥有时隐藏购买入口，试用保留完整功能。
- `WelcomeDialog`、`MainWindow`、`SettingManager` 为新安装提供四个场景预览、小组件与壁纸选择、联网歌词偏好和离线演示。已有配置与旧版迁移跳过引导。
- `WindowSettingsPage`、`SettingViewModel` 增加设置搜索、效果激活状态、字幕总开关引导、画质预设、频谱隐藏提示和中英文本，复用字体列表并减少控件联动刷新。
- `ScenePresets`、`DataJsonService`、`SettingsJsonContext` 支持六套预设、收藏、导入导出、跨窗口应用与单效果重置，预设只应用所选效果的参数。
- `WindowManagementPage`、`VisualizerWindowManager`、`WindowSession` 增加复制、移除确认和恢复，显示对应的场景与显示器，替换同屏壁纸前先确认。
- `MainWindow`、`NotifyIconControl` 改进窄窗口、键盘操作、托盘找回与提示。`Package.appxmanifest` 声明可选的登录启动项，默认关闭。
- `SpectrumAnalyzer`、`MediaInfoService` 增加音频状态、默认设备变化重连、临时设备和播放器选择，以及无声模拟节拍。
- `FoliaPlaybackService`、`SongLyrics`、`LyricsOnlineSearch`、`LyricsDiskCache` 支持按窗口关闭联网、显示译文、选择来源、导入文本歌词、单曲校时与仅清理已验证的歌词缓存。
- `VisualizerWindowManager.Policies`、`CanvasPanel`、`MainWindow.Wallpaper` 合并暂停条件，支持锁屏暂停、节能、可选全局快捷键及不支持 DXR 时自动返回上一效果。

## 2026-12-12 降低町景 ReSTIR 的发光面采样开销

- `MachiTrace.hlsl`、`MachiRestir.hlsl` 在 DXR 1.1 内联追踪的主射线阶段预采样发光三角形，供 1–3 spp 直接光和间接光复用，逐像素保留材质响应与遮挡测试。
- `MachiDxrBackend`、`MachiDxrCamera.hlsl` 在主命中缓冲尾部预留最多 3 MiB，沿用已有调度与同步。4 spp 及以上、光线重建、关闭降噪和 DispatchRays 兼容路径保留原采样方式。

## 2026-12-12 为町景 DXR 路径追踪引入 ReSTIR DI 和 GI

- `MachiTrace.hlsl`、`MachiRestir.hlsl` 在 NRD 的 1–3 spp 模式下，针对静态不透明表面重采样发光三角形和漫反射间接光路径，复用时检查几何、遮挡与历史有效性。
- `MachiDxrBackend`、`MachiDxrShaders`、`MachiDxrCamera.hlsl` 增加双帧采样历史、重投影和独立低采样入口。4 spp 及以上、光线重建和关闭降噪时沿用原采样路径。

## 2026-12-12 减轻町景低采样运镜时的光照闪烁

- `Native/Reconstruction/Nrd.cpp` 在 1–3 spp 运镜时继续稳定漫反射，根据镜头转速分别限制镜面反射和玻璃路径的历史长度。静止画面和 4 spp 及以上沿用原设置。

## 2026-12-12 减轻町景低采样夜景的明暗斑块游动

- `MachiDxrBackend`、`MachiNativeNrd` 将路径追踪的每像素采样数传给 NRD，沿用原有帧结构大小。
- `Nrd.cpp` 在相机静止且为 1–3 spp 时延长 RELAX 光照累积，限制快速历史长度并加强主表面漫反射预滤波。相机移动或 4 spp 及以上沿用原设置。

## 2026-12-12 降低町景高采样路径追踪与降噪开销

- `MachiDxrBackend`、`MachiDxrShaders`、`MachiTrace` 在 DXR 1.1 内联追踪的 4 spp 及以上并行计算同一像素的反射与透射样本，保留原有采样数和反弹上限。
- `MachiDxrBackend`、`MachiDxrCamera`、`MachiTrace`、`MachiResolve`、`MachiNativeNrd`、`Nrd.cpp` 在未使用时域超分时改用普通 RELAX，省去主表面的球谐方向计算和四张纹理。时域超分保留原有方向重建。

## 2026-12-12 改善町景 DXR 路径追踪的淡阴影与反射细节

- `MachiDxrBackend`、`MachiTrace`、`MachiResolve` 将日月主光的遮挡和玻璃透光交给 SIGMA 单独降噪，保留多采样半影与原始光照回退。
- `MachiTrace`、`MachiResolve` 分离并还原玻璃反射和透射路径的材质颜色，减少窗内细节被抹平。
- `External/NRD`、`Nrd.cpp`、`MachiNativeNrd` 升级到 NRD 4.18.0，缩小路径追踪主表面的 RELAX 预滤波范围，减少一轮空间滤波。

## 2026-12-12 恢复叠印逐字同步

- `FoliaOverprint` 取消逐字歌词的提前入场，正文、字影和重音从对应时间戳开始。快句缩短入场动画，入场时按词宽调整景深，减少首尾字母被画面边缘裁切。

## 2026-12-12 改善叠印的可读性和运镜

- `FoliaOverprint` 随词间隔调整入场和镜头跟随，缩短逐字回弹，让字影留在正文后方。竖屏收窄横移范围，句尾提前拉远，给整句留出阅读时间。

## 2026-12-12 加强叠印的歌词动效

- `FoliaOverprint` 按句长、段落和歌词时间编排弧面滚动、翻页、纵深推进和双向入场。重音处镜头推近，字影向外扩散，句尾拉回全句。减弱镜头动效时收敛透视并关闭扩散字影。

## 2026-12-12 完善四个 DXR 场景并修复九龙城寨电平指示灯

- `FoliaMachi.SpectrumDisplay`、`MachiSpectrumMotion`、`MachiTrace` 和中英文资源将九龙城寨七扇窗改为从左到右点亮的电平表，消除两扇原有发光窗的过亮问题，静音后逐段熄灭。
- `Build/FoliaMachi` 和 `External/Folia/Machi` 修正店铺、旅馆和道路交叠、路灯遮挡及屋顶水箱悬空，利用墙内隐藏面的预算补充送货车、停车区、街市摊位和货棚。
- `FoliaMachi.CruiseBuoys`、`MachiOcean` 和 `MachiTrace` 简化浮标颈部并增加水线色带，沿船首波与螺旋桨尾流生成泡沫。四个场景加载后的三角形数均下降。

## 2026-12-12 辞曲新境新增叠印

- `FoliaOverprint`、`FoliaScenePreparation` 和 `FoliaGpuEffect` 为歌词编排逐字弧线入场、字影合拢、镜头跟随和整句交接，支持减少镜头运动。
- `FoliaSettings`、`WindowSettingsPage` 和中英文资源在歌词模式列表及托盘菜单末尾加入叠印（Overprint），保留原有模式和默认选择。

## 2026-12-12 平滑衔接文闪切歌时的动态遮幅

- `FoliaGpuEffect` 在等待新曲歌词时保持遮幅的角度和厚度，用约 450 毫秒过渡到新构图，避免播放进度先归零或短暂停止时闪回水平位置。

## 2026-12-10 更新 GitHub 仓库地址为 LightRhymes

- `README.md` / `README.en.md`: 徽章链接与「社区」仓库地址改为 `Johnwikix/LightRhymes`。
- `View/AboutPage.xaml`: 「关于」页 GitHub 链接改为 `https://github.com/Johnwikix/LightRhymes.git`。
- `AGENTS.md`: 首行项目名与仓库名统一为「LightRhymes 映律（WinExSpectrumTest）」，`SpectrumAnalyzer` 等类型名不变；同句目标框架由 `net10.0-windows10.0.26100.0` 更正为与工程一致的 `net11.0-windows10.0.26100.0`。
- 本地 `origin` 远端同步指向新地址；`SingleInstance` 互斥名、日志目录与歌词请求 UserAgent 仍保留旧标识，避免影响单实例判定、既有日志路径与已有数据。

## 2026-12-10 README 说明商店付费与试用、补充 Zilux2 文闪来源

- `README.md` / `README.en.md`: 在「下载与安装」增加「定价与支持」，说明 Microsoft Store 将加入付费选项、免费试用不设期限且与付费版完全一致，付费仅用于支持作者；从源码构建不受影响。
- `README.md` / `README.en.md`: 引用与灵感表新增 Zilux2，致谢段落说明文闪（Wenflash）改编范围（MIT 的设置默认值、封面配色、强调词与共享美术；AGPL-3.0 的布局、时序、相机与装饰实现），资源来源句补入文闪美术。

## 2026-12-10 锁定态非透明效果保留原生边框与修复 NativeAOT 绑定

- `Helper/WindowHelper.cs` / `MainWindow.xaml.cs`: 锁定非透明 GPU 效果时保留系统原生窗口边框（仅置顶、点击穿透、隐藏任务栏/Alt-Tab 并清空标题栏拖动区）；极光之环维持原无边框透明悬浮，锁定态切换效果时同步边框与背景。
- `View/WindowSettingsPage.xaml` / `ViewModel/SettingViewModel*.cs`: 将 14 处 `ComboBox` 的 `SelectedValuePath="Tag"` 绑定改为强类型 `SelectedIndex`，消除 `WMC1510` NativeAOT 裁剪警告。
- `ViewModel/MainViewModel.cs` / `MainWindow.xaml`: 将标题栏锁定按钮图标绑定到 `AppSettings.IsLocked`（未锁定 `\uE72E`，已锁定 `\uE785`）。

## 2026-12-07 对齐绘光灯效与文闪闪光的 HDR 亮度

- `Lumiere` 将歌词辉光、亮光束、焦散与反射的核心朝 1 倍白点等比提亮，保留软边、阴影及已超过白点的原有高光。
- `Wenflash` 按文字闪动时序平滑升至 1.5 倍白点再回落，保留原有字色，峰值余量不足时限制亮度。

## 2026-12-07 辞曲新境各模式采用保色 HDR 主歌词提亮

- `FoliaGpuEffect` 使用主歌词覆盖遮罩，在舞台滤镜与合成之后等比提亮原有颜色，亮度随白点与峰值调整。
- `LyricMaterials.hlsl` 仅提亮隐喻的亮墨及雾笺中透出较亮景色的字迹，保留深墨、背光和遮挡形成的暗字。

## 2026-12-07 保留文闪 HDR 主歌词的原有字色

- `WenflashPrintPS` 按线性 RGB 的同一倍率提亮彩色歌词笔画，HDR 余量充足时贴近纸白。峰值受限时优先保留颜色比例。

## 2026-12-07 将文闪的 HDR 主歌词对齐纸白

- `WenflashLyricStage` 与 `Stage.hlsl` 让彩色主歌词笔画核心的线性亮度接近纸白，保留字缘的色调、覆盖率、黑白反相和印刷效果。

## 2026-12-07 将 HDR 白点亮度上限提高至 4000 nit

- `AppSettings` 与 `WindowSettingsPage.xaml` 让白点和峰值亮度共用 4000 nit 上限，保留峰值至少等于白点的联动规则。

## 2026-12-07 回退绘光歌词提亮

- `FoliaLumiere`、`FoliaPainter` 与 `Stage.hlsl` 恢复提亮前的绘光歌词字面。
- `ColorOutputShaderSource.cs` 恢复绘光原有的 HDR 白点映射。

## 2026-12-07 恢复绘光原有舞台与歌词观感

- `FoliaLumiere`、`Stage.hlsl`、`Lumiere.hlsl` 与 `FoliaBloom` 恢复提亮主歌词前的字面、跟唱轨迹、星芒、干涉纹和泛光。
- `ColorOutputShaderSource` 仅在绘光 HDR 的参考白附近平滑亮度过渡，避免渐变跨过白点时突然变亮。

## 2026-12-07 修复绘光 HDR 中笔画和特效的色阶分离

- `FoliaLumiere` 与 `Stage.hlsl` 将贴字高光限制在歌词笔画内，并让星芒、粒子和爆闪的强度沿同一个覆盖遮罩衰减。
- `FoliaGpuEffect.Lumiere`、`FoliaBloom` 和 `Lumiere.hlsl` 在线性光下混合绘光的 HDR 亮部与泛光，保留光束、干涉纹和柔光的渐变。
- `ColorOutputShaderSource` 为绘光 HDR 平滑衔接漫反射白点和峰值高光，保留设定的峰值范围。

## 2026-12-07 对齐光迹万象 DXR 标题卡与逐字歌词的亮度

- `FoliaMachi.Plan` 与 `MachiTrace.hlsl` 让主屏的曲名和非逐字歌词使用逐字扫亮后的发光基准。`Machi.hlsl` 按牌面位置在输出分辨率合成笔画高光，限制字孔和周围场景的泛光。

## 2026-12-07 让绘光跟唱特效沿歌词笔画发光

- `FoliaLumiere`、`FoliaLumiereGeometry` 与 `Stage.hlsl` 让追光亮边与歌词共享字形轮廓，将星芒、飞字尾迹和爆闪接到笔画上，并小幅降低已唱歌词的字面亮度。

## 2026-12-07 提亮绘光跟唱特效

- `FoliaLumiere`、`FoliaPainter` 和 `Stage.hlsl` 为跟唱星芒、贴字光晕、追光、飞字尾迹、线稿及爆闪外缘补充局部 HDR 发光，HDR 和 SDR 的「光强」均可调节贴字特效。
- `Lumiere.hlsl` 让包含干涉波纹的幕景亮纹随「光强」调节，并为波峰补充局部 HDR 高光。

## 2026-12-07 修复光迹万象夜间标题卡过曝

- `FoliaMachi.Plan` 和 `RayscapeGpuEffect` 让实体主屏的曲名与艺人文字采用与整行歌词一致的昼夜控光。
- `Stage.hlsl`、`MachiTrace.hlsl` 和 `Machi.hlsl` 按字形覆盖合成标题卡的 HDR 高光，并在泛光处理后提亮 SDR 笔画，让曲名与艺人名在雨夜底板上清晰可辨。

## 2026-12-07 统一辞曲新境和光迹万象的默认字重

- `AppSettings` 与 `SaveSetting` 为辞曲新境舞台和光迹万象广告牌采用常规字重 400，适用于新窗口、重置及缺省配置。
- `DataJsonService` 保留已有的独立字重值。仅缺少广告牌字重时，从旧配置继承非默认的辞曲新境字重，旧默认值 300 对应广告牌的默认值 400。

## 2026-12-07 光迹万象广告牌独立设置字体和字重

- `WindowSettingsPage` 在光迹万象的「场景与环境」新增默认折叠的「广告牌歌词」设置。`RayscapeGpuEffect` 使用当前窗口的独立字体和字重绘制各场景的广告牌文字。
- `DataJsonService` 从旧配置分别迁移已自定义的歌词字体和字重，缺省使用微软雅黑常规字重 400。保存后，两项可独立于辞曲新境设置。

## 2026-12-07 修复光迹万象夜间整行歌词广告牌过曝

- `FoliaMachi.Plan` 与 `RayscapeGpuEffect` 根据昼夜控制整行歌词笔画的基础发光强度，恢复夜间字形反差并抑制字外泛光。
- `Stage.hlsl`、`MachiTrace.hlsl` 和 `Machi.hlsl` 根据整行歌词笔画覆盖合成额外 HDR 高光，提高上采样的覆盖阈值以减少字孔和空白处的亮度外溢。

## 2026-12-07 调整海上邮轮的窗灯与浮标亮度

- `MachiTrace.hlsl` 将普通窗灯的夜间线性亮度最多降低 10%，让点亮的频谱窗更容易辨认。调整随天光渐变，白天和完全点亮的频谱窗沿用原亮度。
- `FoliaMachi.CruiseBuoys` 和 `MachiTrace.hlsl` 将航道两侧浮标灯环的线性亮度提高 25%，夜间 HDR 灯芯使用一部分峰值余量。

## 2026-12-07 提升绘光主歌词的 HDR 字面亮度

- `FoliaLumiere` 和 `Stage.hlsl` 将已点亮的主歌词笔画随光强和局部照明提亮，覆盖「仅文字」模式，保留 SDR、未点亮歌词和底部字幕的亮度层次。

## 2026-12-07 重做辞曲新境与光迹万象的 HDR 亮度映射

- `ColorOutputShaderSource` 以白点映射漫反射白色，将灯光与反射额外的亮度映射到设定峰值。HDR10 输出保留彩色高光的色相，SDR 为超白颜色做平滑压缩。
- `FoliaGpuEffect` 与辞曲舞台着色器将局部歌词辉光、光束、反光、烟花及星点写入 HDR 高光范围，保留纸墨与常规歌词的参考亮度。凝彩印刷滤镜和雾笺窗雾按遮挡保留背景光源，雾笺的「背景」幕景使用当前选中的背景。
- `RayscapeGpuEffect` 与 `MachiTrace` 让光迹四处布景的现有灯具、窗格、频谱与镜面反射分层使用 HDR 高光范围，并在天气、泛光和镜头处理后为 SDR 合成高光肩部；字幕按参考亮度合成。
- HDR 设置说明区分画面白点、峰值高光和由 Windows 合成的界面亮度。

## 2026-12-07 归并辞曲新境的音频响应与镜头动效

- `WindowSettingsPage` 只显示当前歌词模式的专属设置，将绘光、凝彩、商籁和镜台的细调收入折叠组，并随上级开关更新从属控件。
- `FoliaGpuEffect` 为各窗口提供音频响应档位和凝彩、商籁共用的镜头动效设置。旧配置通过自定义档保留各模式和背景的音频参数与镜头转场选择。
- `SpectrumAnalyzer` 在最后一个窗口释放音频采集后屏蔽旧频谱，重新开启时从新音频开始响应。商籁的「减弱」同步降低声音触发的画面裂光幅度。
- `AppSettings`、`SaveSetting` 为新窗口默认开启商籁的胶片与镜头后处理、镜台的当前字漂移，已有窗口保留原值。

## 2026-12-07 调整默认窗口大小与底部字幕

- `MainWindow.Placement` 将首次打开与新建可视化窗口的默认大小设为 720 × 720，已有窗口继续恢复保存的位置和大小。
- `WindowSettingsPage` 在「通用 → 歌词字幕」加入默认开启的「底部字幕」选项，各窗口独立保存。
- 极光之环、音域回响、辞曲新境和光迹万象按开关显示底部歌词与译文，辞曲新境的舞台歌词和光迹万象场内歌词板照常显示。

## 2026-12-07 修复文闪尾奏留景与动态遮幅

- `WenflashLyricStage` 在长间奏和同曲尾奏收拢当前歌词印版，保留字形与装饰，并在最后一词唱完后维持构图。
- `WenflashLyricStage` 为短镜头的遮幅留出转向时间，使遮幅厚度跟随平滑后的镜头焦距。
- `FoliaGpuEffect` 在向前播放的短促校时期间保持歌词构图，并避免单次慢帧重置文闪镜头。
- `MediaInfoService` 与 `FoliaGpuEffect` 区分显式停止和暂停，停止或切歌时淡出旧印版。

## 2026-12-07 修复辞曲通用背景的实时动感

- `FoliaBackgroundGeometry` 与 `FoliaGpuEffect` 让共用通用背景的几何图形按实际频段平滑缩放，包括叠加模糊封面的画面。
- `SpectrumAnalyzer` 为频谱记录发布时间，播放期间无新数据时通用背景的实时缩放逐渐回落。双语设置说明补充通用背景的实时响应。

## 2026-12-07 修正文闪歌词词间距

- `WenflashLyricStage` 使用所选字体的空白宽度保留歌词原有的词间距，维持逐字时间和入场效果。

## 2026-12-07 修正文闪切歌闪动

- `FoliaGpuEffect` 将歌词退入场和动态遮幅的过渡分开，等待新曲歌词时继续绘制遮幅和背景。黑白纸色在新曲入场时平滑衔接，曲内反相仍随歌词节奏变换。
- `FoliaPlaybackService` 将新曲元数据和时钟一同发布。文闪在媒体属性更新进行期间短暂保护当前歌词进度，其余消费者继续接收媒体时钟。

## 2026-12-07 文闪黑白模式改为动态反相

- `WenflashLyricStage` 按重点词或换句切换黑白画面，保持当前黑白配色直至下一个触发点。暂停和拖动进度时按歌曲时间取色。
- `FoliaGpuEffect` 同步反相歌词、字幕、装饰和动态遮幅。关闭黑白模式即恢复所选的彩色背景。

## 2026-12-07 文闪共用动态背景并新增专属设置

- `FoliaGpuEffect` 让文闪共用辞曲新境的动态背景、封面与滤镜设置，并保留前景的动态遮幅和印刷效果。
- `WindowSettingsPage` 在歌词模式设置中加入默认折叠的文闪设置。黑白模式默认关闭，动态遮幅默认开启，两项均随窗口保存。

## 2026-12-06 辞曲新境新增文闪

- `FoliaGpuEffect` 原生 D3D12 舞台新增 Zilux2 文闪，移植默认歌词布局、逐字入场、镜头和封面取色，共用调试覆盖层。设置页和快捷场景菜单均可选择。
- `Wenflash.hlsl` 合成随歌曲切换的模糊封面、独立滚动画幅遮罩和画布印刷滤镜。
- `WenflashLyricStage` 移植按曲句选择的动态印版、借用歌词字形的图案及随音节时间变化的边缘装饰。
- `WenflashLyricStage` 使用原版的句间插画、逐字印刷节拍签和跑马框线型。

## 2026-12-06 拉开邮轮浮标间距

- `FoliaMachi.CruiseBuoys` 将两侧浮标交错布置，沿航线约每 30–64 秒经过一枚，并在视野外回收。

## 2026-12-06 扩展邮轮频谱与海面浮标

- `cruise.py` 和 `MachiTrace` 让船头、船尾和两舷的客舱显示频谱。普通客舱保留原有窗光，频谱点亮时叠加色光，HDR 与 SDR 各用对应的亮度映射。
- `FoliaMachi.CruiseBuoys` 在邮轮航道两侧分布会随海浪起伏的发光浮标，并在视野之外更换锚点。

## 2026-12-06 调整光迹万象城市频谱与取景

- `FoliaMachi` 把便利店的 19 段频谱移到三角歌词牌上方，沿三面加高一层，并为 105 mm 运镜留出取景空间。
- `FoliaMachi` 将加油站的频谱牌移到泵岛雨棚的正面屋沿，窄画幅同时照顾雨棚频谱和广告车歌词。移除停车场井盖与两处蒸汽。
- `MachiSpectrumMotion` 与 `MachiTrace` 让九龙城频谱牌下方的七扇窗随全频段响度从原有暖色过渡到紫色和青色。静音或响应强度设为 0 时恢复原有窗光。

## 2026-12-06 光迹万象城市场景加入频谱广告牌

- `FoliaMachi` 与 `MachiTrace` 在街角便利店、停车场和九龙城加入 19 段频谱广告牌，三处原有霓虹灯和灯箱恢复静态配色。
- `RayscapeGpuEffect` 复用原有强度设置和邮轮频段数据。双语设置称为「频谱响应强度」，设为 0 时关闭音频响应。邮轮沿用舷侧窗格和装饰灯效果。

## 2026-12-06 修复光迹万象首帧后的停顿

- `GpuGraphics` 与 `RayscapeGpuEffect` 在呈现首帧前完成所选厂商重建的初始化，保持首帧后的渲染连续性。使用空间抗锯齿且未选厂商降噪时可直接开始渲染。

## 2026-12-06 调整托盘菜单顺序

- `NotifyIconControl.xaml` 将「新建窗口」移到「设置」上方，并在「设置」上下各加一条分隔线。

## 2026-12-06 光迹万象直接显示 DXR 首帧

- `RayscapeGpuEffect` 移除启动几何预览，保留几何和光追管线并行准备，直接呈现当前场景的 DXR 首帧。
- `GpuGraphics` 在启动期 NRD 不可用时，允许自动和 DLSS 光线重建模式在首帧前等待厂商初始化完成再试。
- `CanvasPanel` 在等待超过 300 毫秒时显示渲染进度提示，并在显卡不支持 DXR 或渲染失败时显示状态。

## 2026-12-06 修复 Microsoft Store 软件包名称验证

- `Package.appxmanifest` 的软件包显示名称使用已保留的 `LightRhymes`。

## 2026-12-06 恢复窗口设置的标签页入场动画

- `WindowSettingsPage` 恢复原有 XAML 页切换转场和逐项入场动画，继续在首次选择时加载各标签页。

## 2026-12-06 修复打开窗口设置时的字体预览崩溃

- `WindowSettingsPage` 在字幕和辞曲新境字体预览绑定尚未取得字体时使用 Segoe UI，数据就绪后显示选中的字体。

## 2026-12-06 加快窗口设置页打开并补齐光迹万象选项

- `WindowSettingsPage` 首次只创建选中的标签页，其他标签页首次访问时创建，并去掉逐项入场动画。
- `AppSettings`、`SaveSetting` 与光迹万象设置页支持独立 DLSS 超分辨率模型预设，旧配置继续跟随通用设置。
- `MachiLocationService` 向设置页发布定位结果，精准位置开启后在说明中显示当前经纬度。

## 2026-12-06 统一托盘和任务管理器的映律图标

- `Assets/icon.ico` 复用应用列表的透明折光标志并保留 15 档尺寸，移除托盘、窗口和可执行文件图标中的深色底板。

## 2026-12-06 更新关于页的播放器标题并恢复映律图标

- 双语资源将关于页的播放器入口标题更新为 Sincerus 溯音 · 高保真音乐播放器（英文 Sincerus — Hi‑Fi Music Player）。
- `AboutPage` 和 `SettingsWindow` 改用打包内的映律图标，恢复应用卡片和设置窗口标题栏图标。

## 2026-12-06 统一中文界面的应用名称格式

- 中文资源与 README 使用 LightRhymes 映律，同步关于页、托盘、MSIX 显示名和歌词缓存文案。

## 2026-12-06 更新播放器显示名称

- 双语资源与 README 将关于页入口、歌词来源和缓存说明中的播放器名称更新为 Sincerus 溯音（英文 Sincerus）。

## 2026-12-05 修复开始菜单图标的双层背板

- `Package.appxmanifest` 与 `Assets/AppList.*` 为 Windows Shell 提供独立的透明折光图标，补齐各尺寸的默认、深色和浅色版本。

## 2026-12-05 统一设置页标题和内容的对齐

- 「关于」、窗口管理和各子窗口设置页采用一致的页边距，页标题、分组标题和正文使用同一条起始线。
- 补偿子窗口分类栏首项的内边距，让「通用」与页标题对齐。

## 2026-12-05 修复第二个窗口的全屏恢复

- `MainWindow` 先恢复窗口所在屏幕和普通尺寸，再在首次显示后应用已保存的全屏状态。首次显示期间的尺寸通知保留原有配置。

## 2026-12-05 移除关于页的 Gitee 链接

- `AboutPage` 的项目链接指向 GitHub。

## 2026-12-05 对齐窗口管理页的边距与动效

- `WindowManagementPage` 将标题、窗口列表和操作卡片对齐到子窗口设置页的边距，并沿用其入场和位置过渡。
- `SettingsWindow` 为侧栏切换的页面添加内容过渡。

## 2026-12-05 将关于页移至全局导航

- `SettingsWindow` 的侧栏底部提供独立「关于」入口，展示应用版本、项目链接、原音HQ播放器入口和组件鸣谢。
- `WindowSettingsPage` 将歌词缓存开关和目录移到各窗口的「通用 → 歌词缓存」，沿用各窗口已保存的配置。

## 2026-12-05 更新 LightRhymes（映律）应用图标

- `Assets` 与设置页采用新的折射光带图标，覆盖任务栏、托盘、开始菜单、窗口标题栏、启动图和关于页，并补齐不同 DPI 的图标尺寸。

## 2026-12-05 应用更名为 LightRhymes（映律）

- MSIX 显示名、托盘提示、关于页和歌词缓存来源使用新名称。保留原 MSIX 包标识和设置数据路径，支持原应用就地升级。

## 2026-12-05 为精准地理位置增加默认关闭的开关

- `WindowSettingsPage` 与设置存储在「通用 → 高级」中提供每个可视化窗口的定位开关，默认关闭。
- `MainWindow` 与 `RayscapeGpuEffect` 只为开启定位的窗口读取和使用 Windows 坐标。关闭时按系统时区估算日月位置。

## 2026-12-05 调整光迹万象和辞曲新境的默认设置

- `AppSettings`、`SaveSetting` 和 `GpuGraphics` 为光迹万象默认启用独立画质，采用 67% 渲染比例并按 GPU 能力选择超分算法。已有配置保留已保存的选项。
- `AppSettings.FoliaTuning` 与 `SaveSetting.FoliaTuning` 默认启用烟岚的几何背景和镜台的渐变跟唱。

## 2026-12-05 在卡片下方显示歌词状态和实际来源

- `WindowSettingsPage` 将「重新匹配」按钮留在卡片内，状态文字移至下方。
- `FoliaPlaybackService` 与 `SettingViewModel` 在歌词就绪后显示原音HQ播放器、Spectrum 缓存或在线匹配。

## 2026-12-05 光迹万象按设备日期与位置计算日月轨迹

- `MachiAstronomy.cs` 和 `FoliaMachi.Environment.cs` 根据设备时钟与经纬度分别计算日月方位，纳入季节、月相与极昼极夜。四分钟循环保留，自动时段跟随实时，固定时段继续使用预设光照。
- `MachiLocationService.cs` 与 `VisualizerWindowManager.cs` 在启用 DXR 动态时段时读取 Windows 定位。定位不可用时采用北纬 30°，经度取设备标准时区的中央经线。
- `RayscapeGpuEffect.cs`、`MachiDxrBackend.cs` 和町景着色器同步两套天光，覆盖便利店、加油站、九龙与海上邮轮的预览、天空与环境照明。

## 2026-12-05 修复海上邮轮雨天远海色带

- `Machi.hlsl` 按真实远海交点计算雨雾光程，并按像素覆盖范围过滤远处的雾噪声，消除雨天远海的台阶状色带。

## 2026-12-05 调整设置窗口标题栏与导航

- `SettingsWindow` 将 Mica 延伸到 WinUI 标题栏，保留系统窗口按钮，并在窗口管理与可视化窗口组之间加入分割线。

## 2026-12-05 精简托盘设置入口和窗口管理页

- `NotifyIconControl` 将托盘设置合并为顶层「设置」，默认打开窗口管理页。渲染窗口的设置按钮继续打开对应窗口的设置。
- `WindowManagementPage` 使用标准列表项样式，随窗口数量调整列表高度，缩小列表与管理操作之间的空白。
- `VisualizerDisplays` 优先采用 Windows 提供的显示器型号名称，区分同名显示器，并为缺少型号的显示器提供编号。

## 2026-12-05 集中管理可视化窗口设置

- `SettingsWindow` 复用同一个设置窗口，从侧栏切换编辑目标并保留当前设置分类。渲染窗口的设置按钮直接定位对应窗口。
- `WindowManagementPage` 集中呈现窗口状态，支持新建、重命名、显示与隐藏、切换小组件和壁纸模式、管理锁定与显示器、关闭窗口。托盘可直接打开窗口管理。

## 2026-12-05 改善海上邮轮远海与海天线

- `MachiOcean.hlsl`、`MachiOceanHorizon.hlsl` 和 `MachiTrace.hlsl` 统一近海网格与远海的反射粗糙度，按像素覆盖范围过滤远处波纹，按实际视距计算空气散射。
- `Machi.hlsl` 和 `MachiStartup.hlsl` 使用相同的曲率地平线，衔接昼夜和雾天的海天颜色，同步启动预览的远海表现。

## 2026-12-04 调整海上邮轮的居中取景、主屏和海天过渡

- `FoliaMachi.Assets.cs` 按船体剪影居中取景，保留经过船首、侧舷和船尾的运镜，让海天线随焦距自然入镜。
- `cruise.py` 与邮轮资产让歌词主屏、翻译条在船体坐标中竖直并平行侧舷，抬高牌架以避开甲板遮挡。
- `MachiOceanHorizon.hlsl`、`MachiTrace.hlsl` 和 `MachiStartup.hlsl` 衔接近海网格与远海，统一可见海天线和深度。
- `Machi.hlsl` 与 `MachiSky.hlsl` 在输出分辨率合成邮轮天空，保留云与雾通过海平线的过渡，减少重建后的天空色带。

## 2026-12-04 调整海上邮轮的机位、歌词主屏和水面

- `FoliaMachi.Assets.cs` 抬高机位并让画面顶边朝向近侧海面，减轻海天线入镜。镜头沿同一侧经过船首、侧舷和船尾，竖屏 28 mm 中仍能看到侧舷频谱。
- `cruise.py` 与邮轮资产将歌词主屏和翻译条朝向同侧运镜弧线，向上倾斜并调整支架位置。
- `MachiOcean.hlsl` 将水面网格无法表达的法线斜率转入粗糙度。`MachiTrace.hlsl` 在单样本的近船强反射中加权一对方向，减轻水面反射抖动。

## 2026-12-04 新增垂直同步开关

- `SettingWindow.xaml` 在通用画质区为 D3D12 效果新增垂直同步开关，逐窗口保存。旧配置缺少该项时默认关闭。
- `GpuGraphics` 在渲染时切换提交间隔，同步开关和应用帧率上限分别生效。`CanvasPanel` 让极光之环始终使用垂直同步，调试覆盖层显示当前同步请求。

## 2026-12-04 修复调试覆盖层的功耗与重建诊断

- `HardwareTelemetrySampler.cs` 通过 Windows EMI 读取 CPU 封装功耗，设备缺少对应计量通道时显示为不可用。
- `GpuGraphics.Timing.cs`、`MachiDxrBackend` 和 `RenderDebugViewModel.cs` 在 DLSS RR 实际启用时显示重建模式和 GPU 耗时，切换或回退后丢弃旧模式的计时样本。

## 2026-12-04 改善光迹万象的邮轮运镜与海面

- `FoliaMachi.Assets.cs` 降低广角镜头的俯角，沿邮轮同侧在船首、侧舷和船尾之间平滑往返，为竖屏长焦保留船尾和频谱窗的取景空间。
- `MachiTrace.hlsl` 按水面粗糙度过滤天际线反射，减轻夕阳下海面的网状亮纹。
- `Machi.hlsl` 让海雾沿平均海平面计算，减轻波浪起伏形成的横向条纹。

## 2026-12-04 修复光迹万象的雨雪覆盖范围

- `Machi.hlsl` 让三维雨雪体积随镜头覆盖整个视口，保持世界空间中的风向、落速和深度遮挡，修复竖屏邮轮天空和近处海面缺少雨雪的问题。

## 2026-12-03 加快光迹万象的光线追踪

- `MachiTrace.hlsl` 让主射线的实体、玻璃与泳池、海面通道只计算各自材质，并用等价的位运算加速 Sobol 序列采样。四个布景的采样序列和反弹设置保持一致。

## 2026-12-03 调整光迹万象的竖屏构图

- `FoliaMachi.Assets` 按实际视场调整四个竖屏布景的广角构图，海上邮轮采用略偏船首的斜角，中长焦优先确保歌词屏清晰可见。
- `RayscapeGpuEffect` 让启动预览和光追共享输出画幅、镜头位置和运镜时间，同步重置投影变化时的重建历史。
- `MachiOcean.hlsl` 用随波传播的局部相位和振幅变化打散风浪及远处涌浪的重复条纹；光追、预览和大气后处理共享海天过渡，减轻远海硬边。

## 2026-12-03 补全光迹万象陆地场景的广角街景与车流

- 陆地场景模型补齐道路交叉口、街区边缘和中远景，修复停车场悬空铺面与便利店电线支点。
- `kowloon_depth.py` 补建九龙城后街、巷口、工场和分层楼群，将近景装卸坪接入东巷。
- `FoliaMachi.Actors`、光追后端与启动预览共用车流轨迹和可见状态，车辆在道路遮蔽段出入，车灯同步，首个可见帧使用当前位置作为运动历史。

## 2026-12-03 光迹万象翻译屏与歌名招牌

- `FoliaMachi.Plan` 让海上邮轮副屏、九龙城悬浮屏、停车场两台出租车顶屏和街角便利店广告屏固定显示当前句译文，无可显示译文时留空。
- `FoliaMachi.Plan` 按实际牌面比例排版九龙城和街角便利店的歌名，修复文字横向挤压。
- 场景模型放大两台出租车顶屏，移除九龙城主屏下方的重复小屏。

## 2026-12-03 海上邮轮两舷显示频谱

- `cruise.py`、`pack-cruise.mjs` 和邮轮模型将两舷的客舱窗格各编为 19 列 × 5 层，沿原有船身线条从船尾排到船头。
- `SpectrumAnalyzer`、`MachiCruiseWindowMotion` 和 `MachiTrace.hlsl` 将低到高的 19 段 FFT 能量映射为逐列向上点亮的频谱，静音后恢复夜景灯光，首尾和其他窗灯保留柔和的音乐响应。

## 2026-12-03 海上邮轮窗灯随音乐变化

- `cruise.py`、`pack-cruise.mjs` 与邮轮模型为客舱、长廊和船壳舷窗分配独立灯光编号，闭帘客舱保留微光。
- `RayscapeGpuEffect`、`MachiCruiseWindowMotion` 与 `MachiTrace.hlsl` 将低、中、高频映射为琥珀、珊瑚和冰蓝，按窗混合并平滑变色，亮度随响度最多提高 8%。
- 双语设置说明补充现有霓虹灯动感强度对邮轮窗灯的作用。

## 2026-12-03 修复雾笺雾层断边与辞曲新境歌词读取

- `LyricMaterials.hlsl` 固定雾层噪声的格点坐标运算，消除格点边界造成的多边形断边。
- `OriginalSoundLyricsSource` 与 `OriginalSoundPreferences` 兼容新旧原声曲库，按播放时长识别同名版本，并按播放器优先级读取可用歌词。
- `ReadOnlyLyricsDatabase` 区分临时锁定和其他读取失败，原声曲库短暂锁定时在同一歌词请求中重试。
- `FoliaPlaybackService` 在网络查询失败后延迟补查一次，保留同曲已有歌词，并在收到可区分版本的时长后重新读取。

## 2026-12-03 辞曲新境改用 C# 准备动画

- `Effects/Folia` 用 C# 生成歌词排版、镜头、图形、封面配色和主题，覆盖辞曲新境及光迹万象共用的封面取色路径。
- `WinExSpectrumTest.csproj` 移除运行时脚本引擎和四份 JavaScript 资源，更新设置页组件署名与分发许可。

## 2026-12-03 缩短可视化加载、首帧与重建等待

- `App` 在读取窗口设置的同时准备音频缓冲并获取媒体快照，`MainWindow` 直接恢复目标尺寸并合并标题栏布局更新，`NotifyIconControl` 首次打开托盘菜单时再生成各窗口的场景菜单。
- `CanvasPanel` 按当前效果创建 Win2D 或 D3D12 宿主及所需的媒体叠层，切换时异步等待旧帧结束。
- `AuroraRingEffect` 和 `AnimatedTrackText` 按文字范围复用软阴影纹理及文字布局，首帧和调整尺寸时显示时间文本，后台解码封面并在设备重建后恢复最新封面。
- `GpuRenderer` 和 `GpuGraphics` 提前初始化所选效果，首次提交有效画面后绑定交换链并启动厂商重建，缩短窗口尺寸与渲染比例的合并等待，按需建立抗锯齿管线。
- `SonicGpuEffect` 在音域回响冷启动时并行准备高度场、地形和粒子管线，复用尺寸未变的频谱深度资源。
- `GpuDeviceLease`、`TemporalReconstruction` 和 `Reconstruction.cpp` 在同一设备上保留 NGX 初始化，复用符合新尺寸要求的 XeSS 与 FSR 上下文。
- `RayscapeGpuEffect`、`FoliaMachi.Assets` 和 `MachiDxrBackend` 提前解包光迹万象布景，在预览期间并行准备光追资源，复用仍有效的布景与纹理，成功切到光线重建后释放闲置的 NRD 纹理和上下文，故障时按需恢复 NRD。
- `FoliaGpuEffect`、`FoliaScenePreparation` 和 `FoliaSourcePlanner` 在后台预建所选辞曲新境模式的舞台管线，准备期间保留上一场景，加快首批字形上传，复用与视口无关的歌词布局和钟摆网格，减少烟岚与雾笺的重排耗时。

## 2026-12-02 改善 DXR 场景的 NRD 降噪与超分画质

- `MachiTrace.hlsl` 按各光源和反弹方向累积光照，修正低采样时的漫反射、镜面采样分布和多样本反射命中距离。
- `MachiResolve.hlsl`、`MachiDxrCamera.hlsl` 和 `MachiDxrBackend` 在 SR 前按当前子像素的法线与深度恢复光照细节，按输出像素过滤表面纹理和 LED 图案。
- `MachiDxrBackend.RayReconstruction`、`MachiTrace.hlsl` 与 `MachiResolve.hlsl` 为 SR 配对使用主要反射或透射目标的深度和运动，排除主表面滤波中的空玻璃样本，并在超分前恢复舱窗细节的局部亮度对比。
- `Nrd.cpp` 缩小空间滤波范围，保留水面上真实的灯光高亮，并按帧间隔分别控制移动镜头中的漫反射、镜面和玻璃历史。
- 离屏固定夜景邮轮，1080p 输入、4K 输出、1 spp、累积 32 帧：相对 512 spp 参考，NRD＋DLSS SR 的全图平均绝对误差从 0.00673 降至 0.00485，同条件 RR 为 0.00372（RGB 经 `sqrt(x/(1+x))` 映射）。

## 2026-12-02 修复辞曲与 DXR 双向切换时的画面损坏，调整邮轮远海与航行效果

- `GpuPipelineCache`、`FoliaGpuEffect` 和 `RayscapeGpuEffect` 用实际 D3D12 根签名区分歌词精灵、复制及场景管线，修复切换后歌词缺失、色块和邮轮歌词面板误画到左上角。
- `GpuGraphics` 按新效果的重建模式一次分配渲染目标，切换失败时恢复旧效果。
- `cruise.py` 与邮轮模型重新布置两舷 16 艘救生艇及吊架，使其避开弯入的舷栏和升高的艉甲板。
- `FoliaMachi.CruiseSea`、`MachiOcean.hlsl` 和 `MachiTrace.hlsl` 重新分布远海网格和涌浪方向，按不可分辨的短波调整反射粗糙度，修正 28 mm 广角下的汇聚亮脊和过早淡入天空的海面。
- `Machi.hlsl`、`FoliaMachi.CruiseData` 和 `RayscapeGpuEffect` 按相对船速计算雨雪轨迹和双烟囱排烟，雨雪遮挡跟随甲板运动，烟团向船尾输送并随扩散淡出。

## 2026-12-02 邮轮迎浪航行、海雾与驾驶台穿模修正

- `cruise.py` 与邮轮模型将海面细分到 131,072 个三角形，消除驾驶台侧翼与客舱、甲板的相交，船锚和吃水标志贴合船壳曲面。
- `FoliaMachi.CruiseSea` 与 `MachiOcean.hlsl` 用同一组迎面涌浪驱动船体升沉、横摇和纵摇，叠加短风浪、船首分流波和向后传播的双桨尾流。
- `MachiTrace.hlsl` 与 `Machi.hlsl` 使用连续的水面法线处理反射与透射，沿视线积分海雾，消除逐三角面的亮暗切线。

## 2026-12-02 缩短光追首帧等待并重做邮轮海浪

- `AppSettings`、`SaveSetting` 和降噪设置页新增默认的“自动”，支持时使用 DLSS Ray Reconstruction，其余设备使用 NRD。已保存的手动选择继续生效。
- `RayscapeGpuEffect`、`MachiDxrBackend` 与 `GpuPipelineCache` 在 DXR 1.1 上并行建立和缓存主光线、实体、光学和海面管线；几何就绪即可按所选采样与反弹次数追踪首帧，歌词随后接入。DXR 1.0 继续使用光追着色器表。
- `MachiOcean.hlsl` 与 `MachiTrace.hlsl` 以动态水面网格生成涌浪、船首波和尾流，逐帧更新光追交点、深度和运动矢量，移除海面及船身周围的白色泡沫遮罩。

## 2026-12-02 缩短「光迹万象」布景的首次显示等待

- `FoliaScenePreparation`、`MachiStartupPreview` 与 `RayscapeGpuEffect` 在歌词和 DXR 准备期间绘制所选布景的真实几何预览，完整光追就绪后沿用当前画质设置接续显示。
- `MachiAccelerationWarmup` 并行准备驱动的光追加速结构构建管线，避免在追踪管线准备结束后串行触发首次编译。日志分别记录预览帧和 DXR 帧的首次提交耗时。

## 2026-12-02 修复「海上邮轮」海面交叉网格

- `Effects/Folia/Shaders/MachiTrace.hlsl` 用多尺度局部波峰替换固定方向的正弦波和方格包络，按波形宽度过滤海面细节，消除船前与远海的交织纹路。

## 2026-12-02 减少「海上邮轮」海面的规则重复波纹

- `Effects/Folia/Shaders/MachiTrace.hlsl` 为涌浪和风浪增加随海面移动的波包，变化波峰的间距、走向和强弱，并按局部波向过滤像素覆盖的波纹，减轻远海的平行条纹。

## 2026-12-02 修复「海上邮轮」海面黑斑和波纹模糊

- `Effects/Folia/Shaders/MachiTrace.hlsl` 修正掠视海面的波面法线，分开计算水体散射、天空与船体反射，保留尾流和水下折射，减轻波峰过亮及水线泡沫连成白边的问题。
- `Effects/Folia/Shaders/Machi.hlsl` 按邮轮场景的拍摄距离调整景深，保留景深开关并减少船体前后海面的虚化。

## 2026-12-02 为「光迹万象」新增第四个场景「海上邮轮」

- `Build/FoliaMachi/cruise.py`、`Build/FoliaMachi/pack-cruise.mjs` 与 `External/Folia/Machi/cruise.machi.br` 借助本地 Codex CLI 驱动 Blender MCP 建模并打包高精度豪华邮轮与开放海面场景（501,200 三角形、5 个动态演员含海浪纵横摇与起伏、双转子船用雷达及船首/船尾旗帜），在顶层甲板配置主歌词 LED 大屏、下方滚动条屏以及船侧歌名/艺人灯牌。
- `Effects/Folia/Shaders/MachiTrace.hlsl`、`Effects/Folia/Shaders/Machi.hlsl`、`Effects/Folia/MachiDxrBackend.cs` 与 `Effects/Rayscape/RayscapeGpuEffect.cs` 为海洋（材质 17）与泳池/按摩浴缸水体（材质 18）实现物理水体路径追踪着色：包含多尺度方向重力波与毛细波、基于像素足迹与 Toksvig 方差滤波的粗糙度抗锯齿、船首波浪与水线泡沫、开尔文 V 型尾迹与双桨推进气泡尾流、潜没船体/球鼻艏/铜质螺旋桨水下折射与 Beer-Lambert 吸收、波峰次表面透光散射、泳池折射吸收、远海天际线无缝淡出及海洋大气雾效区分。
- `Effects/Folia/FoliaMachi.*`、`Model/AppSettings.cs`、`View/SettingWindow.xaml`、`ViewModel/SettingViewModel.TrayMenu.cs` 与双语资源接入 `"cruise"`（海上邮轮 / Ocean cruise）场景选择、自动选景、船体灯牌拉伸排版、海况烟囱排烟跟随与频谱霓虹分区。

## 2026-12-02 将光迹万象车头灯修正为有限面积矩形面光源

- `FoliaMachi.Assets.cs`、`FoliaMachi.Headlights.cs` 与 `MachiDxrBackend.Lighting.cs` 为三套场景各类车型配置物理矩形发光口径（轿车 `0.22 m × 0.08 m`、广告卡车 `0.30 m × 0.11 m`、踏板车 `0.12 m × 0.055 m`），并将半宽/半高与动态车灯标记同步至双缓冲解析光源缓冲区。
- `Effects/Folia/Shaders/MachiTrace.hlsl` 在车头灯垂直发光矩形面上基于 Sobol 序列进行均匀面积采样，并将直接车头灯贡献接入主路径降噪/重建通道（NRD RELAX SH1 含一阶方向矩、DLSS-RR 与 Raw）、玻璃光学分支及二次弹跳，消除零体积点光源导致的无限锐利刀刃硬阴影，呈现接触硬化与自然半影软阴影。

## 2026-12-01 为光迹万象三场景车辆增加真实车头灯光照与投影

- `FoliaMachi.Headlights.cs`、`FoliaMachi.Assets.cs`、`FoliaMachi.cs` 与 `Build/FoliaMachi/vehicles.py` 从三套场景资产提取静态车辆（加油站出租车、轿车、广告卡车与九龙城寨两辆踏板车）与动态行驶车辆（便利店、加油站过路车）的车头灯位姿，提升灯碗发光强度并将九龙城寨踏板车近光灯面升级为自发光发射器。
- `FoliaMachi.Environment.cs`、`MachiDxrBackend`、`MachiDxrBackend.Lighting.cs`、`MachiDxrBackend.Geometry.cs` 与 `RayscapeGpuEffect.cs` 增加按昼夜与雨雾雪天气平滑启闭的车头灯包络及双缓冲零分配动态解析光源同步（过路车驶离车道时自动隐藏对应灯光）。
- `MachiTrace.hlsl` 为汽车与踏板车近光灯实现双瓣光强分布、水平上截止线、有限口径镜面粗糙度展宽（防雨夜积水单像素爆闪）及完整的 DXR 光线追踪阴影遮挡。

## 2026-12-01 将歌词来源设置移至「通用」设置页

- `View/SettingWindow.xaml` 将歌词来源分组（`FoliaSourceSection` / `FoliaLyricsSource`）从「辞曲新境」和「光迹万象」分页统一移至「通用」分页下的「歌词字幕」分组之后。
- `Strings/zh-CN/Resources.resw` 与 `Strings/en-us/Resources.resw` 更新 `SubtitleFontFamily.Description`，涵盖全部四个可视化模式（极光之环、音域回响、辞曲新境与光迹万象）。

## 2026-12-01 将 DXR 光追场景独立为第四个效果页「光迹万象」

- `Effects/Rayscape/RayscapeGpuEffect.cs`、`Effects/IVisualizerEffect.cs` 与 `Effects/Folia/*` 将原辞曲新境中的三套 DXR 硬件路径追踪场景拆分为独立效果页 **光迹万象 / Rayscape**（`EffectId = "rayscape"`），并使霓虹灯频谱响应强度脱离「辞曲新境」实时动感总开关，直接由滑块独立控制（`0` 即关闭）。
- `SettingWindow.xaml`、`SettingViewModel`、`SettingViewModel.TrayMenu`、`NotifyIconControl`、`CanvasPanel` 与双语资源新增「光迹万象」独立设置分页与菜单入口，同步移除「辞曲新境」内嵌的「町景」子项与展开区。
- `DataJsonService.ApplySettings` 将存量配置中 `VisualEffect == "folia"` 且 `FoliaLyricMode == "machi"` 的用户自动迁移至 `VisualEffect = "rayscape"`（并保留全部 `FoliaMachi*` JSON 字段名及已保存参数）。

## 2026-12-01 补齐托盘与场景菜单图标

- `NotifyIconControl`、`MenuModel`、`MenuFlyoutExtensions` 与 `SettingViewModel.TrayMenu` 为托盘一级菜单（窗口子菜单、新建窗口）、窗口操作项（显示窗口）以及顶层可视化效果（极光之环、音域回响、辞曲新境）补齐了 Segoe Fluent Icons 图标（并同步覆盖主窗口场景切换菜单）。

## 2026-12-01 移植 ComboBox 与 MenuFlyout 统一隐式样式

- `Style/ComboBoxNMenuFlyoutStyle.xaml`、`App.xaml` 与 `WinExSpectrumTest.csproj` 移植并全局合并了 `MenuFlyoutItem`、`ToggleMenuFlyoutItem`、`RadioMenuFlyoutItem`、`MenuFlyoutSubItem` 与 `ComboBoxItem` 的隐式样式，使 `NotifyIconControl` 托盘菜单、主窗口场景切换菜单与设置页 `ComboBox` 下拉项自动应用统一的悬停位移动效、按压缩放反馈与选中指示条。

## 2026-11-30 修复壁纸与全屏模式材质退化为透明并扩展调试覆盖层硬件监控

- `WallpaperBackdropSurface`、`CanvasPanel`、`AuroraRingEffect`、`MainWindow` 与 `DesktopWallpaperReader` 将壁纸/全屏材质层直接渲染到 Win2D `CanvasAnimatedControl` 绘制会话底层（取代易被 `SwapChainPanel` 遮挡的 XAML `Image` + `WriteableBitmap`），按显示器壁纸与填充方式后台烘焙并缓存源图，支持五种材质实时切换、零逐帧分配，并同步驱动极光之环的自适应文字亮度判定。
- `MainWindow.xaml`、`ThemeStyleHelper`、`CustomAcrylicSystemBackdrop` 与 `CustomMicaSystemBackdrop` 移除默认 `TransparentTintBackdrop` 初始挂接，切出透明材质时显式关闭残留的 `DwmEnableBlurBehindWindow`，统一「透明亚克力」双分支参数，修复控制器断开时的事件泄漏并保持窗口失焦（如操作设置窗）时材质持续生效与正确 `FallbackColor`。
- `HardwareTelemetrySampler`、`RenderDebugViewModel`、`CanvasPanel` 与双语资源在调试覆盖层中新增后台采样的 CPU/GPU 占用率（整机与进程）、实时频率、功耗、GPU 温度、显存与进程内存/GC 信息（纯 NativeAOT P/Invoke 与动态 NVML/PDH/DXGI/EMI，无需管理员权限，关闭覆盖层时立即停止采集并释放句柄），并移除「提交速率不代表屏幕显示帧率」提示行。

## 2026-11-30 壁纸模式保留原有窗口材质

- `MainWindow.Wallpaper.cs` 与 `MainWindow.xaml.cs` 移除进入壁纸模式时强制切透明及拦截 `SetAppStyle`/`SetCustomAppStyle` 的逻辑，极光之环等窗口在壁纸模式下保留用户配置的窗口材质并支持实时调整（仅锁定小组件态维持透明）。

## 2026-11-30 在通用设置中独立配置歌词字幕字体与字号

- `AppSettings`、`SaveSetting`、`DataJsonService`、`SettingViewModel`、`SettingWindow` 与双语资源在「通用」页新增独立的「字幕字体」（`SubtitleFontFamily`，默认 `Microsoft YaHei`）与「字幕字号」（`SubtitleFontSize`，12–48 px，默认 22 px）设置项。
- `FoliaTextAtlas`、`FoliaScenePreparation`、`FoliaLyricLayout`、`FoliaGpuEffect`、`AuroraRingEffect` 与 `LyricSubtitleViewModel` 改为消费独立的字幕字体与字号，与辞曲新境舞台艺术字（`FoliaFontFamily`/`FoliaFontScale`/`FoliaFontWeight`）完全解耦；同字体同字重下 `FoliaTextAtlas` 零额外字形开销，调字号时无需重建字形图集。

## 2026-11-30 为极光之环与音域回响新增下方歌词字幕并修复壁纸任务栏遮挡

- `AuroraRingEffect`、`LyricSubtitleOverlay` 与 `LyricSubtitleViewModel` 在极光之环与音域回响底部增加与辞曲新境一致的双行歌词字幕（含原词、译文与超宽缩放），复用 `FoliaPlaybackService` 歌词查找与时钟而不额外解码封面大图；极光之环同步避让圆环与曲目信息并沿用黑白自适应字色和软阴影。
- `VisualizerDisplays`、`MainWindow.Wallpaper`、`CanvasPanel` 与 `GpuGraphics` 实时读取壁纸所在显示器的任务栏底部安全区（自动适配主副屏、DPI 与任务栏显隐），在无需重建 GPU 资源与时域上下文的前提下透传至渲染层。
- `FoliaPainter`、`FoliaLyricLayout`、`FoliaGpuEffect` 及各模式（含共享舞台、原生舞台 `hanabi`/`metaphor`/`nebbia`/`machi`、`cappella`、`monet`、`sonnet` 与 `lumiere`）在壁纸模式下避让底部任务栏，修复下方字幕及底部元素被遮挡的问题。
- `AppSettings`、`SaveSetting`、`SettingWindow` 与双语资源新增极光之环和音域回响的「歌词字幕」开关（默认开启，旧配置升级后自动启用，关闭后停止对应窗口的歌词后台查询）。
- `FoliaSong.Parse` 统一过滤译文中的 `//`（含全角 `／／` 与首尾空白）无翻译占位符，避免 QQ 音乐等歌词源在缺失翻译时将占位符显示为译文行。

## 2026-11-29 托盘一级菜单直接列出各窗口

- `NotifyIconControl` 在托盘右键菜单中直接列出已打开的窗口，展开窗口名称即可打开其操作，菜单底部保留新建窗口和退出。

## 2026-11-29 托盘可独立控制每个窗口

- `NotifyIconControl` 在「所有窗口」中为每个已打开的窗口提供显示、打开设置、切换效果与歌词场景、壁纸模式和解锁操作，窗口改名或增删后同步更新。

## 2026-11-29 恢复设置标题栏并修复关闭后崩溃

- `View/SettingWindow.xaml` 和 `View/SettingWindow.xaml.cs` 恢复扩展标题栏与原有布局，将可见的「设置」标题与卡片左缘对齐，并在设置窗存活期间更新任务栏标题，避免迟到的激活事件访问已关闭的窗口。

## 2026-11-29 修复多窗口设置闪退与布局

- `View/SettingWindow.xaml.cs` 在设置窗关闭时解除编译绑定，修复重新打开设置时访问已关闭窗口的闪退，并恢复显示目标窗口名称的系统标题栏。
- `VisualizerWindowManager` 在新开设置窗完整盖住同屏另一设置窗且下方有余量时，向下错开新窗以露出旧窗标题。
- `View/SettingWindow.xaml` 对齐分类与卡片，限制宽屏内容宽度，并为窄屏保留分类导航及窗口管理操作。

## 2026-11-29 修复多显示器版本启动崩溃

- `VisualizerDisplays` 按索引读取 WinRT 显示器列表，修复启动和拓扑刷新时获取集合迭代器触发的类型转换异常。

## 2026-11-29 支持多显示器与独立可视化窗口

- `VisualizerWindowManager`、`SettingWindow` 和 `NotifyIconControl` 支持新建、切换及关闭窗口，每个窗口可以单独命名、选择显示器和修改效果。
- `MainWindow` 跨启动恢复每窗位置和模式，允许不同显示器分别显示壁纸。绑定显示器断开时临时显示为小组件，重连后恢复。
- `SettingManager` 将旧设置迁移为首个窗口的配置，分别保存每个窗口的选项和启动时恢复的窗口列表。
- `CanvasPanel` 为每个窗口独立管理渲染、HDR 和歌词状态，所有窗口共享一套音频采集。
- `SonicGpuEffect` 与原生重建桥协调同一显卡上多个窗口的着色器初始化和 DLSS 引用释放。

## 2026-11-29 修复副屏窗口恢复

- `MainWindow.Placement` 直接使用全局工作区坐标，并记录最大化或全屏窗口退出时实际所在的屏幕。

## 2026-11-29 恢复主窗口位置和状态

- `App` 与 `MainWindow` 在退出时保存窗口位置、大小及最大化或全屏状态，下次启动时恢复。最小化后退出会以普通窗口打开。
- `MainWindow` 在壁纸模式下保留小组件的窗口状态，原位置不可用时将窗口移回可见工作区。

## 2026-11-28 对齐在线歌词匹配顺序

- `LyricsOnlineSearch` 依次查找 QQ 逐字、酷狗逐字、网易云逐行与 LRCLIB。中文界面启用译文时，能对齐显示的中文译文优先于同步精度。
- `LyricsOnlineSearch.Providers` 核对曲名、艺人、时长与版本标记，支持酷狗 KRC 和 LRCLIB 同步歌词。
- `Lyricify.Lyrics.Helper` 同步 QQ 移动搜索与桌面回退、网易云新版接口优先、单次请求头隔离及可取消的酷狗请求。

## 2026-11-28 町景霓虹随音乐平滑变色

- `MachiNeonMotion` 与 `MachiTrace` 让三个招牌及周围灯具沿原有色系平滑变色，保持发光明度稳定。
- `FoliaMachi.Neon` 让加油站旁实际发光的 MOTEL 字管响应音乐。
- `MachiTrace` 在便利店灯箱、加油站柱灯和九龙屋顶牌边缘保留小范围 HDR 高光，按显示设置中的峰值常亮。

## 2026-11-28 町景招牌随节拍明暗起伏

- `FoliaMachi.Neon` 让便利店的 24 小时灯箱、加油站旁的 MOTEL 霓虹字和九龙城寨原有的屋顶招牌响应节拍，保留周围灯具的分频响应。
- `MachiNeonMotion` 与 `MachiTrace` 扩大原有灯具及招牌图案的亮暗变化，保留歌词牌的独立显示和设置中的 HDR 峰值。

## 2026-11-28 町景频谱光融入原有灯具和广告牌

- `FoliaMachi.Neon` 将频谱响应移到便利店的檐下和墙面灯、加油站的雨棚、柱灯和泵岛灯，以及九龙城寨原有的静态广告牌和摊位灯，移除遮挡歌词牌的独立灯管。
- `MachiTrace` 随频谱调节原有灯罩与广告图案的发光，保留歌词、歌名和艺人名面板的独立显示，并将强拍的 HDR 峰值留在实际灯罩上。

## 2026-11-28 町景霓虹灯随音乐频谱变化

- `FoliaGpuEffect` 和町景渲染管线让便利店、加油站和九龙城寨的霓虹灯在开启实时动感后随音乐频谱变化。
- `FoliaMachi.Neon` 扩充三套布景的响应灯位，`MachiNeonMotion` 加强各频段音头的短促闪光和回落时的亮暗对比。
- `MachiTrace` 与 HDR10 输出让清晰可见的霓虹灯芯在强拍达到已设定的 HDR 峰值，保留雾中的有色光晕、反射和遮挡过渡。
- `SettingWindow` 在町景设置中加入独立强度滑条，范围为 0–2，0 关闭霓虹动态响应，旧配置缺少该字段时使用默认值 1。

## 2026-11-23 重设计场景快捷切换

- `MainWindow` 用显示当前名称的场景选择器替换上一/下一按钮，可直接选择主效果和辞曲新境样式，保留 Ctrl+←/→ 快捷键，并补齐窗口按钮的双语提示。
- `NotifyIconControl` 将极光之环、音域回响提升到托盘首层，辞曲新境子菜单显示当前样式；`SettingViewModel` 统一维护两处菜单的命令、当前名称与选中状态。
- `SettingViewModel` 在町景下加入按歌曲自动选择、便利店街角、加油站停车场和九龙城寨酒吧四个快捷布景项，选择后直接进入町景，顶部名称同步显示当前布景。

## 2026-11-22 修复町景长焦运镜顿挫和积雪方格纹

- `FoliaMachi.Assets` 平滑构图边界之间的交接，减轻九龙等场景的长焦运镜顿挫并保留原有静止构图。
- `FoliaMachi.Assets`、`MachiDxrBackend` 和町景着色器根据镜头朝向构造射线，提高运镜时场景、薄雾和蒸汽的定位精度。
- `MachiTrace.hlsl` 用固定在世界坐标中的细小雪粒表现积雪和融雪，根据像素覆盖范围过滤远处雪纹，去除规则方格边。

## 2026-11-22 改善町景积雪过渡、外围夜景和雨雪渲染效率

- `MachiTrace.hlsl` 让积雪从薄层逐步连成边缘柔和的雪斑，融化时露出原有路面和积水反光。远处按像素覆盖范围过滤细纹。
- `neighborhood.py` 和三份町景资产为四排外围建筑的正面和侧面补上室内窗光，为近处对街店屋和仓库补上侧窗、背窗和装卸口照明。
- `FoliaGpuEffect.NativeStages` 和 `Machi.hlsl` 仅提交当前天气里可见的粒子层。纯雨跳过雪片，纯雪跳过雨线和屋檐滴水，雨雪交替时保留两层。
- `FoliaGpuEffect.NativeStages` 在镜头静止时复用取景和投影矩阵，切换布景、焦距、画幅或开始运镜时重新计算。

## 2026-11-22 町景镜头焦距扩大到 28–105 mm，默认 55 mm

- `AppSettings` 将町景焦距范围由 28–65 mm 调整为 28–105 mm，默认值由 40 mm 改为 55 mm；设置页滑块的上下限和 `SaveSetting` 的默认值都引用这些常量，无需另行修改。
- `FoliaMachi.Assets` 以默认焦距作为取景基准，默认镜头下按构图点、字幕预留和缩放取景；广角端的相机抬高补偿量随新基准增大，长焦端按默认与当前焦距的几何插值推近。
- 兼容性：已有 `appsettings.json` 中保存的 40 mm 不会被改写，继续按 40 mm 运行；新配置取 55 mm。`README.md`、`README.en.md` 同步镜头范围说明。

## 2026-11-22 町景新增镜头焦距，调整三景灯光并修复手推车

- `FoliaMachi.Assets`、`SettingWindow` 和设置读写新增 28–65 mm 等效焦距，默认 40 mm，缓慢运镜、景深与时域重建共用当前镜头参数。
- `AppSettings` 和 `SaveSetting` 默认启用町景独立画面设置，渲染比例为 67%。已有配置保留已保存的开关与比例。
- `Build/FoliaMachi` 与三份场景资产为便利店增设薄荷绿门框灯与琥珀壁灯，为加油站增设蓝色檐灯与双色泵岛灯，为九龙增设酒吧门柱与摊下灯，并调整立面、招牌和街具的配色。
- `neighborhood.py` 为三景的临街商铺、旅馆与唐楼分别搭配彩色雨篷、发光招牌和楼上窗光。
- `export-scene.mjs` 为九龙手推车补齐贯通轮轴、轮毂、车斗支架和停车脚，两轮与停车脚均贴合巷道铺面。

## 2026-11-22 町景改用自然透视，扩建街区并重做蒸汽与植被

- `FoliaMachi.Assets`、`MachiDxrBackend` 和町景着色器让三个场景共用 38° 透视镜头，按构图点的实际深度取景，并同步调整景深、路面纹理和时域重建。
- `Build/FoliaMachi` 和三份场景资产补入外围街坊及对街的低层建筑，细化种植槽灌木和九龙窗台盆栽。每景 60 万个三角形的上限包含全部动态道具。
- `export-scene.mjs` 和 `fit-vehicles.mjs` 重建便利店四台空调的扇叶与护栅，将九龙两辆踏板车分开停放。
- `FoliaMachi.Environment`、`FoliaGpuEffect.NativeStages` 和 `Machi.hlsl` 沿视线积分井盖、排风口和锅灶的体积蒸汽。九龙锅烟沿棚下向前檐扩散，由场景深度遮挡。

## 2026-11-22 缩短 DLSS 启动等待

- `App.xaml.cs`、`GpuShaderWarmup` 和 `GpuRenderer` 根据启动效果选择预热路径。以 GPU 效果启动时，后台仅探测同一设备支持的重建能力，渲染线程提交首帧后再初始化已选模式。从 Win2D 切到 GPU 时，后台预热在当前工作和 SDK 清理结束后交接。
- `Native/Reconstruction/Reconstruction.cpp` 优先查询同一显卡的 DLSS 超分和光线重建支持要求，查询不可用时回退到各自原有的 NGX 初始化探测。实际创建效果时仍完整初始化 SDK。

## 2026-11-22 修复町景便利店的架空电线，优化路径追踪的光源数据读取

- `Build/FoliaMachi` 和 `konbini.machi.br` 将便利店两侧的五线跨距接到电杆瓷瓶，给中性线增加独立支架，并把变压器引线接至店外入户管。
- `MachiDxrBackend.Geometry` 和 `MachiDxrBackend.Pipelines` 为内联光追将静态光源采样表和三角形概率密度复制到 GPU 默认堆，首帧提交完成后释放上传缓冲。旧版 TraceRay 沿用原有资源路径。
- RTX 5070 Ti、1080p NRD 离屏对照中，使用修线后的便利店，两版末帧逐位一致，雨夜与白昼的整帧中位耗时分别从 6.900 降至 6.718 ms、从 6.637 降至 6.554 ms。加油站和九龙的昼夜交叉对照中，追踪阶段从 3.554、3.268 ms 降至 3.506、3.236 ms，整帧中位数分别为 6.907 → 6.890、6.541 → 6.632 ms。

## 2026-11-22 增强町景的霓虹打光，降低路径追踪帧耗

- `Build/FoliaMachi`、`External/Folia/Machi` 和 `FoliaMachi.Environment` 为便利店增加珊瑚红与青蓝雨棚灯，为加油站加强冷色棚灯与玫红旅馆招牌，为九龙增加粉青巷灯及紫色夜光。静态招牌和部分漆面重新调色，动态歌词仍使用原来的配色。
- `MachiTrace.hlsl`、`MachiDxrBackend.Pipelines` 和 `ShaderCatalog` 在支持 DXR 1.1 和 Shader Model 6.5 的设备上使用内联射线查询，复用全息歌词透明度测试，并为旧设备保留原追踪管线。
- `MachiDxrBackend` 和 `MachiTrace.hlsl` 按实际降噪器写入辅助纹理。DLSS 光线重建执行失败时，用相同采样、运动和抖动在该帧补齐 NRD 输入。`Native/Reconstruction/Nrd.cpp` 复用纹理描述符，合并资源屏障并跟踪反射、透射共用纹理的状态。
- RTX 5070 Ti、1080p 原生分辨率、夜雨、每像素 1 次采样、最多 8 次弹射和 NRD 下，便利店、加油站、九龙离屏场景（含后期与歌词）的 GPU 帧耗分别从 14.91、16.59、17.89 毫秒降至 7.14、7.12、6.93 毫秒。每场景每版本测量两轮，每轮 84 个稳态帧，取两轮中位数的平均值。

## 2026-11-21 修复在播启动的歌词和双语字幕，加快歌词模式切换

- `MediaInfoService`、`MediaPlaybackClock` 和 `FoliaPlaybackService` 按 SMTC 样本时间、播放状态和倍速定位首帧，时长暂缺时继续走时，同曲补齐时长后可重新匹配此前未找到的歌词。
- `LyricsTextFile` 和 `FoliaSong` 保留 QRC 文件的原始换行，并按行头和逐字时间恢复旧缓存的歌词分行。`Build/FoliaNative` 让雾笺的超长文字折行，保留逐字时序。
- `FoliaLyricLayout`、`FoliaSong` 和 `FoliaGpuEffect.NativeStages` 用当前行的原文、译文绘制底部字幕，按字形边界适配小窗口，并在雾笺玻璃层合成后叠加字幕。
- `FoliaSourcePlanner` 复用同一字图的分词、字形宽度与逐字时序。`FoliaSonnet` 和 `FoliaTempera` 通过弱引用复用最近一次匹配的镜头布局，切回时重新建立本次动画状态。
- `FoliaGpuEffect.MachiPipeline`、`MachiDxrBackend.Pipelines` 和 `FoliaScenePreparation` 在后台准备町景追踪管线，快速返回时复用同设备管线及尚可用的街区模型，等待期间继续绘制当前模式。

## 2026-11-21 修复雾笺英俄歌词，降低歌词合成、路径追踪和频谱显示开销

- `FoliaNebbiaStrokes`、`FoliaNebbia` 和 `Build/FoliaNative` 按字体字宽、基线和连续笔画绘制雾笺的回退字形，保留字腔、附加符号和标点。`FoliaDistanceField` 复用 DirectWrite 接口读取 NativeAOT 所需的基线，纯俄文可提前结束汉字笔顺表的扫描。
- `FoliaGpuEffect` 和 `Print.hlsl` 让普通歌词直接在背景上混合，按模式分配第二张全屏 FP16 纹理，提交新图集后释放闲置字图和上传缓冲。
- `FoliaGpuEffect` 和 `FoliaLineTiming` 合并三块常量上传资源，用 CPU 缓存准备帧参数，复用当前行索引并跳过已退场的歌词。
- `MachiTrace.hlsl` 在区域光源的阴影射线找到首个有效遮挡后结束遍历，保留透明招牌的可见性判定。`MachiDxrBackend` 将追踪前后的纹理状态转换分别合并成一次提交。
- `SpectrumAnalyzer` 和 `RadialSpectrumState` 复用单声道混音和左右声道的 FFT 工作缓冲，按频段求幅值，极光之环的左右镜像频段共用一次峰值查找。
- `SonicGpuEffect` 和 `GpuGraphics.Pipeline` 为活跃帧槽合并常量和粒子上传缓冲，退出双帧渲染后释放附加队列和命令分配器。
- 离屏验证覆盖 16 个歌词模式的 114 组同帧 FP16 合成对照、町景 232 帧的 3,872 张输出与辅助纹理，以及含「霧」的中文手写蒙版，以上回读均与改动前一致。

## 2026-11-21 修复町景俄文等文字的词内扫光

- `FoliaMachi.Plan`、`FoliaWordSegmentation` 移除拉丁字母白名单，让俄文、希腊文和其他字母文字在原词时间内按实际字宽连续扫光。汉字、假名、韩文沿用原有音节效果。

## 2026-11-21 切歌时保留画面历史，町景英文歌词按词扫光，条屏定点轮播

- `MediaInfoService`、`FoliaPlaybackService` 合并重复的 SMTC 读取，按先后顺序接收曲目与时间线，封面解码串行执行并丢弃过时结果。
- `FoliaGpuEffect`、`FoliaScenePreparation`、`FoliaSceneUpload` 和 `Stage.hlsl` 在原舞台准备新歌，沿用已上传的图像进度，对变化的歌词像素单独更新时域历史；取消和旧字图清理在后台完成。
- `FoliaGpuGlyphAtlas` 按字形面积和轮廓复杂度分批生成新字，直接向映射缓冲区写入轮廓，减少渲染线程切歌时的大块分配。
- `FoliaGpuEffect.NativeStages`、`FoliaMachi.Actors` 和 `FoliaMachi.Plan` 让街区相机、车辆和风扇按场景时钟运行，同一布景中切歌、跳播和补载封面均保留追踪与降噪历史。
- `FoliaMachi.Plan` 和 `Stage.hlsl` 按英文单词的实际字宽从左至右扫光，三个布景的横条屏均改为静止显示、每三秒整页切换，长文本自动分页。

## 2026-11-21 切歌保留歌词舞台，町景随机积水并增强逐字扫光

- `FoliaGpuEffect`、`FoliaScenePreparation`、`FoliaLyricLayout` 和 `FoliaPlaybackService` 在切歌、等待歌词和无歌词时保留选中的舞台，收到新曲目后收起旧词，移除通用居中封面卡。
- `FoliaMachi.Plan` 和 `Stage.hlsl` 为正唱音节加入与歌曲封面配色形成对比的扫光，沿字形笔画移动，同一音节内的字共用原始时间戳。
- `FoliaMachi.Environment` 和 `FoliaGpuEffect.NativeStages` 在实际进入布景时随机生成水洼位置，同场景切歌和缩放保留水洼。昼夜循环从夜晚开始，低角度的朝阳和夕阳同时染暖直射光与环境光。
- `AppSettings`、`SaveSetting` 默认使用四分钟昼夜循环，沿用已保存的时段选择。`SettingWindow.xaml` 将町景与雾笺设置的下拉框统一为 220 DIP。

## 2026-11-21 町景积水随雨势扩张，歌词屏跟随封面配色，新增昼夜循环并校准歌词时间轴

- `MachiTrace.hlsl`、`Stage.hlsl` 和 `MachiDxrBackend` 提高三块主歌词屏的发光强度，按实时字色从屏幕正面照亮街区，同步调整面积光源采样权重。
- `FoliaMachi.Plan`、`FoliaScenePreparation` 从传入封面提取广告牌字色和底色，同曲稍后收到封面时更新配色，无封面时使用暖色。
- `FoliaMachi.Environment`、`MachiTrace.hlsl` 分开计算路面湿润和积水深度；雨中低洼处扩张连片，停雨后逐渐退水，边缘露出湿润颗粒，屋檐下积水较少。`Machi.hlsl` 移除地面圆环叠图，涟漪只扰动明水的反射。
- `FoliaMachi.Environment` 和「町景设置 → 时段」新增四分钟昼夜循环，日月沿相对的轨道升落，雨、雾、雪夜继续遮蔽月光。
- `FoliaMachi.Plan` 和 `FoliaGpuEffect.NativeStages` 让广告牌和字幕共用早期模式的当前行，按原始音节时间高亮；纯行时间戳歌词整句点亮。

## 2026-11-21 调整町景日月照明，开放路径追踪采样和反弹设置

- `FoliaMachi.Environment` 降低晴夜月光和夜间天光，雨、雾、雪夜完全遮蔽月光；提高夜间灯具出光和晴昼直射日光。
- `MachiTrace.hlsl` 以 0.526° 角直径采样太阳和月亮，统一玻璃、湿地与不透明表面的反弹上限，多次采样在降噪前合并。
- `SettingWindow` 和设置读写链路新增每像素采样数（1–16）及最大反弹次数（1–32），旧配置默认使用 1 SPP 和 8 次反弹。

## 2026-11-21 町景扩建街区并重做车辆与夜间材质

- `Build/FoliaMachi`、`External/Folia/Machi` 用 Blender 重建街坊、旅馆、九龙后巷和车辆，补入灯具、加油枪、不锈钢水箱和街边设施。完整场景按 50 万三角形封顶。
- `MachiTrace.hlsl` 为柏油、铺装、墙砖、混凝土和金属屋面读取带粗糙度与凹凸信息的平铺贴图，车漆使用独立清漆反射层。
- `FoliaMachi.Actors`、`FoliaMachi.Environment` 将车道和降水延伸出原有地块，调整取景及夜间天光，让周边建筑进入画面。
- `FoliaGpuEffect.NativeStages`、`Machi.hlsl` 删除路灯的叠加光锥和地面补色，街灯由发光网格参与路径追踪，收敛灯牌泛光并保留暗部细节。

## 2026-11-20 修复町景 NRD 运镜重影，增加降噪和镜头选项

- `FoliaMachi.Assets`、`MachiDxrBackend` 向重建器传递精确的正交投影，并将字幕取景偏移计入视图平移，修复三个布景在运镜时误用透视重投影和丢失降噪历史的问题。
- `GpuGraphics`、`MachiDxrBackend` 新增「无降噪」，直接使用原始路径追踪辐亮度，可搭配町景现有的抗锯齿和渲染分辨率设置。该模式仅分配合成与所选超分需要的纹理，并跳过积水的降噪辅助射线。
- `SettingWindow`、`Machi.hlsl` 增加独立的色散、景深模糊和泛光开关，旧配置沿用 NRD 与三个默认开启的镜头效果。

## 2026-11-20 町景独立画质、真实灯具与积水反射

- `GpuGraphics`、`MachiDxrBackend` 按选定输入分辨率追踪，NRD 可接普通 DLSS、XeSS 或 FSR，DLSS RR 可直接重建到输出分辨率；景深、天气和歌词按输出尺寸合成。
- `SettingWindow`、`AppSettings` 增加町景专属画质覆盖开关，可单独保存抗锯齿和分辨率比例，默认继承现有画质设置。状态文本显示当前实际运行的重建算法。
- `Build/FoliaMachi`、`FoliaMachi.Assets` 保留 Blender 灯罩的线性 HDR 发光，在三处布景按实际灯具面积分配对应上游光通量，移除重复的解析补光。
- `export-scene.mjs`、`MachiTrace.hlsl` 让印刷旗面受光显示，站台走马灯按灯泡相位切换发光强度，直视和倒影使用同一时刻的亮度。
- `MachiTrace.hlsl` 以空气和水的折射率、表面粗糙度和真实可见光源计算雨地反射，用额外的距离查询稳定 NRD 湿面引导。玻璃界面拥有独立的追踪预算，灯面穿玻璃的贡献只按折射路径计入一次。
- `MachiTrace.hlsl` 独立采样玻璃后表面的漫反射和镜面反射，并对真实灯面分层采样，降低运镜过程中窗后的亮斑闪烁。两条光路复用同一段循环，缩短首次创建 DXR 管线的时间。
- `Machi.hlsl` 移除降噪后逐帧叠在玻璃和暗部上的全屏胶片颗粒。

## 2026-11-19 修复町景镜头抖动、玻璃噪点与雨地倒影

- `MachiDxrBackend` 统一主射线、深度和降噪的像素采样中心，固定镜头下的招牌、窗框和灯杆轮廓保持稳定。
- `MachiTrace.hlsl` 解析闭合薄窗的反射与透射，保留玻璃后的灯条与招牌细节。RR 单独使用主导光路的深度和运动，景深与降雨继续使用第一层表面的深度。
- `MachiTrace.hlsl` 统一湿膜和水洼的反射与降噪，恢复三处布景雨地上的灯光和建筑倒影。
- `Machi.hlsl` 以中心和成对采样计算景深，修复细杆经过焦区边界时出现的横向断层。

## 2026-11-19 对齐四种歌词场景，町景接入硬件路径追踪

- `FoliaHanabi`、`FoliaMetaphor`、`FoliaNebbia` 使用上游编排，补全花火拼贴、双墨场显影、雾笺排版与玻璃组合。
- `FoliaMachi` 从上游烘焙便利店、加油站和九龙城寨，使用正交取景、场内歌词牌及动态道具，便利店加入精简后的 RainyCorner 陈设。
- `MachiDxrBackend` 与原生重建桥支持硬件 DXR、NRD 和可选 DLSS RR，设置与托盘显示硬件可用性。町景可选择布景、时段、天气和运镜。
- Release NativeAOT 离屏覆盖三种町景、两条降噪路径、模式切换和尺寸变化。上游截图对照覆盖花火 50 个预设和雾笺九种组合。

## 2026-11-19 辞曲新境新增四种歌词动效

- `FoliaHanabi`、`FoliaMetaphor`：增加花火的逐字色块、升空转场和副歌辉光，以及隐喻的墨场、半调显影、镜头硬切和反相。两种模式支持无歌词曲目。
- `FoliaNebbia`、`FoliaMachi`：增加雾笺雨夜车窗、笔顺擦痕与折射，并加入町景便利店、世界空间 LED 歌词和带运动矢量的慢运镜。
- 设置页、托盘及中英资源同步四种模式，隐喻反相接入原有设置持久化。
- 验证：Debug x64、Release NativeAOT、D3D12 离屏回读和中英设置资源检查通过。四种模式各抽测 24 个稳态帧，`PrepareFrame` 和 `RecordScene` 合计托管分配为 0 字节。

## 2026-10-26 修复逐字行末词后的显示空窗

- `FoliaSong`：当前行的 `End` 独立作为显示末界，延伸到下一不同入场时间或曲目末尾；显式行尾与下一入场取较晚值，最后一个 word 的真实结束时间保持不变，避免末词完成后、下一行开始前整行提前消失。处理方式对应参考播放器的 `HighlightEndMs`，不把长间奏伪装成末词发音。
- 验证：增强 LRC、QRC、TTML 的末词早退场景及末行保留通过，`RenderEnd` 和实际 `FindActiveLine` 均覆盖至下一入场；标准 LRC 分词、图集和 Planner／Classic 回归保持通过。

## 2026-10-26 修复标准 LRC 分词与逐字动画

- `FoliaSong`、`FoliaWordSegmentation`：行级歌词按 ICU 词边界拆分，严格保留原文和空白，六点间奏标记仍为单个词；按字素数量生成有界显示时间，长间奏不再被逐字动画铺满，逐字估算尊重显式结束时间且不修改真实逐字数据。
- `FoliaTextAtlas`、`FoliaFume`：字形与烟岚统一消费 word/grapheme 显示时间，不再把整行作为一个词或按完整行尾重算；行级歌词仍保留 `WordSynced=false`，估算时间不用于真实音节强调。
- 验证：Debug x64 构建、标准／增强 LRC、长间奏、空白／CJK／emoji、TTML 显式结束时间、Win2D 离屏图集及 Planner／Classic 映射回归通过；实机歌词动画观感由用户验收。

## 2026-10-24 修复标题栏关闭按钮绕过后台驻留

- `MainViewModel`、`MainWindow.xaml`、`MainWindow.xaml.cs`：自绘“×”按钮改为关闭窗口请求，与系统关闭共用 `RequestClose`；后台开关开启时隐藏小组件并暂停渲染，关闭时走完整退出，壁纸模式保持运行，托盘“退出”继续完整退出。
- 回归：隔离探针直接执行 XAML 绑定的真实命令、系统关闭处理与托盘命令，先复现标题栏误退，再验证修复；实机窗口与托盘交互仍由用户验收。

## 2026-10-23 单实例、后台驻留与壁纸故障日志

- `Program`、`SingleInstance`：XAML 初始化前建立互斥单实例与全局异常记录；重复启动通知已有实例，启动中的通知保留到窗口就绪，壁纸和锁定模式下打开设置。
- `AppLog`、应用异常处理路径：日志写入 MSIX LocalState/Logs，包含完整异常、HRESULT、调用位置及启动/退出过程；后台有界写入、重复异常汇总、每日/4 MiB 轮转并保留最多 30 个文件，致命异常同步刷盘。
- `DesktopWallpaperHost`、`MainWindow.Wallpaper`：记录 Explorer 宿主发现、窗口样式、DPI、挂接/恢复阶段及失败的 Win32 调用，便于定位客户机器的壁纸启动失败。
- 设置与托盘：新增“关闭后在后台运行”开关和“打开日志目录”按钮，中英文本地化同步；默认开启后台驻留（旧设置缺少字段时同样生效），托盘“退出”仍完整释放资源并结束进程。
- 验证：Debug x64 构建、关闭 Store 上传打包步骤后的 NativeAOT 发布、日志/跨进程互斥隔离探针通过；实机 MSIX、壁纸显示与设置交互由用户验收，尚未复现客户机器的壁纸故障。

## 2026-10-23 滑块数值常显与效果资源释放

- `SettingWindow.xaml`、`SliderValueTextConverter`：50 个 Folia 滑块左侧常显实时数值，使用编译函数绑定与提示共用的小数格式，保留原范围、步进和双向设置绑定。
- `CanvasPanel`：跨 Win2D／GPU 宿主切换时，在回调／帧屏障后停止并释放旧宿主、效果及媒体卡片；临时暂停仍保留当前资源。
- `FoliaPlaybackService`：明确离开歌词效果时丢弃上一首歌词和封面；透明封面仅由最终主题准备合成，移除服务重复保留的整幅像素数组。
- `FoliaScenePreparation`、`FoliaCoverPalette`、`FoliaCpuCacheLease`：最后一个准备工作者／封面取色任务结束后释放字形、布局及钟摆网格的 CPU 缓存；重叠的新效果仍可复用缓存，避免取消中的旧任务重新填充已清理的缓存。
- `GpuPanel`、`SonicMediaViewModel`、`AuroraRingEffect`：GPU 停止后可靠释放 COM 桥；媒体卡片取消原生解码并等待实际完成再释放流，丢弃已过期的极光封面，避免旧效果销毁后继续解码和保留图片。
- 验证：Debug／NativeAOT 发布通过；NativeAOT／Satori 离屏覆盖 36 次切歌、13 种歌词模式、4 次 GPU 效果切换及加载中取消，旧歌曲／图集可回收，渲染器销毁后本进程 GPU 用量归零；GPU 工作者暂停／恢复／异步停止与重建缩放回归通过，宿主／封面状态桩另有 29 项通过。实机界面、切换观感与进程内存曲线由用户验收，未把有界缓存保留表述为持续增长泄漏。

## 2026-10-23 切歌准备期间保持动态背景

- `FoliaGpuEffect.Transition`、`FoliaGpuEffect.Preparation`：背景快照延后到新场景上传完成后采集，准备与上传期间继续播放旧场景，避免静态快照长时间覆盖动态背景；连续切歌取消旧候选的等待状态，保留 0.45 秒过渡与时域重置屏障。
- `FoliaTemperaPrimitives`、`FoliaTemperaTriangulation`、`FoliaSourcePlanner`、原版脚本适配：凝彩的小多边形首轮 Earcut 和逐顶点变换改由冷路径 C# 回调计算，减少解释器临时数值与切片／展开数组；复杂多边形与孔洞仍走原版算法，图元顺序与布局输出保持一致。
- 离屏对照（NativeAOT／Satori、960×540、48 行合成歌词、4 次切歌）：凝彩歌词载入观察窗口中的托管分配约 313–406→190–215 MiB；这是合成场景的加载开销，不代表屏幕 FPS 或实际播放器切歌延迟。
- 验证：主工程 Debug／NativeAOT 发布、布局与 Earcut 对照、快速切歌及 FSR 离屏回归通过；设置交互与实机显示由用户验收。

## 2026-10-23 辞曲新境数值设置改用滑块

- `SettingWindow.xaml`：50 个 Folia 数值输入改为原生 Slider，保留范围和双向绑定；细调参数步进 0.01、强度 0.05、较大尺寸 0.1，色阶／字号百分比／字重分别为 1／5／100，键盘步进与拖动吸附一致。
- `SliderValueTextConverter`：滑块提示最多显示两位小数，避免 float 转 double 后暴露精度尾数；沿用设置卡片的本地化标题作为无障碍标签。

## 2026-10-23 在线歌词翻译按应用语言显示

- `App`、`FoliaPlaybackService`：复用应用界面语言判断，非中文用户隐藏在线匹配及其缓存的中文译文，保留歌词正文与时间轴，缓存仍保存完整内容。
- 播放器文件（含内嵌翻译）和数据库歌词视为用户内容，不受应用语言限制，继续遵循播放器翻译开关；播放器无可用歌词时的在线／缓存回退仍应用语言过滤。

## 2026-10-23 自动音节强调、系统明暗与切歌分配优化

- `EnhancedLrcParser`、`FoliaSong`：支持 `<mm:ss.x/xx/xxx>` 增强 LRC 的绝对音节时间、重复行时间、offset 和缺失尾边界；用户提供的 `01_17_[I].lrc` 从 23 行均无音节同步修复为 23 行全部同步，正文不再残留时间标签。
- `FoliaSyllableEmphasis`、`FoliaEmphasisColor`、主题解析与原生字形布局：按真实音节时长、局部／整曲中位数及音节数估计选择延长音，采用 OKLCH、色域收缩与显示对比度校正自动生成强调色；同词不同位置独立判断，普通行级 LRC 不虚构音节时间，不使用 AI 情绪或语义关键词分析。
- 设置模型、`SettingViewModel.FoliaTheme`、设置页及两份资源：移除手动关键词规则和自定义取色器，旧自定义来源迁移为封面配色；保留旧 JSON 字段名以兼容配置。明暗版本新增“跟随系统”，默认仍为深色，持久化保留 system 偏好。
- `FoliaSystemThemeService`、`AppSettings.FoliaTheme`、应用生命周期：仅在跟随系统时订阅系统颜色通知，向渲染端发布已解析的不可变明暗快照；退出、显式明暗选择及初始化失败时解绑。
- `FoliaGlyphStore`、`FoliaTextAtlas`：图集完全命中时跳过 Win2D 设备和工作字体初始化；`FoliaSourcePlanner.Pendolo`、`FoliaDioramaNumericArrays` 去除解释器 typed-array 中间复制，`FoliaFumeFontSearch` 保留原版 8 轮搜索与最终布局、避免构造试字号布局图。
- `FoliaCompiledResult`、布局缓存：大型不可变 JSON 压缩保留，缓存预算从 16 MiB 降至 4 MiB；降低模式切换后的保留与采样堆峰值，部分模式冷路径压缩分配增加约 0.5–1.2 MiB，未声称所有模式分配下降。
- 性能检查（Release JIT、960×540、合成歌词／封面、每模式两次切歌）：烟岚约 62.26→33.36 MiB、钟摆约 56.46→28.67 MiB、镜台约 26.43→18.50 MiB／次；凝彩采样托管堆峰值约 83.06→74.42 MiB，本轮本地 GPU 最大采样约 259.83→251.69 MiB。同进程交替纯布局基准（预热后各 7 次）烟岚编译中位数 107.44→56.60 ms，凝彩压缩增加约 2.82 ms；场景墙钟准备时间波动明显。凝彩、商籁的脚本图形／镜头计算仍是主要冷路径分配来源，不将离屏耗时当屏幕 FPS 或播放器端到端切歌延迟。
- 验证：Debug 构建与主工程／探针 Release NativeAOT 发布、增强 LRC 边界、源生成设置往返、系统取值／解绑、原版数值及 Float32 对照、210 组烟岚字号边界通过；NativeAOT 的 13 种歌词各 120 稳定帧渲染线程分配为 0，5 背景过渡／FSR、取消／失败恢复／DPI 离屏回归通过。36 次切歌后的旧歌曲／图集可回收，渲染器销毁后本进程 GPU 占用归零；既有依赖裁剪／AOT 警告仍在，实际显示、HDR 和交互由用户验收。

## 2026-10-23 原版主题、歌词专色与平滑切歌

- `FoliaThemeSettings`、设置三层映射、`SettingViewModel.FoliaTheme`、设置页及中英文资源：新增原版预设、封面和谐明暗配色、自定义明暗四色、重新生成及手动关键词专色；保持原生 GPU 宿主，不加入 AI 情绪、静止或网页背景。
- `Build/FoliaThemes`、`themes.js`、`FoliaThemePlanner`、`FoliaThemeResolver`：复用上游非 AI 生成与关键词范围算法，在后台生成确定的明暗主题；同曲迟到歌词复用配色，明暗切换复用已生成的主题对，透明封面按当前底色合成。
- 原生歌词绘制、`FoliaTextAtlas`、布局适配：关键词按原版字词时序着色，商籁保留正文并为关键词光晕单独着色，镜台在后台校正关键词可读性；凝彩与钟摆的预计算图形同步主题。
- `FoliaMonet`：保留现有信息区与弹簧滚动，高亮行、译文和模糊使用 0.3 秒 Sine-Out 过渡；仅当高／宽大于 1.1 时采用竖屏布局。
- `FoliaGpuEffect.Transition`、着色器及管线版本：切歌背景使用 0.45 秒平滑混合，连续切歌从当前混合结果接续；只缓存无歌词的背景，FP16 快照最多 518400 像素，尺寸变化后释放。
- `FoliaSourcePlanner.Pendolo`、`FoliaPendolo`、`FoliaGlowWords`、场景准备与 GPU 宿主：钟摆网格直接传递浮点数据并复用相同几何；按歌词容量分配离场缓冲，释放旧封面引用和闲置的绘光泛光／潜流目标／钟摆上传资源。
- 兼容性：旧配置默认使用封面暗色主题，现由原版和谐配色生成器决定颜色；已有歌词模式、背景 ID 与字体设置保持兼容。
- 性能对照（本次功能接入后的优化前后，Release、960×540、合成数据）：钟摆单次切歌准备约 263–275 ms → 118–139 ms，分配约 111 MB → 56 MB；同曲主题更新约 29.7 ms → 0.043 ms。切歌仍有冷路径分配，这些耗时不是屏幕呈现 FPS。
- 验证：主工程 Debug 与 Release NativeAOT 发布、源生成配置兼容检查、上游主题／镜台对照、网格逐浮点一致性、13 种歌词和 5 种背景的 NativeAOT 离屏回归通过；13 种歌词开启关键词后各 120 个稳定帧测得渲染线程托管分配为 0。36 次切歌后旧歌曲／图集可回收，渲染器销毁后本进程 GPU 占用归零；切歌过渡、FSR 重置及 D3D12 资源状态检查通过。现有依赖的裁剪／AOT 警告仍在；实际显示、HDR 与交互由用户验收。

## 2026-10-23 封面取色与辞曲新境主题同步

- `AuroraCoverPalette`、`AuroraRingEffect`：修正均色重复除以 255 导致主色接近黑色，显式清空色相直方图；灰阶、透明及无封面使用确定的回退，不再沿用上一封面的配色。
- `FoliaCoverPalette`、`FoliaPlaybackService`、`FoliaSong`：封面与原版代表色、可读暗色主题一起在后台准备并原子发布；保留透明度用于取色，上传前按舞台底色合成，潜流复用已提取的颜色；同曲封面移除、无效解码及迟到请求遵循曲目版本守卫。
- `FoliaScenePreparation`、`FoliaSourcePlanner`、`native-layout.js`、凝彩／时计／镜台渲染：主题色进入布局缓存与绘制，修正固定配色、反色墨纸色及雾色不同步，封面更新继续复用字形图集。现有配置字段与模式列表不变，有封面时歌词配色现在跟随封面。
- 验证：主工程 Debug 构建及 .NET 10 Release NativeAOT 发布通过；NativeAOT 离屏回归覆盖 13 种歌词／5 种背景、16 组当前上游取色对照、透明 PNG 解码、封面移除和迟到请求。实际显示、HDR 观感及交互由用户验收。

## 2026-10-22 MainWindow 标题栏命令化（MVVM）

- `ViewModel/MainViewModel.cs`（新）：标题栏命令（最小化 / 最大化 / 关闭 / 全屏 / 锁定）与图标状态（`MaximizeGlyph` / `FullScreenGlyph`）；全屏命令的 `CanExecute` 挂壁纸模式守卫（监听 `AppSettings.WallpaperEnabled`，UI 线程刷新），命令按项目既有约定经 `App.MainWindow` 回跳，行为与原 Click 守卫一致。
- `MainWindow.xaml`：五个标题栏按钮由 Click 事件改为命令绑定，最大化 / 全屏图标改为 OneWay 属性绑定（移除 `MaximizeIcon` / `FullScreenIcon` 的命令式赋值）；`LockBtn` / `FullScreenBtn` 名称保留，AutomationId 不变，`wallpaper-regression.ps1` 不受影响。
- `MainWindow.xaml.cs`：五个 Click 处理器收敛为窗口公共入口（`MinimizeWindow` / `ToggleMaximize` / `ToggleLock` / `ToggleFullScreen`），`UpdateMaximizeGlyph` 与 `SetFullScreen` 改为向 MainViewModel 推送状态；拖动区、锁定光标轮询、壁纸宿主等窗口实现不动。

## 2026-10-22 托盘"切换效果"改为 MVVM 效果子菜单

- `Control/NotifyIconControl.xaml`：托盘"切换效果"由单击循环改为子菜单，直接列出三个效果（极光之环 / 音域回响单选，辞曲新境再嵌一级子菜单选择 13 种歌词模式）；子菜单通过 `MenuFlyoutExtensions.ItemsSource` 绑定 ViewModel 生成，保留原有 `E71D` 图标（`MenuFlyoutSubItem.Icon`，Windows App SDK 1.5+ 可用）。
- `Extensions/MenuFlyoutExtensions.cs`（新）、`Model/MenuModel.cs`（新）：移植 music_player 的 MenuFlyout 绑定扩展；挂在 `MenuFlyout` 上按 Opening 重建，挂在 `MenuFlyoutSubItem` 上按 Loaded（菜单每次展开）重建，重建前执行 `PrepareCommand` 刷新模型，只重建宿主自身 Items，不影响同菜单静态条目；`MenuModel` 增加 GroupName / IsChecked（RadioMenuFlyoutItem）与 AutomationId。
- `ViewModel/SettingViewModel.TrayMenu.cs`（新）：`TrayEffectMenu` 模型树（效果名走 `EffectRegistry.GetCatalog`，歌词模式名走 `FoliaModeName_*` 资源键），`PrepareTrayEffectMenu` 展开前刷新选中态；`SelectEffect` / `SelectFoliaLyricMode` 命令复用 `VisualEffect`、`FoliaLyricMode` 属性写 `AppSettings` 并持久化，选择歌词模式同时进入辞曲新境。
- `Control/NotifyIconControl.xaml.cs`：移除效果菜单相关的命令与勾选同步代码，恢复仅处理壁纸 / 解锁状态。
- `Strings/zh-CN`、`Strings/en-us`：新增 13 个无属性后缀的 `FoliaModeName_*` 资源键（供代码取词，`GetString` 不能用属性后缀键），两份资源已静态核对匹配；效果名复用 `EffectRegistry` 既有键。
- `doc/verification/wallpaper-tray.ps1`：`Cycle` 动作适配新结构——展开"切换效果"子菜单后点击 `SwitchEffect_sonic-topography` 并按 Esc 收起（单选项不再自动关闭菜单）；脚本改动未经实机验证，需按验证范围由用户实跑确认。

## 2026-10-21 HDR 白点上限与设置控件宽度统一

- `View/SettingWindow.xaml`、`Model/AppSettings.cs`：HDR 白点亮度上限由 500 提高到 1000 nit（滑杆与运行时钳制同步调整，存量配置 ≤500 不受影响）；白点与峰值的联动规则不变。
- `View/SettingWindow.xaml`：全部设置页的 ComboBox / TextBox / NumberBox 宽度统一为 220（原 160/180/230/280/130 混用），仅影响布局。
- `doc/verification/HdrProbe/Program.cs`：补 1000 nit 钳制断言；`HdrProbe.csproj` 补入 `Services/Lyrics/LyricsContent.cs`（`SettingsJsonContext` 引用的类型此前缺失，探针独立构建已修复）；`README.md`：白点范围同步为 80–1000 nit。

## 2026-10-21 设置页子标题分区

- `View/SettingWindow.xaml`：辞曲新境页参照关于页样式拆分为"舞台 / 歌词模式专属设置 / 动态背景专属设置 / 歌词字体 / 歌词来源"五个 TextBlock 子标题分区；烟岚、凝彩、绘光、商籁、镜台、时计及实时动感归入歌词模式分区，潜流 / 图像背景归入动态背景分区，绑定与持久化不变。
- `View/SettingWindow.xaml`：通用页新增"效果 / 画质与渲染 / 音频 / 外观 / 高级"子标题（调试覆盖层与重置归入高级分组），极光之环页新增"旋转与封面 / 频谱 / 文字"，音域回响页新增"主题与地形"。
- `Strings/zh-CN`、`Strings/en-us`：同步新增 14 个子标题资源键，两份资源已静态核对匹配。

## 2026-10-20 倾斜与商籁首次进入提速

- `FoliaTilt`、`FoliaTextAtlas`、`FoliaScenePreparation`：先按正常字体度量规划倾斜片段，仅准备实际绘制的斜体字形；窗口、缩放、字体及歌词变化时重新检查并补齐，沿用既有字形租约和 GPU 批次预算。
- `FoliaSonnetCameraSamples`、`FoliaSourcePlanner`、原版布局适配：商籁镜头数值采样改为直接 C# 回调，保留每镜头 241 个样本、五点焦点平滑、原插值及呼吸轨迹。
- 验证：NativeAOT 离屏同曲 960×540 的首次进入延迟，倾斜约 433→156 ms、商籁约 530→125 ms；126 组镜头向量输出逐字一致，斜体度量、尺寸／缩放切换及取消释放回归通过，实机响应由用户验收。

## 2026-10-20 辞曲新境切换与切歌延迟

- `FoliaScenePreparation`、`FoliaSceneUpload`：取消场景固定 40 ms 等待，资源已就绪的步骤直接完成；封面、模式纹理与字形并行上传，仍在既有帧屏障后交接和释放。
- `FoliaCadenzaSearch`、`FoliaSourcePlanner`、原版布局适配：心境碰撞搜索改为直接 C# 数值回调；商籁仅计算选中镜头并去除中间 JSON 往返，布局结果缓存上限由 8 MiB 调整为 16 MiB，避免时计网格挤出其他模式。
- `FoliaPlaybackService`、`MediaInfoService`、`FoliaGpuEffect.Preparation`：刷新媒体时钟后立即查询歌词，取消固定 120 ms 等待，先发布歌词再写缓存；新歌标题和封面可在歌词查询结束前显示，重复候选不重启上传。

## 2026-10-20 辞曲新境效果行为对齐

- `FoliaLineTiming`、`FoliaLineHandoff`、歌词布局：区分当前演唱行与场景锚点，补齐短句提示、整行进出场、下一句预告和时计间奏／尾奏锚点。
- `FoliaSong`、`FoliaGlowWords`：按原版文本重复规则标记副歌，复用语义／标点排版，补齐逐字辉光、副歌扩散圈及环抱交错起伏。
- `FoliaChatMotion`、`FoliaCadenza`：补齐清唱消息弹簧位移与心境音量驱动漂移。
- `FoliaDiorama`：补齐当前字与唱后残影、辉光、连续曲面传播波及粒子尺寸／亮度响应；音频沿用现有频谱。
- `FoliaSonnetTextDecor`、原版几何生成边界：补齐文字固定几何和四种开放框装饰；`FoliaTempera` 补齐段落三类转场及独立后处理参数。
- `FoliaBackgroundGeometry`、`FoliaFume`：通用背景暂停保持漂移与旋转位置、按频段缩放；烟岚几何背景默认关闭，与原版一致。
- 设置模型、映射、ViewModel、双语资源、设置页：新增背景滤镜、镜台、凝彩及绘光参数，全部收入默认折叠分组；仅通知实际变化的绑定属性。新增字段缺省采用 Folia 默认值，保留既有 JSON 字段名。
- 兼容性与验证：烟岚几何背景缺省关闭，同样作用于未包含新字段的存量配置；Release NativeAOT 发布、12 模式合成数据离屏回读、40 组原版时序向量及源生成序列化往返通过。实机交互、HDR 与运动观感由用户验收。

## 2026-10-20 镜台与时计设置分组

- `SettingWindow.xaml`、双语资源：镜台与时计的专属强度子项分别收入默认折叠的设置分组，组内标题省略重复模式名。
- `AGENTS.md`：明确后续效果／模式专属子项统一使用默认折叠的 `SettingsExpander`。

## 2026-10-20 辞曲新境设置分组与背景命名

- `SettingWindow.xaml`：商籁的七个开关和推镜裂光强度收进默认折叠的“商籁设置”分组。
- `Strings/zh-CN`、`Strings/en-us`：`common` 背景显示名改为“通用 / Common”，移除封面滤镜卡片的 Nomand 描述，分组内标题去除重复模式前缀；持久化值保持不变。

## 2026-10-20 商籁几何、转场与实时动感

- `FoliaSonnet`、`FoliaSonnetGraphics`、`External/Folia/sonnet-graphics.js`：接入原版 100 种主几何、8 种 HUD、8 种固定几何和 6 种漂浮装饰布局，保留逐笔展开、固定层反向旋转、装饰视差与入场；后台准备原生路径，逐帧复用。
- `FoliaGpuEffect.Sonnet`、`Sonnet.hlsl`：商籁使用独立透明场景进行镜头与段落转场，窗口画框与底部译文独立叠加；新增文字引导线和可选胶片／镜头后处理。
- `FoliaRealtimeMotion`、`FoliaDiorama`、`FoliaPendolo`：使用现有频谱瞬态驱动商籁推镜裂光、镜台涟漪与当前词跳动、时计震动与亮起；暂停、跳转和场景切换清空瞬态状态，不引入整曲模型分析。
- `AppSettings`、`SaveSetting`、`DataJsonService`、`SettingViewModel.Folia`、设置页与双语资源：增加商籁分层／转场开关、后处理开关、实时动感总开关和三个模式的独立强度；实时动感和后处理默认关闭，缺失字段沿用该默认值。

## 2026-10-18 许可证切换为 AGPL-3.0 与 README 同步

- `LICENSE.txt`：由 MIT 替换为 GNU AGPL-3.0（辞曲新境移植自 chthollyphile/folia-major，同许可证）；此后分发或通过网络提供修改版须按 AGPL-3.0 提供对应完整源码。
- `README.md`、`README.en.md`：许可证标识改为 AGPL-3.0；特性说明同步辞曲新境（13 种歌词模式 / 5 种动态背景 / 5 种封面滤镜）、歌词来源与 GPU 字形、着色器管理；致谢表新增 folia-major、Paper Shaders、Lyricify-Lyrics-Helper、msdfgen、Jint / Acornima / Earcut，并把 music_player 更正为 OriginalSound（original-sound-hq-player）仓库链接。

## 2026-10-18 全屏边缘缝隙修复

- `MainWindow.xaml.cs`：进入全屏时清零可视化容器外边距并关闭标题栏扩展，退出时恢复原布局，消除四周留白与顶部保留区。
- `MainWindow.Wallpaper.cs`：壁纸切换复用全屏入口，在退出全屏后保存小组件布局，避免往返切换或壁纸挂载失败后恢复错误边距。

## 2026-10-18 印象封面比例、清晰度与切歌连续播放

- `FoliaMonet`：宽窗口的封面、标题和艺术家整体宽度缩至左半区的一半，并在左半区居中；歌词继续使用右半区，紧凑布局保持原有上下结构。
- `FoliaPlaybackService`：封面解码最长边上限由 512 提高到 1536 像素，小图不放大，避免高清 SMTC 封面先缩小再在高 DPI 下被放大。
- `FoliaGpuEffect`：新场景准备期间保留上一首的独立播放时钟，播放中的歌词与动画继续推进，暂停状态保持暂停；场景就绪后整组切换到新曲及其当前时钟。

## 2026-10-18 GPU 字形生成与跨歌曲增量图集

- `FoliaGlyphOutline`、`GlyphGenerator`、`GlyphCorrection`：后台提取原始贝塞尔轮廓与着色信息，D3D12 计算距离场、边缘纠错和高斯阴影；设备不支持、初始化失败或复杂轮廓时保留后台 CPU 生成。
- `FoliaGlyphStore`、`FoliaGpuGlyphAtlas`：按字体、字重、斜体和字素复用分页图集，只生成缺失字形并上传其轮廓；CPU 回退仅上传缺失图块。扩容由 GPU 保留已有页，LRU 仅淘汰未引用字形，超过同时驻留上限时使用独立 CPU 图集。
- `FoliaScenePreparation`、`FoliaSceneUpload`、`FoliaGpuEffect`：准备和显示中的场景固定引用字形，提交完成后才交接场景与回收资源；取消中的已完成字形仍可复用。图集在效果实例生命周期内保留，不增加逐帧 I/O。
- `ShaderCatalog`、`GpuPipelineCache`：正式预编译新增计算入口，计算管线缓存随源码、资源契约及驱动标识失效。

## 2026-10-18 切歌场景交接与左右布局

- `FoliaPlaybackService`、`FoliaSong`、`FoliaGpuEffect`：区分歌词查询中与查询结束；新曲文字和纹理准备完成前保留上一完整场景及其歌词位置，完成后整组替换，避免背景空档和歌曲信息闪现；无歌词、失败和空会话仍可正常结束等待。
- `FoliaMonet`：宽窗口按中线等分封面信息与歌词区域，封面依左列宽度和剩余高度缩放，不再固定为 380 DIP。
- `FoliaPendolo`：歌词环、渐变及机械部件统一平移，当前句从窗口中线开始，可用宽度同步限制在右半区；坐标保持 DIP。
- `FoliaGlyphShadow`：阴影卷积改为按像素 SIMD 并行，边界与不支持硬件加速的环境保留标量路径；逐字节一致性验证后沿用已有字形缓存。

## 2026-10-18 切歌等待、封面更新与印象歌词

- `FoliaPlaybackService`、`FoliaScenePreparation`：封面与歌词独立解析，同曲后到的封面不再被去重丢弃，切换效果复用已有封面；封面更新不取消相同文本的字形准备。
- `FoliaTextAtlas`、`FoliaGpuEffect`：字形生成使用最多四个后台工作单元，仅倾斜模式准备斜体；完整歌词准备期间保留已就绪的歌曲信息，避免长时间只有背景。
- `FoliaMonet`：印象模式改为宽窗封面/信息与歌词分栏、紧凑窗顶部封面；删除 MONET 标牌和装饰竖线，按字素拆分超长歌词并显示翻译。参考播放器 FlowWave 保留速度的临界阻尼滚动，真逐字歌词使用轻字浮、长音节缩放与辉光，逐行歌词整句高亮。
- `SettingViewModel.Folia`、`FontChoice`、`SettingWindow`、双语资源：系统字体改为带字体预览的下拉列表；缓存目录增加文件夹选择按钮；补齐全部歌词与动态背景选项的中文显示，持久化标识不变。
- `LyricsDiskCache`：未打包运行时默认目录回退到用户本地应用数据，预览使用自身目录，避免路径读取异常打断整页设置绑定。

## 2026-10-18 OriginalSound 只读歌词与独立网络缓存

- `MediaInfoService`、`Services/Lyrics`：根据 SMTC 来源 ID 识别 OriginalSound，以标题、艺术家和专辑匹配歌词，遵循播放器的文件/数据库优先级和本地格式顺序，兼容新旧歌词表、翻译开关与歌曲偏移；重复候选不猜测。
- `ReadOnlyLyricsDatabase`：使用禁止可写打开、删除和 WAL 共享内存访问的 SQLite VFS；不调用播放器服务、不迁移或写回数据库和配置，锁定/不兼容时回退，WAL 数据库不接入。
- `FoliaPlaybackService`、`FoliaSong`：支持 KRC/QRC/LRC/TTML，按 QQ 逐字、网易云逐行、QQ 逐行顺序回退；请求合并、取消、无结果短期去重、服务熔断与手动重试保持独立。
- 设置模型、`DataJsonService`、`SettingViewModel.Lyrics`、`SettingWindow`、双语资源：关于页可开关网络歌词缓存及配置目录，以标题/艺术家/专辑标识独立 JSON 缓存，只保存成功的网络结果，默认开启且不修改播放器目录。

## 2026-10-17 切歌峰值与资源释放

- `FoliaPixelBuffer`、`FoliaTextAtlas`、`FoliaScenePreparation`：大图集像素改为显式租约持有的原生缓冲，构造失败、取消、替换和退出均释放；大块像素回收移出渲染提交帧。
- `FoliaSceneUpload`、`FoliaGpuEffect`：使用最多 4 MiB 的复用上传缓冲，按帧限时复制 CPU 数据并分块录制 GPU 上传，候选纹理完成后才替换活动场景；时域历史在实际提交帧重置，取消上传等待既有帧屏障。
- `FoliaSourcePlanner`：最多 16 条 / 8 MiB 的不可变布局结果缓存，重复切模式、切效果时避免再次产生解释器临时对象；不复用可变解释器。
- `External/Folia/native-layout.js`：Cadenza 碰撞搜索按需计算候选，去除每次尝试的数组和结果对象；12 组布局输出与原算法逐字一致。
- `FoliaGpuEffect`、`FoliaPlaybackService`、`MediaInfoService`、`App`：释放后清除歌曲和布局引用，服务停止清除歌曲 / SMTC 快照并阻止迟到回调回写；退出时清理 CPU 缓存，保存设置失败也继续停止渲染。

## 2026-10-17 SMTC 切歌后台准备

- `FoliaScenePreparation`、`FoliaTextAtlas`、`FoliaSourcePlanner`、各模式规划器：字形图集、歌词布局和封面取色移到可取消的后台任务，合并连续的歌曲信息更新；仅封面变化时复用图集和布局。
- `FoliaGpuEffect.Preparation`、`FoliaGpuEffect`：准备期间继续绘制背景，完成后在渲染线程安全提交并重置时域历史；快速切歌丢弃过时结果，退出等待后台准备结束。

## 2026-10-17 着色器管理、时域稳定性与 CPU 帧开销

- `Build/ShaderPrecompiler`、`ShaderAssets.targets`、`ShaderCompiler`：构建 / 发布预编译全部内置 HLSL，程序目录的校验缓存按完整源码、入口、目标及编译选项失效；损坏或缺失时回退编译，目录不可写时继续使用内存结果。
- `GpuPipelineCache`、`GpuDeviceLease`：共享设备上的管线复用，并缓存驱动管线；显卡标识、驱动、系统、着色器及管线版本参与键值，不兼容的驱动缓存自动重建，在最后一个设备租约释放时清理内存管线。
- `SettingViewModel.Shaders`、`SettingWindow`、双语资源：通用设置增加清理并重建命令、进度与失败状态；后台编译，渲染工作线程在安全边界重建资源，退出等待后台维护结束。
- `FoliaGlyphCache`、`FoliaTextAtlas`、`Native/FoliaText`：按实际字体轮廓缓存 MTSDF / 高斯字形瓦片，减少切歌重复生成；CPU 内存缓存有容量限制，磁盘产物位于程序目录。
- `FoliaSourcePlanner`：预解析并复用同一份内置布局脚本，每次规划使用独立解释器，避免切换模式重复解析源码和跨歌曲全局状态污染。
- `Stage.hlsl`、`FoliaShaderLibrary`、`Sora.hlsl`：修正 jitter 方向，在几何 / 背景栅格化时采样；响应掩码区分内容变化和静态边缘的覆盖变化，避免全画面持续拒绝历史；限制字形与辉光采样到本字的纹理范围，消除邻字串扰竖条。
- `FoliaGpuEffect`、`FoliaLumiereGeometry.Decor`：实例布局在预分配的 CPU 缓冲完成后连续上传，避免反复读取写合并上传堆；DPI 缩放移入 GPU，跳过没有飞行的字形轨迹采样。
- `GpuRenderer`、双语资源：覆盖层 CPU 工作时间扣除显式 GPU 等待及 Present，三项分开显示，关闭覆盖层时不启用额外计时。

## 2026-10-17 Folia 字形清晰度与视觉对齐

- `FoliaTextAtlas`、`FoliaDistanceField`、`Native/FoliaText`、`Stage.hlsl`：由字体贝塞尔轮廓生成半精度 MTSDF，以实际屏幕导数恢复字形边缘，修正固定低分辨率覆盖贴图放大模糊及逐字填充裁切范围。
- `FoliaLumiere*`、`FoliaBloom`：使用原版逐歌曲镜头 / 光位种子、窗口槽位、连续运镜、字形飞行 / 径迹 / 追光 / 星点、回声、浮尘、星雨、开场点亮及十字爆闪；图形和文字分别接入原版多级柔光，运行时复用数值状态与 GPU 资源。
- `FoliaGlyphShadow`、`FoliaTextAtlas`：辉光使用冷路径高斯覆盖，避免距离场光晕抹糊文字；缓存斜体轮廓，上传后释放距离场 CPU 像素，布局缓存仅保留图集身份。
- `FoliaFume`、`FoliaTilt`：补齐 Fume 种子背景 / 频带响应 / 整行辉光和打印章时窗，修正 Tilt 斜体轮廓、行高、逐字错落与唱后余辉。
- `FoliaCadenza`：布局改由原版规划器生成，使用预分配的片段动画状态，修正文字焦点高度与活动词缩放。
- `FoliaMonetDrift`、`FoliaBackgroundGeometry`、`Stage.hlsl`：修正 Monet 固定背景画布的双重裁切、原版漂移和模糊半径，以及通用背景的运动缓动、十字形和实心圆。
- `FoliaGlowWords`、`FoliaPartita`：Classic / 云阶采用渲染线程独占的逐词状态动画；云阶使用原版语义分句规划，避免暂停时随 SMTC 刷新重新计时。
- `FoliaLyricLayout.Score`、`FoliaLyricLayout.Chat`、`FoliaTextAtlas`：修正 Monet 响应式海报 / 封面 / 歌词栏布局、Cappella 气泡边距与时间戳，标题和时间戳保留原版固定字重。
- `FoliaDiorama`、`Stage.hlsl`：镜台字形使用四角透视插值，移植原版相机阻尼 / 阅读回正，修正三维偏航方向、文字基线与邻行雾化。
- `FoliaSonnet`、`FoliaTempera`、`Print.hlsl`：补齐商籁红青色散的 Screen 混合与默认辉光、凝彩默认的透镜 / 颗粒 / 暗角 GPU 链路。
- `FoliaLatent`、`FoliaCoverSampling`、Paper / Sora 着色器：修正 Latent 封面六色取色与独立暂停时钟、Paper 默认坐标 / 点阵枚举 / 噪声通道，以及 Sora 的 GPU 星点哈希。
- `Rendering/FoliaTextAssets.targets`：正式构建和发布自动构建 / 携带原生字形辅助库，保留 msdfgen 固定版本来源与许可。

## 2026-10-17 Folia 原生交换链歌词与动态背景

- `Effects/Folia`、`EffectRegistry`：新增 `folia` GPU 效果，提供 13 种歌词模式、5 种内置背景和 Nomand 的 5 种图像处理；字形图集只在歌曲 / 字体变化时生成，逐帧由 D3D12 着色器绘制。
- `External/Folia`：迁入原版 Paper / Lumiere 着色器、绘光 100 套灯光配方与表情资源；原版商籁、凝彩、镜台、Pendolo、Fume、Tilt 的纯布局规划在冷路径编译成原生数组，保留来源及许可。
- `Services/FoliaPlaybackService.cs`、`External/Lyricify.Lyrics.Helper`：按 SMTC 歌名、歌手和时长匹配 QQ 歌词，优先 QRC、回退 LRC；处理逐字时间、译文、封面、迟到请求、重试与关闭取消。
- `Rendering`、`Canvas/CanvasPanel.xaml.cs`：新效果共享 HDR、抗锯齿、DLSS 预设和渲染比例；补齐 DPI 布局比例与歌曲 / 模式 / 字体切换后的时域历史重置。
- `AppSettings`、`SaveSetting`、`DataJsonService`、`SettingViewModel.Folia.cs`、`SettingWindow.xaml`、两份资源：新增独立 Folia 设置页，保持 MVVM 和源生成持久化。

## 2026-10-17 通用 GPU 画质、抗锯齿计时与壁纸快捷按钮

- `Model/GpuQualitySettings.cs`、`AppSettings.cs`、`Service/DataJsonService.cs`：将渲染比例、抗锯齿与 DLSS 预设独立为通用 GPU 配置；保留原 JSON 字段名与旧版比例迁移，默认值不变。
- `Effects/EffectDescriptor.cs`、`EffectRegistry`、`Canvas/CanvasPanel.xaml.cs`：GPU 宿主统一读取画质配置；新效果仅注册工厂及可选细节参数，时域算法仍须实现深度 / 运动矢量契约。
- `View/SettingWindow.xaml`、`ViewModel/SettingViewModel.cs`、两份 `Resources.resw`：画质选项移至通用页，分别补充说明与当前状态；音域回响音频响应强度上限由 250 提高到 400。
- `Rendering/GpuGraphics.Timing.cs`、`RenderDebugStatistics.cs`、`ViewModel/RenderDebugViewModel.cs`：覆盖层新增每 250 ms 采样的 GPU 抗锯齿 / 重建耗时，只读取已完成 fence，不增加同步等待；FXAA 明示包含输出编码，关闭覆盖层后停止采样。
- `MainWindow.xaml`、`Control/NotifyIconControl`、`SettingViewModel.cs`：最大化旁新增壁纸按钮，与托盘共用 ViewModel 命令及设置状态；附本地化工具提示和无障碍名称。
- `doc/verification/HdrProbe`：覆盖通用配置继承、旧配置迁移、计时切换 / 资源生命周期、双队列和失败回退、分配与离屏耗时；实屏 UI、壁纸交互及覆盖层合成开销由用户验收。

## 2026-09-29 主窗口默认尺寸放大

- `MainWindow.xaml.cs`：启动默认窗口尺寸由 512×512 改为 1024×1024（`AppWindow.Resize` 单位为物理像素，显示缩放非 100% 时视觉尺寸仍按比例缩小）。

## 2026-09-29 设置页新增重置所有设置

- `View/SettingWindow.xaml`、`SettingWindow.xaml.cs`：通用页底部新增"重置所有设置"卡片，点击弹出 ContentDialog 确认（默认焦点在取消）后执行重置。
- `ViewModel/SettingViewModel.cs`：新增 `ResetSettingsCommand`；壁纸模式开启时先经 `SetWallpaperMode(false)` 正规退出，再重置、按默认值补发效果切换与窗口主题/材质。
- `Service/DataJsonService.cs`：加载映射提取为 `ApplySettings` 供启动加载与重置复用；新增 `ResetSettingAsync` 以 `SaveSetting` 默认值写入运行时并落盘。
- `Strings/zh-CN`、`Strings/en-us`：同步新增卡片、按钮与对话框资源键。

## 2026-09-29 修复 DLSS L/M 原生比例流水线闪烁

- `Rendering/TemporalReconstruction.cs`、`GpuGraphics.Pipeline.cs`：DLSS 路径先提交下一帧场景，再等待前次后处理完成后调用 SDK；修复重叠录制/执行造成的图像异常，保留场景与 SR 的 GPU 重叠，不更改比例或预设。
- `Rendering/GpuGraphics.cs`：明确 SDK 失败时还需排空已经先行提交的场景，再重建资源。
- `doc/verification/HdrProbe/`：增加 4K、J/K/L/M、99/100%、奇偶帧的无中途回读对照和 DLSS 场景重叠/失败回退检查；修正 CPU 误用 ComputeSharp 向量运算的断言，固定对照场景随机种子。复现与验证见 `doc/verification/reconstruction.md`。

## 2026-09-29 音域回响渲染与 SR 流水线解耦

- `Rendering/GpuGraphics.Pipeline.cs`、`GpuGraphics.cs`：音域回响启用 SR 时使用独立场景队列与 SR/合成队列，两套帧资源轮转；通过 GPU fence 传递依赖，CPU 仅在复用忙碌帧槽时等待，最多两帧在途。
- `Effects/Sonic/SonicGpuEffect.cs`、`SonicTopographyEffect.cs`、`Rendering/IGpuVisualizerEffect.cs`：预分配每帧场景、深度、运动矢量、响应遮罩、高度场和上传缓冲，保留有序的模拟与时域历史；仅音域回响实现缓冲契约，未接入 FG。
- `Rendering/GpuRenderer.cs`：暂停确认前排空 GPU；即使暂停后立即恢复，也完成原暂停屏障。缩放、模式切换和 SDK 失败回退在释放旧资源前等待所有在途帧。
- `doc/verification/HdrProbe/`：新增阻塞 SR 队列、忙碌帧槽保护、连续历史对照及在途故障回退探针；NativeAOT 和离屏验证结果见 `doc/verification/reconstruction.md`，实屏延迟与画质由用户验收。

## 2026-09-29 刷新率预设精简

- `Model/FrameRateSettings.cs`：预设列表移除 288/320/480，新增 30，`Normalize` 上限同步收紧到 240；现有 60 默认值与 0（无限帧率）保持不变。

## 2026-09-29 壁纸在普通窗口最大化时自动暂停

- `Helper/WallpaperOcclusionDetector.cs`：同屏最大化窗口按显示器工作区判断遮挡，修复任务栏区域未覆盖导致壁纸持续渲染；保留全屏、透明/隐藏窗口和副屏排除规则，轮询类名改用栈缓冲。
- `doc/verification/WallpaperOcclusionProbe/`：补充无窗口几何回归及最大化/最小化/还原的实机验收场景，验证范围见 `doc/verification/wallpaper-occlusion.md`。

## 2026-09-29 启动后台预热与音域回响缩放防闪烁

- `App.xaml.cs`、`Rendering/GpuShaderWarmup.cs`、`GpuDeviceLease.cs`、`ShaderCompiler.cs`：启动后低优先级离屏预热音域回响及可用 AA/SR，覆盖 DLSS J/K/L/M；缓存 HLSL 字节码，复用设备直到渲染器接手，退出异步取消并等待收尾，无新增音频采集。
- `Rendering/GpuRenderer.cs`、`GpuGraphics.cs`：预热期间用空间路径保持渲染，结束后应用当前 SR 选择；窗口尺寸稳定 180 ms 后合并重建，移除 resize 的纯黑 Present，尺寸与 SR 配置一并更新。
- `Rendering/GpuPanel.cs`：拖动时缩放已有交换链画面，新尺寸首帧后在同一 UI 回调提交绑定与逆 DPI 变换；媒体卡片仍使用逻辑坐标。
- `Effects/EffectDescriptor.cs`、`doc/verification/HdrProbe/`：独立注册描述类型供真实工作线程离屏回归复用；验证预热并发、取消退出、缩放事件合并、GPU 回读和稳定帧分配。主工程及探针 NativeAOT 发布通过，Arc 140T 覆盖 XeSS/FSR，实机拖动/DPI/画质与 RTX 上 DLSS 由用户验收，详见 `doc/verification/reconstruction.md`。

## 2026-09-28 解锁 D3D12 呈现并添加调试覆盖层

- `Rendering/GpuGraphics.Presentation.cs`、`GpuGraphics.cs`：参考 ComputeSharpDemo，为交换链和 Present 配对启用支持的 `ALLOW_TEARING`，显式设置两帧呈现队列深度，resize 保留标志；渲染完成 fence 移至 Present 前，仍等待 GPU 完成后复用单份资源，兼容路径保留合成呈现。
- `Model/`、`Service/DataJsonService.cs`、`ViewModel/SettingViewModel.cs`、`View/SettingWindow.xaml`、`Strings/`：新增默认关闭的“调试覆盖层”开关，完整持久化及双语资源。
- `Rendering/RenderDebugStatistics.cs`、`ViewModel/RenderDebugViewModel.cs`、`Canvas/CanvasPanel.xaml*`、`Rendering/GpuPanel.cs`、`GpuRenderer.cs`：覆盖层分开显示渲染/提交 FPS、丢弃提交、CPU 帧/Present/GPU 等待耗时、输入输出尺寸、AA/preset、HDR 与呈现方式；Win2D 显示 Draw 统计。UI 每 500 ms 格式化，关闭、暂停和退出停止采样及定时器。
- `doc/verification/HdrProbe/`：离屏验证交换链标志、队列深度、兼容路径、resize、GPU 生命周期、统计与 AOT JSON；主工程 NativeAOT 发布通过，实屏帧率及覆盖层交互由用户验收，详见 `doc/verification/gpu-quality-aa.md`。

## 2026-09-28 移除画质预设并默认启用 FXAA

- `View/SettingWindow.xaml`、`ViewModel/SettingViewModel.cs`、`Model/SonicQualitySettings.cs`、`Strings/`：移除画质卡片、预设下拉框及无用的预设映射和双语资源，保留渲染比例、抗锯齿、网格及 DLSS 模型独立调节。
- `Model/SaveSetting.cs`、`Model/SonicQualitySettings.cs`：新配置和缺失字段默认 100% 渲染比例、FXAA；已有显式保存的比例和抗锯齿选择不覆盖。同步配置回归检查。

## 2026-09-28 修复 SR 低渲染比例被错误回退

- `Native/Reconstruction/Reconstruction.cpp`：修复上一轮把 SDK 推荐/动态分辨率范围当作固定输入硬限制的问题；DLSS 按实际输入尺寸创建，XeSS 直接提交指定尺寸，恢复 50% 以下及极低比例执行。
- `Rendering/GpuGraphics.cs`、`doc/verification/HdrProbe/`：抽出明确输入尺寸的资源创建边界，新增 49%/40%/34%/33%/1%、精确三分之一与 16×9 输入的真实 SR 回读回归，断言不能以 FXAA 回退代替成功；详细证据见 `doc/verification/reconstruction.md`。

## 2026-09-28 统一渲染比例、DLSS preset 与刷新率档位

- `View/SettingWindow.xaml`、`ViewModel/SettingViewModel.cs`、`Strings/`：移除独立重建质量，所有 AA/SR 共用 1%–100% 整数滑块；新增 DLSS J/K/L/M 选择，默认 K；刷新率改为 60/72/80/120/144/160/240/288/320/480 Hz 和无限帧率下拉框。
- `Model/`、`Service/DataJsonService.cs`：新配置统一持久化渲染比例和 DLSS preset；保留旧 JSON 字段，将旧 SR 质量一次性迁移为近似比例，保留旧的非标准刷新率。
- `Native/Reconstruction/Reconstruction.cpp`、`Rendering/TemporalReconstruction.cs`、`GpuGraphics.cs`：SDK 接受宿主指定的输入尺寸，查询 XeSS/DLSS 支持范围并遵循 DLSS 动态分辨率创建契约；不支持的尺寸暂退 FXAA，比例恢复后重试。
- `Rendering/GpuRenderer.cs`、`GpuFramePacer.cs`、`Canvas/CanvasPanel.xaml.cs`：移除 120 Hz 上限，无限档跳过应用定时限速；滑块停止变化 150 ms 后重建 GPU 资源。保留单份资源复用所需的 GPU 同步。
- `doc/verification/HdrProbe/`：扩展 NativeAOT 配置迁移、帧定时、比例/模型切换、GPU 回读与分阶段耗时验证；详细结果见 `doc/verification/reconstruction.md`，实屏帧率、功耗和画质由用户验收。

## 2026-09-28 抗锯齿下拉框名称简化

- `View/SettingWindow.xaml`：音域回响抗锯齿下拉框中 `XeSS-SR / XeSS AA` 简化为 `XeSS`、`DLSS / DLAA` 简化为 `DLSS`，不再区分超分与抗锯齿模式。

## 2026-09-28 SMAA 与 XeSS / FSR / DLSS 时域重建

- `Rendering/SmaaPass.cs`、`External/SMAA/`：接入上游 SMAA 1x 三通道与查找表，保留 FXAA 和关闭选项；SDR/HDR 共用亮度映射与最终编码出口。
- `Rendering/TemporalReconstruction.cs`、`Native/Reconstruction/`、`External/Upscalers/`：新增 NativeAOT 兼容的 XeSS-SR、FSR 3.1、DLSS/DLAA 适配，固定 SDK 提交与校验和；不含插帧，初始化/执行失败回退 FXAA。
- `Effects/Sonic/`、`Rendering/Gpu*`：提供深度、相机和地形运动矢量、响应掩码及历史重置；粒子在时域重建后以输出分辨率叠加。
- `Model/`、`Service/DataJsonService.cs`、`ViewModel/SettingViewModel.cs`、`View/SettingWindow.xaml`、`Strings/`：新增原生 AA、质量、均衡、性能重建模式和硬件可用状态；同步持久化、双语资源及第三方署名，旧配置与画质预设默认值不变。
- `Audio/SpectrumAnalyzer.cs`、`AGENTS.md`、`doc/verification/HdrProbe/`：增加显式无音频采集的探针入口，固定仅离屏验证约定；离屏 D3D12 调试层、运动矢量/斜边/输出回读与 NativeAOT 探针通过。本机无 RTX，DLSS 仅完成编译和不可用回退验证，发布者仍需完成 SDK 发布要求；详见 `doc/verification/reconstruction.md`。

## 2026-09-28 GPU 宿主抽取、音域回响画质与抗锯齿

- `Rendering/Gpu*`、`Rendering/IGpuVisualizerEffect.cs`、`Effects/IVisualizerEffect.cs`、`Canvas/CanvasPanel.xaml.cs`：提取独立 GPU 宿主与效果协议；注册信息决定宿主、创建工厂及媒体覆盖层，保留 Win2D 的极光之环和两个持久化效果 ID。
- `Effects/Sonic/SonicGpuEffect.cs`、`SonicTerrainSource.cs`：地形改用实例化柱体光栅化与深度缓冲，直接写入 FP16 场景，移除生产路径的全屏 DDA、FP32 地形中间图及复制；粒子资源归音域回响所有。
- `Effects/Sonic/Shaders/HeightFieldShader.cs`、`SonicTopographyEffect.cs`：音频提升曲线、涟漪时间衰减移至逐帧计算；闲置波为零时跳过对应噪声计算。
- `Model/`、`Service/DataJsonService.cs`、`ViewModel/SettingViewModel.cs`、`View/SettingWindow.xaml`、`Strings/`：新增性能、均衡、高和自定义画质，独立渲染比例及关闭/FXAA 设置；预设以一个设置快照生效并持久化。旧配置保持 100% 渲染比例、原网格与关闭抗锯齿。
- `Rendering/ColorOutputPipelines.cs`、`External/FXAA/`：共享 SDR/HDR10 输出；引入带原始许可的 FXAA 3.11，在亮度映射后处理边缘，PQ/SDR 编码及抖动仍在最终输出阶段；XAML 媒体层不降采样。
- `Rendering/GpuFramePacer.cs`、`GpuRenderer.cs`：高精度可唤醒帧定时，避免 120 Hz 等待逐帧向整毫秒取整；未成功呈现的帧不计入诊断帧数。
- `doc/verification/HdrProbe/`：扩展配置、第二 GPU 效果、输出回读及性能探针。NativeAOT 发布与首轮探针已通过；按用户要求停止后续验证，实屏 1440p / 120 FPS、完整 UI 联动和 HDR 观感尚待用户验收，详见 `doc/verification/gpu-quality-aa.md`。

## 2026-09-27 音域回响 HDR 与双渲染宿主

- `Rendering/`、`Effects/Sonic/`：音域回响迁移到 ComputeSharp / D3D12，浮点场景统一合成粒子后输出 SDR 或 HDR10；检测窗口所在显示器并在 HDR 不可用时回退 SDR。
- `Canvas/CanvasPanel.xaml.cs`、`Effects/AuroraRingEffect.cs`：极光之环保留 Win2D / SDR；切换等待在途帧完成，暂停非活动宿主及媒体刷新，退出异步释放 GPU 后再释放音频服务。
- `Model/`、`Service/DataJsonService.cs`、`ViewModel/SettingViewModel.cs`、`View/SettingWindow.xaml`：新增 HDR 开关、白点亮度与最大亮度滑块及实际输出状态；默认关闭、200 / 1000 nit，旧配置自动使用默认值，效果 ID 不变。
- `Control/SonicMediaCard.xaml`、`ViewModel/SonicMediaViewModel.cs`：封面、标题和进度移至 XAML SDR 图层，解码串行处理并丢弃过期结果。
- `Strings/`：中文显示名称统一为“极光之环”“音域回响”，英文资源及 HDR 无障碍名称同步维护。
- `Manager/SettingManager.cs`：HDR 参数停止调整 500 ms 后保存；保存串行化并使用临时文件原子替换，退出保留同步落盘。
- `WinExSpectrumTest.csproj`：移除 ComputeSharp.D2D1，保留极光使用的 Win2D；无包发布同时复制资源索引及对应 XBF，排除探针构建产物的递归打包。
- `doc/verification/HdrProbe/`：GPU 回读、生命周期与 NativeAOT UI 回归；详细验证证据和设备范围见 `doc/verification/hdr.md`。
