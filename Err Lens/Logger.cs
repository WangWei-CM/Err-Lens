using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace Err_Lens
{
    internal static class Logger
    {
        private static readonly string LogFile = Path.Combine(Path.GetTempPath(), "ErrLens.log");
        private static int _toastShown = 0;

        public static void Log(string msg)
        {
            try
            {
                File.AppendAllText(LogFile, DateTime.Now.ToString("o") + " " + msg + Environment.NewLine);
            }
            catch { }
        }

        public static void ShowToast(string msg)
        {
            // avoid spamming UI thread
            try
            {
                Interlocked.Increment(ref _toastShown);
                if (_toastShown > 20) return;
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        MessageBox.Show(msg, "ErrLens");
                    }
                    catch { }
                }));
            }
            catch { }
        }
    }
}
