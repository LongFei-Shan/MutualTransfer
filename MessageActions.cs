using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Huchuan;

public partial class MainWindow
{
    string category="全部";
    bool draggingMessage;
    int toastId;
    static readonly SemaphoreSlim decoders=new(3);
    static bool MatchesFilter(Entry message,string kind,string search)=>
        message.Text.Contains(search,StringComparison.OrdinalIgnoreCase)&&(kind switch{
            "图片"=>message.IsPicture,
            "文件"=>message.File&&!message.IsPicture,
            "文字"=>!message.File,
            _=>true
        });
    void ClearSearch(object sender,RoutedEventArgs e){Search.Clear();Search.Focus();}
    void FilterByKind(object sender,RoutedEventArgs e){
        category=(string)((Button)sender).Content;limit=80;RenderFeed();
    }
    async void Notify(string message){
        var id=++toastId;
        ToastLabel.Text=message;
        Toast.Visibility=Visibility.Visible;
        await Task.Delay(1900);
        if(id==toastId)Toast.Visibility=Visibility.Collapsed;
    }
    MenuItem Item(ItemsControl menu,string name,string glyph,Action? action=null){
        var item=new MenuItem{
            Header=new TextBlock{Text=name,Margin=new Thickness(3,4,12,4),MaxWidth=260,TextTrimming=TextTrimming.CharacterEllipsis},
            Icon=new TextBlock{Text=glyph,FontFamily=new FontFamily("Segoe MDL2 Assets"),FontSize=14}
        };
        if(action!=null)item.Click+=(_,_)=>action();
        menu.Items.Add(item);
        return item;
    }
    void Sharing(ContextMenu menu,Entry m,string source){
        menu.Items.Add(new Separator());
        var forward=Item(menu,"转发到设备","\uE72A");
        var resend=Item(menu,"重新发送","\uE724",()=>Relay(m,source,source));
        menu.Opened+=(_,_)=>{
            var peers=hub.Devices();
            var own=peers.First(p=>p.Peer.Key==source);
            resend.IsEnabled=own.Online;
            forward.Items.Clear();
            foreach(var target in peers.Where(p=>p.Peer.Key!=source)){
                var peer=target.Peer;
                var entry=Item(forward,peer.Name+(target.Online?"":"  ·  离线"),"\uE8EA",()=>Relay(m,source,peer.Key));
                entry.IsEnabled=target.Online;
            }
            if(forward.Items.Count==0)Item(forward,"暂无其他设备","\uE8EA").IsEnabled=false;
            forward.Items.Add(new Separator());
            Item(forward,"连接新设备…","\uED14",()=>Navigate(View.Scan));
        };
    }
    async void Relay(Entry m,string source,string destination){
        var target=hub.Devices().FirstOrDefault(l=>l.Peer.Key==destination);
        if(target?.Online!=true){Error("目标设备已离线，请重新连接。");return;}
        try{
            if(m.Tree!=null){await ConfirmDirectory(hub.Connected(destination),m.Path!,m.Tree);return;}
            hub.Forward(source,m.Id,destination);
            Notify(source==destination?"已重新发送":"已转发到 "+target.Peer.Name);
        }catch(Exception e) when(e is IOException or InvalidOperationException or UnauthorizedAccessException){Error(e.Message);}
    }
    void CopyText(string text){
        if(string.IsNullOrEmpty(text))return;
        SetClipboard(new DataObject(DataFormats.UnicodeText,text),"已复制");
    }
    void SetClipboard(DataObject data,string note){
        try{Clipboard.SetDataObject(data,true);Notify(note);}
        catch(System.Runtime.InteropServices.COMException){Error("剪贴板正被占用，请稍后重试。");}
    }
    static DataObject FileData(string path){
        var data=new DataObject();
        data.SetFileDropList(new StringCollection{path});
        return data;
    }
    bool Available(Entry m){
        var file=new FileInfo(m.Path!);
        if(!file.Exists){Error("文件已移动或删除。原位置："+m.Path);return false;}
        if(!m.Matches(file)&&!Confirm("这个路径下的文件已发生变化，继续使用当前版本吗？"))return false;
        return true;
    }
    void CopyFile(Entry m){
        if(Available(m))SetClipboard(FileData(m.Path!),"已复制文件，可粘贴到文件夹");
    }
    static BitmapSource DecodePicture(string path,bool thumb){
        using var input=File.OpenRead(path);
        var decoder=BitmapDecoder.Create(input,BitmapCreateOptions.DelayCreation|BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.None);
        var frame=decoder.Frames[0];
        if(frame.PixelHeight<=0||frame.PixelWidth<=0||(long)frame.PixelWidth*frame.PixelHeight>64000000)
            throw new NotSupportedException();
        input.Position=0;
        var b=new BitmapImage();
        b.BeginInit();b.CacheOption=BitmapCacheOption.OnLoad;b.StreamSource=input;
        if(thumb&&Math.Max(frame.PixelWidth,frame.PixelHeight)>560){
            if(frame.PixelWidth>=frame.PixelHeight)b.DecodePixelWidth=560;
            else b.DecodePixelHeight=560;
        }
        b.EndInit();b.Freeze();return b;
    }
    static DataObject ImageData(BitmapSource image){
        var data=new DataObject();data.SetImage(image);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));
        var stream=new MemoryStream();png.Save(stream);stream.Position=0;
        data.SetData("PNG",stream,false);
        return data;
    }
    async void CopyPicture(Entry m){
        if(!Available(m))return;
        try{
            var image=await Task.Run(()=>DecodePicture(m.Path!,false));
            SetClipboard(ImageData(image),"已复制图片");
        }catch(Exception e) when(e is not OutOfMemoryException){
            Error("无法复制画面，可能是图片过大或系统缺少解码器。可改用“复制文件”保留原图。");
        }
    }
    void OpenMessage(Entry m){
        if(!m.CanOpen){Locate(m.Path!);return;}
        if(!Available(m))return;
        try{
            Process.Start(new ProcessStartInfo(m.Path!){UseShellExecute=true,WorkingDirectory=Environment.SystemDirectory});
        }catch(Exception e) when(e is System.ComponentModel.Win32Exception or InvalidOperationException){
            Error("系统未能打开此文件，请在文件位置选择合适的应用。");
            Locate(m.Path!);
        }
    }
    async void SaveCopy(Entry m){
        if(!Available(m))return;
        var picker=new Microsoft.Win32.SaveFileDialog{
            Title="另存为",FileName=Path.GetFileName(m.Path!),Filter="所有文件|*.*",OverwritePrompt=true,AddExtension=false
        };
        if(picker.ShowDialog(this)!=true)return;
        var destination=picker.FileName;
        if(string.Equals(destination,m.Path,StringComparison.OrdinalIgnoreCase)){Notify("已经是该位置的文件");return;}
        try{
            await Task.Run(()=>SaveCopyTo(m.Path!,destination));
            Notify("已另存为 "+Path.GetFileName(destination));
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){Error("保存失败："+e.Message);}
    }
    static void SaveCopyTo(string source,string destination){
        string temp=Path.Combine(Path.GetDirectoryName(destination)!,"."+Guid.NewGuid().ToString("N")+".part");
        try{
            File.Copy(source,temp);
            File.Move(temp,destination,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    void FileBubble(StackPanel body,ContextMenu menu,Entry m,HorizontalAlignment align){
        string path=m.Path!;
        bool picture=m.IsPicture;
        string action=m.CanOpen?(picture?"打开图片":"打开文件"):"打开文件位置";
        var wrap=new StackPanel{Width=260};
        var info=new DockPanel();
        var ext=m.Extension.ToUpperInvariant();
        var (tag,color)=ext switch{
            "PDF"=>("PDF","#E45650"),
            "ZIP" or "RAR" or "7Z" or "TAR" or "GZ" =>("ZIP","#D88A1D"),
            "XLS" or "XLSX" or "CSV" or "ET"=>("XLS","#13835B"),
            "PPT" or "PPTX" or "DPS"=>("PPT","#D6603C"),
            "DOC" or "DOCX" or "WPS"=>("DOC","#3576DE"),
            "MP4" or "MOV" or "AVI" or "MKV" or "WEBM"=>("视频","#7664DB"),
            "MP3" or "WAV" or "FLAC" or "AAC" or "M4A"=>("音频","#C05294"),
            _ when picture=>("图片","#199A87"),
            _=>(ext.Length is >0 and <=4?ext:"文件","#417CD5")
        };
        var type=Label(tag,11);type.Foreground=Brushes.White;
        type.HorizontalAlignment=HorizontalAlignment.Center;type.FontWeight=FontWeights.Bold;
        var icon=new Border{Child=type,Width=41,Height=47,CornerRadius=new CornerRadius(7),Margin=new Thickness(0,0,11,0),Background=ColorBrush(color)};
        info.Children.Add(icon);
        var lines=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        var name=Label(m.Text);
        name.ToolTip=m.Text;name.FontWeight=FontWeights.Medium;
        name.TextWrapping=TextWrapping.Wrap;name.MaxHeight=44;
        lines.Children.Add(name);
        string meta=Size(m.Size)+(ext.Length is >0 and <=8?"  ·  "+ext:"");
        var details=Label(meta,12,"Quiet");details.Margin=new Thickness(0,3,0,0);lines.Children.Add(details);info.Children.Add(lines);
        var thumb=new Image{MaxHeight=210,MaxWidth=260,Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly,Visibility=Visibility.Collapsed,Margin=new Thickness(0,0,0,10)};
        if(picture)wrap.Children.Add(thumb);
        wrap.Children.Add(info);
        var card=new Button{
            Content=wrap,BorderThickness=new Thickness(1),Padding=new Thickness(12),Background=B("Paper"),
            ToolTip=action+"  ·  "+path,ContextMenu=menu
        };
        card.Click+=(_,_)=>OpenMessage(m);
        Point? start=null;
        card.PreviewMouseLeftButtonDown+=(_,e)=>start=e.GetPosition(card);
        card.PreviewMouseLeftButtonUp+=(_,_)=>start=null;
        card.PreviewMouseMove+=(_,e)=>{
            if(start is not Point from||e.LeftButton!=MouseButtonState.Pressed||draggingMessage)return;
            var distance=e.GetPosition(card)-from;
            if(Math.Abs(distance.X)<SystemParameters.MinimumHorizontalDragDistance&&
               Math.Abs(distance.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            start=null;
            card.ReleaseMouseCapture();
            if(!Available(m))return;
            draggingMessage=true;
            try{DragDrop.DoDragDrop(card,FileData(path),DragDropEffects.Copy);}
            finally{draggingMessage=false;}
        };
        card.PreviewKeyDown+=(_,e)=>{
            if(e.Key!=Key.C||Keyboard.Modifiers!=ModifierKeys.Control)return;
            e.Handled=true;
            if(picture)CopyPicture(m);else CopyFile(m);
        };
        var status=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=align,Margin=new Thickness(0,4,0,0)};
        var state=Label(m.Outgoing?hub.Delivery(m.Id)??"已发送":"已接收",12,"Quiet");
        var folder=new Button{FontSize=12,Content="打开位置",Foreground=B("Blue"),Padding=new Thickness(5,2,5,2),Margin=new Thickness(5,0,0,0),ToolTip=path};
        folder.Click+=(_,_)=>Locate(path);
        status.Children.Add(state);status.Children.Add(folder);
        body.Children.Add(card);body.Children.Add(status);
        card.Loaded+=async(_,_)=>{
            if(thumb.Source!=null)return;
            await decoders.WaitAsync();
            try{
                if(!card.IsLoaded)return;
                var file=await Task.Run(()=>{var f=new FileInfo(path);f.Refresh();return f;});
                if(!file.Exists){state.Text="文件已移动或删除";folder.Visibility=Visibility.Collapsed;return;}
                if(!m.Matches(file)){state.Text="文件已变更";return;}
                if(!picture||m.Size>64L*1024*1024||!card.IsLoaded)return;
                var img=await Task.Run(()=>DecodePicture(path,true));
                if(!card.IsLoaded)return;
                var atBottom=Scroll.ScrollableHeight-Scroll.VerticalOffset<12;
                thumb.Source=img;thumb.Visibility=Visibility.Visible;icon.Visibility=Visibility.Collapsed;
                if(atBottom)Scroll.ScrollToEnd();
            }catch(Exception e) when(e is not OutOfMemoryException){
                details.Text=meta+"  ·  无预览";
            }finally{decoders.Release();}
        };
        if(m.CanOpen)Item(menu,action,"\uE8E5",()=>OpenMessage(m));
        Item(menu,picture?"打开图片位置":"打开文件位置","\uE8DA",()=>Locate(path));
        menu.Items.Add(new Separator());
        if(picture)Item(menu,"复制图片","\uEB9F",()=>CopyPicture(m));
        Item(menu,"复制文件","\uE8C8",()=>CopyFile(m));
        Item(menu,"复制文件名","\uE8AC",()=>CopyText(m.Text));
        Item(menu,"复制完整路径","\uE71B",()=>CopyText(path));
        Item(menu,"另存为…","\uE792",()=>SaveCopy(m));
    }
}
