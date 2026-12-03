using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Forms;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace process_pipeline.Utils
{
    public class SysVarScope : IDisposable
    {
        private readonly Dictionary<string, object> _old = new Dictionary<string, object>();
        private bool _disposed;

        public SysVarScope(Dictionary<string, object> newValues)
        {
            foreach (var kv in newValues)
            {
                try
                {
                    _old[kv.Key] = AcadApp.GetSystemVariable(kv.Key);
                    AcadApp.SetSystemVariable(kv.Key, kv.Value);
                }
                catch
                {
                    // 某些CAD不支持该变量时忽略
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var kv in _old)
            {
                try
                {
                    AcadApp.SetSystemVariable(kv.Key, kv.Value);
                }
                catch
                {
                    // 恢复失败也不阻断
                }
            }
        }
    }

    public static class DbgLog
    {
        private const string Prefix = "\n[Debug] ";
        
        [Conditional("DEBUG")]
        public static void Write(Editor ed, string message)
        {
            ed.WriteMessage(Prefix + message);
        }

        [Conditional("DEBUG")]
        public static void Write(Editor ed, string format, params object[] args)
        {
            if (ed == null) return;
            ed.WriteMessage(Prefix + string.Format(format, args));
        }
    }

    public class SortableBindingList<T> : BindingList<T>
    {
        // 分离「原始数据源」和「当前显示的数据源」
        private readonly List<T> _originalSourceList; // 永久保存原始数据，不修改
        private List<T> _currentSourceList;           // 排序后的当前数据
        //private List<T> _sourceList; // 原始数据源
        private PropertyDescriptor _sortProperty; // 排序字段
        private ListSortDirection _sortDirection; // 排序方向

        // 重写IBindingList的排序属性，标记支持排序
        protected override bool SupportsSortingCore => true; // 关键：告诉DataGridView支持排序
        protected override bool IsSortedCore => _sortProperty != null; // 是否正在排序
        protected override ListSortDirection SortDirectionCore => _sortDirection; // 当前排序方向
        protected override PropertyDescriptor SortPropertyCore => _sortProperty; // 当前排序字段

        public SortableBindingList(List<T> list)
        {
            // 原始数据永久保存，不修改
            _originalSourceList = new List<T>(list ?? new List<T>());
            // 当前数据初始化为原始数据的副本
            _currentSourceList = new List<T>(_originalSourceList);
            ResetItems();
        }

        // 重置列表项
        private void ResetItems()
        {
            RaiseListChangedEvents = false;
            ClearItems();
            foreach (var item in _currentSourceList)
            {
                Add(item);
            }
            RaiseListChangedEvents = true;
            OnListChanged(new ListChangedEventArgs(ListChangedType.Reset, -1));
        }

        // 重写标准排序方法（IBindingList要求）
        protected override void ApplySortCore(PropertyDescriptor prop, ListSortDirection direction)
        {
            //Sort(prop, direction);
            // 强制首次反向（仅当当前未排序时）
            if (_sortProperty == null && direction == ListSortDirection.Ascending)
                direction = ListSortDirection.Descending;
            Sort(prop, direction);
        }

        // 取消排序的实现
        protected override void RemoveSortCore()
        {
            _sortProperty = null;
            _sortDirection = ListSortDirection.Ascending;
            _currentSourceList = new List<T>(_originalSourceList); // 恢复原始数据
            ResetItems();
        }

        // 重写Sort方法，修复null值问题
        public void Sort(PropertyDescriptor prop, ListSortDirection direction)
        {
            if (prop == null || _originalSourceList == null || _originalSourceList.Count <= 1)
                return;

            _sortProperty = prop;
            _sortDirection = direction;

            try
            {
                // 核心修复5：处理null值，避免空引用异常
                _currentSourceList  = direction == ListSortDirection.Ascending
                    ? _originalSourceList.OrderBy(x =>
                    {
                        var value = prop.GetValue(x);
                        return value ?? DBNull.Value; // null值转为DBNull，避免排序报错
                    }).ToList()
                    : _originalSourceList.OrderByDescending(x =>
                    {
                        var value = prop.GetValue(x);
                        return value ?? DBNull.Value;
                    }).ToList();

                // 刷新列表
                ResetItems();
            }
            catch (System.Exception ex)
            {
                // 捕获排序异常（比如属性类型不支持比较）
                System.Diagnostics.Debug.WriteLine($"排序失败：{ex.Message}");
            }
        }

        // 获取当前排序状态（供UI同步图标）
        public (PropertyDescriptor Prop, ListSortDirection Direction) GetCurrentSortState()
        {
            return (_sortProperty, _sortDirection);
        }
    }

    /// <summary>
    /// AutoCAD 宿主（acad.exe / accoreconsole.exe）不读取插件 DLL 同级的 app.config bindingRedirect，
    /// 负责将 netstandard2.0 依赖库（如 NetTopologySuite.IO.Esri.Shapefile）引用的旧版 System.Buffers / System.Memory 等
    /// 安全重定向至插件同目录下的实际版本，彻底避免 FileNotFoundException / FileLoadException。
    /// </summary>
    public static class PluginAssemblyResolver
    {
        private static int _registered;

        [ThreadStatic]
        private static bool _isResolving;

        private static readonly HashSet<string> RedirectableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Buffers",
            "System.Memory",
            "System.Numerics.Vectors",
            "System.Runtime.CompilerServices.Unsafe",
            "NetTopologySuite",
            "NetTopologySuite.Features",
            "NetTopologySuite.IO.Esri.Shapefile"
        };

        public static void EnsureRegistered()
        {
            if (Interlocked.CompareExchange(ref _registered, 1, 0) != 0)
                return;

            try
            {
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            }
            catch
            {
                Interlocked.Exchange(ref _registered, 0);
            }
        }

        public static void Unregister()
        {
            if (Interlocked.Exchange(ref _registered, 0) == 0)
                return;

            try
            {
                AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
            }
            catch
            {
                // 忽略卸载异常
            }
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            if (_isResolving || string.IsNullOrWhiteSpace(args?.Name))
                return null;

            string simpleName;
            try
            {
                simpleName = new AssemblyName(args.Name).Name;
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(simpleName) || !RedirectableNames.Contains(simpleName))
                return null;

            _isResolving = true;
            try
            {
                foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }

                string pluginDir = Path.GetDirectoryName(typeof(PluginAssemblyResolver).Assembly.Location);
                if (!string.IsNullOrEmpty(pluginDir))
                {
                    string candidate = Path.Combine(pluginDir, simpleName + ".dll");
                    if (File.Exists(candidate))
                    {
                        return Assembly.LoadFrom(candidate);
                    }
                }
            }
            catch
            {
                // 忽略解析异常交由 CLR 默认处理
            }
            finally
            {
                _isResolving = false;
            }

            return null;
        }
    }

    public class PluginStartup : IExtensionApplication
    {
        private static readonly Logger StartupLogger = LogManager.GetCurrentClassLogger();
        private static bool _exceptionHooksRegistered;

        /// <summary>
        /// 插件加载时自动执行 (NETLOAD 或 CAD 启动时)
        /// </summary>
        public void Initialize()
        {
            try
            {
                // 注册托管依赖程序集版本重定向（解决 AutoCAD 宿主忽略 DLL bindingRedirect 的问题）
                PluginAssemblyResolver.EnsureRegistered();

                // 强制唤醒配置类，立刻读取 Config.json 并检查错误
                CadConfig.EnsureLoaded();

                // ⭐ 1. 配置 NLog（仅执行一次，整个插件生命周期有效）
                LoggerSetup.Configure();

                // ⭐ 2. 注册全局未处理异常与后台任务异常诊断钩子，确保致命异常发生时第一时间落盘上下文与完整堆栈
                RegisterGlobalDiagnosticHooks();
            }
            catch
            {
                // 防止初始化过程中的意外错误导致整个插件加载失败
            }
        }

        private static void RegisterGlobalDiagnosticHooks()
        {
            if (_exceptionHooksRegistered)
                return;

            _exceptionHooksRegistered = true;
            try { AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException; } catch { }
            try { TaskScheduler.UnobservedTaskException += OnUnobservedTaskException; } catch { }
            try
            {
                if (System.Windows.Application.Current != null)
                {
                    System.Windows.Application.Current.DispatcherUnhandledException += OnDispatcherUnhandledException;
                }
            }
            catch { }
        }

        private static void UnregisterGlobalDiagnosticHooks()
        {
            if (!_exceptionHooksRegistered)
                return;

            _exceptionHooksRegistered = false;
            try { AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException; } catch { }
            try { TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException; } catch { }
            try
            {
                if (System.Windows.Application.Current != null)
                {
                    System.Windows.Application.Current.DispatcherUnhandledException -= OnDispatcherUnhandledException;
                }
            }
            catch { }
        }

        private static string CaptureCadContextSummary()
        {
            try
            {
                var dm = AcadApp.DocumentManager;
                var activeDoc = dm?.MdiActiveDocument;
                string docName = activeDoc != null && !activeDoc.IsDisposed ? activeDoc.Name : "<null>";
                string cmd = activeDoc != null && !activeDoc.IsDisposed ? (activeDoc.CommandInProgress ?? string.Empty) : string.Empty;
                int docCount = dm != null ? dm.Count : 0;
                bool isAppCtx = dm != null && dm.IsApplicationContext;
                return $"DocCount={docCount}, ActiveDoc={docName}, CommandInProgress='{cmd}', IsAppContext={isAppCtx}";
            }
            catch
            {
                return "CadContext=<unavailable>";
            }
        }

        private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                var ex = e?.ExceptionObject as System.Exception;
                StartupLogger.Fatal(ex, $"[UnhandledException] IsTerminating={e?.IsTerminating}, {CaptureCadContextSummary()}, Raw={e?.ExceptionObject}");
                LogManager.Flush();
            }
            catch { }
        }

        private static void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                StartupLogger.Error(e?.Exception, $"[UnobservedTaskException] {CaptureCadContextSummary()}");
                e?.SetObserved();
                LogManager.Flush();
            }
            catch { }
        }

        private static void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                StartupLogger.Fatal(e?.Exception, $"[DispatcherUnhandledException] {CaptureCadContextSummary()}");
                LogManager.Flush();
            }
            catch { }
        }

        /// <summary>
        /// 插件卸载或 CAD 关闭时自动执行：反注册瞬态 DrawableOverrule、清理全局事件并刷出 NLog 日志。
        /// </summary>
        public void Terminate()
        {
            try { GraphicManager.Shutdown(); } catch { }
            UnregisterGlobalDiagnosticHooks();
            PluginAssemblyResolver.Unregister();
            try { LogManager.Flush(); } catch { }
        }
    }
}
