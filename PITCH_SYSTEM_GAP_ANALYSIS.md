# NEXTUTAU 音高/张力曲线系统与 Synthesizer V Studio 2 Pro 的差距分析

分析对象：`C:\NU\NEXTUTAU\NEXTUTAU`（26.1-Aurora-CanaryV4.x 分支）
对照对象：已脱壳的 Synthesizer V Studio 2 Pro 2.3.1（见 `C:\NU\NEXTUTAU\SV2\dumps\PITCH_TENSION_MAP.md` 与 SV2 官方 2.x 手册）

## 1. 一句话结论

NEXTUTAU 的“智能音高线/智能张力曲线/实时音高/AI 重录”已经具备完整的产品外壳，但内核不是 SV2 那种“声库模型生成 + 智能音高控制约束 + 多 take”的系统：

- “智能音高线”与“智能张力曲线”是**与声库无关的解析式包络生成器**，只写 PITD/TENC 偏移，不读取声库模型、音素、歌词、Vocal Mode 或演唱风格。
- “实时音高”只是 **DiffSinger 声库的 `dspitch` ONNX 预测器在音符编辑后的自动重算**，不是拖动任意参数/控制点时的连续 Live Preview，且覆盖范围仅 DiffSinger。
- “AI 重录”是**外部 LLM 给出少量标量参数，再由本地解析式生成器落地**，不是声库模型生成的演唱 take；没有多 take 存储、切换与比较。
- 底层仍是 OpenUtau 风格的多套并行音高表示（note pitch bends/vibrato、PITD、PITO、Expression Graph 的 RPIT 等），缺少 SV2 那种“生成音高曲线 + 智能音高控制目标 + Pitch Deviation 叠加”的统一分层与优先级。

## 2. 逐项差距

### 2.1 是否依赖声库

| 能力 | SV2 | NEXTUTAU |
|---|---|---|
| 智能音高线/智能音高控制 | Smart Pitch Controls 依赖 Version 2 声库；V1 声库不响应控制点，Rigid 仅 V2；AI Retake 在 V1 上也能用但结果与 V2 不同（官方手册） | **不依赖声库模型**。仅要求当前渲染器支持 PITD、且表情描述符存在；生成公式只看音符时间/音高/颤音状态 |
| 智能张力曲线 | 基础参数，跨声库可用；由引擎渲染 | 只写 TENC；要求渲染器支持 TENC 且 `DiffSingerUtils.IsExpressionAvailable` 通过（DiffSinger 需 `useTensionEmbed`），Classic/Worldline/Hifisampler 等才实现实际张力变换 |
| 实时音高 | 连续重渲染，随参数/控制点拖动更新，真实音高来自当前声库渲染模型 | 仅 DiffSinger 且声库有 `dspitch/dsconfig.yaml` 的 pitch predictor；其他声库无实时生成 |
| AI 重录 | 声库模型直接生成 pitch/timing/timbre/pronunciation takes，本地推理 | 依赖 Agent 选定的大语言模型 + 本地 SmartPitch/SmartTension/DiffSinger 曲线；不调用声库 take 采样 |

代码依据：
- `SmartPitchSettings`/`SmartPitch.Job.DrawNote` 只使用音符起止、tone、时轴、`vibrato`、`Extend`、`StandardBend` 等快照字段，完全不接触 Singer/Renderer 的音高模型（[SmartPitch.cs:12](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartPitch.cs#L12-L23>)、[SmartPitch.cs:262](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartPitch.cs#L262-L328>)）。
- `SmartTension.Draw` 只用 tone、音程、时长、包络参数，不读取音素/声库/模型（[SmartTension.cs:119](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartTension.cs#L119-L157>)）。
- 实时服务硬编码 `IsDiffSingerPart`，且只处理 `USingerType.DiffSinger`（[RealTimePitchGenerationService.cs:187](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L187-L195>)）；界面文案也明确写“实时音高（DiffSinger）”（[Strings.Lunai.zh-CN.axaml:165](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau\Strings\Lunai\Strings.Lunai.zh-CN.axaml#L165-L166>)）。
- 能力门控见 [PitchEditSnapshot.cs:145](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PitchEditSnapshot.cs#L145-L147>)、[DiffSingerUtils.cs:58](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\DiffSinger\DiffSingerUtils.cs#L58-L84>)、[ClassicRenderer.cs:42](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Classic\ClassicRenderer.cs#L42-L47>)。

### 2.2 生成模型与表现力

SV2 的音高由声库专属 DNNI 模型生成；已脱壳代码中可见 `f0.dnni/timbre.dnni/vocoder.dnni`、`f0_diffusion_temperature`、`f0_guidance`、`f0_style_guidance`、`f0_ornamentation_guidance`、`f0_vibrato_guidance_multiplier`、`f0_control_input_weight`、`f0_enable_spread_seed` 等扩散式生成配置；且官方手册明确生成音高随声库、Pitch Mode、Vocal Modes、Expression Pad、AI Retake、Vibrato Modulation、Rap Intonation 变化。

NEXTUTAU 的“智能音高线”实际算法：
- 起音下探固定 `-48 * breathIn`、同音重复 `-14/-30`、收尾 `-28`；
- 转音宽度固定 24–80 ms（按音程略放宽），用 `Transition` 缩窄；
- 音身只有一个 `Gesture` 平滑峰，幅度为 `(PitchCorrection ? 7 : 17) * strength`；
- 尾颤只在音符时长 > 650/950 ms、非延音、且本身无 vibrato 时出现，周期 `178 + 14*color` ticks，深度由 `Vibrato1/Vibrato2` 平方决定；
- `seed` 仅通过 FNV 哈希产生 8 位随机 `color/weight`，改变细节抖动，不产生新的演唱风格。

因此它更接近“自动装饰音/滑音/颤音预设”，不是声库条件下的演唱音高生成；三个预设（轻柔/自然/有力）也只是同一公式的参数组。`SmartTension` 同样是固定包络公式，三档预设只是 Strength/Bias/Attack/Release 的组合。

与 SV2 相比缺少：
1. 声库专属音高模型/风格先验，无法学出不同歌姬的起音、连音、颤音、滑音习惯。
2. 音素/歌词/语言/音高模式（Sing/Rap）条件；例如辅音起音、元音延续、长音颤音都不会由音素边界驱动。
3. Vocal Mode、Expression Pad、RAP Intonation、Vibrato Modulation 等对音高曲线的联动。
4. 真正的多解 take 生成：种子只扰动固定公式的几个随机量，细节变化范围非常有限。

### 2.3 音高数据模型与图层优先级

SV2：AI 生成曲线 + Smart Pitch Controls（控制点/曲线，要求生成曲线穿过它们）+ Pitch Deviation（叠加微调）+ AI Retake（生成 take，但 Smart Pitch Controls 优先）。

NEXTUTAU 的渲染路径（[RenderPhrase.cs:301](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Render\RenderPhrase.cs#L301-L403>)、[RenderPhrase.cs:478](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Render\RenderPhrase.cs#L478-L511>)）：
1. 音符基频
2. 音符 vibrato
3. 音符 pitch points（PITO 风格弯音）
4. Classic MOD+ 偏移
5. PITD 偏移相加
6. Expression Graph 可重新计算/覆盖 pitch（`EvaluatePitch`）
7. RPIT/其他 masked curve

问题：
- **智能音高只写 PITD 增量**，无法作为“目标约束”参与求解；生成结果与用户绘制的 PITD/PITO 只是数值相加或覆盖，不会像 Smart Pitch Controls 一样保证曲线经过控制点。
- 图层多且可能互斥：`PitchEditSnapshot` 自己就承认表情图可能不读 PITD、PITO 可能覆盖（[PitchEditSnapshot.cs:61](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PitchEditSnapshot.cs#L61-L68>)、[PitchEditSnapshot.cs:129](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PitchEditSnapshot.cs#L129-L142>)），只能给文本提示，不能真正合并优先级。
- 实时生成的 DiffSinger pitch 也直接写入 PITD（[NoteBatchEdits.cs:639](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\NoteBatchEdits.cs#L639-L664>)），会覆盖受影响音符的手工 PITD；没有独立“AI take”层，也没有 take 选择/删除/比较。
- 因此没有 SV2 的“AI Retake 尊重 Smart Pitch Controls”的保证，无法形成可组合的“AI 基础曲线 → 用户约束 → 微调 → 多 take”。

### 2.4 实时音高（Live/Live+）

实际实现（[RealTimePitchGenerationService.cs:20](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L20-L30>)、[RealTimePitchGenerationService.cs:51](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L51-L67>)、[RealTimePitchGenerationService.cs:119](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L119-L185>)）：

- 触发命令仅包含 Add/Remove/Resize/Move Note、PhonemeOffset/Preutter/Overlap、ClearPhonemeTiming、ChangePhonemeAlias、ChangeNoteLyric，以及音素化完成通知。
- **不订阅** `SetCurveCommand`、PITD/PITO/TENC 的拖拽绘制、Vocal Mode/表情参数、歌手/渲染器切换、速度表/节拍变化；所以拖动音高线或改变表现参数时不会自动重新生成。
- 仅处理 DiffSinger 音轨（`IsDiffSingerPart`），Classic/Worldline/Helios/ENUNU/Voicevox/Vogen 都能不参与实时预测；其中 Classic/Worldline/Helios 的 `SupportsRenderPitch=false`，ENUNU/Voicevox/Vogen 虽然支持手动 `LoadRenderedPitch`，却不进入实时服务。
- 两种档位只有 debounce 200 ms / 80 ms 与 pitch steps 2 / 0.1 的差别，没有 SV2 手册里的“按可见音符数量/小节数阈值触发重渲染”，也没有按视口裁剪、局部声部缓存；`fastRealtime` 时跳过 linguistic cache 写入（[DiffSingerPitch.cs:203](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\DiffSinger\DiffSingerPitch.cs#L203-L208>)），Live+ 每次仍需重跑 linguistic + pitch 两段 ONNX。
- 没有对已启动 ONNX 推理的强制取消（CancellationToken 只在入参、结果处理与切回 UI 线程时检查，模型 `Run` 本身不可中断）；连续快速编辑只能靠 debounce 合并，推理中的旧任务仍占用 `SessionLock`。
- 没有多 take：实时只产生一条曲线写入 PITD，不能保留旧曲线对比。

结论：NEXTUTAU 的 Live 是“DiffSinger 的音符编辑后自动补线”，与 SV2 的“任何参数/控制点拖动时连续重渲染音高”不是同一级别，差距主要在此。

### 2.5 “AI 重录”

`PerformanceRetake` 的链路是：
1. 把音符音高/时长/连接关系（发音/全部才带歌词/音素）发给当前 Agent 大语言模型（[PerformanceRetake.cs:123](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PerformanceRetake.cs#L123-L136>)）；
2. 模型只返回固定的标量：expression、transition、tension、breath、timing_ms、articulation，加可选 aliases/accents（[PerformanceRetake.cs:25](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PerformanceRetake.cs#L25-L39>)、[PerformanceRetake.cs:84](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PerformanceRetake.cs#L84-L87>)）；
3. 本地用 `SmartPitch.Prepare`、`SmartTension`、`PitchEditSnapshot` 等确定性公式生成 PITD/TENC/BREC/VEL 曲线（[PerformanceRetake.cs:205](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PerformanceRetake.cs#L205-L218>)）。

差距：
- 不是声库模型采样，音高 retake 仍是同一套 SmartPitch 公式，仅 expression/transition 等几个参数受 LLM 影响；timbre 仅 TENC/BREC，pronunciation 仅 VEL/别名，无法生成真正的音色/发音 take。
- 每次只生成一个结果，没有 take 列表；没有持久化 take、试听对比、选择/删除/按音符局部重录（虽有 DiffSingerRetake mask，但 PerformanceRetake 没有采用）。
- 依赖外部 LLM（网络、费用、模型稳定性）；SV2 的 AI Retake 是本地声库模型能力。
- 由于 LLM 只给粗粒度参数，模型幻觉/参数越界只能靠 `Read` 的范围校验拒绝；不能修复真正“唱法”层面的变化。

### 2.6 张力曲线

- `SmartTension` 是音区/上行音程/时长驱动的解析包络：`Level(i)` 基于当前 tone 与乐句中心、音高 62、上行音程；起音和收尾是指数/平滑窗；三档预设只改 Strength/Bias/Attack/Release（[SmartTension.cs:13](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartTension.cs#L13-L17>)、[SmartTension.cs:119](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartTension.cs#L119-L157>)）。
- 只有 TENC 描述符存在且渲染器/声库支持时才可写；DiffSinger 需要 `useTensionEmbed`（[DiffSingerUtils.cs:78](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\DiffSinger\DiffSingerUtils.cs#L78-L79>)），Classic 由 Hifisampler/Worldline/Helios 的 Rd 变换消费，其他渲染器可能直接忽略。相同 TENC 数值在不同声库/渲染器上实际听感不一致，算法没有声库响应校准。
- 对比 SV2：Tension 是全声库通用基础参数，且受到音素、声库风格模型与渲染管线共同作用；NEXTUTAU 的 SmartTension 是“通用几何包络”，不是声库条件下的张力预测。
- 小的代码问题：`SmartTensionSettings.Validate` 的异常文案与字段顺序不一致（Strength 0–100、Bias -50–50，但文案写“基础张力须为 −50 到 50，其他…0–100”，[SmartTension.cs:19](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\SmartTension.cs#L19-L22>)）。

### 2.7 规模与边界

- 单次最多 1024 个音符、总时长 500,000 ticks，超出要求分批（[PitchEditSnapshot.cs:97](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\PitchEditSnapshot.cs#L97-L118>)）；重叠音符、越界音符直接跳过，不做局部拆分。
- SmartPitch 每个音符最多约 18 个采样点的折线（`step = Clamp((end-start)/18, 1, interval)`），`PitchLineBuilder(1.2)` 只保证 1.2 音分折线误差；对长音高频颤音和快速转音的细节有限。
- 实时服务只以 `UVoicePart` 键保存 `pendingNotesByPart`/`debounceTokens`，没有在片段删除时清理字典，存在生命周期残留风险（[RealTimePitchGenerationService.cs:32](<C:\NU\NEXTUTAU\NEXTUTAU\OpenUtau.Core\Editing\RealTimePitchGenerationService.cs#L32-L36>)）。
- 智能生成/实时预览在工程上已有快照校验、过期保护、一次提交、可撤销等优点；这些不是短板。短板集中在**模型缺失、图层语义、实时范围与 take 结构**。

## 3. 根因

1. NEXTUTAU 基于 OpenUtau 的 resampler/渲染器生态：音高主路径是经典 pitch bends + PITD 偏移 + 多种渲染器适配，不是单一引擎的生成式音高管线。
2. “智能音高/张力”为了兼容多个声库，被实现为与 Singer 无关的数学公式；因此无法利用声库条件，也无法保证跨声库效果。
3. 为不破坏老工程，保留了 PITO/PITD/RPIT/ExpressionGraph 多套表示，生成工具只做“往 PITD 写一段曲线”，没有重新设计统一的图层优先级与 take 模型。
4. 实时预测由 DiffSinger 社区模型提供，接入方式是命令订阅 + debounce，只触发于音符/音素编辑，未建设引擎级的连续预览调度与缓存。
5. AI 重录通过现有 Agent 能力最快落地，选择了“LLM 输出参数 + 本地公式”的折中方案，不是声库模型采样。

## 4. 建议优先级

| 优先级 | 方向 | 具体动作 |
|---|---|---|
| P0 | 统一音高图层/优先级 | 把“声库/渲染器生成的基准音高”“智能音高控制点/曲线（约束）”“Pitch Deviation（增量）”“AI take（可切换）”拆为独立对象；明确优先级，禁止实时预测直接覆盖手工 PITD；修复 PITD/PITO/RPIT 与 ExpressionGraph 的互斥仅提示问题 |
| P0 | 真·实时预览 | 扩展 RealTimePitchGenerationService：订阅曲线/参数/歌手/速度变化；按可见音符数、小节数、选区阈值调度；局部/增量重渲染；可取消正在进行的推理；缓存 linguistic 张量；支持所有 `SupportsRenderPitch` 渲染器，而不仅 DiffSinger |
| P0 | take 化 | 为每次 AI/智能生成保存 take 列表（seed/参数/曲线/遮罩），支持切换、删除、对比、局部按音符重录；把 DiffSinger 的 `retakeMask` 能力用于真实重录 |
| P1 | 声库/音素条件化 | SmartPitch/SmartTension 接入 Singer 的音素边界、语言、声库 pitch 范围与 Vocal Mode/风格参数；至少在 SmartPitch 中按声库配置不同的转音/颤音/起音模型，而不是所有声库一套公式；或直接调用 DiffSinger variance/pitch predictor 作为音高基曲线 |
| P1 | 与 SV2 等价的控制点约束 | 增加“目标控制点/曲线”对象：生成曲线必须穿过指定点；把现有 note pitch points/PITD 手绘与生成曲线解耦，支持 Rigid/Portamento/颤音深度速度的控制语义 |
| P1 | 张力声库校准 | 建立每个渲染器/声库的 TENC 响应与范围；SmartTension 依据音素（塞音/擦音/元音）与声库模型而非仅音高曲线生成；为不支持 TENC 的声库提供明确降级 |
| P2 | AI 重录本地化 | 用本机 DiffSinger/声库模型生成多个 take；LLM 仅做高层风格导演（可选），不承担核心参数决策；录音/试听/回退链完善 |
| P2 | 覆盖测试 | 为每个 Renderer/Singer 组合建立音高渲染快照测试：连音、同音重音、延音、休止、装饰音、变速、越界重叠、1024+ 音符；验证实时预览不覆盖 PITD、撤销可恢复、无陈旧任务 |

## 5. 结论

NEXTUTAU 已经把“有按钮、有曲线、有撤销”做全，但音高系统的核心问题不是 UI，而是：

> **没有声库条件化的音高生成模型，没有“约束式智能音高控制”图层，没有 take 结构；实时预测被限定在 DiffSinger 的音符编辑重算；张力是解析包络而非声库响应模型。**

这就是它与 SV2 音高/张力系统最大的差距，也是“智能音高线/智能张力曲线”听感与表现力上限的根源。
