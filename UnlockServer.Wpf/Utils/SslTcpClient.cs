using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnlockServer
{
    /// <summary>
    /// SSL TCP 客户端
    /// </summary>
    public class SslTcpClient
    {
        /// <summary>
        /// 验证服务器证书（允许所有证书）
        /// </summary>
        public static bool ValidateServerCertificate(
            object sender,
            X509Certificate certificate,
            X509Chain chain,
            SslPolicyErrors sslPolicyErrors)
        {
            return true;
        }

        /// <summary>
        /// 发送数据到服务器
        /// </summary>
        public static bool RunClient(string machineName, int port, string data, CancellationToken cancellation = default)
            => RunClientAsync(machineName, port, data, cancellation, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

        internal static async Task<bool> RunClientAsync(string machineName, int port, string data,
            CancellationToken cancellation, TimeSpan timeout)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using (var client = new TcpClient())
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    deadline.CancelAfter(timeout);
                    var request = ExchangeAsync(client, machineName, port, data, deadline.Token);
                    var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (deadline.Token.Register(() => expired.TrySetResult(true)))
                    {
                        if (await Task.WhenAny(request, expired.Task).ConfigureAwait(false) != request ||
                            !await request.ConfigureAwait(false) || deadline.IsCancellationRequested)
                        {
                            if (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
                                LogHelper.WriteLine("远程解锁连接或通信超时。");
                            return false;
                        }
                    }
                }

                await Task.Delay(2000, cancellation).ConfigureAwait(false);
                return WanClient.IsSessionLocked() == false;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"SSL通信失败: {ex.Message}");
                return false;
            }
        }

        private static async Task<bool> ExchangeAsync(TcpClient client, string machineName, int port, string data,
            CancellationToken cancellation)
        {
            try
            {
                await client.ConnectAsync(machineName, port).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                using (var stream = new SslStream(client.GetStream(), false, ValidateServerCertificate))
                using (var response = new MemoryStream())
                {
                    await stream.AuthenticateAsClientAsync("Localhost").ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();

                    var message = Encoding.UTF8.GetBytes(data);
                    await stream.WriteAsync(message, 0, message.Length, cancellation).ConfigureAwait(false);
                    await stream.FlushAsync(cancellation).ConfigureAwait(false);

                    byte[] buffer = new byte[1024];
                    int received;
                    while ((received = await stream.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) != 0)
                        response.Write(buffer, 0, received);
                    LogHelper.WriteLine($"服务器响应: {Encoding.UTF8.GetString(response.ToArray())}");
                }
                return true;
            }
            catch (Exception ex)
            {
                if (!cancellation.IsCancellationRequested)
                    LogHelper.WriteLine($"SSL通信失败: {ex.Message}");
                return false;
            }
        }
    }
}
