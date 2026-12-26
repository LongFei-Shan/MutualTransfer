using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Huchuan;

public partial class MainWindow
{
    readonly List<Action> refreshCards=new();
    Window? taskWindow;
    StackPanel? taskList;
    string taskSignature="";
    readonly List<Action> liveTasks=new();
    void ThresholdChanged(object sender,SelectionChangedEventArgs e){
        if(FolderThreshold.SelectedItem is ComboBoxItem opt&&int.TryParse((string)opt.Tag,out int mb)&&mb!=hub.Options.ConfirmFolderMB)
            hub.Configure(hub.Options with{ConfirmFolderMB=mb});
    }
    Window Dialog(string title,FrameworkElement content,double width){
        var window=new Window{Title=title,Owner=this,Background=B("Paper"),Foreground=B("Ink"),FontFamily=FontFamily,FontSize=14,
            Content=content,Width=width,WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false};
        window.Resources.MergedDictionaries.Add(Resources);
        return window;
    }
    Button Small(string text,Action onClick){
        var button=new Button{Content=text,FontSize=12,Padding=new Thickness(7,5,7,5),Foreground=B("Blue")};
        button.Click+=(_,_)=>onClick();return button;
    }
    bool FolderDialog(string peer,string name,int files,long bytes,int dirs,bool receiving,bool web,CancellationToken ct){
        var panel=new StackPanel{Margin=new Thickness(25,22,25,20)};
        var heading=Label(receiving?"接收文件夹":"发送文件夹",19);
        heading.FontWeight=FontWeights.Bold;panel.Children.Add(heading);
        var info=new DockPanel{Margin=new Thickness(0,20,0,18)};
        var icon=FolderIcon();
        icon.Margin=new Thickness(0,0,14,0);info.Children.Add(icon);
        var lines=new StackPanel();
        var title=Label(name,16);title.ToolTip=name;title.FontWeight=FontWeights.SemiBold;lines.Children.Add(title);
        lines.Children.Add(Label($"{Size(bytes)}  ·  {files:N0} 个文件"+(dirs>=0?$"  ·  {dirs:N0} 个子目录":""),13,"Quiet"));
        info.Children.Add(lines);panel.Children.Add(info);
        panel.Children.Add(Label((receiving?"来自  ":"发送给  ")+peer));
        var tip=Label(receiving?"保存到 "+hub.Options.Folder+"。同名文件夹将自动编号。":
            web?"对方可在网页逐项下载或按需下载 ZIP。请保留原文件并保持连接。":
            "直接传输目录和文件，保留空目录与文件修改时间。跳过目录链接和互传数据目录。",13,"Quiet");
        tip.TextWrapping=TextWrapping.Wrap;tip.LineHeight=22;tip.Margin=new Thickness(0,9,0,20);panel.Children.Add(tip);
        var dialog=Dialog(receiving?"确认接收文件夹":"确认发送文件夹",panel,414);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var no=new Button{Content=receiving?"拒绝":"取消",IsCancel=true,Margin=new Thickness(0,0,10,0)};
        var yes=new Button{Style=(Style)FindResource("Primary"),Content=receiving?"确认接收":"确认发送",IsDefault=!receiving};
        no.Click+=(_,_)=>dialog.DialogResult=false;
        yes.Click+=(_,_)=>dialog.DialogResult=true;
        actions.Children.Add(no);actions.Children.Add(yes);panel.Children.Add(actions);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        if(receiving){
            deadline.CancelAfter(TimeSpan.FromSeconds(100));
            if(!IsActive)tray?.ShowBalloonTip(4000,"互传","有文件夹待确认，请打开互传。",System.Windows.Forms.ToolTipIcon.Info);
        }
        using var registration=deadline.Token.Register(()=>Dispatcher.InvokeAsync(()=>{if(dialog.IsVisible)dialog.Close();}));
        return !deadline.IsCancellationRequested&&dialog.ShowDialog()==true&&!deadline.IsCancellationRequested;
    }
    async Task<bool> ConfirmDirectory(Session target,string path,FolderMap? known=null){
        if(packing!=null){Error("请等待当前文件夹统计完成。");return false;}
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,target.Stop.Token);
        try{
            packing=cts;Packaging.Visibility=Visibility.Visible;
            string name=new DirectoryInfo(path).Name;
            PackageText.Text="正在统计文件夹  ·  "+name;
            var map=known??await Task.Run(()=>hub.ScanFolder(path,cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            Packaging.Visibility=Visibility.Collapsed;
            var peer=hub.Devices().First(d=>d.Peer.Key==target.Key).Peer;
            if(!FolderDialog(peer.Name,name,map.Files,map.Total,map.Nodes.Length-map.Files,false,!peer.Desktop,cts.Token))return false;
            cts.Token.ThrowIfCancellationRequested();
            hub.SendFolder(path,map,target);
            return true;
        }catch(OperationCanceledException){if(!closed)Notify("已取消文件夹发送");}
        catch(Exception ex){Error("文件夹未发送。"+ex.Message);}
        finally{packing=null;Packaging.Visibility=Visibility.Collapsed;}
        return false;
    }
    void OpenDirectory(string path){
        if(!Directory.Exists(path)){Error("文件夹已移动或删除。");return;}
        Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),"\""+path+"\"");
    }
    FrameworkElement FolderIcon(){
        var shape=new System.Windows.Shapes.Path{Fill=ColorBrush("#EAAA36"),Stretch=Stretch.Uniform,
            Data=Geometry.Parse("M1,7 Q1,4 4,4 L15,4 L20,9 L37,9 Q40,9 40,12 L40,31 Q40,34 37,34 L4,34 Q1,34 1,31 Z")};
        var face=new Border{CornerRadius=new CornerRadius(3),Background=ColorBrush("#FFC657"),Height=21,Margin=new Thickness(0,9,0,0)};
        var box=new Grid{Width=39,Height=30,VerticalAlignment=VerticalAlignment.Center};
        box.Children.Add(shape);box.Children.Add(face);return box;
    }
    void InspectFolder(Entry m){
        var layout=new DockPanel{Margin=new Thickness(18)};
        var title=Label(m.Text+"  ·  "+m.Tree!.Files+" 个文件  ·  "+Size(m.Size),16);
        title.FontWeight=FontWeights.Bold;title.Margin=new Thickness(0,0,0,12);
        DockPanel.SetDock(title,Dock.Top);layout.Children.Add(title);
        var report=new ListBox{Height=380,Background=B("Side"),Foreground=B("Ink"),BorderThickness=new Thickness(0)};
        hub.Folders.TryGetValue(m.Id,out var job);
        report.ItemsSource=m.Tree.Nodes.Select((node,i)=>node.Directory?"▸  "+node.Name+"/":
            (job==null?"":job.Complete(i)?"✓  ":job.ErrorAt(i)!=null?"失败  ":"待传  ")+node.Name+"   ·   "+Size(node.Size)+
            (job?.ErrorAt(i) is string err?"   ·   "+err:"")).ToArray();
        layout.Children.Add(report);
        Dialog("文件清单",layout,570).ShowDialog();
    }
    void Retry(FolderJob task){
        try{hub.RetryFolder(task);}
        catch(Exception ex){Notify(ex.Message);}
    }
    FrameworkElement TaskPanel(FolderJob job,List<Action> actions){
        var panel=new StackPanel{Margin=new Thickness(0,4,0,2)};
        var bar=new ProgressBar{Minimum=0,Maximum=1,Height=5,BorderThickness=new Thickness(0),Foreground=B("Blue"),Background=B("Line"),Margin=new Thickness(0,6,0,6)};
        var value=Label("",12,"Quiet");var name=Label("",12,"Quiet");
        var speed=Label("",12,"Quiet");var timing=Label("",12,"Quiet");
        speed.Margin=new Thickness(0,3,0,2);
        name.Margin=new Thickness(0,3,0,0);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var pause=Small("暂停",()=>{job.Paused=!job.Paused;UpdateTasks();});
        var cancel=Small("取消",()=>{if(Confirm("停止这次文件夹传输？已接收的完整文件会保留。")){job.Cancelled=true;job.Paused=false;}});
        var retry=Small("重试未完成文件",()=>Retry(job));
        var details=Small("查看详情",()=>InspectFolder(job.Message));
        foreach(var b in new[]{pause,cancel,retry,details})buttons.Children.Add(b);
        panel.Children.Add(bar);panel.Children.Add(value);panel.Children.Add(speed);panel.Children.Add(timing);panel.Children.Add(name);panel.Children.Add(buttons);
        void Refresh(){
            long bytes=Interlocked.Read(ref job.Bytes);
            double fraction=job.Message.Size>0?(double)bytes/job.Message.Size:(double)job.Finished/Math.Max(1,job.Count);
            bool active=job.Active;
            bar.Value=Math.Clamp(fraction,0,1);
            bar.Visibility=Vis(active);
            value.Text=job.Status+"  ·  "+job.Finished+"/"+job.Count+" 个文件"+(active?$"    {fraction:P0}":"");
            speed.Visibility=timing.Visibility=Vis(active&&job.Started&&!job.Paused);
            speed.Text=Speeds(job.Rates);
            timing.Text=Estimate(job.Rates)+(job.Rates.FilesPerSecond>0?$"   ·   {job.Rates.FilesPerSecond:0.#} 个/秒":"");
            name.Text=job.Current;name.ToolTip=job.Current;name.Visibility=Vis(active&&job.Current.Length>0);
            pause.Visibility=cancel.Visibility=Vis(active&&!job.Cancelled);
            pause.Content=job.Paused?"继续":"暂停";
            retry.Visibility=Vis(!active&&!job.Cancelled&&job.Message.Outgoing&&job.Result!="已送达");
        }
        Refresh();actions.Add(Refresh);return panel;
    }
    void FolderBubble(StackPanel body,ContextMenu menu,Entry m,HorizontalAlignment align){
        var wrap=new StackPanel{Width=284};
        var icon=FolderIcon();
        icon.Margin=new Thickness(0,0,14,0);
        var panel=new DockPanel();panel.Children.Add(icon);
        var lines=new StackPanel();
        var name=Label(m.Text,15);name.FontWeight=FontWeights.SemiBold;name.ToolTip=m.Text;
        lines.Children.Add(name);
        lines.Children.Add(Label(Size(m.Size)+"  ·  "+m.Tree!.Files+" 个文件",12,"Quiet"));
        panel.Children.Add(lines);
        var open=new Button{Content=panel,HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(0,4,0,4),ToolTip=m.Path};
        open.Click+=(_,_)=>OpenDirectory(m.Path!);
        wrap.Children.Add(open);
        hub.Folders.TryGetValue(m.Id,out var task);
        if(task!=null)wrap.Children.Add(TaskPanel(task,refreshCards));
        else{
            string status=m.FolderResult??(m.Outgoing?"已发送 · 送达状态未知":"本机记录");
            var row=new DockPanel();
            var details=Small("查看文件清单",()=>InspectFolder(m));
            DockPanel.SetDock(details,Dock.Right);row.Children.Add(details);row.Children.Add(Label(status,12,"Quiet"));wrap.Children.Add(row);
        }
        body.Children.Add(new Border{Child=wrap,Padding=new Thickness(13,10,13,5),Background=B("Paper"),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),BorderBrush=B("Line"),ContextMenu=menu});
        var link=Small("打开文件夹",()=>OpenDirectory(m.Path!));link.HorizontalAlignment=align;body.Children.Add(link);
        Item(menu,"打开文件夹","\uE8B7",()=>OpenDirectory(m.Path!));
        Item(menu,"打开所在位置","\uE8DA",()=>Locate(m.Path!));
        Item(menu,"复制文件夹","\uE8C8",()=>{if(Directory.Exists(m.Path))SetClipboard(FileData(m.Path!),"文件夹已复制");else Error("找不到原文件夹。");});
        Item(menu,"复制完整路径","\uE71B",()=>CopyText(m.Path!));
        Item(menu,"查看文件清单","\uE8FD",()=>InspectFolder(m));
        if(task is {Active:false,Cancelled:false,Message.Outgoing:true}&&task.Result!="已送达")
            Item(menu,"仅重试未完成文件","\uE72C",()=>Retry(task));
    }
    void ShowTasks(object sender,RoutedEventArgs e){
        if(taskWindow!=null){taskWindow.Activate();return;}
        taskList=new StackPanel{Margin=new Thickness(18,10,18,18)};
        taskWindow=Dialog("传输任务 · 本次运行",new ScrollViewer{Content=taskList,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Height=432},495);
        taskWindow.Closed+=(_,_)=>{taskWindow=null;taskList=null;taskSignature="";liveTasks.Clear();};
        UpdateTasks();taskWindow.Show();
    }
    void UpdateTasks(){
        var jobs=hub.Folders.Values.ToArray();
        var files=hub.Transfers.ToArray();
        foreach(var job in jobs){
            if(job.Active&&job.Started)job.Rates.Sample(job.Clock.Elapsed.TotalSeconds,
                Interlocked.Read(ref job.Bytes),job.Message.Size,Volatile.Read(ref job.Finished),job.Count,job.Paused);
        }
        foreach(var pair in files){
            var t=pair.Value;
            t.Rates.Sample(t.Watch.Elapsed.TotalSeconds,Interlocked.Read(ref t.Done)-t.Initial,t.Length-t.Initial);
        }
        foreach(var refresh in refreshCards)refresh();
        var waiting=pendingDrafts.Where(p=>p.Value.Message.File&&!hub.Transfers.ContainsKey(p.Key)).ToArray();
        int count=jobs.Count(x=>x.Active)+files.Length+waiting.Length;
        TaskCaption.Text=count==0?"传输任务":"传输任务  ·  "+count;
        if(taskList==null)return;
        string signature="tasks/"+string.Join("/",jobs.Select(j=>j.Message.Id))+";"+string.Join("/",files.Select(f=>f.Key))+
            ";"+string.Join("/",waiting.Select(t=>t.Key))+";"+string.Join("/",failedDrafts.Keys);
        if(taskSignature!=signature){
            taskSignature=signature;
            taskList.Children.Clear();liveTasks.Clear();
            var peers=hub.Devices().ToDictionary(d=>d.Peer.Key,d=>d.Peer.Name);
            if(jobs.Length+files.Length+waiting.Length+failedDrafts.Count==0)taskList.Children.Add(Label("当前没有传输任务",14,"Quiet"));
            foreach(var pair in files){
                var t=pair.Value;
                taskList.Children.Add(Label((t.Outgoing?"发送  ·  ":"接收  ·  ")+peers.GetValueOrDefault(t.Key)+"  ·  "+t.Name));
                var progress=Label("",13,"Quiet");taskList.Children.Add(progress);
                liveTasks.Add(()=>progress.Text=Size(Interlocked.Read(ref t.Done))+" / "+Size(t.Length)+"  ·  "+Speeds(t.Rates)+"\n"+Estimate(t.Rates));
            }
            foreach(var item in waiting)
                taskList.Children.Add(Label("等待发送确认  ·  "+peers.GetValueOrDefault(item.Value.Key)+"  ·  "+item.Value.Message.Text));
            foreach(var item in failedDrafts.Values){
                var row=new DockPanel{Margin=new Thickness(0,8,0,4)};
                var go=Small("回到会话",()=>{taskWindow?.Close();Navigate(View.Chat,item.Key);});
                DockPanel.SetDock(go,Dock.Right);row.Children.Add(go);
                row.Children.Add(Label("未确认送达  ·  "+peers.GetValueOrDefault(item.Key)+"  ·  "+item.Message.Text));
                taskList.Children.Add(row);
            }
            foreach(var job in jobs.OrderByDescending(j=>j.Active).ThenByDescending(j=>j.Message.Time)){
                var header=Label((job.Message.Outgoing?"发送  ·  ":"接收  ·  ")+peers.GetValueOrDefault(job.Key)+"  ·  "+job.Message.Text);
                header.Margin=new Thickness(0,15,0,0);header.FontWeight=FontWeights.SemiBold;
                taskList.Children.Add(header);taskList.Children.Add(TaskPanel(job,liveTasks));taskList.Children.Add(new Separator());
            }
        }
        foreach(var refresh in liveTasks)refresh();
    }
}
