using Microsoft.Xaml.Behaviors;
using process_pipeline.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace process_pipeline.Core
{
    // Behavior: 处理 CAD 主题同步（支持 UserControl 与 Window 等任意 FrameworkElement）
    public class CadThemeBehavior : Behavior<FrameworkElement>
    {
        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject != null)
            {
                CadThemes.ApplyCadTheme(AssociatedObject);
            }
            AcadApp.SystemVariableChanged += AcadApp_SystemVariableChanged;
        }

        protected override void OnDetaching()
        {
            AcadApp.SystemVariableChanged -= AcadApp_SystemVariableChanged;
            base.OnDetaching();
        }

        private void AcadApp_SystemVariableChanged(object sender, Autodesk.AutoCAD.ApplicationServices.SystemVariableChangedEventArgs e)
        {
            try
            {
                if (e != null && string.Equals(e.Name, "COLORTHEME", StringComparison.OrdinalIgnoreCase))
                {
                    // 使用 Background 优先级异步调度，避免在 AutoCAD 原生 SysVarReactor 广播栈中
                    // 与 AcLayer.dll (LayerManagerControl.SyncTheme) 同步竞争 Win32 GDI/ImageList 上下文
                    AssociatedObject?.Dispatcher?.BeginInvoke(
                        new Action(() =>
                        {
                            try { if (AssociatedObject != null) CadThemes.ApplyCadTheme(AssociatedObject); } catch { }
                        }),
                        System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            catch
            {
                // 严防异常穿透回 AutoCAD SysVarReactor
            }
        }
    }

    // Behavior: 处理 CAD 选择同步（支持 MDI 多文档切换自动重绑 + 双面板程序化选择隔离，Stage 7 Commit 7.4）
    public class CadSelectionSyncBehavior : Behavior<UserControl>
    {
        private static int _programmaticSuppressDepth;
        private static long _suppressUntilUtcTicks;

        /// <summary>
        /// 当前是否处于任一面板发起的程序化 CAD 选择屏蔽期内（防止面板调用 SetImpliedSelection 引发另一面板抢占选中与覆写高亮）。
        /// </summary>
        public static bool IsSyncSuppressed =>
            System.Threading.Volatile.Read(ref _programmaticSuppressDepth) > 0 ||
            DateTime.UtcNow.Ticks < System.Threading.Volatile.Read(ref _suppressUntilUtcTicks);

        /// <summary>
        /// 开启程序化 CAD 选择同步屏蔽作用域（支持嵌套，退出后保留短暂尾随冷却窗口以吸收 AutoCAD 延迟派发的 ImpliedSelectionChanged）。
        /// </summary>
        public static IDisposable SuppressSyncScope(int trailingCooldownMs = 120)
        {
            System.Threading.Interlocked.Increment(ref _programmaticSuppressDepth);
            return new SyncSuppressToken(trailingCooldownMs);
        }

        private sealed class SyncSuppressToken : IDisposable
        {
            private readonly int _trailingCooldownMs;
            private int _disposed;

            public SyncSuppressToken(int trailingCooldownMs)
            {
                _trailingCooldownMs = Math.Max(0, trailingCooldownMs);
            }

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                if (_trailingCooldownMs > 0)
                {
                    long untilTicks = DateTime.UtcNow.AddMilliseconds(_trailingCooldownMs).Ticks;
                    long prev = System.Threading.Volatile.Read(ref _suppressUntilUtcTicks);
                    if (untilTicks > prev)
                    {
                        System.Threading.Interlocked.Exchange(ref _suppressUntilUtcTicks, untilTicks);
                    }
                }

                System.Threading.Interlocked.Decrement(ref _programmaticSuppressDepth);
            }
        }

        private Autodesk.AutoCAD.ApplicationServices.Document _subscribedDocument;

        // 可选：添加属性让 UserControl 自定义逻辑
        public static readonly DependencyProperty OnCadSelectionChangedProperty =
                DependencyProperty.Register(nameof(OnCadSelectionChanged), typeof(ICommand),
                    typeof(CadSelectionSyncBehavior), new PropertyMetadata(null));

        public ICommand OnCadSelectionChanged
        {
            get => (ICommand)GetValue(OnCadSelectionChangedProperty);
            set => SetValue(OnCadSelectionChangedProperty, value);
        }

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AcadApp.DocumentManager != null)
            {
                AcadApp.DocumentManager.DocumentActivated += DocumentManager_DocumentActivated;
                AcadApp.DocumentManager.DocumentToBeDestroyed += DocumentManager_DocumentToBeDestroyed;
                AttachToDocument(AcadApp.DocumentManager.MdiActiveDocument);
            }
        }

        protected override void OnDetaching()
        {
            if (AcadApp.DocumentManager != null)
            {
                AcadApp.DocumentManager.DocumentActivated -= DocumentManager_DocumentActivated;
                AcadApp.DocumentManager.DocumentToBeDestroyed -= DocumentManager_DocumentToBeDestroyed;
            }
            AttachToDocument(null);
            base.OnDetaching();
        }

        private void DocumentManager_DocumentActivated(object sender, Autodesk.AutoCAD.ApplicationServices.DocumentCollectionEventArgs e)
        {
            try
            {
                AttachToDocument(e?.Document ?? AcadApp.DocumentManager?.MdiActiveDocument);
            }
            catch { }
        }

        private void DocumentManager_DocumentToBeDestroyed(object sender, Autodesk.AutoCAD.ApplicationServices.DocumentCollectionEventArgs e)
        {
            try
            {
                if (e?.Document != null && Equals(_subscribedDocument, e.Document))
                {
                    AttachToDocument(null);
                }
            }
            catch { }
        }

        private void AttachToDocument(Autodesk.AutoCAD.ApplicationServices.Document doc)
        {
            if (Equals(_subscribedDocument, doc))
                return;

            if (_subscribedDocument != null)
            {
                try
                {
                    _subscribedDocument.ImpliedSelectionChanged -= Editor_ImpliedSelectionChanged;
                }
                catch
                {
                    // 忽略已销毁文档的事件解绑异常
                }
                _subscribedDocument = null;
            }

            if (doc != null)
            {
                try
                {
                    doc.ImpliedSelectionChanged += Editor_ImpliedSelectionChanged;
                    _subscribedDocument = doc;
                }
                catch
                {
                    _subscribedDocument = null;
                }
            }
        }

        private void Editor_ImpliedSelectionChanged(object sender, EventArgs e)
        {
            try
            {
                if (AssociatedObject == null || IsSyncSuppressed)
                    return;

                // 统一使用非阻塞 BeginInvoke 推迟至 WPF 背景消息队列，严禁在 AutoCAD 选择集事件内同步阻塞 Dispatcher.Invoke
                AssociatedObject.Dispatcher?.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (IsSyncSuppressed)
                            return;

                        ICommand cmd = OnCadSelectionChanged;
                        if (cmd != null && cmd.CanExecute(null))
                        {
                            cmd.Execute(null);
                        }
                    }
                    catch (Exception ex)
                    {
                        NLog.LogManager.GetCurrentClassLogger().Error(ex, "CadSelectionSyncBehavior 异步命令执行失败");
                    }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "CadSelectionSyncBehavior.Editor_ImpliedSelectionChanged 调度异常");
            }
        }
    }
}
