# 管线核查BUG排查与修复记录

## 一、 文档定位与底层开发安全红线

本文档与 [`管线核查开发计划.md`](./管线核查开发计划.md) 配套分工、职责分离：
- **[`管线核查开发计划.md`](./管线核查开发计划.md)**：聚焦正向业务规则、系统四层技术架构与各阶段新增功能演进路线；
- **本文档（`管线核查BUG排查与修复记录.md`）**：专门记录开发联调与实机作业过程中发现的**程序闪退、多文档异常、底层接口缺陷、交互边界错误与性能卡顿问题**，完整保留“故障现象 → 底层根因 → 解决方案 → 关联提交（Commit）”链路，沉淀可复用的工程安全准则。

### AutoCAD 2019（.NET / ObjectARX / DirectX 11）八条标准框架红线

> [!IMPORTANT]
> 后续新增功能或维护现有模块时，应**优先遵循 AutoCAD / ObjectARX 成熟的原生框架机制**（确有框架自身未解限制、底层交互需求或显著性能收益时，再在做好边界隔离与异常恢复的前提下审慎调用操作系统级 API）：
> 1. **严格区分命令上下文（Command Context）与应用上下文（Application Context）**：浮动面板（`PaletteSet`）处于应用上下文（`DocumentManager.IsApplicationContext == true`）。面板触发全图核查、刷新及 `Editor.GetEntity` 图面交互拾取等命令级任务时，优先通过官方 `DocumentManager.ExecuteInCommandContextAsync` 切入正式命令上下文执行；轻量选集/图层操作必须使用 `AcquireDocumentLockIfNeeded` 获取文档锁、校验 `IsSameDatabase`，且**严禁在应用上下文中调用命令态专属的 `Editor.Regen()`**。
> 2. **所有非托管包装对象（`DisposableWrapper`）必须在主线程 `using` 确定性释放**：凡未加入数据库的 `DBObject`（如 `Editor.GetCurrentView()` 返回的 `ViewTableRecord`）、`SelectionSet`（`SelectImplied().Value`）、`IntegerCollection`、`ObjectIdCollection`、`IdMapping`、`ResultBuffer`，必须用 `using` 在主线程立即 `Dispose()`，避免遗留给后台 GC 终结器线程跨线程释放 ObjectARX 单线程 C++ 堆内存。
> 3. **后台数据库（`SideDatabase`）切换 `WorkingDatabase` 必须在 `Dispose()` 前恢复**：对 `new Database(false, true)` 临时修改 `HostApplicationServices.WorkingDatabase = sideDb` 时，`WorkingDatabase` 的恢复必须在 `using (sideDb)` 块**内部**的 `finally` 中完成，严禁在 `WorkingDatabase` 仍指向 `sideDb` 时先行销毁 `sideDb`。
> 4. **长任务进度与中断优先采用宿主原生 `ProgressMeter` + `HostApplicationServices.Current.UserBreak()`**：优先由 AutoCAD 原生命令上下文与 `UserBreak()`（`acedUsrBrk()`）处理命令互斥与当前窗口 `ESC` 中断，避免在宿主已有成熟机制的场景下使用 `EnableWindow(false)` 强锁主窗口句柄（易引发异常未恢复假死）或在数据库事务内无差别调用 `DoEvents()` 引发重入。
> 5. **禁止使用 `ReferenceEquals` 比较 `Document` 或 `Database` 包装器**：每次属性访问可能返回新的托管包装实例，统一通过 `UnmanagedObject` 底层指针比较（[`WorkbenchXrefManager.IsSameDatabase`](../Core/Maintenance/WorkbenchXrefManager.cs)）。
> 6. **瞬态临时图形（Transient Graphics）遵循每文档 `AcGsModel` 生命周期**：必须在 `DocumentToBeDeactivated` / `DocumentToBeDestroyed` 阶段趁所属文档仍处于活动态时执行 `EraseTransient`，且仅当 `EraseTransient` 返回 `true` 时才允许 `Dispose()`。
> 7. **渲染与切图过渡回调栈内禁止同步重入，统一交由 `Application.Idle` 空闲帧处理**：`Document.ViewChanged`、`DocumentActivated`、`CommandEnded` 回调内仅做轻量状态登记，视口瞬态更新与外部参照 `ReloadXrefs` 一律推迟至 `Application.Idle`，且禁止在 CAD 事件回调内调用同步阻塞的 `Dispatcher.Invoke`。
> 8. **全局绘制重写（`DrawableOverrule`）与数据库反应器（`AcDbDatabaseReactor`）零异常穿透**：重写载体限定于低频 `Solid` / 内存 `DBPoint`，多选自动降级原生图元；所有跨 C++ ↔ C# 边界的回调方法必须包裹最外层 `try-catch`。

---

## 二、 缺陷排查与修复台账

> [!TIP]
> 所有缺陷按 `BUG-01, BUG-02, ...` 顺序统一平级追加记录，仅通过**状态**字段区分 `✅ 已修复` 与 `🔄 待实施`，后续新增问题直接在末尾顺延编号（如 `BUG-12`），无需调整文档章节结构。

| 编号 | 状态 | 摘要 | 关联提交 |
| :--- | :---: | :--- | :--- |
| **BUG-01** | ✅ 已修复 | 空图纸或缺失图层时连续重复弹窗及未核查文档误显示默认节点 | `336b32b`、`cbea17a`、`f4fb3ff` |
| **BUG-02** | ✅ 已修复 | 多文档界面（MDI）切换后图面选择集联动失效与状态标记撤销失效 | `f27ce1b`、`357276f` |
| **BUG-03** | ✅ 已修复 | 多文档切换或非模态面板下批量翻转管线引发内存访问冲突与会话覆盖 | `8f7e14c`、`8bbd010`、`f9d9220` |
| **BUG-04** | ✅ 已修复 | 非模态面板挂载外部参照报 `eFileAccessErr`、`Database` 引用比较恒假与首次挂载图层表未刷新 | `a6e827c`、`19092d2` |
| **BUG-05** | ✅ 已修复 | 全图核查过程界面假死、右键菜单首次弹出延迟与增量刷新多余重算 | `6ceb85b`、`701cfcf`、`177ea12`、`fd84921`、`dd4f253` |
| **BUG-06** | ✅ 已修复 | 问题描述提及的本图关联句柄漏标瞬态高亮及外部参照句柄跨图撞号 | `be05ae0` |
| **BUG-07** | ✅ 已修复 | 视口滚轮缩放后瞬态线宽/标签变形及 `DirectTopmost` 模式下句柄文字强制变蓝 | `7fe4921` |
| **BUG-08** | ✅ 已修复 | 全局绘制重写挂载于 `Polyline` 导致大图重生成（`REGEN`）卡顿 | `2c8770c` |
| **BUG-09** | ✅ 已修复 | 表格单元格空白区悬停提示触发盲区与点击宽列自动向右横跳滚动 | `ffc90fd` |
| **BUG-10** | ✅ 已修复 | 首次打开新目录图纸卡顿及 `REFPATHTYPE=1` 相对路径外部参照自动重载漏判 | `f85b694`、`3f4a275` |
| **BUG-11** | ✅ 已修复 | 多文档切换与瞬态图形滚轮缩放无提示闪退、非托管释放遗漏及 CAD 上下文框架加固 | `8ebd89f`、`79cc95d`、`ba96b70`、`0c8c94d` |
| **BUG-12** | ✅ 已修复 | 退化零长度/单点管线（如 `Handle=184`）双击无法跳转定位及图面无瞬态定位标靶 | `b0d6625` |
| **BUG-13** | ✅ 已修复 | `CHKATTR` 关联标注 / `CHKCUR` 移层后未实时联动重评 `CHKRULE` 行及无模式面板调用刷新焦点挂起 | `52aca8b` |
| **BUG-14** | ✅ 已修复 | 导出 DWG 切换 `WorkingDatabase` 引发源图视口变色与 `DBMOD` 脏标记，以及切图激活同步加载卡顿 | `c715ea0`、`4355be8` |
| **BUG-15** | ✅ 已修复 | AutoCAD 宿主忽略插件 DLL `bindingRedirect` 导致 `netstandard2.0` 依赖库加载旧版 `System.Buffers` 失败 | `34fed7a` |
| **BUG-16** | ✅ 已修复 | `CHKATTR` 关联标注与 `CHKFLOW` 指定箭头持久化后关图重开无法回显反悔，且文字关联与 `ws` 块共用 `PIPE_CHECK_LINK` 易互覆盖 | `a5423a8` |
| **BUG-17** | ✅ 已修复 | 多核查规则命中同一管线（如 `120` 同属 `CHKFLOW` 与 `CHKATTR`）时跨节点选中状态互相污染且瞬态高亮残留串扰 | `6f06e50` |
| **BUG-18** | ✅ 已修复 | CAD 原生编辑（`TEXTEDIT` + `ESC`、`Ctrl+1` 特性面板、图层改层等）未自动触发增量核查及属性编辑面板联动刷新 | `482193c` |
| **BUG-19** | ✅ 已修复 | `CHKATTR` 检出不规范文字标注（如 `120`）或多标管径冲突（如 `259`）时，`PIPEATTR` 误将暂取首管径自动识别并归入【待更新】而非【待核查】 | `f9dd578` |
| **BUG-20** | ✅ 已修复 | 插件撤销栈与 AutoCAD 原生 Undo/Redo 双轨冲突导致 CAD 原生撤销/重做偶发失效吞刷新，以及增量核查重读上版 DWG 与属性树全量重建引起卡顿 | `b630d8f` |
| **BUG-21** | ✅ 已修复 | `一键修复：翻转管线流向` 误露到 `CHKFLOW` 已修复回显行（如 `25C`）及 `CHKQUAL` 成果质量核验行（5.3 长度漂移 / 5.5 属性不合规） | `a121c75` |
| **BUG-22** | ✅ 已修复 | `CHKATTR` 孤立/超距/多余文字标注行（样图 `13E, AD, B6, CA`）缺少右键一键删除与从文字反绑管线修复入口 | `8a30b6a` |
| **BUG-23** | ✅ 已修复 | `CHKRULE` `E001` 非圆管（样图 `1D1` 矩形渠箱 `3000x3000`）与 `E005` 零候选三方冲突文案提示“手工选定方案”但右键无入口 | `631f375` |

---

### BUG-01：空图纸或缺失图层时连续重复弹窗及未核查文档误显示默认节点
- **状态**：✅ 已修复
- **关联提交**：`336b32b`、`cbea17a`、`f4fb3ff`
- **故障现象**：在空白图纸或缺少目标图层的新图纸中执行全量核查时，各个子规则各自独立报错导致连续弹出 3 个模态提示框；打开尚未执行核查的新文档时，左侧导航树默认残留“流向箭头核查”节点及模拟测试数据，误导用户以为已执行过该项任务。
- **根因分析**：前置校验分散在各子服务内部，缺乏顶层快速失败（Fail-Fast）汇总拦截；视图模型初始化时硬编码注入了默认规则分类节点。
- **修复方案**：
  1. 在 [`CheckPipelineCoordinator.cs`](../Core/CheckPipelineCoordinator.cs) 建立顶层统一前置预核查，空图纸或缺失核心图层时合并为单次提示并立即中止后续跨图比对；
  2. 移除视图初始化模拟数据，未执行核查的文档统一展示无子节点的轻量提示项 `暂未执行核查`，并在底部状态栏给出明确操作引导。

### BUG-02：多文档界面（MDI）切换后图面选择集联动失效与状态标记撤销失效
- **状态**：✅ 已修复
- **关联提交**：`f27ce1b`、`357276f`
- **故障现象**：
  1. 打开多张 DWG 标签页并来回切换后，在 CAD 图面点选管线不再联动高亮核查面板对应行；
  2. 在右键菜单将记录标记为“已忽略 / 待复核”后，焦点回到 CAD 绘图区按下 `Ctrl+Z` 无法撤销刚才的状态修改。
- **根因分析**：
  1. [`CadSelectionSyncBehavior.cs`](../Core/CadBehaviors.cs) 仅在控件初次加载时订阅了首个文档的 `ImpliedSelectionChanged`，未监听 `DocumentManager.DocumentActivated` 动态重绑新激活文档；
  2. 纯内存状态标记不写入 DWG 数据库，焦点回到 CAD 视口后 `Ctrl+Z` 触发的是宿主原生 `U` 命令而非面板快捷键。
- **修复方案**：
  1. 在 `CadSelectionSyncBehavior` 中监听 `DocumentActivated` 自动解绑旧文档并重绑新活动文档的选择集事件；
  2. 在 [`Database.cs`](../Utils/Database.cs) 监听宿主 `U / UNDO / REDO / MREDO` 命令结束事件，桥接驱动当前会话的 `HybridUndoRedoManager`（带 300ms 去重防抖保护）。

### BUG-03：多文档切换或非模态面板下批量翻转管线引发内存访问冲突（Access Violation）与会话覆盖
- **状态**：✅ 已修复
- **关联提交**：`8f7e14c`、`8bbd010`、`f9d9220`
- **故障现象**：
  1. 在非模态面板右键执行“翻转管线流向”或跨文档切换后执行翻转时，偶发 `System.AccessViolationException` 崩溃；
  2. 先后运行多项单项核查规则时，后跑的规则覆盖清空了前序规则结果，或前置条件拦截时误清空了当前文档已有的核查列表。
- **根因分析**：
  1. 在非模态面板（Application Execution Context）及存在瞬态图形/夹点的状态下直接调用 `doc.Editor.Regen()`（底层调用 `ads_regen()` 重建全图显示列表）极易引发非托管内存访问冲突；
  2. 命令行入口与面板按钮未走同一套会话合并管线，增量刷新时误将全表状态重置。
- **修复方案**：
  1. 在 [`UndoRedoManager.cs`](../Core/UndoRedoManager.cs) 的 `ReverseCurveOperation` 中废弃 `Editor.Regen()`，改用局部安全的 `Entity.RecordGraphicsModified(true)` 配合 `QueueForGraphicsFlush`、`FlushGraphics` 与 `UpdateScreen`；
  2. 统一命令行与面板的单项核查调度入口，按 `RuleId` 独立合入 [`DocumentCheckSession.cs`](../Core/DocumentCheckSession.cs)，前置条件不满足时安全返回而不破坏既有会话数据。

### BUG-04：非模态面板挂载外部参照报 `eFileAccessErr`、`Database` 引用比较恒假与首次挂载图层表未刷新
- **状态**：✅ 已修复
- **关联提交**：`a6e827c`、`19092d2`
- **故障现象**：
  1. 从主面板点击确认数据源或切换底图时抛出 `eLockViolation` / `eFileAccessErr`，且多文档判断偶发失灵；
  2. 首次自动挂载 `REF_上版数据` 与 `REF_勘测数据` 后，原生图层管理器或视口未能立即显示新增外部参照图层。
- **根因分析**：
  1. 代码中使用 `object.ReferenceEquals(doc.Database, hostDb)` 判断是否为当前打开文档，而 AutoCAD .NET 每次读取 `doc.Database` 都会分配新包装实例导致比较恒为 `false`，进而漏加 `DocumentLock`；
  2. 非命令上下文挂载外部参照后未显式通知当前文档同步图层表状态。
- **修复方案**：
  1. 在 [`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs) 中封装基于 `UnmanagedObject` 指针比较的 `IsSameDatabase` 与按需自动加锁的 `AcquireDocumentLockIfNeeded`，同时启用 `XLOADCTL = 2`（副本按需加载）避免多标签页打开同一参考文件时的文件锁冲突；
  2. 首次挂载或重载外部参照后自动调用 `ApplyCurDwgLayerTableChanges()` 与视口刷新。

### BUG-05：全图核查过程界面假死、右键菜单首次弹出延迟与增量刷新多余重算
- **状态**：✅ 已修复
- **关联提交**：`6ceb85b`、`701cfcf`、`177ea12`、`fd84921`、`dd4f253`
- **故障现象**：数千条管线核查期间界面无响应；在表格行首次点击右键时菜单滞后弹出；修改单根管线后触发了所有已激活规则的全量重算。
- **根因分析**：长循环未做时间片节流进度反馈；右键菜单每次打开时重复解析合并 XAML 主题资源字典；增量刷新未按受影响规则分流。
- **修复方案**：接入带 `>= 40ms` 刷新节流（Throttle）的系统进度条；静态缓存深浅双主题资源字典确保右键菜单零延迟弹出；为搜索框增加输入防抖（Debounce），并在 `PaletteRefreshManager` 中按 `RuleId` 分组记录受影响 `ObjectId`，仅重算真正关联的核查规则。

### BUG-06：问题描述提及的本图关联句柄漏标瞬态高亮及外部参照句柄跨图撞号
- **状态**：✅ 已修复
- **关联提交**：`be05ae0`
- **故障现象**：多段共标或 `CHKRULE` 占锁冲突问题行的描述文本中提到了相邻占用管线句柄（如 `[102]`、`A[A1]`），但单选该行时图面未高亮该对照管线；同时文本正则提取句柄时偶发把外部参照句柄当成本图实体误高亮。
- **根因分析**：对照管线此前未放入 `RelatedObjectIds`（为避免在图面点选正常管线时反向跳到异常行）；正则回退提取未校验实体所属空间及外部参照前缀。
- **修复方案**：在 [`CheckIssueItem.cs`](../Models/CheckIssueItem.cs) 中新增专用的 `PeerReferenceObjectIds` 字段承载对照参考图元（仅参与正向瞬态高亮与句柄标注，不污染反向选择索引），并在正则提取时严格限定本图模型空间（`ModelSpace`）且剔除 `B[...] / C[...] / ws[...]` 外部参照句柄前缀。

### BUG-07：视口滚轮缩放后瞬态线宽/标签变形及 `DirectTopmost` 模式下句柄文字强制变蓝
- **状态**：✅ 已修复
- **关联提交**：`7fe4921`
- **故障现象**：单选核查行显示 `3px` 高亮框与句柄气泡标签后，滚动鼠标滚轮放大或缩小图纸，线宽与标签跟着一起变粗变大或缩成一团；且无论为标签指定青色、绿色还是橙色，句柄文字一律变成深蓝色。
- **根因分析**：
  1. AutoCAD 2019 的硬件图形系统（`AcGs`）在二维线框视觉样式下默认缓存瞬态图元显示列表，未声明视口依赖属性时缩放不会重新求值像素比例；
  2. AutoCAD 2019 在 `TransientDrawingMode.DirectTopmost` 渲染模式下存在底层缺陷：`AcGiViewportGeometry.Text()` 会忽略 `SubEntityTraits.TrueColor` 强制渲染为蓝色。
- **修复方案**：在 [`TransientHandleBadgeDrawable.cs`](../Utils/TransientHandleBadgeDrawable.cs) 的 `SetAttributes` 中声明 `ViewDependentViewportDraw | RegenDraw` 并在视口高度（`VIEWSIZE`）变化时刷新瞬态图元；弃用 `Geometry.Text()`，改为基于 `Geometry.Polygon()` 绘制 `1.7px` 屏幕恒定粗细的矢量字符笔画，实现各角色真彩色 100% 精准一致。

### BUG-08：全局绘制重写挂载于 `Polyline` 导致大图重生成（`REGEN`）卡顿
- **状态**：✅ 已修复
- **关联提交**：`2c8770c`
- **故障现象**：加载含数千条多段线的勘测/新版图纸后，执行 `REGEN` 或全局缩放时帧率明显下降；按住 `Shift` 批量多选几十行时视口缩放变慢。
- **根因分析**：`TransientScreenGeometryOverrule` 最初注册在 `RXObject.GetClass(typeof(Polyline))` 上，导致全图重生成时 AutoCAD C++ 内核需对成千上万条持久化管线逐一跨边界回调 C# `IsApplicable`。
- **修复方案**：将屏幕恒定线宽重写载体切换至市政管网图中数量几乎为零的冷门二维实心图元 `Solid`（使全图 `REGEN` 对持久化多段线实现零回调开销）；同时实施分级策略——仅单选 1 行时启用精细 `Solid` 屏幕恒定宽与句柄标签，多选 `>= 2` 行时自动降级为原生轻量 `Line / Circle` 瞬态图元。

### BUG-09：表格单元格空白区悬停提示触发盲区与点击宽列自动向右横跳滚动
- **状态**：✅ 已修复
- **关联提交**：`ffc90fd`
- **故障现象**：鼠标移入较宽单元格右侧空白处时不弹出问题详情与解决方案提示卡；鼠标单击最后一列“问题描述”时，表格会自动向右剧烈横向滚动导致左侧编号与状态列被挤出视野。
- **根因分析**：`ToolTip` 原先绑定在内部紧凑 `TextBlock` 而非外层整格 `DataGridCell` 上；WPF `DataGridCell` 获得焦点时默认触发 `RequestBringIntoView` 试图将超宽列完整滚入水平视口。
- **修复方案**：在 [`ucMainCheckWindow.xaml`](../Forms/ucMainCheckWindow.xaml) 与 [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 中将 `ToolTip` 提升至 `DataGridCell` 样式并移除阴影渲染开销；事件拦截 `DataGridCell.RequestBringIntoView`，鼠标点击时彻底禁止自动横向偏移，仅保留键盘上下键切换行时的纯纵向滚动并锁定 `HorizontalOffset`。

### BUG-10：首次打开新目录图纸卡顿及 `REFPATHTYPE=1` 相对路径外部参照自动重载漏判
- **状态**：✅ 已修复
- **关联提交**：`f85b694`、`3f4a275`
- **故障现象**：
  1. 首次打开一个从未打开过的新项目目录下的 `新版数据.dwg` 时，AutoCAD 出现明显停顿；
  2. 在另一标签页或外部 CAD 进程修改保存 `上版数据.dwg` 后切回主图时，偶发外部参照未自动重载更新。
- **根因分析**：
  1. [`DataSourceService.cs`](../Core/DataSource/DataSourceService.cs) 原先将 `Config.json` 历史记忆路径排在同目录探测之前，打开新目录图纸时会先去读取旧目录（甚至失效网络盘）大文件，且切换文档查询参考底图状态时全量遍历了整个模型空间（`ModelSpace`）；
  2. AutoCAD 2019 默认系统变量 `REFPATHTYPE = 1` 将同目录外部参照保存为相对路径（如 `.\上版数据.dwg`），直接使用 `Path.GetFullPath(btr.PathName)` 会相对进程工作目录而非宿主 DWG 目录解析，导致找不到文件指纹而跳过重载。
- **修复方案**：
  1. 将外部数据源探测优先级调整为“当前激活图纸同目录 → `Config.json` 历史记忆路径 → 工作区默认目录”，并将底图状态查询重构为基于 `BlockTableRecord.GetBlockReferenceIds(true, false)` 的单事务 `O(1)` 反查；
  2. 在 [`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs) 中新增 `ResolveXrefFullPath(hostDb, btr)`，优先读取已解析 `XrefDatabase.Filename` 并相对 `hostDb.Filename` 所在目录还原绝对路径。

---

### BUG-11：多文档切换与瞬态图形滚轮缩放无提示闪退、非托管释放遗漏及 CAD 上下文框架加固
- **状态**：✅ 已修复
- **关联提交**：`8ebd89f`、`79cc95d`、`ba96b70`、`0c8c94d`

#### 1. 故障现象与复现场景
- **典型复现路径**：同时打开 `新版数据.dwg` 与 `上版数据.dwg` 两张图纸 → 对两份数据分别执行 `CHKATTR` 核查 → 在核查列表中任意单击选中一行数据（图面显示瞬态高亮框与句柄标签）→ 滚动鼠标滚轮进行视口缩放 → **AutoCAD 没有任何弹窗提示直接强制退出进程**。

#### 2. 为什么没有任何报错弹窗？（底层崩溃机理）
在 AutoCAD 2019（`.NET Framework 4.7.2` + `ObjectARX C++` + `DirectX 11 AcGs` 硬件加速图形系统）环境下，常规 C# `try-catch` 只能捕获托管异常；一旦在底层 C++ 图形内核（`AcGs` / `AcGi`）或数据库内核中发生**非托管内存访问冲突（Access Violation, `0xC0000005`）**、**释放后重用（Use-After-Free）**或**显示列表（Display List）渲染中途重入损坏**，将触发操作系统级的**损坏状态异常（Corrupted State Exception, CSE）**，绕过托管异常捕获直接终止 `acad.exe` 进程。

```mermaid
flowchart TD
    subgraph Path1 ["致命路径 1：多文档切换错删瞬态对象留下悬空指针 (Use-After-Free)"]
        p1_1["1. 在图纸 A 选中核查行<br/>注册瞬态 Solid / DBPoint 到图纸 A 的 AcGsModel"]
        p1_2["2. 切换到图纸 B 标签页<br/>MdiActiveDocument 已变为图纸 B 后触发 DocumentActivated"]
        p1_3["3. 调用 CurrentTransientManager.EraseTransient(d)<br/>实际作用于图纸 B，返回 false 未擦除图纸 A 缓存"]
        p1_4["4. 紧接着无条件调用 d.Dispose()<br/>直接释放图纸 A 仍持有的 C++ 实体内存"]
        p1_5["5. 切回或在视口滚轮缩放重绘<br/>AcGs 解引用已释放虚函数表 → 0xC0000005 瞬间无弹窗闪退"]
        p1_1 --> p1_2 --> p1_3 --> p1_4 --> p1_5
    end

    subgraph Path2 ["致命路径 2：滚轮缩放渲染中途同步重入刷新"]
        p2_1["1. 滚动鼠标滚轮连续缩放<br/>每秒密集触发数十次 Document.ViewChanged"]
        p2_2["2. 视口矩阵更新中途同步回调 OnActiveDocumentViewChanged<br/>循环调用 tm.UpdateTransient(d) 打断正在遍历的显示列表"]
        p2_3["3. 高频回调 ViewportDraw<br/>每帧新建上百个非托管 Point3dCollection + 极端比例退化几何"]
        p2_4["4. DirectX 11 显示列表竞争损坏 / 三角剖分器异常<br/>绕过托管 try-catch → 瞬间无弹窗闪退"]
        p2_1 --> p2_2 --> p2_3 --> p2_4
    end
```

#### 3. 全链路框架级排查清单与标准解决方案（覆盖闪退、假死、卡顿、崩溃四大类共 12 项）

##### （1）非托管包装器确定性释放与瞬态渲染生命周期（消除 C++ `0xC0000005` 闪退）

- **【P0-1 · 必现闪退点】多文档共用静态瞬态列表导致跨文档擦除失败与释放后重用（Use-After-Free）**
  - **代码位置**：[`GraphicManager.cs`](../Utils/GraphicManager.cs)（`_tempGraphics`、`_viewResponsiveGraphics`、`ClearAuxiliaryGraphics`）、[`IPaletteControl.cs`](../Core/IPaletteControl.cs)
  - **根因**：违反 AutoCAD 每文档独立 `AcGsModel` 模型。`DocumentActivated` 触发时活动文档已变为新图 B，用图 B 的 `CurrentTransientManager` 擦除图 A 的瞬态对象返回 `false`，随后无条件调用 `d.Dispose()` 直接销毁了图 A 仍引用的 C++ 对象；且关图仅订阅了 `DocumentDestroyed`（过晚）。
  - **标准框架修法**：
    1. 按宿主文档（`Database.UnmanagedObject`）分桶管理瞬态对象；
    2. 订阅标准事件 `DocumentCollection.DocumentToBeDeactivated`（切离旧图前）与 `DocumentToBeDestroyed`（关闭旧图前），趁所属文档仍处于活动态时精准执行 `EraseTransient`；
    3. 严格遵守 `EraseTransient` 返回值契约：仅当返回 `true` 时才调用 `Dispose()`，绝不留后台悬空指针；
    4. **切回原图保持完全一致**：离开前在 [`DocumentCheckSession.cs`](../Core/DocumentCheckSession.cs) 保存当前选中树节点与选中行 `IssueId`，切回后自动恢复选中并在 `Application.Idle` 空闲帧自动重绘瞬态高亮（`isZoomTo: false`，不改变当前视口缩放比例与视野）。

- **【P0-2 · 滚轮缩放闪退点】`ViewChanged` 渲染栈内同步重入 `UpdateTransient` 及 `ViewportDraw` 极端缩放退化几何**
  - **代码位置**：[`GraphicManager.cs`](../Utils/GraphicManager.cs)（`EnsureViewChangedHooked`、`OnActiveDocumentViewChanged`）、[`TransientHandleBadgeDrawable.cs`](../Utils/TransientHandleBadgeDrawable.cs)
  - **根因**：① 使用 `ReferenceEquals(_viewSubscribedDoc, activeDoc)` 比较文档包装器不可靠，且在 `Document.ViewChanged` 渲染半途同步循环调用 `UpdateTransient` 打断 DirectX 11 显示列表更新；② `ViewportDraw` 绘制矢量字每笔新建一个 `Point3dCollection`（单帧上百次非托管分配触发高频 GC）；③ 极端缩放比例下可能产出 `NaN / Infinity` 或共线零面积四边形传入 `vd.Geometry.Polygon()` 导致三角剖分器崩溃。
  - **标准框架修法**：
    1. `ViewChanged` 仅置位轻量标记并单次挂载标准 `Application.Idle`，待单帧渲染完全退出 C++ 栈后再合并调用 `UpdateTransient`；
    2. 单次 `ViewportDraw` 内复用单个 `using (var pts = new Point3dCollection())`（每次 `.Clear()` 重填），提交 `Polygon` 前校验坐标有限性与最小面积，并为 `Overrule` 全部重写方法补齐 `IsDisposed` 与 `try-catch`。

- **【P0-3 · 随机延迟闪退大雷】多处 `DisposableWrapper`（`ViewTableRecord`、`IntegerCollection`、`SelectionSet` 等）未 `Dispose` 导致 GC 后台线程跨线程释放 C++ 堆，及 `SideDatabase` 销毁顺序颠倒**
  - **代码位置**：
    - [`GeometryHelper.cs`](../Geometry/GeometryHelper.cs) 第 176 行：`ed.GetCurrentView()` 返回的 `ViewTableRecord`（`DBObject`）从未 `Dispose()`，且空 `Extents3d` 未校验 `MaxPoint >= MinPoint` 可产生 `-2.3e20` 负视口宽度；
    - [`GraphicManager.cs`](../Utils/GraphicManager.cs) 第 75、184、226 行：每次添加、缩放刷新、擦除瞬态均裸建 `new IntegerCollection()` 未 `Dispose()`；
    - [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 第 6290 行、[`ReversePolyline.cs`](../Commands/ReversePolyline.cs) 第 62/85 行、[`UnifiedMenuCommands.cs`](../Commands/UnifiedMenuCommands.cs) 第 366 行：`SelectImplied() / GetSelection()` 返回的 `SelectionSet` 未 `Dispose()`（后台线程跨线程调 `acedSSFree` 且泄漏 AutoCAD 128 个选择集配额）；
    - [`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs) 第 874 行（`GetBlockReferenceIds`）、[`UndoRedoManager.cs`](../Core/UndoRedoManager.cs) 第 759/906 行、[`AttributeLinkAdapter.cs`](../Core/Maintenance/AttributeLinkAdapter.cs) 第 288/289/469 行：`ObjectIdCollection` 与 `IdMapping` 未 `using` 释放；
    - [`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs) 第 623～633 行：`using (var sideDb = new Database(false, true))` 内部设置 `WorkingDatabase = sideDb`，却在 `sideDb.Dispose()` **之后**才恢复原 `WorkingDatabase`！
  - **标准框架修法**：
    1. 为上述全部 `ViewTableRecord`、`SelectionSet`、`IntegerCollection`、`ObjectIdCollection`、`IdMapping` 补齐 `using` 主线程确定性释放，并在 `ZoomToExtents` 中严格校验包围盒有限且 `Max >= Min`；
    2. 在 `ExecuteWithUnloadedXref` 的 `using (sideDb)` **内部**加 `try / finally` 先将 `HostApplicationServices.WorkingDatabase` 恢复为有效主库，再退出 `using` 销毁 `sideDb`。

---

##### （2）AutoCAD 执行上下文规范（消除主窗口假死、锁违例与 `Regen` 崩溃，清退操作系统补丁）

- **【P0-4 · 假死与崩溃隐患】清退 `CadBase` 中的 `user32.dll` 锁窗口与 `DoEvents` 补丁，面板重型命令与交互拾取回归官方 `ExecuteInCommandContextAsync` + `UserBreak()`**
  - **代码位置**：[`CadBase.cs`](../Core/CadBase.cs)（`WINAPI.EnableWindow`、`GetAsyncKeyState`、`Application.DoEvents`）、[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs)（工具栏核查/刷新按钮、`ExecutePickTextAnnotationToLink`）
  - **根因**：
    1. 浮动面板处于应用上下文（`IsApplicationContext == true`），点击工具栏【一键基础核查】【单项核查】【刷新】及右键【图面拾取标注关联...】（调 `Editor.GetEntity`）时未切入正式命令上下文；
    2. 为防止重入，早期代码在 `CadBase.cs` 中使用了 Win32 `EnableWindow(cadHandle, false)` 强行冻结 CAD 主窗口（一旦异常未恢复或弹窗父句柄不匹配会导致 CAD 永久假死点不动）、`GetAsyncKeyState(VK_ESCAPE)` 全局按键轮询（在其他软件按 `ESC` 也会误停 CAD 任务）及事务内 `WinForms.Application.DoEvents()`（把滚轮和点击放进未提交事务）。
  - **标准框架修法**：
    1. **重型命令与交互拾取切入正式命令上下文**：当面板在交互环境（`DocumentManager.IsApplicationContext && !IsHeadless`）触发全量核查、单项核查、规则刷新或图面拾取文字标注时，统一通过 AutoCAD 2019 官方 `DocumentManager.ExecuteInCommandContextAsync` 执行——由 AutoCAD 内核原生管理命令锁、命令行互斥与交互拾取（无界面命令行测试仍同步直跑，100% 兼容既有测试）；
    2. **移除 `user32.dll` 补丁，改用原生 `HostApplicationServices.Current.UserBreak()`**：删除 `WINAPI.EnableWindow` 与 `GetAsyncKeyState`，在 `ProgressContext` 中使用 AutoCAD 原生 `ProgressMeter` + `HostApplicationServices.Current.UserBreak()`（底层 `acedUsrBrk()`，仅响应发往当前 CAD 进程的 `ESC` 并通过宿主自有过滤器维护状态栏刷新，不放行鼠标点击与滚轮重入），同时补齐 `CadBase.Run` 的 `context.Dispose()`。

- **【P1-1】非模态应用上下文误调命令态专属 `Editor.Regen()` 及锁获取/跨库校验不统一**
  - **代码位置**：[`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs)（第 1396 行 `TryApplyLayerTableChangesAndRefresh`、第 575 行已打开 MDI 分支）、[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs)（`ZoomToSelectedRow`、`ClearCadSelection`）、[`SelectByHandle.cs`](../Commands/SelectByHandle.cs)、[`UndoRedoManager.cs`](../Core/UndoRedoManager.cs)（9 处裸调 `doc.LockDocument()`）
  - **根因**：在浮动面板点击【参考底图 ▾】灯泡时处于应用上下文，直接调 `Editor.Regen()`（底层 `ads_regen()`）遇到瞬态/夹点极易触发内存冲突；`ZoomToSelectedRow` / `SelectByHandles` 未加文档锁且未校验 `IsSameDatabase(id.Database, doc.Database)`；`UndoRedoManager` 直接调 `doc.LockDocument()` 未判断当前是否已在命令写锁内。
  - **标准框架修法**：
    1. 在 `TryApplyLayerTableChangesAndRefresh` 中判断 `DocumentManager.IsApplicationContext`：应用上下文下仅调 `ApplyCurDwgLayerTableChanges() + QueueForGraphicsFlush() + FlushGraphics() + UpdateScreen()`，绝不调 `Regen()`；
    2. 将 `ZoomToSelectedRow`、`ClearCadSelection`、`SelectByHandles` 及 `UndoRedoManager` 全部统一收敛至 `WorkbenchXrefManager.AcquireDocumentLockIfNeeded`（已持锁则自动复用不重复嵌套），补齐 `CommandInProgress` 判断与 `IsSameDatabase` 跨库 `ObjectId` 过滤；后台改写已打开 MDI 文档前先清理其瞬态与预选集。

---

##### （3）多文档切换空闲态调度、异步无死锁通信与全局异常隔离

- **【P1-2】`DocumentActivated` 切图过渡期同步 `ReloadXrefs` 与 CAD 反应器内同步阻塞 `Dispatcher.Invoke`**
  - **代码位置**：[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs)（`SwitchActiveDatabase`、`palCheckPipe`）、[`CadBehaviors.cs`](../Core/CadBehaviors.cs)（`Editor_ImpliedSelectionChanged`）、[`IPaletteControl.cs`](../Core/IPaletteControl.cs)
  - **标准框架修法**：
    1. `SwitchActiveDatabase` 内仅切换内存会话并恢复目标图纸记忆的选中行，将“外部参照指纹检测与 `ReloadXrefs`”及“选中行瞬态高亮恢复重绘”统一合并到 `Application.Idle` 空闲帧执行；
    2. 移除 `Editor_ImpliedSelectionChanged` 等事件内的同步阻塞 `Dispatcher.Invoke`，主线程（`CheckAccess() == true`）直接执行、跨线程统一走非阻塞 `Dispatcher.BeginInvoke`，消除跨线程互等死锁隐患。

- **【P1-3】`AcDbDatabaseReactor` 回调边界异常隔离、回退入口空闲延迟与 `PluginStartup` 标准卸载清理**
  - **代码位置**：[`Database.cs`](../Utils/Database.cs)、[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs)（`ExecuteUndo / Redo`）、[`System.cs`](../Utils/System.cs)
  - **标准框架修法**：
    1. 保持现有 `HybridUndoRedoManager` 业务逻辑不变：在 `ExecuteUndo / Redo` 前清瞬态并加 `try-catch`，`Doc_CommandEnded` 桥接撤销推迟至 `Application.Idle`；
    2. 为 `OnObjectModified / Erased / Appended` 全部包裹最外层 `try-catch` 记录 NLog，修复 `Utils.Database` 无文档构造空指针；
    3. 在 `PluginStartup.Initialize()` 挂载全局未捕获异常日志写入保存（立即 `LogManager.Flush()`），在 `Terminate()` 清理全部瞬态对象并注销 `DrawableOverrule`。

---

#### 4. 分步原子化修复实施记录（共 4 个纯正 CAD 框架规范原子提交，全部通过 `0 Error, 0 Warning` 及 7 组 `237 / 237` 自动化回归）

| 步骤 | 提交哈希 | Commit 标题 | 覆盖编号 | 核心改动范围与验证结果 |
| :--- | :---: | :--- | :--- | :--- |
| **Step 1** | `8ebd89f` | `fix(core): 按文档隔离瞬态图形生命周期并将滚轮缩放刷新改为空闲合并执行` | `P0-1`, `P0-2` | 修改 [`GraphicManager.cs`](../Utils/GraphicManager.cs)、[`TransientHandleBadgeDrawable.cs`](../Utils/TransientHandleBadgeDrawable.cs)、[`IPaletteControl.cs`](../Core/IPaletteControl.cs) 与 [`Test_Maintenance_Execute.cs`](../Tests/Cad.Plugin/Test_Maintenance_Execute.cs)：按文档分桶管理瞬态对象、挂载 `DocumentToBeDeactivated / DocumentToBeDestroyed` 前置擦除、严守 `EraseTransient` 返回值契约；`ViewChanged` 改 `Application.Idle` 合并刷新；复用 `Point3dCollection` 与静态空 `IntegerCollection`、校验极端缩放非退化坐标并补齐 `Overrule` 全方法 `try-catch`。 |
| **Step 2** | `79cc95d` | `fix(core): 补齐非托管包装对象确定性释放并修复后台数据库WorkingDatabase恢复顺序` | `P0-3` | 修改 [`GeometryHelper.cs`](../Geometry/GeometryHelper.cs)、[`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs)、[`UndoRedoManager.cs`](../Core/UndoRedoManager.cs)、[`AttributeLinkAdapter.cs`](../Core/Maintenance/AttributeLinkAdapter.cs)、[`ReversePolyline.cs`](../Commands/ReversePolyline.cs)、[`UnifiedMenuCommands.cs`](../Commands/UnifiedMenuCommands.cs)、[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs)、[`ucMatchArrowResult.xaml.cs`](../Forms/ucMatchArrowResult.xaml.cs) 与 [`Test_Check_Plan.cs`](../Tests/Cad.Plugin/Test_Check_Plan.cs)：为 `GetCurrentView`（`ViewTableRecord` + 空包围盒校验）、`SelectImplied / GetSelection`（`SelectionSet`）、`GetBlockReferenceIds`、`ObjectIdCollection`、`IdMapping` 全面补齐 `using` 主线程确定性释放；修正 `SideDatabase` 在 `Dispose` 前恢复 `WorkingDatabase`。 |
| **Step 3** | `ba96b70` | `fix(core): 遵循CAD命令上下文与UserBreak原生机制重构面板调度与切图空闲恢复` | `P0-4`, `P1-1`, `P1-2` | 修改 [`CadBase.cs`](../Core/CadBase.cs)、[`DocumentCheckSession.cs`](../Core/DocumentCheckSession.cs)、[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs)、[`SelectByHandle.cs`](../Commands/SelectByHandle.cs)、[`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs)、[`UndoRedoManager.cs`](../Core/UndoRedoManager.cs) 与 [`Test_Maintenance_Execute.cs`](../Tests/Cad.Plugin/Test_Maintenance_Execute.cs)：移除 `user32.dll` `EnableWindow` / `GetAsyncKeyState` 与事务内 `DoEvents()`，改用原生 `HostApplicationServices.Current.UserBreak()` + `ProgressMeter`；面板核查/刷新/图面拾取切入官方 `ExecuteInCommandContextAsync`；应用上下文禁用 `Editor.Regen()`，统一 `AcquireDocumentLockIfNeeded` 与 `IsSameDatabase`；实现切图记忆树节点/选中行/筛选模式并在 `Application.Idle` 空闲态自动重载底图与无感重绘瞬态高亮。 |
| **Step 4** | `0c8c94d` | `fix(core): 补齐数据库反应器与回退入口异常隔离并完善插件生命周期日志与卸载清理` | `P1-3`, `P1-2(Dispatcher)` | 修改 [`Database.cs`](../Utils/Database.cs)、[`CadBehaviors.cs`](../Core/CadBehaviors.cs)、[`IPaletteControl.cs`](../Core/IPaletteControl.cs)、[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 与 [`System.cs`](../Utils/System.cs)：消除事件回调内同步阻塞 `Dispatcher.Invoke`；为数据库反应器与回退入口补齐异常隔离与 `Idle` 延迟；在 `PluginStartup` 注册全局异常 NLog 写入与 `Terminate` 卸载清理；全套 7 组自动化测试 `237 / 237 PASS`。 |

---

### BUG-12：退化零长度/单点管线（如 `Handle=184`）双击无法跳转定位及图面无瞬态定位标靶
- **状态**：✅ 已修复
- **关联提交**：`b0d6625`
- **故障现象**：在核查列表中双击退化为单个点/零长度的规划管线（如新版数据 `Handle=184`）时，CAD 视口没有任何跳转反应，定位到图纸功能失效；即使手动平移到该坐标附近，因图元长度为 0 也缺乏显眼的瞬态定位标靶。
- **根因分析**：
  1. [`GeometryHelper.cs`](../Geometry/GeometryHelper.cs) 中 `ZoomToExtents` 原本通过 `ext.MinPoint == ext.MaxPoint` 拦截空包围盒，误将非原点的合法单点包围盒（`Min == Max == (X0, Y0, 0)`）一并拦下并直接 `return`；
  2. [`SelectByHandle.cs`](../Commands/SelectByHandle.cs) 聚合选中实体包围盒时未区分“无有效范围”与“退化单点”，若单顶点/零长度曲线调用 `GeometricExtents` 抛出 `eNullExtents` 会被静默吞掉而未回退提取顶点坐标，且单点包围盒未外扩最小定位视野框；
  3. [`GraphicManager.cs`](../Utils/GraphicManager.cs) 在 `AddTransientEntityDrawables` 中跳过了顶点数或采样点 `< 2` 的多段线及零长度直线，且 `TryGetEntityBadgeAnchor` 异常回退分支缺少 `Polyline / Curve / DBPoint`。
- **修复方案**：
  1. 在 [`SelectByHandle.cs`](../Commands/SelectByHandle.cs) 引入显式 `hasExtents` 与 `TryAccumulateEntityExtents`（`GeometricExtents` 抛异常时回退提取 `Polyline.GetPoint3dAt(0)` / `Curve.StartPoint` / `DBPoint.Position` 等代表点），对宽高退化的单点包围盒自动以该点为中心外扩 `±15.0m` 视野框再执行缩放；
  2. 在 [`GeometryHelper.cs`](../Geometry/GeometryHelper.cs) 的 `ZoomToExtents` 中仅拦截 `NaN / Infinity`、`max < min` 及默认全零空包围盒，允许合法非原点单点包围盒按 `20.0m` 默认最小视野跨度定位；
  3. 在 [`GraphicManager.cs`](../Utils/GraphicManager.cs) 中为退化零长度多段线、零长度直线及点图元绘制半径 `1.5m` 的瞬态定位圆环，并在 `TryGetEntityBadgeAnchor` 回退分支补齐 `Polyline / Curve / DBPoint` 锚点提取。

---

### BUG-13：`CHKATTR` 关联标注 / `CHKCUR` 移层后未实时联动重评 `CHKRULE` 行及无模式面板调用刷新焦点挂起
- **状态**：✅ 已修复
- **关联提交**：`52aca8b`
- **故障现象**：先执行 `CHKRULE`（检出 `105` 管线 `E001` 管径缺失），再在 `CHKATTR` 中右键将 `105` 关联至共享标注 `[162] 'd800-i2.3-L350'` 进入【已修复】后，`CHKRULE` 中的 `105` 依然显示管径缺失；且在面板内直接点击【刷新列表】时偶发命令队列挂起未立即刷新。
- **根因分析**：
  1. [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 的 `LinkSelectedPipesToTextAnnotation` 与 `MoveSelectedPlanEntitiesToLayer` 执行/撤销回调仅刷新了 `CHKATTR` / `CHKCUR` 自身行并抑制了 `PaletteRefreshManager`，未联动更新同会话已存在的 `CHKRULE` 行；
  2. 无模式 WPF `PaletteSet` 通过 `RunInCadCommandContext` 调度 `DocumentManager.ExecuteInCommandContextAsync` 时未先将焦点交还 AutoCAD 绘图区（`Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView()`），焦点停留在面板上时 AutoCAD 2019 会延迟唤醒命令队列。
- **修复方案**：
  1. 在 [`RouteCandidateMatcher.cs`](../Core/Maintenance/RouteCandidateMatcher.cs) 新增 `SyncPlanFeatureFromEnrichedInfo`，并在 [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 新增 `SyncRelatedMaintenanceRowsAfterPlanEdit`，在文字标注关联及移层操作的执行 / `Ctrl+Z` / `Ctrl+Y` 回调中毫秒级联动重评同会话的 `CHKRULE` 对应行；
  2. 在 `RunInCadCommandContext` 调用 `ExecuteInCommandContextAsync` 前主动交还焦点至绘图区，并在 `palCheckPipe.RefreshData()` 中补齐单规则异常隔离与状态栏刷新摘要。

---

### BUG-14：导出 DWG 切换 `WorkingDatabase` 引发源图视口变色与 `DBMOD` 脏标记，以及切图激活同步加载卡顿
- **状态**：✅ 已修复
- **关联提交**：`c715ea0`、`4355be8`
- **故障现象**：
  1. 导出标准成果 DWG 完成后，原活动图纸中流向箭头异常显示为红色、部分管线显示为白色（特性栏颜色属性仍正常，输入 `RE` 无法恢复，仅隐藏再显示外部参照重建图形缓存后才恢复），且源图 `DBMOD` 变为 `1`；
  2. 打开新导出的 DWG 时，属性编辑面板在文档激活中途同步执行扫描导致切图卡顿，且新建内存数据库默认自带的 `Annotative (txt.shx)` 样式易在首次打开时触发多余字体路径检索。
- **根因分析**：
  1. 早期导出实现未加 `DocumentLock` 即对活动 MDI 源图调用 `WblockCloneObjects`，并在过程中将 `HostApplicationServices.WorkingDatabase` 切换至目标导出库同时刷新 `ProgressMeter`，触发了 AutoCAD 2019 `AcGs` 显示缓存污染与源图修改标记；此外跨库通过字符串属性 `Entity.Linetype = "ByLayer"` 赋值会因查询 `WorkingDatabase` 抛出 `eWrongDatabase`；
  2. [`PipeAttributePaletteManager.cs`](../Forms/PipeAttributePaletteManager.cs) 在 `DocumentActivated` 同步回调中直接调用了 `LoadForDatabase`，违反了渲染与切图过渡回调栈内禁止同步重入的框架红线。
- **修复方案**：
  1. 重构 [`PipeStandardDwgExporter.cs`](../Core/AttributeEditor/PipeStandardDwgExporter.cs)：在 `DocumentLock` 与只读 `OpenCloseTransaction` 下提取纯几何/属性快照后，在独立 `Database(true, true)` 中原生重建全部图元并统一使用 `exportDb.ByLayerLinetype`，彻底消除 `WorkingDatabase` 切换与 `WblockCloneObjects`，同步清理 `Annotative (txt.shx)` 并对齐 `arial.ttf`（实测源图导出前后 `DBMOD` 恒为 `0`，导出文件 `AUDIT` 0 错误）；
  2. 将 [`PipeAttributePaletteManager.cs`](../Forms/PipeAttributePaletteManager.cs) 的 `OnDocumentActivated` 改造为 `ScheduleDeferredLoadOnIdle`，推迟至 `Application.Idle` 且避开 `CommandInProgress` 后再执行台账加载，并在 `Dispose` 与 `OnDocumentToBeDestroyed` 中完整解绑清理。

---

### BUG-15：AutoCAD 宿主忽略插件 DLL `bindingRedirect` 导致 `netstandard2.0` 依赖库加载旧版 `System.Buffers` 失败
- **状态**：✅ 已修复
- **关联提交**：`34fed7a`
- **故障现象**：在 `net472` 插件中引入 `NetTopologySuite.IO.Esri.Shapefile 1.2.0` 编译零错误通过，但在 AutoCAD 2019（`acad.exe` / `accoreconsole.exe`）实际运行时抛出 `FileNotFoundException: 未能加载文件或程序集“System.Buffers, Version=4.0.2.0”`。
- **根因分析**：.NET Framework 4.7.2 的程序集版本重定向仅读取宿主主进程配置文件（`acad.exe.config`），不会自动读取插件类库同级的 `process_pipeline.dll.config`；`NetTopologySuite.IO.Esri.Shapefile` 编译期引用了 `System.Buffers 4.0.2.0`，而工程实际携带的是 `System.Buffers 4.6.0`（程序集版本 `4.0.4.0`）。
- **修复方案**：在 [`Utils/System.cs`](../Utils/System.cs) 新增白名单式 `PluginAssemblyResolver`（带 `[ThreadStatic]` 防重入保护），于 `PluginStartup.Initialize()` 与 `PipeShapefileExporter` 静态构造函数中注册 `AppDomain.CurrentDomain.AssemblyResolve`，仅将插件同级目录中的 `System.Buffers / System.Memory / System.Numerics.Vectors / System.Runtime.CompilerServices.Unsafe / NetTopologySuite.*` 精确重定向至实际部署版本，并在 `Terminate()` 中安全反注册。

---

### BUG-16：`CHKATTR` 关联标注与 `CHKFLOW` 指定箭头持久化后关图重开无法回显反悔，且文字关联与 `ws` 块共用 `PIPE_CHECK_LINK` 易互覆盖
- **状态**：✅ 已修复
- **关联提交**：`a5423a8`
- **故障现象**：
  1. 在核查窗口（`CHKATTR`）中对存在多个候选标注的管线（如 `105`）右键一键关联其中一个标注（或在 `CHKFLOW` 中对多箭头冲突管线 `25C` 右键指定箭头）后，若保存关闭并重新打开图纸，内存中 `Ctrl+Z` 撤销栈已清空，重新核查时该管线既不会出现在【待核查】也不再出现在【已修复】，用户一旦关联错标注/箭头就彻底无法反悔或改绑；
  2. `CHKATTR` 关联文字标注与 `PIPEATTR` 绑定 `ws` 属性块共用 `PIPE_CHECK_LINK` 扩展数据键名，若先关联文字再生成 `ws` 块，管线侧的 `PIPE_CHECK_LINK` 会被 `ws` 块句柄覆盖，导致存盘重开后文字关联记忆丢失。
- **根因分析**：
  1. [`MatchGroup.cs`](../Commands/MatchGroup.cs) 在规划文字模式下对 `SpatialMatchChannel.XDataLink` 唯一匹配记录静默跳过，[`FlowArrow.cs`](../Commands/FlowArrow.cs) 在 `pinnedArrowHandle` 顺向通过时仅更新已有 `problems[pipeId]` 而未在关图重开后回显为 `IsFixed = true`（【已修复】）；
  2. 核查窗口与属性编辑面板均缺少针对持久化 `XData` 关联的“解除关联标注 / 解除关联流向箭头”及“已修复行直接改绑”可逆操作；
  3. [`LinkPipeTextAnnotationOperation`](../Core/UndoRedoManager.cs) 将文字标注句柄写入了与 `ws` 属性块相同的 `PIPE_CHECK_LINK` 应用名。
- **修复方案**：
  1. **正交隔离专属 `XData` 键名与编组兼容**：在 [`PipeSpatialMatcher.cs`](../Geometry/PipeSpatialMatcher.cs) 中为规划文字标注关联新增专属应用名 **`PIPE_TEXT_LINK`**（与 `ws` 块的 `PIPE_CHECK_LINK`、流向的 `PIPE_FLOW_ARROW` 三者完全正交隔离），提供 `ReadVerifiedTextLinkedHandleFromXData` / `ClearTextLinkedHandleFromXData` 向下兼容读取和清理旧图纸中指向 `DBText/MText` 的 `PIPE_CHECK_LINK`（绝不误删指向 `ws` 块的绑定），并在规划文字模式扫描 `GroupDictionary` 时跳过已绑定 `ws` `BlockReference` 的正常管线编组，防止生成 `ws` 块后重跑 `CHKATTR` 误报 `InvalidGroupStructure`；
  2. **跨会话【已修复】精准回显**：在 [`MatchGroup.cs`](../Commands/MatchGroup.cs) 与 [`FlowArrow.cs`](../Commands/FlowArrow.cs) 中，仅将通过 `XData` 持久化关联的管线回显至对应规则的【已修复】分组（附带连线高亮 `PossibleMatches`，正常自动匹配管线仍保持静默不刷屏）；
  3. **核查 UI 与属性编辑 UI 双端可逆反悔入口**：在 [`UndoRedoManager.cs`](../Core/UndoRedoManager.cs) 新增可逆操作 `UnlinkPipeTextAnnotationOperation` 与 `UnlinkPipeFlowArrowOperation`（完整支持 `Ctrl+Z / Ctrl+Y` 与跨窗口同步刷新），在 [`ucMainCheckWindow.xaml(.cs)`](../Forms/ucMainCheckWindow.xaml) 右键菜单为已关联项新增 **`解除关联标注`**（及一步改绑 `图面拾取其他标注关联...`）与 **`解除关联流向箭头`**，并在 [`ucPipeAttributeWindow.xaml(.cs)`](../Forms/ucPipeAttributeWindow.xaml) 右侧字段右键菜单同步提供上下文感知的 **`解除关联标注`** / **`解除关联流向箭头`**。

---

### BUG-17：多核查规则命中同一管线（如 `120` 同属 `CHKFLOW` 与 `CHKATTR`）时跨节点选中状态互相污染且瞬态高亮残留串扰
- **状态**：✅ 已修复
- **关联提交**：`6f06e50`
- **故障现象**：在全量核查结果中，`120` 号管线同时在 `CHKFLOW`（反向箭头）与 `CHKATTR`（不规范文字标注 `EB`）下存在待核查问题；当用户在 `CHKFLOW` 下点击选中 `120` 后切换到 `CHKATTR` 时，`CHKATTR` 下的 `120` 也被自动选中，且点击 `CHKATTR` 下的 `120` 时图面瞬态高亮仍停留在 `CHKFLOW` 的状态，两个节点看起来完全一样。
- **根因分析**：
  1. [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 中的 `UpdateSelectionSnapshotWithSameFeatureRows` 按 `TargetObjectId` 通过 `_objectIdToRowsMap` 把同一管线在**所有其他核查规则下**的活动行一并写入 `_selectedFilterSnapshot`，导致切换规则树节点执行 `RefreshFilter()` 时跨节点自动勾选了其他规则的同名管线行；
  2. `SetSelectedTreeNodeInternal` 在切换树节点后未同步刷新或清理 CAD 瞬态高亮，且因目标行已被提前选中，再次单击该行不会触发 WPF `DataGrid.SelectionChanged`，导致上一节点的瞬态图形一直滞留在视口中。
- **修复方案**：
  1. **严格隔离跨规则选择集快照**：移除 `UpdateSelectionSnapshotWithSameFeatureRows` 中按 `TargetObjectId` 跨规则扩散的逻辑，仅保留当前节点实际选中的精确 `PipeRowVm` 实例（同规则内父/子状态与图层节点切换仍完整保持选中，但不同核查规则节点彻底互不污染）；
  2. **切树同步刷新/清理瞬态高亮**：在 `SetSelectedTreeNodeInternal` 中新增 `SyncTransientHighlightsAfterTreeNodeSwitch`，用户切换树节点时若新节点无选中行则立即清理上一节点的瞬态高亮与预选集，若有选中行则立即按新节点可见选中行重绘专属瞬态图形；
  3. **重复点击已选中行兜底重绘**：在 `DataGrid_PreviewUserInput` 中当用户普通左键再次点击已唯一选中的行时，异步重绘该行专属瞬态高亮。

---

### BUG-18：CAD 原生编辑（`TEXTEDIT` + `ESC`、`Ctrl+1` 特性面板、图层改层等）未自动触发增量核查及属性编辑面板联动刷新
- **状态**：✅ 已修复
- **关联提交**：`482193c`
- **故障现象**：在核查窗口展示 `CHKATTR`（如 `120` 配对不规范标注 `EB 'DN400-530'`）或 `CHKCUR` 等问题期间，用户直接在 AutoCAD 图面使用原生命令修改文字（如双击 `TEXTEDIT` 改完后按 `ESC` 退出）、在特性面板（`Ctrl+1`）或工具栏下拉框改文字/改图层/改颜色、将异常图元移至非监控图层，或在隐藏核查面板期间切换图纸后再打开面板，修改完毕后核查列表和属性编辑面板均未自动刷新，仍停留在旧的报错描述。
- **根因分析**：
  1. [`PaletteRefreshManager`](../Utils/Database.cs) 仅订阅了 `doc.CommandEnded`，未订阅 `doc.CommandCancelled`；而 AutoCAD 2019 的 `TEXTEDIT` 为连续编辑循环，用户改完文字习惯按 `ESC` 结束，触发的是 `CommandCancelled`，导致增量待刷队列长期滞留不消费；
  2. 通过特性面板（`Ctrl+1`）或 Ribbon 图层/颜色下拉框修改图元属性时，数据库触发 `ObjectModified` 却**不经过任何 CAD 命令生命周期**，`Db_ObjectChanged` 仅入队未预约 `Application.Idle`，同样永远不触发刷新；
  3. [`PaletteSetBase`](../Core/IPaletteControl.cs) 在面板隐藏期间切换文档时，`OnDocumentActivated` 提前将 `_listeningDoc` 更新为新文档却未启动监听，后续 `Show()` 见 `_listeningDoc == currentDoc` 便跳过了 `StartListening`；
  4. 将已报错图元移至非监控图层（如 `0` 层）时被规则的 `GetAffectedTargetIds` 漏筛；[`MatchGroupService.CheckIncremental`](../Commands/MatchGroup.cs) 归档已修复项时未清空 `PlanPipesById` 过期文字缓存且未更新描述文案；[`GraphicManager.RefreshDataGrid`](../Utils/GraphicManager.cs) 在 `Application.Idle` 应用上下文中执行增量重检缺少 `AcquireDocumentLockIfNeeded` 保护，且未广播 `RaiseSessionDataChanged` 通知 `PIPEATTR` 属性编辑面板。
- **修复方案**：
  1. **补齐全部原生编辑触发入口**：在 [`Utils/Database.cs`](../Utils/Database.cs) 中同步订阅 `doc.CommandCancelled`；在 `Db_ObjectChanged` / `Db_ObjectErased` 中检测非命令态编辑（`string.IsNullOrEmpty(doc.CommandInProgress)`）自动预约 `Application.Idle` 刷新（回调内加 `CommandInProgress` 防重入保护与 `AcquireDocumentLockIfNeeded` 文档锁）；对已在会话中登记过问题的图元放行入队，确保改到非监控图层也能触发增量核查；
  2. **修复切图后监听漏启**：为 `PaletteRefreshManager` 新增 `IsListeningFor(Document)` 状态判定，在 [`Core/IPaletteControl.cs`](../Core/IPaletteControl.cs) 的 `PaletteSetBase.Show()` 中一并校验实际监听状态，避免隐藏期间切图导致监听器永久失联；
  3. **完善增量重检状态与跨面板联动**：在 [`Commands/MatchGroup.cs`](../Commands/MatchGroup.cs) 的 `CheckIncremental` 中先清理目标管线过期文字解析缓存并重置 `LastPlanTextMatchSummary`，归档为【已修复】时同步刷新规范配对描述与关联句柄；在 [`Utils/GraphicManager.cs`](../Utils/GraphicManager.cs) 增量刷新完成后广播 `DocumentSessionManager.RaiseSessionDataChanged(doc.Database, "CAD:IncrementalRefresh")` 实时同步 `PIPEATTR`，并移除对未选中图元误绘辅助连线的残留循环。

---

### BUG-19：`CHKATTR` 检出不规范文字标注（如 `120`）或多标管径冲突（如 `259`）时，`PIPEATTR` 误将暂取首管径自动识别并归入【待更新】而非【待核查】
- **状态**：✅ 已修复
- **关联提交**：`f9dd578`
- **故障现象**：执行 `CHKATTR` 后，`120` 号管线因配对标注 `[EB] 'DN400-530'`（变径范围不规范写法）被检出为待核查问题（同理 `259` 等一管多标管径冲突管线也被检出为待核查）；但打开 `PIPEATTR` 属性编辑面板后，`120` 却被归在【待更新】分组下，且 `WIDTH` 被亮黄自动识别为 `400`，与 `CHKATTR` 核查结论矛盾。
- **根因分析**：
  1. [`PipeSpatialMatcher.MatchAndEnrichPlanTextLabels`](../Geometry/PipeSpatialMatcher.cs) 将 `ConflictMatches`（包含 2.3 一管多标管径冲突与 2.4 不规范标注）的暂取/首管径一并写入了 `planInfo.TextDiameter`；
  2. [`PipeAttributeAggregator.EnrichSingleRecord`](../Core/AttributeEditor/PipeAttributeAggregator.cs) 虽然在 `CollectUpstreamConflictReasons` 中正确识别出了 `upstreamConflict`，但判定 `isWidthBlockedByConflict` 时多写了一个 `&& !hasNewAuto` 条件；由于 `planInfo.TextDiameter = 400` 使 `hasNewAuto == true`，冲突拦截分支被完全绕过，导致 `WIDTH` 被误标为 `AutoMatched` 并使管线溜入【待更新】。
- **修复方案**：
  1. **严格执行前置标注冲突拦截**：在 [`PipeAttributeAggregator.cs`](../Core/AttributeEditor/PipeAttributeAggregator.cs) 中移除 `isWidthBlockedByConflict` 的错误 `!hasNewAuto` 条件，并将 `hasUpstreamTextConflict` 传入 `TryResolveNewVersionAutoValue`，在存在未解决的 `OneToManyConflict`（2.3 多标冲突或 2.4 不规范标注）时禁止从暂取/不规范文字自动填充 `WIDTH`、`PD`、`LEN`（`LEN` 退回几何长度）或推导 `SJLY` 改径状态，强制将 `WIDTH` 置为红色 `MissingOrConflict`（悬停展示冲突原因）并归入左侧树【待核查】；
  2. **细化左侧树摘要标签**：将 `SummarySuffix` 拆分为 `标注不规范`（含“不规范”）与 `标注重叠待决`（多标冲突），用户修改标注为规范写法、在 `CHKATTR` 关联规范标注或在 `PIPEATTR` 人工填写 `WIDTH` 后自动流转至【待更新】。

---

### BUG-20：插件撤销栈与 AutoCAD 原生 Undo/Redo 双轨冲突导致 CAD 原生撤销/重做偶发失效吞刷新，以及增量核查重读上版 DWG 与属性树全量重建引起卡顿
- **状态**：✅ 已修复
- **关联提交**：`b630d8f`
- **故障现象**：
  1. 在核查面板右键修改管线 `120` 的不规范标注 `EB` 后，点击 AutoCAD 原生 Undo 按钮（`U` / `UNDO`），图面标注已撤回为错误文字 `'DN400-530'`，但核查面板仍将 `120` 留在【已修复】、`PIPEATTR` 仍停留在【待更新】且无同步，必须手动点刷新才生效；且表现为偶发（首次或特定顺序下看似生效，后续持续失效）；
  2. 修改标注文字或执行右键修复后，核查列表与 `PIPEATTR` 属性面板的同步刷新有明显卡顿感。
- **根因分析**：
  1. **双轨 Undo/Redo 互相打架**：旧架构并行维护 `HybridUndoRedoManager` 与 AutoCAD 原生 Undo 日志。点击 CAD 原生 `U` 时，AutoCAD 已先一步回滚了图元（`EB` 变回 `'DN400-530'`）并触发 `Db_ObjectChanged` 入队；随后 `SafeRefreshPalette_Idle` 调用 `SyncCadUndoRedoCommand("U")` 强行二次执行 `op.Undo()`，因 `EditTextAnnotationOperation` 见文字已一致而跳过重检，同时外层却把 `_changedObjectIds` 一把清空并 `return`，导致刷新被静默吞掉；并且若用户夹杂过普通 CAD 命令，两套栈永久错位；此外 `PaletteRefreshManager` 漏订阅了 `ObjectUnappended` / `ObjectReappended`（撤销/重做新建 `ws` 块），且仅打开 `PIPEATTR` 时监听未启动；
  2. **三处刷新性能瓶颈叠加**：[`MatchGroup.cs`](../Commands/MatchGroup.cs) 与 [`FlowArrow.cs`](../Commands/FlowArrow.cs) 的 `CheckIncremental` 每次改本图一个文字都在调用 `InvalidatePreviousData()` + `EnsureHomologousPreviousEnriched(..., forceRebind: true)` 重读整张磁盘 `上版数据.dwg`；`PIPEATTR` 收到任何变更都全图重扫 ModelSpace 并销毁重建整棵 TreeView；`ucMainCheckWindow` 单次操作回调重复调用了 2~3 遍 `UpdateTreeCounts()` / `RefreshFilter()`。
- **修复方案**：
  1. **AutoCAD 原生 Undo/Redo 单轨深度融合（[`Core/CadNativeUndoBridge.cs`](../Core/CadNativeUndoBridge.cs)）**：
     - 交互式活动文档下，核查面板与 `PIPEATTR` 的全部操作均通过隐藏无历史命令 `_PIPE_UNDO_STEP`（`CommandFlags.Modal | CommandFlags.NoHistory`）原子执行，严格对应 AutoCAD 原生 Undo 栈的 1 个独立步骤；
     - 带有非主图副作用的操作（`ChangeIssueStatusOperation` 纯内存标记、`ExecuteMaintenanceCaseOperation` 跨外部 `B.dwg` 写回）在同一个原生 Undo 组内推进 `NamedObjectsDictionary` 中的非持久化序号 `Xrecord`（`Database.MarkObjectNonPersistent` 标记，实测 100% 参与 `_.U` / `_.MREDO 1` 且绝不写入保存的 DWG 文件），通过树状 LCA 路径精确回放单步、多步及分支撤回重做（不写主图 DB 以完好保护原生 Redo 栈）；
     - 无论从 CAD 工具栏、CAD 绘图区 `Ctrl+Z/Y`、核查面板还是 `PIPEATTR` 触发撤销/重做，均统一驱动 AutoCAD 原生 `_.U` / `_.MREDO 1`（无头测试与离线 `SideDatabase` 自动平滑回退本地 `HybridUndoRedoManager`）；
     - [`Utils/Database.cs`](../Utils/Database.cs) 补齐 `ObjectUnappended` / `ObjectReappended` 五事件监听，与 `PipeAttributePaletteManager` 共用单实例 `PaletteRefreshManager.Shared`，彻底移除吞队列的 `SyncCadUndoRedoCommand` 拦截，并在 `PIPEATTR` 策略 A 写回 `ws` 块后及时清理内存 `_preservedManualEdits` 防止遮盖原生 Undo 回滚值；
     - **纯只读刷新与选中严禁申请 Write 锁（保护原生 Redo 栈）**：在 [`WorkbenchXrefManager.cs`](../Core/Maintenance/WorkbenchXrefManager.cs) 新增 `AcquireReadDocumentLockIfNeeded`（使用 `DocumentLockMode.Read`），并将 `SafeRefreshPalette_Idle`、单击行选中、切树清选与 `PIPEATTR` 非缩放高亮统一切换为读锁，彻底解决 AutoCAD 在应用上下文获取默认 `Write` 文档锁时自动清空原生 Redo 栈（导致 Undo 后原生重做按钮立刻变灰）的问题；
  2. **丝滑增量刷新优化**：
     - 去掉 `MatchGroup.CheckIncremental` 与 `FlowArrow.CheckIncremental` 无条件的 `InvalidatePreviousData()` 与 `forceRebind: true`（仅本图管线几何变动时调用轻量的 `InvalidateHomologousBinding()`，纯文字编辑 0ms 复用缓存，上版文件若在磁盘修改仍由时间戳校验自动重载）；
     - 新增 [`PipeAttributeAggregator.TryRefreshRecordsInPlace`](../Core/AttributeEditor/PipeAttributeAggregator.cs) 与事件合并防抖，对非结构性变更仅毫秒级原地重算受影响的 1~N 条管线并保留既有 TreeView 骨架（涉及增删/新建/撤销新建等结构变化时自动回退全量加载，零漏检）；
     - 清除 `ucMainCheckWindow` 单次操作回调的重复 `UpdateTreeCounts` / `RefreshFilter` 调用。

### BUG-21：`一键修复：翻转管线流向` 误露到 `CHKFLOW` 已修复回显行及 `CHKQUAL` 成果质量核验行
- **状态**：✅ 已修复
- **关联提交**：`a121c75`
- **故障现象**：
  1. 在 `CHKFLOW` 中对一管多箭头冲突管线（如 `25C`）裁定并存盘重开后，回显为【已修复】的行在右键菜单中会同时露出 `一键修复：翻转管线流向` 与 `解除关联流向箭头`；
  2. 在 `CHKQUAL`（成果质量核验）中，5.3 长度漂移行与 5.5 `ws` 属性块字段不合规行在右键菜单中也会误露出 `一键修复：翻转管线流向`。
- **根因分析**：[`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 的 `GetReversibleTargetRows()` 采用了负向黑名单（仅排除 `MatchGroup / CheckPlan / MaintainPipe`），遗漏了 `CheckQuality`（`CHKQUAL`）且未过滤 `Status == IssueReviewStatus.Resolved`。
- **修复方案**：将 `GetReversibleTargetRows()` 改为严格正向白名单：`RuleId == FlowArrowService.DefaultRuleId && Status != IssueReviewStatus.Resolved`，彻底隔离非流向核查规则与已归档流向行。

### BUG-22：`CHKATTR` 孤立/超距/多余文字标注行（样图 `13E, AD, B6, CA`）缺右键一键删除与关联至管线入口
- **状态**：✅ 已修复
- **关联提交**：`8a30b6a`
- **故障现象**：`新版数据.dwg` 中检出的孤立/超距文字标注行（`13E, AD, B6, CA`）及一管多标多余文字行在右键菜单中仅有 `修改标注文字 [句柄]...`，用户无法直接在面板中一键删除多余文字或从文字端反向关联至最近/指定管线。
- **根因分析**：规划文字标注修复菜单仅针对管线行（`!IsOrphanAttachmentRow`）开放关联与拾取，未针对孤立文字行提供专属删除操作和反向绑定管线流程；同时 `MatchAndEnrichPlanTextLabels` 按规划分类隔离匹配，跨分类 XData 关联后仍需全图汇总去重孤立标注。
- **修复方案**：
  1. 在 [`UndoRedoManager.cs`](../Core/UndoRedoManager.cs) 新增可逆操作 `EraseOrphanTextAnnotationsOperation`（支持单条/批量删除 `DBText`/`MText` 并融入原生 `Ctrl+Z`/`Ctrl+Y`），并增强 `LinkPipeTextAnnotationOperation` 支持无既有管线问题行时的回调联动；
  2. 在 [`ucMainCheckWindow.xaml`](../Forms/ucMainCheckWindow.xaml) 与 [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 为未归档孤立文字行新增右键上下文菜单：`关联至最近管线 [句柄] (距X.Xm)`、`图面拾取管线关联...`、`删除该多余标注`（多选自动切换为 `批量删除选中多余标注 (共 N 项)`），反向关联后自动归档孤立行并联动刷新目标管线 `CHKATTR`/`CHKRULE`/`PIPEATTR`；
  3. 在 [`PipeSpatialMatcher.cs`](../Geometry/PipeSpatialMatcher.cs) 的 `MatchAndEnrichPlanTextLabels` 汇总阶段增加跨分类 XData 孤立消重，并同步更新 [`CheckIssueItem.cs`](../Models/CheckIssueItem.cs) 悬停解决方案提示。

### BUG-23：`CHKRULE` `E001` 非圆管（样图 `1D1`）与 `E005` 零候选三方冲突文案与右键菜单脱节
- **状态**：✅ 已修复
- **关联提交**：`631f375`
- **故障现象**：`新版数据.dwg` 管线 `1D1` 因同路由勘测管为 `3000x3000` 矩形渠箱触发 `E001`，以及三方管径冲突 / 规划新建 `dA > dC` / 未命中九类规则触发 `E005` 零候选时，悬停「解决方案」提示“请人工核实后选择处置方案”，但右键菜单无任何指定 CASE 入口，`RouteCandidateMatcher.ApplySelectedCaseOverride` 也仅在 `E005` 且既有候选非空时才生效。
- **根因分析**：规则评估引擎未在不可自动比大小（`E001`）与零候选冲突（`E005`）路径下提供可供人工选定的标准 CASE 构造器，且 UI 侧 `GetDynamicMaintOptions()` 仅展示 `eval.Candidates` 中的既有候选。
- **修复方案**：
  1. 在 [`MaintenanceRuleEngine.cs`](../Core/Maintenance/Rules/MaintenanceRuleEngine.cs) 新增 `BuildManualOverrideCandidates()`，严格遵守勘测 C 只读红线与上版 B 唯一属性块可写校验，按当前上下文动态生成合法可执行的 `CASE-01/02/03/04/05/06/07/08/09` 手工候选（并支持在 [`SurveyComparisonRules.cs`](../Core/Maintenance/Rules/SurveyComparisonRules.cs) 为矩形渠箱 `PlanA` 正确写入 `WIDTH` 与 `HEITH`）；
  2. 在 [`RouteCandidateMatcher.cs`](../Core/Maintenance/RouteCandidateMatcher.cs) 扩展 `ApplySelectedCaseOverride()` 同时支持 `E001` 与 `E005` 零候选手工选定直达【待复核】，并在前置短路判定中放行有效矩形渠箱 `PlanA`（不误归为缺标注短路）；
  3. 在 [`ucMainCheckWindow.xaml`](../Forms/ucMainCheckWindow.xaml) 与 [`ucMainCheckWindow.xaml.cs`](../Forms/ucMainCheckWindow.xaml.cs) 新增上下文感知二级菜单 `指定维护方案 ▸`（仅对非前置短路的 `E001`、零候选/三方冲突 `E005` 及已手工选定待执行行露出），选定后即可右键一键 `确认并执行推荐方案` 并支持完整 Undo/Redo。
