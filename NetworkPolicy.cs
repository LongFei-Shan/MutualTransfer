using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Huchuan;

public enum LinkKind { Other, Physical, Hotspot }
public record Network(string Name, IPAddress Address, int Prefix, bool Preferred,
    int InterfaceIndex=0, LinkKind Kind=LinkKind.Other, bool Strict=true, Guid AdapterId=default)
{
    public string Label => Kind switch {
        LinkKind.Hotspot => "移动热点候选",
        LinkKind.Physical => "物理网卡",
        _ => "兼容网卡"
    };
    public override string ToString()=>$"{Name}   ·   {Address}   ·   {Label}";

    // Windows SDK netioapi.h, MIB_IF_ROW2. Both supported Windows ABIs use
    // 257 WCHARs per alias/description and 32 bytes per physical address.
    [StructLayout(LayoutKind.Explicit,Size=1352)]
    struct InterfaceRow {
        [FieldOffset(8)] public uint Index;
        [FieldOffset(12)] public Guid Id;
        [FieldOffset(1128)] public uint Type;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public uint OperStatus;
    }
    // ipmib.h: MIB_IPFORWARDROW consists of 14 consecutive DWORDs.
    [StructLayout(LayoutKind.Explicit,Size=56)]
    struct RouteRow {
        [FieldOffset(12)] public uint NextHop;
        [FieldOffset(16)] public uint Index;
        [FieldOffset(20)] public uint Type;
    }
    [DllImport("iphlpapi.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetIfEntry2(ref InterfaceRow row);
    [DllImport("iphlpapi.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetBestRoute(uint destination,uint source,out RouteRow route);

    static bool TryRead(int index,out InterfaceRow row){
        row=new InterfaceRow{Index=(uint)index};
        return index>0&&GetIfEntry2(ref row)==0&&row.OperStatus==1 && (row.Flags&2)==0;
    }
    static readonly Regex Virtual=new(
        @"virtual|vmware|vbox|hyper-v|vethernet|wsl|wireguard|wintun|tailscale|zerotier|openvpn|vpn|clash|mihomo|sing-box|tun[0-9]*\b|\btap|loopback|bridge|docker|hamachi|container|虚拟|隧道|网桥|回环",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    static readonly Regex WifiDirect=new(@"^Microsoft Wi-Fi Direct Virtual Adapter(?: #\d+)?$",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    public static LinkKind Classify(NetworkInterfaceType type,bool hardware,string name,string description){
        if(type is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT))
            return LinkKind.Other;
        if(WifiDirect.IsMatch(description))return LinkKind.Hotspot;
        return hardware&&!Virtual.IsMatch(name+" "+description)?LinkKind.Physical:LinkKind.Other;
    }
    public static Network[] Select(IEnumerable<Network> available,bool strict,bool manual)=>
        available.Where(n=>Local(n.Address)&&n.Prefix is >0 and <=32)
            .Where(n=>n.Kind==LinkKind.Physical||(n.Kind==LinkKind.Hotspot?manual:!strict))
            .Select(n=>n with{Strict=strict})
            .OrderByDescending(n=>n.Kind==LinkKind.Physical).ThenByDescending(n=>n.Preferred)
            .ThenByDescending(n=>n.Address.GetAddressBytes()[0]==192).ToArray();
    public static Network[] Available(bool strict=true,bool manual=false){
        var found=new List<Network>();
        try{
            foreach(var nic in NetworkInterface.GetAllNetworkInterfaces()){
                try{
                    if(nic.OperationalStatus!=OperationalStatus.Up||nic.NetworkInterfaceType==NetworkInterfaceType.Loopback||
                        !nic.Supports(NetworkInterfaceComponent.IPv4))continue;
                    var props=nic.GetIPProperties();
                    int index=props.GetIPv4Properties().Index;
                    bool known=TryRead(index,out var row)&&Guid.TryParse(nic.Id,out var id)&&id==row.Id;
                    if(!known&&strict)continue;
                    var kind=known?Classify((NetworkInterfaceType)row.Type,(row.Flags&1)!=0,nic.Name,nic.Description):LinkKind.Other;
                    bool gateway=props.GatewayAddresses.Any(g=>g.Address.AddressFamily==AddressFamily.InterNetwork);
                    foreach(var u in props.UnicastAddresses){
                        if(u.Address.AddressFamily==AddressFamily.InterNetwork&&Local(u.Address))
                            found.Add(new(nic.Name,u.Address,u.PrefixLength,gateway,index,kind,strict,row.Id));
                    }
                }catch(NetworkInformationException){} // Adapter removed during enumeration.
            }
        }catch(NetworkInformationException){return [];}
        return Select(found,strict,manual);
    }
    static bool Local(IPAddress ip)=>ip.GetAddressBytes() is [10,_,_,_] or [192,168,_,_] or [172,>=16 and <=31,_,_] or [169,254,_,_];
    public bool Contains(IPAddress? ip){
        if(ip==null||ip.AddressFamily!=AddressFamily.InterNetwork)return false;
        if(IPAddress.IsLoopback(Address))return Address.Equals(ip);
        if(!Local(Address)||!Local(ip)||Prefix is <1 or >32)return false;
        var b=Address.GetAddressBytes();
        for(int i=0;i<4;i++)b[i]&=(byte)(255<<(8-Math.Clamp(Prefix-8*i,0,8)));
        return new System.Net.IPNetwork(new IPAddress(b),Prefix).Contains(ip);
    }
    public bool Active(){
        if(IPAddress.IsLoopback(Address))return true; // isolated test server, never discovered
        if(!Local(Address)||Prefix is <1 or >32)return false;
        if(!Strict)return true;
        return Kind!=LinkKind.Other&&TryRead(InterfaceIndex,out var row)&&row.Id==AdapterId&&
               (Kind==LinkKind.Hotspot||(row.Flags&1)!=0);
    }
    public bool Direct(IPAddress remote){
        if(!Contains(remote)||!Active())return false;
        if(!Strict||IPAddress.IsLoopback(Address))return true;
        if(Address.Equals(remote))return false;
        uint dest=BitConverter.ToUInt32(remote.GetAddressBytes());
        // MIB_IPROUTE_TYPE_DIRECT: on-link, no VPN or gateway as next hop.
        return GetBestRoute(dest,0,out var route)==0&&route.Index==InterfaceIndex&&route.Type==3&&route.NextHop==0;
    }
    public static bool ProxyHeaders(IHeaderDictionary headers)=>headers.Keys.Any(name=>
        name.StartsWith("X-Forwarded-",StringComparison.OrdinalIgnoreCase)||
        name.Equals("Forwarded",StringComparison.OrdinalIgnoreCase)||name.Equals("Via",StringComparison.OrdinalIgnoreCase)||
        name.Equals("X-Real-IP",StringComparison.OrdinalIgnoreCase)||name.StartsWith("Proxy-",StringComparison.OrdinalIgnoreCase));
    public bool Allows(HttpContext context){
        var remote=context.Connection.RemoteIpAddress;
        if(remote==null||!Address.Equals(context.Connection.LocalIpAddress)||!Contains(remote))return false;
        if(!Strict)return true;
        if(ProxyHeaders(context.Request.Headers))return false;
        // Allow this PC to check that the public landing page is reachable, never pair through it.
        if(remote.Equals(Address)&&context.Request.Path=="/"&&context.Request.Method=="GET")return Active();
        return Direct(remote);
    }
}
