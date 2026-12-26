using Huchuan;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

partial class Checks
{
    static async Task WaitUntil(Func<bool> ready,string description){
        using var wait=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while(!ready()){
            if(wait.IsCancellationRequested)throw new TimeoutException(description);
            await Task.Delay(50);
        }
        Test(true,description);
    }
    static async Task DiscoveryTest(){
        var loop=new Network("loop",IPAddress.Loopback,8,false,NetworkInterface.LoopbackInterfaceIndex);
        var a=new Hub(Path.Combine(root,"beacon-a"),true);
        var b=new Hub(Path.Combine(root,"beacon-b"),true);
        using var left=new NearbyDiscovery(loop,a,8899);
        using var right=new NearbyDiscovery(loop,b,8900);
        await WaitUntil(()=>left.List().Any(p=>p.Beacon==b.Beacon)&&right.List().Any(p=>p.Beacon==a.Beacon),
            "two multicast announcements confined to the loopback interface");
    }
    static async Task DesktopTests(){
        var home=new Hub(Path.Combine(root,"pc-left"),true);
        var peer=new Hub(Path.Combine(root,"pc-right"),true);
        home.Configure(home.Options with{ComputerName="电脑甲"});
        peer.Configure(peer.Options with{ComputerName="电脑乙"});
        var loop=new Network("test",IPAddress.Loopback,8,false,NetworkInterface.LoopbackInterfaceIndex);
        foreach(var unsafeInput in new[]{"https://10.0.0.1","localhost","1.2.3.4:443","10.0.0.2/abc","user@10.0.0.2","010.0.0.1"}){
            bool denied=false;
            try{ComputerClient.ParseAddress(unsafeInput);}catch(ArgumentException){denied=true;}
            Test(denied,"invalid address refused: "+unsafeInput);
        }
        Test(ComputerClient.ParseAddress("http://192.168.20.5:8901/").Port==8901&&
             ComputerClient.ParseAddress("192.168.20.5").Port==8899&&
             !ComputerClient.Allowed(loop,new(IPAddress.Parse("192.168.20.5"),8899)),"numeric endpoint and route restrictions");
        var bytes=NearbyDiscovery.Encode(home,8899);
        var ad=NearbyDiscovery.Parse(bytes,loop,loop.Address,loop.InterfaceIndex,peer.Beacon)!;
        Test(ad.Name=="电脑甲"&&NearbyDiscovery.Match([ad],home.JoinCode)==ad&&
             !System.Text.Encoding.UTF8.GetString(bytes).Contains(home.DesktopId),"beacon resolves a code without a stable ID");
        Test(NearbyDiscovery.Parse(bytes,loop,loop.Address,loop.InterfaceIndex,home.Beacon)==null&&
            NearbyDiscovery.Parse(bytes,loop,loop.Address,loop.InterfaceIndex+1,peer.Beacon)==null&&
            NearbyDiscovery.Parse(bytes,loop,IPAddress.Parse("10.0.0.1"),loop.InterfaceIndex,peer.Beacon)==null&&
            NearbyDiscovery.Parse([1,2],loop,loop.Address,loop.InterfaceIndex,peer.Beacon)==null,
            "ignore self, wrong interface, foreign subnet and malformed announcements");
        bool ambiguous=false;
        try{NearbyDiscovery.Match([ad,ad],home.JoinCode);}catch(InvalidOperationException){ambiguous=true;}
        Test(ambiguous,"duplicate routing slots do not fan out codes");
        home.Configure(home.Options with{Discovery=false});
        Test(home.Ask("",peer.DesktopId,peer.ComputerName,loop.Address.ToString(),true,home.Beacon)==null,
            "nearby pairing disabled when discovery is off");
        home.Configure(home.Options with{Discovery=true});
        await using var server=new LanServer(home);
        await server.Start(loop,0);
        var target=new IPEndPoint(loop.Address,new Uri(server.Url).Port);
        using var browser=new HttpClient(new HttpClientHandler{UseProxy=false}){BaseAddress=new Uri(server.Url)};
        browser.DefaultRequestHeaders.Add("X-Huchuan","1");
        Task<HttpResponseMessage> Join(string code)=>browser.PostAsJsonAsync("/pair",new{invite=code,name="访客",device=new string('a',48)});
        string stale=home.JoinCode;
        home.RotateCode();
        Test((await Join(stale)).StatusCode==HttpStatusCode.Conflict&&home.Pending==null,"rotated join code rejected");
        string valid=home.JoinCode;
        Test((await Join(valid)).IsSuccessStatusCode&&home.Pending is {Desktop:false},"browser address and code request needs approval");
        home.Decide(home.Pending!.Id,false);
        Test((await Join(valid)).StatusCode==HttpStatusCode.Conflict,"rejected PIN is invalidated");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? verifyCode=null;
        var connecting=ComputerClient.Connect(peer,loop,target,"",home.Beacon,c=>verifyCode=c,timeout.Token);
        await Task.WhenAny(connecting,Task.Delay(1000));
        if(connecting.IsFaulted)await connecting;
        await WaitUntil(()=>home.Pending?.Desktop==true&&verifyCode!=null,"native discovery requests explicit approval");
        Test(verifyCode==home.Pending!.Code&&!peer.Devices().Any(),"matching verification code before creating conversation");
        var homeKey=home.Decide(home.Pending.Id,true)!;
        var peerKey=await connecting;
        await WaitUntil(()=>home.Devices().Any(d=>d.Peer.Desktop&&d.Online)&&peer.Devices().Any(d=>d.Online),"both desktop windows have a live session");
        home.Add(homeKey,"从甲发送");
        peer.Add(peerKey,"从乙发送");
        await WaitUntil(()=>home.Entries(homeKey).Any(m=>!m.Outgoing&&m.Text=="从乙发送")&&
            peer.Entries(peerKey).Any(m=>!m.Outgoing&&m.Text=="从甲发送"),"native simultaneous bidirectional chat");
        string left=Path.Combine(root,"照片.png"),right=Path.Combine(root,"资料.zip");
        var contents=new byte[Hub.Block*2+239];
        new Random(12).NextBytes(contents);
        File.WriteAllBytes(left,contents);
        File.WriteAllBytes(right,contents.Reverse().ToArray());
        home.Add(homeKey,"照片.png",left);
        peer.Add(peerKey,"资料.zip",right);
        var empty=Path.Combine(root,"empty.bin");
        File.WriteAllBytes(empty,[]);
        peer.Add(peerKey,"empty.bin",empty);
        await WaitUntil(()=>home.Entries(homeKey).Count(m=>!m.Outgoing&&m.File)==2&&
            peer.Entries(peerKey).Any(m=>!m.Outgoing&&m.File),"simultaneous block transfers and empty file");
        Test(File.ReadAllBytes(home.Entries(homeKey).Single(m=>!m.Outgoing&&m.Text=="资料.zip").Path!).SequenceEqual(contents.Reverse())&&
            File.ReadAllBytes(peer.Entries(peerKey).Single(m=>!m.Outgoing&&m.Text=="照片.png").Path!).SequenceEqual(contents),"exact bytes in both receive folders");
        await WaitUntil(()=>home.Entries(homeKey).Where(m=>m.Outgoing).All(m=>home.Delivery(m.Id)=="已送达")&&
            peer.Entries(peerKey).Where(m=>m.Outgoing).All(m=>peer.Delivery(m.Id)=="已送达"),"confirmed file and text delivery");
        using(var locked=File.Open(left,FileMode.Open,FileAccess.Read,FileShare.None)){
            home.Add(homeKey,"占用中的文件.png",left);
            string id=home.Entries(homeKey).Last().Id;
            await WaitUntil(()=>home.Delivery(id)=="未送达"&&peer.Devices().Single().Online,"locked file fails without breaking the conversation");
        }
        await server.DisposeAsync();
        await WaitUntil(()=>home.Devices().Single().Connecting&&peer.Devices().Single().Connecting,"temporary server interruption");
        await server.Start(loop,target.Port);
        await WaitUntil(()=>home.Devices().Single().Online&&peer.Devices().Single().Online,"reconnect with same authorization");
        peer.Add(peerKey,"恢复消息");
        await WaitUntil(()=>home.Entries(homeKey).Count(m=>m.Text=="恢复消息")==1,"send after automatic reconnect");
        peer.Disconnect(peerKey);
        await WaitUntil(()=>!home.Devices().Single().Online,"disconnect propagates to peer");
        home.Rename(homeKey,"工作电脑");
        string? reversed=null;
        await using var second=new LanServer(peer);
        await second.Start(loop,0);
        var destination=new IPEndPoint(loop.Address,new Uri(second.Url).Port);
        var reverse=ComputerClient.Connect(home,loop,destination,peer.JoinCode,null,c=>reversed=c,timeout.Token);
        await WaitUntil(()=>peer.Pending!=null&&reversed!=null,"connect by code in reverse direction");
        Test(peer.Decide(peer.Pending!.Id,true)==peerKey&&await reverse==homeKey,"same identity from either direction");
        home.Add(homeKey,"再见");
        await WaitUntil(()=>peer.Entries(peerKey).Any(m=>m.Text=="再见"),"reconnected conversation sends");
        Test(peer.Entries(peerKey).Length==7&&home.Devices().Single().Peer.Name=="工作电脑","local history and rename survive, no replay");
        await FolderFlow(home,peer,homeKey,peerKey,contents);
        await FastFlow(home,peer,homeKey,peerKey);
        home.Disconnect();
        peer.Disconnect();
        for(int i=0;i<3;i++)await Join("000000");
        Test((await Join("000000")).StatusCode==HttpStatusCode.TooManyRequests,"PIN rate limit");
    }
}
