using System;
using System.IO;
using System.Text;

namespace UnlockServer
{
    /// <summary>
    /// 日志助手类
    /// </summary>
    public static class LogHelper
    {
        private static readonly object lockObj = new object();
        private static readonly string logDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
        private static string logFilePath;
        private static readonly int maxLogFileSizeInMB = 10;
        private static readonly int maxLogFileLines = 10000;
        private static int currentLineCount = 0;

        private static void InitializeLineCount()
        {
            try
            {
                if (File.Exists(logFilePath))
                {
                    currentLineCount = File.ReadAllLines(logFilePath).Length;
                }
                else
                {
                    currentLineCount = 0;
                }
            }
            catch
            {
                currentLineCount = 0;
            }
        }

        public static void WriteLine(string message)
        {
            var now = DateTime.Now;
            string logMessage = $"[{now:yyyy-MM-dd HH:mm:ss}] {message}";

#if DEBUG
            System.Diagnostics.Debug.WriteLine(logMessage);
#endif
            WriteToConsole(logMessage);

            WriteToFile(logDirectory, logMessage, now);
        }

        public static void WriteLine(string format, params object[] args)
        {
            WriteLine(string.Format(format, args));
        }

        private static void WriteToConsole(string message)
        {
            try { Console.WriteLine(message); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static void WriteToFile(string directory, string message, DateTime now)
        {
            try
            {
                lock (lockObj)
                {
                    Directory.CreateDirectory(directory);
                    var todayPath = Path.Combine(directory, $"log_{now:yyyyMMdd}.txt");
                    if (logFilePath != todayPath)
                    {
                        logFilePath = todayPath;
                        InitializeLineCount();
                    }
                    CheckAndRotateLogFile(now);

                    using (StreamWriter sw = new StreamWriter(logFilePath, true, Encoding.UTF8))
                    {
                        sw.WriteLine(message);
                    }

                    currentLineCount++;
                }
            }
            catch (Exception ex)
            {
                WriteToConsole($"写入日志文件失败: {ex.Message}");
            }
        }

        private static void CheckAndRotateLogFile(DateTime now)
        {
            try
            {
                FileInfo fileInfo = new FileInfo(logFilePath);
                bool needRotate = false;

                if (fileInfo.Exists)
                {
                    if (fileInfo.Length > maxLogFileSizeInMB * 1024 * 1024)
                    {
                        needRotate = true;
                    }
                    else if (currentLineCount >= maxLogFileLines)
                    {
                        needRotate = true;
                    }
                }

                if (needRotate)
                {
                    string backupPath = Path.Combine(
                        Path.GetDirectoryName(logFilePath),
                        $"log_{now:yyyyMMdd_HHmmss}.txt"
                    );
                    File.Move(logFilePath, backupPath);
                    currentLineCount = 0;
                }
            }
            catch
            {
            }
        }
    }
}

