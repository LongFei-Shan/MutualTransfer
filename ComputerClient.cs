using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.RegularExpressions;

namespace Huchuan;

public static class ComputerClient
{
    record Offer(string Id,string Code,string Pc,bool Folders=false,bool Fast=false);
    record Approval(bool Waiting,string? Token,string? Device);

    public static IPEndPoint ParseAddress(string input){
        var match=Regex.Match(input.Trim(),@"\A(?:http://)?([0-9]{1,3}(?:\.[0-9]{1,3}){3})(?::([0-9]{1,5}))?/?\z",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if(!match.Success||!IPAddress.TryParse(match.Groups[1].Value,out var ip)||ip.ToString()!=match.Groups[1].Value)
            throw new ArgumentException("只可输入对方的局域网 IPv4 地址，例如 192.168.1.8:8899。");
        int port=match.Groups[2].Success?int.Parse(match.Groups[2].Value):8899;
        if(port is <8899 or >8904)throw new ArgumentException("端口应为 8899 至 8904。");
        return new(ip,port);
    }
    public static bool Allowed(Network n,IPEndPoint target){
        if(IPAddress.IsLoopback(n.Address))return n.Direct(target.Address); // test-only loopback listener
        if(target.Port is <8899 or >8904||n.Address.Equals(target.Address)||!n.Direct(target.Address))return false;
        uint mask=uint.MaxValue>>(n.Prefix==32?31:n.Prefix);
        uint host=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(target.Address.GetAddressBytes())&mask;
        return n.Prefix>=31||host!=0&&host!=mask;
    }
    static SocketsHttpHandler Handler(Network network,IPEndPoint target)=>new(){
        UseProxy=false,AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(5),
        ConnectCallback=async(context,ct)=>{
            if(!Allowed(network,target)||context.DnsEndPoint.Host!=target.Address.ToString()||
                context.DnsEndPoint.Port!=target.Port)throw new IOException("电脑不在所选网卡的局域网内。");
            var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
            try{
                if(network.Strict&&network.InterfaceIndex>0)
                    socket.SetSocketOption(SocketOptionLevel.IP,(SocketOptionName)31,IPAddress.HostToNetworkOrder(network.InterfaceIndex));
                socket.Bind(new IPEndPoint(network.Address,0));
                await socket.ConnectAsync(target,ct);
                return new NetworkStream(socket,true);
            }catch{socket.Dispose();throw;}
        }
    };
    static async Task<ClientWebSocket> Open(SocketsHttpHandler handler,IPEndPoint target,string token,CancellationToken ct){
        using var invoker=new HttpMessageInvoker(handler,false);
        var socket=new ClientWebSocket();
        try{
            socket.Options.KeepAliveInterval=TimeSpan.FromSeconds(6);
            socket.Options.KeepAliveTimeout=TimeSpan.FromSeconds(10);
            socket.Options.CollectHttpResponseDetails=true;
            socket.Options.SetRequestHeader("X-Huchuan","1");
            socket.Options.SetRequestHeader("X-Session",token);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            await socket.ConnectAsync(new Uri("ws://"+target+"/desktop"),invoker,timeout.Token);
            return socket;
        }catch{
            var status=socket.HttpStatusCode;
            socket.Dispose();
            if(status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new UnauthorizedAccessException("对方已断开连接。");
            throw;
        }
    }
    static async Task EndRequest(HttpClient http,string route,string id){
        try{
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var request=new HttpRequestMessage(HttpMethod.Post,route);
            request.Headers.Add("X-Session",id);
            using var response=await http.SendAsync(request,timeout.Token);
        }catch{}
    }
    public static async Task<string> Connect(Hub hub,Network network,IPEndPoint target,string code,string? beacon,
        Action<string> confirm,CancellationToken ct,bool fast=true){
        if(!Allowed(network,target))throw new InvalidOperationException("连接已阻止，请选择同一子网内、可通过当前网卡直达的其他电脑。");
        if(beacon==null&&!Regex.IsMatch(code,@"\A[0-9]{6}\z"))throw new ArgumentException("请输入对方的六位连接码。");
        hub.RememberId();
        var handler=Handler(network,target);
        var http=new HttpClient(handler){
            BaseAddress=new Uri("http://"+target+"/"),Timeout=TimeSpan.FromSeconds(7),MaxResponseContentBufferSize=8192
        };
        http.DefaultRequestHeaders.Add("X-Huchuan","1");
        string? id=null,token=null;
        try{
            using var response=await http.PostAsJsonAsync("pair",new{invite=code,device=hub.DesktopId,
                name=hub.ComputerName,desktop=true,nearby=beacon,folders=true,fast},ct);
            if(!response.IsSuccessStatusCode)throw new InvalidOperationException(response.StatusCode switch{
                HttpStatusCode.TooManyRequests=>"连接码错误次数过多，请稍后再试。",
                HttpStatusCode.Conflict=>"连接码不匹配、设备已连接或对方正在配对，请刷新后重试。",
                _=>"对方未接受请求，请检查版本和局域网设置。"
            });
            var offer=await response.Content.ReadFromJsonAsync<Offer>(ct);
            if(offer?.Id==null||offer.Pc==null||offer.Code==null||!Regex.IsMatch(offer.Id,@"\A[A-F0-9]{48}\z")||
                !Regex.IsMatch(offer.Code,@"\A[0-9]{6}\z"))throw new InvalidDataException("对方返回的配对信息无效。");
            id=offer.Id;
            confirm(offer.Code);
            var until=DateTime.UtcNow.AddSeconds(65);
            while(DateTime.UtcNow<until){
                await Task.Delay(500,ct);
                if(!Allowed(network,target))throw new IOException("局域网已变化，请重新连接。");
                using var query=new HttpRequestMessage(HttpMethod.Get,"check");
                query.Headers.Add("X-Session",id);
                using var check=await http.SendAsync(query,ct);
                check.EnsureSuccessStatusCode();
                var approval=await check.Content.ReadFromJsonAsync<Approval>(ct);
                if(approval?.Waiting==true)continue;
                if(approval?.Token==null||!Regex.IsMatch(approval.Token,@"\A[A-F0-9]{48}\z"))
                    throw new InvalidOperationException("对方已拒绝、取消或配对已过期。");
                token=approval.Token;
                if(approval.Device==null)throw new InvalidOperationException("请让对方升级到支持电脑互传的版本。");
                var socket=await Open(handler,target,token,ct);
                try{
                    ct.ThrowIfCancellationRequested();
                    var session=hub.NewClient(approval.Device,offer.Pc,target.Address.ToString(),offer.Folders,fast&&offer.Fast);
                    if(!hub.Attach(session,target.Address.ToString()))throw new IOException("连接已取消。");
                    _=Task.Run(()=>Maintain(hub,session,network,target,http,handler,socket,token));
                    return session.Key;
                }catch{socket.Dispose();throw;}
            }
            throw new TimeoutException("配对已超时，请重新发起连接。");
        }catch{
            if(Allowed(network,target)){
                if(token!=null)await EndRequest(http,"leave",token);
                else if(id!=null)await EndRequest(http,"cancel-pair",id);
            }
            http.Dispose();
            throw;
        }
    }
    static async Task Maintain(Hub hub,Session session,Network network,IPEndPoint target,HttpClient http,
        SocketsHttpHandler handler,ClientWebSocket socket,string token){
        var ct=session.Stop.Token;
        bool Direct()=>Allowed(network,target);
        try{
            while(!ct.IsCancellationRequested){
                using(socket)await new DesktopWire(hub,session,socket,Direct).Run(ct);
                var deadline=DateTime.UtcNow.AddSeconds(22);
                while(!ct.IsCancellationRequested&&DateTime.UtcNow<deadline&&Direct()){
                    await Task.Delay(1200,ct);
                    try{
                        socket=await Open(handler,target,token,ct);
                        if(!hub.Attach(session,target.Address.ToString()))return;
                        break;
                    }catch(Exception ex) when(ex is WebSocketException or HttpRequestException or OperationCanceledException){}
                }
                if(!session.Desktop!.Connected)break;
            }
        }catch(Exception){/* Closing either peer stops the session. */}
        finally{
            socket.Dispose();
            hub.EndSession(session);
            if(Direct())await EndRequest(http,"leave",token);
            http.Dispose();
        }
    }
}
