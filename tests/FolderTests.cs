using Huchuan;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

partial class Checks
{
    static void CheckDraftUi(MainWindow window,LanServer server){
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
        var t=typeof(MainWindow);
        void Call(string action,params object[] args)=>t.GetMethod(action,flags)!.Invoke(window,args);
        var toast=h.Ask(h.Invite,new string('2',48),"草稿测试","127.0.0.1")!;
        var second=h.Decide(toast.Id,true)!;
        var chat=Enum.Parse(t.GetNestedType("View",flags)!,"Chat");
        var input=(System.Windows.Controls.TextBox)window.FindName("Draft");
        var tray=(System.Windows.Controls.StackPanel)window.FindName("AttachmentItems");
        Call("Navigate",chat,second);
        var path=Path.Combine(root,"草稿文档.txt");File.WriteAllText(path,"附件");
        Call("SendPaths",(object)new[]{path,path});
        Call("StageScreenshot",second,server.Qr());
        input.Text="分开的草稿";
        Test(h.Entries(second).Length==0&&tray.Children.Count==2,"no immediate send, duplicates ignored");
        Call("Navigate",chat,first);
        Test(tray.Children.Count==0&&input.Text!="分开的草稿","attachments isolated by conversation");
        Call("Navigate",chat,second);
        Test(tray.Children.Count==2&&input.Text=="分开的草稿","per-device draft restored");
        var remove=(System.Windows.Controls.Button)((System.Windows.Controls.Grid)tray.Children[1]).Children[1];
        remove.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Test(tray.Children.Count==1&&File.Exists(path)&&h.Entries(second).Length==0,"remove a staged screenshot without sending");
        Call("SubmitDraft");Call("SubmitDraft");
        Test(h.Entries(second).Length==2&&tray.Children.Count==0&&input.Text.Length==0,"one submission for attachment and text, no double send");
        Call("SendPaths",(object)new[]{path});
        File.AppendAllText(path,"变动");Call("SubmitDraft");
        Test(h.Entries(second).Length==2&&tray.Children.Count==1,"changed source kept in draft");
        Call("ClearAttachments",window,new System.Windows.RoutedEventArgs());
        Test(tray.Children.Count==0,"clear attachments");
        var store=Path.Combine(root,"待发送文件夹");Directory.CreateDirectory(store);
        var entry=h.SendFolder(store,h.ScanFolder(store,default),h.Connected(second));
        h.Folders[entry.Id]=new FolderJob(second,entry,entry.Id);
        Call("RenderFeed");
        Call("UpdateTasks");
        Test(entry.Tree?.Files==0&&((System.Windows.Controls.TextBlock)window.FindName("TaskCaption")).Text.Contains("1"),"folder bubble and task controls render");
    }
    static async Task FolderFlow(Hub from,Hub to,string sender,string receiver,byte[] contents){
        foreach(var path in new[]{"../evil.txt","folder/../evil","C:/bad","/root","trick\\x","dupe.","a:stream","AUX.txt","a//x"}){
            bool denied=false;
            try{new FolderMap([new(path,5)]).Validate(true);}catch(InvalidDataException){denied=true;}
            Test(denied,"reject invalid relative names: "+path);
        }
        bool collision=false;
        try{new FolderMap([new("hi.exe",1),new("HI.exe.download",1)]).Validate(true);}catch(InvalidDataException){collision=true;}
        Test(collision,"reject conflicting names after sanitizing");
        string source=Path.Combine(root,"文件夹样例");
        Directory.CreateDirectory(Path.Combine(source,"测试","空目录"));
        string big=Path.Combine(source,"测试","大文件.bin");
        File.WriteAllBytes(big,contents);
        File.WriteAllText(Path.Combine(source,"测试","文档.txt"),"内容");
        File.WriteAllBytes(Path.Combine(source,"空文件.bin"),[]);
        File.WriteAllText(Path.Combine(source,"程序.exe"),"plain sample");
        var map=from.ScanFolder(source,default);
        Test(map.Files==4&&map.Nodes.Length==6,"folder background scan including empty directories");
        Directory.CreateDirectory(Path.Combine(to.Options.Folder,"文件夹样例"));
        to.Configure(to.Options with{ConfirmFolderMB=0});
        bool decision=false;
        to.ApproveFolder=(peer,name,files,size,ct)=>Task.FromResult(decision&&files==4);
        var refused=from.SendFolder(source,map,from.Connected(sender));
        await WaitUntil(()=>from.Delivery(refused.Id)=="未送达","receiver declined the folder");
        Test(to.Entries(receiver).All(m=>m.Tree==null),"decline has no receiving entry");
        decision=true;
        from.RetryFolder(from.Folders[refused.Id]);
        await WaitUntil(()=>from.Delivery(refused.Id)=="已送达","retry after permission granted");
        var copy=to.Entries(receiver).Single(m=>m.Tree!=null);
        Test(copy.Text=="文件夹样例 (1)"&&Directory.Exists(Path.Combine(copy.Path!,"测试","空目录"))&&
            File.Exists(Path.Combine(copy.Path!,"程序.exe.download"))&&new FileInfo(Path.Combine(copy.Path!,"空文件.bin")).Length==0,
            "one incoming folder with empty folder/file, unique name and safe executable");
        string received=Path.Combine(copy.Path!,"测试","大文件.bin");
        Test(File.ReadAllBytes(received).SequenceEqual(contents)&&File.GetLastWriteTimeUtc(received)==File.GetLastWriteTimeUtc(big)&&
            !Directory.Exists(Path.Combine(from.DataPath,"Packages")),"native multi-block direct copy preserves timestamp and avoids ZIP");
        using var buffer=new MemoryStream();
        await from.WriteArchive(refused,buffer,default);
        buffer.Position=0;
        using var zip=new ZipArchive(buffer,ZipArchiveMode.Read);
        Test(zip.Entries.Count==6&&zip.GetEntry("文件夹样例/测试/大文件.bin")!.Length==contents.Length,"streamed browser archive");
        Entry partial;
        using(var locked=File.Open(big,FileMode.Open,FileAccess.Read,FileShare.None)){
            partial=from.SendFolder(source,map,from.Connected(sender));
            await WaitUntil(()=>from.Delivery(partial.Id)=="未送达","folder continues after locked child");
            Test(from.Folders[partial.Id].Finished==3,"one failed file, three delivered");
        }
        var job=from.Folders[partial.Id];
        from.RetryFolder(job);
        await WaitUntil(()=>from.Delivery(partial.Id)=="已送达","retry only the missing file");
        Test(to.Entries(receiver).Count(m=>m.Tree!=null)==2&&job.Count==job.Finished&&
            File.ReadAllBytes(Path.Combine(to.Entries(receiver).Last().Path!,"测试","大文件.bin")).SequenceEqual(contents),
            "folder retry reused its original target and chat bubble");
        var pause=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool asked=false;
        to.ApproveFolder=(_,_,_,_,_)=>{asked=true;return pause.Task;};
        var pending=from.SendFolder(source,map,from.Connected(sender));
        var task=from.Folders[pending.Id];
        await WaitUntil(()=>asked,"folder waits for consent");
        var reply=to.Add(receiver,"正在确认");
        await WaitUntil(()=>to.Delivery(reply.Id)=="已送达","opposite direction stays active during folder confirmation");
        task.Paused=true;
        pause.SetResult(true);
        await WaitUntil(()=>to.Entries(receiver).Count(m=>m.Tree!=null)==3,"receiver accepted paused task");
        Test(task.Finished==0,"no data sent while paused");
        task.Cancelled=true;
        await WaitUntil(()=>task.Result=="已取消"&&to.Entries(receiver).Last().FolderResult=="已取消","cancel propagated");
        to.Configure(to.Options with{ConfirmFolderMB=1024});
    }
}
