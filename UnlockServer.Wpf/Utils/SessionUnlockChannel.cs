using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace UnlockServer
{
    // 临时指令按目标会话隔离；接收方只读取自己的文件，不能抢走其他锁屏的请求。
    internal sealed class SessionUnlockChannel
    {
        private readonly string _directory;
        private readonly uint _sessionId;

        public SessionUnlockChannel(string directory, uint sessionId)
        {
            if (sessionId == uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(sessionId));
            _directory = directory;
            _sessionId = sessionId;
        }

        public string PathFor(string kind) => Path.Combine(_directory,
            "unlock." + _sessionId.ToString(CultureInfo.InvariantCulture) + "." + kind);

        public bool ConsumeClick(out Guid clickId, DateTime? now = null)
        {
            clickId = Guid.Empty;
            var path = PathFor("now");
            if (!File.Exists(path)) return false;

            // Claim the file before reading. A new click can recreate the original path
            // while this one is being read, without being deleted by this consumer.
            var claim = PathFor("now-" + Guid.NewGuid().ToString("N"));
            var claimed = false;
            try
            {
                File.Move(path, claim);
                claimed = true;
                var raw = File.ReadAllText(claim).Trim();
                var separator = raw.IndexOf('|');
                var time = separator < 0 ? raw : raw.Substring(0, separator);
                var nowTicks = (now ?? DateTime.UtcNow).Ticks;
                if (!long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
                    ticks <= 0 || ticks > nowTicks || nowTicks - ticks > TimeSpan.FromSeconds(20).Ticks)
                    return false;
                if (separator < 0) return true; // Older providers write only the timestamp.
                if (!Guid.TryParseExact(raw.Substring(separator + 1), "B", out var id) || id == Guid.Empty)
                    return false;
                clickId = id;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                if (claimed)
                {
                    try { File.Delete(claim); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        public bool WriteClickHint(Guid clickId, string code)
            => UpdateHint(pending => IsPendingClick(pending, clickId), code);

        public bool ClearFinishedClickHint()
            => UpdateHint(hint => hint == "away" || hint == "fail" || hint == "timeout", "");

        private static bool IsPendingClick(string pending, Guid clickId)
        {
            var fields = pending.Split('|');
            if (fields[0] != "waiting") return false;
            if (clickId == Guid.Empty) return fields.Length <= 2;
            return fields.Length == 3 && Guid.TryParseExact(fields[2], "B", out var pendingClick) &&
                pendingClick == clickId;
        }

        private bool UpdateHint(Func<string, bool> canReplace, string code)
        {
            try
            {
                // Both writers take a write-exclusive handle, so a retry cannot start
                // between checking the click ID and publishing the old response.
                using (var stream = new FileStream(PathFor("hint"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    if (stream.Length > 96) return false;
                    string pending;
                    using (var reader = new StreamReader(stream, Encoding.ASCII, false, 128, true))
                        pending = reader.ReadToEnd();
                    if (!canReplace(pending)) return false;

                    var bytes = Encoding.ASCII.GetBytes(code);
                    stream.Position = 0;
                    stream.SetLength(0);
                    stream.Write(bytes, 0, bytes.Length);
                }
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public bool Request(Action pulse, Action<int> delay = null, int attempts = 50,
            CancellationToken cancellation = default)
        {
            if (cancellation.IsCancellationRequested) return false;
            Directory.CreateDirectory(_directory);
            FileStream requestLock;
            try
            {
                // Keep the same lock file across requests. Closing the handle also releases
                // the lock when the requesting process exits unexpectedly.
                requestLock = new FileStream(PathFor("req-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { return false; }

            using (requestLock)
                return RequestCore(pulse, delay, attempts, cancellation);
        }

        private bool RequestCore(Action pulse, Action<int> delay, int attempts, CancellationToken cancellation)
        {
            if (cancellation.IsCancellationRequested) return false;
            var token = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            var request = PathFor("req");
            var result = PathFor("result");
            try
            {
                // 一次请求只写一次。删除文件仅代表已提交，必须等待相同令牌的认证结果。
                File.WriteAllText(request, token, Encoding.ASCII);
                for (int i = 0; i < attempts; i++)
                {
                    if (cancellation.IsCancellationRequested) return false;
                    pulse();
                    if (delay == null)
                    {
                        if (cancellation.WaitHandle.WaitOne(400)) return false;
                    }
                    else
                    {
                        delay(400);
                        if (cancellation.IsCancellationRequested) return false;
                    }
                    string reply;
                    try { reply = File.ReadAllText(result).Trim(); }
                    catch (IOException) { continue; }
                    if (reply == token + "|ok") return true;
                    if (reply == token + "|fail") return false;
                }
                return false;
            }
            finally
            {
                // 退出等待时撤回自己的请求，避免锁屏组件稍后提交过期请求。
                WithdrawRequest(request, token);
            }
        }

        private static void WithdrawRequest(string request, string token)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.ReadAllText(request).Trim() == token)
                        File.Delete(request);
                    return;
                }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
                catch (IOException ex) when (attempt < 4 && ((ex.HResult & 0xffff) == 32 || (ex.HResult & 0xffff) == 33))
                {
                    Thread.Sleep(25);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    LogHelper.WriteLine($"撤回本机解锁请求失败: {ex.Message}");
                    return;
                }
            }
        }
    }
}
