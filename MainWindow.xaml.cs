using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms=System.Windows.Forms;

namespace Huchuan;
public partial class MainWindow : Window
{
    [STAThread]
    public static void Main(string[] args){
        if(SetupActions.Handle(args))return;
        bool background=args is ["--background"];
        var paths=ExplorerSend.Parse(args);
        using var mutex=new Mutex(true,@"Local\Huchuan.desktop.1"+Edition.InstanceSuffix,out bool first);
        if(!first){
            if(background)return;
            try{ExplorerSend.NotifyRunning(paths);}
            catch(Exception){MessageBox.Show("未能连接正在运行的窗口，请从系统托盘打开。","互传");}
            return;
        }
        try{
            var app=new Application();
            var window=new MainWindow(Edition.Open());
            if(background){
                window.ShowActivated=false;
                window.ShowInTaskbar=false;
                window.Loaded+=(_,_)=>window.Hide();
            }
            app.DispatcherUnhandledException+=(_,e)=>{window.Error(e.Exception.Message);e.Handled=true;};
            window.QueuePaths(paths);
            app.Run(window);
        }catch(Exception e){MessageBox.Show(e.Message,"互传启动失败");}
    }
    enum View{Scan,Computers,Chat,History,Bluetooth,Settings}
    readonly Hub hub;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(500)};
    readonly Dictionary<string,string> drafts=new();
    readonly HashSet<string> unread=new();
    readonly Forms.NotifyIcon? tray;
    LanServer? server;
    Network? network;
    FirewallCheck? firewall;
    PageVisit displayedVisit;
    string? selected,pendingId,shownLink,lastFeed;
    View view;
    int ticks,limit=80;
    bool busy,closed,refreshPending;
    public MainWindow(Hub hub,bool preview=false){
        this.hub=hub;
        InitializeComponent();
        ProgramPath.Text=Environment.ProcessPath;
        if(Edition.Portable)Title="互传 · 便携版";
        EditionInfo.Text=Edition.Description;
        StoragePath.Text=hub.DataPath;
        PcName.Text=hub.ComputerName;
        ApplyTheme();
        CommandManager.AddPreviewExecutedHandler(Draft,(_,e)=>{
            if(e.Command==ApplicationCommands.Paste&&PasteAttachment())e.Handled=true;
        });
        Navigate(View.Scan);
        hub.DraftResult+=(id,ok)=>Dispatcher.InvokeAsync(()=>FinishDraft(id,ok));
        if(preview)return;
        hub.ApproveFolder=(peer,name,files,size,ct)=>Dispatcher.InvokeAsync(()=>
            !closed&&!ct.IsCancellationRequested&&FolderDialog(peer,name,files,size,-1,true,false,ct)).Task;
        _=Task.Run(()=>ExplorerSend.Listen(paths=>Dispatcher.InvokeAsync(()=>{
            if(closed)return;
            Restore();QueuePaths(paths);
        }),lifetime.Token));
        tray=new Forms.NotifyIcon{Icon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),Text="互传 · 双击打开",Visible=true};
        tray.DoubleClick+=(_,_)=>Restore();
        var menu=new Forms.ContextMenuStrip();
        menu.Items.Add("打开互传",null,(_,_)=>Restore());
        menu.Items.Add("退出",null,(_,_)=>Close());
        tray.ContextMenuStrip=menu;
        StateChanged+=(_,_)=>{if(WindowState==WindowState.Minimized)Hide();};
        hub.Changed+=()=>Dispatcher.InvokeAsync(()=>{if(!closed)Update();});
        hub.Incoming+=(m,key)=>Dispatcher.InvokeAsync(()=>{
            if(closed)return;
            if(key!=selected||view!=View.Chat||!IsActive)unread.Add(key);
            if(!IsActive)tray.ShowBalloonTip(2500,"互传",m.Tree!=null?"开始接收文件夹":m.File?"收到一个文件":"收到一条新消息",Forms.ToolTipIcon.Info);
        });
        Activated+=(_,_)=>{
            if(selected!=null&&view==View.Chat&&unread.Remove(selected))Update();
            // Windows may finish its firewall prompt after the listener starts.
            if(view==View.Scan&&Recheck.IsEnabled&&(firewall?.Warning==true||Diagnostics.IsVisible))_=CheckFirewall();
        };
        Loaded+=async(_,_)=>{
            timer.Tick+=Tick;
            timer.Start();
            await Start(AutoNetwork());
        };
        NetworkChange.NetworkAddressChanged+=NetworkChanged;
        Closed+=(_,_)=>{
            closed=true;
            lifetime.Cancel();packing?.Cancel();discovery?.Dispose();
            NetworkChange.NetworkAddressChanged-=NetworkChanged;
            timer.Stop();tray.Visible=false;tray.Dispose();menu.Dispose();
            hub.Disconnect();
            if(server!=null)Task.Run(async()=>await server.DisposeAsync()).Wait(TimeSpan.FromSeconds(3));
        };
        Closing+=(_,e)=>{if((!hub.Transfers.IsEmpty||packing!=null||hub.Folders.Values.Any(j=>j.Active)||pendingDrafts.Count>0)&&!Confirm("还有文件正在准备或传输，确定中止并退出吗？"))e.Cancel=true;};
    }
    void Restore(){ShowInTaskbar=true;ShowActivated=true;Show();WindowState=WindowState.Normal;Activate();}
    Network? AutoNetwork()=>Network.Available(hub.Options.StrictLan).FirstOrDefault();
    void NetworkChanged(object? sender,EventArgs args){
        Dispatcher.InvokeAsync(async()=>{
            if(closed)return;
            if(busy){refreshPending=true;return;}
            if(view==View.Settings)ReloadNetworks();
            if(network==null||!Network.Available(hub.Options.StrictLan,true).Contains(network))await Start(AutoNetwork());
        });
    }
    async Task Start(Network? n){
        if(busy)return;
        busy=true;StrictLan.IsEnabled=false;
        try{
            joining?.Cancel();
            discovery?.Dispose();discovery=null;
            hub.Disconnect();hub.RefreshInvite();
            var old=server;server=null;network=n;
            firewall=null;
            SetDiagnostics(false);
            Update();
            if(old!=null)await old.DisposeAsync();
            if(n==null)return;
            for(int port=8899;port<=8904;port++){
                var candidate=new LanServer(hub);
                try{
                    await candidate.Start(n,port);
                    if(closed)await candidate.DisposeAsync();
                    else {
                        server=candidate;
                        StartDiscovery();
                        _=CheckFirewall();
                    }
                    break;
                }catch(Exception e){
                    try{await candidate.DisposeAsync();}catch{}
                    if(port==8904||e is not IOException)throw;
                }
            }
        }catch(Exception ex){Error("启动网络服务失败："+ex.GetBaseException().Message);}
        finally{
            busy=false;StrictLan.IsEnabled=true;Update();
            if(refreshPending&&!closed){refreshPending=false;NetworkChanged(this,EventArgs.Empty);}
        }
    }
    void Tick(object? sender,EventArgs args){
        UpdateTasks();
        if(view==View.Scan&&server!=null&&server.Visit!=displayedVisit)ShowNetworkState();
        if(view==View.Computers&&ticks%2==0)ShowNearby();
        if(++ticks%4==0){
            hub.Sweep();
            if(!busy&&network!=null&&!network.Active())NetworkChanged(this,EventArgs.Empty);
            var list=hub.Devices();
            if(list.Any(l=>l.Online!=lastOnline.GetValueOrDefault(l.Peer.Key)))Update();
        }
        if(Transfers.Children.Count==0&&hub.Transfers.IsEmpty)return;
        Transfers.Children.Clear();
        foreach(var t in hub.Transfers.Values.Take(2)){
            long done=Interlocked.Read(ref t.Done);
            var bar=new StackPanel{Margin=new Thickness(20,5,20,8)};
            bar.Children.Add(Label((t.Outgoing?"发送  ":"接收  ")+t.Name,12,"Quiet"));
            bar.Children.Add(new ProgressBar{Minimum=0,Maximum=Math.Max(1,t.Length),Value=done,Height=4,Margin=new Thickness(0,6,0,4),Foreground=B("Blue"),BorderThickness=new Thickness(0)});
            bar.Children.Add(Label($"{Size(done)} / {Size(t.Length)}     {Speeds(t.Rates)}     {Estimate(t.Rates)}",12,"Quiet"));
            Transfers.Children.Add(bar);
        }
    }
    void Navigate(View page,string? key=null){
        if(page!=View.Computers)joining?.Cancel();
        multi=false;marked.Clear();
        if(selected!=null)drafts[selected]=Draft.Text;
        if(key!=null)selected=key;
        view=page;
        limit=80;
        lastFeed=null;
        if(selected!=null){Draft.Text=drafts.GetValueOrDefault(selected,"");unread.Remove(selected);}
        category="全部";
        Search.Clear();
        ErrorBar.Visibility=Visibility.Collapsed;
        QrView.Visibility=Vis(page==View.Scan);
        ComputerView.Visibility=Vis(page==View.Computers);
        Chat.Visibility=ChatTools.Visibility=Vis(page is View.Chat or View.History);
        Preferences.Visibility=Vis(page==View.Settings);
        BtView.Visibility=Vis(page==View.Bluetooth);
        SearchBar.Visibility=Vis(page==View.History);
        Scan.Background=B(page==View.Scan?"Tint":"Paper");
        Computers.Background=B(page==View.Computers?"Tint":"Paper");
        if(page==View.Settings){
            ReloadNetworks();ExplorerCaption();AliasField.Text=hub.ComputerName;
            DiscoveryOption.IsChecked=hub.Options.Discovery;
            FolderThreshold.SelectedItem=FolderThreshold.Items.Cast<ComboBoxItem>().FirstOrDefault(i=>int.Parse((string)i.Tag)==hub.Options.ConfirmFolderMB);
        }
        RefreshAttachments();
        Update();
        if(view==View.History)Search.Focus();
    }
    readonly Dictionary<string,bool> lastOnline=new();
    static Visibility Vis(bool b)=>b?Visibility.Visible:Visibility.Collapsed;
    Brush B(string key)=>(Brush)FindResource(key);
    static Brush ColorBrush(string hex)=>new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
    TextBlock Label(string text,int size=14,string color="Ink")=>new(){
        Text=text,FontSize=size,Foreground=B(color),VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
    static string Size(long n){
        double v=n;int i=0;string[] units=["B","KB","MB","GB","TB"];
        while(v>=1024&&i<4){v/=1024;i++;}
        return v.ToString(i==0?"0":"0.#")+" "+units[i];
    }
    static string When(DateTime date)=>date.Date==DateTime.Today?date.ToString("HH:mm"):date.Date==DateTime.Today.AddDays(-1)?"昨天":date.ToString("MM/dd");
    Border Avatar(string? key,bool? online=null){
        bool pc=key==null;
        int d=online==null?35:41;
        var g=new Grid();
        string[] colors=["#287EF4","#8363E7","#169F97","#DB7956"];
        var symbol=Label(pc||computerKeys.Contains(key!)?"\uE7F4":"\uE8EA",pc?18:20);
        symbol.FontFamily=new FontFamily("Segoe MDL2 Assets");symbol.HorizontalAlignment=HorizontalAlignment.Center;
        symbol.Foreground=pc?B("Blue"):Brushes.White;
        g.Children.Add(new Border{Background=pc?B("Side"):ColorBrush(colors[(int)key![0]%colors.Length]),CornerRadius=new CornerRadius(pc?10:d),Child=symbol});
        if(online!=null)g.Children.Add(new Border{HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Width=13,Height=13,Background=online.Value?B("Green"):ColorBrush("#9DAABC"),BorderThickness=new Thickness(2),BorderBrush=B("Paper"),CornerRadius=new CornerRadius(8)});
        return new Border{Width=d,Height=d,VerticalAlignment=VerticalAlignment.Top,Child=g};
    }
    void Update(){
        var devices=hub.Devices();
        computerKeys.Clear();
        Peers.Children.Clear();
        foreach(var item in devices){
            var p=item.Peer;
            if(p.Desktop||p.BrowserPc)computerKeys.Add(p.Key);
            lastOnline[p.Key]=item.Online;
            bool active=selected==p.Key&&view is View.Chat or View.History;
            var row=new DockPanel();
            row.Children.Add(Avatar(p.Key,item.Online));
            var body=new StackPanel{Margin=new Thickness(10,0,0,0),VerticalAlignment=VerticalAlignment.Center};
            var header=new DockPanel();
            var time=Label(unread.Contains(p.Key)?"● 新消息":item.Last==null?"":When(item.Last.Time),11,unread.Contains(p.Key)?"Blue":"Quiet");
            DockPanel.SetDock(time,Dock.Right);header.Children.Add(time);
            var name=Label(p.Name);name.FontWeight=FontWeights.SemiBold;header.Children.Add(name);
            body.Children.Add(header);
            var last=Label(item.Last?.Summary.ReplaceLineEndings(" ")??(item.Online?"已连接":"离线"),12,"Quiet");
            last.Margin=new Thickness(0,4,0,0);body.Children.Add(last);row.Children.Add(body);
            var btn=new Button{Content=row,HorizontalContentAlignment=HorizontalAlignment.Stretch,Background=active?B("Tint"):Brushes.Transparent,Padding=new Thickness(10,14,10,14),Margin=new Thickness(0,1,0,1),ToolTip=p.Name+(item.Online?" · 在线":" · 离线")};
            btn.Click+=(_,_)=>Navigate(View.Chat,p.Key);
            Peers.Children.Add(btn);
        }
        if(devices.Length==0){
            var empty=Label("还没有连接过设备",13,"Quiet");
            empty.Margin=new Thickness(11,7,0,0);
            Peers.Children.Add(empty);
        }
        var req=hub.Pending;
        PairBar.Visibility=Vis(req!=null);
        if(req!=null){
            if(req.Id!=pendingId&&!IsActive)tray?.ShowBalloonTip(3000,"互传","有设备请求连接，请核对配对码。",Forms.ToolTipIcon.Info);
            pendingId=req.Id;
            RequestName.Text=(req.Desktop?"电脑 · ":req.BrowserPc?"电脑网页 · ":"")+req.Name+"  ·  "+req.Address;
            RequestCode.Text="请核对配对码   "+req.Code;
        }
        Status.Foreground=B("Quiet");
        switch(view){
            case View.Computers:
                Heading.Text="电脑互传";
                Status.Text=(hub.Options.StrictLan?"严格局域网":"兼容模式")+" · "+(server==null?"未监听":network?.Name);
                ShowNearby();
                break;
            case View.Scan:
                Heading.Text="扫码连接设备";
                Status.Text=(hub.Options.StrictLan?"严格局域网":"兼容模式")+" · "+(server==null?"未监听":network?.Label);
                Address.Text=server==null?"未启动":network?.Name+"   ·   "+server.Url;
                CopyButton.IsEnabled=server!=null;
                NoNetwork.Text=server!=null?"":busy?"正在启动…":hub.Options.StrictLan?
                    "未找到可用的物理网卡\n请连接 Wi-Fi 或网线\n使用电脑热点请点「切换网卡」":
                    "未找到可用局域网\n请连接 Wi-Fi 或手机热点\n然后刷新二维码";
                if(shownLink!=server?.Link){
                    if(shownLink!=null)server?.ResetVisit();
                    shownLink=server?.Link;
                    QR.Source=server==null?null:Bitmap(new MemoryStream(server.Qr()),0);
                    FitQr();
                }
                ShowNetworkState();
                break;
            case View.Settings:
                Heading.Text="设置";Status.Text="本机存储与网络";FolderPath.Text=hub.Options.Folder;break;
            case View.Bluetooth:
                Heading.Text="蓝牙互传";Status.Text="Windows 系统蓝牙";break;
            default:
                var device=devices.First(d=>d.Peer.Key==selected);
                Heading.Text=device.Peer.Name;
                Status.Text=device.Online?(device.Peer.Desktop?"●  在线 · 电脑直连":device.Peer.BrowserPc?"●  在线 · 电脑网页":"●  在线 · 局域网"):
                    device.Connecting?"○  正在连接":"○  离线 · 记录保存在本机";
                OfflineText.Text=device.Connecting?"正在等待连接，恢复后可继续收发":"设备离线，连接后可继续收发";
                PeerReconnect.Content=device.Peer.Desktop?"连接电脑":device.Peer.BrowserPc?"查看连接码":"扫码重连";
                if(device.Online)Status.Foreground=B("Green");
                Composer.Visibility=Vis(!multi&&view==View.Chat&&device.Online);
                Offline.Visibility=Vis(!multi&&view==View.Chat&&!device.Online);
                MultiButton.Content=multi?"退出多选":"多选";
                SelectionBar.Visibility=Vis(multi);
                HistoryCaption.Text=view==View.Chat?"聊天记录":"返回会话";
                if(lastFeed!=device.Last?.Id||lastFeed==null||deliveryRevision!=hub.DeliveryRevision){
                    deliveryRevision=hub.DeliveryRevision;lastFeed=device.Last?.Id;RenderFeed();
                }
                break;
        }
    }
    void RenderFeed(){
        if(selected==null)return;
        bool history=view==View.History;
        var all=hub.Entries(selected,history?int.MaxValue:limit+1);
        IEnumerable<Entry> set=all;
        if(history){
            var matches=set.Where(m=>MatchesFilter(m,category,Search.Text.Trim())).ToArray();
            ResultCount.Text=matches.Length+" 条";
            set=matches;
            foreach(Button filter in Categories.Children.OfType<Button>()){
                bool isActive=(string)filter.Content==category;
                filter.Background=isActive?B("Tint"):Brushes.Transparent;
                filter.Foreground=B(isActive?"Blue":"Quiet");
            }
        }
        var batch=set.TakeLast(limit+1).ToArray();
        visibleBatch=batch.TakeLast(limit).ToArray();
        refreshCards.Clear();
        Feed.Children.Clear();
        var empty=Label(history?"没有匹配的记录":"已连接，可以发送文件或文字",13,"Quiet");
        empty.HorizontalAlignment=HorizontalAlignment.Center;
        if(batch.Length==0)Feed.Children.Add(empty);
        if(batch.Length>limit){
            var more=new Button{Content="查看更早的记录",Foreground=B("Blue"),HorizontalAlignment=HorizontalAlignment.Center};
            more.Click+=(_,_)=>{limit+=80;RenderFeed();Scroll.ScrollToTop();};
            Feed.Children.Add(more);
        }
        DateTime? prev=null;
        foreach(var m in visibleBatch){
            if(history||prev==null||(m.Time-prev.Value).TotalMinutes>=5||m.Time.Date!=prev.Value.Date){
                var time=Label(m.Time.Date==DateTime.Today?"今天  "+m.Time.ToString("HH:mm"):m.Time.ToString("yyyy/MM/dd  HH:mm"),12,"Quiet");
                time.HorizontalAlignment=HorizontalAlignment.Center;time.Margin=new Thickness(0,5,0,15);Feed.Children.Add(time);
            }
            prev=m.Time;
            var row=Bubble(m,selected);
            Feed.Children.Add(multi?Selectable(row,m):row);
        }
        if(multi)CountMarked();
        Scroll.ScrollToEnd();
    }
    FrameworkElement Bubble(Entry m,string peer){
        var right=m.Outgoing;
        var align=right?HorizontalAlignment.Right:HorizontalAlignment.Left;
        var row=new DockPanel{Margin=new Thickness(right?36:0,0,right?0:36,18)};
        var avatar=Avatar(right?null:peer);
        DockPanel.SetDock(avatar,right?Dock.Right:Dock.Left);
        row.Children.Add(avatar);
        var body=new StackPanel{HorizontalAlignment=align,Margin=new Thickness(10,0,10,0),MaxWidth=482};
        row.Children.Add(body);
        body.ToolTip=m.Time.ToString("yyyy/MM/dd HH:mm:ss");
        body.Background=Brushes.Transparent;
        var menu=new ContextMenu{FontFamily=FontFamily,FontSize=14};
        if(m.Tree!=null)FolderBubble(body,menu,m,align);
        else if(m.File)FileBubble(body,menu,m,align);
        else{
            var message=new TextBox{Text=m.Text,TextWrapping=TextWrapping.Wrap,IsReadOnly=true,
                Background=Brushes.Transparent,BorderThickness=new Thickness(0),Padding=new Thickness(0),
                Foreground=B("Ink"),ContextMenu=menu,Cursor=Cursors.IBeam,IsReadOnlyCaretVisible=false};
            body.Children.Add(new Border{Background=B(right?"Tint":"Side"),Child=message,CornerRadius=right?new CornerRadius(12,3,12,12):new CornerRadius(3,12,12,12),Padding=new Thickness(12,9,12,9)});
            if(right&&hub.Delivery(m.Id) is string state){
                var sent=Label(state,11,"Quiet");
                sent.HorizontalAlignment=HorizontalAlignment.Right;sent.Margin=new Thickness(0,4,2,0);
                body.Children.Add(sent);
            }
            Item(menu,"复制文字","\uE8C8",()=>CopyText(m.Text));
            var selection=Item(menu,"复制选中文字","\uE8C3",()=>CopyText(message.SelectedText));
            menu.Opened+=(_,_)=>selection.Visibility=Vis(message.SelectionLength>0);
            message.PreviewKeyDown+=(_,e)=>{
                if(e.Key==Key.C&&Keyboard.Modifiers==ModifierKeys.Control){
                    e.Handled=true;CopyText(message.SelectionLength==0?m.Text:message.SelectedText);
                }
            };
        }
        Sharing(menu,m,peer);
        menu.Items.Add(new Separator());
        Item(menu,"多选","\uE762",()=>StartMulti(m));
        Item(menu,"删除记录…","\uE74D",()=>DeleteMessages([m]));
        body.ContextMenu=menu;
        return row;
    }
    void FitQr(){
        if(QR.Source is not BitmapSource image)return;
        // Qr() produces eight pixels per square including the quiet zone.
        int modules=image.PixelWidth/8;
        double scale=VisualTreeHelper.GetDpi(QR).DpiScaleX;
        int pixels=Math.Max(1,(int)Math.Round(228*scale/modules));
        QR.Width=QR.Height=pixels*modules/scale;
    }
    static BitmapImage Bitmap(Stream input,int width){
        using(input){
            var b=new BitmapImage();
            b.BeginInit();b.CacheOption=BitmapCacheOption.OnLoad;b.StreamSource=input;
            if(width>0)b.DecodePixelWidth=width;
            b.EndInit();b.Freeze();return b;
        }
    }
    void Accept(object sender,RoutedEventArgs e){
        if(pendingId!=null&&hub.Decide(pendingId,true) is string key)Navigate(View.Chat,key);
    }
    void Reject(object sender,RoutedEventArgs e){if(pendingId!=null)hub.Decide(pendingId,false);}
    void ShowQR(object sender,RoutedEventArgs e)=>Navigate(View.Scan);
    void ShowHistory(object sender,RoutedEventArgs e)=>Navigate(view==View.Chat?View.History:View.Chat);
    void FilterHistory(object sender,TextChangedEventArgs e){limit=80;if(view==View.History)RenderFeed();}
    void Settings(object sender,RoutedEventArgs e)=>Navigate(View.Settings);
    void Bluetooth(object sender,RoutedEventArgs e)=>Navigate(View.Bluetooth);
    void CopyLink(object sender,RoutedEventArgs e){if(server!=null){Clipboard.SetText(server.Link);Error("连接链接已复制，请仅在自己的手机浏览器上打开。");}}
    async void RefreshQR(object sender,RoutedEventArgs e){
        if(server==null)await Start(AutoNetwork());
        else{
            hub.RefreshInvite();
            if(Recheck.IsEnabled)await CheckFirewall();
        }
    }
    async Task CheckFirewall(){
        if(server is not {} target||network is not {} adapter)return;
        Recheck.IsEnabled=false;
        FirewallStatus.Text="正在检查 Windows 防火墙…";
        int port=new Uri(target.Url).Port;
        var result=await Task.Run(()=>FirewallCheck.Inspect(adapter,port,Environment.ProcessPath??""));
        if(closed||server!=target)return;
        firewall=result;
        Recheck.IsEnabled=true;
        ShowNetworkState();
    }
    void ShowNetworkState(){
        DiagnosticButton.IsEnabled=server!=null;
        displayedVisit=server?.Visit??PageVisit.None;
        bool denied=displayedVisit==PageVisit.Denied;
        bool blocked=firewall?.State is FirewallState.Blocked or FirewallState.BlockAll;
        bool warn=blocked||firewall?.Warning==true&&displayedVisit!=PageVisit.Served;
        ScanTitle.Text=denied?"请求未通过局域网校验":blocked?"防火墙已阻止连接":
            warn?"请检查防火墙权限":"手机扫码，开始互传";
        ScanSubtitle.Text=denied?"已收到访问请求，请检查两台设备的网段和代理设置":
            warn?firewall!.ProfileName+" · 点「连接诊断」查看原因和处理步骤":"手机与电脑连接同一局域网，无需安装应用";
        DiagnosticButton.Background=warn||denied?B("Tint"):Brushes.Transparent;
        ScanAdvice.Text=denied?"请连接同一子网，用手机系统浏览器直接打开最新扫码链接。":
            blocked?"刷新二维码无法解除拦截。暂时不调整权限时，可用左侧的「蓝牙互传」收发文件。":
            warn?"Windows 可能拦截手机请求。请核对当前网络和程序路径，安装版与便携版的权限可能不同。":
            "用手机浏览器打开链接，核对配对码后在电脑上允许连接。\n传输未加密，仅限可信网络。扫码打不开可点「连接诊断」。";
        if(server==null)return;
        VisitStatus.Text=displayedVisit switch {
            PageVisit.Served=>"电脑已向其他设备发送首页。若没有配对提示，请用手机系统浏览器重新扫码并点「请求连接」。",
            PageVisit.Denied=>"请求已到达电脑，但被局域网校验拒绝。请检查手机代理、VPN 和所选网卡。",
            _=>"尚未收到其他设备的首页请求。请确认手机与电脑连接同一局域网，且未启用访客隔离。"
        };
        if(!Recheck.IsEnabled||firewall==null)return;
        FirewallStatus.Text=firewall.Summary;
        string rule=$"在「入站规则」核对上方程序、{firewall.ProfileName}和 TCP {new Uri(server.Url).Port}。";
        FirewallHelp.Text=firewall.State switch {
            FirewallState.BlockAll=>"当前网络阻止所有入站连接。请使用可信的专用网络，或联系管理员。",
            FirewallState.Blocked=>rule+"同一路径的阻止规则优先于允许规则。请在可信专用网络中仅允许本地子网访问，或联系管理员。",
            _=>rule+"仅在可信网络允许本地子网访问。检测仅供参考，不能确认手机一定可达。"
        };
    }
    void SetDiagnostics(bool show){
        Diagnostics.Visibility=Vis(show);
        DiagnosticButton.Content=show?"收起诊断":"连接诊断";
        if(show)Diagnostics.BringIntoView();
        else QrView.ScrollToTop();
    }
    async void ToggleDiagnostics(object sender,RoutedEventArgs e){
        bool open=Diagnostics.Visibility!=Visibility.Visible;
        SetDiagnostics(open);
        if(open&&Recheck.IsEnabled)await CheckFirewall();
        if(open&&Diagnostics.IsVisible)Diagnostics.BringIntoView();
    }
    async void RecheckNetwork(object sender,RoutedEventArgs e)=>await CheckFirewall();
    void OpenFirewall(object sender,RoutedEventArgs e)=>Launch(Path.Combine(Environment.SystemDirectory,"WF.msc"));
    void ReloadNetworks(object? sender=null,RoutedEventArgs? e=null){
        StrictLan.IsChecked=hub.Options.StrictLan;
        NetworkExplanation.Text=hub.Options.StrictLan?
            "只自动选择物理 Wi-Fi 或以太网，要求同一子网直连。使用电脑热点时，请手动选择对应的移动热点网卡。":
            "兼容模式允许虚拟网卡，仍只接受同一子网访问。请核对所选网络是否可信。";
        var list=Network.Available(hub.Options.StrictLan,true);
        Networks.ItemsSource=list;
        Networks.SelectedItem=list.FirstOrDefault(n=>n==network)??list.FirstOrDefault();
    }
    async void ToggleStrict(object sender,RoutedEventArgs e){
        bool strict=StrictLan.IsChecked==true;
        StrictLan.IsChecked=hub.Options.StrictLan;
        if(strict==hub.Options.StrictLan||busy)return;
        if(!strict&&!Confirm("关闭严格模式将允许虚拟网卡和经代理转发的同网段请求，并断开现有连接。确定切换到兼容模式吗？"))return;
        if(strict&&hub.Devices().Any(d=>d.Online)&&!Confirm("启用严格模式会中止当前连接。确定继续吗？"))return;
        hub.Configure(hub.Options with{StrictLan=strict});
        await Start(AutoNetwork());
        ReloadNetworks();
    }
    async void Reconnect(object sender,RoutedEventArgs e){
        if(Networks.SelectedItem is not Network n){Error("未找到网卡，请连接网络后刷新列表。");return;}
        if(!Network.Available(hub.Options.StrictLan,true).Contains(n)){ReloadNetworks();Error("网卡已变动，请重新选择。");return;}
        if(n.Kind==LinkKind.Hotspot&&!Confirm("这是 Windows Wi-Fi Direct 虚拟接口。请确认已在系统中开启移动热点，并且手机连接的是该热点。继续使用此接口吗？"))return;
        if(hub.Devices().Any(l=>l.Online)&&!Confirm("重新连接将断开所有设备，继续吗？"))return;
        Navigate(View.Scan);await Start(n);
    }
    void More(object sender,RoutedEventArgs e){
        var key=selected!;
        var menu=new ContextMenu();
        var rename=new MenuItem{Header="修改设备备注"};
        rename.Click+=(_,_)=>{
            string name=Microsoft.VisualBasic.Interaction.InputBox("输入设备备注（最多 32 字）","修改设备备注",Heading.Text);
            if(name.Length>32)Error("设备备注不能超过 32 字。");else if(name.Length>0)hub.Rename(key,name);
        };
        menu.Items.Add(rename);
        var disconnect=new MenuItem{Header="断开连接"};
        disconnect.Click+=(_,_)=>{if(Confirm("确定断开与这台设备的连接吗？"))hub.Disconnect(key);};
        menu.Items.Add(disconnect);
        menu.PlacementTarget=(Button)sender;menu.IsOpen=true;
    }
    void ChooseFolder(object sender,RoutedEventArgs e){
        var dialog=new Microsoft.Win32.OpenFolderDialog{Title="选择接收目录"};
        if(dialog.ShowDialog(this)==true){
            hub.Configure(hub.Options with {Folder=dialog.FolderName});Update();
        }
    }
    void OpenFolder(object sender,RoutedEventArgs e){
        Directory.CreateDirectory(hub.Options.Folder);Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),"\""+hub.Options.Folder+"\"");
    }
    void OpenData(object sender,RoutedEventArgs e)=>Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),"\""+hub.DataPath+"\"");
    void Locate(string path){
        if(!File.Exists(path)&&!Directory.Exists(path)){Error("文件已被移动或删除。");return;}
        Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),"/select,\""+path+"\"");
    }
    static void Launch(string target,string args="")=>Process.Start(new ProcessStartInfo(target,args){UseShellExecute=true,WorkingDirectory=Environment.SystemDirectory});
    void PairBluetooth(object sender,RoutedEventArgs e)=>Launch("ms-settings:bluetooth");
    void LaunchBluetooth(object sender,RoutedEventArgs e)=>Launch(Path.Combine(Environment.SystemDirectory,"fsquirt.exe"));
    void ChooseFiles(object sender,RoutedEventArgs e)=>Pick("*.*");
    void ChooseImages(object sender,RoutedEventArgs e)=>Pick("*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.heic");
    void Pick(string pattern){
        var picker=new Microsoft.Win32.OpenFileDialog{Multiselect=true,Filter="选择文件|"+pattern,DereferenceLinks=false};
        if(picker.ShowDialog(this)==true)SendPaths(picker.FileNames);
    }
    void SendPaths(IEnumerable<string> files){
        if(selected==null||!lastOnline.GetValueOrDefault(selected)){Error("请先连接设备。");return;}
        SendBatch(selected,files.ToArray());
    }
    void OnDrag(object sender,DragEventArgs e){
        e.Effects=!draggingMessage&&view==View.Chat&&e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;
        e.Handled=true;
    }
    void DropFiles(object sender,DragEventArgs e){
        if(!draggingMessage&&view==View.Chat&&e.Data.GetData(DataFormats.FileDrop) is string[] paths)SendPaths(paths);
    }
    bool PasteAttachment(){
        if(Clipboard.ContainsFileDropList())SendPaths(Clipboard.GetFileDropList().Cast<string>());
        else if(Clipboard.ContainsImage()&&Clipboard.GetImage() is BitmapSource image){
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var bytes=new MemoryStream();
            encoder.Save(bytes);
            if(selected!=null)StageScreenshot(selected,bytes.ToArray());
        }else return false;
        return true;
    }
    void KeyDownDraft(object sender,KeyEventArgs e){
        if(e.Key==Key.V&&Keyboard.Modifiers==ModifierKeys.Control&&PasteAttachment()){e.Handled=true;return;}
        if(e.Key==Key.Enter&&Keyboard.Modifiers==ModifierKeys.None){e.Handled=true;if(!e.IsRepeat)Send(sender,e);}
    }
    void DraftChanged(object sender,TextChangedEventArgs e){if(Placeholder!=null)Placeholder.Visibility=Vis(Draft.Text.Length==0);}
    void Send(object sender,RoutedEventArgs e){
        SubmitDraft();
    }
    void ToggleTheme(object sender,RoutedEventArgs e){
        hub.Configure(hub.Options with{Dark=!hub.Options.Dark});ApplyTheme();RefreshAttachments();lastFeed=null;Update();
    }
    void ApplyTheme(){
        bool dark=hub.Options.Dark;
        string[] names=["Paper","Side","Ink","Quiet","Line","Hover","Tint","Blue","Green"];
        string[] colors=dark?["#20252D","#181D25","#EFF4FB","#AAB7C9","#363E4A","#303846","#263F60","#84B9FF","#42D199"]:
            ["#FFFFFF","#F3F6FA","#1A2535","#68758B","#E3E8F0","#E8EDF5","#DDEEFF","#1468D6","#129964"];
        for(int i=0;i<names.Length;i++)Resources[names[i]]=ColorBrush(colors[i]);
        Theme.Content=dark?"\uE706":"\uE708";
        Scan.Background=B(view==View.Scan?"Tint":"Paper");
        Computers.Background=B(view==View.Computers?"Tint":"Paper");
        shownNearby=null;
    }
    void Licenses(object sender,RoutedEventArgs e){
        var body=new TextBox{TextWrapping=TextWrapping.Wrap,IsReadOnly=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(20),Text=Edition.Description+"\n\n"};
        var asm=Assembly.GetExecutingAssembly();
        foreach(var resource in asm.GetManifestResourceNames().Where(n=>n.StartsWith("license."))){
            using var reader=new StreamReader(asm.GetManifestResourceStream(resource)!);
            body.AppendText(resource+"\n"+reader.ReadToEnd()+"\n\n");
        }
        body.ScrollToHome();
        new Window{Title="开源许可",Width=600,Height=490,Owner=this,Content=body,WindowStartupLocation=WindowStartupLocation.CenterOwner}.ShowDialog();
    }
    bool Confirm(string question)=>MessageBox.Show(this,question,"互传",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;
    void Error(string message){ErrorText.Text=message;ErrorBar.Visibility=Visibility.Visible;}
    void HideError(object sender,RoutedEventArgs e)=>ErrorBar.Visibility=Visibility.Collapsed;
}
