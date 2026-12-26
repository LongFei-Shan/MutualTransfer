using Huchuan;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

partial class Checks
{
    static void NetworkTests(){
        var old=JsonSerializer.Deserialize<Config>("""{"Folder":"downloads","Dark":true}""");
        Test(old is {StrictLan:true,Dark:true},"old settings default to strict");
        var wifi=new Network("Wi-Fi",IPAddress.Parse("192.168.50.10"),24,false,10,LinkKind.Physical);
        var vpn=wifi with{Name="Corporate VPN",Preferred=true,Kind=LinkKind.Other};
        var hotspot=wifi with{Name="Mobile hotspot",Kind=LinkKind.Hotspot};
        Test(Network.Classify(NetworkInterfaceType.Wireless80211,true,"WLAN","Wireless Card")==LinkKind.Physical&&
             Network.Classify(NetworkInterfaceType.Ethernet,true,"LAN","Gigabit")==LinkKind.Physical,
             "physical Ethernet and Wi-Fi accepted");
        Test(Network.Classify(NetworkInterfaceType.Ethernet,false,"LAN","Gigabit")==LinkKind.Other&&
             Network.Classify(NetworkInterfaceType.Tunnel,true,"LAN","Gigabit")==LinkKind.Other&&
             new[]{"Wintun","VirtualBox","Hyper-V","VMware","TAP-Windows","Tailscale","WireGuard","Clash","ZeroTier","VPN","vEthernet","WSL"}.All(
                 v=>Network.Classify(NetworkInterfaceType.Ethernet,true,"ethernet",v)==LinkKind.Other),
             "virtual adapters rejected even with default gateway");
        Test(Network.Classify(NetworkInterfaceType.Wireless80211,false,"Network 2","Microsoft Wi-Fi Direct Virtual Adapter #2")==LinkKind.Hotspot&&
            Network.Select([hotspot,vpn],true,false).Length==0&&Network.Select([vpn,hotspot],true,true).Single()==hotspot,
            "mobile hotspot manual only and no virtual fallback");
        Test(Network.Select([vpn,hotspot,wifi,wifi with{Address=IPAddress.Parse("203.0.113.5")},wifi with{Prefix=0}],true,false).Single()==wifi&&
            !Network.Select([vpn],false,false).Single().Strict,"strict and compatibility adapter selection");
        Test(!wifi.Active()&&!wifi.Direct(IPAddress.Parse("192.168.51.20"))&&!wifi.Direct(wifi.Address),"invalid adapter identity denied");
        var local=new DefaultHttpContext();
        local.Connection.LocalIpAddress=IPAddress.Parse("192.168.50.11");
        local.Connection.RemoteIpAddress=IPAddress.Parse("192.168.50.12");
        Test(!(wifi with{Strict=false}).Allows(local),"wrong local address denied");
        var path=Path.Combine(root,"Apps","互传","Huchuan.exe");
        var block=new FirewallCheck.Rule(path.ToLowerInvariant(),4,true,1,6,0,"*",true);
        var allow=block with{Action=1};
        FirewallState Scan(params FirewallCheck.Rule[] rules)=>FirewallCheck.Evaluate(path,8899,4,true,rules).State;
        Test(Scan(allow,block)==FirewallState.Blocked&&Scan(block,allow)==FirewallState.Blocked,
            "an explicit app block overrides an allow for the same profile");
        Test(Scan(block with{Protocol=17},block with{Profiles=2},block with{Enabled=false},block with{Direction=2},
            block with{Program=Path.Combine(root,"Other","Huchuan.exe")},block with{LocalPorts="80,8900-8904"})==FirewallState.NoAppRule,
            "ignore UDP, another profile, disabled, outbound, changed path or different port");
        Test(Scan(allow,block with{Unrestricted=false})==FirewallState.NoBlockFound&&
            Scan(allow,block with{Profiles=6,LocalPorts="80,8899-8904"})==FirewallState.Blocked&&
            Scan(block with{Protocol=256,LocalPorts=null})==FirewallState.Blocked&&
            FirewallCheck.Evaluate(path,8899,6,true,[block]).State==FirewallState.Unknown,
            "do not overstate scoped blocks or ambiguous profiles, match port ranges and all protocols");
        var actual=Network.Available();
        Test(actual.All(a=>a.Strict&&a.Kind==LinkKind.Physical&&a.Active()),"native adapter identity check");
        Console.WriteLine($"Local detection: {actual.Length} eligible adapters.");
        foreach(var adapter in actual.Where(a=>a.Prefix is >0 and <31)){
            // Read only the local routing table. No peer is contacted.
            var addr=adapter.Address.GetAddressBytes();addr[3]^=1;
            var direct=adapter.Direct(new IPAddress(addr));
            Console.WriteLine($"Direct on-link route allowed: {direct}");
        }
    }
}
