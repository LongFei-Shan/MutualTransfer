using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;

namespace Huchuan;

public partial class MainWindow
{
    bool multi;
    readonly HashSet<string> marked=new();
    Entry[] visibleBatch=[];
    Entry[] Chosen()=>selected==null?[]:hub.Entries(selected,int.MaxValue).Where(m=>marked.Contains(m.Id)).ToArray();
    void ToggleMulti(object sender,RoutedEventArgs e){
        if(multi)EndMulti();else StartMulti(null);
    }
    void StartMulti(Entry? message){
        multi=true;marked.Clear();
        if(message!=null)marked.Add(message.Id);
        var at=Scroll.VerticalOffset;
        lastFeed=null;Update();Scroll.ScrollToVerticalOffset(at);
    }
    void EndMulti(){
        multi=false;marked.Clear();lastFeed=null;Update();
    }
    FrameworkElement Selectable(FrameworkElement row,Entry m){
        var grid=new Grid{Margin=new Thickness(0,1,0,3)};
        row.IsHitTestVisible=false;row.IsEnabled=true;
        row.Margin=new Thickness(34,7,5,5);
        grid.Children.Add(row);
        var check=new CheckBox{
            IsChecked=marked.Contains(m.Id),VerticalContentAlignment=VerticalAlignment.Center,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,Background=Brushes.Transparent,
            Content=new Border{Background=Brushes.Transparent},Margin=new Thickness(8,0,0,0)
        };
        System.Windows.Automation.AutomationProperties.SetName(check,"选择 "+m.Text);
        var highlight=new Border{CornerRadius=new CornerRadius(10),Background=marked.Contains(m.Id)?B("Tint"):Brushes.Transparent};
        grid.Children.Insert(0,highlight);
        grid.Children.Add(check);
        check.Click+=(_,_)=>{
            if(check.IsChecked==true)marked.Add(m.Id);else marked.Remove(m.Id);
            highlight.Background=marked.Contains(m.Id)?B("Tint"):Brushes.Transparent;
            CountMarked();
        };
        grid.MouseLeftButtonUp+=(_,e)=>{
            if(e.Handled)return;
            check.IsChecked=check.IsChecked!=true;
            check.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        };
        return grid;
    }
    void CountMarked(){
        SelectedCount.Text=$"已选 {marked.Count} 条";
        ForwardButton.IsEnabled=DeleteButton.IsEnabled=marked.Count>0;
        SaveButton.IsEnabled=Chosen().Any(m=>m.File&&m.Tree==null);
    }
    void SelectVisible(object sender,RoutedEventArgs e){
        bool remove=visibleBatch.All(m=>marked.Contains(m.Id));
        foreach(var m in visibleBatch){if(remove)marked.Remove(m.Id);else marked.Add(m.Id);}
        var at=Scroll.VerticalOffset;
        RenderFeed();Scroll.ScrollToVerticalOffset(at);
    }
    void ForwardMany(object sender,RoutedEventArgs e){
        var list=Chosen();
        string key=selected!;
        Destination((Button)sender,async target=>{
            int sent=0;
            try{
                foreach(var m in list){
                    if(m.Tree!=null){
                        if(!await ConfirmDirectory(hub.Connected(target),m.Path!,m.Tree))break;
                    }else hub.Forward(key,m.Id,target);
                    sent++;
                }
                EndMulti();Notify($"已发送 {sent} 条消息");
            }catch(Exception ex){
                marked.ExceptWith(list.Take(sent).Select(m=>m.Id));RenderFeed();
                Error($"已发送 {sent} 条，剩余未发送。"+ex.Message);
            }
        });
    }
    async void SaveMany(object sender,RoutedEventArgs e){
        var files=Chosen().Where(m=>m.File&&m.Tree==null).ToArray();
        var picker=new Microsoft.Win32.OpenFolderDialog{Title="批量保存选中的文件和图片"};
        if(files.Length==0||picker.ShowDialog(this)!=true)return;
        var folder=picker.FolderName;
        SaveButton.IsEnabled=false;
        var count=await Task.Run(()=>{
            int saved=0;
            foreach(var file in files){
                try{
                    if(!file.Matches(new FileInfo(file.Path!)))continue;
                    string name=Path.GetFileName(file.Path!);
                    string dest=Path.Combine(folder,name);
                    for(int i=1;File.Exists(dest)||Directory.Exists(dest);i++)
                        dest=Path.Combine(folder,$"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                    File.Copy(file.Path!,dest,false);saved++;
                }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
            }
            return saved;
        });
        CountMarked();
        Notify(count==files.Length?$"已保存 {count} 个文件":$"已保存 {count} 个，跳过 {files.Length-count} 个不可用文件");
    }
    void DeleteMany(object sender,RoutedEventArgs e)=>DeleteMessages(Chosen());
    void DeleteMessages(Entry[] list){
        if(list.Length==0||selected==null)return;
        var key=selected;
        var recycle=new CheckBox{Content="同时将收到的文件移到回收站",Foreground=B("Ink"),Margin=new Thickness(0,16,0,0),
            Visibility=Vis(list.Any(m=>m.File&&!m.Outgoing&&m.Tree==null)),IsChecked=false};
        var box=new StackPanel{Margin=new Thickness(22)};
        box.Children.Add(new TextBlock{Text=$"删除 {list.Length} 条消息？",FontWeight=FontWeights.Bold,FontSize=17});
        box.Children.Add(new TextBlock{Text="将删除本机记录，网页刷新后无法再下载这些文件。对方电脑上的记录、已接收的文件和本机发送的原件会保留。",Margin=new Thickness(0,10,0,0),TextWrapping=TextWrapping.Wrap});
        box.Children.Add(recycle);
        var dialog=new Window{Owner=this,Title="删除记录",ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Width=404,SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,Background=B("Paper"),Foreground=B("Ink"),FontFamily=FontFamily,FontSize=14,Content=box};
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,22,0,0)};
        var cancel=new Button{Content="取消",IsCancel=true,Padding=new Thickness(17,7,17,7),IsDefault=true};
        var delete=new Button{Content="删除",Foreground=Brushes.White,Background=ColorBrush("#CF4042"),Padding=new Thickness(17,7,17,7),Margin=new Thickness(10,0,0,0)};
        cancel.Click+=(_,_)=>dialog.DialogResult=false;
        delete.Click+=(_,_)=>dialog.DialogResult=true;
        actions.Children.Add(cancel);actions.Children.Add(delete);box.Children.Add(actions);
        if(dialog.ShowDialog()!=true)return;
        var removed=hub.DeleteRecords(key,list.Select(m=>m.Id).ToHashSet());
        int skipped=0;
        foreach(var m in removed.Where(m=>m.File&&m.Tree==null).DistinctBy(m=>m.Path,StringComparer.OrdinalIgnoreCase)){
            if(m.Outgoing){hub.ReleasePackage(m.Path!);continue;}
            if(recycle.IsChecked!=true)continue;
            try{
                if(!m.Matches(new FileInfo(m.Path!))||hub.StillReferenced(m.Path!)||
                   new DriveInfo(Path.GetPathRoot(m.Path!)!).DriveType!=DriveType.Fixed){skipped++;continue;}
                FileSystem.DeleteFile(m.Path!,UIOption.AllDialogs,RecycleOption.SendToRecycleBin,UICancelOption.ThrowException);
            }catch(Exception){skipped++;}
        }
        EndMulti();
        Notify($"已删除 {removed.Length} 条记录"+(skipped>0?$"，保留 {skipped} 个文件":""));
    }
}
