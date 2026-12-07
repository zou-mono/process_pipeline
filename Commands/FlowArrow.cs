using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Threading; // 引入 CancellationToken
using Autodesk.AutoCAD.ApplicationServices; // CAD应用程序核心
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Autodesk.AutoCAD.DatabaseServices;   // CAD数据库操作
using Autodesk.AutoCAD.EditorInput;       // 命令行交互
using Autodesk.AutoCAD.Geometry;          // 几何对象（点、线）
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;           // 命令特性（关键）
using process_pipeline.Core.DataSource;
using process_pipeline.Core.PreCheck;
using process_pipeline.Forms;
using process_pipeline.Models;
using process_pipeline.Utils;
using process_pipeline.Geometry;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;
using System.Runtime.InteropServices;
using Autodesk.AutoCAD.GraphicsSystem; // 必须引入这个命名空间

namespace process_pipeline.Commands
{
    /// <summary>
    /// 管线相关命令（一个类封装所有管线业务命令）
    /// </summary>
    public class FlowArrowCommands : CadCommandBase // 继承Core层的基础类，复用上下文
    {
        [CommandMethod("CHKFLOW", CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public override void Execute()
        {
            if (Doc == null) return;

            var session = DocumentSessionManager.GetOrCreateSession(Doc.Database);
            CheckPipelineCoordinator.TrySilentlyResolveAndAttachReferenceXrefs(
                Doc.Database,
                session?.DatasetContext,
                Doc.Editor);

            // 1. 直接 new 服务，填参数
            var service = new FlowArrowService(Doc.Database, Doc.Editor, false)
            {
                MaxBufferDistance = CadConfig.MaxBufferDistance,
                ArrowLayerName = CadConfig.ArrowLayers,
                AngleTolerance = CadConfig.AngleTolerance,
                PipeLayerName = CadConfig.PipeLayers
            };

            // 2. 启动引擎！
            service.Run(CadConfig.TaskNames.FlowArrow, false);
        }
    }

    public class FlowArrowService : CadBase<Dictionary<ObjectId, ProblemItem>>, ICheckRule
    {
        /// <summary>
        /// 一管多箭头方向冲突人工裁定后的专用扩展数据应用名（与 PIPE_CHECK_LINK 独立隔离，互不干扰）。
        /// </summary>
        public const string FlowArrowXDataRegAppName = "PIPE_FLOW_ARROW";

            // 业务配置项
        public double MaxBufferDistance { get; set; } = CadConfig.MaxBufferDistance;
        public double AngleTolerance { get; set; } = CadConfig.AngleTolerance;
        public HashSet<string> ArrowLayerName { get; set; } = CadConfig.ArrowLayers;
        public HashSet<string> PipeLayerName { get; set; } = CadConfig.PipeLayers;

        /// <summary>
        /// 在批量全量核查调度时，是否静默子规则自带的模态阻断弹窗（由顶层 CheckPipelineCoordinator 统一汇总弹窗，Stage 6 Commit 6.4）。
        /// </summary>
        public bool SuppressBlockingDialog { get; set; } = false;

        //double maxBufferDistance = 50.0;   // 距离阈值
        //double angleTolerance = 30.0;      // 角度偏差阈值（度），e.g., ±45°
        //string auxLayerName = "核查辅助线";

        private readonly AcadDb.Database _db;
        private readonly Editor _ed;
        private readonly bool _useEditor = true; // true = 使用Editor 方法

        //private ProgressContext _context;

        // 箭头 -> 管线集合 (用途：当箭头移动时，极速查出哪些管线受影响)
        // Commit 3.2：将原有的全局 static 字典收拢到按 Database 隔离的 DocumentCheckSession 中，
        // 静态属性仅作为当前活动文档会话的向下兼容访问入口。
        public static Dictionary<ObjectId, HashSet<ObjectId>> ArrowToPipes =>
            DocumentSessionManager.GetActiveSession()?.ArrowToPipes ?? new Dictionary<ObjectId, HashSet<ObjectId>>();

        // 管线 -> 箭头集合 (用途：当管线重新核查时，知道它原来绑了哪些箭头，方便解绑)
        public static Dictionary<ObjectId, HashSet<ObjectId>> PipeToArrows =>
            DocumentSessionManager.GetActiveSession()?.PipeToArrows ?? new Dictionary<ObjectId, HashSet<ObjectId>>();

        // 全局箭头缓存（null 表示还未初始化）
        public static Dictionary<ObjectId, ArrowCacheInfo> ArrowsCache = null;

        public FlowArrowService(AcadDb.Database db, Editor ed, bool useEditor = false) : base(db, ed)
        {
            _useEditor = useEditor;
            _ed = ed;
            _db = db;
        }

        public Dictionary<ObjectId,ProblemItem> RunChecker() {
            return Execute(null);
        }

        // 增加两个 Action 委托作为参数，默认值为 null，保证向下兼容
        protected override Dictionary<ObjectId, ProblemItem> Execute(ProgressContext context)
        {
            List<ObjectId> pipeIds;
            Dictionary<ObjectId, ArrowCacheInfo> arrowData;

            arrowData = ArrowCacheManager.GetOrBuildCache(_db);

            //if (_useEditor)
            //    arrowData = SelectArrows();
            //else
            //arrowData = GetArrowsFromDatabase();

            // 获取管线ID列表
            //if (_useEditor)
            //    pipeIds = SelectPipes();
            //else
            pipeIds = GetPipesFromDatabase();

            //DbgLog.Write(_ed, $"\n找到箭头: {arrowData.Count} 个，管线: {pipeIds.Count} 条");

            // Stage 4 Commit 4.2 & Stage 6 Commit 6.4：将流向核查前置条件检查统一迁移至 Core/PreCheck/PreCheckService，
            // 在全量综合核查模式下通过 SuppressBlockingDialog 静默子规则独立弹窗
            PreCheckSummary preCheckReport = PreCheckService.ValidateFlowArrowPreConditions(
                _db,
                PipeLayerName,
                ArrowLayerName,
                preloadedPipeCount: pipeIds?.Count ?? 0,
                preloadedArrowCount: arrowData?.Count ?? 0,
                showDialogOnError: !SuppressBlockingDialog && !Core.Config.ConfigManager.IsHeadlessOrSuppressedUi);

            if (preCheckReport == null || preCheckReport.HasBlockingIssues || arrowData == null || pipeIds == null)
            {
                return null;
            }

            var session = DocumentSessionManager.GetOrCreateSession(_db);
            if (session?.DatasetContext != null)
            {
                HomologousPipeBinder.EnsureHomologousPreviousEnriched(_db, session.DatasetContext);
            }

            return _RunChecker(pipeIds.ToArray(), arrowData, context);
        }

        // 只对局部的pipeIds进行重新检查
        protected override Dictionary<ObjectId, ProblemItem> Execute(ProgressContext context, List<ObjectId> pipeIds)
        { 
            //Dictionary<ObjectId, ArrowCacheInfo> arrowData = GetArrowsFromDatabase();
            Dictionary<ObjectId, ArrowCacheInfo> arrowData = ArrowCacheManager.GetOrBuildCache(_db);

            if (arrowData == null || pipeIds == null || arrowData.Count == 0 || pipeIds.Count == 0)
                return null; // new Dictionary<ObjectId, ProblemItem>()

            return _RunChecker(pipeIds.ToArray(), arrowData, context);
        }

        // 筛选箭头
        private Dictionary<ObjectId, (DBObject, Point3d, double)> SelectArrows()
        {
            Dictionary<ObjectId, (DBObject, Point3d, double)> arrowData = new Dictionary<ObjectId, (DBObject, Point3d, double)>();

            TypedValue[] arrowFilter = new TypedValue[]
            {
                new TypedValue((int)DxfCode.Operator, "<AND"),
                    new TypedValue((int)DxfCode.Start, "INSERT"),
                    new TypedValue((int)DxfCode.Operator, "<OR"),
                        new TypedValue((int)DxfCode.LayerName, "污水-流向"),
                        new TypedValue((int)DxfCode.LayerName, "3-标注-流向"),
                    new TypedValue((int)DxfCode.Operator, "OR>"),
                new TypedValue((int)DxfCode.Operator, "AND>")
                //new TypedValue((int)DxfCode.BlockName, "jt-fy")
            };
            SelectionFilter arrowSelFilter = new SelectionFilter(arrowFilter);
            PromptSelectionResult arrowRes = _ed.SelectAll(arrowSelFilter);

            if (arrowRes.Status != PromptStatus.OK)
            {
                //_ed.WriteMessage("\n没有找到箭头块！");
                return null;
            }

            ObjectId[] arrowIds = arrowRes.Value.GetObjectIds();

            // 3. 收集所有箭头的位置（ObjectId → Point3d）
            //using (Transaction tr = _db.TransactionManager.StartTransaction())    
            using (OpenCloseTransaction tr = _db.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (ObjectId id in arrowIds)
                {
                    //BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                    BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                    //string _handle = id.Handle.ToString();
                    DBObject obj = tr.GetObject(id, OpenMode.ForRead);

                    if (br != null)
                    {
                        //double rotDeg = (br.Rotation * (180.0 / Math.PI) + 180.0) % 360.0;  //默认正西是起始，弧度转度，模360
                        double rotDeg = GeometryHelper.ArrowAngle(br);
                        arrowData[id] = (obj, br.Position, rotDeg);
                    }
                }
                //tr.Abort();
            }

            return arrowData.Count > 0 ? arrowData : null;
        }

        // 筛选管道 （正确使用 <AND> + 两个 <OR>）
        private List<ObjectId> SelectPipes()
        {
            TypedValue[] pipeFilter = new TypedValue[]
            {
                new TypedValue((int)DxfCode.Operator, "<AND"),
                    new TypedValue((int)DxfCode.Operator, "<OR"),
                        new TypedValue((int)DxfCode.Start, "LINE"),
                        new TypedValue((int)DxfCode.Start, "LWPOLYLINE"),
                        new TypedValue((int)DxfCode.Start, "POLYLINE"),
                    new TypedValue((int)DxfCode.Operator, "OR>"),
                    new TypedValue((int)DxfCode.Operator, "<OR"),
                        new TypedValue((int)DxfCode.LayerName, "3-污水管-2025新建"),
                        new TypedValue((int)DxfCode.LayerName, "3-污水管-规划扩建"),
                        new TypedValue((int)DxfCode.LayerName, "3-污水管-现状"),
                        new TypedValue((int)DxfCode.LayerName, "3-污水压力管-规划新建"),
                        new TypedValue((int)DxfCode.LayerName, "3-污水压力管-现状"),
                    new TypedValue((int)DxfCode.Operator, "OR>"),
                new TypedValue((int)DxfCode.Operator, "AND>")
            };
            SelectionFilter pipeSelFilter = new SelectionFilter(pipeFilter);
            PromptSelectionResult pipeRes = _ed.SelectAll(pipeSelFilter);

            if (pipeRes.Status != PromptStatus.OK)
            {
                //_ed.WriteMessage("\n没有找到符合条件的管线！");
                return null;
            }

            return pipeRes.Value.GetObjectIds().ToList(); ;
        }

        private List<ObjectId> GetPipesFromDatabase()
        {
            var pipeIds = new List<ObjectId>();

            //using (Transaction tr = _db.TransactionManager.StartTransaction())
            using (OpenCloseTransaction tr = _db.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTableRecord btr = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(_db), OpenMode.ForRead);

                foreach (ObjectId id in btr)
                {
                    string dxfName = id.ObjectClass.DxfName;
                    if (dxfName == "LINE" || dxfName == "LWPOLYLINE" || dxfName == "POLYLINE")
                    {
                        Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                        if (ent != null && PipeLayerName.Contains(ent.Layer))
                        {
                            pipeIds.Add(id);
                        }
                    }
                }

                //tr.Abort();
            }

            if (pipeIds.Count == 0)
            {
                //_ed.WriteMessage("\n没有找到符合条件的管线！");
                return null;
            }

            return pipeIds;
        }

        private Dictionary<ObjectId, ProblemItem> _RunChecker(ObjectId[] pipeObjs, 
            Dictionary<ObjectId, ArrowCacheInfo> arrowData, ProgressContext context)
        {
            // Commit 5.4 / Stage 4 Commit 4.2：优先从当前文档会话 DocumentCheckSession 中继承同规则已有问题的修复状态，
            // 避免在后台核查或无头测试（accoreconsole.exe）中直接实例化 WPF 面板 palCheckPipe.Instance。
            Dictionary<ObjectId, ProblemItem> problems = new Dictionary<ObjectId, ProblemItem>();
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            if (session?.CurrentIssues != null && session.CurrentIssues.Count > 0)
            {
                foreach (var kvp in session.CurrentIssues)
                {
                    if (kvp.Value != null && string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        problems[kvp.Key] = new ProblemItem
                        {
                            PipeId = kvp.Key,
                            Type = kvp.Value.Type,
                            Description = kvp.Value.Description,
                            Location = kvp.Value.Location,
                            PossibleMatches = kvp.Value.PossibleMatches,
                            IsFixed = kvp.Value.IsFixed
                        };
                    }
                }
            }

            //Dictionary<ObjectId, ProblemItem> problems = palCheckArrow.Instance.CurrentProblems
            //    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value) ?? new Dictionary<ObjectId, ProblemItem>();

            // 清空辅助线图层
            //ClearLayerCommands cl = new ClearLayerCommands();
            //cl.ClearLayer(auxLayerName);

            // 确保图层存在
            //Utils.Database database = new Utils.Database();
            //ObjectId auxlayerID = database.EnsureAuxLayer(auxLayerName);  // 辅助线图层ID

            // 4. 关联处理（遍历管线，找最近匹配箭头）
            //using (Transaction tr = _db.TransactionManager.StartTransaction())
            
            // 触发回调 1：告诉外部总共有多少条管线需要处理
            context?.SetTotal(pipeObjs.Length);

            using (OpenCloseTransaction tr = Db.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (ObjectId pipeId in pipeObjs)
                {
                    context?.Step();

                    if (pipeId.IsErased || !pipeId.IsValid) continue;

                    DBObject obj = tr.GetObject(pipeId, OpenMode.ForRead);
                    string pipe_handle = obj.Handle.ToString(); // 如 "7B2A"
            
                    // 触发回调 2：告诉外部当前处理完了一个，进度条可以动了
                    //Thread.Sleep(20);  // 测试进度条

                    // 检查是否被用户按 ESC 取消（仅在有 UI 时生效）
                    if (context != null && context.Token.IsCancellationRequested)
                    {
                        break; 
                    }

                    if (pipe_handle == "511D")
                    {
                        DbgLog.Write(_ed, $"\n管线 {pipe_handle}正在调试");
                    }

                    //if (pipeId.IsErased || !pipeId.IsValid) continue;

                    Entity pipe_ent = tr.GetObject(pipeId, OpenMode.ForRead) as Entity;

                    if (pipe_ent == null) continue;

                    Checker(problems, pipeId, pipe_ent, arrowData);
                }

                return problems;
            }
        }

        private void Checker(Dictionary<ObjectId, ProblemItem> problems, ObjectId pipeId, Entity pipe_ent, 
            Dictionary<ObjectId, ArrowCacheInfo> arrowData)
        {
            if (problems == null) return;

            // 0. 优先采信人工通过 XData (PIPE_FLOW_ARROW) 明确指定的流向箭头句柄，防止解决一管多箭头冲突或超距/超角人工绑定后反复复发
            string pinnedArrowHandle = ReadLinkedArrowHandleFromXData(pipe_ent);
            if (!string.IsNullOrWhiteSpace(pinnedArrowHandle) &&
                TryFindArrowInCacheByHandle(_db, arrowData, pinnedArrowHandle, out ObjectId pinnedArrowId, out ArrowCacheInfo pinnedArrowInfo))
            {
                bool pIsReverse = IsPipeOppositeToPinnedArrow(
                    pipe_ent,
                    pinnedArrowInfo.Position,
                    pinnedArrowInfo.Rotation,
                    out double pDist,
                    out double pSegAngle,
                    out Point3d pClosePoint);

                var pinnedMatch = new MatchItem(pinnedArrowId, pinnedArrowInfo.Position, pDist, pClosePoint, pSegAngle, pinnedArrowInfo.Rotation, pIsReverse);
                UpdatePipeRelation(pipeId, new[] { pinnedArrowId });
                string lxCode = GeometryHelper.ClassifyFlowDirectionCode(pinnedArrowInfo.Rotation);

                if (!pIsReverse)
                {
                    // 无论当次会话还是保存重开图纸，均将通过 PIPE_FLOW_ARROW 持久化的关联项回显为【已修复】，
                    // 便于复核高亮连线并随时右键“解除关联流向箭头”（BUG-16）
                    problems[pipeId] = new ProblemItem
                    {
                        PipeId = pipeId,
                        ArrowId = pinnedArrowId,
                        Type = ProblemType.DirectionConflict,
                        Level = ProblemLevel.Warning,
                        IsFixed = true,
                        Location = GeometryHelper.RepresentativePoint(pipe_ent),
                        PossibleMatches = new List<MatchItem> { pinnedMatch },
                        Description = $"已关联流向箭头 [{pinnedArrowHandle}]（流向一致，可右键解除）"
                    };
                    SyncFlowDirectionToDatasetContext(
                        pipeId, pipe_ent, pinnedMatch, pSegAngle, pinnedArrowInfo.Rotation, lxCode,
                        isConsistent: true, hasConflict: false, statusText: $"流向一致（指定箭头[{pinnedArrowHandle}]）");
                    return;
                }

                problems[pipeId] = new ProblemItem
                {
                    PipeId = pipeId,
                    ArrowId = pinnedArrowId,
                    Type = ProblemType.DirectionConflict,
                    Level = ProblemLevel.Warning,
                    IsFixed = false,
                    Location = GeometryHelper.RepresentativePoint(pipe_ent),
                    PossibleMatches = new List<MatchItem> { pinnedMatch },
                    Description = $"管线与指定流向箭头 [{pinnedArrowHandle}] 方向相反"
                };
                SyncFlowDirectionToDatasetContext(
                    pipeId, pipe_ent, pinnedMatch, pSegAngle, pinnedArrowInfo.Rotation, lxCode,
                    isConsistent: false, hasConflict: false, statusText: $"与指定箭头[{pinnedArrowHandle}]反向");
                return;
            }

            //string pipe_handle = obj.Handle.ToString(); // 如 "7B2A"

            //Extents3d ext = pipe_ent.GeometricExtents;
            //Point3d min = ext.MinPoint;
            //Point3d max = ext.MaxPoint;

            // AABB 过滤候选箭头
            List<ObjectId> candidates = new List<ObjectId>();
            foreach (var kv in arrowData)
            {
                if (kv.Key.Handle.ToString() == "52E6")
                {
                    DbgLog.Write(_ed, $"\n箭头 {kv.Key.Handle.ToString()}正在调试");
                }

                if (GeometryHelper.IsIntersection2D(kv.Value.Position, pipe_ent, MaxBufferDistance))
                { 
                    candidates.Add(kv.Key);
                }
            }

            if (candidates.Count == 0)
            {
                if (IsExemptMissingArrowByHomologousPrevious(pipeId))
                {
                    if (problems.ContainsKey(pipeId))
                    {
                        problems[pipeId].IsFixed = true;
                    }
                    SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, null, null, null, string.Empty, false, false, "同源上版免箭头");
                    return;
                }

                problems[pipeId] = new ProblemItem
                {
                    PipeId = pipeId,
                    Type = ProblemType.NoAdjacentItems,
                    Level = ProblemLevel.Error,
                    IsFixed = false,
                    Location = GeometryHelper.RepresentativePoint(pipe_ent),
                    Description = "无匹配箭头（管线附近无任何箭头）"
                };
                SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, null, null, null, string.Empty, false, false, "无匹配箭头");
                return;
            }

            double minDist = double.MaxValue;
            //double pipeDir = 0.0;
            double pipeSegAngle = double.MaxValue;
            double closestSegAngle = double.NaN;
            double dist = double.MaxValue;
            //double arrowRealAngle = double.MaxValue;
            //double angleDiff = double.MaxValue;
            //double realDiff = double.MaxValue;
            //Point3d ap;
            Point3d closePoint;
            //DBObject aobj;

            // 收集所有“可能匹配”的箭头（方向在阈值内或接近180°）
            //var possibleMatches = new List<(ObjectId Id, double Dist, Point3d closePoint, 
            //    double SegAngle, double ArrowRot, bool IsReverse)>();

            List<MatchItem> possibleMatches = new List<MatchItem>();
            MatchItem closestArrow = null;

            // 对每个候选计算距离
            foreach (ObjectId aid in candidates)
            {
                //pipeDir = Geometry.GetPipeDirection(ent);  // 获取管线局部方向（度）
                //(ap, arrowRealAngle)= arrowData[aid]
                double arrowRealAngle = arrowData[aid].Rotation;
                Point3d ap = arrowData[aid].Position;

                //obj = tr.GetObject(aid, OpenMode.ForRead);
                //string arrow_handle = obj.Handle.ToString(); // 如 "7B2A"

                // 计算到管线的最短距离（遍历段）
                (dist, pipeSegAngle, closePoint) = GeometryHelper.GetClosestSegmentInfo(pipe_ent, ap);
                //double dist = Geometry.GetMinDistanceToPipe(ent, ap);

                //if (dist > maxBufferDistance || dist >= minDist) continue;
                if (dist > MaxBufferDistance) continue;

                double diff = Math.Abs(arrowRealAngle - pipeSegAngle);
                diff = Math.Min(diff, 360 - diff);

                bool isNearSame = diff <= AngleTolerance;   // 方向一致
                bool isNearReverse = Math.Abs(diff - 180) <= AngleTolerance;  // 方向相反

                // 如果既不接近同向也不接近反向 → 忽略，不算匹配箭头，也不放入 problem
                if (!isNearSame && !isNearReverse) continue;

                MatchItem matchItem = new MatchItem(aid, ap, dist, closePoint, pipeSegAngle, arrowRealAngle, isNearReverse);
                possibleMatches.Add(matchItem);

                if (dist < minDist)
                {
                    minDist = dist;
                    closestArrow = matchItem;
                    closestSegAngle = pipeSegAngle;
                }
            }

            // 更新箭头和管线匹配关系
            List<ObjectId> matchedArrowIds = possibleMatches.Select(item => item.Id).ToList();
            UpdatePipeRelation(pipeId, matchedArrowIds); 
            double? flowAngleOpt = !double.IsNaN(closestSegAngle) ? (double?)closestSegAngle : null;

            // 如果没有一个可能匹配的箭头
            if (possibleMatches.Count == 0)
            {
                if (IsExemptMissingArrowByHomologousPrevious(pipeId))
                {
                    if (problems.ContainsKey(pipeId))
                    {
                        problems[pipeId].IsFixed = true;
                    }
                    SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, null, null, null, string.Empty, false, false, "同源上版免箭头");
                    return;
                }

                problems[pipeId] = new ProblemItem
                {
                    PipeId = pipeId,
                    Type = ProblemType.NoAdjacentItems,
                    Level = ProblemLevel.Error,
                    IsFixed = false,
                    Location = GeometryHelper.RepresentativePoint(pipe_ent),
                    Description = $"无匹配箭头（在管线{MaxBufferDistance}米范围内没有找到符合方向的箭头）"
                };
                SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, null, null, null, string.Empty, false, false, "无符合方向箭头");
                //return problems;
            }
            else
            {
                List<MatchItem> orderedMatches = possibleMatches.OrderBy(x => x.Dist).ToList();
                List<MatchItem> reverseItems = orderedMatches.Where(x => x.IsReverse).ToList();
                List<MatchItem> sameItems = orderedMatches.Where(x => !x.IsReverse).ToList();
                int reverseCount = reverseItems.Count;
                int sameCount = sameItems.Count;

                // 情况 1：关联的 1 个或多个箭头方向全部与管线走向一致 -> 归拢直接通过，并按箭头方向四象限写入流向编号
                if (reverseCount == 0 && sameCount > 0)
                {
                    if (problems.ContainsKey(pipeId))
                    {
                        problems[pipeId].IsFixed = true;
                    }
                    double? arrowAngle = closestArrow != null ? (double?)closestArrow.ArrowRot : null;
                    string lxCode = arrowAngle.HasValue
                        ? GeometryHelper.ClassifyFlowDirectionCode(arrowAngle.Value)
                        : string.Empty;
                    SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, closestArrow, flowAngleOpt, arrowAngle, lxCode, true, false, "流向一致");
                }
                // 情况 2：关联的 1 个或多个箭头方向全部与管线走向相反 -> 归拢为单条反向记录（支持右键一键翻转管线流向），
                // 同时直接依据箭头方向按四象限自动填充 LX（选项 A）
                else if (sameCount == 0 && reverseCount > 0)
                {
                    string desc = reverseCount == 1
                        ? (closestArrow != null && !closestArrow.Id.IsNull
                            ? $"管线与流向箭头 [{closestArrow.Id.Handle}] 方向相反"
                            : "管线与流向箭头方向相反")
                        : $"管线与关联的 {reverseCount} 个流向箭头方向均相反（[{string.Join("],[", reverseItems.Select(x => x.Id.Handle))}]）";

                    problems[pipeId] = new ProblemItem
                    {
                        PipeId = pipeId,
                        ArrowId = closestArrow != null ? closestArrow.Id : ObjectId.Null,
                        Type = ProblemType.DirectionConflict,
                        Level = ProblemLevel.Warning,
                        IsFixed = false,
                        Location = GeometryHelper.RepresentativePoint(pipe_ent),
                        PossibleMatches = orderedMatches,
                        Description = desc
                    };
                    double? arrowAngle = closestArrow != null ? (double?)closestArrow.ArrowRot : null;
                    string lxCode = arrowAngle.HasValue
                        ? GeometryHelper.ClassifyFlowDirectionCode(arrowAngle.Value)
                        : string.Empty;
                    SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, closestArrow, flowAngleOpt, arrowAngle, lxCode, false, false, "流向与箭头反向");
                }
                // 情况 3：同向箭头与反向箭头同时存在 -> 全量归拢检出为一管多箭头方向冲突（无法自动判定 LX）
                else
                {
                    string sameHandles = string.Join("],[", sameItems.Select(x => x.Id.Handle));
                    string revHandles = string.Join("],[", reverseItems.Select(x => x.Id.Handle));
                    problems[pipeId] = new ProblemItem
                    {
                        PipeId = pipeId,
                        ArrowId = closestArrow != null ? closestArrow.Id : ObjectId.Null,
                        Type = ProblemType.OneToMany,
                        Level = ProblemLevel.Error,
                        IsFixed = false,
                        Location = GeometryHelper.RepresentativePoint(pipe_ent),
                        PossibleMatches = orderedMatches,
                        Description = $"一管多箭头方向冲突：关联 {sameCount} 个同向箭头（[{sameHandles}]）与 {reverseCount} 个反向箭头（[{revHandles}]）"
                    };
                    SyncFlowDirectionToDatasetContext(pipeId, pipe_ent, closestArrow, flowAngleOpt, null, string.Empty, false, true, "多箭头方向冲突");
                }
            }
        }

        private bool IsExemptMissingArrowByHomologousPrevious(ObjectId pipeId)
        {
            if (pipeId.IsNull)
                return false;

            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var ctx = session?.DatasetContext;
            if (ctx == null)
                return false;

            return ctx.PlanPipesById.TryGetValue(pipeId, out EnrichedPlanPipeInfo info) &&
                   info != null &&
                   info.HasHomologousPreviousMatch;
        }

        /// <summary>
        /// Stage 4 Commit 4.2：将流向箭头核查确定的管线流向属性同步写入当前文档会话的 PipeDatasetContext，
        /// 为后续管线文字/材质匹配与多源数据对比提供流向属性基准（LX / LX_ANGLE / LX_VALID）。
        /// </summary>
        private void SyncFlowDirectionToDatasetContext(
            ObjectId pipeId,
            Entity pipeEnt,
            MatchItem closestArrow,
            double? flowAngle,
            double? matchedArrowAngle,
            string flowDirectionCode,
            bool isConsistent,
            bool hasConflict,
            string statusText)
        {
            if (pipeId.IsNull || !pipeId.IsValid || pipeEnt == null)
                return;

            // 过滤长度为 0 的退化几何线（如 Handle=184, 188, 1C8），避免将其混入有效规划管线富化上下文
            if (pipeEnt is Curve curve && (!PreCheckService.TryGetCurveLength(curve, out double curveLen) || curveLen <= 1e-4))
                return;

            var session = DocumentSessionManager.GetOrCreateSession(_db);
            PipeDatasetContext context = session?.DatasetContext;
            if (context == null)
                return;

            string handle = pipeEnt.Handle.ToString();
            EnrichedPlanPipeInfo enriched = context.GetOrCreatePlanPipeInfo(pipeId, handle);
            if (string.IsNullOrWhiteSpace(enriched.LayerName))
            {
                enriched.LayerName = pipeEnt.Layer ?? string.Empty;
            }

            if (enriched.Polyline == null)
            {
                enriched.Polyline = new CadPolyline
                {
                    SourceHandles = new List<string> { handle },
                    LayerName = pipeEnt.Layer ?? string.Empty,
                    DatasetName = "plan",
                    Attributes = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                };
            }

            enriched.FlowDirectionAngle = matchedArrowAngle ?? flowAngle;
            enriched.MatchedArrowAngle = matchedArrowAngle;
            enriched.FlowDirectionCode = flowDirectionCode ?? string.Empty;
            enriched.IsFlowDirectionConsistent = isConsistent;
            enriched.HasFlowArrowConflict = hasConflict;
            enriched.MatchedArrowHandle = (!hasConflict && closestArrow != null && !closestArrow.Id.IsNull)
                ? closestArrow.Id.Handle.ToString()
                : string.Empty;
            enriched.FlowDirectionText = statusText ?? string.Empty;
            enriched.SyncToPolylineAttributes();
        }

        /// <summary>
        /// 判定人工指定（PIPE_FLOW_ARROW）流向箭头与目标管线的方向是否相反（单源统一判据）：
        /// 对多段线在拐角顶点处出现等距多段并列时，取全部并列最近段中与箭头夹角最小的一段，
        /// 确保当且仅当全部并列最近段夹角均 &gt; 90° 时判为反向，从而数学保证翻转后必然满足 &lt; 90° 一致。
        /// </summary>
        public static bool IsPipeOppositeToPinnedArrow(
            Entity pipeEnt,
            Point3d arrowPosition,
            double arrowRotationDeg,
            out double minDist,
            out double bestSegAngle,
            out Point3d closestPoint)
        {
            (minDist, bestSegAngle, closestPoint) = GeometryHelper.GetClosestSegmentInfo(pipeEnt, arrowPosition);
            double bestDiff = Math.Abs(arrowRotationDeg - bestSegAngle);
            bestDiff = Math.Min(bestDiff, 360.0 - bestDiff);

            if (pipeEnt is Polyline pl && pl.NumberOfVertices >= 2)
            {
                const double tieEps = 1e-3;
                for (int i = 0; i < pl.NumberOfVertices - 1; i++)
                {
                    LineSegment3d seg = pl.GetLineSegmentAt(i);
                    PointOnCurve3d poc = seg.GetClosestPointTo(arrowPosition);
                    double dist = arrowPosition.Distance2dTo(poc.Point);
                    if (dist <= minDist + tieEps)
                    {
                        Vector3d vec = seg.EndPoint - seg.StartPoint;
                        if (vec.Length <= 1e-6)
                            continue;
                        double segAngle = GeometryHelper.VectorAngle(vec);
                        double diff = Math.Abs(arrowRotationDeg - segAngle);
                        diff = Math.Min(diff, 360.0 - diff);
                        if (diff < bestDiff)
                        {
                            bestDiff = diff;
                            bestSegAngle = segAngle;
                            closestPoint = poc.Point;
                        }
                    }
                }
            }

            return bestDiff > 90.0;
        }

        /// <summary>
        /// 解析指定图元作为流向箭头的代表点与朝向角度（度）：优先命中 ArrowCacheManager 缓存，回退尝试按几何/块旋转解析。
        /// </summary>
        public static bool TryGetArrowDirectionInfo(
            AcadDb.Database db,
            ObjectId arrowId,
            out Point3d position,
            out double rotationDegrees)
        {
            position = Point3d.Origin;
            rotationDegrees = 0.0;
            if (db == null || arrowId.IsNull || !arrowId.IsValid || arrowId.IsErased)
                return false;

            var cache = ArrowCacheManager.GetOrBuildCache(db);
            if (cache != null && cache.TryGetValue(arrowId, out ArrowCacheInfo cached) && cached != null)
            {
                position = cached.Position;
                rotationDegrees = cached.Rotation;
                return true;
            }

            try
            {
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    var ent = tr.GetObject(arrowId, OpenMode.ForRead, false) as Entity;
                    if (ent == null || ent.IsErased)
                        return false;

                    if (ent is BlockReference br)
                    {
                        position = br.Position;
                        double deg = br.Rotation * 180.0 / Math.PI;
                        rotationDegrees = ((deg % 360.0) + 360.0) % 360.0;
                        return true;
                    }

                    if (ent is Curve cv)
                    {
                        Vector3d dir = cv.EndPoint - cv.StartPoint;
                        if (dir.Length > 1e-4)
                        {
                            position = GeometryHelper.RepresentativePoint(cv);
                            double deg = Math.Atan2(dir.Y, dir.X) * 180.0 / Math.PI;
                            rotationDegrees = ((deg % 360.0) + 360.0) % 360.0;
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // 忽略只读解析异常
            }

            return false;
        }

        private static bool TryFindArrowInCacheByHandle(
            AcadDb.Database db,
            Dictionary<ObjectId, ArrowCacheInfo> arrowData,
            string arrowHandle,
            out ObjectId arrowId,
            out ArrowCacheInfo arrowInfo)
        {
            arrowId = ObjectId.Null;
            arrowInfo = null;
            if (db == null || string.IsNullOrWhiteSpace(arrowHandle))
                return false;

            if (long.TryParse(arrowHandle.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out long handleVal))
            {
                if (db.TryGetObjectId(new Handle(handleVal), out ObjectId candidateId) &&
                    !candidateId.IsNull && !candidateId.IsErased)
                {
                    if (arrowData != null && arrowData.TryGetValue(candidateId, out ArrowCacheInfo info) && info != null)
                    {
                        arrowId = candidateId;
                        arrowInfo = info;
                        return true;
                    }

                    // 兜底：若用户图面拾取了非默认箭头图层上的箭头图元，实时解析其位置与角度
                    if (TryGetArrowDirectionInfo(db, candidateId, out Point3d pos, out double rot))
                    {
                        arrowId = candidateId;
                        arrowInfo = new ArrowCacheInfo { Position = pos, Rotation = rot };
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 读取实体上挂载的 PIPE_FLOW_ARROW 扩展数据指定流向箭头句柄。
        /// </summary>
        public static string ReadLinkedArrowHandleFromXData(DBObject obj)
        {
            if (obj == null)
                return string.Empty;

            try
            {
                using (ResultBuffer rb = obj.GetXDataForApplication(FlowArrowXDataRegAppName))
                {
                    if (rb == null)
                        return string.Empty;

                    foreach (TypedValue tv in rb)
                    {
                        if (tv.TypeCode == (int)DxfCode.ExtendedDataAsciiString && tv.Value != null)
                        {
                            string h = tv.Value.ToString().Trim();
                            if (!string.IsNullOrEmpty(h))
                                return h;
                        }
                    }
                }
            }
            catch
            {
                // 忽略读取异常
            }

            return string.Empty;
        }

        /// <summary>
        /// 向管线写入 PIPE_FLOW_ARROW 扩展数据指定流向箭头句柄（需在写事务中且已注册 RegApp）。
        /// </summary>
        public static void WriteLinkedArrowHandleToXData(DBObject obj, string arrowHandle)
        {
            if (obj == null || string.IsNullOrWhiteSpace(arrowHandle))
                return;

            using (var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, FlowArrowXDataRegAppName),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, arrowHandle.Trim())))
            {
                obj.XData = rb;
            }
        }

        /// <summary>
        /// 清除管线上的 PIPE_FLOW_ARROW 扩展数据（用于 Undo 恢复原始未指定状态）。
        /// </summary>
        public static void ClearLinkedArrowHandleFromXData(DBObject obj)
        {
            if (obj == null)
                return;

            try
            {
                using (ResultBuffer existing = obj.GetXDataForApplication(FlowArrowXDataRegAppName))
                {
                    if (existing == null)
                        return;
                }

                using (var emptyRb = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, FlowArrowXDataRegAppName)))
                {
                    obj.XData = emptyRb;
                }
            }
            catch
            {
                // 忽略清除异常
            }
        }

        /// <summary>
        /// 确保数据库中已注册 PIPE_FLOW_ARROW 扩展数据应用名。
        /// </summary>
        public static void EnsureFlowArrowRegAppRegistered(AcadDb.Database db, Transaction tr)
        {
            if (db == null || tr == null)
                return;

            RegAppTable rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (!rat.Has(FlowArrowXDataRegAppName))
            {
                rat.UpgradeOpen();
                var record = new RegAppTableRecord { Name = FlowArrowXDataRegAppName };
                rat.Add(record);
                tr.AddNewlyCreatedDBObject(record, true);
            }
        }

        public static void UpdatePipeRelation(ObjectId pipeId, IEnumerable<ObjectId> matchedArrowIds)
        {
            HashSet<ObjectId> newArrows = new HashSet<ObjectId>(matchedArrowIds);
            var session = DocumentSessionManager.GetOrCreateSession(pipeId.Database) ?? DocumentSessionManager.GetActiveSession();
            var pipeToArrows = session != null ? session.PipeToArrows : PipeToArrows;
            var arrowToPipes = session != null ? session.ArrowToPipes : ArrowToPipes;

            // 1. 获取这根管线【上一次】匹配的箭头
            if (pipeToArrows.TryGetValue(pipeId, out HashSet<ObjectId> oldArrows))
            {
                // 找出被解绑的箭头 (原来有，现在没有了)
                foreach (ObjectId oldArrowId in oldArrows)
                {
                    if (!newArrows.Contains(oldArrowId))
                    {
                        // 从箭头的反向映射中，把这根管线踢出去
                        if (arrowToPipes.ContainsKey(oldArrowId))
                        {
                            arrowToPipes[oldArrowId].Remove(pipeId);
                            // 如果箭头底下没有管线了，可以顺手清理掉这个 Key
                            if (arrowToPipes[oldArrowId].Count == 0)
                                arrowToPipes.Remove(oldArrowId);
                        }
                    }
                }
            }

            // 2. 建立新的反向映射 (箭头 -> 管线)
            foreach (ObjectId newArrowId in newArrows)
            {
                if (!arrowToPipes.ContainsKey(newArrowId))
                {
                    arrowToPipes[newArrowId] = new HashSet<ObjectId>();
                }
                arrowToPipes[newArrowId].Add(pipeId);
            }

            // 3. 更新正向映射 (管线 -> 箭头)
            if (newArrows.Count > 0)
            {
                pipeToArrows[pipeId] = newArrows;
            }
            else
            {
                // 如果这根管线现在一个箭头都匹配不上了，直接从表里删掉
                pipeToArrows.Remove(pipeId);
            }
        }

        // ============================================================
        // ICheckRule 接口实现（Commit 1.3）
        // 将流向箭头核查算法封装为标准规则插件，支持返回统一的 CheckIssueItem 模型，
        // 同时完整保留原有的 Execute / RunChecker 方法以确保现有功能零破坏。
        // ============================================================

        /// <summary>
        /// 规则唯一标识。
        /// </summary>
        public const string DefaultRuleId = "FlowArrow";
        public string RuleId => DefaultRuleId;

        /// <summary>
        /// 规则中文显示名称。
        /// </summary>
        public string RuleName => "流向箭头核查";

        /// <summary>
        /// ICheckRule 全量核查实现：执行全图流向箭头匹配检查并转换为统一的 CheckIssueItem 字典。
        /// </summary>
        public Dictionary<ObjectId, CheckIssueItem> CheckAll(ProgressContext context = null)
        {
            var rawProblems = Execute(context);
            if (rawProblems == null)
                return null;
            return ConvertProblemsToIssues(rawProblems, null);
        }

        /// <summary>
        /// ICheckRule 局部增量核查实现：仅对受影响的管线 ID 列表重新核查，
        /// 并在更新时保留人工已标记为“已忽略（Ignored）”的判读状态。
        /// </summary>
        public Dictionary<ObjectId, CheckIssueItem> CheckIncremental(
            List<ObjectId> targetIds,
            Dictionary<ObjectId, CheckIssueItem> currentIssues = null,
            ProgressContext context = null)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var mergedIssues = session != null
                ? session.GetRuleIssueDictionary(RuleId)
                : new Dictionary<ObjectId, CheckIssueItem>();

            if (currentIssues != null)
            {
                foreach (var kvp in currentIssues)
                {
                    if (kvp.Value == null)
                        continue;

                    if (string.IsNullOrWhiteSpace(kvp.Value.RuleId) ||
                        string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        mergedIssues[kvp.Key] = kvp.Value;
                    }
                }
            }

            if (targetIds == null || targetIds.Count == 0)
                return mergedIssues;

            if (session?.DatasetContext != null)
            {
                // BUG-20 性能优化：翻转流向或旋转箭头不改动上版数据，forceRebind=false 复用缓存（若磁盘上版有更新仍自动重载）
                HomologousPipeBinder.EnsureHomologousPreviousEnriched(_db, session.DatasetContext, forceRebind: false);
            }

            Dictionary<ObjectId, ArrowCacheInfo> arrowData = ArrowCacheManager.GetOrBuildCache(_db);
            if (arrowData == null || arrowData.Count == 0)
                return mergedIssues;

            // 构造仅针对目标管线的局部 ProblemItem 容器进行重算（仅对原本存在 FlowArrow 问题的管线预置 ProblemItem）
            var localProblems = new Dictionary<ObjectId, ProblemItem>();
            foreach (ObjectId id in targetIds)
            {
                if (mergedIssues.TryGetValue(id, out CheckIssueItem existingFlowIssue) &&
                    existingFlowIssue != null &&
                    (string.IsNullOrWhiteSpace(existingFlowIssue.RuleId) ||
                     string.Equals(existingFlowIssue.RuleId, RuleId, StringComparison.OrdinalIgnoreCase)))
                {
                    localProblems[id] = new ProblemItem
                    {
                        PipeId = id,
                        IsFixed = existingFlowIssue.IsFixed
                    };
                }
            }

            using (OpenCloseTransaction tr = _db.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (ObjectId pipeId in targetIds)
                {
                    context?.Step();
                    if (pipeId.IsErased || !pipeId.IsValid)
                    {
                        if (mergedIssues.TryGetValue(pipeId, out var erasedIssue))
                            erasedIssue.Status = IssueReviewStatus.Resolved;
                        continue;
                    }

                    Entity pipeEnt = tr.GetObject(pipeId, OpenMode.ForRead) as Entity;
                    if (pipeEnt == null)
                        continue;

                    Checker(localProblems, pipeId, pipeEnt, arrowData);
                }
            }

            var updated = ConvertProblemsToIssues(localProblems, mergedIssues);
            session?.MergeRuleIssues(RuleId, updated, isIncremental: true);
            return updated;
        }

        /// <summary>
        /// ICheckRule 变更影响范围追踪实现：
        /// 当 CAD 图面中的管线或流向箭头发生增、删、改时，计算受影响需要重新核查的管线 ObjectId 集合。
        /// （将原 PaletteRefreshManager 中的硬编码业务判断收拢到本规则内部）
        /// </summary>
        public IEnumerable<ObjectId> GetAffectedTargetIds(DBObject changedObj)
        {
            var affectedIds = new HashSet<ObjectId>();
            Entity ent = changedObj as Entity;
            if (ent == null)
                return affectedIds;

            if (!(ent is Polyline || ent is Line || ent is BlockReference))
                return affectedIds;

            try
            {
                // 情况 1：被修改的对象本身就是目标管线图层上的管线
                if (PipeLayerName.Contains(ent.Layer))
                {
                    affectedIds.Add(ent.ObjectId);
                }
                // 情况 2：被修改的对象是箭头图层上的块参照（移动、旋转、新增或删除箭头）
                else if (ArrowLayerName.Contains(ent.Layer) && ent is BlockReference)
                {
                    // 2.1 先加入该箭头修改前已经绑定的管线（处理箭头移走或删除后的解绑重算）
                    var arrowToPipes = DocumentSessionManager.GetOrCreateSession(_db)?.ArrowToPipes ?? ArrowToPipes;
                    if (arrowToPipes.TryGetValue(ent.ObjectId, out HashSet<ObjectId> boundPipes))
                    {
                        foreach (ObjectId pipeId in boundPipes)
                        {
                            affectedIds.Add(pipeId);
                        }
                    }

                    // 2.2 再通过包围盒粗筛箭头当前位置附近 1.5 倍缓冲距离内的候选管线
                    // （仅当外部无正在提交的事务时才开启 OpenCloseTransaction，防止在 AppTransaction.Commit() 回调中提前关闭外层事务对象）
                    if (_db.TransactionManager == null || _db.TransactionManager.NumberOfActiveTransactions == 0)
                    {
                        double searchBuffer = MaxBufferDistance * 1.5;
                        using (OpenCloseTransaction tr = _db.TransactionManager.StartOpenCloseTransaction())
                        {
                            BlockTableRecord btr = (BlockTableRecord)tr.GetObject(_db.CurrentSpaceId, OpenMode.ForRead);
                            foreach (ObjectId oid in btr)
                            {
                                string dxfName = oid.ObjectClass.DxfName;
                                if (dxfName == "LINE" || dxfName == "LWPOLYLINE" || dxfName == "POLYLINE")
                                {
                                    Entity pipeCandidate = tr.GetObject(oid, OpenMode.ForRead) as Entity;
                                    if (pipeCandidate != null && PipeLayerName.Contains(pipeCandidate.Layer))
                                    {
                                        if (GeometryHelper.IsIntersection2D(ent, pipeCandidate, searchBuffer))
                                        {
                                            affectedIds.Add(pipeCandidate.Id);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // 对象被深度擦除时读取 Layer 可能抛出异常，安全忽略
            }

            return affectedIds;
        }

        /// <summary>
        /// 内部辅助方法：将流向核查产出的 ProblemItem 字典合并转换为统一的 CheckIssueItem 字典，
        /// 同时补充管线所在图层名称（LayerName）并保护人工“已忽略（Ignored）”状态。
        /// </summary>
        private Dictionary<ObjectId, CheckIssueItem> ConvertProblemsToIssues(
            Dictionary<ObjectId, ProblemItem> rawProblems,
            Dictionary<ObjectId, CheckIssueItem> targetIssues)
        {
            var result = targetIssues ?? new Dictionary<ObjectId, CheckIssueItem>();
            if (rawProblems == null || rawProblems.Count == 0)
                return result;

            using (OpenCloseTransaction tr = _db.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (var kvp in rawProblems)
                {
                    ObjectId pipeId = kvp.Key;
                    ProblemItem problem = kvp.Value;
                    if (problem == null)
                        continue;

                    string layerName = string.Empty;
                    if (!pipeId.IsNull && pipeId.IsValid && !pipeId.IsErased)
                    {
                        Entity ent = tr.GetObject(pipeId, OpenMode.ForRead) as Entity;
                        if (ent != null)
                            layerName = ent.Layer;
                    }

                    CheckIssueItem newIssue = CheckIssueItem.FromProblemItem(problem, RuleId, layerName, RuleName);

                    // 如果之前已经有人工判读记录，且人工明确标记为“已忽略（Ignored）”，则保留人工忽略状态
                    if (result.TryGetValue(pipeId, out CheckIssueItem existingIssue) &&
                        existingIssue != null &&
                        existingIssue.Status == IssueReviewStatus.Ignored &&
                        !problem.IsFixed)
                    {
                        newIssue.Status = IssueReviewStatus.Ignored;
                        newIssue.Remark = existingIssue.Remark;
                    }

                    result[pipeId] = newIssue;
                }
            }

            return result;
        }

        protected override void OnSuccess(Dictionary<ObjectId, ProblemItem> result, bool bOnlyUpdate = false)
        {
            if (result == null || result.Count == 0)
            {
                Ed.WriteMessage("\n检查通过，无问题。\n");
                return;
            }

            if (bOnlyUpdate)
            {
                // Commit 5.4：将 MATCHARROW 增量重算结果统一合并到当前文档会话并驱动主核查面板局部刷新
                var session = DocumentSessionManager.GetOrCreateSession(_db);
                var existingIssues = session != null
                    ? session.GetRuleIssueDictionary(RuleId)
                    : (palCheckPipe.Instance.CurrentIssues != null
                        ? palCheckPipe.Instance.CurrentIssues
                            .Where(kvp => kvp.Value != null &&
                                          (string.IsNullOrWhiteSpace(kvp.Value.RuleId) ||
                                           string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase)))
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
                        : new Dictionary<ObjectId, CheckIssueItem>());
                var convertedIssues = ConvertProblemsToIssues(result, existingIssues);
                var merged = session != null
                    ? session.MergeRuleIssues(RuleId, convertedIssues, isIncremental: true)
                    : convertedIssues;
                if (session != null && session.IssuesById.Count > 0)
                {
                    palCheckPipe.Instance.UpdateIssueItems(session.GetAllIssueItems(), isIncremental: true);
                }
                else
                {
                    palCheckPipe.Instance.UpdateIncrementalData(merged);
                }
            }
            else { 
                // 弹窗展示
                // Commit 5.4：将 MATCHARROW 全量核查结果统一归并到当前文档会话并在主核查面板 palCheckPipe 展示
                var session = DocumentSessionManager.GetOrCreateSession(_db);
                session?.RegisterActiveRule(this);
                var convertedIssues = ConvertProblemsToIssues(result, new Dictionary<ObjectId, CheckIssueItem>());
                var merged = session != null
                    ? session.MergeRuleIssues(RuleId, convertedIssues, isIncremental: false)
                    : convertedIssues;
                if (session != null && session.IssuesById.Count > 0)
                {
                    palCheckPipe.Instance.ShowIssueItems(session.GetAllIssueItems(), RuleId);
                }
                else
                {
                    palCheckPipe.Instance.Show(merged);
                }
            }
        }
    }

    /// <summary>
    /// 全局箭头缓存管理器（完全解耦）
    /// </summary>
    public static class ArrowCacheManager
    {
        // 1. 【核心】使用 readonly 立即初始化，永远不会为 null，杜绝 NullReferenceException
        private static readonly Dictionary<ObjectId, ArrowCacheInfo> _arrowCache = new Dictionary<ObjectId, ArrowCacheInfo>();
        
        // 2. 标记是否已经进行过全量加载
        private static bool _isInitialized = false;

        // 【新增】：记录当前缓存属于哪个数据库（图纸）
        private static AcadDb.Database _currentDb = null;

        /// <summary>
        /// 获取缓存（如果是第一次，则进行全量扫描）
        /// 供 FlowArrowService 的 Execute 方法调用
        /// </summary>
        public static Dictionary<ObjectId, ArrowCacheInfo> GetOrBuildCache(AcadDb.Database db)
        {
            // 【核心修复】：如果发现传入的 db 和缓存的 db 不是同一个（说明用户切换了图纸，或者打开了新图纸）
            // Commit 3.2：优先从当前图纸对应的 DocumentCheckSession 中读取和构建箭头缓存，
            // 使多张打开的 DWG 图纸各自保有独立缓存，来回切换标签页时无需清空重扫。
            var session = DocumentSessionManager.GetOrCreateSession(db);
            if (session != null && session.IsArrowCacheInitialized)
                return session.ArrowCache;

            var targetCache = session != null ? session.ArrowCache : _arrowCache;
            if (session == null && _currentDb != db)
            {
                _arrowCache.Clear();       // 清空旧图纸的缓存
                _isInitialized = false;    // 重置初始化状态
                _currentDb = db;           // 记住新的图纸
            }

            if (session == null && _isInitialized) return _arrowCache;

            // 第一次调用：全量扫描数据库
            using (Transaction tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTableRecord btr = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
                foreach (ObjectId id in btr)
                {
                    if (id.ObjectClass.DxfName == "INSERT")
                    {
                        BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                        if (br != null && CadConfig.ArrowLayers.Contains(br.Layer))
                        {
                            //if (id.Handle.ToString() == "52E6") {
                            //    ;
                            //}

                            double rotDeg = GeometryHelper.ArrowAngle(br);
                            targetCache[id] = new ArrowCacheInfo { Position = br.Position, Rotation = rotDeg };
                        }
                    }
                }
            }

            if (session != null)
            {
                session.IsArrowCacheInitialized = true;
                return session.ArrowCache;
            }
            _isInitialized = true;
            return _arrowCache;
        }

        /// <summary>
        /// 供外部事件 Db_ObjectErased 调用
        /// </summary>
        public static void RemoveArrow(ObjectId id)
        {
            // 如果还没初始化过，说明缓存是空的，不需要移除
            var session = DocumentSessionManager.GetOrCreateSession(id.Database);
            if (session != null)
            {
                if (session.IsArrowCacheInitialized)
                    session.ArrowCache.Remove(id);
                return;
            }
            if (!_isInitialized) return; 

        // 【安全防护】：只处理当前图纸的事件，防止后台其他图纸的修改污染当前缓存
            if (id.Database != _currentDb) return;
            
            if (_arrowCache.ContainsKey(id))
            {
                _arrowCache.Remove(id);
            }
        }

        /// <summary>
        /// 供外部事件 Db_ObjectAppended 和 Db_ObjectModified 调用
        /// </summary>
        public static void UpdateArrow(DBObject obj)
        {
            if (obj == null) return;
            var session = DocumentSessionManager.GetOrCreateSession(obj.Database);
            if (session != null)
            {
                if (!session.IsArrowCacheInitialized) return;
                if (obj is BlockReference brSession)
                {
                    if (CadConfig.ArrowLayers.Contains(brSession.Layer))
                    {
                        double rotDeg = GeometryHelper.ArrowAngle(brSession);
                        session.ArrowCache[brSession.Id] = new ArrowCacheInfo { Position = brSession.Position, Rotation = rotDeg };
                    }
                    else
                    {
                        session.ArrowCache.Remove(brSession.Id);
                    }
                }
                return;
            }
            if (!_isInitialized) return;
            if (obj == null) return;

            // 【安全防护】：只处理当前图纸的事件
            if (obj.Database != _currentDb) return;

            if (obj is BlockReference br)
            {
                if (CadConfig.ArrowLayers.Contains(br.Layer))
                {
                    double rotDeg = GeometryHelper.ArrowAngle(br);
                    _arrowCache[br.Id] = new ArrowCacheInfo { Position = br.Position, Rotation = rotDeg };
                }
                else
                {
                    // 如果图层被改成了非箭头图层，从缓存中剔除
                    RemoveArrow(br.Id);
                }
            }
        }

        /// <summary>
        /// 强制清空缓存（比如切换图纸或手动要求重算时调用）
        /// </summary>
        public static void ClearCache()
        {
            DocumentSessionManager.GetActiveSession()?.ClearArrowCache();
            _arrowCache.Clear(); // readonly 允许 Clear
            _isInitialized = false;
            _currentDb = null;
        }
    }
}