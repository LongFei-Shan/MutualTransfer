using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Huchuan;

internal sealed class DesktopState(string address,bool folders,bool fast)
{
    public readonly bool Folders=folders;
    public readonly bool Fast=fast;
    public readonly string Address=address;
    public bool Connected;
    public readonly Channel<Entry> Queue=Channel.CreateUnbounded<Entry>(new(){SingleReader=true});
    public readonly HashSet<string> Pending=new();
    // Keep the unacknowledged message when the socket is replaced after a short interruption.
    public Entry? Current;
    public readonly HashSet<string> Received=new();
}

public sealed partial class Hub
{
    readonly Dictionary<string,string> delivery=new();
    internal int DeliveryRevision {get;private set;}
    readonly string localId=RandomKey().ToLowerInvariant();
    readonly Queue<(string Address,DateTime Time)> attempts=new();
    public string DesktopId=>ValidId(Options.DesktopId)?Options.DesktopId!:localId;
    public string ComputerName=>string.IsNullOrWhiteSpace(Options.ComputerName)?
        "互传电脑 "+PeerKey(DesktopId,true)[..4]:Options.ComputerName;
    public string Beacon {get;private set;}=RandomKey();
    // The first two digits select a single recipient without sending the secret to every peer.
    public string Slot {get;}=RandomNumberGenerator.GetInt32(10,100).ToString();
    string suffix=NewSuffix();
    static string NewSuffix()=>RandomNumberGenerator.GetInt32(10000).ToString("D4");
    public string JoinCode=>Slot+suffix;
    public DateTime CodeExpires {get;private set;}=DateTime.UtcNow.AddMinutes(5);
    static bool ValidId(string? value)=>value!=null&&Regex.IsMatch(value,@"\A[a-f0-9]{48}\z");
    static string PeerKey(string id,bool desktop)=>Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(desktop?"desktop/"+id:id)));
    internal void RememberId(){
        lock(gate){
            if(!ValidId(Options.DesktopId))Configure(Options with{DesktopId=DesktopId});
        }
    }
    public void RotateCode(){
        lock(gate){
            string old=suffix;
            do{suffix=NewSuffix();}while(suffix==old);
            CodeExpires=DateTime.UtcNow.AddMinutes(5);
            Changed?.Invoke();
        }
    }
    public void ResetBeacon(){lock(gate)Beacon=RandomKey();}
    bool AcceptCode(string pin,string address){
        if(!Regex.IsMatch(pin,@"\A[0-9]{6}\z"))return false;
        var now=DateTime.UtcNow;
        while(attempts.TryPeek(out var t)&&now-t.Time>=TimeSpan.FromMinutes(1))attempts.Dequeue();
        if(attempts.Count>=30||attempts.Count(t=>t.Address==address)>=5)
            throw new Microsoft.AspNetCore.Http.BadHttpRequestException("请稍后再试。",429);
        if(now<CodeExpires&&pin==JoinCode)return true;
        attempts.Enqueue((address,now));
        return false;
    }
    internal void CancelPair(string id,string address){
        lock(gate){
            if(Pending?.Id==id&&Pending.Address==address)Decide(id,false);
            else if(approved.TryGetValue(id,out var token)&&sessions.GetValueOrDefault(token) is {} s&&s.Desktop?.Address==address)
                Disconnect(s.Key);
        }
    }
    public string? Delivery(string id){lock(gate)return delivery.GetValueOrDefault(id);}
    internal void Delivered(Session s,Entry m,bool ok){
        lock(gate){
            if(s.Desktop!.Pending.Remove(m.Id)){
                delivery[m.Id]=ok?"已送达":"未送达";
                if(m.Tree==null)DraftResult?.Invoke(m.Id,ok);
                DeliveryRevision++;
                Changed?.Invoke();
            }
        }
    }
    internal bool Queued(Session s,Entry m){
        lock(gate)return s.Desktop!.Pending.Contains(m.Id);
    }
    internal bool Received(Session s,string id){
        lock(gate)return s.Desktop!.Received.Contains(id);
    }
    internal void ReceivedId(Session s,string id){
        lock(gate)s.Desktop!.Received.Add(id);
    }
    internal Session NewClient(string id,string name,string address,bool folders,bool fast){
        lock(gate){
            if(!ValidId(id)||id==DesktopId)throw new InvalidDataException("对方设备标识无效或与本机相同。");
            var key=PeerKey(id,true);
            if(Online(key))throw new InvalidOperationException("已连接这台电脑。");
            Disconnect(key);
            var label=Clean(name);
            SavePeer(new(key,peers.GetValueOrDefault(key)?.Name??(label.Length is >0 and <=32?label:"附近电脑"),true));
            var s=new Session(key,history[key].Count){Desktop=new(address,folders,fast)};
            sessions.Add(RandomKey(),s);
            return s;
        }
    }
    internal bool Attach(Session s,string address){
        lock(gate){
            if(s.Stop.IsCancellationRequested||s.Desktop is not {Connected:false} state||address!=state.Address)return false;
            state.Connected=true;
            s.Seen=DateTime.UtcNow;
            Changed?.Invoke();
            return true;
        }
    }
    internal void Detach(Session s){
        lock(gate){
            s.Desktop!.Connected=false;
            s.Seen=DateTime.UtcNow;
            Changed?.Invoke();
        }
    }
    internal void EndSession(Session s){
        lock(gate){if(!s.Stop.IsCancellationRequested)Disconnect(s.Key);}
    }
}
