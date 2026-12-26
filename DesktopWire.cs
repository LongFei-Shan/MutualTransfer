using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Huchuan;

// The two directions share one ordered WebSocket. Each has a separate bounded
// queue of receipts. Only explicitly sent entries enter the session queue.
internal sealed partial class DesktopWire(Hub hub,Session session,WebSocket socket,Func<bool> direct)
{
    record Frame(string Kind,string Id,string? Text=null,long Size=0,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]FolderMap? Tree=null);
    readonly DesktopState state=session.Desktop!;
    readonly SemaphoreSlim sending=new(1);
    const int Window=4;
    readonly System.Threading.Channels.Channel<Frame> replies=System.Threading.Channels.Channel.CreateBounded<Frame>(Window);
    readonly System.Threading.Channels.Channel<Frame> outboundReplies=System.Threading.Channels.Channel.CreateBounded<Frame>(Window*2);
    int expected;
    Frame? inbound;
    FolderJob? folder;
    readonly string receiveProgressId=Guid.NewGuid().ToString("N");
    Transfer? receivingFile;
    Task approval=Task.CompletedTask;
    long received;

    public async Task Run(CancellationToken transport){
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(transport,session.Stop.Token);
        var send=Produce(stop.Token);
        var read=Consume(stop.Token);
        var check=Monitor(stop.Token);
        var receipts=WriteReceipts(stop.Token);
        await Task.WhenAny(send,read,check,receipts);
        stop.Cancel();
        socket.Abort();
        try{
            try{await Task.WhenAll(send,read,check,receipts);}
            finally{await approval;}
        }
        catch(Exception e) when(e is OperationCanceledException or WebSocketException or IOException or TimeoutException
            or System.Threading.Channels.ChannelClosedException or ObjectDisposedException){}
        finally{ClearProgress();hub.Detach(session);}
    }
    void ClearProgress(){
        if(receivingFile==null)return;
        hub.Transfers.TryRemove(receiveProgressId,out _);
        receivingFile=null;
    }
    // Never block a read waiting for a write lock: both peers can have a
    // multi-megabyte send filling the socket at the same time.
    async Task WriteReceipts(CancellationToken ct){
        await foreach(var ack in outboundReplies.Reader.ReadAllAsync(ct))await Control(ack,ct);
    }
    void Acknowledge(Frame ack){
        if(!outboundReplies.Writer.TryWrite(ack))throw new InvalidDataException("待确认消息过多。");
    }
    async Task Monitor(CancellationToken ct){
        while(!ct.IsCancellationRequested){
            await Task.Delay(1500,ct);
            if(!direct()){hub.EndSession(session);return;}
        }
    }
    async Task Write(ReadOnlyMemory<byte> data,WebSocketMessageType kind,CancellationToken ct){
        await sending.WaitAsync(ct);
        try{await socket.SendAsync(data,kind,true,ct);}
        finally{sending.Release();}
    }
    Task Control(Frame frame,CancellationToken ct)=>Write(JsonSerializer.SerializeToUtf8Bytes(frame),WebSocketMessageType.Text,ct);
    async Task<long> Receipt(string id,CancellationToken ct){
        var result=await replies.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(150),ct);
        if(result.Id!=id)throw new InvalidDataException("消息确认不匹配。");
        return result.Kind=="ok"?result.Size:-1;
    }
    async Task<long> Exchange(string id,Frame? frame,ReadOnlyMemory<byte> data,CancellationToken ct){
        Interlocked.Increment(ref expected);
        if(frame!=null)await Control(frame,ct);
        if(frame==null||data.Length!=0)await Write(data,WebSocketMessageType.Binary,ct);
        return await Receipt(id,ct);
    }
    async Task Produce(CancellationToken ct){
        while(!ct.IsCancellationRequested){
            var item=state.Current??=await state.Queue.Reader.ReadAsync(ct);
            if(!hub.Queued(session,item)){state.Current=null;continue;}
            bool ok=false;
            try{
                if(!direct()){hub.EndSession(session);return;}
                ok=item.Tree!=null?await SendFolder(item,ct):item.File?await SendFile(item,ct):
                    await Exchange(item.Id,new("text",item.Id,item.Text),default,ct)==0;
            }catch(UnauthorizedAccessException){}
            catch(IOException) when(item.File&&socket.State==WebSocketState.Open&&!ct.IsCancellationRequested){}
            hub.Delivered(session,item,ok);
            state.Current=null;
        }
    }
    async Task<bool> SendFolder(Entry item,CancellationToken ct){
        if(!hub.Folders.TryGetValue(item.Id,out var job))return false;
        job.Started=true;
        bool Ready()=>hub.Queued(session,item)&&!job.Cancelled&&direct();
        async Task<bool> Wait(){
            while(job.Paused&&Ready())await Task.Delay(150,ct);
            return Ready();
        }
        if(!await Wait()){job.Cancelled=true;return hub.EndFolder(job);}
        job.Current="等待对方接收";
        long start=await Exchange(item.Id,new("folder",item.Id,item.Text,Tree:item.Tree),default,ct);
        if(start<0)return hub.EndFolder(job,"对方未接收，请检查权限或剩余空间");
        if(start==0)job.ResetCheckpoints();
        var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(Hub.Block);
        try{
            for(int i=0;i<job.Tree.Nodes.Length&&await Wait();i++){
                var node=job.Tree.Nodes[i];
                if(node.Directory||start==1&&job.Complete(i))continue;
                if(state.Fast&&node.Size<=SmallBatch.FileLimit){
                    int next=await SendBatches(job,i,start==1,buffer,ct);
                    i=next-1;
                    continue;
                }
                job.Current=node.Name;
                try{
                    // Validate the original even for a zero-byte file before creating it remotely.
                    await using var input=node.Open(item.Path!);
                    long at=await Exchange(item.Id,new("leaf",item.Id,Size:i),default,ct);
                    if(at==-2){job.Cancelled=true;break;}
                    if(at==-3){await Task.Delay(400,ct);i--;continue;}
                    if(at<0||at>node.Size)throw new IOException();
                    job.Mark(i,at,at==node.Size);
                    if(at==node.Size)continue;
                    input.Position=at;
                    int index=i;
                    long resultAt=await SendBlocks(input,buffer,item.Id,at,node.Size,Ready,job,
                        position=>job.Mark(index,position,position==node.Size),ct);
                    if(resultAt==-2){job.Cancelled=true;break;}
                    if(resultAt==-3){await Task.Delay(250,ct);i--;continue;}
                    if(resultAt!=node.Size)throw new IOException();
                }catch(Exception e) when((e is IOException or UnauthorizedAccessException)&&
                    socket.State==WebSocketState.Open&&!ct.IsCancellationRequested){
                    job.Failed(i,"文件已变更、被占用或对方写入失败");
                }
            }
            if(!Ready())job.Cancelled=true;
            long result=await Exchange(item.Id,new(job.Cancelled?"cancel-folder":"finish",item.Id),default,ct);
            return hub.EndFolder(job,result<0&&job.Finished==job.Count?"未确认送达":null);
        }finally{System.Buffers.ArrayPool<byte>.Shared.Return(buffer);}
    }
    async Task<long> ReceiveFolder(Frame msg,MemoryStream? body,CancellationToken ct){
        if(msg.Kind=="folder"){
            if(msg.Tree==null||msg.Text==null)throw new InvalidDataException();
            var existing=hub.Inbound(session,msg.Id);
            folder=await hub.OfferFolder(session,msg.Id,msg.Text,msg.Tree,ct);
            return existing==null?0:1;
        }
        if(folder==null||msg.Id!=folder.WireId)throw new InvalidDataException();
        if(msg.Kind is "finish" or "cancel-folder"){
            if(msg.Kind=="cancel-folder")folder.Cancelled=true;
            bool done=hub.EndFolder(folder);
            folder=null;
            return done?0:-1;
        }
        if(msg.Size<0||msg.Size>=folder.Tree.Nodes.Length)throw new InvalidDataException();
        int index=(int)msg.Size;
        long doneAt=await hub.WriteLeaf(session,folder,index,received,body,body?.Length??0,ct);
        if(doneAt>=0&&doneAt<folder.Tree.Nodes[index].Size){inbound=msg;received=doneAt;}
        else inbound=null;
        return doneAt;
    }
    async Task<bool> SendFile(Entry item,CancellationToken ct){
        await using var input=new FileStream(item.Path!,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        if(!item.Matches(new FileInfo(item.Path!)))return false;
        long at=await Exchange(item.Id,new("file",item.Id,item.Text,item.Size),default,ct);
        if(at<0||at>item.Size||(at!=item.Size&&at%Hub.Block!=0))return false;
        if(at==item.Size)return true;
        input.Position=at;
        var progress=new Transfer(session.Key,item.Text,true,item.Size){Initial=at,Done=at};
        hub.Transfers[item.Id]=progress;
        var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(item.Size,Hub.Block));
        try{
            return await SendBlocks(input,buffer,item.Id,at,item.Size,()=>hub.Queued(session,item)&&direct(),null,
                position=>Interlocked.Exchange(ref progress.Done,position),ct)==item.Size;
        }finally{
            hub.Transfers.TryRemove(item.Id,out _);
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
    async Task Consume(CancellationToken ct){
        byte[] buffer=new byte[65536];
        while(!ct.IsCancellationRequested){
            var part=await socket.ReceiveAsync(buffer.AsMemory(),ct);
            if(part.MessageType==WebSocketMessageType.Close)return;
            if(part.MessageType==WebSocketMessageType.Binary){
                if(inbound==null)throw new InvalidDataException("意外的二进制数据。");
                byte[] bytes=part.EndOfMessage?buffer:System.Buffers.ArrayPool<byte>.Shared.Rent(Hub.Block);
                try{
                    int length=part.Count;
                    if(bytes!=buffer)buffer.AsSpan(0,length).CopyTo(bytes);
                    while(!part.EndOfMessage){
                        if(length>=Hub.Block)throw new InvalidDataException();
                        part=await socket.ReceiveAsync(bytes.AsMemory(length,Hub.Block-length),ct);
                        if(part.MessageType==WebSocketMessageType.Close)return;
                        length+=part.Count;
                    }
                    if(!direct()){hub.EndSession(session);return;}
                    using var data=new MemoryStream(bytes,0,length,false,true);
                    await Respond(inbound,data,ct);
                }finally{if(bytes!=buffer)System.Buffers.ArrayPool<byte>.Shared.Return(bytes);}
                continue;
            }
            Frame? msg;
            if(part.EndOfMessage)msg=JsonSerializer.Deserialize<Frame>(buffer.AsSpan(0,part.Count));
            else{
                using var packet=new MemoryStream();
                packet.Write(buffer,0,part.Count);
                while(!part.EndOfMessage){
                    part=await socket.ReceiveAsync(buffer.AsMemory(),ct);
                    if(part.MessageType==WebSocketMessageType.Close)return;
                    if(packet.Length+part.Count>FolderMap.MaxBytes)throw new InvalidDataException();
                    packet.Write(buffer,0,part.Count);
                }
                msg=JsonSerializer.Deserialize<Frame>(packet.GetBuffer().AsSpan(0,(int)packet.Length));
            }
            if(!direct()){hub.EndSession(session);return;}
            if(msg?.Id==null||!Regex.IsMatch(msg.Id,@"\A[A-F0-9]{48}\z"))throw new InvalidDataException();
            if(msg.Kind is "ok" or "reject"){
                if(Interlocked.Decrement(ref expected)<0||!replies.Writer.TryWrite(msg))throw new InvalidDataException();
                continue;
            }
            // Approval can wait for a human. Keep reading WebSocket heartbeats
            // and delivery receipts for the opposite direction in the meantime.
            await approval;
            ClearProgress();
            if(msg.Kind=="batch"){
                if(!state.Fast||folder==null||msg.Id!=folder.WireId||msg.Size is <1 or >SmallBatch.CountLimit)
                    throw new InvalidDataException("无效批次。");
                inbound=msg;
                continue;
            }
            if(msg.Kind=="folder")approval=Respond(msg,null,ct);
            else await Respond(msg,null,ct);
        }
    }
    async Task Respond(Frame msg,MemoryStream? bytes,CancellationToken ct){
        long done;
        try{done=await ReceiveEntry(msg,bytes,ct);}
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException){
            ClearProgress();
            inbound=bytes!=null&&state.Fast?new("skip",msg.Id,Size:-1):null;
            Acknowledge(new("reject",msg.Id));
            return;
        }
        if(bytes!=null&&done<0&&state.Fast)inbound=new("skip",msg.Id,Size:done);
        Acknowledge(new("ok",msg.Id,Size:done));
    }
    async Task<long> ReceiveEntry(Frame msg,MemoryStream? bytes,CancellationToken ct){
        if(bytes==null){inbound=null;received=0;}
        if(bytes!=null&&msg.Kind=="skip")return msg.Size;
        if(bytes!=null&&msg.Kind=="batch"){
            inbound=null;
            return await hub.WriteBatch(session,folder!,bytes,(int)msg.Size,ct);
        }
        if(msg.Kind is "folder" or "leaf" or "finish" or "cancel-folder")return await ReceiveFolder(msg,bytes,ct);
        if(msg.Text==null||msg.Kind is not ("file" or "text"))throw new InvalidDataException();
        if(hub.Received(session,msg.Id))return msg.Size;
        if(msg.Kind=="text"){
            hub.Add(session.Key,msg.Text,null,session);
        }else{
            if(msg.Size is <0 or > (1L<<42)||msg.Text.Length is 0 or >255)throw new InvalidDataException();
            if(msg.Size==0)await hub.Upload(session,msg.Text,0,Stream.Null,ct);
            else{
                received=await hub.Part(session,msg.Id.ToLowerInvariant(),msg.Text,msg.Size,received,
                    bytes,bytes?.Length??0,ct);
                if(received<msg.Size){
                    if(receivingFile==null){
                        receivingFile=new Transfer(session.Key,Hub.SafeName(msg.Text),false,msg.Size){Initial=received,Done=received};
                        hub.Transfers[receiveProgressId]=receivingFile;
                    }else Interlocked.Exchange(ref receivingFile.Done,received);
                    inbound=msg;return received;
                }
                ClearProgress();
                inbound=null;
            }
        }
        hub.ReceivedId(session,msg.Id);
        return received;
    }
}
