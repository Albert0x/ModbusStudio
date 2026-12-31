using ModbusStudio.Infrastructure;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

public class UpdateTests
{
    static readonly byte[] Payload=[1,2,3];
    static string Release(string version,bool draft=false) => JsonSerializer.Serialize(new {
        tag_name="v"+version,draft,prerelease=true,assets=new[]{new {
            name=$"ModbusStudio-v{version}-win-x64.zip",state="uploaded",size=3,
            browser_download_url=$"https://github.com/Albert0x/ModbusStudio/releases/download/v{version}/ModbusStudio-v{version}-win-x64.zip",
            digest="sha256:"+Convert.ToHexString(SHA256.HashData(Payload))
        }}
    });
    static UpdatePackage? Parse(string release)
    {
        using var json=JsonDocument.Parse("["+release+"]");
        return UpdatePackage.Latest(json.RootElement,new Version(0,9,4));
    }

    [Fact]
    public void SelectPublicPrereleaseByNumber()
    {
        Assert.Null(Parse(Release("0.9.4")+","+Release("0.9.3")));
        Assert.Equal(new Version(0,10,0),Parse(string.Join(",",Release("0.10.0"),Release("0.9.5"),Release("1.0.0",true)))!.Version);
        Assert.Throws<InvalidDataException>(()=>Parse(Release("0.9.5").Replace("github.com","example.org")));
        Assert.Throws<InvalidDataException>(()=>Parse(Release("0.9.5").Replace("sha256:","md5:")));
    }

    [Fact]
    public void MissingWindowsPackageIsNotUpToDate()
    {
        string missing=Release("0.9.6").Replace("win-x64","win-arm64");
        Assert.Throws<InvalidDataException>(()=>Parse(missing+","+Release("0.9.5")));
        Assert.Equal(new Version(0,9,7),Parse(missing+","+Release("0.9.7"))!.Version);
    }

    sealed class FeedHandler(HttpStatusCode status,string digest):HttpMessageHandler
    {
        public List<string> Calls {get;}=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls.Add(request.RequestUri!.AbsoluteUri);
            if (request.RequestUri.Host=="api.github.com")
                return Task.FromResult(new HttpResponseMessage(status));
            if (request.RequestUri.AbsolutePath.EndsWith(".zip"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Payload)});
            string xml=$"""
                <feed xmlns="http://www.w3.org/2005/Atom">
                 <entry><link href="https://example.com/releases/tag/v99.0.0"/></entry>
                 <entry><link href="{UpdatePackage.Releases}/tag/v9.1.0"/>
                 <content type="html">SHA-256 &lt;code&gt;{digest}&lt;/code&gt;</content></entry>
                 <entry><link href="{UpdatePackage.Releases}/tag/v9.0.0"/></entry>
                </feed>
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(xml)});
        }
    }

    [Theory]
    [InlineData(403,false)]
    [InlineData(429,false)]
    [InlineData(200,true)]
    public async Task PublicFeedRequiresConsentBeforeDownload(int code,bool startup)
    {
        var handler=new FeedHandler((HttpStatusCode)code,Convert.ToHexString(SHA256.HashData(Payload)));
        using var client=new HttpClient(handler);
        var package=await UpdatePackage.Check(client,default,startup);
        Assert.NotNull(package);
        Assert.Equal(new Version(9,1,0),package.Version);
        Assert.Equal(startup ? 1 : 2,handler.Calls.Count);
        Assert.Equal(UpdatePackage.Releases+".atom",handler.Calls.Last());
        Assert.Equal(UpdatePackage.Releases+"/download/v9.1.0/ModbusStudio-v9.1.0-win-x64.zip",package.Url.AbsoluteUri);
        using var stream=new MemoryStream();
        await package.Download(client,stream,new Transfer(),default);
        Assert.Equal(Payload,stream.ToArray());
    }

    [Fact]
    public async Task FeedWithoutValidDigestCannotInstall()
    {
        using var client=new HttpClient(new FeedHandler(HttpStatusCode.Forbidden,"missing"));
        await Assert.ThrowsAsync<InvalidDataException>(()=>UpdatePackage.Check(client,default));
        using var bad=new HttpClient(new FeedHandler(HttpStatusCode.Forbidden,new string('0',64)));
        var package=await UpdatePackage.Check(bad,default);
        await Assert.ThrowsAsync<InvalidDataException>(()=>package!.Download(bad,new MemoryStream(),new Transfer(),default));
    }

    sealed class Transfer : IProgress<DownloadProgress>
    {
        public long Bytes {get;private set;}
        public DownloadProgress Last {get;private set;}
        public void Report(DownloadProgress value) { Last=value; Bytes=value.Bytes; }
    }

    sealed class Reply(byte[] bytes):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)});
    }

    [Fact]
    public async Task VerifyDownload()
    {
        var update=Parse(Release("0.9.5"))!;
        async Task Download(byte[] bytes,CancellationToken token=default)
        {
            using var http=new HttpClient(new Reply(bytes));
            using var output=new MemoryStream();
            var transfer=new Transfer();
            await update.Download(http,output,transfer,token);
            Assert.Equal(update.Size,transfer.Bytes);
            Assert.Equal(Payload,output.ToArray());
        }
        await Download(Payload);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Download([1,2]));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Download([1,2,4]));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Download([1,2,3,4]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Download(Payload,new CancellationToken(true)));
    }

    sealed class Scripted(Func<HttpRequestMessage,int,HttpResponseMessage> reply):HttpMessageHandler
    {
        public int Calls {get;private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            => Task.FromResult(reply(request,++Calls));
    }

    static HttpResponseMessage Remaining(int start)
    {
        var response=new HttpResponseMessage(HttpStatusCode.PartialContent){Content=new ByteArrayContent(Payload[start..])};
        response.Content.Headers.ContentRange=new(start,2,3);
        return response;
    }

    [Fact]
    public async Task DroppedConnectionResumesAtActualBytePosition()
    {
        var handler=new Scripted((request,call)=>{
            if (call==1)
            {
                var body=new ByteArrayContent([1,2]);
                body.Headers.ContentLength=3;
                return new(HttpStatusCode.OK){Content=body};
            }
            Assert.Equal("bytes=2-",request.Headers.Range?.ToString());
            return Remaining(2);
        });
        using var http=new HttpClient(handler);
        using var output=new MemoryStream();
        var progress=new Transfer();
        var package=Parse(Release("0.9.8"))! with {Size=0};
        await package.Download(http,output,progress,default);
        Assert.Equal(2,handler.Calls);
        Assert.Equal(new DownloadProgress(3,3,1),progress.Last);
        Assert.Equal(Payload,output.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavedPartialResumesOrRestartsWhenRangeIgnored(bool partial)
    {
        using var output=new MemoryStream();
        output.WriteByte(1);
        var handler=new Scripted((request,_)=>{
            Assert.Equal("bytes=1-",request.Headers.Range?.ToString());
            return partial ? Remaining(1) : new(HttpStatusCode.OK){Content=new ByteArrayContent(Payload)};
        });
        using var http=new HttpClient(handler);
        var package=Parse(Release("0.9.8"))!;
        await package.Download(http,output,new Transfer(),default);
        await package.Download(http,output,new Transfer(),default);
        Assert.Equal(1,handler.Calls);
        Assert.Equal(Payload,output.ToArray());
    }

    [Fact]
    public async Task WrongOffsetCannotBeAppended()
    {
        using var output=new MemoryStream();
        output.WriteByte(1);
        using var http=new HttpClient(new Scripted((_,_)=>Remaining(2)));
        var package=Parse(Release("0.9.8"))!;
        await Assert.ThrowsAsync<InvalidDataException>(()=>package.Download(http,output,new Transfer(),default));
        Assert.Equal(0,output.Length);
    }

    [Fact]
    public async Task RetryIsBoundedAndPreservesPartial()
    {
        using var output=new MemoryStream();
        output.WriteByte(1);
        var handler=new Scripted((_,_)=>new(HttpStatusCode.ServiceUnavailable));
        using var http=new HttpClient(handler);
        var package=Parse(Release("0.9.8"))!;
        await Assert.ThrowsAsync<HttpRequestException>(()=>package.Download(http,output,new Transfer(),default));
        Assert.Equal(4,handler.Calls);
        Assert.Equal(1,output.Length);
    }

    [Fact]
    public void FailedStartRestoresBackup()
    {
        string folder=Directory.CreateTempSubdirectory().FullName;
        string program=Path.Combine(folder,"app.exe"), staged=program+".new", backup=program+".bak";
        try
        {
            File.WriteAllText(program,"old");
            File.WriteAllText(staged,"new");
            Assert.Throws<IOException>(()=>UpdatePackage.Replace(program,staged,backup,_=>throw new IOException()));
            Assert.Equal("old",File.ReadAllText(program));
            UpdatePackage.Replace(program,staged,backup,p=>Assert.Equal("new",File.ReadAllText(p)));
            Assert.Equal("old",File.ReadAllText(backup));
        }
        finally { Directory.Delete(folder,true); }
    }
}
