# 修复六项墨迹问题（湿墨多指 / 菜单方向 / 触摸圆点 / 默认粗细7 / 偶发丢干墨 / 黑板手掌擦）

## Summary

项目为 WPF 双画板应用：PDF 批注端（`MainWindow.xaml.cs` + `Controls/InkToolBar`）与黑板端（`Board/`），两端共用 `Services/TimePressureInk.cs` 的湿墨叠加层控制器（时间笔锋=干墨改写+叠加层实时生长；干墨=抬笔后提交到 InkCanvas 的 Stroke）。六项修改按"最小侵入 + 共用层优先"排布：#1/#5 改共用控制器（两端同时受益），#2/#3/#4 各自独立小改，#6 只动黑板端触摸事件文件。

***

## Current State Analysis（根因结论）

### 问题1：多指书写只有一根手指有湿墨（干墨正常）

**根因已定位**：[TimePressureInk.cs L1068-L1075](file:///d:/Code/InkCanvasForPDF/Services/TimePressureInk.cs#L1068-L1075) `BeginRenderSession` 开头有一段"清掉其他设备/旧令牌残留层"的循环——**新设备开始渲染会话时，会把所有其它设备（包括仍在书写的活动会话）的视觉层整个移除**。多指同时落笔时，后落笔的手指不断清掉先落笔手指的层，最终只有最后一个落笔的手指有湿墨。干墨走 `DeviceSession` 采样数据自提交（`CommitSelfDrawnStroke` L947），不依赖渲染层，所以正常。该段本意只是清理"隐藏期间未清完的旧湿墨"（死会话残留）。

### 问题2：PDF 墨迹栏在顶部时菜单应向下飞出

[InkToolBar.xaml.cs L46-L82](file:///d:/Code/InkCanvasForPDF/Controls/InkToolBar.xaml.cs#L46-L82)：`PenPalette` / `EraserPalette` / `ShapePalette` 三个 Popup 的 `CustomPopupPlacementCallback` 硬编码 `-popupSize.Height - 8`（永远在按钮上方）。工具栏位置状态 `_placementPosition`（0-2=顶部，3-5=底部，L157）没有参与菜单方向。[PopupFlyAnimator.cs L26-L49](file:///d:/Code/InkCanvasForPDF/Controls/PopupFlyAnimator.cs#L26-L49) 滑入动画也固定从下方滑入（`TranslateTransform(0, h)`）。

### 问题3：触摸下关闭"画笔光标"后仍有小圆点

圆点 = `InkCircleCursor.CreatePenTip` 生成的位图光标（PDF：[MainWindow.xaml.cs L2158-L2186](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs#L2158-L2186) `ShowPenCursor=false` 分支；黑板：[BoardView.xaml.cs L517-L553](file:///d:/Code/InkCanvasForPDF/Board/BoardView.xaml.cs#L517-L553) `ApplyPenTipCursor`）。[TouchCursorHider.cs L86-L92](file:///d:/Code/InkCanvasForPDF/Services/TouchCursorHider.cs#L86-L92) 在触摸输入时只把箭头/手形换成空白光标，注释明确"自定义笔尖保持"——所以触摸时圆点仍常驻。

### 问题4：默认笔粗细改为 7（PDF+黑板）

* PDF：[AppSettings.cs L204-L206](file:///d:/Code/InkCanvasForPDF/Models/AppSettings.cs#L204-L206) `DefaultPdfPenWidth = 5`（语义=滑块值，1~30，直写 `Settings.PenWidth`，见 MainViewModel L801）。
* 黑板：[Board Settings.cs L29-L30](file:///d:/Code/InkCanvasForPDF/Board/Resources/Settings.cs#L29-L30) `Defaults.PenWidth = 2.5`，注释"画板存储值 = 滑块显示值一半"→ 滑块 7 需存 **3.5**（经 `ApplyDefaultMenuState` L125 灌入 `Canvas.PenWidth`，clamp 0.5\~15 允许）。
* 设置页初始显示文本：[SettingsView.xaml L404](file:///d:/Code/InkCanvasForPDF/Controls/SettingsView.xaml#L404) 与 [L601](file:///d:/Code/InkCanvasForPDF/Controls/SettingsView.xaml#L601) 均为 `Text="5"`（运行时会按设置回填，但初始文本应同步改）。
* PDF 工具栏粗细档位点 `{3,7,10,15,25}`（InkToolBar.xaml.cs L1154-L1158）已含 7，无需动。

### 问题5：偶发"有湿墨、抬笔后干墨没了"（切模式再切回恢复）

主设备（非自绘模式）抬笔后干墨完全依赖 InkCanvas 原生提交（`OnDeviceUpProcessed` L823-L840：`ShouldCommitOnUp` 对主设备返回 false → 不自建 Stroke，只等 `StrokeCollected`→`FreezeFinalize` 消费会话）。**一旦原生提交没发生或被删**，湿墨照画、干墨消失，且控制器在 ContextIdle 直接 `EndSessionIfToken` 静默丢弃会话。原生提交缺失的现实入口（均有代码证据）：

* 双指手势抑制态卡死：`_inkGestureSuppressed=true` 时页面 `EditingMode` 被摘绑置 None（[MainWindow.xaml.cs L1280-L1307](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs#L1280-L1307)），若最后一个 PreviewTouchUp 丢失（`_pdfActiveTouchIds` 残留），None 常驻 → 后续书写无原生收墨；切工具/滚动重建画布后恢复——与"切模式再切回就好"吻合。
* 收笔落入"抑制中/晚到窗口"删除分支（[L2284-L2294](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs#L2284-L2294)）把合法笔画删掉。
* WPF 在捕获丢失/模式瞬切时丢弃在绘笔画（不触发 StrokeCollected）。
  静态读码无法唯一确定是哪条，修复策略 = **通用兜底（把静默丢弃改为补提交）+ 卡死自愈 + 删除路径打日志**。

### 问题6：黑板端手掌擦不可用

黑板默认运行在多触摸模式（`Defaults.MultiTouch=true`，[BoardView.xaml.cs L112-L113](file:///d:/Code/InkCanvasForPDF/Board/BoardView.xaml.cs#L112-L113) 启动即调 `BorderMultiTouchMode_MouseUp`），此时 `EditingMode` 被固定为 None（[MW\_BoardCore.cs L170-L179](file:///d:/Code/InkCanvasForPDF/Board/MainWindow_cs/MW_BoardCore.cs#L170-L179)），全部书写走叠加层自绘。手掌擦旧路径（[MW\_TouchEvents.cs L68-L82 / L250-L271](file:///d:/Code/InkCanvasForPDF/Board/MainWindow_cs/MW_TouchEvents.cs#L68-L82)）靠"TouchDown 中把 EditingMode 切成 EraseByPoint"实现，与固定 None 的自绘管线冲突：

* 手掌落下切到 EraseByPoint 后，书写指（或任何后续手指）的 TouchDown else 分支立刻把 EditingMode 切回 None（L85-L87），擦除态被打断；
* 抬指恢复逻辑（[MW\_BoardCore.cs L469-L479](file:///d:/Code/InkCanvasForPDF/Board/MainWindow_cs/MW_BoardCore.cs#L469-L479)）又会在收指时复位；
* 默认（非多触摸）模式下手掌还被计入 `dec` 双指手势集合（[MW\_TouchEvents.cs L350](file:///d:/Code/InkCanvasForPDF/Board/MainWindow_cs/MW_TouchEvents.cs#L350)），触发停墨/丢弃在写笔画（L365-L399），行为混乱；
* `MainWindow_TouchDown` L65 用裸 `Bounds.Width` 判手掌（未走 `GetTouchBoundWidth`，特殊屏/四边红外下阈值失配）。
  PDF 端已有成熟答案：自绘模式下**不切 EditingMode，改走手动擦**（`_palmManualEraseDevices` + `ErasePalmSegment`，[MainWindow.xaml.cs L2554-L2597](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs#L2554-L2597)），且手掌不计入触摸计数（L1212-L1214）。黑板端照搬该架构。

***

## Proposed Changes

### 修改A（问题1）：`Services/TimePressureInk.cs` — BeginRenderSession 保留并发活动会话

位置：[TimePressureInk.cs L1068-L1075](file:///d:/Code/InkCanvasForPDF/Services/TimePressureInk.cs#L1068-L1075)。

把"清掉所有其它设备层"改为"只清死会话/旧令牌层"：对 `_renderSessions` 中每个 `id != deviceId` 的条目，`lock(_sync)` 检查 `_sessions` 里是否存在同 id 且 `InProgress==true` 且 `Token == _renderSessions[id].Token` 的会话——存在则跳过保留，不存在才 `RemoveSessionLayer + Remove`。同设备旧令牌层由 `AddSessionLayer` 内部的 `RemoveSessionLayer(deviceId)` 处理（L298），行为不变。

* 为什么安全：单主设备模式下并发活动会话不存在，清理语义与旧行为等价；只有多指自绘（`SelfDrawAllDevices`）时才出现"其它设备会话仍 InProgress"，正是要修复的场景。黑板端共用此控制器，一并修复。
* 同步更新 L1068 注释说明"仅清非活动残留层"。

### 修改B（问题5）：`Services/TimePressureInk.cs` — 主设备原生提交缺失时补自提交 + PDF 卡死自愈 + 日志

1. **兜底补提交**（核心）：`OnDeviceUpProcessed`（L823-L840）中，当 `ShouldCommitOnUp==false`（主设备、等原生收墨）且 token 有效时，把现有的 `EndSessionIfToken(deviceId, token)`（ContextIdle，静默丢弃）改为增强版：ContextIdle 回调里若该设备会话仍存在且令牌一致（说明 `StrokeCollected→FreezeFinalize` 从未消费它，原生提交没发生）→ 调 `CommitSelfDrawnStroke(deviceId)` 走 `StrokeReady` 自提交（与副设备同路径，笔锋定格由宿主 `FreezeFinalize(deviceId,…)` 完成），而不是丢弃。
   * 时序依据：`StrokeCollected` 在抬笔处理管线内先于 `OnStylusUpProcessed` 回调触发（L1296 注释），ContextIdle 更晚；正常笔画此时会话已被 `FreezeFinalize→EndSession` 消费，兜底不会触发，无双墨风险。
   * 手势/停墨路径不受影响：`AbortStroke`/`AbortStrokeKeepPrimary`/`FreezeCollectAll`+重建都先于或替代该检查结束会话（`EndSession` 后 token 校验失败即跳过）。
   * 注意 `FinalizeOrphan`（L871，抬笔包整个丢失）保持现状不补提交——那条路径 WPF 侧笔画状态未知，宁可由 `PurgeDevicesExcept` 清场也不冒双墨风险。
2. **PDF 抑制态自愈**：[MainWindow.xaml.cs](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs) `PdfView_PreviewTouchDown` 的 `count==1` 分支（L1218-L1237）：`PurgeInactiveTouches` 之后若 `_inkGestureSuppressed==true && _pdfActiveTouchIds.Count==1`（说明上一手势的触点全部失活、这是全新单指输入）→ 立即 `Dispatcher.BeginInvoke(Background, RestoreSuppressedInk)` 恢复，而不是等这次抬指。修改后第一笔即走原生收墨（RestoreSuppressedInk 同步恢复 EditingMode 绑定，先于本笔 StrokeCollected）。
   * 同时给 `PageInkCanvas_StrokeCollected` 的两个删除分支（L2285-L2293 与 `RestoreSuppressedInk` L1395-L1404）加 `ConsoleLog.Write("墨迹抑制", …)` 记录被删笔画点数与触发标志，便于后续复现定位。
3. 黑板端同款删除分支（[MW\_SimulatePressureAndInkToShape.cs L27-L35](file:///d:/Code/InkCanvasForPDF/Board/MainWindow_cs/MW_SimulatePressureAndInkToShape.cs#L27-L35)）只加同款日志，不改逻辑（用户未测黑板，避免连带改炸）。

### 修改C（问题2）：`Controls/InkToolBar.xaml.cs` + `Controls/PopupFlyAnimator.cs` — 顶部工具栏菜单向下飞出

1. `InkToolBar.xaml.cs` 加只读属性 `private bool PaletteBelow => _placementPosition is 0 or 1 or 2;`（L157 附近）。
2. 三个 `CustomPopupPlacementCallback`（L46-L52、L56-L62、L76-L82）改为按 `PaletteBelow` 分流：
   * 顶部（向下飞）：`new Point(targetSize.Width / 2 - popupSize.Width / 2, targetSize.Height + 8)`（面板顶缘悬于按钮下方 8px）；
   * 底部（现状）：保持 `-popupSize.Height - 8`。
   * `PopupPrimaryAxis.Vertical` 保留（屏幕边缘仍自动翻转）。
3. `ApplyPlacement`（L162-L168）在位置变化后无需重开菜单（Popup 打开中位置回调不会自动重算——可接受；若打开中切位置，下次打开生效）。
4. `PopupFlyAnimator.cs`：`FlyIn(Popup popup, FrameworkElement root, bool fromAbove = false)`——`fromAbove` 时初态 `TranslateTransform(0, -h)`、动画 `-h → 0`（面板从工具栏下缘向下展开）；默认参数保持黑板端所有调用点行为不变（[BoardView.xaml.cs L322-L344](file:///d:/Code/InkCanvasForPDF/Board/BoardView.xaml.cs#L322-L344) 等不改）。
5. **方向记忆，FlyOut 零调用点改动**：`PopupFlyAnimator` 内部加 `Dictionary<Popup, bool> _fromAbove`，`FlyIn` 记录方向；`FlyOut` 读取该方向决定滑出终点（`+h` 或 `-h`），未记录过则按 `+h`（旧行为）。这样 InkToolBar 内 10+ 处 `FlyOut` 调用点（L396/538/551/570-572/631/635/670/679/874/1075、InkToolBar\_ShapeDrawing L45/61）全部不用改签名。
6. `InkToolBar.xaml.cs` 三个 `FlyIn*`（L656-L707、InkToolBar\_ShapeDrawing L67-L68）传 `fromAbove: PaletteBelow`。

### 修改D（问题3）：`Services/InkCircleCursor.cs` + `Services/TouchCursorHider.cs` — 触摸时隐藏笔尖圆点光标

1. `InkCircleCursor` 加静态字段 `internal static Cursor? LastPenTipCursor;`，在 `CreatePenTip` 成功返回前赋值（[InkCircleCursor.cs L35-L56](file:///d:/Code/InkCanvasForPDF/Services/InkCircleCursor.cs#L35-L56)）。两端各自缓存重建时旧实例已被 Dispose，静态字段只存最新，无泄漏。
2. `TouchCursorHider.OnAnyQueryCursor`（[TouchCursorHider.cs L86-L92](file:///d:/Code/InkCanvasForPDF/Services/TouchCursorHider.cs#L86-L92)）在现有 Arrow/Hand 判定后追加：`_lastInputFromTouch && ReferenceEquals(e.Cursor, InkCircleCursor.LastPenTipCursor)` → `e.Cursor = Cursors.None`。
   * 效果：触摸输入时，关闭"画笔光标"后的笔尖圆点（含荧光笔长方形、毛笔斜椭圆——同一创建入口）不再显示；真实鼠标输入照常显示圆点；开"画笔光标"（系统 Pen 光标）与黑板擦光标不受影响（用户只要求去圆点）。
   * 机制依据：两端设置圆点时均 `UseCustomCursor=true`，InkCanvas 不再拦截 QueryCursor（[BoardView.xaml.cs L505](file:///d:/Code/InkCanvasForPDF/Board/BoardView.xaml.cs#L505)、[MainWindow.xaml.cs L2207](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs#L2207) 注释），WPF 常规光标更新必经进程级 QueryCursor 类处理器，单点修改即覆盖两端。

### 修改E（问题4）：默认笔粗细 5 → 7

| 文件                                                                                                 | 位置   | 改动                                                   |
| -------------------------------------------------------------------------------------------------- | ---- | ---------------------------------------------------- |
| [Models/AppSettings.cs](file:///d:/Code/InkCanvasForPDF/Models/AppSettings.cs#L204-L206)           | L206 | `DefaultPdfPenWidth = 5` → `7`，注释同步                  |
| [Board/Resources/Settings.cs](file:///d:/Code/InkCanvasForPDF/Board/Resources/Settings.cs#L29-L30) | L30  | `Defaults.PenWidth = 2.5` → `3.5`，注释改"= 滑块值一半（滑块 7）" |
| [Controls/SettingsView.xaml](file:///d:/Code/InkCanvasForPDF/Controls/SettingsView.xaml#L404)      | L404 | `DefaultPdfPenWidthValue Text="5"` → `"7"`           |
| [Controls/SettingsView.xaml](file:///d:/Code/InkCanvasForPDF/Controls/SettingsView.xaml#L601)      | L601 | `DefaultBoardPenWidthValue Text="5"` → `"7"`         |

不改：荧光笔默认粗细（用户只说"笔粗细"）、运行期记忆字段（`Canvas.PenWidth`/`InkWidth` 初值——启动即被 `ApplyDefaultMenuState` 覆盖）、档位点（PDF 已含 7）。已保存过默认值的用户不受影响（默认值只在字段未持久化时生效），属预期语义。

### 修改F（问题6）：黑板端手掌擦重建（对齐 PDF 架构），只动 `Board/MainWindow_cs/MW_TouchEvents.cs`（少量 `MW_BoardCore.cs`）

1. **手掌判定统一**：`MainWindow_TouchDown` L65 改用 `GetTouchBoundWidth(e)`（含特殊屏倍数/四边红外），与 `Main_Grid_TouchDown` 及 PDF 侧一致。
2. **手掌不计入双指手势集合**：`inkCanvas_PreviewTouchDown`（L348-L350）开头判 `bool palm = IsPalmTouchBoard(e)`（新私有方法，条件与 Main\_Grid\_TouchDown L247-L249 同源：开关+IsTouchEraseAllowed+宽度阈值），palm 时**不** `dec.Add`、直接 return（对齐 PDF L1212-L1214），消除"手掌触发停墨/丢笔/None 覆盖"。
3. **多触摸模式改手动擦（核心）**：仿 PDF 端 `_palmManualEraseDevices`/`_palmManualEraseLastPoint`/`ErasePalmSegment`（[MainWindow.xaml.cs L2554-L2663](file:///d:/Code/InkCanvasForPDF/MainWindow.xaml.cs#L2554-L2663)）在 MW\_TouchEvents 新增黑板版：
   * 字段：`Dictionary<int, Point> _boardPalmManual`（TouchDevice.Id → 上一点）、`bool _boardPalmErasing`。
   * `MainWindow_TouchDown` 手掌分支（多触摸模式时）：不再切 `EditingMode=EraseByPoint`，改为设 `EraserShape`（光标/洞同源，保留现有 `_palmEraseWidth`+`ApplyEraserCursor`）、登记设备、落点立即擦一下（`StrokeCollection.Erase` 沿线段插值，步长=洞宽/3，页面坐标=inkCanvas 坐标，画板 DisplayScale=1 无需补偿）。
   * `inkCanvas_TouchMove`（MW\_BoardCore L493）开头：设备在 `_boardPalmManual` 中 → 擦除上一帧到当前帧的线段并更新点，return。
   * 结束出口：`Main_Grid_TouchUp` 与 `inkCanvas_PreviewTouchUp` 中移除该设备、`_boardPalmErasing` 归零时复位 `_palmEraseWidth=0` + `ApplyEraserCursor()`（现有 L461-L466 逻辑复用）。擦除经 `StrokesChanged` 自然进撤销累加器，`Main_Grid_TouchUp → inkCanvas_MouseUp → FlushEraseBatch` 既有提交链不变。
   * 手动擦只擦干墨集合；手掌的湿墨会话仍由 `inkCanvas.Controller.AbortStroke(e.TouchDevice.Id)` 丢弃（保留 L74 现逻辑）。
4. **默认（非多触摸）模式保留原生 EraseByPoint 切法**（ICA 成熟行为），但 else 分支（L85-L87）加守卫：`_boardPalmErasing` 期间不把 EditingMode 切回 None/Ink（手掌还在擦时其它手指落笔不抢占模式）。
5. `Main_Grid_TouchDown`（L226，非多触摸路径）同步应用 2/4 两条（palm 判定已在 L247-L249，只需补 dec 排除与 None 守卫——dec 排除统一做在 PreviewTouchDown 一处即可覆盖两条路径）。
6. 手掌分支入口加 `ConsoleLog.Write("画板手掌擦", …)`（boundWidth/阈值/模式），真机验证时可判读命中与否。

***

## Assumptions & Decisions

* 问题1/5 的修复都落在共用 `TimePressureController`，PDF 与黑板同时受益；黑板端未实测，验证清单里两端都列。
* 问题5 采用"兜底补提交 + 卡死自愈 + 日志"组合而非赌单一根因：补提交把"湿墨有干墨无"从丢墨降级为最多无笔锋；日志留作后续定位。已接受的边界：抬笔包整体丢失（`FinalizeOrphan`）不补提交（双墨风险>丢墨风险）。
* 问题2 只改 PDF 端 `InkToolBar`；黑板工具栏恒在底部，`PopupFlyAnimator` 默认参数保证黑板行为逐字节不变。
* 问题3 只隐藏"关画笔光标"产生的笔尖形状光标；开画笔光标（系统 Pen）与黑板擦光标保留（用户原话只点名小圆点）。
* 问题4 语义=「默认选项」节默认值：只影响未改过该默认的用户与新装；已有文档记忆（view\_state）优先级更高，属既有设计。
* 问题6 决策：多触摸模式（黑板默认态）下放弃"切 EditingMode"方案、改手动擦，与 PDF 端已验证架构对齐；默认模式保留 ICA 原生切法最小改动。
* 不新建文件、不动 XAML 结构（除问题4 的两处显示文本）。

## Verification

1. **编译**：`dotnet build InkCanvasForPDF.csproj`（0 error 0 新增 warning）。
2. **问题1**（需触摸屏）：PDF 开"多指书写"→ 两三指同时落笔划圈 → 每指都有生长湿墨；抬笔后各指干墨齐全、笔锋正常。黑板开多触摸模式重复验证。
3. **问题2**：设置把墨迹栏拖到顶部 → 打开笔/橡皮/图形三个菜单 → 面板出现在按钮下方、向下飞入；关闭再点 → 向上滑出回工具栏方向。移回底部 → 行为与旧版一致。
4. **问题3**：关闭"显示画笔光标"→ 纯触摸书写后抬手 → 无圆点残留；动一下真实鼠标 → 圆点恢复。开"显示画笔光标"→ 触摸时钢笔光标行为不变；面积擦黑板擦光标不变。
5. **问题4**：删除 `Data\Settings.json`（或新装）启动 → 设置页"默认选项→笔粗细"PDF 与画板均显示 7；打开无记忆新 PDF → 落笔粗细=7 档；进黑板 → 滑块显示 7（存储 3.5）。改过设置的老用户值不被覆盖。
6. **问题5**：真机长时间书写 + 频繁双指缩放交替复现原场景 → 抬笔后不再整笔消失；error/ConsoleLog 里出现"墨迹抑制"补提交/删除日志可佐证路径。切橡皮再切回画笔验证恢复仍有效。
7. **问题6**：黑板（默认多触摸态）手掌压屏滑动 → 所过之处墨迹被擦除、书写手指照常出墨互不打断；抬掌后光标恢复笔形、下一指书写正常；关闭"手掌擦除"开关后大接触不再擦除；默认（非多触摸）态重复验证原生路径。
8. **回归重点**（共用层改动）：单指书写笔锋生长/定格、硬笔屏蔽模式（InkStyle 0/1+关压感）、双指手势停墨保留重建、手掌擦除中断湿墨（`AbortStroke(deviceId)`）四条既有链路各过一遍。
