using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
using process_pipeline.Core.AttributeEditor;
using process_pipeline.Core.Config;
using process_pipeline.Forms;

namespace process_pipeline.Commands
{
    /// <summary>
    /// 管线属性编辑侧边停靠面板正式命令入口（Stage 12 里程碑 12.1：PIPEATTR）。
    /// </summary>
    public class PipeAttributeEditorCommands : CadCommandBase
    {
        [CommandMethod("PIPEATTR", CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public override void Execute()
        {
            if (Doc == null)
                return;

            if (ConfigManager.IsHeadlessOrSuppressedUi)
            {
                Ed?.WriteMessage("\n[PIPEATTR] 当前处于无界面模式，跳过侧边属性面板弹窗。\n");
                return;
            }

            // 静默执行基础自动匹配核查（CHKCUR 新版数据 + CHKATTR 图属标注 + CHKFLOW 流向箭头），
            // 自动填充可识别属性，并同步打开主核查窗口列出需要人工核对的问题。
            CheckPipelineCoordinator.ExecuteFullPipelineCheck(
                Doc.Database,
                Doc.Editor,
                allowInteractiveDialog: false,
                showPalette: true);

            PipeAttributePaletteManager.Instance.ShowForActiveDocument();
            Ed?.WriteMessage("\n[PIPEATTR] 已完成基础自动匹配并打开核查窗口与管线属性编辑面板。\n");
        }

        /// <summary>
        /// 供后台隔离进程（accoreconsole.exe）内部调用的标准成果 DWG 导出工作命令。
        /// </summary>
        [CommandMethod(PipeStandardDwgBackgroundExporter.WorkerCommandName, CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public void ExecuteBackgroundStandardDwgExportWorker()
        {
            PipeStandardDwgBackgroundExporter.ExecuteWorkerCommand(msg => Ed?.WriteMessage(msg));
        }
    }
}
