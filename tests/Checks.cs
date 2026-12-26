using Huchuan;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Security.Cryptography;

partial class Checks{
    static string root=Path.GetFullPath(".build/test-"+Guid.NewGuid().ToString("N"));
    static Hub h=OpenTestHub(root);
    static Hub OpenTestHub(string folder){
        // The constructor checks for stale upload parts. Set a sandbox inbox before it runs.
        Directory.CreateDirectory(folder);
        var config=Path.Combine(folder,"config.json");
        if(!File.Exists(config)){
            using var stream=new FileStream(config,FileMode.CreateNew,FileAccess.Write);
            JsonSerializer.Serialize(stream,new Config(Path.Combine(folder,"inbox")));
        }
        return new Hub(folder);
    }
    static string first="";
    static void Test(bool success,string message){
        if(!success)throw new Exception("FAIL "+message);
        Console.WriteLine("PASS "+message);
    }
    [STAThread]
    public static void Main(string[] args){
        NetworkTests();
        if(args is ["--inspect-firewall",string exe]){
            int number=0;
            foreach(var adapter in Network.Available()){
                var status=Task.Run(()=>FirewallCheck.Inspect(adapter,8899,exe)).GetAwaiter().GetResult();
                Console.WriteLine($"Adapter {++number}: {status.State} {status.Summary}");
            }
            return;
        }
        if(args.Contains("--network-only"))return;
        bool demo=args.Contains("--preview");
        if(demo)SampleConversation();else Task.Run(Run).GetAwaiter().GetResult();
        var app=new Application();
        var window=new MainWindow(h,true);
        ((TextBlock)window.FindName("PcName")).Text="Home-PC";
        using var surface=new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("preview",976,690){WindowStyle=unchecked((int)0x80000000)});
        surface.RootVisual=(FrameworkElement)window.Content;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var t=window.GetType();
        var server=new LanServer(h);
        t.GetField("server",flags)!.SetValue(window,server);
        t.GetField("network",flags)!.SetValue(window,new Network("WLAN",IPAddress.Parse("192.168.50.10"),24,true,10,LinkKind.Physical));
        typeof(LanServer).GetProperty("Url")!.SetValue(server,"http://192.168.50.10:8899");
        void Render(string page,string file){
            t.GetMethod("Navigate",flags)!.Invoke(window,[Enum.Parse(t.GetNestedType("View",flags)!,page),first]);
            var view=(FrameworkElement)window.Content;
            view.Measure(new Size(976,690));view.Arrange(new Rect(0,0,976,690));view.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            if(file=="picture"){
                var feed=(StackPanel)window.FindName("Feed");
                var row=(DockPanel)feed.Children[feed.Children.Count-1];
                var suite=(StackPanel)row.Children[1];
                var thumb=(Image)((StackPanel)((Button)suite.Children[0]).Content).Children[0];
                for(int i=0;i<100&&thumb.Source==null;i++){
                    System.Threading.Thread.Sleep(10);
                    Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                }
                Test(thumb.Source!=null&&thumb.Visibility==Visibility.Visible,"WPF photo thumbnail is visible");
            }
            view.UpdateLayout();
            var bitmap=new RenderTargetBitmap(976,690,96,96,PixelFormats.Pbgra32);
            bitmap.Render(view);
            if(page=="Scan")Decode(bitmap,server.Link);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream=File.Create(".build/"+file+".png");encoder.Save(stream);
        }
        if(demo){
            Render("Chat","desktop-sample");
            window.Close();
            return;
        }
        Render("Scan","connect");
        var fw=t.GetField("firewall",flags)!;
        fw.SetValue(window,new FirewallCheck(FirewallState.Blocked,4));
        t.GetMethod("SetDiagnostics",flags)!.Invoke(window,[true]);
        Render("Scan","connect-blocked");
        Test(((TextBlock)window.FindName("ScanTitle")).Text.Contains("阻止")&&
            ((TextBlock)window.FindName("FirewallStatus")).Text.Contains("公用网络")&&
            ((TextBlock)window.FindName("FirewallHelp")).Text.Contains("8899")&&
            ((TextBlock)window.FindName("VisitStatus")).Text.Contains("尚未收到")&&
            ((TextBox)window.FindName("ProgramPath")).Text==Environment.ProcessPath,
            "QR diagnostics show the app path, port, profile and missing phone request");
        fw.SetValue(window,new FirewallCheck(FirewallState.NoBlockFound,2));
        t.GetMethod("SetDiagnostics",flags)!.Invoke(window,[false]);
        t.GetMethod("ShowNetworkState",flags)!.Invoke(window,[]);
        Test(!((TextBlock)window.FindName("ScanTitle")).Text.Contains("阻止")&&
            ((FrameworkElement)window.FindName("Diagnostics")).Visibility==Visibility.Collapsed,
            "diagnostics clear after a successful recheck");
        var visit=typeof(LanServer).GetField("visit",flags)!;
        visit.SetValue(server,PageVisit.Denied);
        t.GetMethod("ShowNetworkState",flags)!.Invoke(window,[]);
        Test(((TextBlock)window.FindName("ScanTitle")).Text.Contains("未通过局域网校验"),
            "remote rejection distinct from an unreachable listener");
        visit.SetValue(server,PageVisit.Served);
        t.GetMethod("ShowNetworkState",flags)!.Invoke(window,[]);
        Test(((TextBlock)window.FindName("VisitStatus")).Text.Contains("已向其他设备发送首页"),
            "landing response has its own diagnostic");
        h.RefreshInvite();
        t.GetMethod("Update",flags)!.Invoke(window,[]);
        Test(server.Visit==PageVisit.None,"a new QR clears the previous visit");
        Render("Chat","chat");
        Render("History","history");
        Test(true,"WPF renders QR, chat, history");
        CheckMessages(window,server);
        Render("Chat","picture");
        t.GetMethod("StartMulti",flags)!.Invoke(window,[h.Entries(first).Last()]);
        t.GetMethod("SelectVisible",flags)!.Invoke(window,[window,new RoutedEventArgs()]);
        Test(((TextBlock)window.FindName("SelectedCount")).Text=="已选 3 条","WPF multi-select visible messages");
        t.GetMethod("EndMulti",flags)!.Invoke(window,[]);
        window.Close();
    }
    static void SampleConversation(){
        Session Connect(char id,string name){
            var req=h.Ask(h.Invite,new string(id,48),name,"127.0.0.1")!;
            h.Decide(req.Id,true);
            return h.Authenticate(h.Check(req.Id).token!)!;
        }
        var tablet=Connect('a',"我的平板");
        h.Add(tablet.Key,"周末阅读清单");
        var office=Connect('b',"工作手机");
        h.Add(office.Key,"下午三点开会");
        h.Disconnect();
        var phone=Connect('c',"我的手机");
        first=phone.Key;
        var folder=Path.Combine(root,"周末骑行");
        Directory.CreateDirectory(folder);
        var plan=Path.Combine(folder,"骑行路线.txt");
        File.WriteAllText(plan,"从东门出发，沿湖骑行到观景台。");
        h.Add(first,"周六上午 8 点，公园东门集合。",null,phone);
        h.Add(first,"骑行路线.txt",plan,phone);
        var zip=h.Pack(folder,default);
        h.Add(first,"路线和出发前的准备清单");
        h.Add(first,"周末骑行.zip",zip);
    }
    static void CheckMessages(MainWindow window,LanServer server){
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
        object Call(string method,params object[] args)=>typeof(MainWindow).GetMethod(method,flags)!.Invoke(null,args)!;
        var invite=h.Ask(h.Invite,new string('c',48),"平板","127.0.0.1")!;
        var tablet=h.Decide(invite.Id,true)!;
        var session=h.Authenticate(h.Check(invite.Id).token!)!;
        var text=h.Entries(first).First(m=>!m.File);
        var file=h.Entries(first).Last(m=>m.Extension=="txt");
        h.Forward(first,text.Id,tablet);
        h.Forward(first,file.Id,tablet);
        var records=h.Entries(tablet);
        Test(records[0].Text==text.Text&&records[0].Outgoing&&records[0].Id!=text.Id,"forwarded text is a new outgoing message");
        Test(records[1].Path==file.Path&&h.Ticket(session,records[1].Id)!=null,"forwarded file available to chosen receiver");
        bool disabled=false;
        try{h.Forward(tablet,records[0].Id,first);}catch(InvalidOperationException){disabled=true;}
        Test(disabled,"offline recipient cannot receive");
        string path=Path.Combine(root,"图片示例.PNG");
        File.WriteAllBytes(path,server.Qr());
        h.Add(tablet,"图片示例.PNG",path,session);
        var pic=h.Entries(tablet).Last();
        Test(pic.IsPicture&&pic.CanOpen&&file.CanOpen&&!text.CanOpen&&!(file with{Path="危险.cmd"}).CanOpen,"image and file open policies");
        var thumb=(BitmapSource)Call("DecodePicture",path,true);
        var full=(BitmapSource)Call("DecodePicture",path,false);
        Test(thumb.PixelWidth<=560&&full.PixelWidth>=thumb.PixelWidth,"full picture and thumbnail decode");
        var imageData=(DataObject)Call("ImageData",full);
        var fileData=(DataObject)Call("FileData",path);
        Test(imageData.ContainsImage()&&imageData.GetDataPresent("PNG")&&fileData.GetFileDropList()[0]==path,"image and file clipboard formats without touching user clipboard");
        Test((bool)Call("MatchesFilter",pic,"图片","示例")&&!(bool)Call("MatchesFilter",pic,"文件","")&&(bool)Call("MatchesFilter",file,"文件","TXT")&&(bool)Call("MatchesFilter",text,"文字",""),"category + keyword filtering");
        var target=Path.Combine(root,"另存为.png");
        Call("SaveCopyTo",path,target);
        Test(File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(path)),"save as exact copy");
        var changed=h.Entries(tablet)[1];
        File.AppendAllText(changed.Path!,"已修改");
        bool blocked=false;
        try{h.Forward(tablet,changed.Id,tablet);}catch(IOException){blocked=true;}
        Test(blocked,"changed file blocked on resend");
        var method=typeof(MainWindow).GetMethod("Bubble",BindingFlags.Instance|BindingFlags.NonPublic)!;
        string[] Commands(Entry entry){
            var row=(DockPanel)method.Invoke(window,[entry,tablet])!;
            var stack=(StackPanel)row.Children[1];
            var menu=stack.ContextMenu!;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            return menu.Items.OfType<MenuItem>().Select(i=>((TextBlock)i.Header).Text).ToArray();
        }
        Test(Commands(pic).Contains("复制图片")&&Commands(pic).Contains("打开图片位置")&&Commands(file).Contains("另存为…")&&Commands(text).Contains("复制文字")&&Commands(text).Contains("转发到设备"),"WPF right-click commands for all message types");
        first=tablet;
    }
    static void Decode(BitmapSource bmp,string url){
        var pixels=new FormatConvertedBitmap(bmp,PixelFormats.Bgra32,null,0);
        var bytes=new byte[pixels.PixelWidth*pixels.PixelHeight*4];
        pixels.CopyPixels(bytes,pixels.PixelWidth*4,0);
        var reader=new ZXing.BarcodeReaderGeneric();
        var result=reader.Decode(bytes,pixels.PixelWidth,pixels.PixelHeight,ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
        Test(result?.Text==url,"QR decodes to correct local invitation");
    }
    static async Task Run(){
        h.Configure(new Config(Path.Combine(root,"inbox")));
        var net=new Network("WLAN",IPAddress.Parse("192.168.50.10"),24,true);
        Test(net.Contains(IPAddress.Parse("192.168.50.42"))&&!net.Contains(IPAddress.Parse("192.168.4.1")),"IPv4 subnet");
        await using var host=new LanServer(h);
        await host.Start(new Network("test",IPAddress.Loopback,8,true),0);
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false}){BaseAddress=new Uri(host.Url)};
        foreach(var header in new[]{"Forwarded","X-Forwarded-For","X-Real-IP","Via","Proxy-Connection"}){
            using var proxied=new HttpRequestMessage(HttpMethod.Get,"/");
            proxied.Headers.TryAddWithoutValidation(header,"test");
            using var denied=await http.SendAsync(proxied);
            var help=await denied.Content.ReadAsStringAsync();
            Test(denied.StatusCode==HttpStatusCode.Forbidden&&help.Contains("未通过局域网校验")&&
                !help.Contains(h.Invite)&&!help.Contains("请求连接"),"reject "+header+" with private landing guidance");
        }
        var html=await http.GetStringAsync("/");
        Test(host.Visit==PageVisit.None,"local page checks do not impersonate a remote scan");
        Test(html.Contains("请求连接")&&!html.Contains("https://"),"embedded offline page");
        File.WriteAllText(".build/mobile.js",html.Split("<script>")[1].Split("</script>")[0]);
        http.DefaultRequestHeaders.Add("X-Huchuan","1");
        void Session(string token){
            http.DefaultRequestHeaders.Remove("X-Session");
            http.DefaultRequestHeaders.Add("X-Session",token);
        }
        async Task<(string Key,string Token)> Connect(string name,char c){
            var invite=h.Invite;
            var body=new{device=new string(c,48),invite,name};
            using var request=await http.PostAsJsonAsync("/pair",body);
            var id=(await request.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            Session(id);
            Test((await http.GetFromJsonAsync<JsonElement>("/check")).GetProperty("waiting").GetBoolean(),"pending "+name);
            string key=h.Decide(id,true)!;
            var token=(await http.GetFromJsonAsync<JsonElement>("/check")).GetProperty("token").GetString()!;
            Test((await http.PostAsJsonAsync("/pair",body)).StatusCode==HttpStatusCode.Conflict,"used invitation blocked");
            Session(token);return(key,token);
        }
        Test((await http.GetAsync("/messages")).StatusCode==HttpStatusCode.Unauthorized,"no access before approval");
        var a=await Connect("小米 14",'a');first=a.Key;
        var b=await Connect("工作手机",'b');
        (await http.PostAsJsonAsync("/text",new{text="手机测试文字"})).EnsureSuccessStatusCode();
        h.Add(b.Key,"电脑测试消息");
        var log=await http.GetFromJsonAsync<JsonElement>("/messages");
        Test(log.GetProperty("messages").GetArrayLength()==2,"two directions of text");
        Session(a.Token);
        Test((await http.GetFromJsonAsync<JsonElement>("/messages")).GetProperty("messages").GetArrayLength()==0,"device isolation");
        var data=RandomNumberGenerator.GetBytes(32*1024*1024+19);
        async Task Upload(string name,byte[] bytes){
            using var body=new ByteArrayContent(bytes);
            body.Headers.Add("X-Filename",Uri.EscapeDataString(name));
            var r=await http.PostAsync("/upload",body);
            r.EnsureSuccessStatusCode();
        }
        await Upload("旅行照片.zip",data);
        var received=h.Entries(a.Key).Last().Path!;
        Test(File.ReadAllBytes(received).SequenceEqual(data),"32 MiB + 19 B upload, byte for byte");
        await Upload("旅行照片.zip",[]);
        Test(File.Exists(Path.Combine(root,"inbox","旅行照片 (1).zip")),"duplicate name and empty file");
        await Upload("../../evil.cmd",[1]);
        Test(Path.GetDirectoryName(h.Entries(a.Key).Last().Path)==h.Options.Folder&&h.Entries(a.Key).Last().Text.EndsWith(".download"),"filename protection");
        h.Add(a.Key,"旅行手册.zip",received);
        var route="/ticket?id="+h.Entries(a.Key).Last().Id;
        Session(b.Token);
        Test((await http.PostAsJsonAsync(route,new{})).StatusCode==HttpStatusCode.NotFound,"cross-device download denied");
        Session(a.Token);
        var ticket=(await(await http.PostAsJsonAsync(route,new{})).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString();
        var result=await http.GetByteArrayAsync("/file/"+ticket);
        Test(result.SequenceEqual(data),"download matches original");
        Test((await http.GetAsync("/file/"+ticket)).StatusCode==HttpStatusCode.NotFound,"ticket is single use");
        try{await h.Upload(h.Authenticate(a.Token)!,"partial.png",20,new MemoryStream([0,1]),default);throw new Exception("missing EOF");}
        catch(EndOfStreamException){}
        Test(Directory.GetFiles(h.Options.Folder,"*.part").Length==0&&!File.Exists(Path.Combine(h.Options.Folder,"partial.png")),"interrupted upload cleanup");
        h.Disconnect();
        Test((await http.GetAsync("/messages")).StatusCode==HttpStatusCode.Unauthorized,"session revocation");
        var again=await Connect("小米 14",'a');
        Test(again.Key==first&&(await http.PostAsJsonAsync(route,new{})).StatusCode==HttpStatusCode.NotFound,"returning phone cannot retrieve old files");
        (await http.PostAsJsonAsync("/text",new{text="这是上次旅行的照片"})).EnsureSuccessStatusCode();
        h.Add(a.Key,"收到，整理好之后发给你。");
        Test(OpenTestHub(root).Entries(a.Key).Length==6,"persistent local chat");
        File.Delete(received);
        var process=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true};
        process.ArgumentList.Add("tests/mobile.mjs");
        process.ArgumentList.Add(host.Link);
        using var node=System.Diagnostics.Process.Start(process)!;
        for(int i=0;i<100&&h.Pending==null&&!node.HasExited;i++)await Task.Delay(50);
        var phone=h.Decide(h.Pending!.Id,true)!;
        var pcFile=Path.Combine(root,"电脑.txt");
        File.WriteAllText(pcFile,"电脑发送内容");
        h.Add(phone,"电脑.txt",pcFile);
        var cover=Path.Combine(root,"封面.png");
        File.WriteAllBytes(cover,host.Qr());
        h.Add(phone,"封面.png",cover);
        await node.WaitForExitAsync(new System.Threading.CancellationTokenSource(30000).Token);
        Test(node.ExitCode==0&&h.Entries(phone)[2].Text=="来自安卓网页的文字"&&File.ReadAllText(h.Entries(phone)[3].Path!)=="从手机上传","mobile script text and upload verified at server");
        var upload=File.ReadAllBytes(h.Entries(phone)[4].Path!);
        Test(upload.Length==Hub.Block+57&&upload.All(x=>x==119),"mobile JS resumes interrupted upload without re-sending block 1");
        await FeatureTests(http,host,root);
        first=phone;
    }
}
