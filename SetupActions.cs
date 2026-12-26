using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Huchuan;

public static class SetupActions
{
    static readonly Regex LogName=new(@"\A[0-9A-F]{64}\.jsonl(?:\.new)?\z",
        RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);
    public static bool Reserved(string name)=>name.ToLowerInvariant() is
        "config.json" or "config.json.new" or "peers.json" or "peers.json.new"||LogName.IsMatch(name);

    public static bool Handle(string[] args){
        if(Edition.Portable||args.Length!=1)return false;
        try{
            switch(args[0]){
                case "--remove-explorer-menu": ExplorerSend.Register(false);return true;
                case "--install-explorer-menu": ExplorerSend.Register(true);return true;
                case "--uninstall-options": Reset(true);return true;
                case "--confirm-reset": Reset(false);return true;
                default:return false;
            }
        }catch(Exception e){
            Environment.ExitCode=1;
            if(args[0] is "--confirm-reset" or "--uninstall-options" or "--install-explorer-menu")
                MessageBox.Show("未能完成所选设置。"+Environment.NewLine+e.Message,"互传",MessageBoxButton.OK,MessageBoxImage.Warning);
            return true;
        }
    }
    static void Reset(bool uninstall){
        if(!Environment.UserInteractive||!Directory.Exists(Edition.DataPath))return;
        if(uninstall&&!ChooseRemoval())return;
        using var mutex=new Mutex(true,@"Local\Huchuan.desktop.1",out bool available);
        while(!available){
            if(MessageBox.Show("互传还在运行。请从托盘退出后重试，或点“取消”保留原记录。",
                "互传 · 清理记录",MessageBoxButton.OKCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel)!=MessageBoxResult.OK)return;
            try{available=mutex.WaitOne(0);}catch(AbandonedMutexException){available=true;}
        }
        try{
            if(MessageBox.Show("确定清除当前 Windows 用户的互传聊天记录、设备备注和设置吗？此操作不可撤销。"+
                "\n\n收到的文件、截图、ZIP 和便携版数据将保留。选择“否”将保留全部数据。"+
                "\n\n"+Edition.DataPath,"互传 · 确认清除",MessageBoxButton.YesNo,
                MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            ClearProfile(Edition.DataPath);
        }finally{mutex.ReleaseMutex();}
    }
    static bool ChooseRemoval(){
        var window=new Window{
            Title="卸载互传 · 本机数据",Width=445,SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,Topmost=true,WindowStartupLocation=WindowStartupLocation.CenterScreen,
            FontFamily=new FontFamily("Microsoft YaHei UI"),FontSize=14,Background=Brushes.White,
            Foreground=new SolidColorBrush(Color.FromRgb(26,37,53))
        };
        var content=new StackPanel{Margin=new Thickness(24)};
        content.Children.Add(new TextBlock{Text="卸载后如何处理本机记录？",FontWeight=FontWeights.SemiBold,FontSize=18});
        var keep=new RadioButton{Content="保留聊天记录、设备和设置（推荐）",IsChecked=true,Margin=new Thickness(0,20,0,12)};
        var clear=new RadioButton{Content="清除聊天记录、设备和设置"};
        content.Children.Add(keep);content.Children.Add(clear);
        content.Children.Add(new TextBlock{Text="收到的文件、截图、打包文件和便携版数据都会保留。关闭此窗口也会保留本机记录。",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,18,0,20),Foreground=Brushes.SlateGray});
        var next=new Button{Content="继续卸载",Padding=new Thickness(20,7,20,7),HorizontalAlignment=HorizontalAlignment.Right,IsDefault=true};
        next.Click+=(_,_)=>window.DialogResult=true;
        content.Children.Add(next);window.Content=content;
        return window.ShowDialog()==true&&clear.IsChecked==true;
    }

    // Exact, non-recursive allowlist. Never use download paths, MSI properties,
    // paths from message history, or user-supplied command line paths as targets.
    internal static void ClearProfile(string directory){
        var root=new DirectoryInfo(directory);
        if(!root.Exists)return;
        if(root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("数据目录为链接，已跳过清理。");
        var files=root.EnumerateFiles("*",SearchOption.TopDirectoryOnly)
            .Where(f=>Reserved(f.Name)&&!f.Attributes.HasFlag(FileAttributes.ReparsePoint)).ToArray();
        var known=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var metadata=new List<FileInfo>();
        foreach(var file in files.Where(f=>!LogName.IsMatch(f.Name))){
            using var input=file.OpenRead();
            using var doc=JsonDocument.Parse(input);
            var data=doc.RootElement;
            if(file.Name.StartsWith("peers.",StringComparison.OrdinalIgnoreCase)){
                if(data.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("设备列表格式异常，已保留原文件。");
                foreach(var peer in data.EnumerateArray()){
                    var id=peer.GetProperty("Key").GetString();
                    if(id==null||!Regex.IsMatch(id,@"\A[A-F0-9]{64}\z")||!peer.TryGetProperty("Name",out _))
                        throw new InvalidDataException("无法验证设备编号。");
                    known.Add(id+".jsonl");
                    known.Add(id+".jsonl.new");
                }
            }else if(data.ValueKind!=JsonValueKind.Object||!data.TryGetProperty("Folder",out var path)||
                      path.ValueKind!=JsonValueKind.String||!data.TryGetProperty("Dark",out _)){
                throw new InvalidDataException("配置格式异常，已保留原文件。");
            }
            metadata.Add(file);
        }
        foreach(var file in files.Where(f=>known.Contains(f.Name)))file.Delete();
        foreach(var file in metadata)file.Delete();
    }
}
