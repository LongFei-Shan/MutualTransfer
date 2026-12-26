namespace Huchuan;

// Sample only from the UI timer. No scans of the directory and no progress
// event per packet. Use confirmed bytes so retries never inflate throughput.
public sealed class TransferRates
{
    readonly Queue<(double Time,long Bytes,int Files)> points=new();
    public double Speed {get;private set;}
    public double Average {get;private set;}
    public double FilesPerSecond {get;private set;}
    public double? Remaining {get;private set;}
    public void Sample(double seconds,long bytes,long total,int files=0,int count=0,bool paused=false){
        Average=seconds>0?bytes/seconds:0;
        if(paused||points.TryPeek(out var start)&&(start.Time>seconds||start.Bytes>bytes||start.Files>files))points.Clear();
        while(points.TryPeek(out var old)&&seconds-old.Time>4.25)points.Dequeue();
        Speed=FilesPerSecond=0;
        Remaining=null;
        if(paused)return;
        points.Enqueue((seconds,bytes,files));
        var first=points.Peek();
        double span=seconds-first.Time;
        if(span<.25)return;
        Speed=Math.Max(0,(bytes-first.Bytes)/span);
        FilesPerSecond=Math.Max(0,(files-first.Files)/span);
        if(span<1)return;
        if(total>bytes&&Speed>0)Remaining=(total-bytes)/Speed;
        else if(count>files&&FilesPerSecond>0)Remaining=(count-files)/FilesPerSecond;
    }
}

public partial class MainWindow
{
    static string Speeds(TransferRates meter)=>"实时 "+Size((long)meter.Speed)+"/s   ·   平均 "+Size((long)meter.Average)+"/s";
    static string Estimate(TransferRates meter){
        if(meter.Remaining is not double remaining)return "正在估算剩余时间";
        long seconds=(long)Math.Max(1,Math.Ceiling(remaining));
        return "预计还需 "+(seconds>=3600?$"{seconds/3600} 小时 {seconds/60%60} 分钟":
            seconds>=60?$"{seconds/60} 分 {seconds%60} 秒":$"{seconds} 秒");
    }
}
