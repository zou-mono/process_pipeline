using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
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

            PipeAttributePaletteManager.Instance.ShowForActiveDocument();
            Ed?.WriteMessage("\n[PIPEATTR] 已打开管线属性编辑面板（ArcGIS Identify 侧边模式）。\n");
        }
    }
}
