# UTAU（Classic）音源接入智能音高/实时音高/智能张力的可行性

结论：**能做到，但要分两层看。**

- **曲线生成、编辑、图层、预览、take 管理这些“编辑器能力”**：Classic/UTAU 音源全部可以做，且部分已经可用。
- **像 SV2 那样由“声库自己的生成模型”产生音高、音色、多 take 的 AI 能力**：任意 UTAU 声库开箱即用做不到；需要借用通用/DiffSinger 音高预测器，或为声库训练/附带模型。

代码依据与实现路径如下。

## 1. 现在 Classic/UTAU 已经能用上的

### 1.1 智能音高线（写 PITD）

- `SmartPitch` 只读写 PITD 曲线，只要求渲染器支持 PITD 描述符；非 DiffSinger 声库的 `IsExpressionAvailable` 恒为 true（[DiffSingerUtils.cs:58](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\DiffSinger\DiffSingerUtils.cs#L58-L84>)、[PitchEditSnapshot.cs:145](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PitchEditSnapshot.cs#L145-L147>)）。
- `ClassicRenderer`、`WorldlineRenderer`、`HeliosRenderer` 都支持 PITD（[ClassicRenderer.cs:17](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ClassicRenderer.cs#L17-L38>)、[WorldlineRenderer.cs:42](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\WorldlineRenderer.cs#L42-L59>)、[HeliosRenderer.cs:17](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\Helios\HeliosRenderer.cs#L17-L28>)）。
- PITD 在 `RenderPhrase` 中已被加到 `pitches`，无论后续是内置渲染器还是外部 UTAU resampler，音高数组都会带上 PITD（[RenderPhrase.cs:478](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Render\RenderPhrase.cs#L478-L487>)）。
- 因此“智能音高线”在当前 Classic 轨上**基本已经可用**（前提是工程有 PITD 描述符且渲染器支持），但它仍是通用解析包络，不是声库专属模型。

### 1.2 智能张力曲线（写 TENC）

- `SmartTension` 只写 TENC（[SmartTension.cs:119](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartTension.cs#L119-L157>)）；`ClassicRenderer` 的 supportedExp 与 Worldline/Helios 都包含 TENC。
- 真正消费 TENC 的是内置渲染器：Worldline 把 `phrase.tension` 送入 `SetCurves`（[WorldlineRenderer.cs:132](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\WorldlineRenderer.cs#L132-L139>)），Helios/Hifisampler 也实现了 TENC 的 Rd 张力变换。
- **但外部 resample.exe 路径不消费 TENC**：`ResamplerItem` 只在 `resampler is WorldlineResampler or HifisamplerResampler` 时才分配 tension/breathiness/voicing/gender 曲线（[ResamplerItem.cs:91](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ResamplerItem.cs#L91-L100>)）；在 CLASSIC 渲染器下用外部重采样器时，TENC 曲线会被忽略，而 `ClassicRenderer.SupportsExpression` 仍然返回支持，形成“界面可生成但听不到”的假支持（[ClassicRenderer.cs:42](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ClassicRenderer.cs#L42-L47>)）。

### 1.3 AI 重录（现有折中方案）

- `PerformanceRetake` 的 `Supports(...)` 只检查渲染器是否支持参数与 `IsExpressionAvailable`，非 DiffSinger 恒为 true，因此 Classic 轨也能走当前的“LLM 给标量 → SmartPitch/SmartTension 公式”路径（[PerformanceRetake.cs:183](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PerformanceRetake.cs#L183-L218>)）。
- 但这只是参数重录，不是声库模型生成 take；Classic 上同样没有多 take、没有声库风格，timbre 也只落在 TENC/BREC 数值上。

## 2. 还缺的关键能力

### 2.1 实时音高（Live）对 Classic 完全没接

- 服务只接受 DiffSinger 轨：`IsDiffSingerPart` 要求 `renderer.SingerType == USingerType.DiffSinger`（[RealTimePitchGenerationService.cs:187](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L187-L195>)）。
- Classic 三个渲染器全部声明 `SupportsRenderPitch=false`；`ClassicRenderer.LoadRenderedPitch` 直接返回 null（[ClassicRenderer.cs:42](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ClassicRenderer.cs#L42-L42>)、[ClassicRenderer.cs:147](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ClassicRenderer.cs#L147-L149>)）。
- 触发条件只有音符/音素编辑命令，不订阅曲线/表情参数/歌手切换/速度变化（[RealTimePitchGenerationService.cs:20](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L20-L30>)）；这对 Classic 同样不满足真正的“实时”。
- 界面也把该功能标注为“实时音高（DiffSinger）”。

### 2.2 没有“约束式智能音高控制”与 take 层

- Classic 上 PITD 只是 `pitches` 的加性偏移；PITO（音符 pitch points）、RPIT、Expression Graph 仍可能覆盖或旁路它（[PitchEditSnapshot.cs:129](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PitchEditSnapshot.cs#L129-L142>)）。
- 没有类似 SV2 Smart Pitch Controls 的“控制点/曲线是目标，生成曲线必须经过”的求解层，也没有持久化 take（生成即覆盖 PITD）。
- 现有 `LoadRenderedPitch` 会把模型结果写入 PITD（[NoteBatchEdits.cs:639](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\NoteBatchEdits.cs#L639-L664>)）；Classic 若只是把 `phrase.pitches` 采样出来写回 PITD，会形成“把已含 PITD 的最终音高再减基准写回 PITD”的反馈/自抵消问题。因此 Classic 的“实时预览显示”和“生成后写回”必须拆成两条路径，不能直接复用 DiffSinger 的写回逻辑。

### 2.3 声库条件化的 AI 音高/take 不能凭空获得

- Classic UTAU 声库只有采样、oto.ini 和可能的 `.frq`，没有 f0/timbre/vocoder 神经网络和 `dsconfig` 式 pitch predictor；想得到 SV2 V2 声库那种“这只声库自己会怎么唱”的 take，需要额外模型。
- 现有代码已经有一条可借用的路线：`DiffSingerPitchSource` 会从偏好设置里选择配置好的 DiffSinger 音高预测声库（[DiffSingerPitchSource.cs:9](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\DiffSinger\DiffSingerPitchSource.cs#L9-L48>)），`LoadPitchFromSourceSinger` / `LoadRenderedPitchFromSource` 支持用该声库给 Classic 音素重映射后生成音高（[NoteBatchEdits.cs:739](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\NoteBatchEdits.cs#L739-L745>)、[DiffSingerRenderer.cs:793](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\DiffSinger\DiffSingerRenderer.cs#L793-L802>)）。这是“能落地”的通用音高来源，但风格来自借用的 DiffSinger pitch 声库，不是 UTAU 声库本身。
- 如果一定要声库本体的 AI：只能给该 UTAU 声库附带/训练一个 pitch predictor（如 ONNX diffusion），或把经典声库升级成带 `dspitch` 的混合声库；无法对任意老声库即插即用。

## 3. 分阶段实现建议

### P0：让 UTAU 先获得完整编辑器体验（1–2 周量级，可落地）

1. **修正 TENC 能力检测**：让 `SupportsExpression(TENC)` 或 SmartTension 的入口同时检查 `track.RendererSettings.resampler` 类型；外部 resampler 路径不要显示“支持 TENC”，提示切换到内置 Worldline/Hifisampler/Helios（[ResamplerItem.cs:91](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ResamplerItem.cs#L91-L100>)）。
2. **Classic 实时预览显示**：新增独立的“只读最终音高曲线”接口，从 `RenderPhrase` 的音符基频、vibrato、pitch points、MOD+、PITD、ExpressionGraph 直接采样（不需要跑 resampler、不需要 ONNX），在拖动 PITD/TENC/参数时即时重画音高线。不要写回 PITD；写回只留给模型驱动路径。
3. **扩展实时服务触发范围**：把 `RealTimePitchGenerationService` 的触发命令扩大到 PITD/PITO/TENC/表情参数/歌手切换/速度变化；按可见音符数/小节数阈值做节流；对 Classic 的只读预览无需模型，延迟可以做到毫秒级。
4. **引入 take 层**：把“生成曲线”从 PITD 中分离出来（新曲线层/take 列表或 `RPIT`/masked curve 语义扩展），保存 seed/参数/遮罩；支持切换、删除、对比、按音符局部重录；最后把选中的 take 通过最高优先级合并到最终音高，再写 PITD 或渲染输入。

### P1：让 UTAU 具备“类 AI 重录”（中等改动，取决于可接受的音质）

5. **接入现有 DiffSinger pitch predictor 作为可选音高源**：把现有 `LoadPitchFromSourceSinger` 的手动路径接到 realtime/retake 服务；Classic 轨需要一个已配置的 `DiffSingerPitchSource`，由 `DiffSingerPhonemeMapper.ForPitch` 做音素重映射（代码已有），生成带重映射 phoneme 的 pitch take。预期：能生成较自然的音高曲线和局部 retake，但风格属于借用声库，不是 UTAU 声库本身。
6. **本地 seed 多 take**：对 SmartPitch 的 `color/weight/vibrato` 参数空间做更合理的分档（而不是仅变细节），并把 take 保存为可切换对象；可作为无模型时的降级方案。
7. **声库画像**：读取 Classic 声库的 `.frq`、采样 F0 统计、oto 时长、音域，给 SmartPitch/SmartTension 提供每个声库的 vibrato 周期、转音宽度、张力范围与响应校准；这不能等同于生成模型，但可明显改善“所有声库一个味”的问题。

### P2：真正的声库专属生成（高成本/长期）

8. **为经典声库附带/训练轻量 pitch predictor**：定义与 DiffSinger 类似的 `dspitch`/ONNX 接口，对 UTAU 声库离线训练或由作者提供；或者推动经典声库升级为带模型的新格式。这样 AI Retake/实时生成才能既属于当前声库，又保持本地、离线、多 take。
9. **统一引擎抽象**：把 `IRenderer` 拆成 `IGenerativePitchSource`（模型生成/预测）与 `IPitchRenderer`（经典/DS 渲染）；`SmartPitch` 的控制点和 take 层只依赖前者，UI 不区分 Classic/DiffSinger。

## 4. 最终判断

| 目标 | 能否做到 | 说明 |
|---|---|---|
| UTAU 用智能音高线（PITD） | **已经可以** | 需渲染器支持 PITD，公式与声库无关；不是声库专属 AI |
| UTAU 用智能张力曲线（TENC） | **可以用，但仅内置渲染器真实生效** | Worldline/Hifisampler/Helios 消费 TENC；外部 resample.exe 忽略，且当前 UI 会误报支持 |
| UTAU 实时音高曲线/实时预览 | **可以做到** | 只读显示可从现有 `RenderPhrase` 即时计算；目前服务只接 DiffSinger，需扩展订阅与只读路径 |
| UTAU 类 AI 多 take 重录 | **可以近似做到** | 可用通用 DiffSinger pitch predictor 或本地多 seed + take 层；不是 UTAU 声库本体的风格 |
| 任意老 UTAU 声库达到 SV2 V2 声库级声库专属 AI 音高/音色 take | **不能开箱即用** | 缺少 f0/timbre/vocoder 模型，必须给声库配模型或训练；这是数据/模型问题，不是编辑器代码问题 |

最划算的路线：先把 **Classic 只读实时音高预览 + TENC 能力探测修复 + take 层** 做完；再让用户可选接入 `DiffSingerPitchSource` 作为音高生成源。这样 UTAU 能获得完整的“智能曲线编辑体验”，同时清楚标注哪些是声库自带能力、哪些是借用模型。
