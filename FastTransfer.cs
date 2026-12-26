using System.Buffers.Binary;
using System.Net.WebSockets;

namespace Huchuan;

// Each entry is a 32-bit manifest index followed by exactly the declared bytes.
// One positive mask acknowledges the successfully committed files in order.
// The upper bits are reserved so negative pause/cancel replies remain distinct.
internal static class SmallBatch
{
    public const int CountLimit=60, FileLimit=Hub.Block-4;
    static readonly int MaxWorkers=Environment.ProcessorCount>=4?2:1;
    static readonly SemaphoreSlim permits=new(MaxWorkers*2);
    public static async Task ParallelIO(int count,int bytes,Func<int,Task> process,CancellationToken ct){
        // Opening many tiny files concurrently increases metadata contention.
        // Overlap the next read batch with the previous write instead.
        int lanes=bytes/count<=64*1024?1:Math.Min(count,MaxWorkers);
        if(lanes==1){
            await permits.WaitAsync(ct);
            try{
                for(int i=0;i<count;i++){ct.ThrowIfCancellationRequested();await process(i);}
            }finally{permits.Release();}
            return;
        }
        await Parallel.ForEachAsync(Enumerable.Range(0,count),
            new ParallelOptions{MaxDegreeOfParallelism=lanes,CancellationToken=ct},
            async (index,token)=>{
                await permits.WaitAsync(token);
                try{await process(index);}
                finally{permits.Release();}
            });
    }
    public static (int Index,int Start,int Length)[] Decode(FolderMap tree,ArraySegment<byte> payload,int count){
        if(count is <1 or >CountLimit||payload.Count>Hub.Block)throw new InvalidDataException();
        var slices=new (int Index,int Start,int Length)[count];
        int pos=0,last=-1;
        for(int n=0;n<count;n++){
            if(payload.Count-pos<4)throw new InvalidDataException();
            int index=BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(pos,4));
            pos+=4;
            if(index<=last||index>=tree.Nodes.Length)throw new InvalidDataException();
            long size=tree.Nodes[index].Size;
            if(size is <0 or >FileLimit||size>payload.Count-pos)throw new InvalidDataException();
            slices[n]=(index,pos,(int)size);
            last=index;pos+=(int)size;
        }
        if(pos!=payload.Count)throw new InvalidDataException();
        return slices;
    }
}

public sealed partial class Hub
{
    internal async Task<long> WriteBatch(Session session,FolderJob job,MemoryStream payload,int count,CancellationToken ct){
        if(job.Key!=session.Key||job.Message.Outgoing||!payload.TryGetBuffer(out var data))throw new InvalidDataException();
        var slices=SmallBatch.Decode(job.Tree,data,count);
        // Validate the entire batch before touching disk. Indices are strictly
        // increasing, so no two workers can write to the same checkpoint.
        await job.Writer.WaitAsync(ct);
        try{
            if(job.Cancelled)return -2;
            if(job.Paused)return -3;
            if(!job.Active)throw new IOException("任务已结束。");
            Directory.CreateDirectory(Path.GetDirectoryName(job.Part(0))!);
            long mask=0;
            await SmallBatch.ParallelIO(count,data.Count,async n=>{
                var (index,start,length)=slices[n];
                try{
                    using var input=new MemoryStream(data.Array!,data.Offset+start,length,false,true);
                    long saved=await WriteLeafCore(job,index,0,input,length,ct,true);
                    if(saved==length)Interlocked.Or(ref mask,1L<<n);
                }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                    job.Failed(index,"写入失败，请检查磁盘空间和文件占用");
                }
            },ct);
            return job.Cancelled?-2:mask;
        }finally{job.Writer.Release();}
    }
}

internal sealed partial class DesktopWire
{
    readonly record struct BatchFile(int Index,int Start,int Length);
    sealed record Batch(int Start,int Next,BatchFile[] Files,int Count,int Bytes);
    async Task<Batch> PrepareBatch(FolderJob job,int first,bool resuming,byte[] buffer,CancellationToken ct){
        var tree=job.Tree.Nodes;
        var slices=new BatchFile[SmallBatch.CountLimit];
        int next=first,used=0,count=0;
        while(next<tree.Length&&count<slices.Length){
            var node=tree[next];
            if(node.Directory||resuming&&job.Complete(next)){next++;continue;}
            if(node.Size>SmallBatch.FileLimit||used+4+node.Size>Hub.Block)break;
            slices[count++]=new(next,used,(int)node.Size);
            used+=4+(int)node.Size;
            next++;
        }
        if(count==0)return new(first,next,slices,0,0);
        job.Current=tree[first].Name;
        await SmallBatch.ParallelIO(count,used,async n=>{
            var (index,start,length)=slices[n];
            try{
                await using var file=tree[index].Open(job.Message.Path!,1);
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(start,4),index);
                await file.ReadExactlyAsync(buffer.AsMemory(start+4,length),ct);
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                slices[n]=new(-1,0,0);
                job.Failed(index,"文件变更或被占用");
            }
        },ct);
        // Do not transmit gaps (which may contain old bytes from the shared pool).
        int ready=0,bytes=0;
        for(int i=0;i<count;i++){
            var s=slices[i];
            if(s.Index<0)continue;
            if(s.Start!=bytes)Buffer.BlockCopy(buffer,s.Start,buffer,bytes,s.Length+4);
            slices[ready++]=s;
            bytes+=s.Length+4;
        }
        return new(first,next,slices,ready,bytes);
    }
    async Task<int> SendBatches(FolderJob job,int first,bool resuming,byte[] buffer,CancellationToken ct){
        // Only descriptors survive SendAsync. Binary data is read straight into
        // one rented buffer and reused even when multiple batches are in flight.
        const int depth=3;
        var pending=new Queue<Batch>(depth);
        var tree=job.Tree.Nodes;
        int cursor=first,retry=int.MaxValue;
        async Task Confirm(){
            var batch=pending.Dequeue();
            long mask=await Receipt(job.WireId,ct);
            if(mask==-3){retry=Math.Min(retry,batch.Start);return;}
            if(mask==-2){job.Cancelled=true;return;}
            if(mask>=1L<<batch.Count)throw new InvalidDataException("无效的批量回执。");
            for(int i=0;i<batch.Count;i++){
                var file=batch.Files[i];
                if(mask>=0&&(mask&(1L<<i))!=0)job.Mark(file.Index,file.Length,true);
                else job.Failed(file.Index,"对方未写入，请重试");
            }
        }
        while(cursor<tree.Length&&tree[cursor].Size<=SmallBatch.FileLimit&&retry==int.MaxValue){
            if(job.Paused||job.Cancelled||!hub.Queued(session,job.Message))break;
            var batch=await PrepareBatch(job,cursor,resuming,buffer,ct);
            if(!direct()){hub.EndSession(session);break;}
            if(job.Paused||job.Cancelled||!hub.Queued(session,job.Message))break;
            cursor=batch.Next;
            if(batch.Count==0)continue;
            Interlocked.Increment(ref expected);
            await Control(new("batch",job.WireId,Size:batch.Count),ct);
            await Write(buffer.AsMemory(0,batch.Bytes),WebSocketMessageType.Binary,ct);
            pending.Enqueue(batch);
            if(pending.Count==depth)await Confirm();
        }
        while(pending.Count>0)await Confirm();
        if(retry!=int.MaxValue){await Task.Delay(250,ct);return retry;}
        return cursor;
    }

    // The WebSocket guarantees order. Reuse the buffer once SendAsync finishes,
    // while up to Window receipts are still outstanding. Only confirmed offsets
    // are reflected in progress. Drain in-flight replies even on a local read error.
    async Task<long> SendBlocks(FileStream input,byte[] buffer,string id,long at,long total,
        Func<bool> ready,FolderJob? job,Action<long> confirmed,CancellationToken ct){
        int depth=state.Fast?Window:1;
        long sent=at,status=0;
        var pending=new Queue<long>(depth);
        async Task DrainOne(){
            long end=pending.Dequeue(),actual=await Receipt(id,ct);
            if(status<0)return;
            if(actual!=end){status=actual is -2 or -3?actual:-1;return;}
            at=end;confirmed(at);
        }
        while(sent<total&&status>=0&&ready()){
            if(job?.Paused==true){
                while(pending.Count!=0)await DrainOne();
                await Task.Delay(150,ct);continue;
            }
            int length=(int)Math.Min(Hub.Block,total-sent);
            try{await input.ReadExactlyAsync(buffer.AsMemory(0,length),ct);}
            catch(IOException){
                while(pending.Count!=0)await DrainOne();
                throw;
            }
            if(!ready())break;
            Interlocked.Increment(ref expected);
            await Write(buffer.AsMemory(0,length),WebSocketMessageType.Binary,ct);
            sent+=length;
            pending.Enqueue(sent);
            if(pending.Count==depth)await DrainOne();
        }
        while(pending.Count!=0)await DrainOne();
        return status<0?status:at;
    }
}
