using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace ModbusStudio.Infrastructure;

public sealed record UpdatePackage(Version Version, Uri Url, long Size, string Digest)
{
    const string Repo = "Albert0x/ModbusStudio";
    const int MaxSize = 256 * 1024 * 1024;
    public const string ProgramName = "ModbusStudio.App.exe";
    public static readonly Version Current = Version.Parse(typeof(UpdatePackage).Assembly.GetName().Version!.ToString(3));

    static HttpRequestMessage Request(Uri url)
    {
        var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd($"ModbusStudio/{Current}");
        return request;
    }

    public static async Task<UpdatePackage?> Check(HttpClient client,CancellationToken token)
    {
        using var request=Request(new($"https://api.github.com/repos/{Repo}/releases?per_page=100"));
        using var response=await client.SendAsync(request,token);
        response.EnsureSuccessStatusCode();
        using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return Latest(json.RootElement,Current);
    }

    public static UpdatePackage? Latest(JsonElement releases,Version current)
    {
        UpdatePackage? latest=null;
        Version newest=current;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean()) continue;
            string? tag=release.GetProperty("tag_name").GetString();
            if (tag==null || !tag.StartsWith('v') || !Version.TryParse(tag.AsSpan(1),out var version) ||
                version.Revision>=0 || version.Build<0 || tag!="v"+version || version<=(latest?.Version ?? current)) continue;
            if (version>newest) newest=version;
            string name=$"ModbusStudio-{tag}-win-x64.zip";
            var url=new Uri($"https://github.com/{Repo}/releases/download/{tag}/{name}");
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString()!=name || asset.GetProperty("state").GetString()!="uploaded") continue;
                long size=asset.GetProperty("size").GetInt64();
                if (asset.GetProperty("browser_download_url").GetString()!=url.AbsoluteUri || size is <=0 or >MaxSize ||
                    !asset.TryGetProperty("digest",out var digest) || digest.GetString() is not {Length:71} hash ||
                    !hash.StartsWith("sha256:",StringComparison.Ordinal) || !hash[7..].All(Uri.IsHexDigit))
                    throw new InvalidDataException("更新包地址、大小或 SHA-256 摘要无效。");
                latest=new(version,url,size,hash[7..]);
            }
        }
        if (newest>(latest?.Version ?? current))
            throw new InvalidDataException($"发现 v{newest}，Windows x64 程序包尚不可用，请稍后再试。");
        return latest;
    }

    public async Task Download(HttpClient client,Stream output,IProgress<long> progress,CancellationToken token)
    {
        using var request=Request(Url);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        response.EnsureSuccessStatusCode();
        await using var input=await response.Content.ReadAsStreamAsync(token);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[81920];
        long received=0;
        int last=-1;
        int count;
        while ((count=await input.ReadAsync(buffer,token))>0)
        {
            received+=count;
            if (received>Size) throw new InvalidDataException("更新包超过预期大小。");
            hash.AppendData(buffer,0,count);
            await output.WriteAsync(buffer.AsMemory(0,count),token);
            int percent=(int)(100*received/Size);
            if (last==percent) continue;
            last=percent;
            progress.Report(received);
        }
        if (received!=Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Digest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包不完整或 SHA-256 校验失败。");
    }

    // 仅提取根目录中的程序，保留用户维护的示例和项目文件。
    public void Stage(Stream zip,string path)
    {
        zip.Position=0;
        using var archive=new ZipArchive(zip,ZipArchiveMode.Read,true);
        var entry=archive.GetEntry(ProgramName);
        if (entry==null || entry.Length is <=0 or >MaxSize) throw new InvalidDataException("程序文件缺失或过大。");
        using (var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using (var source=entry.Open()) source.CopyTo(file);
        var info=FileVersionInfo.GetVersionInfo(path);
        if (new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart)!=Version ||
            info.ProductName!="ModbusStudio.App")
            throw new InvalidDataException("程序标识或版本与发布信息不符。");
    }

    public static void Replace(string program,string staged,string backup,Action<string> restart)
    {
        File.Move(program,backup);
        try
        {
            File.Move(staged,program);
            try { restart(program); }
            catch { File.Move(program,staged); throw; }
        }
        catch
        {
            File.Move(backup,program);
            throw;
        }
    }
}
