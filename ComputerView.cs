using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Huchuan;

public partial class MainWindow
{
    NearbyDiscovery? discovery;
    string? discoveryError;
    NearbyComputer[]? shownNearby;
    readonly HashSet<string> computerKeys=new();
    CancellationTokenSource? joining;
    int deliveryRevision;

    void StartDiscovery(){
        discovery?.Dispose();
        discovery=null;
        discoveryError=null;
        hub.ResetBeacon();
        if(!hub.Options.Discovery||network==null||server==null)return;
        try{discovery=new NearbyDiscovery(network,hub,new Uri(server.Url).Port);}
        catch(Exception){discoveryError="附近发现不可用，请同时填写对方的 IP 地址和连接码。";}
    }
    void ShowComputers(object sender,RoutedEventArgs e)=>Navigate(View.Computers);
    void ReconnectPeer(object sender,RoutedEventArgs e)=>Navigate(selected!=null&&computerKeys.Contains(selected)?View.Computers:View.Scan);
    void ToggleDiscovery(object sender,RoutedEventArgs e){
        bool enabled=((CheckBox)sender).IsChecked==true;
        hub.Configure(hub.Options with{Discovery=enabled});
        StartDiscovery();
        Update();
    }
    void SaveComputerName(object sender,RoutedEventArgs e){
        var name=Hub.Clean(AliasField.Text);
        if(name.Length is <1 or >32){Error("请输入 1 至 32 个字符的显示名。");return;}
        hub.Configure(hub.Options with{ComputerName=name});
        PcName.Text=AliasField.Text=hub.ComputerName;
        Notify("已更新本机显示名");
    }
    void ChangePin(object sender,RoutedEventArgs e){hub.RotateCode();ShowNearby();}
    void CopyBrowserAddress(object sender,RoutedEventArgs e){
        if(server==null)return;
        Clipboard.SetText(server.Url);
        Notify("已复制浏览器地址，不含连接码");
    }
    void AddressChanged(object sender,TextChangedEventArgs e){
        if(AddressHint!=null)AddressHint.Visibility=Vis(OtherAddress.Text.Length==0);
    }
    void ShowNearby(){
        bool active=server!=null;
        Discover.IsChecked=hub.Options.Discovery;
        Discover.IsEnabled=!busy;
        LocalComputer.Text="本机连接码  ·  "+hub.ComputerName;
        var code=hub.JoinCode;
        MyCode.Text=active?code.Insert(3," "):"—";
        var left=hub.CodeExpires-DateTime.UtcNow;
        PinCountdown.Text=active&&left.TotalSeconds>0?$"{left.Minutes}:{left.Seconds:00} 后更新":"";
        BrowserAddress.Text=server?.Url??"请先在设置中连接网卡";
        RenewPin.IsEnabled=CopyAddress.IsEnabled=active;
        bool warn=active&&firewall?.Warning==true;
        PcWarning.Visibility=Vis(warn);
        if(warn)PcWarning.Text=firewall!.Summary+"。可尝试由本机主动连接对方。";
        JoinFields.IsEnabled=NearbyList.IsEnabled=active&&joining==null;
        PairingOut.Visibility=Vis(joining!=null);
        var list=discovery?.List()??[];
        RenderNearby(list,active);
    }
    void RenderNearby(NearbyComputer[] list,bool active){
        NearbyHeading.Text="附近的电脑"+(list.Length>0?"  ·  "+list.Length:"");
        NearbyHint.Visibility=Vis(list.Length==0);
        NearbyHint.Text=!active?"当前没有可用的局域网，请检查网络并在设置中选择网卡。":
            !hub.Options.Discovery?"附近发现已关闭。可填写对方 IP 和连接码，或让对方使用浏览器连接。":
            discoveryError??discovery?.Error??"正在查找同一局域网内的电脑…\n请在对方电脑打开互传。若网络限制了发现，可用 IP 和连接码。";
        if(shownNearby!=null&&list.SequenceEqual(shownNearby))return;
        shownNearby=list;
        NearbyList.Children.Clear();
        foreach(var computer in list){
            var row=new DockPanel{Margin=new Thickness(10,9,6,9)};
            var button=new Button{Content="请求连接",Foreground=B("Blue"),Background=B("Tint"),VerticalAlignment=VerticalAlignment.Center};
            button.Click+=async(_,_)=>await JoinComputer(computer.Address,"",computer.Beacon);
            DockPanel.SetDock(button,Dock.Right);
            row.Children.Add(button);
            var symbol=Label("\uE7F4",21,"Blue");symbol.FontFamily=new FontFamily("Segoe MDL2 Assets");
            row.Children.Add(new Border{Child=symbol,Width=42,Height=42,CornerRadius=new CornerRadius(11),
                Background=B("Side"),Padding=new Thickness(10,0,0,0)});
            var name=new StackPanel{Margin=new Thickness(12,0,10,0),VerticalAlignment=VerticalAlignment.Center};
            var title=Label(computer.Name);title.FontWeight=FontWeights.SemiBold;
            name.Children.Add(title);name.Children.Add(Label(computer.Address.ToString(),12,"Quiet"));
            row.Children.Add(name);
            NearbyList.Children.Add(row);
        }
    }
    void JoinKey(object sender,KeyEventArgs e){
        if(e.Key==Key.Enter){e.Handled=true;ConnectByCode(sender,e);}
    }
    async void ConnectByCode(object sender,RoutedEventArgs e){
        try{
            string pin=OtherCode.Text.Trim().Replace(" ","");
            var target=string.IsNullOrWhiteSpace(OtherAddress.Text)?
                NearbyDiscovery.Match(discovery?.List()??[],pin).Address:
                ComputerClient.ParseAddress(OtherAddress.Text);
            await JoinComputer(target,pin,null);
        }catch(Exception ex){Error(ex.Message);}
    }
    void CancelJoin(object sender,RoutedEventArgs e)=>joining?.Cancel();
    async Task JoinComputer(IPEndPoint target,string pin,string? beacon){
        if(network==null||joining!=null||busy)return;
        ErrorBar.Visibility=Visibility.Collapsed;
        using var pending=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        joining=pending;
        PairingText.Text="正在连接  "+target;
        ShowNearby();
        try{
            string key=await ComputerClient.Connect(hub,network,target,pin,beacon,
                code=>PairingText.Text=$"配对码   {code}    ·    请在对方电脑核对并允许连接",pending.Token);
            if(pending.IsCancellationRequested){hub.Disconnect(key);return;}
            OtherCode.Clear();OtherAddress.Clear();
            joining=null;
            Navigate(View.Chat,key);
        }catch(OperationCanceledException) when(pending.IsCancellationRequested){}
        catch(Exception ex){
            if(!pending.IsCancellationRequested)Error(ex is InvalidOperationException or ArgumentException or InvalidDataException?
                ex.Message:"连接失败，请核对对方的 IP 和端口，检查对方的防火墙与网络状态。");
        }finally{
            joining=null;
            if(!closed)ShowNearby();
        }
    }
}
