using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Huchuan;

public sealed partial class Hub
{
    public Entry[] DeleteRecords(string key,ISet<string> ids){
        lock(gate){
            var log=history[key];
            var removed=log.Where(m=>ids.Contains(m.Id)).ToArray();
            if(removed.Length==0)return [];
            var keep=log.Where(m=>!ids.Contains(m.Id)).ToList();
            var path=Log(key);
            File.WriteAllLines(path+".new",keep.Select(StoreMessage));
            File.Move(path+".new",path,true);
            foreach(var s in sessions.Values.Where(s=>s.Key==key)){
                if(s.Desktop is {} pc)pc.Pending.ExceptWith(ids);
                var before=log.Take(s.Start).Count(m=>ids.Contains(m.Id));
                s.Start-=before;
                if(before!=removed.Length)s.Revision++;
            }
            foreach(var ticket in tickets.Where(kv=>kv.Value.Session.Key==key&&ids.Contains(kv.Value.File.Id)).ToArray())
                tickets.Remove(ticket.Key);
            history[key]=keep;
            foreach(string id in ids){
                delivery.Remove(id);
                DraftResult?.Invoke(id,true);
                if(Folders.TryRemove(id,out var task))task.Cancelled=true;
            }
            Changed?.Invoke();
            return removed;
        }
    }
    public bool StillReferenced(string path){
        lock(gate)return history.Values.Any(log=>log.Any(m=>StringComparer.OrdinalIgnoreCase.Equals(path,m.Path)));
    }

    public const int Block=4*1024*1024;
    readonly ConcurrentDictionary<string,byte> writing=new();
    static string PartFolder(string folder)=>Path.Combine(folder,".huchuan-parts");
    void CleanPartialFiles(){
        var directory=PartFolder(Options.Folder);
        try{
            if(!Directory.Exists(directory)||File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))return;
            foreach(var p in Directory.EnumerateFiles(directory,"*.part")){
                if(Regex.IsMatch(Path.GetFileName(p),@"^[A-F0-9]{64}\.part$")&&File.GetLastWriteTimeUtc(p)<DateTime.UtcNow.AddDays(-2))
                    File.Delete(p);
            }
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
    }
    public async Task<long> Part(Session s,string id,string original,long total,long offset,Stream? input,long count,CancellationToken cancel,bool discard=false){
        if(!Regex.IsMatch(id,@"\A[a-f0-9]{48}\z")||total<=0||total>1L<<42||offset<0||offset>=total||offset%Block!=0||
            (input!=null&&count!=Math.Min(Block,total-offset)))throw new BadHttpRequestException("分块参数无效");
        var name=SafeName(original);
        var job=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{s.Key}/{id}/{total}/{name}")));
        if(!writing.TryAdd(job,0))throw new BadHttpRequestException("文件正在写入",409);
        try{
            lock(gate){
                if(history[s.Key].Any(m=>m.UploadId==job))return total;
            }
            string folder=Options.Folder,parts=PartFolder(folder);
            Directory.CreateDirectory(parts);
            if(File.GetAttributes(parts).HasFlag(FileAttributes.ReparsePoint))throw new IOException("无效暂存目录");
            string path=Path.Combine(parts,job+".part");
            if(discard){File.Delete(path);return 0;}
            var info=new FileInfo(path);
            if(info.Exists&&info.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException("无效暂存文件");
            long done=info.Exists?info.Length:0;
            if(done==total){CommitUpload(s,path,name,folder,job);return total;}
            // Unfinished blocks are not checkpoints, even if the last process crashed.
            done-=done%Block;
            if(input==null||offset==0)CheckSpace(folder,total-done);
            if(input==null)return done;
            if(done!=offset)throw new BadHttpRequestException("请重新同步进度",409);
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancel,s.Stop.Token);
            await using(var dest=new FileStream(path,FileMode.OpenOrCreate,FileAccess.Write,FileShare.None,131072,true)){
                dest.SetLength(done);dest.Position=done;
                try{
                    if(s.Desktop!=null&&input is MemoryStream data&&data.Length-data.Position==count)
                        await data.CopyToAsync(dest,linked.Token);
                    else await Copy(s.Key,name,false,count,input,dest,linked.Token,done,total);
                    await dest.FlushAsync(linked.Token);
                }catch{dest.SetLength(done);throw;}
            }
            if(done+count==total)CommitUpload(s,path,name,folder,job);
            return done+count;
        }finally{writing.TryRemove(job,out _);}
    }

    public string Pack(string folder,CancellationToken token){
        var source=new DirectoryInfo(folder);
        if(source.Parent==null||source.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("请选择普通文件夹，不能直接打包整个磁盘或目录链接。");
        var cache=Path.Combine(root,"Packages");
        if(source.FullName.StartsWith(cache+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
            ||source.FullName.Equals(cache,StringComparison.OrdinalIgnoreCase))
            throw new IOException("不能重复打包互传的缓存目录。");
        string name=source.Name;
        string target=Path.Combine(cache,Guid.NewGuid().ToString("N"),name+".zip");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try{
            using(var zip=ZipFile.Open(target,ZipArchiveMode.Create,Encoding.UTF8)){
                void Visit(DirectoryInfo current,string prefix){
                    zip.CreateEntry(prefix+"/");
                    foreach(var item in current.EnumerateFileSystemInfos()){
                        token.ThrowIfCancellationRequested();
                        if(item.Attributes.HasFlag(FileAttributes.ReparsePoint)||
                            item.FullName.Equals(root,StringComparison.OrdinalIgnoreCase)||
                            item.Name.Equals(".huchuan-parts",StringComparison.OrdinalIgnoreCase))continue;
                        var entry=prefix+"/"+item.Name;
                        if(item is DirectoryInfo sub){Visit(sub,entry);continue;}
                        using var input=File.OpenRead(item.FullName);
                        var member=zip.CreateEntry(entry,CompressionLevel.Fastest);
                        if(item.LastWriteTime.Year is >=1980 and <=2107)member.LastWriteTime=item.LastWriteTime;
                        using var sink=member.Open();
                        input.CopyToAsync(sink,131072,token).GetAwaiter().GetResult();
                    }
                }
                Visit(source,name);
            }
            return target;
        }catch{File.Delete(target);throw;}
    }
    public void ReleasePackage(string path){
        var dir=Path.GetDirectoryName(path);
        if(dir==null||!Guid.TryParseExact(Path.GetFileName(dir),"N",out _)||
           !string.Equals(Path.GetDirectoryName(dir),Path.Combine(root,"Packages"),StringComparison.OrdinalIgnoreCase)||
           !path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)||StillReferenced(path))return;
        try{File.Delete(path);Directory.Delete(dir,false);}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
    }
}
