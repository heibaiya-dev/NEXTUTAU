# NEXTUTAU 音高曲线系统改造建议

> 目标：让 UTAU/Classic 音源也能使用“智能音高线、智能音高控制、实时音高预览、智能张力曲线、AI 重录”等能力，并给出可执行的改造路线、文件定位、接口建议与验收标准。
>
> 仓库：`C:\NU\NEXTUTAU\NEXTUTAU`（基于 OpenUtau-鹿乃 的 .NET 10 / Avalonia 衍生项目）
> 相关分析：`SV2\dumps\PITCH_TENSION_MAP.md`、`PITCH_SYSTEM_GAP_ANALYSIS.md`、`UTAU_PITCH_FEATURE_FEASIBILITY.md`

---

## 0. 一句话结论

**能做到，但要拆分“编辑器能力”和“声库模型能力”。**

- 智能音高线、智能张力曲线、实时音高“显示/预览”、约束式音高控制、take 管理与局部重录，都是编辑器/渲染管线能力，UTAU/Classic 音源可以实现。
- 像 Synthesizer V Studio 2 Pro（下称 SV2）的 Version 2 声库那样，由声库自己的 f0/timbre/vocoder 模型生成音高和多条 AI take，任意老 UTAU 声库无法开箱即用；需要借用通用/DiffSinger pitch predictor，或为声库附带/训练模型。

当前 NEXTUTAU 已经有“智能音高线”“智能张力曲线”“AI 重录”的完整 UI 外壳和初版算法，但内核是：

1. `SmartPitch`：与声库无关的解析式包络生成器，只写 PITD 增量；
2. `SmartTension`：与声库无关的解析式张力包络，只写 TENC；
3. `RealTimePitchGenerationService`：仅 DiffSinger、仅在音符/音素编辑后自动重算，不是任意参数拖动时的连续 Live Preview；
4. `PerformanceRetake`：外部 LLM 返回少量标量，再由本地 SmartPitch/SmartTension 公式生成，不是声库模型直接生成 take。

---

## 1. 当前代码地图（先读这些）

| 文件 | 作用 | 关键点 |
|---|---|---|
| `OpenUtau.Core/Editing/SmartPitch.cs` | 智能音高线 | 固定起音/转音/音身/尾颤公式；只看音符起止、tone、时轴、vibrato、Extend、StandardBend；不读声库/音素/歌词/Vocal Mode |
| `OpenUtau.Core/Editing/SmartTension.cs` | 智能张力线 | 仅按 tone、相邻音程、时长生成 TENC 包络；三档预设改 Strength/Bias/Attack/Release |
| `OpenUtau.Core/Editing/PitchEditSnapshot.cs` | 音高编辑快照/能力检查/提交 | 只允许支持 PITD/TENC 的渲染器/声库；提示 PITO 覆盖和 ExpressionGraph 断连；MaxNotes=1024、MaxTicks=500000 |
| `OpenUtau.Core/Editing/RealTimePitchGenerationService.cs` | 实时音高服务 | 只允许 DiffSinger；只订阅音符/音素/歌词命令；debounce 200/80ms；Normal=2 pitch steps，SuperFast=0.1；无可见区域阈值、无在途 ONNX 取消 |
| `OpenUtau.Core/Editing/NoteBatchEdits.cs` | `LoadRenderedPitch` / `LoadPitchFromSourceSinger` | 模型结果写回 PITD（可能覆盖手工 PITD）；已有 `LoadPitchFromSourceSinger` 可用其他 DiffSinger pitch 声库给 Classic 音素做重映射 |
| `OpenUtau.Core/Editing/PerformanceRetake.cs` | AI 重录 | LLM 只返回 expression/transition/tension/breath/timing/articulation，本地仍走 SmartPitch/SmartTension；单次单结果，无 take 列表 |
| `OpenUtau.Core/Render/RenderPhrase.cs` | 渲染音高合成 | 音符基频 → vibrato → note pitch points → Classic MOD+ → PITD 相加 → ExpressionGraph 可覆盖 → RPIT/masked curve；TENC 等曲线分类采样 |
| `OpenUtau.Core/DiffSinger/DiffSingerPitch.cs` | DiffSinger pitch predictor | ONNX linguistic + pitch 两段模型；已有 `retakeMask`/`existingPitch`/`noiseSeed` 局部重录能力；`fastRealtime` 时不保存 linguistic 缓存 |
| `OpenUtau.Core/DiffSinger/DiffSingerRenderer.cs` | DiffSinger 渲染器 | `SupportsRenderPitch=true`；已有 `LoadRenderedPitchLive`、`LoadRenderedPitchFromSource`；内有 `DiffSingerRetake` mask 逻辑 |
| `OpenUtau.Core/Classic/ClassicRenderer.cs` | Classic/UTAU 渲染器 | `SupportsRenderPitch=false`；`LoadRenderedPitch` 返回 null；supportedExp 含 PITD、TENC，但对所有 Classic 路径都返回支持 |
| `OpenUtau.Core/Classic/ResamplerItem.cs` | Classic resampler 参数 | 只有 `WorldlineResampler`/`HifisamplerResampler` 才分配 tension/breath/voicing/gender 曲线；外部 `resample.exe` 路径忽略 TENC |
| `OpenUtau.Core/Classic/WorldlineRenderer.cs`、`Classic/Helios/HeliosRenderer.cs`、`Classic/Hifisampler/*` | 内置 Classic 渲染器 | 真实消费 PITD/TENC；`SupportsRenderPitch=false`；Helios/Worldline 有完整张力变换（Rd） |
| `OpenUtau.Core/ExpressionGraph/*`、`OpenUtau.Core/Ustx/*` | 曲线/表达式图/工程格式 | PITD、PITO、RPIT、PEXP、TENC 等；图层关系必须纳入改造 |
| `OpenUtau/Controls/PianoRoll.SmartPitch.cs`、`Views/SmartPitchDialog.axaml*`、`Views/RetakeDialog.axaml*` | 入口 UI | SmartPitch/SmartTension 入口没有限制声库类型；失败主要来自能力检查 |
| `OpenUtau/Strings/Lunai/Strings.Lunai.zh-CN.axaml` | 中文 UI 文案 | 实时音高明确标注“（DiffSinger）” |

---

## 2. 当前系统的主要缺口

### 2.1 声库/模型条件

- `SmartPitch` 和 `SmartTension` 对所有声库使用同一套解析公式；输出不依赖 Singer、音素、歌词、Vocal Mode、风格、声库音域或响应。
- `RealTimePitchGenerationService` 只处理 `USingerType.DiffSinger`；Classic/Worldline/Helios 全部 `SupportsRenderPitch=false`，ClassicRenderer 的 `LoadRenderedPitch` 返回 null。
- AI 重录依赖外部 LLM（网络、费用、模型质量），不是本地声库模型采样。

### 2.2 图层与优先级

当前最终音高由多套表示叠加/覆盖得到：

1. 音符基频
2. 音符 vibrato
3. 音符 pitch points（弯音）
4. Classic MOD+
5. PITD（Pitch Deviation）相加
6. Expression Graph 可重算/覆盖 pitch
7. RPIT/masked curve（DiffSinger 的渲染音高等）

问题：

- 只有“PITD 增量”，没有“AI 生成基准曲线 + 智能音高控制点/曲线（目标约束） + Pitch Deviation（增量） + 可切换 take”的明确分层。
- `PitchEditSnapshot` 只能提示“ExpressionGraph 不读 PITD”“PITO 可能覆盖”，不能真正解决冲突。
- 实时生成/智能生成直接写 PITD，会覆盖用户手工 PITD；每次只有一个结果，无多 take。
- 对 Classic 若采样“最终音高（已含 PITD）”再减基准写回 PITD，会导致自抵消；实时显示和生成写回必须拆开。

### 2.3 实时能力

- 触发命令只有音符/音素/歌词编辑，不订阅 PITD/PITO/TENC 曲线编辑、Vocal Mode/表情参数、歌手切换、速度/拍号变化。
- 不区分可见区域；没有按可见音符数/小节数阈值节流；没有视口裁剪和局部缓存。
- `fastRealtime=true` 跳过 linguistic cache 写入，Live+ 每次仍重跑 linguistic + pitch 两段 ONNX。
- 已启动的 `InferenceSession.Run` 无法中途取消；连续编辑时旧任务占用 `SessionLock`。
- UI 只标注“实时音高（DiffSinger）”，Classic 用户看不到真正的实时预览。

### 2.4 规模与细节

- 单次 1024 音符 / 500,000 ticks 上限，重叠音符直接跳过。
- SmartPitch 每音符约 18 个采样点的折线；长音高频颤音/快速转音细节有限。
- 实时服务的 `pendingNotesByPart`/`debounceTokens` 以 `UVoicePart` 为键，片段删除时没有清理路径。

### 2.5 张力

- TENC 能否真正生效取决于渲染器/重采样器：Worldline/Hifisampler/Helios 消费 TENC，外部 `resample.exe` 路径在 `ResamplerItem` 中根本不分配 tension 曲线；但 `ClassicRenderer.SupportsExpression(TENC)` 对该路径也返回 true，界面会误报支持。
- SmartTension 只有通用包络，没有声库响应校准；相同 TENC 在不同声库/渲染器上听感差异大。

---

## 3. SV2 可借鉴的核心设计（自包含事实）

1. **声库专属生成模型**：V2 声库带 `f0.dnni`、`timbre.dnni`、`vocoder.dnni`、`configs.txt` 等；f0 扩散式生成配置键包括 `f0_diffusion_temperature`、`f0_guidance`、`f0_style_guidance`、`f0_ornamentation_guidance`、`f0_vibrato_guidance_multiplier`、`f0_control_input_weight`、`f0_pitch_min/max`、`f0_enable_spread_seed` 等。
2. **生成条件**：官方手册明确生成音高随声库、Pitch Mode（Sing/Rap）、Vocal Modes、Expression Pad、AI Retakes、Vibrato Modulation、Rap Intonation 变化；歌词/音素/时长/音高也参与。
3. **智能音高控制是约束**：Smart Pitch Controls 的控制点/曲线要求生成的音高曲线穿过它们；Smart Pitch Controls 的优先级高于 AI Retake；Pitch Deviation 再与 AI 曲线和 Smart Pitch Controls 叠加。
4. **AI Retake 是模型多 take**：可重录全部/音高/时值/音色/发音；生成多条 take，可切换/删除/比较；V2 声库支持完整能力，V1 兼容声库不能响应控制点/Rigid 等。
5. **Live Preview**：拖动参数/控制点时连续重渲染音高并可视化；手册以“可见音符数/小节数阈值”控制触发重渲染。
6. **Tension 是基础参数**：全声库通用基础参数之一，由声库渲染模型响应；不是单独一套公式。

---

## 4. 建议的目标架构

### 4.1 新的音高图层模型

建议用“图层 + take”替代“直接往 PITD 写增量”：

```
EffectivePitch(tick)
  = BaseGeneratedPitch(takeId, tick)        // 可选：声库/通用模型生成
  + SmartPitchControlConstraint(tick)       // 约束层：控制点/曲线，求解偏移以满足目标
  + PitchDeviation(tick)                   // PITD 用户微调/兼容旧工程
  + LegacyNoteBend/Vibrato/ModPlus         // 兼容旧工程，按现有顺序合成
  (+ ExpressionGraph 覆盖，保持旧工程语义)

AI Retake take = { takeId, seed, parameters, baseCurve, retakeMask, source }
```

关键原则：

- 生成曲线与手工 PITD 分离；生成 take 不直接覆盖 PITD。
- Smart Pitch Controls 是“目标/约束”，不是简单叠加；至少保证最终曲线经过控制点/曲线。
- AI take 可枚举、切换、删除、试听；局部重录用 per-note mask。
- Expression Graph/PITO 的旧行为必须保留；设置明确的优先级并在 UI 显示冲突提示。

### 4.2 判定“生成”还是“只读显示”

新增两类能力，避免 Classic 自抵消：

1. **ReadOnlyFinalPitch**：从现有渲染数据快速采样最终音高曲线（音符 + vibrato + pitch points + MOD+ + PITD + ExpressionGraph），仅用于钢琴卷帘显示/实时预览。Classic 可直接用，不需要 ONNX，不写回 PITD。
2. **GenerativePitchSource**：模型/预测器生成的音高，可写回为新 take/PITD（可选）。DiffSinger 的 `dspitch`、可选的通用 DiffSinger pitch source（给 Classic 借用）、未来的声库 pitch predictor 都实现该接口。

### 4.3 接口草图

```csharp
// 只读最终音高，用于显示与实时预览
public interface IPitchPreviewSource {
    RenderPitchResult LoadDisplayPitch(RenderPhrase phrase, double? pitchSteps = null, bool fastRealtime = false);
}

// 生成式音高来源（DiffSinger dspitch / 通用 pitch source / 未来声库模型）
public interface IGenerativePitchSource {
    RenderPitchResult GeneratePitch(
        RenderPhrase phrase,
        PitchGenerationOptions options,   // seed, steps, fastRealtime, selection mask, style/voice params
        CancellationToken token);
}

// 每个 take 的持久化
public sealed class PitchTake {
    public string Id;
    public string SourceId;               // 声库 id / diff singer pitch source id / local-heuristic
    public int Seed;
    public PitchTakeSettings Settings;    // expression, transition, vibrato, tension, ...
    public UCurve BaseCurve;              // 绝对音高或相对基准曲线
    public bool[] RetakeMask;             // 局部重录/局部生效
    public bool IsActive;
}
```

具体实现可沿用现有 `UCurve`/`UMaskedCurve`/`RenderPitchResult`/`retakeMask`，不必先引入大而全的抽象。

---

## 5. 分阶段实施计划

### Phase 0：先修正能力探测与假支持（低风险，立刻可做）

**目标**：Classic 用户不再看到“支持但无效”的功能。

1. `ClassicRenderer.SupportsExpression` / `PitchEditSnapshot.SupportsCurve` / `PerformanceRetake.Supports` 增加对 `track.RendererSettings.resampler` 的判断：
   - 外部 resampler 不支持 TENC/BREC/VOIC/GENC 等曲线时，不要宣称支持；
   - 建议在 UI 提示“该张力需要 Worldline / Hifisampler / Helios 内置渲染器”。
   - Worldline/Hifisampler/Helios 路径继续允许 TENC。
2. 检查 `ResamplerItem` 的 `usesCurves` 仅对内置 resampler 生效；外部路径不生成曲线数组。
3. 增加能力诊断 API，例如 `PitchCapabilities.For(track, project)` 返回：
   - `SupportsPitd`、`SupportsTenc`、`SupportsTencActual`、`SupportsRenderPitch`、`SupportsGenerativePitch`、`ReasonIfUnsupported`。
4. 相关文件：`ClassicRenderer.cs`、`ResamplerItem.cs`、`PitchEditSnapshot.cs`、`PerformanceRetake.cs`、`PianoRoll.SmartPitch.cs`、`SmartPitchDialog.axaml.cs`。

### Phase 1：音高图层与 take 基础设施（核心）

**目标**：生成、智能控制、手工编辑、AI 重录互不覆盖。

1. 在 `UVoicePart` 或工程扩展中保存 `List<PitchTake>`（序列化兼容：无 take 的旧工程行为不变）。
2. 定义最终音高解析：
   - 没有 take 时 = 旧逻辑（note base + vibrato + pitch points + MOD+ + PITD + ExpressionGraph）。
   - 有 take 时 = active take 的 base curve + take mask + Smart Pitch Control 约束层 + PitchDeviation + 旧逻辑兼容项。
3. `PitchEditSnapshot.Commit` 不再无条件写 PITD；生成类操作写新 take，手绘 PITD 仍写用户偏差层；实时只读预览不改工程。
4. `PerformanceRetake` 生成新 take（或对 active take 做局部 mask 重录），支持切换、删除、试听、局部按音符重录；LLM 只作为可选高层导演。
5. 合并/导出逻辑：`RenderPhrase` 在采样 `pitches` 前解析 active take + 约束层 + PITD + 旧图层；`ExpressionGraph` 仍按旧优先级覆盖，但 UI 显示冲突。
6. 相关文件：`Ustx/*`（工程/片段模型与序列化）、`Render/RenderPhrase.cs`、`Editing/PitchEditSnapshot.cs`、`Editing/ExpressionCurveEdit.cs`（若无则新建）、`ExpressionGraph/*`、`Editing/PerformanceRetake.cs`、`Editing/NoteBatchEdits.cs`、`Assistant/Tools/*`。

### Phase 2：Classic/UTAU 实时预览（只读最终音高）

**目标**：拖动 PITD/PITO/TENC/参数时，UTAU 轨的钢琴卷帘实时重画音高曲线。

1. 在 `ClassicRenderer` 增加只读音高采样实现（或独立 `ClassicPitchPreview`）：
   - 输入 `RenderPhrase`；
   - 直接采样 `phrase.pitches`（已包含音符基频、vibrato、pitch points、MOD+、PITD、ExpressionGraph 的结果）；
   - 输出 `RenderPitchResult`（tones 为 MIDI 半音，ticks 与渲染网格一致，retakeMask 置空或全 false，voiced 可空）；
   - **不写回 PITD，不触发 `LoadRenderedPitch` 的写回分支**。
2. 扩展 `RealTimePitchGenerationService`：
   - 不再用 `SingerType == DiffSinger` 硬过滤；
   - 区分“显示预览（所有支持最终的渲染器）”与“模型生成写回（仅 GenerativePitchSource）”；
   - 订阅 curve 命令、表情参数变更、Vocal Mode 变化、歌手/渲染器/重采样器切换、tempo/time signature 变化；或复用统一工程修订通知；
   - 增加可见区裁剪与“可见音符数/小节数阈值”节流（可参考 SV2 手册：Max Number of Notes / Quarters to Trigger Re-render）；
   - 请求去抖 + 可取消；避免历史任务占锁。对 Classic 显示预览，计算应 < 16 ms（可按需统计）。
3. UI：Live/Live+ 开关对所有 Classic 渲染器可用；如果只是只读显示，标注“实时音高预览”；模型写回能力另标“AI 音高生成”。
4. 相关文件：`Classic/ClassicRenderer.cs`、`Editing/RealTimePitchGenerationService.cs`、`Editing/NoteBatchEdits.cs`、`Controls/NotesCanvas.cs`、`ViewModels/NotesViewModel.cs`、`Strings/Lunai/*`。

### Phase 3：UTAU 的模型驱动音高（借用或独立预测器）

**目标**：UTAU 轨也能生成“类 AI”音高 take。

1. 复用已有的 `DiffSingerPitchSource`（偏好设置中选一个 DiffSinger pitch 声库）：
   - 现有 `LoadPitchFromSourceSinger` / `LoadRenderedPitchFromSource` 已能把 Classic 音素重映射到 DS pitch 模型（`DiffSingerPhonemeMapper.ForPitch`）；
   - 把该路径接入新的 `IGenerativePitchSource`，支持 seed、steps、fastRealtime、selection mask；
   - 生成结果写新 take，不覆盖 PITD。
2. 用户界面明确说明：“借用 DiffSinger pitch 声库生成音高；风格来自该 pitch 声库，不是 UTAU 声库本身。”
3. 性能：对 Classic 短句实时预览可考虑只读显示 + 模型生成异步完成；不要在拖动每个像素时同步跑 ONNX。
4. 可选：为 Classic 声库读取 `.frq`/采样 F0/oto 统计，形成“声库画像”（音域、颤音周期、转音宽度、张力范围）供 SmartPitch/SmartTension 使用；不影响无模型路径。

### Phase 4：真正的声库专属 AI（长期，模型/数据问题）

1. 定义可选声库模型接口（类似 DiffSinger `dspitch/dsconfig.yaml`，或 `f0.dnni` 类似格式）；
2. 声库作者可附带轻量 ONNX pitch predictor；没有模型的声库自动回退到 Phase 2/3；
3. 在此之前不要把 SmartPitch 宣传为“声库 AI”；UI 应说明“本地解析式智能音高线”。

---

## 6. 智能音高/张力算法本身的改进（可与 Phase 1/3 并行）

1. **音素上下文**：起音下探、转音宽度、尾颤深度可按音素/韵尾/辅音类型调整；长元音与塞音、擦音应不同；可读取编辑器的 phoneme boundaries/oto 数据。
2. **声库画像**：用 Classic 声库的采样 F0/FRQ 统计颤音周期、深度分布、转音时间，替代当前固定 178 ticks、58–80ms 等常量；为每个声库提供可配置 profile。
3. **Vocal Mode/风格**：SmartPitch 目前不看 Vocal Mode；至少把当前声库的 Vocal Mode 强度映射到 expression/vibrato/transition 参数（具体参数可用现有渲染器或声库元数据）。
4. **多样 take**：当前 seed 仅 FNV 哈希 8 位 color/weight，变化范围极小；把 seed 映射到更多有意义的维度（颤音相位/深度、转音速率、重音位置、尾颤延迟、grace note 强度），并保存为不同 take 可比较。
5. **SmartTension 校准**：按声库/渲染器读取 TENC 的实际变换范围（Classic Worldline/Hifisampler/Helios 的 Rd；DiffSinger `useTensionEmbed` 的方差 delta），避免同一包络在不同声库过强/无效；增加音素/时长感知的起音/收尾。
6. **能力/参数范围**：继续使用现有快照校验、过期保护、单次撤销；不要破坏 `MaxNotes`/`MaxTicks` 的防护，但可考虑把上限提升或拆分为分段增量处理。

---

## 7. 关键陷阱（实现时务必注意）

1. **Classic 自抵消**：`LoadRenderedPitch` 的写回逻辑是 `y = tones*100 - phrase.pitchesBeforeDeviation`；若 Classic 的只读显示实现返回 `phrase.pitches`（已含 PITD），就绝不能走这条写回路径，否则会清空/抵消 PITD。显示与生成必须两条路径。
2. **PITD 是增量，不是绝对目标**：任何约束求解/控制点逻辑都要相对基准音高计算；不要直接把“目标音高”塞进 PITD。
3. **PITO/pitch points 旧图层**：`RenderPhrase` 中 note pitch points 先于 PITD 应用；改动图层顺序会影响旧工程，必须保持无 take 工程的输出与旧版完全一致。
4. **ExpressionGraph 覆盖**：有图时 `EvaluatePitch` 可覆盖 `pitches`；`PitchEditSnapshot` 的 `PlaybackHint` 已标记断连/覆盖，新 take 层也要尊重该语义或在 UI 给出明确冲突。
5. **TENC 假支持**：`ClassicRenderer.SupportsExpression` 对所有 Classic 返回 TENC 支持，但外部 resampler 不消费；必须修能力探测，否则用户会以为张力生效。
6. **实时并发**：ONNX `InferenceSession.Run` 不可中途取消；`SessionLock` 会串行化同一声库的预测。先做显示预览（纯 C# 采样）能立刻改善 Classic 体验；模型生成需异步、节流、旧任务丢弃。
7. **UI/撤销**：实时预览不要写工程/不要污染撤销栈；真正写入必须是可撤销的单个命令；take 切换/删除需定义撤销行为。
8. **旧工程/旧声库兼容**：无 take 的工程必须输出完全不变；无模型的 Classic 声库自动降级到只读预览 + 本地 SmartPitch/SmartTension。

---

## 8. 验收标准

### Phase 0
- 外部 resampler 的 Classic 轨，SmartTension 不再显示为可用/不写入无效果曲线，并给出切换到内置渲染器的提示；使用 Worldline/Hifisampler/Helios 时 TENC 正常渲染。
- 能力诊断接口有单元测试覆盖各渲染器/重采样器组合。

### Phase 1
- 生成/智能控制/AI 重录不会覆盖用户 PITD；切换 take 能即时改变最终音高；删除/停用 take 恢复旧行为。
- 无 take 工程的渲染结果与改造前逐采样一致（回归测试）。
- 撤销/重做、保存/重新打开工程后 take 与激活状态保持。

### Phase 2
- Classic 轨拖动 PITD/PITO/TENC/表情参数时，音高曲线在下一帧内更新；不触发 resampler、不调用 ONNX、不写 PITD。
- Live/Live+ 对 Classic 可用，文案区分“实时音高预览”与“AI 音高生成”。
- 长片段/多轨时按可见区域/阈值裁剪，连续编辑不会堆积后台任务。

### Phase 3
- 配置 `DiffSingerPitchSource` 后，Classic 轨可生成并保存多条 pitch take（带 seed、mask），支持切换和局部重录，不覆盖手工 PITD。
- 未配置 pitch source 时自动回到 Phase 2 的本地预览路径。

### Phase 4
- 声库带可选 pitch predictor 时自动使用；无模型旧声库行为不退化。

---

## 9. 给接手实现者（ChatGPT）的固定约束

- 代码库：`C:\NU\NEXTUTAU\NEXTUTAU`，.NET 10，Avalonia；别改坏现有 OpenUtau-Lunai 兼容性。
- 不要重新发明工程格式；优先扩展现有 `UCurve`/`UMaskedCurve`/`RenderPhrase`/`PitchEditSnapshot`/`ExpressionGraph`。
- 所有编辑遵守编辑器的 undo、线程约束（UI 线程抓快照/提交，后台计算只读快照）和过期保护；参考 `PitchEditSnapshot` 现有模式。
- 不要把“与声库无关的解析式生成”改名/宣传成“声库 AI”；新增文案必须如实说明模型来源。
- 先做 Phase 0/1/2 的最小闭环再谈模型；每个阶段补测试和性能基准。
- 每次实现后至少验证：无 take 旧工程渲染回归、Classic 外部 resampler、Classic 内置 Worldline/Hifisampler/Helios、DiffSinger、Voicevox/ENUNU/Vogen（若触发能力接口）。

---

## 10. 最小可交付第一步（建议直接让实现者从这条开始）

**任务 A（1 个 PR）**：修 TENC 能力探测 + 实现 Classic 只读最终音高预览。

- 改 `ClassicRenderer.SupportsExpression` 或 `PitchEditSnapshot/PerformanceRetake/ExpressionCurveTools` 的能力判断，结合 `track.RendererSettings.resampler` 判断 TENC 实际是否被消费；
- 实现 `ClassicRenderer` 的只读音高采样（不写回），接入钢琴卷帘实时显示；
- 写一个针对 Classic 的测试：音符 + vibrato + pitch points + PITD 的合成结果符合现有 `RenderPhrase` 音高数组；实时预览不写工程、不写 PITD；
- 附加：修正 `RealTimePitchGenerationService` 的类型过滤，明确区分“预览”与“生成写回”。

**任务 B（后续 PR）**：take 层 + Phase 3 的 DiffSingerPitchSource 接入。

完整复用 `DiffSingerPitch.Process` 已有的 `retakeMask` / `existingPitch` / `noiseSeed`，不要重写预测器。
