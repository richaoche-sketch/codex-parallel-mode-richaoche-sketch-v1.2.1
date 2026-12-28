using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace ParallelMode
{
    internal static class Settings
    {
        const int RequestMs=15000;

        internal static Task<IDictionary<string,object>> RequestAsync(string action)
        {
            // Process startup, file I/O and process cleanup all run off the dispatcher.
            return Task.Run(()=>Request(action));
        }

        static void StopTimedOutWorker(Process worker)
        {
            // Dispose() alone leaves a running worker free to commit a late change.
            try{
                if(!worker.HasExited)worker.Kill();
            }catch(InvalidOperationException){
                if(!worker.HasExited)throw;
            }catch(System.ComponentModel.Win32Exception ex){
                if(!worker.HasExited)
                    throw new IOException("无法终止超时的配置进程。请先核对档位，避免重复切换。",ex);
            }
            if(!worker.WaitForExit(2000))
                throw new IOException("无法确认配置进程已退出。请先核对档位，避免重复切换。");
        }

        internal static IDictionary<string,object> Request(string action)
        {
            return Request(action,CancellationToken.None);
        }

        // Only an abandoned, read-only MCP call can be cancelled early. A
        // user-initiated save always keeps its normal 15-second transaction.
        internal static IDictionary<string,object> Request(string action,CancellationToken cancelled)
        {
            if (action!="auto" && action!="force" && action!="off" && action!="status")
                throw new ArgumentException("未知档位。");
            if(action!="status" && cancelled.CanBeCanceled)throw new ArgumentException("Only reads may be cancelled.");
            cancelled.ThrowIfCancellationRequested();
            string python=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @".cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe");
            string script=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"mode.py");
            if (!File.Exists(python)) throw new FileNotFoundException("未找到 Codex Python 运行环境。");
            if (!File.Exists(script)) throw new FileNotFoundException("缺少 mode.py，请重新安装插件。");
            var start = new ProcessStartInfo(python,"-I -B -X utf8 \""+script+"\" "+action){
                CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,
                // Protocol.Run can be blocked on a synchronous ReadLine on the
                // parent's pipe. Never lend that same read handle to Python.
                RedirectStandardInput=true,
                WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory
            };
            using(var process = Process.Start(start))
            using(var stdout=process.StandardOutput)
            using(var stderr=process.StandardError){
                var elapsed=Stopwatch.StartNew();
                process.StandardInput.Close();
                var output=stdout.ReadToEndAsync();
                var error=stderr.ReadToEndAsync();
                while(!process.HasExited && elapsed.ElapsedMilliseconds<RequestMs) {
                    if(cancelled.IsCancellationRequested){
                        StopTimedOutWorker(process);
                        cancelled.ThrowIfCancellationRequested();
                    }
                    process.WaitForExit((int)Math.Max(0,Math.Min(cancelled.CanBeCanceled?100:RequestMs,
                        RequestMs-elapsed.ElapsedMilliseconds)));
                }
                if (!process.HasExited ||
                    !Task.WaitAll(new Task[]{output,error},(int)Math.Max(0,RequestMs-elapsed.ElapsedMilliseconds))){
                    StopTimedOutWorker(process);
                    throw new TimeoutException(action=="status" ? "读取档位超时，稍后会自动重新读取。" :
                        "保存档位超时，已停止本次请求。请核对当前档位后再试。");
                }
                if (String.IsNullOrWhiteSpace(output.Result))
                    throw new IOException("读取配置失败。请检查 Codex 运行环境。"+error.Result);
                var result=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(output.Result);
                if(result.ContainsKey("error")) throw new IOException((string)result["error"]);
                if(process.ExitCode!=0)throw new IOException("更新失败，请检查文件权限。");
                return result;
            }
        }
    }

    internal static class Placement
    {
        // A model pill 232 x 42 in the reference screenshot starts at (297,31).
        // Keep the spinner and some breathing room free to the left of the picker.
        internal static Rect LeftOfModel(Rect model,Rect frame)
        {
            if(model.IsEmpty || frame.IsEmpty || !frame.Contains(model))return Rect.Empty;
            var pos=Requested(model);
            return !pos.IsEmpty && frame.Contains(pos)?pos:Rect.Empty;
        }
        internal static Rect Requested(Rect model)
        {
            if(model.IsEmpty || model.Height<14 || model.Height>112 || model.Width<model.Height*1.7 ||
                model.Width>model.Height*15)return Rect.Empty;
            double unit=model.Height;
            double right=Math.Round(model.Left-1.82*unit);
            double width=Math.Round(3.86*unit),height=Math.Round(.86*unit);
            double y=Math.Round(model.Top-unit*.025);
            return new Rect(right-width,y,width,height);
        }
    }

    internal static class Paint
    {
        static readonly bool Light = (int)Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",0)==1;
        internal static Brush Color(string dark,string light)
        {
            var brush=(SolidColorBrush)new BrushConverter().ConvertFromString(Light?light:dark);
            brush.Freeze();
            return brush;
        }
        internal static readonly Brush Border=Color("#464648","#DADCE1"),
            Ink=Color("#FAFAFA","#17181A"), Hint=Color("#C7C7C9","#61636B"),
            Accent=Color("#8AC4FF","#006CD7"), Warning=Color("#FFB15B","#AF4B03"),
            Hover=Color("#3A3A3C","#EBEEF2");
        internal static readonly FontFamily Face = new FontFamily("Segoe UI, Microsoft YaHei UI, Microsoft YaHei");
        internal static string Label(string id)
        {
            switch(id) {case "auto":return "自动追求多发";case "off":return "关闭";case "force":return "强制追求多发";default:return "选择档位";}
        }
        internal static TextBlock Label(string text,double size,Brush ink,bool bold)
        {
            return new TextBlock {Text=text,FontSize=size,FontFamily=Face,Foreground=ink,
                FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal, VerticalAlignment=VerticalAlignment.Center};
        }
        internal static FrameworkElement Icon(string id,Brush stroke,double size)
        {
            string data;
            switch(id){
                case "down":data="M5,9 L12,16 L19,9";break;
                case "check":data="M5,12 L10,17 L19,7";break;
                default:data="M3,12 L6,12 Q9,12 9,8 L9,7 Q9,4 12,4 L20,4 M6,12 L20,12 M6,12 Q9,12 9,16 L9,17 Q9,20 12,20 L20,20 M17,1 L20,4 L17,7 M17,9 L20,12 L17,15 M17,17 L20,20 L17,23";break;
            }
            var canvas=new Canvas{Width=24,Height=24};
            canvas.Children.Add(new System.Windows.Shapes.Path{Data=Geometry.Parse(data), Stroke=stroke,StrokeThickness=2,
                StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,StrokeLineJoin=PenLineJoin.Round});
            return new Viewbox{Width=size,Height=size,Child=canvas,VerticalAlignment=VerticalAlignment.Center};
        }
        internal static Button Bare(string name)
        {
            var presenter=new FrameworkElementFactory(typeof(ContentPresenter));
            var template=new ControlTemplate(typeof(Button)){VisualTree=presenter};
            var button=new Button {Template=template,Cursor=Cursors.Hand,Background=Brushes.Transparent};
            AutomationProperties.SetName(button,name);
            return button;
        }
        internal static Border Surface(UIElement content,Brush bg,Brush edge,int radius)
        {
            return new Border{Child=content,CornerRadius=new CornerRadius(radius),Background=bg,
                BorderBrush=edge,BorderThickness=new Thickness(1)};
        }
    }
}
