using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Huchuan;

// Only relative names and file metadata travel in a manifest. Never enumerate the
// source again to serve a download after the user has confirmed that manifest.
public record FolderNode(string Name,long Size,long Modified=0)
{
    [JsonIgnore] public bool Directory=>Size==-1;
    public string Resolve(string root){
        var path=Path.GetFullPath(Name,root);
        string prefix=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))+Path.DirectorySeparatorChar;
        if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("目录范围无效。");
        for(var dir=Path.GetDirectoryName(path);dir!=null;dir=Path.GetDirectoryName(dir)){
            if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))throw new IOException("不能经过目录链接。");
            if(string.Equals(dir,Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase))break;
        }
        return path;
    }
    public FileStream Open(string root,int bufferSize=131072){
        string path=Resolve(root);
        var info=new FileInfo(path);
        if(Directory||!info.Exists||info.Attributes.HasFlag(FileAttributes.ReparsePoint)||
           info.Length!=Size||info.LastWriteTimeUtc.Ticks!=Modified)throw new IOException("文件已变更，请重新选择。");
        return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,bufferSize,true);
    }
}

public record FolderMap(FolderNode[] Nodes)
{
    public const int MaxBytes=16*1024*1024, MaxItems=100000;
    [JsonIgnore] public long Total=>Nodes.Sum(n=>Math.Max(0,n.Size));
    [JsonIgnore] public int Files=>Nodes.Count(n=>!n.Directory);

    public FolderMap Validate(bool receiving){
        if(Nodes==null||Nodes.Length>MaxItems)throw new InvalidDataException("文件夹最多支持十万项。");
        var paths=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
        var result=new FolderNode[Nodes.Length];
        long total=0;
        for(int i=0;i<Nodes.Length;i++){
            var n=Nodes[i];
            if(n?.Name is not {Length:>0 and <=2048}||n.Size is < -1 or > (1L<<42)||
               n.Modified<0||n.Modified>DateTime.MaxValue.Ticks||(total+=Math.Max(0,n.Size))>1L<<42)
                throw new InvalidDataException("目录清单或文件大小无效。");
            int slash=n.Name.LastIndexOf('/');
            if(slash>=0&&!paths.GetValueOrDefault(n.Name[..slash]))throw new InvalidDataException("缺少有效的上级目录。");
            string name=n.Name[(slash+1)..];
            if(name.Length is 0 or >255||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||
               name!=Hub.Clean(name)||name.EndsWith('.')||name.Equals(".huchuan-parts",StringComparison.OrdinalIgnoreCase)||
               Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)",RegexOptions.IgnoreCase))
                throw new InvalidDataException("目录中有不支持的名称。");
            if(receiving&&!n.Directory)n=n with{Name=n.Name[..(slash+1)]+Hub.SafeName(name)};
            if(!paths.TryAdd(n.Name,n.Directory))throw new InvalidDataException("有文件名重复或安全重命名后冲突。");
            result[i]=n;
        }
        return new(result);
    }
}

public sealed class FolderJob
{
    public string Key {get;}
    public string WireId {get;}
    public Entry Message {get;}
    public FolderMap Tree=>Message.Tree!;
    public readonly int Count;
    public readonly TransferRates Rates=new();
    readonly long[] offsets;
    readonly bool[] saved;
    readonly ConcurrentDictionary<int,string> errors=new();
    public string? ErrorAt(int index)=>errors.GetValueOrDefault(index);
    internal readonly SemaphoreSlim Writer=new(1);
    internal readonly string Temp=Guid.NewGuid().ToString("N");
    public volatile bool Paused,Cancelled;
    public volatile string? Result;
    public volatile string Current="";
    public volatile bool Started;
    public int Finished;
    public long Bytes;
    public bool Active=>Result==null;
    public readonly System.Diagnostics.Stopwatch Clock=System.Diagnostics.Stopwatch.StartNew();
    public FolderJob(string key,Entry m,string wireId){
        Key=key;Message=m;WireId=wireId;
        Count=Tree.Files;
        offsets=new long[Tree.Nodes.Length];saved=new bool[offsets.Length];
    }
    public string Status=>Result??(Cancelled?"正在取消":Paused?"已暂停":!Started?"等待传输":Message.Outgoing?"发送中":"接收中");
    internal long Offset(int i)=>offsets[i];
    public bool Complete(int i)=>saved[i];
    internal void ResetCheckpoints(){
        Array.Clear(saved);Array.Clear(offsets);errors.Clear();
        Interlocked.Exchange(ref Finished,0);Interlocked.Exchange(ref Bytes,0);
    }
    public void Mark(int i,long at,bool complete){
        if(!complete&&saved[i]){saved[i]=false;Interlocked.Decrement(ref Finished);}
        Interlocked.Add(ref Bytes,at-offsets[i]);offsets[i]=at;
        if(complete&&!saved[i]){saved[i]=true;Interlocked.Increment(ref Finished);errors.TryRemove(i,out _);}
    }
    public void Failed(int i,string error)=>errors[i]=error;
    public void Stop(string reason){Result=reason;Clock.Stop();}
    internal void Resume(){Paused=Cancelled=false;Clock.Start();Result=null;}
    internal string Part(int index)=>Path.Combine(Path.GetDirectoryName(Message.Path!)!,".huchuan-parts",Temp+index.ToString("X8").PadLeft(32,'0')+".part");
}

public sealed partial class Hub
{
    public readonly ConcurrentDictionary<string,FolderJob> Folders=new();
    internal FolderMap? WebFolder(Session session,string id){
        lock(gate)return session.Stop.IsCancellationRequested?null:
            history[session.Key].Skip(session.Start).FirstOrDefault(m=>m.Id==id&&m.Outgoing)?.Tree;
    }
    public event Action<string,bool>? DraftResult;
    public Func<string,string,int,long,CancellationToken,Task<bool>>? ApproveFolder;
    readonly SemaphoreSlim admission=new(1);
    public FolderMap ScanFolder(string folder,CancellationToken ct){
        var source=new DirectoryInfo(folder);
        bool Private(DirectoryInfo d)=>d.FullName.Equals(root,StringComparison.OrdinalIgnoreCase)||
            d.Name.Equals("Huchuan.Data",StringComparison.OrdinalIgnoreCase)||
            d.Name.Equals(".huchuan-parts",StringComparison.OrdinalIgnoreCase);
        if(source.Parent==null||Private(source)||source.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("请选择普通文件夹，不能发送整个磁盘、数据目录或目录链接。");
        List<FolderNode> list=new();
        void Visit(DirectoryInfo dir,string prefix){
            foreach(var f in dir.EnumerateFileSystemInfos()){
                ct.ThrowIfCancellationRequested();
                if(f.Attributes.HasFlag(FileAttributes.ReparsePoint)||f is DirectoryInfo sub&&Private(sub))continue;
                if(list.Count>=FolderMap.MaxItems)throw new IOException("文件夹最多支持十万项。");
                string path=prefix+f.Name;
                if(f is DirectoryInfo child){
                    list.Add(new(path,-1));Visit(child,path+"/");
                }else list.Add(new(path,((FileInfo)f).Length,f.LastWriteTimeUtc.Ticks));
            }
        }
        Visit(source,"");
        var tree=new FolderMap(list.ToArray()).Validate(false);
        tree.Validate(true);
        if(JsonSerializer.SerializeToUtf8Bytes(tree).Length>FolderMap.MaxBytes-4096)throw new IOException("文件清单太大，请分批发送。");
        return tree;
    }
    public Session Connected(string key){
        lock(gate)return Online(key)?sessions.Values.First(s=>s.Key==key):throw new InvalidOperationException("设备已离线，请重新连接。");
    }
    public Entry SendFolder(string path,FolderMap map,Session to){
        var dir=new DirectoryInfo(path);
        if(!dir.Exists)throw new DirectoryNotFoundException("找不到原文件夹。");
        return Add(to.Key,dir.Name,dir.FullName,tree:map,expected:to);
    }
    internal FolderJob? Inbound(Session session,string id)=>Folders.Values.FirstOrDefault(j=>
        !j.Message.Outgoing&&j.Key==session.Key&&j.WireId==id);
    static void CheckSpace(string folder,long size){
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
        if(drive.AvailableFreeSpace<size)throw new IOException("接收磁盘的剩余空间不足。");
    }
    static string NewDirectory(string parent,string name){
        Directory.CreateDirectory(parent);
        // Rename a new, empty sibling without merging into existing user files.
        string empty=Path.Combine(parent,"."+Guid.NewGuid().ToString("N")+".tmp");
        Directory.CreateDirectory(empty);
        try{
            for(int n=0;;n++){
                string target=Path.Combine(parent,n==0?name:$"{name} ({n})");
                if(n>9999)throw new IOException("同名目录太多。");
                if(File.Exists(target)||Directory.Exists(target))continue;
                try{Directory.Move(empty,target);return target;}
                catch(IOException) when(File.Exists(target)||Directory.Exists(target)){}
            }
        }finally{if(Directory.Exists(empty))Directory.Delete(empty);}
    }
    internal async Task<FolderJob> OfferFolder(Session session,string id,string name,FolderMap manifest,CancellationToken ct){
        if(!Regex.IsMatch(id,@"\A[A-F0-9]{48}\z")||name.Length is 0 or >255)throw new InvalidDataException();
        var map=manifest.Validate(true);
        string safe=SafeName(name);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,session.Stop.Token);
        await admission.WaitAsync(linked.Token);
        try{
            if(Inbound(session,id) is {} prior){
                if(!map.Nodes.SequenceEqual(prior.Tree.Nodes)||prior.Cancelled)throw new InvalidDataException("任务已取消或清单已更改。");
                if(prior.Finished<prior.Count&&!prior.Active)prior.Resume();
                return prior;
            }
            string parent=Options.Folder;
            if(safe.Equals(".huchuan-parts",StringComparison.OrdinalIgnoreCase)||SetupActions.Reserved(safe))safe="_"+safe;
            CheckSpace(parent,map.Total);
            if(Options.ConfirmFolderMB>=0&&map.Total>=Options.ConfirmFolderMB*1048576L){
                string peer;
                lock(gate)peer=peers[session.Key].Name;
                if(ApproveFolder==null||!await ApproveFolder(peer,safe,map.Files,map.Total,linked.Token))
                    throw new UnauthorizedAccessException("对方拒绝接收。");
            }
            linked.Token.ThrowIfCancellationRequested();
            CheckSpace(parent,map.Total);
            string target=NewDirectory(parent,safe);
            foreach(var node in map.Nodes.Where(n=>n.Directory)){
                linked.Token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(node.Resolve(target));
            }
            var entry=Add(session.Key,Path.GetFileName(target),target,session,tree:map,wireId:id);
            var job=Folders[entry.Id];
            job.Started=true;
            return job;
        }finally{admission.Release();}
    }
    // A null body queries the file checkpoint. One writer at a time per job;
    // only a fully written file is moved to its visible final name.
    internal async Task<long> WriteLeaf(Session session,FolderJob job,int index,long at,Stream? body,long count,CancellationToken ct){
        if(index<0||index>=job.Tree.Nodes.Length||job.Tree.Nodes[index].Directory||
            job.Key!=session.Key||job.Message.Outgoing)throw new InvalidDataException();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,session.Stop.Token);
        var token=linked.Token;
        await job.Writer.WaitAsync(token);
        try{return await WriteLeafCore(job,index,at,body,count,token,false);}
        finally{job.Writer.Release();}
    }
    static async Task<long> WriteLeafCore(FolderJob job,int index,long at,Stream? body,long count,CancellationToken token,bool batched){
        bool opened=false;
        try{
            if(job.Cancelled)return -2;
            if(!batched&&job.Paused)return -3;
            var node=job.Tree.Nodes[index];
            if(job.Complete(index))return node.Size;
            if(!job.Active)throw new IOException("任务已结束。");
            job.Current=node.Name;
            long offset=job.Offset(index);
            if(body==null&&node.Size!=0)return offset;
            if(at!=offset||count!=Math.Min(Block,node.Size-at))throw new InvalidDataException("文件分块不匹配。");
            string target=node.Resolve(job.Message.Path!);
            string part=job.Part(index);
            string scratch=Path.GetDirectoryName(part)!;
            if(!batched)Directory.CreateDirectory(scratch);
            if(File.GetAttributes(scratch).HasFlag(FileAttributes.ReparsePoint))throw new IOException();
            if(offset>0&&File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))throw new IOException();
            await using(var sink=new FileStream(part,offset==0?FileMode.CreateNew:FileMode.Open,FileAccess.Write,FileShare.None,batched?1:131072,true)){
                if(sink.Length!=offset)throw new IOException("暂存文件已变动。");
                opened=true;
                sink.Position=offset;
                if(body!=null){
                    await body.CopyToAsync(sink,131072,token);
                    if(sink.Length!=offset+count)throw new IOException("分块长度无效。");
                }
                if(batched&&node.Modified>0)
                    File.SetLastWriteTimeUtc(sink.SafeFileHandle,new DateTime(node.Modified,DateTimeKind.Utc));
            }
            bool done=offset+count==node.Size;
            if(done){
                if(!batched&&node.Modified>0)File.SetLastWriteTimeUtc(part,new DateTime(node.Modified,DateTimeKind.Utc));
                File.Move(part,target);
            }
            job.Mark(index,offset+count,done);
            return offset+count;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException){
            job.Failed(index,"写入中断或文件被占用");
            if(opened){
                try{
                    string part=job.Part(index);
                    if(File.Exists(part)&&!File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)&&
                       !File.GetAttributes(Path.GetDirectoryName(part)!).HasFlag(FileAttributes.ReparsePoint)){
                        if(job.Offset(index)==0)File.Delete(part);
                        else{using var reset=File.OpenWrite(part);reset.SetLength(job.Offset(index));}
                    }
                }catch(IOException){}catch(UnauthorizedAccessException){}
            }
            throw;
        }
    }
    internal bool EndFolder(FolderJob job,string? problem=null){
        lock(gate){
            bool ok=!job.Cancelled&&problem==null&&job.Count==job.Finished;
            job.Stop(job.Cancelled?"已取消":problem??(ok?(job.Message.Outgoing?"已送达":"已接收"):$"{job.Count-job.Finished} 个文件未完成"));
            var log=history[job.Key];
            int at=log.FindIndex(m=>m.Id==job.Message.Id);
            if(at>=0){
                log[at]=log[at] with{FolderResult=job.Result};
                string path=Log(job.Key);
                File.WriteAllLines(path+".new",log.Select(StoreMessage));
                File.Move(path+".new",path,true);
            }
            DeliveryRevision++;Changed?.Invoke();
            return ok;
        }
    }
    public void RetryFolder(FolderJob job){
        lock(gate){
            var session=Connected(job.Key);
            if(!job.Message.Outgoing||job.Active||session.Desktop is not {Folders:true} pc||
                !history[job.Key].Any(m=>m.Id==job.Message.Id)||!pc.Pending.Add(job.Message.Id))
                throw new InvalidOperationException("暂不能重试，请检查两端连接状态。");
            job.Resume();
            delivery[job.Message.Id]="发送中";
            pc.Queue.Writer.TryWrite(job.Message);
            DeliveryRevision++;Changed?.Invoke();
        }
    }
    public async Task WriteArchive(Entry file,Stream dest,CancellationToken ct){
        await using var zip=new ZipArchive(dest,ZipArchiveMode.Create,true,System.Text.Encoding.UTF8);
        foreach(var node in file.Tree!.Nodes){
            ct.ThrowIfCancellationRequested();
            var entry=zip.CreateEntry(file.Text+"/"+node.Name+(node.Directory?"/":""),CompressionLevel.NoCompression);
            if(node.Directory){
                await using var empty=await entry.OpenAsync(ct);
                continue;
            }
            await using var input=node.Open(file.Path!);
            var modified=new DateTime(node.Modified,DateTimeKind.Utc).ToLocalTime();
            if(modified.Year is >=1980 and <=2107)entry.LastWriteTime=modified;
            await using var output=await entry.OpenAsync(ct);
            await input.CopyToAsync(output,131072,ct);
        }
    }
}
