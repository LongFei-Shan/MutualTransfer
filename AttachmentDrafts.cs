using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Huchuan;

public partial class MainWindow
{
    sealed record Attachment(string? Path,string Name,long Length,long Modified,byte[]? Png=null){
        public bool Picture=>Png!=null||new Entry("",default,true,Name,Path).IsPicture;
        public BitmapSource Decode(bool thumb)=>Png==null?DecodePicture(Path!,thumb):Bitmap(new MemoryStream(Png),thumb?220:0);
    }
    readonly Dictionary<string,List<Attachment>> baskets=new();
    readonly Dictionary<string,(string Key,Entry Message)> pendingDrafts=new();
    readonly Dictionary<string,(string Key,Entry Message)> failedDrafts=new();
    List<Attachment> Basket(string key){
        if(!baskets.TryGetValue(key,out var list))baskets[key]=list=new();
        return list;
    }
    void StageFile(string key,string path){
        var info=new FileInfo(path);
        if(!info.Exists)throw new FileNotFoundException("文件已移动或删除。");
        var list=Basket(key);
        if(list.Any(a=>string.Equals(a.Path,info.FullName,StringComparison.OrdinalIgnoreCase)))return;
        list.Add(new(info.FullName,info.Name,info.Length,info.LastWriteTimeUtc.Ticks));
    }
    void StageScreenshot(string key,byte[] png){
        Basket(key).Add(new(null,"截图_"+DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+".png",png.Length,0,png));
        RefreshAttachments();
    }
    void ClearAttachments(object sender,RoutedEventArgs e){
        if(selected!=null)Basket(selected).Clear();
        RefreshAttachments();Draft.Focus();
    }
    void RefreshAttachments(){
        AttachmentItems.Children.Clear();
        var key=selected;
        var items=key==null?[]:Basket(key);
        AttachmentTray.Visibility=ClearFiles.Visibility=Vis(items.Count!=0);
        DraftHint.HorizontalAlignment=items.Count==0?HorizontalAlignment.Right:HorizontalAlignment.Left;
        DraftHint.Text=items.Count==0?"Enter 发送，Shift + Enter 换行":$"共 {items.Count} 个附件  ·  {Size(items.Sum(a=>a.Length))}     Enter 发送";
        foreach(var a in items){
            var frame=new Grid{Margin=new Thickness(0,0,9,0),Height=74};
            var box=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(9,0,22,0),VerticalAlignment=VerticalAlignment.Center};
            var badge=Label(a.Picture?"图片":Path.GetExtension(a.Name).TrimStart('.').ToUpperInvariant(),11,"Blue");
            if(badge.Text.Length is 0 or >4)badge.Text="文件";
            badge.FontWeight=FontWeights.Bold;badge.HorizontalAlignment=HorizontalAlignment.Center;
            var art=new Border{Child=badge,CornerRadius=new CornerRadius(6),Width=a.Picture?70:42,Height=52,Background=B("Tint")};
            box.Children.Add(art);
            if(!a.Picture){
                var info=new StackPanel{Width=119,Margin=new Thickness(10,0,4,0),VerticalAlignment=VerticalAlignment.Center};
                info.Children.Add(Label(a.Name,13));
                var size=Label(Size(a.Length),12,"Quiet");size.Margin=new Thickness(0,5,0,0);
                info.Children.Add(size);box.Children.Add(info);
            }
            var button=new Button{Content=box,Padding=new Thickness(0),Background=B("Side"),ToolTip=a.Name+"  ·  "+Size(a.Length)};
            button.Click+=(_,_)=>{if(a.Picture)PreviewAttachment(a);else if(a.Path!=null)Locate(a.Path);};
            if(a.Picture)button.Loaded+=async(_,_)=>{
                await decoders.WaitAsync();
                try{
                    if(!button.IsLoaded||a.Length>64L*1024*1024)return;
                    var thumb=await Task.Run(()=>a.Decode(true));
                    if(button.IsLoaded)art.Child=new Image{Source=thumb,Stretch=Stretch.Uniform};
                }catch(Exception e) when(e is not OutOfMemoryException){badge.Text="无预览";}
                finally{decoders.Release();}
            };
            frame.Children.Add(button);
            var remove=new Button{Content="×",Width=22,Height=22,Padding=new Thickness(0),FontSize=16,
                Foreground=B("Quiet"),Background=B("Paper"),Margin=new Thickness(0,3,3,0),ToolTip="移除 "+a.Name,
                HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top};
            remove.Click+=(_,_)=>{items.Remove(a);RefreshAttachments();Draft.Focus();};
            frame.Children.Add(remove);
            AttachmentItems.Children.Add(frame);
        }
        AttachmentTray.ScrollToRightEnd();
    }
    async void PreviewAttachment(Attachment attachment){
        try{
            var pixels=await Task.Run(()=>attachment.Decode(false));
            if(closed)return;
            var preview=new Window{Title=attachment.Name,Owner=this,Background=B("Side"),
                Width=Math.Min(900,Math.Max(380,pixels.Width+40)),Height=Math.Min(720,Math.Max(240,pixels.Height+76)),
                Content=new Image{Source=pixels,Stretch=Stretch.Uniform,Margin=new Thickness(12)},
                WindowStartupLocation=WindowStartupLocation.CenterOwner};
            preview.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Escape)preview.Close();};
            preview.ShowDialog();
        }catch(Exception e) when(e is not OutOfMemoryException){Error("图片过大、已移动或格式不支持，无法预览。");}
    }
    static void CheckDraft(Attachment a){
        if(a.Path==null)return;
        var f=new FileInfo(a.Path);
        if(!f.Exists||f.Length!=a.Length||f.LastWriteTimeUtc.Ticks!=a.Modified)
            throw new IOException(a.Name+" 已移动或更改，请移除后重新选择。");
    }
    string SaveScreenshot(Attachment item){
        Directory.CreateDirectory(hub.Options.Folder);
        for(int i=0;;i++){
            string path=Path.Combine(hub.Options.Folder,i==0?item.Name:$"{Path.GetFileNameWithoutExtension(item.Name)} ({i}).png");
            FileStream stream;
            try{stream=new FileStream(path,FileMode.CreateNew);}
            catch(IOException) when(File.Exists(path)&&i<9999){continue;}
            try{using(stream)stream.Write(item.Png!);}
            catch{File.Delete(path);throw;}
            return path;
        }
    }
    bool submitting;
    void SubmitDraft(){
        if(submitting||view!=View.Chat||selected is not string key)return;
        var items=Basket(key);
        if(items.Count==0&&string.IsNullOrWhiteSpace(Draft.Text))return;
        submitting=true;
        try{
            var session=hub.Connected(key);
            ErrorBar.Visibility=Visibility.Collapsed;
            foreach(var a in items)CheckDraft(a);
            void Track(Entry m){
                if(session.Desktop!=null)pendingDrafts[m.Id]=(key,m);
            }
            foreach(var a in items.ToArray()){
                string path=a.Path??SaveScreenshot(a);
                if(a.Path==null){
                    var file=new FileInfo(path);
                    items[0]=new(path,file.Name,file.Length,file.LastWriteTimeUtc.Ticks);
                }
                Track(hub.Add(key,Path.GetFileName(path),path,expected:session));
                items.RemoveAt(0);
            }
            if(!string.IsNullOrWhiteSpace(Draft.Text)){
                Track(hub.Add(key,Draft.Text,expected:session));
                Draft.Clear();
            }
            drafts[key]=Draft.Text;
        }catch(Exception ex){Error("未发送的内容已保留。"+ex.Message);}
        finally{submitting=false;RefreshAttachments();Draft.Focus();}
    }
    void FinishDraft(string id,bool delivered){
        if(!pendingDrafts.Remove(id,out var draft)||closed){
            if(delivered)failedDrafts.Remove(id);
            return;
        }
        var (key,message)=draft;
        if(delivered){
            if(message.File){
                foreach(var prior in failedDrafts.Where(x=>x.Value.Key==key&&x.Value.Message.Path==message.Path).ToArray())
                    failedDrafts.Remove(prior.Key);
            }
            return;
        }
        if(message.Path is string path){
            failedDrafts[id]=draft;
            var items=Basket(key);
            if(!items.Any(a=>string.Equals(a.Path,path,StringComparison.OrdinalIgnoreCase)))
                items.Add(new(path,message.Text,message.Size,message.Modified));
        }else{
            string old=selected==key?Draft.Text:drafts.GetValueOrDefault(key,"");
            string combined=old.Length==0?message.Text:old+Environment.NewLine+message.Text;
            if(combined.Length<=16000){
                drafts[key]=combined;
                if(selected==key)Draft.Text=combined;
            }
        }
        if(selected==key)RefreshAttachments();
        Notify("部分消息未确认送达，请核对后再发送");
    }
}
