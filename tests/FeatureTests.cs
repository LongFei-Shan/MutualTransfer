using System;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Huchuan;

partial class Checks
{
    static void TestStorage(){
        CheckProfileReset();
        string old=Path.Combine(root,"首次运行","Huchuan.Data");
        var portable=new Hub(old,true);
        Test(portable.Options.Folder==Path.Combine(old,"Received"),"portable default reception directory");
        var pair=portable.Ask(portable.Invite,new string('3',48),"移动设备","127.0.0.1")!;
        var peer=portable.Decide(pair.Id,true)!;
        var relative=Path.Combine(old,"接收目录");
        Directory.CreateDirectory(relative);
        portable.Configure(new Config(relative,true));
        var file=Path.Combine(relative,"原图.jpg");
        File.WriteAllText(file,"example");
        portable.Add(peer,"应删除");
        portable.Add(peer,"原图.jpg",file);
        portable.Add(peer,"external",Path.Combine(root,"电脑.txt"));
        portable.DeleteRecords(peer,new[]{portable.Entries(peer)[0].Id}.ToHashSet());
        string moved=Path.Combine(root,"换了位置","Huchuan.Data");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(old,moved);
        var reopened=new Hub(moved,true);
        var log=reopened.Entries(peer);
        Test(reopened.Options.Dark&&reopened.Options.Folder==Path.Combine(moved,"接收目录")&&
             log[0].Path==Path.Combine(moved,"接收目录","原图.jpg")&&File.ReadAllText(log[0].Path!)=="example"&&
             log[1].Path==Path.Combine(root,"电脑.txt"),"portable relocation preserves config, internal and external paths");
        Test(!Edition.Portable&&OpenTestHub(root).Options.Folder==Path.Combine(root,"inbox"),"installed edition uses existing absolute paths");
    }
    static void CheckProfileReset(){
        var path=Path.Combine(root,"mock-installed-profile");
        var sample=OpenTestHub(path);
        sample.Configure(new Config(path,true));
        var req=sample.Ask(sample.Invite,new string('9',48),"模拟设备","127.0.0.1")!;
        var peer=sample.Decide(req.Id,true)!;
        var session=sample.Authenticate(sample.Check(req.Id).token!)!;
        var config=Path.Combine(path,"config.json");
        var list=Path.Combine(path,"peers.json");
        var log=Path.Combine(path,peer+".jsonl");
        var userFiles=new[]{"截图.png","文件.zip","Packages/示例.zip","Received/相片.jpg",
            "other.jsonl",new string('D',64)+".jsonl","Huchuan.Data/config.json","其他目录/peers.json"};
        foreach(var file in userFiles){
            var full=Path.Combine(path,file);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full,"keep");
        }
        sample.Add(peer,"你好");
        sample.Upload(session,"config.json",3,new MemoryStream([7,8,9]),default).GetAwaiter().GetResult();
        var received=sample.Entries(peer).Last().Path!;
        Test(File.Exists(config)&&File.Exists(list)&&File.Exists(log)&&received!=config,
            "synthetic installed profile and reserved file names");
        var clear=typeof(SetupActions).GetMethod("ClearProfile",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
        clear.Invoke(null,[path]);
        Test(!File.Exists(config)&&!File.Exists(list)&&!File.Exists(log)&&OpenTestHub(path).Devices().Length==0,
            "explicit reset removes only known config, device list and logs");
        Test(userFiles.All(file=>File.ReadAllText(Path.Combine(path,file))=="keep")&&
            File.ReadAllBytes(received).SequenceEqual(new byte[]{7,8,9}),"reset retains downloads, archives, screenshots, portable profile and unrelated files");
    }
    static async Task FeatureTests(HttpClient client,LanServer host,string folder){
        TestStorage();
        var input=Path.Combine(folder,"中文 路径");
        Directory.CreateDirectory(Path.Combine(input,"空文件夹"));
        File.WriteAllText(Path.Combine(input,"记录.txt"),"内容正常");
        var zip=h.Pack(input,default);
        using(var bundle=ZipFile.OpenRead(zip)){
            using var text=new StreamReader(bundle.GetEntry("中文 路径/记录.txt")!.Open());
            Test(bundle.GetEntry("中文 路径/空文件夹/")!=null&&text.ReadToEnd()=="内容正常","ZIP with nested Unicode and empty directories");
        }
        var exe=Path.Combine(folder,"Folder A","Huchuan.exe");
        Test(ExplorerSend.Command(exe)==$"\"{exe}\" --send \"%1\""&&
            ExplorerSend.Parse(["--send",zip,input]).SequenceEqual(new[]{zip,input}),"quoted shell command and selection");
        using(var stop=new System.Threading.CancellationTokenSource(14000)){
            var channel="Huchuan.Tests."+Guid.NewGuid().ToString("N");
            string[] pending=[];
            var listen=ExplorerSend.Listen(paths=>pending=paths,stop.Token,channel);
            await Task.Run(()=>ExplorerSend.NotifyRunning([zip,input],channel));
            stop.Cancel();await listen;
            Test(pending.SequenceEqual(new[]{zip,input}),"same-user IPC from Explorer to running instance");
        }
        var invite=h.Ask(h.Invite,new string('f',48),"测试机","127.0.0.1")!;
        var device=h.Decide(invite.Id,true)!;
        void SetSession(string id){
            client.DefaultRequestHeaders.Remove("X-Session");client.DefaultRequestHeaders.Add("X-Session",h.Check(id).token!);
        }
        SetSession(invite.Id);
        h.Add(device,"下载.zip",zip);
        var pack=h.Entries(device).Last();
        string id=pack.Id;
        var noPreview=await client.PostAsJsonAsync("/ticket?preview=1&id="+id,new{});
        Test(noPreview.StatusCode==HttpStatusCode.NotFound,"non-media cannot be rendered inline");
        var picture=Path.Combine(folder,"测试图.png");
        var bytes=host.Qr();File.WriteAllBytes(picture,bytes);
        h.Add(device,"测试图.png",picture);
        async Task<string> Grant(Entry file,bool preview){
            var response=await client.PostAsJsonAsync("/ticket?preview="+(preview?1:0)+"&id="+file.Id,new{});
            response.EnsureSuccessStatusCode();
            return "/file/"+(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString();
        }
        async Task<HttpResponseMessage> Range(string url,long from,long? to){
            var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Range=new RangeHeaderValue(from,to);
            return await client.SendAsync(request);
        }
        var pic=h.Entries(device).Last();
        var link=await Grant(pic,true);
        var inline=await client.GetAsync(link);
        Test(inline.Content.Headers.ContentType!.MediaType=="image/png"&&inline.Content.Headers.ContentDisposition!.DispositionType=="inline"&&
             (await inline.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes),"image preview");
        var movie=Path.Combine(folder,"片段.mp4");
        // Test byte seeking independent of the Android codec.
        File.Copy(picture,movie);
        h.Add(device,"片段.mp4",movie);
        var media=await Grant(h.Entries(device).Last(),true);
        var a=await Range(media,2,19);
        var b=await Range(media,20,null);
        Test(a.StatusCode==HttpStatusCode.PartialContent&&a.Content.Headers.ContentType!.MediaType=="video/mp4"&&
             (await a.Content.ReadAsByteArrayAsync()).Concat(await b.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes.Skip(2)),"video seeking with multiple ranges");
        Test((await Range(media,bytes.Length,null)).StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable,"invalid range refused");
        var direct=await Grant(pic,false);
        var one=await client.GetByteArrayAsync(direct);
        Test((await(await Range(direct,65,null)).Content.ReadAsByteArrayAsync()).SequenceEqual(one.Skip(65)),"download resumable at byte 65");
        h.DeleteRecords(device,new[]{pack.Id,pic.Id}.ToHashSet());
        Test((await client.GetAsync(link)).StatusCode==HttpStatusCode.NotFound&&File.Exists(picture),"deletion revokes preview but retains original");
        var refreshed=await client.GetFromJsonAsync<JsonElement>("/messages?offset=3&revision=0");
        Test(refreshed.GetProperty("reset").GetBoolean()&&refreshed.GetProperty("messages").GetArrayLength()==1,"re-sync after deletion");
        h.ReleasePackage(zip);
        Test(!File.Exists(zip)&&Directory.Exists(input),"ZIP cleanup retains source");
        var job=new string('e',48);
        var url=$"?id={job}&total={Hub.Block+5}&name=续传.bin&offset=";
        var firstBlock=new byte[Hub.Block];firstBlock[55]=39;
        (await client.PostAsync("/part"+url+0,new ByteArrayContent(firstBlock))).EnsureSuccessStatusCode();
        var old=h.Entries(device).Last();
        h.Disconnect(device);
        var again=h.Ask(h.Invite,new string('f',48),"测试机","127.0.0.1")!;
        h.Decide(again.Id,true);SetSession(again.Id);
        h.DeleteRecords(device,new[]{old.Id}.ToHashSet());
        var state=await (await client.PostAsJsonAsync("/progress"+url+0,new{})).Content.ReadFromJsonAsync<JsonElement>();
        Test(state.GetProperty("done").GetInt64()==Hub.Block,"checkpoint survives reconnect and reapproval");
        (await client.PostAsync("/part"+url+Hub.Block,new ByteArrayContent([1,2,3,4,5]))).EnsureSuccessStatusCode();
        var final=h.Entries(device).Last();
        var saved=File.ReadAllBytes(final.Path!);
        Test(saved[55]==39&&saved.Length==Hub.Block+5&&saved[^1]==5&&OpenTestHub(folder).Entries(device).Length==1,"resume into exactly one persistent file");
        var latest=await client.GetFromJsonAsync<JsonElement>("/messages");
        Test(latest.GetProperty("messages").GetArrayLength()==1,"delete old history preserves session isolation");
        h.Disconnect(device);
    }
}
