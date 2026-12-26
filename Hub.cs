global using System;
global using System.IO;
global using System.Linq;
global using System.Collections.Generic;
global using System.Threading;
global using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Huchuan;

public record Entry(string Id, DateTime Time, bool Outgoing, string Text,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]string? Path=null,
    long Size=0,long Modified=0,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]string? UploadId=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]FolderMap? Tree=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]string? FolderResult=null)
{
    [JsonIgnore] public bool File => Path!=null;
    [JsonIgnore] public string Summary => Tree!=null?"[文件夹] "+Text:IsPicture?"[图片] "+Text:File ? "[文件] "+Text : Text;
    [JsonIgnore] public string Extension=>Tree!=null?"":System.IO.Path.GetExtension(Path??"").TrimStart('.').ToLowerInvariant();
    [JsonIgnore] public bool IsPicture=>File && Extension is "jpg" or "jpeg" or "jfif" or "png" or "gif" or "bmp" or "webp" or "heif" or "heic" or "tif" or "tiff" or "avif" or "ico";
    // Only send ordinary data files to their associated viewer. Never execute a message.
    [JsonIgnore] public bool CanOpen=>File && (IsPicture || Extension is
        "pdf" or "txt" or "md" or "log" or "csv" or "json" or "rtf" or "epub" or
        "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "odt" or "ods" or "odp" or "wps" or "et" or "dps" or
        "mp4" or "mov" or "mkv" or "avi" or "webm" or "m4v" or "3gp" or "wmv" or
        "mp3" or "wav" or "ogg" or "flac" or "opus" or "aac" or "m4a" or "wma" or "amr" or
        "zip" or "7z" or "rar" or "gz" or "tar");
    public bool Matches(FileInfo info)=>info.Exists&&info.Length==Size&&info.LastWriteTimeUtc.Ticks==Modified;
    [JsonIgnore] public string? MediaType=>Extension switch{
        "jpg" or "jpeg" or "jfif"=>"image/jpeg","png"=>"image/png","gif"=>"image/gif","webp"=>"image/webp","avif"=>"image/avif","bmp"=>"image/bmp",
        "mp4" or "m4v"=>"video/mp4","mov"=>"video/quicktime","webm"=>"video/webm","3gp"=>"video/3gpp","mkv"=>"video/x-matroska",_=>null
    };
}
public record Peer(string Key,string Name,bool Desktop=false,bool BrowserPc=false);
public record Listing(Peer Peer,bool Online,Entry? Last,bool Connecting=false);
public record Request(string Id,string Key,string Name,string Address,string Code,DateTime Expires,bool Desktop=false,bool BrowserPc=false,bool Folders=false,bool Fast=false);
public record Config(string Folder,bool Dark=false,bool StrictLan=true,bool Discovery=true,string ComputerName="",string? DesktopId=null,int ConfirmFolderMB=1024);
public class Session(string key,int start)
{
    public readonly string Key=key;
    public int Start=start,Revision;
    public DateTime Seen=DateTime.UtcNow;
    public CancellationTokenSource Stop=new();
    internal DesktopState? Desktop;
}
public class Transfer(string key,string name,bool outgoing,long length)
{
    public readonly TransferRates Rates=new();
    public readonly string Key=key, Name=name;
    public readonly long Length=length;
    public readonly bool Outgoing=outgoing;
    public readonly System.Diagnostics.Stopwatch Watch=System.Diagnostics.Stopwatch.StartNew();
    public long Done,Initial;
}
public sealed partial class Hub
{
    readonly object gate=new();
    readonly string root;
    readonly Dictionary<string,Peer> peers=new();
    readonly Dictionary<string,List<Entry>> history=new();
    readonly Dictionary<string,Session> sessions=new();
    readonly Dictionary<string,string> approved=new();
    record Grant(Session Session,Entry File,DateTime Until,bool Preview,bool Used=false);
    readonly Dictionary<string,Grant> tickets=new();
    public readonly ConcurrentDictionary<string,Transfer> Transfers=new();
    public Config Options {get;private set;}
    public event Action? Changed;
    public event Action<Entry,string>? Incoming;
    public string Invite {get;private set;}=RandomKey();
    public Request? Pending {get;private set;}
    static string RandomKey()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public static string Clean(string s)=>Regex.Replace(s,@"[\p{C}]","").Trim();
    public Hub(string folder,bool portable=false)
    {
        root=Path.GetFullPath(folder);
        this.portable=portable;
        Directory.CreateDirectory(root);
        var config=Read<Config>("config.json");
        Options=config!=null?config with{Folder=FromDisk(config.Folder)}:
            new Config(portable?Path.Combine(root,"Received"):Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","互传"));
        CleanPartialFiles();
        foreach(var p in Read<Peer[]>("peers.json")??[]){
            if(!Regex.IsMatch(p.Key,@"\A[A-F0-9]{64}\z"))continue;
            peers[p.Key]=p;
            var list=history[p.Key]=new();
            var path=Log(p.Key);
            if(File.Exists(path))
                foreach(var line in File.ReadLines(path)){
                    try{if(JsonSerializer.Deserialize<Entry>(line) is Entry m) list.Add(m.Path==null?m:m with{Path=FromDisk(m.Path)});}
                    catch(JsonException){} // Ignore a truncated record after a power loss.
                }
        }
    }
    T? Read<T>(string name) where T:class{
        var path=Path.Combine(root,name);
        return File.Exists(path)?JsonSerializer.Deserialize<T>(File.ReadAllText(path)):null;
    }
    void Save(string name,object data){
        var path=Path.Combine(root,name);
        File.WriteAllText(path+".new",JsonSerializer.Serialize(data));
        File.Move(path+".new",path,true);
    }
    string Log(string key)=>Path.Combine(root,key+".jsonl");
    public void Configure(Config options){lock(gate){Save("config.json",options with{Folder=ForDisk(options.Folder)}); Options=options;}}
    void SavePeer(Peer p){
        Save("peers.json",peers.Values.Where(other=>other.Key!=p.Key).Append(p).ToArray());
        peers[p.Key]=p;
        history.TryAdd(p.Key,[]);
    }
    public void Rename(string key,string name){
        name=Clean(name);
        if(name.Length is <1 or >32)return;
        lock(gate){SavePeer(peers[key] with{Name=name});Changed?.Invoke();}
    }
    public void RefreshInvite(){
        lock(gate){Invite=RandomKey();Pending=null;RotateCode();}
    }
    public Request? Ask(string invite,string device,string name,string address,bool desktop=false,string? nearby=null,bool browserPc=false,bool folders=false,bool fast=false){
        lock(gate){
            if(Pending!=null||!ValidId(device))return null;
            bool discovered=desktop&&Options.Discovery&&nearby==Beacon&&invite.Length==0;
            if(!discovered&&invite!=Invite&&!AcceptCode(invite,address))return null;
            if(desktop&&device==DesktopId)return null;
            string key=PeerKey(device,desktop);
            if(desktop&&Online(key))return null;
            string label=Clean(name);
            if(label.Length is <1 or >32)label=desktop?"附近电脑":"浏览器";
            Pending=new Request(RandomKey(),key,peers.GetValueOrDefault(key)?.Name??label,
                address,RandomNumberGenerator.GetInt32(100000,1000000).ToString(),DateTime.UtcNow.AddMinutes(1),desktop,!desktop&&browserPc,folders,fast);
            Changed?.Invoke();
            return Pending;
        }
    }
    public string? Decide(string id,bool accept){
        lock(gate){
            if(Pending is not Request req||id!=req.Id)return null;
            if(!accept||req.Expires<=DateTime.UtcNow){RefreshInvite();return null;}
            if(req.Desktop)RememberId();
            SavePeer(new(req.Key,req.Name,req.Desktop,req.BrowserPc));
            Disconnect(req.Key);
            var token=RandomKey();
            sessions[token]=new(req.Key,history[req.Key].Count){Desktop=req.Desktop?new(req.Address,req.Folders,req.Fast):null};
            approved[id]=token;
            RefreshInvite();
            return req.Key;
        }
    }
    public (bool waiting,string? token) Check(string id,string? address=null){
        lock(gate){
            if(approved.TryGetValue(id,out var grant)&&sessions.GetValueOrDefault(grant)?.Desktop is {} state&&state.Address!=address)
                return(false,null);
            if(approved.Remove(id,out var token)&&sessions.ContainsKey(token))return(false,token);
            return(Pending?.Id==id,null);
        }
    }
    public Session? Authenticate(string token){
        lock(gate){
            if(!sessions.TryGetValue(token,out var s))return null;
            s.Seen=DateTime.UtcNow;
            return s;
        }
    }
    bool Online(string key)=>sessions.Values.Any(s=>s.Key==key&&(s.Desktop?.Connected??
        ((DateTime.UtcNow-s.Seen).TotalSeconds<15||Transfers.Values.Any(t=>t.Key==key))));
    public void Disconnect(string? key=null){
        lock(gate){
            foreach(var kv in sessions.Where(kv=>key==null||kv.Value.Key==key).ToArray()){
                sessions.Remove(kv.Key);
                if(kv.Value.Desktop is {} desktop){
                    DeliveryRevision++;
                    foreach(string id in desktop.Pending){
                        delivery[id]="未确认送达";
                        if(Folders.TryGetValue(id,out var task))task.Stop("连接中断");
                        else DraftResult?.Invoke(id,false);
                    }
                    desktop.Pending.Clear();
                    desktop.Queue.Writer.TryComplete();
                }
                kv.Value.Stop.Cancel();
                foreach(var task in Folders.Values.Where(t=>t.Key==kv.Value.Key&&t.Active))task.Stop("连接中断");
            }
            foreach(string k in approved.Keys.Where(k=>!sessions.ContainsKey(approved[k])).ToArray())approved.Remove(k);
            foreach(string k in tickets.Keys.Where(k=>tickets[k].Session.Stop.IsCancellationRequested).ToArray())tickets.Remove(k);
            Changed?.Invoke();
        }
    }
    public void Sweep(){
        lock(gate){
            var now=DateTime.UtcNow;
            if(now>=CodeExpires)RotateCode();
            if(Pending?.Expires<=now)RefreshInvite();
            foreach(var s in sessions.Values.Where(s=>s.Desktop is {} pc?
                !pc.Connected&&(now-s.Seen).TotalSeconds>30:
                (now-s.Seen).TotalMinutes>15&&!Online(s.Key)).ToArray())Disconnect(s.Key);
            foreach(var k in tickets.Keys.Where(k=>tickets[k].Until<now).ToArray())tickets.Remove(k);
        }
    }
    public Listing[] Devices(){
        lock(gate)return peers.Values.Select(p=>new Listing(p,Online(p.Key),history[p.Key].LastOrDefault(),
                p.Desktop&&sessions.Values.Any(s=>s.Key==p.Key&&s.Desktop is {Connected:false})))
            .OrderByDescending(l=>l.Online).ThenByDescending(l=>l.Last?.Time).ToArray();
    }
    public Entry[] Entries(string key,int count=100){
        lock(gate)return history[key].TakeLast(count).ToArray();
    }
    public object PhoneLog(Session s,int offset,int revision=0){
        lock(gate){
            s.Stop.Token.ThrowIfCancellationRequested();
            var log=history[s.Key];
            bool reset=revision!=s.Revision;
            int from=reset?0:Math.Clamp(offset,0,log.Count-s.Start);
            var batch=log.Skip(s.Start+from).Take(80).Select(m=>new {
                id=m.Id, time=m.Time.ToString("HH:mm"), mine=!m.Outgoing, text=m.Text,
                file=m.File, size=m.Size,media=m.Outgoing?m.MediaType:null,folder=m.Tree?.Files
            }).ToArray();
            return new {name=peers[s.Key].Name,messages=batch,next=from+batch.Length,reset,revision=s.Revision};
        }
    }
    public string? Ticket(Session s,string id,bool preview=false,int? index=null){
        lock(gate){
            var file=history[s.Key].Skip(s.Start).FirstOrDefault(m=>m.Id==id&&m.Outgoing&&m.File);
            if(file==null||(preview&&file.MediaType==null)||s.Stop.IsCancellationRequested)return null;
            if(index.HasValue){
                if(file.Tree==null||index.Value<0||index.Value>=file.Tree.Nodes.Length||file.Tree.Nodes[index.Value].Directory)return null;
                var node=file.Tree.Nodes[index.Value];
                file=file with{Tree=null,Text=Path.GetFileName(node.Name),Path=node.Resolve(file.Path!),Size=node.Size,Modified=node.Modified};
            }
            if(tickets.Count>=1024)return null;
            var key=RandomKey();
            tickets[key]=new(s,file,DateTime.UtcNow.AddMinutes(2),preview);
            return key;
        }
    }
    public (Session Session,Entry File,bool Preview)? Redeem(string key,bool range=false,bool head=false){
        lock(gate){
            if(!tickets.TryGetValue(key,out var item)||item.Until<DateTime.UtcNow||item.Session.Stop.IsCancellationRequested)return null;
            if(item.Used&&!item.Preview&&!range&&!head)return null;
            item.Session.Seen=DateTime.UtcNow;
            tickets[key]=item with{Used=item.Used||!head,Until=DateTime.UtcNow.AddHours(3)};
            return(item.Session,item.File,item.Preview);
        }
    }
    public void Forward(string source,string id,string destination){
        lock(gate){
            var original=history[source].First(m=>m.Id==id);
            if(original.Tree!=null)throw new InvalidOperationException("请使用文件夹的转发菜单确认内容。");
            if(original.File&&!original.Matches(new FileInfo(original.Path!)))
                throw new IOException("原文件已移动、删除或变更，请重新选择文件。");
            Add(destination,original.Text,original.Path);
        }
    }
    public Entry Add(string key,string text,string? path=null,Session? fromPhone=null,string? uploadId=null,
        FolderMap? tree=null,string? wireId=null,Session? expected=null){
        lock(gate){
            fromPhone?.Stop.Token.ThrowIfCancellationRequested();
            expected?.Stop.Token.ThrowIfCancellationRequested();
            if(fromPhone==null&&!Online(key))throw new InvalidOperationException("设备已离线，请重新连接。");
            if(string.IsNullOrWhiteSpace(text)||text.Length>16000)throw new ArgumentException("请输入 1 至 16000 个字符。");
            var native=sessions.Values.FirstOrDefault(s=>s.Key==key)?.Desktop;
            if(tree!=null&&native is {Folders:false})throw new InvalidOperationException("请先将另一台电脑升级到 0.8.0 或更新版本。");
            FileInfo? file=path==null||tree!=null?null:new FileInfo(path);
            var m=new Entry(RandomKey(),DateTime.Now,fromPhone==null,text,path,tree?.Total??file?.Length??0,file?.LastWriteTimeUtc.Ticks??0,uploadId,tree,
                tree!=null&&native==null&&fromPhone==null?"已分享至网页":null);
            File.AppendAllText(Log(key),StoreMessage(m)+Environment.NewLine);
            history[key].Add(m);
            if(tree!=null&&(fromPhone!=null||native!=null))
                Folders[m.Id]=new FolderJob(key,m,wireId??m.Id);
            if(fromPhone==null&&native is {} desktop){
                desktop.Pending.Add(m.Id);
                delivery[m.Id]="发送中";
                desktop.Queue.Writer.TryWrite(m);
            }
            if(fromPhone!=null)Incoming?.Invoke(m,key);
            Changed?.Invoke();
            return m;
        }
    }
    public static string SafeName(string name){
        name=Clean(name);
        foreach(char c in Path.GetInvalidFileNameChars())name=name.Replace(c,'_');
        name=name.TrimEnd('.',' ');
        if(name.Length==0)name="未命名";
        if(name.Length>160)name=name[..120]+"_"+name[^36..];
        if(Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)",RegexOptions.IgnoreCase))name="_"+name;
        if(Regex.IsMatch(name,@"^(desktop\.ini|autorun\.inf)$|\.(lnk|url|scf|library-ms|search-ms|exe|cmd|bat|ps1|msi|scr|vbs|hta|js|reg|com|pif|cpl)$",RegexOptions.IgnoreCase))
            name+=".download";
        return name;
    }
    public async Task Upload(Session s,string original,long length,Stream input,CancellationToken cancel){
        string folder=Options.Folder;
        CheckSpace(folder,length);
        Directory.CreateDirectory(folder);
        var name=SafeName(original);
        var part=Path.Combine(folder,"."+RandomKey()+".part");
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(s.Stop.Token,cancel);
        try{
            await using(var dest=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                await Copy(s.Key,name,false,length,input,dest,linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            CommitUpload(s,part,name,folder,null);
        }finally{if(File.Exists(part))File.Delete(part);}
    }
    void CommitUpload(Session s,string part,string name,string folder,string? uploadId){
        lock(gate){
            s.Stop.Token.ThrowIfCancellationRequested();
            for(int i=0;;i++){
                string final=i==0?name:$"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}";
                // Keep profile metadata separate even if this folder was manually
                // selected as the download location.
                if(string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase)&&
                   SetupActions.Reserved(final))continue;
                string path=Path.Combine(folder,final);
                try{File.Move(part,path);}
                catch(IOException) when(i<9999&&(File.Exists(path)||Directory.Exists(path))){continue;}
                try{Add(s.Key,final,path,s,uploadId);}
                catch{File.Move(path,part);throw;}
                break;
            }
        }
    }
    public async Task Copy(string key,string name,bool outgoing,long length,Stream input,Stream output,CancellationToken ct,long offset=0,long? total=null){
        var transfer=new Transfer(key,name,outgoing,total??length){Done=offset,Initial=offset};
        var id=RandomKey();
        Transfers[id]=transfer;
        var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
        try{
            while(transfer.Done-offset<length){
                int n=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,length-(transfer.Done-offset))),ct);
                if(n==0)throw new EndOfStreamException();
                await output.WriteAsync(buffer.AsMemory(0,n),ct);
                Interlocked.Add(ref transfer.Done,n);
            }
        }finally{
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            Transfers.TryRemove(id,out _);
        }
    }
}
