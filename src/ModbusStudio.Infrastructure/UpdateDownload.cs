using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace ModbusStudio.Infrastructure;

public readonly record struct DownloadProgress(long Bytes,long Total,int Retry=0,int WaitSeconds=0);

public sealed partial record UpdatePackage
{
    public const int MaxRetries=3;
    public string CacheName => $"ModbusStudio-{Version}-{Digest.ToLowerInvariant()}.part";

    static async Task<bool> Matches(Stream output,string digest,CancellationToken token)
    {
        output.Position=0;
        var hash=await SHA256.HashDataAsync(output,token).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(digest,StringComparison.OrdinalIgnoreCase);
    }

    // output 是当前版本及摘要独占的可读写缓存。取消、断网时保留，校验失败时作废。
    public async Task Download(HttpClient client,Stream output,IProgress<DownloadProgress> progress,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long total=Size;
        if (output.Length>MaxSize || total>0 && output.Length>total) output.SetLength(0);
        if (output.Length>0 && (total==0 || output.Length==total))
        {
            if (await Matches(output,Digest,token).ConfigureAwait(false))
            {
                progress.Report(new(output.Length,output.Length));
                return;
            }
            if (total>0) output.SetLength(0);
        }
        byte[] buffer=new byte[81920];
        for (int retry=0;;retry++)
        {
            token.ThrowIfCancellationRequested();
            long offset=output.Length;
            progress.Report(new(offset,total,retry));
            int wait=1<<retry;
            try
            {
                using var request=Request(Url);
                if (offset>0) request.Headers.Range=new RangeHeaderValue(offset,null);
                using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
                if (response.StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable && offset>0)
                {
                    output.SetLength(0);
                    throw new HttpRequestException("续传位置已失效，需重新下载。");
                }
                if (response.Headers.RetryAfter is { } after)
                {
                    var delay=after.Delta ?? after.Date-DateTimeOffset.UtcNow;
                    if (delay.HasValue) wait=(int)Math.Clamp(Math.Ceiling(delay.Value.TotalSeconds),wait,900);
                }
                response.EnsureSuccessStatusCode();
                var headers=response.Content.Headers;
                if (response.StatusCode==HttpStatusCode.PartialContent)
                {
                    var range=headers.ContentRange;
                    if (range?.Unit!="bytes" || range.From!=offset || range.Length is not (>0 and <=MaxSize) ||
                        range.To!=range.Length-1 || total>0 && total!=range.Length ||
                        headers.ContentLength is long part && part!=range.Length-offset)
                    {
                        output.SetLength(0);
                        throw new InvalidDataException("服务器返回的续传区间不匹配，请重新下载。");
                    }
                    total=range.Length.Value;
                }
                else if (response.StatusCode==HttpStatusCode.OK)
                {
                    // 服务器不支持 Range 时只接受完整响应，绝不拼接重复字节。
                    if (headers.ContentLength is long length)
                    {
                        if (length is <=0 or >MaxSize || total>0 && total!=length)
                            throw new InvalidDataException("更新包大小与发布信息不符。");
                        total=length;
                    }
                    output.SetLength(0);
                }
                else throw new InvalidDataException("未收到有效的更新包响应。");

                output.Position=output.Length;
                progress.Report(new(output.Length,total,retry));
                await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                var clock=Stopwatch.StartNew();
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    int count;
                    try { count=await input.ReadAsync(buffer,idle.Token).ConfigureAwait(false); }
                    catch (IOException ex) { throw new HttpRequestException("下载连接中断。",ex); }
                    idle.CancelAfter(Timeout.Infinite);
                    if (count==0) break;
                    if (output.Length+count>MaxSize || total>0 && output.Length+count>total)
                        throw new InvalidDataException("更新包超过预期大小。");
                    await output.WriteAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);
                    if (clock.ElapsedMilliseconds<150) continue;
                    progress.Report(new(output.Length,total,retry));
                    clock.Restart();
                }
                if (output.Length==0 || total>0 && output.Length<total)
                    throw new HttpRequestException("下载连接提前结束。");
                if (!await Matches(output,Digest,token).ConfigureAwait(false))
                {
                    output.SetLength(0);
                    if (offset>0 && retry<MaxRetries) continue;
                    throw new InvalidDataException("更新包不完整或 SHA-256 校验失败。");
                }
                progress.Report(new(output.Length,output.Length,retry));
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && retry<MaxRetries &&
                (ex is OperationCanceledException || ex is HttpRequestException {StatusCode:null or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests or >=HttpStatusCode.InternalServerError}))
            {
                progress.Report(new(output.Length,total,retry+1,wait));
                await Task.Delay(TimeSpan.FromSeconds(wait),token).ConfigureAwait(false);
            }
        }
    }
}
