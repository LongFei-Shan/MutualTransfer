using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Huchuan;

public static class Edition
{
#if HUCHUAN_PORTABLE
    public static bool Portable=>true;
#else
    public static bool Portable=>false;
#endif
    public static string DataPath=>Portable
        ?Path.Combine(AppContext.BaseDirectory,"Huchuan.Data")
        :Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Huchuan");
    public static string Title=>Portable?"便携版":"标准版";
    public static string Version=>typeof(Edition).Assembly.GetName().Version!.ToString(3);
    public static string Description=>$"互传 {Version} · {Title} · Windows {RuntimeInformation.ProcessArchitecture}";
    public static string InstanceSuffix=>Portable
        ?".portable."+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DataPath.ToUpperInvariant())))[..24]
        :"";
    public static Hub Open(){
        if(Portable){
            try{
                Directory.CreateDirectory(DataPath);
                using var probe=new FileStream(Path.Combine(DataPath,Guid.NewGuid().ToString("N")+".tmp"),
                    FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                throw new IOException("便携版无法写入 "+DataPath+"。请将程序移到可写文件夹后启动。",ex);
            }
        }
        return new Hub(DataPath,Portable);
    }
}

public sealed partial class Hub
{
    readonly bool portable;
    public string DataPath=>root;
    const string Marker="@data/";
    string ForDisk(string path){
        if(!portable)return path;
        string relative=Path.GetRelativePath(root,path);
        if(Path.IsPathRooted(relative)||relative==".."||relative.StartsWith(@"..\",StringComparison.Ordinal))return path;
        return Marker+relative;
    }
    string FromDisk(string path){
        if(!portable||!path.StartsWith(Marker,StringComparison.Ordinal))return path;
        string resolved=Path.GetFullPath(path[Marker.Length..],root);
        if(!ForDisk(resolved).StartsWith(Marker,StringComparison.Ordinal))
            throw new InvalidDataException("便携版数据中存在无效的相对路径。");
        return resolved;
    }
    string StoreMessage(Entry entry)=>JsonSerializer.Serialize(entry.Path==null?entry:entry with{Path=ForDisk(entry.Path)});
}
