using Huchuan;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

partial class Checks
{
    // Optional integration test with the developer's own 0.8.0 build, isolated
    // from the assembly under test. All sockets still use 127.0.0.1.
    static async Task TestPreviousPeer(string assemblyPath){
        var context=new System.Runtime.Loader.AssemblyLoadContext("baseline",true);
        var old=context.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        Test(old.GetName().Version!.ToString(3)=="0.8.0","loaded trusted 0.8.0 reference build");
        object Old(string type,params object[] args)=>Activator.CreateInstance(old.GetType("Huchuan."+type)!,args)!;
        var loop=new Network("test",System.Net.IPAddress.Loopback,8,false,System.Net.NetworkInformation.NetworkInterface.LoopbackInterfaceIndex);
        dynamic oldLoop=Old("Network",loop.Name,loop.Address,8,false,loop.InterfaceIndex,
            Enum.ToObject(old.GetType("Huchuan.LinkKind")!,0),true,Guid.Empty);
        var data=Path.Combine(root,"兼容性");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data,"消息.txt"),"兼容测试");
        File.WriteAllBytes(Path.Combine(data,"数据.bin"),new byte[Hub.Block+311]);
        foreach(bool oldServer in new[]{true,false}){
            dynamic legacy=Old("Hub",Path.Combine(root,"old-"+oldServer),true);
            var current=new Hub(Path.Combine(root,"new-"+oldServer),true);
            dynamic server=oldServer?Old("LanServer",(object)legacy):new LanServer(current);
            try{
                if(oldServer)await server.Start(oldLoop,0);else await server.Start(loop,0);
                var address=new System.Net.IPEndPoint(loop.Address,new Uri((string)server.Url).Port);
                using var timeout=new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                Action<string> confirm=_=>{};
                Task<string> connect=oldServer?ComputerClient.Connect(current,loop,address,(string)legacy.JoinCode,null,confirm,timeout.Token):
                    (Task<string>)old.GetType("Huchuan.ComputerClient")!.GetMethod("Connect")!.Invoke(null,
                        [legacy,oldLoop,address,current.JoinCode,null,confirm,timeout.Token])!;
                await WaitUntil(()=>oldServer?legacy.Pending!=null:current.Pending!=null,"cross-version request");
                string keyOld,keyNew;
                if(oldServer){
                    keyOld=legacy.Decide(legacy.Pending.Id,true);
                    keyNew=await connect;
                }else{
                    Test(!current.Pending!.Fast,"old client negotiated original frames");
                    keyNew=current.Decide(current.Pending.Id,true)!;
                    keyOld=await connect;
                }
                var sent=current.SendFolder(data,current.ScanFolder(data,default),current.Connected(keyNew));
                dynamic back=legacy.SendFolder(data,legacy.ScanFolder(data,System.Threading.CancellationToken.None),legacy.Connected(keyOld));
                await WaitUntil(()=>current.Delivery(sent.Id)=="已送达"&&legacy.Delivery(back.Id)=="已送达",
                    "bidirectional 0.8.0 folders, old host="+oldServer);
                var copy=current.Entries(keyNew).Single(m=>!m.Outgoing);
                Test(File.ReadAllText(Path.Combine(copy.Path!,"消息.txt"))=="兼容测试"&&
                    new FileInfo(Path.Combine(copy.Path!,"数据.bin")).Length==Hub.Block+311,"cross-version content");
            }finally{
                current.Disconnect();legacy.Disconnect();
                await server.DisposeAsync();
            }
        }
        context.Unload();
    }
    static void SpeedTests(){
        var meter=new TransferRates();
        meter.Sample(0,0,900);
        meter.Sample(2,200,900,2,9);
        Test(meter.Speed==100&&meter.Average==100&&meter.Remaining==7&&meter.FilesPerSecond==1,"progress rolling rate, average, ETA and files/s");
        meter.Sample(7,200,900,2,9);
        Test(meter.Speed==0&&meter.Remaining==null,"stalled transfer has no fictitious ETA");
        meter.Sample(8,500,900,5,9,true);
        meter.Sample(9,500,900,5,9);
        Test(meter.Speed==0,"pause resets rolling samples");
        meter.Sample(11,900,900,9,9);
        Test(meter.Speed==200&&meter.Remaining==null,"resume rate excludes paused time");
    }
    static async Task FastFlow(Hub left,Hub right,string a,string b){
        SpeedTests();
        var decode=typeof(Hub).Assembly.GetType("Huchuan.SmallBatch")!.GetMethod("Decode")!;
        var manifest=new FolderMap([new("文件",1),new("文件夹",-1)]);
        void Invalid(byte[] bytes,int count){
            bool failed=false;
            try{decode.Invoke(null,[manifest,new ArraySegment<byte>(bytes),count]);}
            catch(System.Reflection.TargetInvocationException e) when(e.InnerException is InvalidDataException){failed=true;}
            Test(failed,"reject malformed batch before writing");
        }
        Invalid([0,0,0,0],1);
        Invalid([0,0,0,0,42,0,0,0,0,43],2);
        Invalid([1,0,0,0],1);
        Invalid([253,255,255,255],1);
        Invalid([0,0,0,0,42,43],1);
        Invalid([],61);
        var src=Directory.CreateDirectory(Path.Combine(root,"多批次")).FullName;
        for(int i=0;i<245;i++){
            byte[] data=new byte[i%9==0?0:i*137+1];
            new Random(i+12).NextBytes(data);
            File.WriteAllBytes(Path.Combine(src,$"{i:D3}.bin"),data);
        }
        var map=left.ScanFolder(src,default);
        var busy=map.Nodes[22];
        Entry message;
        using(var locked=File.Open(busy.Resolve(src),FileMode.Open,FileAccess.Read,FileShare.None)){
            message=left.SendFolder(src,map,left.Connected(a));
            await WaitUntil(()=>left.Delivery(message.Id)=="未送达","one locked file is isolated inside a batch");
            Test(left.Folders[message.Id].Finished==244,"other files across several batches are acknowledged");
        }
        var original=right.Entries(b).Last();
        left.RetryFolder(left.Folders[message.Id]);
        await WaitUntil(()=>left.Delivery(message.Id)=="已送达","retry a single failed batch entry");
        Test(right.Entries(b).Last().Id==original.Id&&map.Nodes.All(n=>{
            string dest=n.Resolve(original.Path!);
            return File.GetLastWriteTimeUtc(dest).Ticks==n.Modified&&File.ReadAllBytes(n.Resolve(src)).SequenceEqual(File.ReadAllBytes(dest));
        }),"multiple batches preserve bytes and file times, no duplicate folder");
        var outbound=left.SendFolder(src,map,left.Connected(a));
        var inbound=right.SendFolder(src,map,right.Connected(b));
        await WaitUntil(()=>left.Delivery(outbound.Id)=="已送达"&&right.Delivery(inbound.Id)=="已送达","simultaneous batches in both directions");
        // Exercise the exact maximum batch payload followed by a multi-window file.
        var edges=Directory.CreateDirectory(Path.Combine(root,"窗口边界")).FullName;
        var small=Path.Combine(edges,"一批.bin");
        var large=Path.Combine(edges,"大文件.bin");
        byte[] big=new byte[Hub.Block*5+71];
        new Random(409).NextBytes(big);
        File.WriteAllBytes(small,big[..(Hub.Block-4)]);
        File.WriteAllBytes(large,big);
        var layout=left.ScanFolder(edges,default);
        var tree=left.SendFolder(edges,layout,left.Connected(a));
        var single=right.Add(b,"独立文件.bin",large);
        await WaitUntil(()=>left.Delivery(tree.Id)=="已送达"&&right.Delivery(single.Id)=="已送达","full batch and simultaneous sliding windows");
        var dest=right.Entries(b).Last(m=>!m.Outgoing&&m.Tree!=null).Path!;
        Test(File.ReadAllBytes(Path.Combine(dest,"一批.bin")).SequenceEqual(big[..(Hub.Block-4)])&&
             File.ReadAllBytes(Path.Combine(dest,"大文件.bin")).SequenceEqual(big)&&
             File.ReadAllBytes(left.Entries(a).Last(m=>!m.Outgoing).Path!).SequenceEqual(big),
             "bidirectional window data matches source");
        Test(left.Transfers.IsEmpty&&right.Transfers.IsEmpty,"progress cleared after final receipt");
        var ready=new TaskCompletionSource<FolderJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Hold(Entry entry,string key){
            if(key!=b||entry.Tree==null)return;
            var receiver=right.Folders[entry.Id];
            receiver.Paused=true;
            ready.TrySetResult(receiver);
        }
        right.Incoming+=Hold;
        var trial=left.SendFolder(src,map,left.Connected(a));
        var job=await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        right.Incoming-=Hold;
        await Task.Delay(350);
        Test(job.Finished==0&&left.Folders[trial.Id].Finished==0,"paused receiver holds the whole batch");
        string conflict=map.Nodes[39].Resolve(job.Message.Path!);
        File.WriteAllText(conflict,"保留原文件");
        job.Paused=false;
        await WaitUntil(()=>left.Delivery(trial.Id)=="未送达","per-file negative acknowledgement");
        Test(job.Finished==244&&left.Folders[trial.Id].Finished==244&&File.ReadAllText(conflict)=="保留原文件",
            "one destination conflict leaves other batch results intact");
        var after=left.Add(a,"完成");
        await WaitUntil(()=>left.Delivery(after.Id)=="已送达","no outstanding replies leak into subsequent chat");
    }
}
