using Autodesk.AutoCAD.Runtime;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// General Information about an assembly is controlled through the following
// set of attributes. Change these attribute values to modify the information
// associated with an assembly.
[assembly: AssemblyTitle("process_pipeline")]
[assembly: AssemblyDescription("")]
[assembly: AssemblyConfiguration("")]
[assembly: AssemblyCompany("")]
[assembly: AssemblyProduct("process_pipeline")]
[assembly: AssemblyCopyright("Copyright ©  2026")]
[assembly: AssemblyTrademark("")]
[assembly: AssemblyCulture("")]

// Setting ComVisible to false makes the types in this assembly not visible
// to COM components.  If you need to access a type in this assembly from
// COM, set the ComVisible attribute to true on that type.
[assembly: ComVisible(false)]

// The following GUID is for the ID of the typelib if this project is exposed to COM
[assembly: Guid("a1567de5-ca4e-4200-ab84-90e802030009")]

// Version information for an assembly consists of the following four values:
//
//      Major Version
//      Minor Version
//      Build Number
//      Revision
//
// You can specify all the values or you can default the Build and Revision Numbers
// by using the '*' as shown below:
// [assembly: AssemblyVersion("1.0.*")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

[assembly: CommandClass(typeof(process_pipeline.Commands.FlowArrowCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.SelectByHandleCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.ReversePolylineCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.ClearLayerCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.CheckPipeCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.MatchGroupCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.CheckPlanDataCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.MatchPipe))]
[assembly: CommandClass(typeof(process_pipeline.Commands.CompareSegment))]
[assembly: CommandClass(typeof(process_pipeline.Commands.MaintainPipe))]
[assembly: CommandClass(typeof(process_pipeline.Commands.CheckQualityCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.UnifiedMenuCommands))]
[assembly: CommandClass(typeof(process_pipeline.Commands.PipeAttributeEditorCommands))]
[assembly: CommandClass(typeof(process_pipeline.Core.CadNativeUndoStepCommands))]
[assembly: InternalsVisibleTo("Cad.Plugin")]
