using System;
using System.Windows;
using System.Windows.Threading;

namespace CtsStudio
{
    /// <summary>
    /// 应用入口。只做一件事：把未处理异常记下来，别让界面静默消失。
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                try
                {
                    Core.HostLog.Error("未处理的后台异常", args.ExceptionObject as Exception);
                }
                catch
                {
                    // 忽略
                }
            };
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // UI 线程异常：写日志并提示，不再向上抛（否则整个程序直接退出）
            Core.HostLog.Error("UI 线程未处理异常", e.Exception);
            MessageBox.Show(
                "发生了未预期的错误：\n\n" + (e.Exception != null ? e.Exception.Message : "未知错误") +
                "\n\n详细信息已写入日志。",
                "CTS Studio",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            e.Handled = true;
        }
    }
}
