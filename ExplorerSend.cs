using Microsoft.Win32;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Huchuan;

public static class ExplorerSend
{
    static readonly string[] Roots=[@"*\shell\Huchuan.Send",@"Directory\shell\Huchuan.Send"];
    const string Classes=@"Software\Classes\";
    static string Pipe=>"Huchuan.Send."+WindowsIdentity.GetCurrent().User!.Value+"."+System.Diagnostics.Process.GetCurrentProcess().SessionId+Edition.InstanceSuffix;
    public static string Command(string exe)=>"\""+exe+"\" --send \"%1\"";
    public static string[] Parse(string[] args)=>args.Length>1&&args[0]=="--send"?
        args.Skip(1).Where(p=>Path.IsPathFullyQualified(p)&&!p.Contains('"')).ToArray():[];
    public static bool Registered(){
        using var k=Registry.CurrentUser.OpenSubKey(Classes+Roots[0]+@"\command");
        return k?.GetValue("") as string==Command(Environment.ProcessPath!);
    }
    public static void Register(bool enable){
        foreach(string root in Roots){
            var key=Classes+root;
            if(enable){
                using var verb=Registry.CurrentUser.CreateSubKey(key);
                verb.SetValue("","通过互传发送…");
                verb.SetValue("Icon","\""+Environment.ProcessPath+"\",0");
                verb.SetValue("MultiSelectModel","Document");
                using var command=verb.CreateSubKey("command");
                command.SetValue("",Command(Environment.ProcessPath!));
            }else{
                using(var current=Registry.CurrentUser.OpenSubKey(key+@"\command"))
                    if(current?.GetValue("") as string!=Command(Environment.ProcessPath!))continue;
                Registry.CurrentUser.DeleteSubKey(key+@"\command",false);
                Registry.CurrentUser.DeleteSubKey(key,false);
            }
        }
    }
    public static void NotifyRunning(string[] paths,string? channel=null){
        using var pipe=new NamedPipeClientStream(".",channel??Pipe,PipeDirection.InOut,PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous);
        pipe.Connect(8000);
        var buffer=JsonSerializer.SerializeToUtf8Bytes(paths);
        pipe.Write(BitConverter.GetBytes(buffer.Length));pipe.Write(buffer);
        using var timeout=new CancellationTokenSource(8000);
        var ack=new byte[1];
        pipe.ReadExactlyAsync(ack,timeout.Token).AsTask().GetAwaiter().GetResult();
        if(ack[0]!=1)throw new IOException();
    }
    public static async Task Listen(Action<string[]> enqueue,CancellationToken stop,string? channel=null){
        while(!stop.IsCancellationRequested){
            try{
                await using var pipe=new NamedPipeServerStream(channel??Pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(4000);
                var size=new byte[4];await pipe.ReadExactlyAsync(size,timeout.Token);
                int n=BitConverter.ToInt32(size);
                if(n is <2 or >1048576)continue;
                var buffer=new byte[n];await pipe.ReadExactlyAsync(buffer,timeout.Token);
                var paths=JsonSerializer.Deserialize<string[]>(buffer);
                if(paths==null||paths.Any(p=>string.IsNullOrEmpty(p)||!Path.IsPathFullyQualified(p)))continue;
                enqueue(paths);
                pipe.WriteByte(1);
            }catch(OperationCanceledException){}
            catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){
                await Task.Delay(200);
            }
        }
    }
}

public partial class MainWindow
{
    readonly CancellationTokenSource lifetime=new();
    readonly List<string> queued=new();
    CancellationTokenSource? packing;
    void ExplorerCaption()=>ExplorerButton.Content=ExplorerSend.Registered()?"移除右键菜单":"启用右键发送";
    void ToggleExplorer(object sender,RoutedEventArgs e){
        bool enable=!ExplorerSend.Registered();
        ExplorerSend.Register(enable);ExplorerCaption();
        Notify(enable?"已为当前用户添加右键菜单":"已移除右键菜单");
    }
    void QueuePaths(string[] paths){
        foreach(var p in paths)
            if(!queued.Contains(p,StringComparer.OrdinalIgnoreCase))queued.Add(p);
        PendingFiles.Visibility=Vis(queued.Count>0);
        if(queued.Count==0)return;
        PendingSummary.Text=$"待发送 {queued.Count} 项  ·  "+Path.GetFileName(queued[0]);
        PendingSummary.ToolTip=string.Join(Environment.NewLine,queued.Take(20));
    }
    void ClearPending(object sender,RoutedEventArgs e){queued.Clear();QueuePaths([]);}
    void Destination(Button button,Action<string> choose){
        var menu=new ContextMenu{PlacementTarget=button,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom};
        foreach(var d in hub.Devices()){
            var option=Item(menu,d.Peer.Name+(d.Online?"":"  ·  离线"),"\uE8EA",()=>choose(d.Peer.Key));
            option.IsEnabled=d.Online;
        }
        if(menu.Items.Count>0)menu.Items.Add(new Separator());
        Item(menu,"扫码连接设备","\uED14",()=>Navigate(View.Scan));
        menu.IsOpen=true;
    }
    void PendingDestination(object sender,RoutedEventArgs e){
        var batch=queued.ToArray();
        Destination((Button)sender,key=>{
            if(packing!=null){Notify("请等待当前打包完成");return;}
            Navigate(View.Chat,key);
            foreach(string p in batch)queued.Remove(p);
            QueuePaths([]);
            SendBatch(key,batch);
        });
    }
    void ChooseDirectory(object sender,RoutedEventArgs e){
        var dialog=new Microsoft.Win32.OpenFolderDialog{Title="将文件夹打包为 ZIP 发送",Multiselect=true};
        if(dialog.ShowDialog(this)==true)SendPaths(dialog.FolderNames);
    }
    void CancelPackage(object sender,RoutedEventArgs e)=>packing?.Cancel();
    async void SendBatch(string key,string[] paths){
        if(packing!=null){Error("请等待当前打包完成后再发送文件。");return;}
        using var stop=new CancellationTokenSource();
        try{
            foreach(var path in paths){
                stop.Token.ThrowIfCancellationRequested();
                if(File.Exists(path))hub.Add(key,Path.GetFileName(path),path);
                else if(Directory.Exists(path)){
                    packing=stop;Packaging.Visibility=Visibility.Visible;
                    PackageText.Text="正在打包  ·  "+Path.GetFileName(path);
                    var zip=await Task.Run(()=>hub.Pack(path,stop.Token));
                    try{
                        stop.Token.ThrowIfCancellationRequested();
                        hub.Add(key,Path.GetFileName(zip),zip);
                    }catch{hub.ReleasePackage(zip);throw;}
                }else throw new FileNotFoundException("找不到文件或目录："+path);
            }
        }catch(OperationCanceledException){Notify("已取消，之前发送的项目不受影响");}
        catch(Exception ex){Error("已停止发送："+ex.Message);}
        finally{packing=null;Packaging.Visibility=Visibility.Collapsed;}
    }
}
