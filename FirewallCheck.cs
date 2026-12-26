using System.Collections;
using System.Runtime.InteropServices;

namespace Huchuan;

public enum FirewallState { Unknown, Blocked, BlockAll, NoAppRule, NoBlockFound }

public sealed record FirewallCheck(FirewallState State=FirewallState.Unknown,int Profile=0)
{
    public string ProfileName=>Profile switch {1=>"域网络",2=>"专用网络",4=>"公用网络",_=>"当前网络"};
    public string Summary=>State switch {
        FirewallState.Blocked=>$"Windows 防火墙已阻止互传接收连接 · {ProfileName}",
        FirewallState.BlockAll=>$"Windows 防火墙已阻止所有入站连接 · {ProfileName}",
        FirewallState.NoAppRule=>$"未找到互传的 TCP 入站许可 · {ProfileName}",
        FirewallState.NoBlockFound=>$"未发现针对互传的通用阻止规则 · {ProfileName}",
        _=>"无法确认防火墙权限，请检查 Windows 入站规则"
    };
    public bool Warning=>State is FirewallState.Blocked or FirewallState.BlockAll or FirewallState.NoAppRule;

    // Only report a definite app block for an enabled, unrestricted inbound rule.
    // Scoped rules, other firewall vendors and router isolation cannot be proven locally.
    public record Rule(string? Program,int Profiles,bool Enabled,int Direction,int Protocol,
        int Action,string? LocalPorts,bool Unrestricted);
    static bool Covers(string? ports,int port){
        if(string.IsNullOrWhiteSpace(ports)||ports=="*")return true;
        foreach(var value in ports.Split(',')){
            var limits=value.Split('-');
            if(int.TryParse(limits[0],out int lo)&&
                (limits.Length==1&&lo==port||limits.Length==2&&int.TryParse(limits[1],out int hi)&&lo<=port&&port<=hi))
                return true;
        }
        return false;
    }
    public static FirewallCheck Evaluate(string path,int port,int profile,bool defaultDeny,IEnumerable<Rule> rules){
        if(profile is not (1 or 2 or 4)||string.IsNullOrWhiteSpace(path))return new();
        bool allowed=false;
        foreach(var rule in rules){
            if(!rule.Enabled||rule.Direction!=1||rule.Protocol is not (6 or 256)||(rule.Profiles&profile)==0||
               !path.Equals(rule.Program,StringComparison.OrdinalIgnoreCase)||!Covers(rule.LocalPorts,port))continue;
            if(rule.Action==0&&rule.Unrestricted)return new(FirewallState.Blocked,profile);
            if(rule.Action==1)allowed=true;
        }
        return new(defaultDeny&&!allowed?FirewallState.NoAppRule:FirewallState.NoBlockFound,profile);
    }

    // NET_FW_PROFILE2 flags are not the NetworkCategory numbers. Never guess which
    // profile belongs to the selected NIC when multiple profiles are active.
    static int ResolveProfile(int active,int index){
        if(active is 1 or 2 or 4)return active;
        dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!;
        dynamic service=locator.ConnectServer(".",@"root\StandardCimv2");
        foreach(dynamic row in service.ExecQuery("SELECT NetworkCategory FROM MSFT_NetConnectionProfile WHERE InterfaceIndex="+index)){
            int profile=Convert.ToInt32(row.NetworkCategory) switch {0=>4,1=>2,2=>1,_=>0};
            if((active&profile)!=0)return profile;
        }
        return 0;
    }
    static bool Any(string? value)=>string.IsNullOrEmpty(value)||value=="*";
    static IEnumerable<Rule> ReadRules(IEnumerable rules,string path){
        foreach(dynamic rule in rules){
            try{
                string? program=rule.ApplicationName;
                if(!path.Equals(program,StringComparison.OrdinalIgnoreCase))continue;
                int protocol=rule.Protocol;
                if(protocol is not (6 or 256))continue;
                bool all=Any(rule.LocalAddresses)&&Any(rule.RemoteAddresses)&&(protocol==256||Any(rule.RemotePorts))&&
                    rule.Interfaces==null&&rule.InterfaceTypes=="All"&&Any(rule.ServiceName);
                yield return new(program,rule.Profiles,rule.Enabled,rule.Direction,protocol,rule.Action,
                    protocol==256?null:rule.LocalPorts,all);
            }finally{Marshal.ReleaseComObject(rule);}
        }
    }
    public static FirewallCheck Inspect(Network network,int port,string path){
        int profile=0;
        try{
            dynamic policy=Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2",true)!)!;
            profile=ResolveProfile(policy.CurrentProfileTypes,network.InterfaceIndex);
            if(profile==0)return new();
            if(!policy.FirewallEnabled[profile])return new(FirewallState.NoBlockFound,profile);
            if(policy.ExcludedInterfaces[profile] is Array excluded&&
               excluded.Cast<string>().Contains(network.Name,StringComparer.OrdinalIgnoreCase))return new(FirewallState.NoBlockFound,profile);
            if(policy.BlockAllInboundTraffic[profile])return new(FirewallState.BlockAll,profile);
            bool defaultDeny=policy.DefaultInboundAction[profile]==0;
            return Evaluate(path,port,profile,defaultDeny,ReadRules((IEnumerable)policy.Rules,path));
        }catch(Exception){
            // Restricted accounts and unavailable Windows services must not prevent pairing.
            return new(FirewallState.Unknown,profile);
        }
    }
}
