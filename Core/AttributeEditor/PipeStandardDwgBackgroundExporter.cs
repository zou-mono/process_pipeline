using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Windows;
using Newtonsoft.Json;
using NLog;
using process_pipeline.Core.Config;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace process_pipeline.Core.AttributeEditor
{
    /// <summary>
    /// 标准成果 DWG 后台独立进程（accoreconsole.exe）异步导出引擎与 CAD 右下角原生状态栏进度/气泡控制器。
    /// 说明：AutoCAD 底层 ObjectDBX 数据库严格为单线程模型，禁止在 acad.exe 进程内开普通子线程操作 Database；
    /// 本引擎仿照 AutoCAD 原生“后台打印/发布”机制，主线程先快速只读采集数据包，再由后台线程拉起隔离的 accoreconsole.exe
    /// 子进程执行构建与保存，确保导出大批量管线时 AutoCAD 主界面 100% 流畅不卡顿。
    /// </summary>
    public static class PipeStandardDwgBackgroundExporter
    {
        public const string WorkerCommandName = "PIPEATTR_BGEXPORT_WORKER";
        public const string EnvJobFile = "PIPE_STD_EXPORT_JOB_FILE";
        public const string EnvResultFile = "PIPE_STD_EXPORT_RESULT_FILE";
        public const string ProgressLinePrefix = "@@BG_STD_EXPORT_PROGRESS|";

        private static readonly NLog.Logger Log = LogManager.GetCurrentClassLogger();
        private static int _activeBackgroundJobs;
        private static NativeStatusBarProgressHost _activeToastHost;

        /// <summary>
        /// 当前是否已有后台导出任务正在运行（防止重复点击并发拉起多个子进程）。
        /// </summary>
        public static bool IsBackgroundExportRunning => Volatile.Read(ref _activeBackgroundJobs) > 0;

        /// <summary>
        /// 根据 Config.json 阈值（General.BackgroundExportPipeThreshold，默认 2000）判断是否应自动切换为后台异步导出。
        /// </summary>
        public static bool ShouldUseBackgroundExport(int pipeCount, bool forceForeground = false)
        {
            if (forceForeground || ConfigManager.IsHeadlessOrSuppressedUi)
                return false;

            int threshold = CadConfig.General?.GetEffectiveBackgroundExportPipeThreshold()
                            ?? GeneralSettings.DefaultBackgroundExportPipeThreshold;
            if (pipeCount < threshold)
                return false;

            return !string.IsNullOrWhiteSpace(ResolveAcCoreConsolePath());
        }

        /// <summary>
        /// 自动探测当前 AutoCAD 同目录下的 accoreconsole.exe 路径。
        /// </summary>
        public static string ResolveAcCoreConsolePath()
        {
            try
            {
                string procExe = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(procExe))
                {
                    string procDir = Path.GetDirectoryName(procExe);
                    if (!string.IsNullOrEmpty(procDir))
                    {
                        string cand = Path.Combine(procDir, "accoreconsole.exe");
                        if (File.Exists(cand))
                            return cand;
                    }
                }
            }
            catch
            {
                // 忽略部分受限环境下读取 MainModule 异常
            }

            try
            {
                string acdbDir = Path.GetDirectoryName(typeof(Database).Assembly.Location);
                if (!string.IsNullOrEmpty(acdbDir))
                {
                    string cand = Path.Combine(acdbDir, "accoreconsole.exe");
                    if (File.Exists(cand))
                        return cand;
                }
            }
            catch
            {
                // 忽略回退探测异常
            }

            return null;
        }

        /// <summary>
        /// 供前景快速导出完成后在 AutoCAD 右下角弹出一致的原生通知气泡（带“打开导出文件所在文件夹”链接，关闭后自动回收托盘图标）。
        /// </summary>
        public static void ShowCompletionBubble(
            PipeStandardDwgExportResult result,
            Dispatcher uiDispatcher = null)
        {
            if (result == null || !result.Succeeded || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var dispatcher = uiDispatcher ?? Dispatcher.CurrentDispatcher;
            string fileName = !string.IsNullOrWhiteSpace(result.OutputPath)
                ? Path.GetFileName(result.OutputPath)
                : "标准成果.dwg";

            DispatchUi(dispatcher, () =>
            {
                try
                {
                    _activeToastHost?.CompleteCancelled();
                    var host = new NativeStatusBarProgressHost(
                        dispatcher,
                        fileName,
                        result.TotalExportedCount,
                        cancelAction: null);
                    _activeToastHost = host;
                    host.AttachTrayOnly();

                    // 延迟一个消息帧再调用 ShowBubbleWindow，确保 AutoCAD 状态栏托盘槽位已完成视觉创建
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (ReferenceEquals(_activeToastHost, host))
                        {
                            host.CompleteSucceeded(result);
                        }
                    }), DispatcherPriority.Background);
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, "显示导出完成右下角气泡通知失败");
                }
            });
        }

        /// <summary>
        /// 启动标准成果 DWG 后台异步导出并在 CAD 右下角原生状态栏实时展示进度，完成后弹出常驻通知气泡（带打开文件夹链接）。
        /// </summary>
        public static bool TryStartBackgroundExportWithStatusBar(
            PipeStandardDwgExporter.PipeStandardDwgExportPackage package,
            Dispatcher uiDispatcher,
            Action<string> onPanelStatusChanged,
            Action<PipeStandardDwgExportResult, Exception, bool> onCompleted = null)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));

            return TryRunCustomBackgroundExportWithStatusBar(
                taskShortLabel: "导出 DWG",
                taskFullTitle: "标准成果 DWG",
                outputFileName: Path.GetFileName(package.OutputPath),
                pipeCount: package.Items?.Count ?? 0,
                uiDispatcher: uiDispatcher,
                onPanelStatusChanged: onPanelStatusChanged,
                workFunc: (reportProgress, ct) => RunWorkerProcessAsync(
                    package,
                    onProgress: reportProgress,
                    cancellationToken: ct),
                onCompleted: onCompleted);
        }

        /// <summary>
        /// 通用后台异步导出调度器（供标准成果 DWG 后台进程与 GIS Shapefile 后台线程共同复用 CAD 右下角原生状态栏进度与常驻完成气泡）。
        /// </summary>
        internal static bool TryRunCustomBackgroundExportWithStatusBar(
            string taskShortLabel,
            string taskFullTitle,
            string outputFileName,
            int pipeCount,
            Dispatcher uiDispatcher,
            Action<string> onPanelStatusChanged,
            Func<Action<int, string>, CancellationToken, Task<PipeStandardDwgExportResult>> workFunc,
            Action<PipeStandardDwgExportResult, Exception, bool> onCompleted = null)
        {
            if (workFunc == null)
                throw new ArgumentNullException(nameof(workFunc));

            if (Interlocked.CompareExchange(ref _activeBackgroundJobs, 1, 0) != 0)
            {
                onPanelStatusChanged?.Invoke("已有导出任务正在后台运行，请等待当前任务完成或右键状态栏取消");
                return false;
            }

            string shortLabel = !string.IsNullOrWhiteSpace(taskShortLabel) ? taskShortLabel.Trim() : "导出";
            string fullTitle = !string.IsNullOrWhiteSpace(taskFullTitle) ? taskFullTitle.Trim() : "成果文件";
            var cts = new CancellationTokenSource();
            var statusHost = new NativeStatusBarProgressHost(
                uiDispatcher ?? Dispatcher.CurrentDispatcher,
                outputFileName,
                pipeCount,
                cancelAction: () =>
                {
                    try { cts.Cancel(); } catch { }
                },
                taskShortLabel: shortLabel,
                taskFullTitle: fullTitle);

            statusHost.Attach();
            onPanelStatusChanged?.Invoke($"已转入后台导出 {fullTitle}（{pipeCount} 条管线 → {outputFileName}），可继续操作图纸，进度见 CAD 右下角状态栏");

            Task.Run(async () =>
            {
                PipeStandardDwgExportResult result = null;
                Exception error = null;
                bool cancelled = false;
                try
                {
                    result = await workFunc(
                        (pct, stage) =>
                        {
                            statusHost.UpdateProgress(pct, stage);
                            DispatchUi(uiDispatcher, () =>
                            {
                                onPanelStatusChanged?.Invoke($"后台{shortLabel} {pct}%：{stage}（可继续操作图纸）");
                            });
                        },
                        cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    error = ex;
                    Log.Error(ex, $"后台导出 {fullTitle} 失败");
                }
                finally
                {
                    Interlocked.Exchange(ref _activeBackgroundJobs, 0);
                    cts.Dispose();
                }

                DispatchUi(uiDispatcher, () =>
                {
                    if (cancelled)
                    {
                        statusHost.CompleteCancelled();
                        onPanelStatusChanged?.Invoke($"已取消后台导出 {fullTitle}");
                    }
                    else if (error != null || result == null || !result.Succeeded)
                    {
                        string errMsg = error?.Message ?? result?.SummaryMessage ?? "后台导出任务异常中止";
                        if (!ReferenceEquals(_activeToastHost, statusHost))
                            _activeToastHost?.CompleteCancelled();
                        _activeToastHost = statusHost;
                        statusHost.CompleteFailed(errMsg);
                        onPanelStatusChanged?.Invoke($"后台导出 {fullTitle} 失败：{errMsg}");
                    }
                    else
                    {
                        if (!ReferenceEquals(_activeToastHost, statusHost))
                            _activeToastHost?.CompleteCancelled();
                        _activeToastHost = statusHost;
                        statusHost.CompleteSucceeded(result);
                        onPanelStatusChanged?.Invoke(result.SummaryMessage);
                    }

                    onCompleted?.Invoke(result, error, cancelled);
                });
            });

            return true;
        }

        /// <summary>
        /// 在独立后台线程启动无界面 accoreconsole.exe 子进程执行数据包导出并返回最终结果（同步/异步测试均可直接调用）。
        /// </summary>
        public static Task<PipeStandardDwgExportResult> RunWorkerProcessAsync(
            PipeStandardDwgExporter.PipeStandardDwgExportPackage package,
            Action<int, string> onProgress = null,
            CancellationToken cancellationToken = default(CancellationToken),
            string explicitPluginDllPath = null,
            int timeoutMs = 600000)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));

            return Task.Run(() => RunWorkerProcessCore(
                package,
                onProgress,
                cancellationToken,
                explicitPluginDllPath,
                timeoutMs), cancellationToken);
        }

        private static PipeStandardDwgExportResult RunWorkerProcessCore(
            PipeStandardDwgExporter.PipeStandardDwgExportPackage package,
            Action<int, string> onProgress,
            CancellationToken cancellationToken,
            string explicitPluginDllPath,
            int timeoutMs)
        {
            string accorePath = ResolveAcCoreConsolePath();
            if (string.IsNullOrWhiteSpace(accorePath) || !File.Exists(accorePath))
                throw new FileNotFoundException("未找到 AutoCAD 同目录下的 accoreconsole.exe，无法启动后台导出进程。");

            string pluginDllPath = !string.IsNullOrWhiteSpace(explicitPluginDllPath)
                ? Path.GetFullPath(explicitPluginDllPath)
                : typeof(PipeStandardDwgExporter).Assembly.Location;
            if (string.IsNullOrWhiteSpace(pluginDllPath) || !File.Exists(pluginDllPath))
                throw new FileNotFoundException($"未找到插件程序集文件：{pluginDllPath}");

            string token = Guid.NewGuid().ToString("N");
            string tempDir = Path.GetTempPath();
            string jobFile = Path.Combine(tempDir, $"pipe_std_export_{token}.job.json");
            string resultFile = Path.Combine(tempDir, $"pipe_std_export_{token}.result.json");
            string scrFile = Path.Combine(tempDir, $"pipe_std_export_{token}.scr");

            try
            {
                onProgress?.Invoke(2, "准备导出数据包");
                string jobJson = JsonConvert.SerializeObject(package, Formatting.None);
                File.WriteAllText(jobFile, jobJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                string scriptBody = string.Join("\r\n", new[]
                {
                    "FILEDIA",
                    "0",
                    "SECURELOAD",
                    "0",
                    "NETLOAD",
                    $"\"{pluginDllPath}\"",
                    WorkerCommandName,
                    "_.QUIT",
                    "Y",
                    string.Empty
                });
                File.WriteAllText(scrFile, scriptBody, Encoding.Default);

                onProgress?.Invoke(5, "启动后台导出引擎");

                var psi = new ProcessStartInfo
                {
                    FileName = accorePath,
                    Arguments = $"/s \"{scrFile}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.Unicode,
                    StandardErrorEncoding = Encoding.Unicode,
                    WorkingDirectory = tempDir
                };
                psi.EnvironmentVariables[EnvJobFile] = jobFile;
                psi.EnvironmentVariables[EnvResultFile] = resultFile;

                using (var proc = new Process { StartInfo = psi })
                {
                    var stdoutTail = new StringBuilder(1024);
                    int lastReportedPct = 5;

                    proc.OutputDataReceived += (sender, e) =>
                    {
                        if (string.IsNullOrEmpty(e.Data))
                            return;

                        string line = e.Data.Trim();
                        if (TryParseProgressLine(line, out int pct, out string stage))
                        {
                            // 将子进程内 0~100% 映射到整体 10%~99%
                            int mappedPct = Math.Min(99, Math.Max(lastReportedPct, 10 + (int)(pct * 0.89)));
                            lastReportedPct = mappedPct;
                            onProgress?.Invoke(mappedPct, stage);
                        }
                        else if (stdoutTail.Length < 4000)
                        {
                            stdoutTail.AppendLine(line);
                        }
                    };

                    proc.ErrorDataReceived += (sender, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data) && stdoutTail.Length < 4000)
                        {
                            stdoutTail.AppendLine(e.Data.Trim());
                        }
                    };

                    if (!proc.Start())
                        throw new InvalidOperationException("无法启动 accoreconsole.exe 后台导出进程。");

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    var sw = Stopwatch.StartNew();
                    while (!proc.WaitForExit(150))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            TryKillProcess(proc);
                            TryDeleteFileQuietly(package.OutputPath);
                            throw new OperationCanceledException("用户已取消后台导出标准成果 DWG。", cancellationToken);
                        }

                        if (sw.ElapsedMilliseconds >= timeoutMs)
                        {
                            TryKillProcess(proc);
                            throw new TimeoutException($"后台导出进程超时（超过 {timeoutMs / 1000} 秒），已自动中止。");
                        }
                    }

                    // 确保异步 stdout 缓冲完全刷新
                    proc.WaitForExit();

                    if (cancellationToken.IsCancellationRequested)
                    {
                        TryDeleteFileQuietly(package.OutputPath);
                        throw new OperationCanceledException("用户已取消后台导出标准成果 DWG。", cancellationToken);
                    }

                    if (!File.Exists(resultFile))
                    {
                        throw new InvalidOperationException(
                            $"后台导出进程未产出结果文件（退出码={proc.ExitCode}）。" +
                            (stdoutTail.Length > 0 ? $" 输出摘要：{stdoutTail.ToString().Trim()}" : string.Empty));
                    }

                    string resultJson = File.ReadAllText(resultFile, Encoding.UTF8);
                    var result = JsonConvert.DeserializeObject<PipeStandardDwgExportResult>(resultJson);
                    if (result == null)
                        throw new InvalidOperationException("后台导出结果文件反序列化为空。");

                    if (!result.Succeeded)
                        throw new InvalidOperationException(
                            string.IsNullOrWhiteSpace(result.SummaryMessage)
                                ? "后台导出标准成果 DWG 失败。"
                                : result.SummaryMessage);

                    result.ExportedInBackground = true;
                    onProgress?.Invoke(100, "导出完成");
                    return result;
                }
            }
            finally
            {
                TryDeleteFileQuietly(jobFile);
                TryDeleteFileQuietly(resultFile);
                TryDeleteFileQuietly(scrFile);
            }
        }

        /// <summary>
        /// 供无界面 accoreconsole.exe 内部命令 PIPEATTR_BGEXPORT_WORKER 调用的入口。
        /// </summary>
        public static void ExecuteWorkerCommand(Action<string> writeMessage)
        {
            string jobFile = Environment.GetEnvironmentVariable(EnvJobFile);
            string resultFile = Environment.GetEnvironmentVariable(EnvResultFile);

            if (string.IsNullOrWhiteSpace(jobFile) || !File.Exists(jobFile) || string.IsNullOrWhiteSpace(resultFile))
            {
                writeMessage?.Invoke("\n[PIPEATTR_BGEXPORT_WORKER] 缺少有效的后台导出任务环境变量，已跳过。\n");
                return;
            }

            try
            {
                string jobJson = File.ReadAllText(jobFile, Encoding.UTF8);
                var package = JsonConvert.DeserializeObject<PipeStandardDwgExporter.PipeStandardDwgExportPackage>(jobJson);
                if (package == null)
                    throw new InvalidOperationException("导出任务数据包解析失败。");

                int lastPct = -1;
                var result = PipeStandardDwgExporter.BuildAndSaveFromPackage(
                    package,
                    progressDetailCallback: (cur, tot, stage) =>
                    {
                        int pct = Math.Min(100, Math.Max(0, (int)((long)cur * 100 / Math.Max(1, tot))));
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            writeMessage?.Invoke($"\n{ProgressLinePrefix}{pct}|{stage}@@\n");
                        }
                    });
                result.ExportedInBackground = true;

                string resultJson = JsonConvert.SerializeObject(result, Formatting.None);
                File.WriteAllText(resultFile, resultJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception ex)
            {
                var failed = new PipeStandardDwgExportResult
                {
                    Succeeded = false,
                    ExportedInBackground = true,
                    SummaryMessage = ex.Message
                };
                try
                {
                    File.WriteAllText(
                        resultFile,
                        JsonConvert.SerializeObject(failed, Formatting.None),
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
                catch
                {
                    // 忽略结果文件写入失败
                }
                writeMessage?.Invoke($"\n[PIPEATTR_BGEXPORT_WORKER] ERROR: {ex.Message}\n");
            }
        }

        private static bool TryParseProgressLine(string line, out int percent, out string stage)
        {
            percent = 0;
            stage = string.Empty;
            if (string.IsNullOrEmpty(line))
                return false;

            int start = line.IndexOf(ProgressLinePrefix, StringComparison.Ordinal);
            if (start < 0)
                return false;

            string payload = line.Substring(start + ProgressLinePrefix.Length);
            int end = payload.IndexOf("@@", StringComparison.Ordinal);
            if (end >= 0)
            {
                payload = payload.Substring(0, end);
            }

            int sep = payload.IndexOf('|');
            if (sep <= 0)
                return false;

            if (!int.TryParse(payload.Substring(0, sep), out percent))
                return false;

            stage = payload.Substring(sep + 1).Trim();
            return true;
        }

        private static void DispatchUi(Dispatcher dispatcher, Action action)
        {
            if (action == null)
                return;

            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return;
            }

            try
            {
                dispatcher.BeginInvoke(action, DispatcherPriority.Background);
            }
            catch
            {
                // 忽略宿主关闭期间的调度异常
            }
        }

        private static void TryKillProcess(Process proc)
        {
            try
            {
                if (proc != null && !proc.HasExited)
                    proc.Kill();
            }
            catch
            {
                // 忽略进程已退出异常
            }
        }

        private static void TryDeleteFileQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // 忽略临时文件清理异常
            }
        }

        /// <summary>
        /// AutoCAD 右下角原生状态栏（StatusBar Pane + TrayItem + TrayItemBubbleWindow）生命周期托管器。
        /// 仅在主 UI 线程访问 AutoCAD StatusBar API，并在完成后自动回收全部托盘与状态栏窗格。
        /// </summary>
        private sealed class NativeStatusBarProgressHost
        {
            private readonly Dispatcher _uiDispatcher;
            private readonly string _fileName;
            private readonly int _pipeCount;
            private readonly Action _cancelAction;
            private readonly string _taskShortLabel;
            private readonly string _taskFullTitle;
            private readonly Stopwatch _updateWatch = Stopwatch.StartNew();

            private Pane _pane;
            private TrayItem _trayItem;
            private System.Drawing.Icon _trayIcon;
            private object _savedTrayTimeout;
            private bool _hasSavedTrayTimeout;
            private long _lastUiUpdateMs;
            private int _lastPercent = -1;
            private bool _isFinished;

            public NativeStatusBarProgressHost(
                Dispatcher uiDispatcher,
                string fileName,
                int pipeCount,
                Action cancelAction,
                string taskShortLabel = "导出 DWG",
                string taskFullTitle = "标准成果 DWG")
            {
                _uiDispatcher = uiDispatcher;
                _fileName = fileName;
                _pipeCount = pipeCount;
                _cancelAction = cancelAction;
                _taskShortLabel = string.IsNullOrWhiteSpace(taskShortLabel) ? "导出 DWG" : taskShortLabel;
                _taskFullTitle = string.IsNullOrWhiteSpace(taskFullTitle) ? "标准成果 DWG" : taskFullTitle;
            }

            public void Attach()
            {
                if (ConfigManager.IsHeadlessOrSuppressedUi)
                    return;

                DispatchUi(_uiDispatcher, () =>
                {
                    try
                    {
                        var sb = AcadApp.StatusBar;
                        if (sb == null)
                            return;

                        _pane = new Pane
                        {
                            Enabled = true,
                            Visible = true,
                            Style = PaneStyles.Normal,
                            MinimumWidth = 170,
                            MaximumWidth = 260,
                            Text = $"{_taskShortLabel}: 0%",
                            ToolTipText = $"正在后台导出 {_taskFullTitle}（{_pipeCount} 条管线 → {_fileName}）\n右键可取消导出"
                        };
                        _pane.MouseDown += OnStatusItemMouseDown;
                        sb.Panes.Add(_pane);

                        _trayIcon = (System.Drawing.Icon)System.Drawing.SystemIcons.Information.Clone();
                        _trayItem = new TrayItem
                        {
                            Icon = _trayIcon,
                            Visible = true,
                            Enabled = true,
                            ToolTipText = $"后台导出 {_taskFullTitle}：{_fileName}（0%）\n右键可取消导出"
                        };
                        _trayItem.MouseDown += OnStatusItemMouseDown;
                        sb.TrayItems.Add(_trayItem);

                        sb.Update();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(ex, "挂载 CAD 右下角原生状态栏进度条失败，将仅在属性面板状态栏显示进度");
                    }
                });
            }

            public void AttachTrayOnly()
            {
                if (ConfigManager.IsHeadlessOrSuppressedUi)
                    return;

                try
                {
                    var sb = AcadApp.StatusBar;
                    if (sb == null)
                        return;

                    _trayIcon = (System.Drawing.Icon)System.Drawing.SystemIcons.Information.Clone();
                    _trayItem = new TrayItem
                    {
                        Icon = _trayIcon,
                        Visible = true,
                        Enabled = true,
                        ToolTipText = $"{_taskFullTitle} 导出完成：{_fileName}"
                    };
                    sb.TrayItems.Add(_trayItem);
                    sb.Update();
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, "挂载 CAD 右下角通知托盘图标失败");
                }
            }

            public void UpdateProgress(int percent, string stage)
            {
                if (ConfigManager.IsHeadlessOrSuppressedUi || _isFinished)
                    return;

                long nowMs = _updateWatch.ElapsedMilliseconds;
                if (percent < 100 && percent == _lastPercent && (nowMs - _lastUiUpdateMs) < 120)
                    return;

                _lastPercent = percent;
                _lastUiUpdateMs = nowMs;

                DispatchUi(_uiDispatcher, () =>
                {
                    if (_isFinished)
                        return;

                    try
                    {
                        var sb = AcadApp.StatusBar;
                        if (_pane != null)
                        {
                            _pane.Text = $"{_taskShortLabel}: {percent}%";
                            _pane.ToolTipText = $"后台导出 {_taskFullTitle}（{_fileName}）\n当前进度：{percent}% - {stage}\n右键可取消导出";
                        }
                        if (_trayItem != null)
                        {
                            _trayItem.ToolTipText = $"后台{_taskShortLabel} {percent}%：{stage}\n目标文件：{_fileName}\n右键可取消导出";
                        }
                        sb?.Update();
                    }
                    catch
                    {
                        // 忽略状态栏刷新异常
                    }
                });
            }

            public void CompleteSucceeded(PipeStandardDwgExportResult result)
            {
                _isFinished = true;
                RemoveProgressPane();

                if (ConfigManager.IsHeadlessOrSuppressedUi || _trayItem == null)
                {
                    RemoveTrayItem();
                    return;
                }

                try
                {
                    string outputPath = result?.OutputPath ?? string.Empty;
                    var bubble = new TrayItemBubbleWindow
                    {
                        IconType = IconType.Information,
                        Title = $"{_taskFullTitle} 导出完成",
                        Text = result?.SummaryMessage ?? $"已成功导出 {_fileName}",
                        HyperText = !string.IsNullOrWhiteSpace(outputPath) ? "打开导出文件所在文件夹" : string.Empty,
                        HyperLink = !string.IsNullOrWhiteSpace(outputPath) ? Path.GetDirectoryName(outputPath) : string.Empty
                    };
                    bubble.Closed += (s, args) =>
                    {
                        if (args.CloseReason == TrayItemBubbleWindowCloseReason.HyperlinkClicked &&
                            !string.IsNullOrWhiteSpace(outputPath))
                        {
                            TryOpenOutputInExplorer(outputPath);
                        }
                        RemoveTrayItem();
                    };

                    _trayItem.ToolTipText = $"导出完成：{_fileName}";
                    ApplyPersistentBubbleTimeout();
                    _trayItem.ShowBubbleWindow(bubble);
                    AcadApp.StatusBar?.Update();
                }
                catch
                {
                    RemoveTrayItem();
                }
            }

            public void CompleteFailed(string errorMessage)
            {
                _isFinished = true;
                RemoveProgressPane();

                if (ConfigManager.IsHeadlessOrSuppressedUi || _trayItem == null)
                {
                    RemoveTrayItem();
                    return;
                }

                try
                {
                    var bubble = new TrayItemBubbleWindow
                    {
                        IconType = IconType.Critical,
                        Title = $"{_taskFullTitle} 导出失败",
                        Text = errorMessage ?? "后台导出任务异常中止"
                    };
                    bubble.Closed += (s, args) => RemoveTrayItem();
                    ApplyPersistentBubbleTimeout();
                    _trayItem.ShowBubbleWindow(bubble);
                    AcadApp.StatusBar?.Update();
                }
                catch
                {
                    RemoveTrayItem();
                }
            }

            public void CompleteCancelled()
            {
                _isFinished = true;
                RemoveProgressPane();
                RemoveTrayItem();
            }

            private void OnStatusItemMouseDown(object sender, StatusBarMouseDownEventArgs e)
            {
                if (_isFinished || e.Button != System.Windows.Forms.MouseButtons.Right)
                    return;

                try
                {
                    if (sender is StatusBarItem item)
                    {
                        var menu = new System.Windows.Forms.ContextMenu();
                        var cancelItem = new System.Windows.Forms.MenuItem("取消后台导出", (ms, me) => _cancelAction?.Invoke());
                        menu.MenuItems.Add(cancelItem);
                        item.DisplayContextMenu(menu, new System.Drawing.Point(e.X, e.Y));
                    }
                }
                catch
                {
                    // 忽略右键菜单展示异常
                }
            }

            private void ApplyPersistentBubbleTimeout()
            {
                try
                {
                    if (!_hasSavedTrayTimeout)
                    {
                        _savedTrayTimeout = AcadApp.GetSystemVariable("TRAYTIMEOUT");
                        _hasSavedTrayTimeout = true;
                    }
                    // AutoCAD 原生规则：TRAYTIMEOUT=0 表示气泡通知“显示直到手动关闭”
                    AcadApp.SetSystemVariable("TRAYTIMEOUT", (short)0);
                }
                catch
                {
                    // 忽略无法写入系统变量的受限环境异常
                }
            }

            private void RestoreTrayTimeoutIfNeeded()
            {
                if (!_hasSavedTrayTimeout)
                    return;

                _hasSavedTrayTimeout = false;
                try
                {
                    if (_savedTrayTimeout != null)
                    {
                        AcadApp.SetSystemVariable("TRAYTIMEOUT", _savedTrayTimeout);
                    }
                }
                catch
                {
                    // 忽略恢复系统变量异常
                }
                finally
                {
                    _savedTrayTimeout = null;
                }
            }

            private void RemoveProgressPane()
            {
                try
                {
                    if (_pane != null)
                    {
                        _pane.MouseDown -= OnStatusItemMouseDown;
                        AcadApp.StatusBar?.Panes.Remove(_pane);
                        _pane.Dispose();
                        _pane = null;
                        AcadApp.StatusBar?.Update();
                    }
                }
                catch
                {
                    _pane = null;
                }
            }

            private void RemoveTrayItem()
            {
                try
                {
                    RestoreTrayTimeoutIfNeeded();

                    if (_trayItem != null)
                    {
                        _trayItem.MouseDown -= OnStatusItemMouseDown;
                        AcadApp.StatusBar?.TrayItems.Remove(_trayItem);
                        _trayItem.Dispose();
                        _trayItem = null;
                        AcadApp.StatusBar?.Update();
                    }
                }
                catch
                {
                    _trayItem = null;
                }
                finally
                {
                    try { _trayIcon?.Dispose(); } catch { }
                    _trayIcon = null;
                    if (ReferenceEquals(_activeToastHost, this))
                    {
                        _activeToastHost = null;
                    }
                }
            }

            private static void TryOpenOutputInExplorer(string filePath)
            {
                try
                {
                    if (File.Exists(filePath))
                    {
                        Process.Start("explorer.exe", $"/select,\"{filePath}\"");
                    }
                    else
                    {
                        string dir = Path.GetDirectoryName(filePath);
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        {
                            Process.Start("explorer.exe", $"\"{dir}\"");
                        }
                    }
                }
                catch
                {
                    // 忽略打开资源管理器异常
                }
            }
        }
    }
}
