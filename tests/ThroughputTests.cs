using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Huchuan;

partial class Checks
{
    // Only the benchmark uses this loopback relay. Delay replies, not the file data.
    // Windows timer resolution may make the delay longer than the requested value.
    sealed class ReplyDelay:IDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);
        readonly CancellationTokenSource stop=new();
        public int Port=>((IPEndPoint)listener.LocalEndpoint).Port;
        public ReplyDelay(int port){listener.Start();_=Loop(port,stop.Token);}
        async Task Loop(int port,CancellationToken ct){
            try{while(!ct.IsCancellationRequested)_=Bridge(await listener.AcceptTcpClientAsync(ct),port,ct);}
            catch(Exception) when(ct.IsCancellationRequested){}
        }
        static async Task Bridge(TcpClient front,int port,CancellationToken ct){
            using var back=new TcpClient(AddressFamily.InterNetwork);
            using(front){
                try{
                    back.NoDelay=front.NoDelay=true;
                    await back.ConnectAsync(IPAddress.Loopback,port,ct);
                    async Task Copy(NetworkStream src,NetworkStream dest,bool delay){
                        byte[] buffer=new byte[65536];
                        while(true){
                            int n=await src.ReadAsync(buffer,ct);
                            if(n==0)return;
                            if(delay)await Task.Delay(6,ct);
                            await dest.WriteAsync(buffer.AsMemory(0,n),ct);
                        }
                    }
                    var upload=Copy(front.GetStream(),back.GetStream(),false);
                    var reply=Copy(back.GetStream(),front.GetStream(),true);
                    await Task.WhenAny(upload,reply);
                    front.Close();back.Close();
                    await Task.WhenAll(upload,reply);
                }catch(Exception e) when(e is OperationCanceledException or IOException or SocketException or ObjectDisposedException){}
            }
        }
        public void Dispose(){stop.Cancel();listener.Stop();stop.Dispose();}
    }

    static async Task Throughput(bool latency,bool fast){
        string scratch=Directory.CreateDirectory(Path.Combine(root,"throughput")).FullName;
        if(!scratch.StartsWith(Path.GetFullPath(".build")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();
        var left=new Hub(Path.Combine(scratch,"sender"),true);
        var right=new Hub(Path.Combine(scratch,"recipient"),true);
        var loop=new Network("test",IPAddress.Loopback,8,false,NetworkInterface.LoopbackInterfaceIndex);
        await using var server=new LanServer(right);
        await server.Start(loop,0);
        int port=new Uri(server.Url).Port;
        using var relay=latency?new ReplyDelay(port):null;
        if(relay!=null){
            port=relay.Port;
            // Keep the test's HTTP Host check intact through the loopback port.
            typeof(LanServer).GetProperty("Url")!.SetValue(server,"http://127.0.0.1:"+port);
        }
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var connecting=ComputerClient.Connect(left,loop,new(loop.Address,port),right.JoinCode,null,_=>{},timeout.Token,fast);
        await WaitUntil(()=>right.Pending!=null,"benchmark pairing");
        string recipient=right.Decide(right.Pending!.Id,true)!;
        string key=await connecting;
        Console.WriteLine($"version={Edition.Version} fast={fast} delayedReplies={latency} cpu={Environment.ProcessorCount}");
        async Task Run(string label,int count,int[] sizes,bool folder=true){
            var source=Directory.CreateDirectory(Path.Combine(scratch,label)).FullName;
            var rng=new Random(917);
            for(int i=0;i<count;i++){
                var dir=Directory.CreateDirectory(Path.Combine(source,"组"+(i%16))).FullName;
                byte[] bytes=new byte[sizes[i%sizes.Length]*1024];
                rng.NextBytes(bytes);
                File.WriteAllBytes(Path.Combine(dir,$"f{i}.bin"),bytes);
            }
            var plan=left.ScanFolder(source,timeout.Token);
            var allocated=GC.GetTotalAllocatedBytes();
            var watch=Stopwatch.StartNew();
            var file=plan.Nodes.Last(n=>!n.Directory);
            var message=folder?left.SendFolder(source,plan,left.Connected(key)):
                left.Add(key,Path.GetFileName(file.Name),file.Resolve(source));
            while(left.Delivery(message.Id)=="发送中")await Task.Delay(2,timeout.Token);
            watch.Stop();
            double seconds=watch.Elapsed.TotalSeconds;
            long delta=GC.GetTotalAllocatedBytes()-allocated;
            if(left.Delivery(message.Id)!="已送达")throw new IOException("benchmark failed "+label);
            var copy=right.Entries(recipient).Last();
            foreach(var node in plan.Nodes.Where(n=>!n.Directory)){
                string target=folder?node.Resolve(copy.Path!):copy.Path!;
                if(!File.ReadAllBytes(node.Resolve(source)).SequenceEqual(File.ReadAllBytes(target)))throw new IOException("byte mismatch");
                if(folder&&File.GetLastWriteTimeUtc(target).Ticks!=node.Modified)throw new IOException("timestamp mismatch");
            }
            Console.WriteLine($"{label} files={count} MiB={plan.Total/1048576d:F2} elapsed={seconds:F3}s files/s={count/seconds:F1} MiB/s={plan.Total/1048576d/seconds:F1} allocatedMiB={delta/1048576d:F1} exact=yes");
        }
        try{
            await Run("warmup",16,[4]);
            await Run("small",latency?384:2048,[1,4,16,64]);
            await Run("mixed",latency?80:160,[64,256,512,1024]);
            await Run("large",1,[65536],false);
        }finally{
            left.Disconnect();right.Disconnect();
            if(Path.GetDirectoryName(scratch)==root&&Path.GetFileName(scratch)=="throughput")
                Directory.Delete(scratch,true);
        }
    }
}
