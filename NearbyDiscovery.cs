using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Huchuan;

public record NearbyComputer(string Name,IPEndPoint Address,string Slot,string Beacon);

public sealed class NearbyDiscovery:IDisposable
{
    const int Port=8898;
    static readonly IPAddress Group=IPAddress.Parse("239.255.73.7");
    readonly Network network;
    readonly Hub hub;
    readonly int tcp;
    readonly Socket socket=new(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
    readonly CancellationTokenSource stop=new();
    readonly Dictionary<IPEndPoint,(NearbyComputer Peer,long Seen)> computers=new();
    volatile string? sendError,receiveError;
    public string? Error=>receiveError??sendError;
    record Announcement(string Protocol,string Name,int Port,string Slot,string Beacon);
    public static byte[] Encode(Hub hub,int port)=>JsonSerializer.SerializeToUtf8Bytes(
        new Announcement("huchuan/1",hub.ComputerName,port,hub.Slot,hub.Beacon));
    public static NearbyComputer? Parse(ReadOnlySpan<byte> packet,Network n,IPAddress source,int index,string own){
        if(packet.Length is 0 or >768||index!=n.InterfaceIndex||!n.Contains(source))return null;
        try{
            var ad=JsonSerializer.Deserialize<Announcement>(packet);
            if(ad?.Protocol!="huchuan/1"||ad.Port is <8899 or >8904||ad.Beacon==own||
                ad.Name is not {Length:>0 and <=32}||string.IsNullOrWhiteSpace(ad.Name)||Hub.Clean(ad.Name)!=ad.Name||
                !Regex.IsMatch(ad.Slot??"",@"\A[1-9][0-9]\z")||!Regex.IsMatch(ad.Beacon??"",@"\A[A-F0-9]{48}\z"))return null;
            var endpoint=new IPEndPoint(source,ad.Port);
            return ComputerClient.Allowed(n,endpoint)?new(ad.Name,endpoint,ad.Slot!,ad.Beacon!):null;
        }catch(JsonException){return null;}
    }
    public NearbyDiscovery(Network network,Hub hub,int tcp){
        this.network=network;this.hub=hub;this.tcp=tcp;
        try{
            if(!network.Active()||!hub.Options.Discovery)throw new InvalidOperationException();
            socket.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.ReuseAddress,true);
            socket.Bind(new IPEndPoint(network.Address,Port));
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.PacketInformation,true);
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastInterface,network.Address.GetAddressBytes());
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastTimeToLive,1);
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.AddMembership,new MulticastOption(Group,network.Address));
            var ct=stop.Token;
            _=Task.Run(()=>Listen(ct));
            _=Task.Run(()=>Announce(ct));
        }catch{socket.Dispose();throw;}
    }
    public NearbyComputer[] List(){
        lock(computers){
            foreach(var address in computers.Where(x=>Environment.TickCount64-x.Value.Seen>12500).Select(x=>x.Key).ToArray())
                computers.Remove(address);
            return computers.Values.Select(x=>x.Peer).OrderBy(p=>p.Name).ThenBy(p=>p.Address.ToString()).ToArray();
        }
    }
    public static NearbyComputer Match(NearbyComputer[] computers,string pin){
        if(!Regex.IsMatch(pin,@"\A[0-9]{6}\z"))throw new ArgumentException("请输入对方的六位连接码。");
        var matches=computers.Where(p=>pin.StartsWith(p.Slot,StringComparison.Ordinal)).ToArray();
        return matches.Length switch{
            1=>matches[0],
            0=>throw new InvalidOperationException("未发现对应电脑，请检查双方是否开启附近发现，或同时填写对方的 IP 地址。"),
            _=>throw new InvalidOperationException("有多台电脑使用相同的编号，请从附近列表选择，或补充 IP 地址。")
        };
    }
    async Task Announce(CancellationToken ct){
        while(!ct.IsCancellationRequested){
            try{
                if(!network.Active()||!hub.Options.Discovery)return;
                await socket.SendToAsync(Encode(hub,tcp).AsMemory(),SocketFlags.None,new IPEndPoint(Group,Port),ct);
                sendError=null;
                await Task.Delay(3000,ct);
            }catch(Exception) when(ct.IsCancellationRequested){return;}
            catch(SocketException){
                sendError="无法发送发现消息，请使用 IP 和连接码。";
                try{await Task.Delay(3000,ct);}catch(OperationCanceledException){return;}
            }
        }
    }
    async Task Listen(CancellationToken ct){
        byte[] buffer=new byte[1024];
        while(!ct.IsCancellationRequested){
            try{
                var r=await socket.ReceiveMessageFromAsync(buffer.AsMemory(),SocketFlags.None,new IPEndPoint(network.Address,0),ct);
                if(!Group.Equals(r.PacketInformation.Address)||!hub.Options.Discovery)continue;
                var peer=Parse(buffer.AsSpan(0,r.ReceivedBytes),network,((IPEndPoint)r.RemoteEndPoint).Address,
                    r.PacketInformation.Interface,hub.Beacon);
                if(peer==null)continue;
                lock(computers){
                    if(computers.Count<64||computers.ContainsKey(peer.Address))
                        computers[peer.Address]=(peer,Environment.TickCount64);
                }
            }catch(Exception) when(ct.IsCancellationRequested){return;}
            catch(SocketException e) when(e.SocketErrorCode==SocketError.MessageSize){}
            catch(SocketException){receiveError="无法接收附近消息，请使用 IP 和连接码。";return;}
        }
    }
    public void Dispose(){
        stop.Cancel();
        socket.Dispose();
        stop.Dispose();
    }
}
