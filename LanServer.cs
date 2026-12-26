using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace Huchuan;

public enum PageVisit { None, Served, Denied }

// Adapter and peer policy is shared with the desktop picker in NetworkPolicy.cs.
public sealed class LanServer(Hub hub):IAsyncDisposable
{
    WebApplication? app;
    readonly SemaphoreSlim streams=new(8);
    public string Url {get;private set;}="";
    public string Link=>Url+"/#"+hub.Invite;
    // Only the latest remote landing request, no addresses or invitation details.
    volatile PageVisit visit;
    public PageVisit Visit=>visit;
    public void ResetVisit()=>visit=PageVisit.None;
    public byte[] Qr(){
        using var code=QRCodeGenerator.GenerateQrCode(Link,QRCodeGenerator.ECCLevel.M);
        using var png=new PngByteQRCode(code);
        return png.GetGraphic(8);
    }
    static readonly string Html=LoadPage();
    static string LoadPage(){
        using var reader=new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("mobile.html")!);
        return reader.ReadToEnd();
    }
    public async Task Start(Network network,int port=8899){
        if(!network.Active()||(!IPAddress.IsLoopback(network.Address)&&
            !Network.Available(network.Strict,true).Contains(network)))
            throw new InvalidOperationException("所选网卡已失效或不符合局域网策略。");
        // Never load extra listening endpoints or forwarded-header settings from
        // appsettings.json, ASPNETCORE_URLS or Kestrel__Endpoints on the host.
        var builder=WebApplication.CreateEmptyBuilder(new WebApplicationOptions{
            Args=[],ContentRootPath=AppContext.BaseDirectory,EnvironmentName="Production"
        });
        builder.Services.AddRoutingCore();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k=>{
            k.Listen(network.Address,port);
            k.AddServerHeader=false;
            k.Limits.MaxConcurrentConnections=48;
            k.Limits.MaxRequestBodySize=100000;
            k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(12);
        });
        app=builder.Build();
        app.UseWebSockets(new WebSocketOptions{
            KeepAliveInterval=TimeSpan.FromSeconds(6),KeepAliveTimeout=TimeSpan.FromSeconds(10)
        });
        app.Run(async context=>{
            try{
                var r=context.Request;
                string origin=r.Headers.Origin.ToString();
                var h=context.Response.Headers;
                h.CacheControl="no-store";
                h["Referrer-Policy"]="no-referrer";
                h["X-Content-Type-Options"]="nosniff";
                h["Content-Security-Policy"]="default-src 'none'; connect-src 'self'; media-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src 'self' blob: data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
                bool landing=r.Method=="GET"&&r.Path=="/";
                bool external=landing&&!network.Address.Equals(context.Connection.RemoteIpAddress);
                if(!network.Allows(context)||"http://"+r.Host!=Url||
                    (r.Path!="/"&&((origin!=""&&origin!=Url)||r.Headers["Sec-Fetch-Site"]=="cross-site"))){
                    context.Response.StatusCode=403;
                    if(external)visit=PageVisit.Denied;
                    if(landing){
                        context.Response.ContentType="text/html; charset=utf-8";
                        await context.Response.WriteAsync("""
                            <!doctype html><html lang="zh-CN"><meta charset="utf-8">
                            <meta name="viewport" content="width=device-width,initial-scale=1">
                            <title>互传 · 无法连接</title>
                            <body style="margin:12vh auto;padding:0 24px;max-width:28em;font:16px/1.75 sans-serif">
                            <h2>未通过局域网校验</h2>
                            <p>请求已到达电脑。请确认两台设备在同一子网，使用系统浏览器直接打开最新的连接地址。</p>
                            <p>如使用了代理或 VPN，请检查它是否转发了局域网请求。</p></body></html>
                            """);
                    }
                    return;
                }
                await Handle(context,network);
                if(external)visit=PageVisit.Served;
            }
            catch(Exception e){
                if(context.Response.HasStarted){context.Abort();return;}
                context.Response.StatusCode=e switch{
                    BadHttpRequestException bad=>bad.StatusCode,JsonException or ArgumentException=>400,
                    OperationCanceledException=>401,FileNotFoundException=>404,IOException=>507,_=>500
                };
            }
        });
        await app.StartAsync();
        Url=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
    }
    record Pair(string Invite,string Device,string Name,bool Desktop=false,string? Nearby=null,bool BrowserPc=false,bool Folders=false,bool Fast=false);
    record Message(string Text);
    record FolderRequest(string Id,string Name,FolderMap Tree);
    async Task Handle(HttpContext ctx,Network network){
        var req=ctx.Request;
        var res=ctx.Response;
        string route=req.Method+" "+req.Path;
        if(route=="GET /"){res.ContentType="text/html;charset=utf-8";await res.WriteAsync(Html);return;}
        if(route.StartsWith("GET /file/")||route.StartsWith("HEAD /file/")){
            bool head=HttpMethods.IsHead(req.Method);
            var item=hub.Redeem(req.Path.Value![6..],req.Headers.ContainsKey("Range"),head);
            if(item==null){res.StatusCode=404;return;}
            var (session,file,preview)=item.Value;
            if(!await streams.WaitAsync(0)){res.StatusCode=429;return;}
            try{
                if(file.Tree!=null){
                    res.ContentType="application/zip";
                    res.Headers.ContentDisposition="attachment; filename*=UTF-8''"+Uri.EscapeDataString(file.Text+".zip");
                    if(!head){
                        using var zipStop=CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token,ctx.RequestAborted);
                        // ZIP metadata may be written synchronously. Keep those writes off
                        // the HTTP response and bound the producer to a small pipe.
                        var pipe=new System.IO.Pipelines.Pipe();
                        var produce=Task.Run(async()=>{
                            try{
                                await hub.WriteArchive(file,pipe.Writer.AsStream(true),zipStop.Token);
                                await pipe.Writer.CompleteAsync();
                            }catch(Exception ex){await pipe.Writer.CompleteAsync(ex);}
                        });
                        try{await pipe.Reader.CopyToAsync(res.Body,zipStop.Token);}
                        finally{
                            zipStop.Cancel();
                            await pipe.Reader.CompleteAsync();
                            await produce;
                        }
                    }
                    return;
                }
                await using var input=new FileStream(file.Path!,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
                if(input.Length!=file.Size||File.GetLastWriteTimeUtc(file.Path!).Ticks!=file.Modified){
                    res.StatusCode=409;await res.WriteAsync("文件已变动，请从电脑重新发送。");return;
                }
                res.ContentType=preview?file.MediaType:"application/octet-stream";
                res.Headers.ContentDisposition=(preview?"inline":"attachment")+"; filename*=UTF-8''"+Uri.EscapeDataString(file.Text);
                res.Headers.AcceptRanges="bytes";
                string etag="\""+file.Id+"\"";
                res.Headers.ETag=etag;
                res.Headers.LastModified=new DateTimeOffset(file.Modified,TimeSpan.Zero).ToString("R");
                long start=0,end=file.Size-1;
                if(req.Headers.TryGetValue("Range",out var range)&&
                   (!req.Headers.TryGetValue("If-Range",out var condition)||condition==etag||condition==res.Headers.LastModified)){
                    bool valid=System.Net.Http.Headers.RangeHeaderValue.TryParse(range.ToString(),out var parsed)&&
                        parsed.Unit=="bytes"&&parsed.Ranges.Count==1;
                    if(valid){
                        var spec=parsed!.Ranges.First();
                        start=spec.From??Math.Max(0,file.Size-spec.To!.Value);
                        if(spec.From.HasValue&&spec.To.HasValue)end=Math.Min(end,spec.To.Value);
                    }
                    if(!valid||start>end){
                        res.StatusCode=416;res.Headers.ContentRange="bytes */"+file.Size;return;
                    }
                    input.Position=start;
                    res.StatusCode=206;
                    res.Headers.ContentRange=$"bytes {start}-{end}/{file.Size}";
                }
                res.ContentLength=end-start+1;
                if(head)return;
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token,ctx.RequestAborted);
                await hub.Copy(session.Key,file.Text,true,end-start+1,input,res.Body,linked.Token,start,file.Size);
            }finally{streams.Release();}
            return;
        }
        if(req.Headers["X-Huchuan"]!="1"){res.StatusCode=403;return;}
        var auth=req.Headers["X-Session"].ToString();
        var remote=ctx.Connection.RemoteIpAddress!;
        if(route=="POST /pair"){
            var p=await req.ReadFromJsonAsync<Pair>();
            if(p?.Invite==null||p.Device==null||p.Name==null){res.StatusCode=400;return;}
            var pending=hub.Ask(p.Invite,p.Device,p.Name,remote.ToString(),p.Desktop,p.Nearby,p.BrowserPc,p.Folders,p.Fast);
            if(pending==null){res.StatusCode=409;return;}
            await res.WriteAsJsonAsync(new{id=pending.Id,code=pending.Code,pc=hub.ComputerName,folders=true,fast=pending.Fast});return;
        }
        if(route=="POST /cancel-pair"){
            hub.CancelPair(auth,remote.ToString());res.StatusCode=204;return;
        }
        if(route=="GET /check"){
            var (waiting,token)=hub.Check(auth,remote.ToString());
            var device=token!=null&&hub.Authenticate(token)?.Desktop!=null?hub.DesktopId:null;
            await res.WriteAsJsonAsync(new{waiting,token,device});return;
        }
        var s=hub.Authenticate(auth);
        if(s==null){res.StatusCode=401;return;}
        if(s.Desktop!=null){
            if(s.Desktop.Address!=remote.ToString()){res.StatusCode=403;return;}
            if(route=="POST /leave"){hub.EndSession(s);res.StatusCode=204;return;}
            if(route!="GET /desktop"||!ctx.WebSockets.IsWebSocketRequest||req.Headers.ContainsKey("Origin")){
                res.StatusCode=403;return;
            }
            if(!hub.Attach(s,remote.ToString())){res.StatusCode=409;return;}
            try{
                using var socket=await ctx.WebSockets.AcceptWebSocketAsync();
                using var transport=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted,app!.Lifetime.ApplicationStopping);
                await new DesktopWire(hub,s,socket,()=>network.Direct(remote)).Run(transport.Token);
            }catch{hub.EndSession(s);throw;}
            return;
        }
        switch(route){
            case "GET /messages":
                int.TryParse(req.Query["offset"],out var offset);
                int.TryParse(req.Query["revision"],out var revision);
                await res.WriteAsJsonAsync(hub.PhoneLog(s,offset,revision));break;
            case "POST /text":
                var msg=await req.ReadFromJsonAsync<Message>();
                hub.Add(s.Key,msg?.Text??"",null,s);res.StatusCode=204;break;
            case "POST /upload":
                if(req.ContentLength is not long size){res.StatusCode=411;return;}
                if(!await streams.WaitAsync(0)){res.StatusCode=429;return;}
                try{
                    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize=null;
                    await hub.Upload(s,Uri.UnescapeDataString(req.Headers["X-Filename"].ToString()),size,req.Body,ctx.RequestAborted);
                    res.StatusCode=204;
                }finally{streams.Release();}
                break;
            case "POST /part":
            case "POST /progress":
            case "POST /discard":
                var write=route=="POST /part";
                if(!long.TryParse(req.Query["total"],out long total)||!long.TryParse(req.Query["offset"],out long at)){
                    res.StatusCode=400;return;
                }
                if(!await streams.WaitAsync(0)){res.StatusCode=429;return;}
                try{
                    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize=Hub.Block;
                    var done=await hub.Part(s,req.Query["id"].ToString(),req.Query["name"].ToString(),total,at,
                        write?req.Body:null,req.ContentLength??-1,ctx.RequestAborted,route=="POST /discard");
                    await res.WriteAsJsonAsync(new{done});
                }finally{streams.Release();}
                break;
            case "POST /tree":
                var tree=hub.WebFolder(s,req.Query["id"].ToString());
                if(tree==null){res.StatusCode=404;return;}
                await res.WriteAsJsonAsync(tree);break;
            case "POST /folder":
                if(!await streams.WaitAsync(0)){res.StatusCode=429;return;}
                try{
                    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize=FolderMap.MaxBytes;
                    var offer=await req.ReadFromJsonAsync<FolderRequest>();
                    if(offer?.Tree==null||offer.Name==null||offer.Id==null){res.StatusCode=400;return;}
                    var job=await hub.OfferFolder(s,offer.Id,offer.Name,offer.Tree,ctx.RequestAborted);
                    await res.WriteAsJsonAsync(new{id=job.WireId});
                }catch(UnauthorizedAccessException){res.StatusCode=403;}
                catch(InvalidDataException){res.StatusCode=400;}
                finally{streams.Release();}
                break;
            case "POST /leaf":
            case "POST /leaf-offset":
            case "POST /folder-end":
                var upload=hub.Inbound(s,req.Query["id"].ToString());
                if(upload==null||!upload.Active){res.StatusCode=404;return;}
                if(route=="POST /folder-end"){
                    upload.Cancelled|=req.Query["cancel"]=="1";
                    await res.WriteAsJsonAsync(new{complete=hub.EndFolder(upload)});break;
                }
                if(!int.TryParse(req.Query["index"],out var index)||!long.TryParse(req.Query["at"],out var position)){
                    res.StatusCode=400;return;
                }
                if(!await streams.WaitAsync(0)){res.StatusCode=429;return;}
                try{
                    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize=Hub.Block;
                    bool block=route=="POST /leaf";
                    long done=await hub.WriteLeaf(s,upload,index,position,block?req.Body:null,block?req.ContentLength??-1:0,ctx.RequestAborted);
                    if(block&&done<0){res.StatusCode=409;return;}
                    await res.WriteAsJsonAsync(new{done});
                }catch(InvalidDataException){res.StatusCode=400;}
                finally{streams.Release();}
                break;
            case "POST /ticket":
                int? leaf=null;
                if(req.Query.ContainsKey("index")){
                    if(!int.TryParse(req.Query["index"],out int k)){res.StatusCode=400;return;}
                    leaf=k;
                }
                var ticket=hub.Ticket(s,req.Query["id"].ToString(),req.Query["preview"]=="1",leaf);
                if(ticket==null){res.StatusCode=404;return;}
                await res.WriteAsJsonAsync(new{ticket});break;
            case "POST /leave":
                hub.Disconnect(s.Key);res.StatusCode=204;break;
            default:res.StatusCode=404;break;
        }
    }
    public async ValueTask DisposeAsync(){
        if(app==null)return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await app.StopAsync(timeout.Token);
        await app.DisposeAsync();
        app=null;
    }
}
