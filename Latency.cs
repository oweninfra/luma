using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Luma
{
    sealed class Measurement
    {
        internal const int Slow = 600;
        internal int First, Reused = -1, Confirmed = -1;
        internal string Target;
        internal int Value { get { return Confirmed >= 0 ? Confirmed : Reused >= 0 ? Reused : First; } }

        internal Measurement(int first, string target = null)
        {
            First = first;
            Target = target;
        }

        internal string Description
        {
            get
            {
                if (Target == null) return "内核测速  " + First + " ms";
                return Target + "\n首次  " + First + " ms" +
                    (Reused >= 0 ? "\n复用连接  " + Reused + " ms" : "\n未取得复用结果，显示首次耗时") +
                    (Confirmed >= 0 ? "\n复测  " + Confirmed + " ms" : "");
            }
        }
    }

    sealed class TestWindow
    {
        internal int Limit { get; private set; }
        int completed, congested;

        internal TestWindow() { Limit = 24; }

        internal async Task Run(int[] queue, Func<int,Task<Measurement>> probe,
            Action<int,Measurement> publish, CancellationTokenSource cancel)
        {
            int next = 0;
            var pending = new Dictionary<Task<Measurement>,int>();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo error = null;
            try
            {
                while (!cancel.IsCancellationRequested && (next < queue.Length || pending.Count != 0))
                {
                    while (next < queue.Length && pending.Count < Limit && !cancel.IsCancellationRequested)
                    {
                        int node = queue[next++];
                        pending.Add(probe(node),node);
                    }
                    if (pending.Count == 0) break;
                    var task = await Task.WhenAny(pending.Keys).ConfigureAwait(false);
                    int index = pending[task];
                    pending.Remove(task);
                    var result = await task.ConfigureAwait(false);
                    if (cancel.IsCancellationRequested) break;
                    Observe(result.Value);
                    publish(index,result);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is OperationCanceledException && cancel.IsCancellationRequested))
                    error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                cancel.Cancel();
            }
            if (pending.Count != 0)
            {
                try { await Task.WhenAll(pending.Keys).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            if (error != null) error.Throw();
        }

        internal void Observe(int ms)
        {
            if (ms < 0 || ms >= Measurement.Slow) congested++;
            if (++completed < 6) return;
            if (congested >= 3) Limit = Math.Max(16, Limit - 4);
            else if (congested == 0) Limit = Math.Min(Engine.ParallelTests, Limit + 4);
            completed = congested = 0;
        }
    }

    sealed class Latency
    {
        internal static readonly Uri[] Targets = {
            new Uri("https://www.gstatic.com/generate_204"),
            new Uri("https://www.google.com/generate_204")
        };

        internal readonly int Port;
        internal readonly string Password = Guid.NewGuid().ToString("N");

        internal Latency(int port) { Port = port; }

        internal static async Task<bool> Exchange(Stream stream, byte[] request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await stream.WriteAsync(request,0,request.Length,token).ConfigureAwait(false);
            byte[] buffer = new byte[16384];
            int size = 0;
            while (size < buffer.Length)
            {
                int count = await stream.ReadAsync(buffer,size,buffer.Length-size,token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException();
                size += count;
                if (size < 4 || buffer[size-4] != 13 || buffer[size-3] != 10 || buffer[size-2] != 13 || buffer[size-1] != 10)
                    continue;
                string header = Encoding.ASCII.GetString(buffer,0,size);
                if (!header.StartsWith("HTTP/1.1 2",StringComparison.Ordinal) &&
                    !header.StartsWith("HTTP/1.0 2",StringComparison.Ordinal))
                    throw new IOException("测速目标未返回成功状态。");
                return header.StartsWith("HTTP/1.1",StringComparison.Ordinal) &&
                    header.IndexOf("\r\nConnection: close",StringComparison.OrdinalIgnoreCase) < 0;
            }
            throw new IOException("响应头过长。");
        }

        internal static async Task<Measurement> Sample(Stream stream, Uri target, Stopwatch elapsed, CancellationToken token)
        {
            var request = Encoding.ASCII.GetBytes("HEAD " + target.PathAndQuery + " HTTP/1.1\r\nHost: " +
                target.Host + "\r\nConnection: keep-alive\r\n\r\n");
            bool keep = await Exchange(stream,request,token).ConfigureAwait(false);
            var result = new Measurement((int)elapsed.ElapsedMilliseconds,target.Host);
            if (!keep) return result;
            try
            {
                elapsed.Restart();
                keep = await Exchange(stream,request,token).ConfigureAwait(false);
                result.Reused = (int)elapsed.ElapsedMilliseconds;
                if (keep && result.Reused >= Measurement.Slow)
                {
                    elapsed.Restart();
                    await Exchange(stream,request,token).ConfigureAwait(false);
                    result.Confirmed = (int)elapsed.ElapsedMilliseconds;
                }
            }
            catch (Exception ex)
            {
                if (!NetworkError(ex)) throw;
            }
            return result;
        }

        static bool NetworkError(Exception e)
        {
            return e is IOException || e is AuthenticationException || e is SocketException ||
                e is ObjectDisposedException || e is OperationCanceledException;
        }

        internal async Task<Measurement> Measure(int index, Uri target, CancellationToken token)
        {
            using (var client = new TcpClient { NoDelay = true })
            using (token.Register(client.Close))
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    await client.ConnectAsync(IPAddress.Loopback,Port).ConfigureAwait(false);
                    var stream = client.GetStream();
                    string auth = Convert.ToBase64String(Encoding.ASCII.GetBytes("node" + index + ":" + Password));
                    string host = target.Host + ":443";
                    var connect = Encoding.ASCII.GetBytes("CONNECT " + host + " HTTP/1.1\r\nHost: " + host +
                        "\r\nProxy-Authorization: Basic " + auth + "\r\n\r\n");
                    var elapsed = Stopwatch.StartNew();
                    await Exchange(stream,connect,token).ConfigureAwait(false);
                    using (var tls = new SslStream(stream,false))
                    {
                        await tls.AuthenticateAsClientAsync(target.Host,null,SslProtocols.Tls12,false).ConfigureAwait(false);
                        return await Sample(tls,target,elapsed,token).ConfigureAwait(false);
                    }
                }
                catch (Exception e)
                {
                    token.ThrowIfCancellationRequested();
                    if (!NetworkError(e)) throw;
                    return null;
                }
            }
        }
    }
}
