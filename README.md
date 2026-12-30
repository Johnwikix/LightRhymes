[**English**](README.en.md) | **中文**

<div align="center">
  <img src="Assets/spectrumLogo.png" alt="LightRhymes 映律图标" width="160">

  <h1>LightRhymes 映律</h1>

  <p><strong>让每一次鼓点都看得见</strong></p>

  <h3>首款将原生 DXR 实时路径追踪、同步歌词与实时音频响应融入同一场景的 Windows 动态壁纸应用</h3>

  <p>
    基于 WinUI 3 / Win2D / D3D12 / ComputeSharp 的 Windows 音频可视化应用<br>
    WASAPI 环回 · 四种可视化效果 · 动态壁纸 · HDR10 · 多显示器壁纸
  </p>

  <p>
    <a href="https://github.com/Johnwikix/LightRhymes"><img src="https://img.shields.io/badge/GitHub-Johnwikix%2FLightRhymes-181717?logo=github" alt="GitHub"></a>
    <img src="https://img.shields.io/badge/C%23-WinUI_3-purple?logo=dotnet" alt="C# / WinUI 3">
    <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet" alt=".NET 11">
    <a href="LICENSE.txt"><img src="https://img.shields.io/badge/License-AGPL--3.0-blue" alt="AGPL-3.0 License"></a>
    <img src="https://img.shields.io/badge/Platform-Windows_10%2F11-0078D4?logo=windows" alt="Windows 10/11">
  </p>

  <img src="doc/pic/rayscape-cruise-night.jpg" width="100%" alt="光迹万象的海上邮轮在晴夜亮起舷窗，甲板屏显示同步歌词">
  <p><em>光迹万象 · 海上邮轮。窗格响应音乐，甲板屏显示同步歌词。</em></p>

</div>

---

## 目录

- [核心特性](#核心特性)
- [下载与安装](#下载与安装)
- [演示](#演示)
- [社区](#社区)
- [贡献与构建](#贡献与构建)
- [许可与致谢](#许可与致谢)

---

## 核心特性

### 四种可视化效果

- **极光之环（Aurora Ring，默认）**是基于 Win2D 的 SDR 频谱小组件。频谱采用 SMTC 专辑封面配色，节拍触发涟漪圆环，封面随低音缩放。
- **音域回响（Sonic Topography）** 的默认场景「律动山脊」在独立的 D3D12 + ComputeSharp 渲染线程中绘制起伏地形、节拍涟漪与流星粒子，支持 SDR 和 HDR10。
- **音域回响社区作品**可以重写整片地形、用粒子场景替换地面，或在任一场景上叠加效果。在「音域回响 → 社区插件」打开目录，复制一个完整的[示例文件夹](doc/SonicModeSamples/)，然后在「主场景」中切换场景，或在「效果层」中添加图层。已选作品会自动重载，请只安装来源可信的代码。详见[安装与创作指南](doc/SonicModeGuide.md)。
- **辞曲新境（Folia）**是基于 D3D12 的 GPU 歌词舞台，提供 18 种歌词模式、5 种动态背景和 5 种封面滤镜。支持封面配色与预设主题、关键词着色，以及舞台字体、缩放和字重设置。烟岚的几何背景和镜台的渐变跟唱默认开启。
- **文闪**是新窗口的默认歌词模式。歌词随歌声逐字出现，可开启黑白反相和动态遮幅。已有窗口保留原先选择。
- **叠印**让歌词沿弧面滚动、翻页或迎面展开。镜头跟着歌声移向重音，彩色字影向外扩散，句尾拉远展示整句。
- 辞曲新境仅显示当前歌词模式的专属设置。各窗口可独立选择音频响应档位和凝彩、商籁、叠印通用的镜头动效。新窗口默认开启商籁的胶片与镜头后处理、镜台的当前字漂移。
- **光迹万象（Rayscape）**是独立的硬件路径追踪效果。便利店街角、加油站停车场、九龙城寨酒吧、海上邮轮和夜班街口均可显示同步歌词，支持小组件和多显示器壁纸模式。

### 动态壁纸与 Wallpaper Engine 创意工坊

在 **设置 → 动态壁纸** 中选择本机视频，或展开 **Wallpaper Engine 创意工坊**，按标题或工坊 ID 查找已下载的项目。点击 **切换到壁纸** 即可放到桌面。默认等比铺满，开启 **播放设置 → 显示完整画面** 可保留整个画面。

- 打开此页时自动读取 Steam 库，查找 `steamapps/workshop/content/431960` 及 Wallpaper Engine 的 `projects/myprojects`、`backup` 和 `defaultprojects`。新增订阅后可重新扫描。其他位置可直接选择 `project.json`。
- **Video** 使用 Windows 解码器静音循环播放原文件。播放列表会预取下一轮视频，减少首尾切换的停顿。衔接效果也受原文件首尾画面、编码和本机解码器影响。
- **Scene（实验性）** 由映律用 C# 独立读取资源，用 D3D12 绘制。支持二维图层和部分三维场景，包括透视相机、镜头路径、相机抖动、刚性模型、光照与反射。模型、图片和粒子精灵可根据材质的深度设置相互遮挡。
- **动态阴影** 支持部分刚性模型。光源和模型都要开启投影，接收方的材质需开启光照和阴影接收。聚光灯、平行光和点光源共用最多 6 个阴影贴图面。半透明投影只估算距光源最近的四层透光率，密集重叠时阴影可能偏浅。
- **画布与取景** 部分作品可按首张图片的原始图层尺寸自动确定画布。透明区域默认透出作品底色，显示完整画面时画布外保留黑边。部分跟随相机的光斑会随遮挡缩小、变暗。
- **场景内视频** 若兼容场景只有一层全画幅内嵌 MP4，映律会静音循环播放。多层场景可将部分包内 H.264 视频作为静音图片纹理，参与变换和特效。解码跟不上时会暂时保留上一帧。
- **播放场景声音** 默认关闭。加载含可识别独立音轨的 Scene 后，展开 **播放设置**，调低音量再打开开关即可试听。音量范围为 0–100%，默认 100%。调至 0% 或关闭开关会停止输出。每个窗口分别记住开关和音量，切换作品后沿用，应用场景预设不会改变这两项设置。
- **音轨兼容性** 支持部分 WAV、FLAC、Ogg 和 MP3，取决于本机解码器。可按作品设置单次、循环或随机播放，部分作品还会通过动画或脚本改变音量。声音按立体声混合，暂不模拟空间距离。视频本身仍静音。
- **图片与材质** 支持多级父子变换、倾斜、部分模板克隆和二维骨骼动画，包括部分密集关键帧与逐骨骼透明度。可同时读取两套符合要求的流式动画图集。部分合成层会先把子图和粒子画到透明画布，再整体应用遮罩和特效。
- **画面效果** 包括水波、树叶摆动、光束、闪光、脉冲及部分透视、点阵和 CRT 效果。部分遮罩能读取同一帧中较早绘制的背景。精细点阵旋转时可能出现边缘差异。部分自定义材质可在原图和克隆上使用。泛光按作品的普通或 HDR 设置处理，亮度与光晕范围可能和原作不同。作品启用 HDR 泛光不会切换显示器的 HDR 模式。
- **粒子** 支持部分精灵、拖尾、绳索（`Rope`）和带状拖尾（`RopeTrail`），包括透视投影、面向屏幕、固定朝向、直立朝向和世界空间运动。子发射器支持部分静态、跟随、出生和消亡配置。脚本可分别调整发射量与模拟速度。大小和颜色等参数的更改只影响新生粒子。部分发射器、涡旋与湍流可随频谱变化，响应幅度为近似值。每个场景每帧最多绘制 4,096 个粒子实例，同时绘制精灵和拖尾会占用两个名额。部分长寿命星点可额外保留位置，进入视野后再绘制。缺少噪声、云纹或粒子贴图时，会尝试从本机 Wallpaper Engine 安装目录只读加载对应资源。
- **折射** 部分精灵和拖尾材质可从已绘制的画面取样。每个场景最多支持 8 个折射发射器，与图片背景混合共用额度。绳索仍按图层顺序叠加。
- **作品参数** 可调整场景公开的开关、滑块、颜色、选项和文本。每个窗口按作品保存设置，可恢复默认值。部分更改会重新加载场景。不会改写作品文件。
- **SceneScript** 在受限的独立进程中运行项目脚本，简单表达式也可在本地求值。支持部分跨层控制、相机切换、灯光与材质参数、视频纹理播放控制、向量和矩阵运算、属性补间动画及时间轴事件。脚本可按 ID 查找图层、枚举直接子层和控制指针命中。支持部分拖动和精灵点击脚本。初始暂停的受支持属性动画从首个关键帧取值，补间动画可响应完成或取消事件。脚本存储仅在本次会话内有效。脚本不能直接访问文件或网络。隔离进程不可用时，保留可用的本地表达式和保存值。
- **文字** 支持部分时钟、日期、动态字号、限宽换行和省略。映律在隔离进程中读取可用的项目字体与内置字体，无需安装。脚本新建的文字可沿用已加载的项目字体。缺字时尝试使用系统字体，复杂文字和双向排版可能有差异。静态标签最多 1,024 个 UTF-16 码元，脚本文字每项最多 256 个。部分文字可叠加分色、模糊、投影、染色、鱼眼和 VHS 效果。
- **媒体与隐私** 活动场景按需读取本机媒体信息。启用作品的音乐播放器等选项后，部分场景可在画面中显示系统媒体会话（SMTC）的当前或上一张封面。脚本可收到播放状态、曲名、艺术家、专辑名、进度和封面配色，无法取得封面像素。
- **频谱与指针** 材质和脚本可按需使用 16、32 或 64 段立体声频谱。映律根据自身分析器的峰值估算频谱，音频条的位置、幅度和起落速度可能与原作不同。场景声音开关只控制输出。脚本可读取渲染区内的指针位置，坐标只在本机处理，不保存或上传。只有解锁的小组件接收鼠标左键事件。
- **材质效果** 支持部分频谱条、示波器、点阵、镜头光晕和跟随指针的透视效果。
- **资源分配** 映律会自动尝试保留更多合成层和特效。扩展预算要求渲染和输出各不超过 8,294,400 像素（4K），显卡有至少 8 GiB 专用显存，且并行能力和可用显存达标。尝试补回图层还需足够的系统内存。每张显卡同时只允许一个窗口使用扩展预算，其他窗口沿用基础预算。
- **兼容范围** 嵌套项目、完整三维骨骼动画、体积光和部分脚本接口尚未支持。每个场景的贴图上限仍为 192 MiB。资源不足时可能改用底图、减少粒子或深度采样、略过部分特效或图层。
- **如何判断加载结果** 图库扫描只读项目清单。“部分加载”表示检测到兼容性限制，仍可能正常显示。“已加载”只确认读取成功。更新项目后可再次点击重试。
- **验证范围** 本机 146 个 Scene 中，145 个在三档分辨率下取得离屏画面，另一个走静音单视频解码。测试显卡逐项加载时，5 个项目通过扩展预算补回 6 层。最终仍有 2 个项目各缺 1 层。三档合计有 15 个项目在绘制时出现近似、回退或省略。
- **动态测试** 39 个项目实际运行了隔离脚本，8 个使用本地求值。另用合成指针检查完整场景中的点击、悬停和特效切换。
- **测试条件** 使用项目字体和合成输入，音轨另用内存输出检查。其他显卡和多窗口下的结果可能不同。与原版的画面一致性、实际听感和显示器上的 HDR 效果仍待核对。详见[兼容性与验收说明](doc/design/wallpaper-scene-compatibility.md)。
- 图库只列出 Video 和 Scene，不运行网页或应用项目。预览图仅用作缩略图。无需启动 Wallpaper Engine。每个窗口单独记住视频或 `project.json` 的路径。导出预设时会提示包含本机路径，资源文件需自行保留。移动文件或取消订阅后需要重新选择。

### 光迹万象的硬件路径追踪

- **社区场景**支持用 Blender 制作独立布景。在「光迹万象 → 社区场景」打开目录，复制整个[星轨观测站场景包](doc/RayscapeSceneSamples/community.lightrhymes.observatory/)，再从场景列表选择它。作者可安装[导出插件](Build/RayscapeBlender/rayscape_export.py)，从[可编辑工程](doc/RayscapeSceneSamples/Observatory.blend)或空白场景开始。参见 [Blender 教程](doc/RayscapeBlender.md)与[格式和脚本接口](doc/RayscapeSceneGuide.md)。
- **硬件要求**为 DXR Tier 1.0 与 Shader Model 6.3。支持 DXR 1.1 和 Shader Model 6.5 的设备可使用内联射线查询。设置页显示硬件能力与实际运行的降噪和重建状态。
- 在**光迹万象 → 场景**或托盘里手选**夜班街口**。悬空歌词逐词浮起，重音以对比色点亮，路面浅水映出笔画和店灯。轻轨桥侧显示 19 段频谱、分组峰值和总电平。开启**缓慢运镜**可从行人视角看夜宵铺、换电柜与临停货车。
- **按歌曲自动选择**沿用原来的四套布景。五套布景均已重建，补充店铺陈设、车辆、灯具和远景；街区有车辆、发光招牌、雨地积水和玻璃反射。邮轮带波浪驱动的船体运动、甲板歌词屏，两舷客舱窗格随频谱逐格点亮，船首浪花随波面起伏。雨丝、檐滴、飞溅和雪花会被场景灯光与车辆前灯照亮。资源规格见 [布景资产说明](External/Folia/Machi/README.md)。
- **时段与天气**支持跟随设备时钟、四分钟昼夜循环、固定时段，以及晴、雨、雪、雾。太阳和月亮轨迹按设备日期计算。在「通用 → 高级」开启「使用精准地理位置」后，动态时段可用 Windows 坐标。开关默认关闭，关闭或定位不可用时，使用北纬 30° 和系统标准时区的中央经线。坐标仅在内存中使用。
- **降噪**默认自动选择，按 DLSS Ray Reconstruction、NRD REBLUR、NRD RELAX 的顺序尝试。也可以单独选择这三种降噪器或关闭降噪。旧配置中手动选择的 NRD 对应 RELAX。
- **SHaRC 辐射缓存**默认开启，可独立关闭。支持的显卡在多次反弹时复用间接光照，缓存额外占用约 40 MiB 显存。
- **独立画质**默认开启，渲染比例为 **67%**。抗锯齿在 NRD 或无降噪路径下按 GPU 能力自动选择 DLSS、FSR 3.1 或 XeSS，超分不可用时回退 FXAA。已保存的选项继续生效。
- **帧生成**在光迹万象中提供实验性 DLSS 帧生成，默认关闭，首选倍率 **2×–6×**（默认 2×），需要 RTX 40 系或更新显卡，倍率超出设备支持时自动降低。开启后通用设置的刷新率作为插帧后的目标；暂停、壁纸模式和调整窗口尺寸时不生成帧。调试覆盖层分别显示真实帧与生成帧速率。
- **镜头与采样**提供 28–105 mm 焦距（默认 55 mm，按 35 mm 全画幅对角线视角换算，横竖屏与任意窗口比例保持一致）、**镜头选择**（电影机位 / 经典机位，切换时重置时域历史）、**模糊程度** 0–200%（默认 100%，关闭景深后保留数值）、1–16 SPP（默认 1）和 1–32 次最大反弹（默认 4），色散、景深和泛光可单独开关。加载场景时直接呈现首张 DXR 渲染帧，耗时较长时显示等待提示；竖屏和窄画幅下会按机位收拢招牌、歌词屏与频谱屏的取景，保持居中完整。

### 歌词匹配与 GPU 字形

- 「通用 → 歌词来源」支持关闭在线匹配、切换译文和选择来源，也可导入文本歌词并按 0.1 秒校正当前歌曲。手动选择和时间偏移按窗口保存，清理缓存会保留这些选择。「通用」中的**自动分离歌词翻译**默认开启，按系统语言从手动导入或选择的歌词、播放器本地文件和数据库歌词中分离混排的原文与译文；自动在线结果与缓存保持原样。

- 根据 SMTC 的歌曲信息匹配歌词。播放来源为 Sincerus 溯音时，优先按其设置只读获取歌词，再按允许的来源查找 LightRhymes 映律缓存和网络。在线来源依次为 QQ 音乐逐字、酷狗逐字、网易云音乐逐行和 LRCLIB。支持 KRC、QRC、LRC、TTML，以及译文和播放器配置的时间偏移。
- 「通用 → 歌词来源」可重新匹配，就绪后卡片下方显示 Sincerus 溯音、LightRhymes 映律缓存或在线匹配。网络歌词缓存默认开启，只保存成功结果，缓存目录在各窗口的「通用 → 歌词缓存」中设置。
- 极光之环和音域回响可显示底部同步字幕。字幕字体与 12–48 px 字号在「通用」中独立设置，辞曲新境的舞台字体另有 50–200% 缩放和 100–900 字重。
- GPU 字形采用带边缘纠错和高斯阴影的半精度 MTSDF，跨歌曲复用图集，必要时在后台回退 CPU 生成。辞曲新境在后台用 C# 准备歌曲的排版和动画，场景就绪后整组切换。

### 抗锯齿与时域重建

- D3D12 效果共用 **1–100% 渲染比例**和全局画质设置。抗锯齿可选关闭、FXAA 3.11、SMAA 1x、XeSS、FSR 3.1 或 DLSS，DLSS 可选择 J / K / L / M 模型。超分初始化失败时可回退 FXAA，并保留保存的选择。
- 公共输出流水线负责 SDR / HDR10 亮度映射、PQ / sRGB 编码与抖动。光迹万象将路径追踪场景的降噪和重建接到这条输出流水线。
- 构建时预编译内置 HLSL。「通用 → 着色器管理」可清除并重建缓存，渲染线程在安全边界重新加载。

### HDR10 输出与硬件探测

- 白点和峰值亮度范围均为 80–4000 nit。应用按窗口所在显示器探测 HDR 能力，必要时回退 SDR。
- 用户意图（开关）与实际输出状态（HdrStatus）分离，设置页可直接看到当前显示器在 HDR10 / SDR / Unavailable / Failed 之间的实际状态。

### 多窗口、壁纸和托盘

- 从托盘的「设置」进入「窗口管理」，可以新建、重命名、显示、隐藏和关闭可视化窗口，也可为每个窗口选择显示器、切换小组件与壁纸或调整锁定。这些窗口各自保存效果、画质、位置与外观。
- 壁纸绘制在目标显示器的桌面图标下方，每台显示器同时使用一个壁纸窗口。显示器断开时回退小组件，重新连上后可恢复壁纸。同屏最大化或全屏窗口完整覆盖壁纸时自动暂停渲染。
- 从托盘的窗口菜单切换效果、进入或退出壁纸模式，也可以锁定或解锁小组件。锁定后，鼠标点击会穿透窗口。

### 设置与诊断

- 初次打开可选择场景和联网歌词偏好。托盘可暂停或恢复全部窗口，也可切换节能模式。
- 从托盘或设置侧栏打开「全局快捷键」。总开关默认关闭。启用后，按住 **Ctrl+Alt+Shift** 再按 **P** 暂停或恢复全部窗口，**W** 切换壁纸，**E** 切换节能模式，**S** 打开设置，**← / →** 切换到上一个或下一个效果。壁纸和效果切换作用于最近操作的窗口。可单独改键、清空或一键恢复默认组合。
- 鼠标移到窗口顶部可显示按钮。按 **Ctrl+,** 打开设置，**Ctrl+←/→** 切换效果，**L** 锁定，**F** 切换全屏，**Esc** 退出全屏。可从托盘解除锁定或退出壁纸。
- 「通用 → 场景预设」可收藏、导入导出或将当前效果应用到其他窗口。「窗口管理 → 更多」可复制所选窗口或将上次移除的窗口恢复为小组件。
- 「关于」提供[官网](https://johnwikix.github.io/sincerus-lightrhymes/lightrhymes)、[使用指南](https://johnwikix.github.io/sincerus-lightrhymes/guide/lightrhymes)、[常见问题](https://johnwikix.github.io/sincerus-lightrhymes/faq/lightrhymes)和商店许可刷新。尚未取得完整许可时可在此购买支持开发。

- 从设置侧栏选择窗口，在窗口名称右侧搜索设置。切换分类时整页过渡，回到长列表可从上次的位置继续调整。界面支持简体中文、英语、西班牙语、法语、德语、俄语、巴西葡萄牙语和日语。
- 通用页集中配置 HDR、渲染比例、抗锯齿、垂直同步、歌词来源、字幕和精准定位。刷新率默认 60，预设最高 240，也可取消应用帧率上限。
- 调试覆盖层显示真实帧与生成帧速率、总提交速率、交换链等待、CPU 和 GPU 时间、硬件占用、功耗、温度、显存、渲染尺寸及实际重建模式。硬件遥测支持 NVIDIA（NVML）、AMD（ADLX）和 Intel（IGCL），CPU 封装功耗读取 Windows 能耗接口（EMI），不可用时回退 PDH 能耗计数器。

---

## 下载与安装

<div align="center">

| Microsoft Store (推荐) | 手动安装 |
| :---: | :---: |
| <a href="https://apps.microsoft.com/detail/9PL2DSHJ79W7"><picture><source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/zh-cn%20dark.svg"><img src="https://get.microsoft.com/images/zh-cn%20light.svg" width="200" alt="从 Microsoft Store 获取 LightRhymes 映律"></picture></a><br>[LightRhymes 映律 · Microsoft Store](https://apps.microsoft.com/detail/9PL2DSHJ79W7) | **从源码构建 Release NativeAOT**：见下方 [贡献与构建](#贡献与构建) |

商店版本以 MSIX 分发，由 Microsoft Store 提供更新。项目清单声明最低版本为 Windows 10 1809（10.0.17763.0），仅 x64。光迹万象另有 DXR 硬件要求。

</div>

### 定价与支持

**LightRhymes 映律的获取方式即将调整：Microsoft Store 页面将加入付费选项。**

- **免费试用不设期限。** 试用不是限时活动，可以长期使用，不会到期失效。
- **试用版与付费版完全一致。** 功能、画质、HDR 与壁纸能力、更新节奏都相同，不含水印、时长限制、功能裁剪或画质降级。
- **付费仅表示支持作者。** 商店收费只用于支持这个项目的持续开发和维护，不代表解锁额外内容。想支持就付费，想正常使用就选试用，两者体验相同。
- **从源码构建不受影响。** 依 AGPL-3.0 自行构建的版本不涉及商店定价。

<div align="center">

**[变更记录](doc/Changelog.md) · [设计与验证](doc/design/) · [许可证](LICENSE.txt)**

</div>

---

## 演示

新窗口默认以 720×720 小组件打开，尺寸按目标显示器工作区调整。可在窗口管理或托盘的窗口菜单中切换壁纸模式。

以下为 OBS 实录的完整 1920×1080 静帧。HDR 画面已转换为 SDR 供网页查看。

### 光迹万象 · DXR 路径追踪

#### 海上邮轮

![晴天日落下的邮轮、起伏的海面和甲板歌词屏](doc/pic/rayscape-cruise.jpg)

#### 便利店街角

![便利店场景中的雨水、路面倒影、发光灯箱与同步歌词](doc/pic/rayscape-convenience-store.jpg)

#### 加油站停车场

![黄昏下的加油站、车辆、湿润路面与灯牌](doc/pic/rayscape-gas-station.jpg)

#### 九龙城寨酒吧

![九龙城寨酒吧的霓虹街道与场景歌词](doc/pic/rayscape-kowloon-bar.jpg)

### 辞曲新境 · 歌词舞台

#### 镜台

![镜台模式中的逐字渐变歌词与浮动几何体](doc/pic/folia-diorama.jpg)

#### 烟岚

![烟岚模式中的几何背景与漂移歌词](doc/pic/folia-fume.jpg)

#### 商籁

![商籁模式中的发光字形、圆形舞台与动态标线](doc/pic/folia-sonnet.jpg)

#### 雾笺

![雾笺模式中透过雾面显现的手写歌词](doc/pic/folia-nebbia.jpg)

#### 钟摆

![钟摆模式中的圆盘、轨迹线与歌词](doc/pic/folia-pendolo.jpg)

#### 花火

![花火模式中的胶片边框、歌词和绽放光迹](doc/pic/folia-hanabi.jpg)

### 实时频谱与窗口管理

#### 音域回响

![音域回响的紫色地形和音频驱动的亮色起伏](doc/pic/sonic-topography.jpg)

#### 极光之环

![极光之环的圆形频谱、专辑封面和同步字幕](doc/pic/aurora-ring.jpg)

#### 窗口管理

![当前的窗口管理页，显示两个可视化窗口及小组件与壁纸模式切换](doc/pic/window-management.jpg)

---

## 社区

社区插件统一放在「文档」下的 `LightRhymes\Plugins`。将每个作品的完整文件夹放到对应子目录，也可以从相应效果的设置页直接打开该目录。

| 子目录 | 作品类型 | 开发指南 |
| --- | --- | --- |
| `FoliaModes` | 辞曲新境歌词模式 | [模式接口与示例](doc/FoliaModePluginGuide.md) |
| `SonicModes` | 音域回响主场景与效果层 | [HLSL 与脚本接口](doc/SonicModeGuide.md) · [五个独立示例](doc/SonicModeSamples/) |
| `RayscapeScenes` | 光迹万象 DXR 场景 | [Blender 教程](doc/RayscapeBlender.md) · [场景格式](doc/RayscapeSceneGuide.md) |

项目默认采用静态检查、构建和离屏探针验证。实机显示、交互、音频设备和壁纸验收由用户自行完成。[验证约定](AGENTS.md) · [验证记录](doc/verification/README.md)

提交 Issue 或反馈：

- 仓库：[Johnwikix/LightRhymes](https://github.com/Johnwikix/LightRhymes)
- 镜像（[设置页](View/WindowSettingsPage.xaml) 中提供）：[Gitee](https://gitee.com/people_1/win-ex-spectrum-test)

---

## 贡献与构建

### 开发环境

- Windows 10 1809 (10.0.17763.0) 及以上，**x64 only**
- .NET 11 SDK，项目目标为 `net11.0-windows10.0.26100.0`
- Visual Studio 2026 + Windows App SDK / C++ 工作负载（构建原生桥时需要 VS 2026 C++ x64 工具集 v145 和 Windows SDK）
- PowerShell 7

### Debug 构建

```powershell
dotnet build WinExSpectrumTest.csproj -c Debug -r win-x64 -p:Platform=x64 -p:WindowsPackageType=None -p:PublishAot=false
```

### Release NativeAOT 发布

```powershell
dotnet publish WinExSpectrumTest.csproj -c Release -r win-x64 -p:Platform=x64 `
    -o .\bin\publish\win-x64 `
    -p:PublishAot=true -p:PublishTrimmed=true -p:PublishReadyToRun=false `
    -p:WindowsPackageType=None -p:AppxPackage=false `
    -p:GenerateAppxPackageOnBuild=false -p:EnableMsixTooling=false `
    -p:AppxPackageSigningEnabled=false
```

上述命令发布供直接运行的自包含版本，入口为 `bin/publish/win-x64/Spectrum.exe`。构建会携带原生重建桥、厂商 SDK 运行库与许可、msdfgen 字形辅助库，以及 `ShaderCache/` 下的预编译着色器。

- 复用已构建桥：`-p:SkipReconstructionNativeBuild=true`
- 只构建空间 AA 版本：`-p:EnableVendorReconstruction=false`（先用干净输出目录）

### 校验厂商 SDK 与构建原生桥

```powershell
./External/Upscalers/Restore.ps1 -VerifyOnly
./Native/Reconstruction/Build.ps1
```

`-VerifyOnly` 校验仓库中 SDK 文件的 SHA-256。需要补齐缺失文件时，运行不带参数的 `Restore.ps1`，脚本按固定的官方提交恢复。

### 仓库约定（详见 `AGENTS.md`）

- 修改渲染线程、音频管线、设置体系或本地化后必须重跑对应离屏探针或 Release NativeAOT 发布。
- 任何功能改动在 `doc/Changelog.md` 顶部追加一条记录。
- 默认代码质量与审查标准见 `AGENTS.md` 末尾。

### 离屏探针（独立项目，从主工程排除）

```
doc/verification/
├─ AudioProbe.csproj            # NativeAOT WASAPI 采样率回退与采集节奏验证
├─ AuroraProbe/                 # 极光之环频谱镜像 / 接缝差验证
├─ AuroraRenderProbe/           # 极光之环封面 / 文字过渡实绘制
├─ HdrProbe/                    # HDR / SR / 空间与时域 AA / Folia 歌词离屏回归
├─ WallpaperOcclusionProbe/     # 全屏 / 最大化遮挡几何回归
└─ desktop.ps1, ui-test.ps1,
   wallpaper-*.ps1              # 桌面 / 状态 / 壁纸 / 托盘回归脚本
```

详情见 [`doc/verification/README.md`](doc/verification/README.md) 与 [`doc/design/gpu-effects-quality-aa.md`](doc/design/gpu-effects-quality-aa.md)。

---

## 许可与致谢

本项目采用 **[GNU AGPL-3.0 许可证](LICENSE.txt)**。辞曲新境的歌词模式、动态背景、分镜与配色算法改编自 [folia-major](https://github.com/chthollyphile/folia-major)。其中文闪（Wenflash）另改编自 [Zilux2](https://github.com/KaFuuChino2006/Zilux2)：设置默认值、封面配色、强调词与共享美术按 MIT 使用（许可见 `External/Folia/Zilux2-LICENSE.txt`），字面布局、时序、相机与装饰实现改编自其 AGPL-3.0 前端源码。切歌、换字体、改视口时，应用在后台用 C# 生成规划，D3D12 按帧读取规划并运行 HLSL。分发或通过网络提供修改版时，须按 AGPL-3.0 提供对应的完整源码。

花火目录、雾笺图标、文闪美术与町景资源的生成入口，以及历史逐像素对照所需的基线，见[资源来源说明](External/Folia/NOTICE.md)。

### 引用与灵感

上游原版脚本保存在源码仓库供同步和回归比对。Spectrum 实现了各模式的 D3D12 渲染器、MTSDF 字形管线、HDR 输出、SMTC 与歌词适配，以及光迹万象的 DXR 后端和 NRD / DLSS Ray Reconstruction 集成。陆地场景沿用上游町景的取景点、招牌和天气参数，布景扩建与海上邮轮资源记录在 [布景资产说明](External/Folia/Machi/README.md)。

| 项目 | 用途 |
| --- | --- |
| [BetterLyrics](https://github.com/jayfunc/BetterLyrics) | 早期的 SMTC 文本与封面读取灵感 |
| [Sincerus 溯音](https://github.com/Johnwikix/original-sound-hq-player) | 自定义标题栏、锁定态穿透、自适应歌词文字色、`AnimatedTextBlock` 文字切换动画、桌面壁纸宿主和只读歌词库适配 |
| [folia-major](https://github.com/chthollyphile/folia-major) | 辞曲新境的歌词模式、动态背景、分镜、配色和美术资源（GNU AGPL-3.0） |
| [Zilux2](https://github.com/KaFuuChino2006/Zilux2) | 文闪（Wenflash）的设置默认值、封面配色、强调词与共享美术（MIT）；字面布局、时序、哈希、相机、装饰和遮罩实现改编自其 `lumiere-folia` 前端（AGPL-3.0） |
| [Paper Shaders](https://github.com/paper-design/shaders) | Paper 动态背景 GLSL 来源（随 folia-major 分发，Apache-2.0） |
| [Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) | 歌词解析、逐字时间与 QQ / 网易云搜索（Apache-2.0） |
| [msdfgen](https://github.com/Chlumsky/msdfgen) | 字形 MTSDF 距离场生成（MIT） |
| [Earcut](https://github.com/mapbox/earcut) | 凝彩和商籁的 C# 多边形三角化实现（ISC） |
| [ComputeSharp](https://github.com/Sergio0694/ComputeSharp) | D3D12 计算着色器集成 |
| [Intel XeSS](https://github.com/intel/xess) / [AMD FidelityFX SDK](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK) / [NVIDIA NGX DLSS](https://github.com/NVIDIA/DLSS) | 时域重建：XeSS、FSR 3.1、DLSS / DLAA，DLSS 可选 J / K / L / M preset |
| [SMAA 1x](https://github.com/iryoku/smaa) | 空间抗锯齿 |
| [FXAA 3.11](https://download.nvidia.com/developer/tools/SDK/10.5/FXAA_WhitePaper.pdf) | 亮度映射后处理边缘 |

`External/` 下的厂商 SDK 与第三方资源保留各自原始许可证；`Licenses/` 目录存放随发布产物分发的许可文本，来源与许可说明同步维护在 [`External/Folia/NOTICE.md`](External/Folia/NOTICE.md)。`External/Upscalers/README.md` 列出 XeSS / FSR / DLSS 的固定上游 commit 与 SHA-256；发布者须按各 SDK 许可完成商标 / 署名 / 终端许可 / 商业发布通知等要求，仓库本身不代为提交这些申请。

---

<div align="center">

<sub>本项目以 GNU AGPL-3.0 许可证开源。所有第三方资源归各自所有者所有。</sub>
<br>
<sub>实机显示 / 交互测试由用户自行完成；构建与离屏验证见 `doc/verification/`。</sub>

</div>
