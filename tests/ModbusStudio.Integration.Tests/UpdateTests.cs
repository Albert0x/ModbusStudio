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
        await Assert.ThrowsAsync<InvalidDataException>(()=>package!.Download(bad,Stream.Null,new Transfer(),default));
    }

    sealed class Transfer : IProgress<long>
    {
        public long Bytes {get;private set;}
        public void Report(long value) => Bytes=value;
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
