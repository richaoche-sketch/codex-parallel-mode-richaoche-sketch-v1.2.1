using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.IO;
using System.Web.Script.Serialization;
using System.Threading.Tasks;
using Path=System.IO.Path;

namespace ParallelMode
{
    // This harness only presents its own synthetic composer window. Test changes
    // are made in a new empty Codex profile owned by this process.
    internal class HostTests
    {
        static int checks, error;
        static void Assert(bool ok,string msg){if(!ok)throw new Exception(msg);checks++;}
        static void CheckProtocol(){
            var js=new JavaScriptSerializer();
            var reply=js.Deserialize<Dictionary<string,object>>(Protocol.Respond(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}"));
            Assert(reply.ContainsKey("result") && (int)reply["id"]==3,"Missing initialized result");
            Assert(js.Serialize(reply).Contains("1.2.1"),"Old server revision");
            var tools=Protocol.Respond("{\"id\":\"t\",\"method\":\"tools/list\"}");
            Assert(tools.Contains("parallel_mode_status") && tools.Contains("readOnlyHint"),"Missing read-only status tool");
            Assert(Protocol.Respond("{\"method\":\"notifications/initialized\"}")==null,"Notification got a response");
            var read=Protocol.Respond("{\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"parallel_mode_status\"}}");
            Assert(read.Contains("unset"),"Unexpected empty home status");
            var write=Protocol.Respond("{\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"force\"}}");
            Assert(write.Contains("error") && !File.Exists(Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME"),"AGENTS.md")),"Unexpected write access");
        }

        static void Put(Canvas panel,FrameworkElement child, double x,double y)
        {
            Canvas.SetLeft(child,x);Canvas.SetTop(child,y);panel.Children.Add(child);
        }
        static Canvas Composer()
        {
            var screen=new Canvas{Width=480,Height=225,Background=Paint.Color("#212121","#FAFAFA")};
            var body=Paint.Surface(null,Paint.Color("#363636","#F3F3F4"),Brushes.Transparent,20);
            body.Width=450;body.Height=82;Put(screen,body,15,127);
            Put(screen,Paint.Label("输入消息",13,Paint.Hint,false),32,139);
            var name=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center};
            name.Children.Add(Paint.Label("GPT-6.3 Astra ",12,Paint.Ink,false));
            name.Children.Add(Paint.Label("Persistent",12,Paint.Color("#C4A3FF","#753CC3"),false));
            var model=Paint.Bare("GPT-6.3 Astra Persistent");
            model.Content=Paint.Surface(name,Paint.Color("#474747","#E6E6E7"),Brushes.Transparent,15);
            model.Width=155;model.Height=28;Put(screen,model,218,171);
            var busy=new Ellipse{Stroke=Paint.Hint,StrokeThickness=1.5,Width=11,Height=11,StrokeDashArray=new DoubleCollection{9,6}};
            Put(screen,busy,201,179);
            var mic=Paint.Bare("听写");
            var micIcon=new System.Windows.Shapes.Path{Data=Geometry.Parse("M11,4 A3,3 0 0 1 17,4 L17,11 A3,3 0 0 1 11,11 Z M8,10 A6,7 0 0 0 20,10 M14,17 L14,21"),
                Stroke=Paint.Ink,StrokeThickness=1.25,Margin=new Thickness(0,4,0,0)};
            mic.Width=28;mic.Height=28;mic.Content=micIcon;Put(screen,mic,381,171);
            var send=Paint.Bare("发送消息");send.Width=28;send.Height=28;
            var arrow=new System.Windows.Shapes.Path{Data=Geometry.Parse("M8,14 L14,8 L20,14 M14,8 L14,21"),Stroke=Paint.Color("#171717","#FFFFFF"),StrokeThickness=1.25};
            send.Content=Paint.Surface(arrow,Paint.Ink,Brushes.Transparent,14);Put(screen,send,417,171);
            return screen;
        }

        static void Save(string folder,string name,Visual part,Size size,double zoom)
        {
            var image=new RenderTargetBitmap((int)Math.Ceiling(size.Width*zoom),(int)Math.Ceiling(size.Height*zoom),
                96*zoom,96*zoom,PixelFormats.Pbgra32);
            image.Render(part);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
            using(var file=File.Create(Path.Combine(folder,name+".png")))encoder.Save(file);
        }
        static void Preview(Window fake,Chip chip,string directory)
        {
            var canvas=(Canvas)fake.Content;
            var backdrop=new DrawingVisual();
            var target=chip.Location;
            var button=fake.PointFromScreen(target.TopLeft);
            var menu=fake.PointFromScreen(chip.Menu.PointToScreen(new Point(0,0)));
            using(var draw=backdrop.RenderOpen()) {
                draw.DrawRectangle(new VisualBrush(canvas),null,new Rect(canvas.RenderSize));
                draw.DrawRectangle(new VisualBrush((FrameworkElement)chip.Content),null,new Rect(button,chip.RenderSize));
                draw.DrawRectangle(new VisualBrush((FrameworkElement)chip.Menu.Content),null,new Rect(menu,chip.Menu.RenderSize));
            }
            Save(directory,"composer",backdrop,canvas.RenderSize,1.5);
            Save(directory,"button",(FrameworkElement)chip.Content,chip.RenderSize,1.5);
            Save(directory,"dropdown",(FrameworkElement)chip.Menu.Content,chip.Menu.RenderSize,1.5);
        }

        static async Task Check(Window fake,string[] args)
        {
            var hwnd=new WindowInteropHelper(fake).Handle;
            var own=new HashSet<uint>{(uint)System.Diagnostics.Process.GetCurrentProcess().Id};
            Assert(Desktop.AppWindows(own).Contains(hwnd),"Missing visible chat-shaped app window");
            Assert(Desktop.AppWindows(new HashSet<uint>()).Count==0,"Window from another app included");
            var anchor=await Task.Run(()=>Anchor.Locate(hwnd));
            Assert(!anchor.IsEmpty,"Fixture isn't discoverable");
            int controls=0,models=0,actions=0;
            string reason="";
            var native=await Task.Run(()=>NativeButtons.Locate(hwnd,Desktop.Frame(hwnd),out controls,out models,out actions,out reason));
            Assert(native==anchor && controls>=3 && models==1 && actions==2,"Native renderer discovery failed: "+reason);
            var chip=new Chip();
            int clicks=0;
            chip.Pressed+=delegate{clicks++;};
            chip.Update("auto");
            chip.Present(hwnd,anchor);
            chip.UpdateLayout();
            await Task.Delay(150);
            var top=chip.PointToScreen(new Point(0,0));
            var end=chip.PointToScreen(new Point(chip.ActualWidth,chip.ActualHeight));
            Assert(end.X<anchor.Left-1.6*anchor.Height && top.X>anchor.Left-6*anchor.Height &&
                Math.Abs(anchor.Top-top.Y)<=.1*anchor.Height,"Wrong actual chip match: "+top+".."+end+" target "+anchor);
            Assert(Desktop.HitTest(chip,chip.Location),"Center hit-test failed");
            var displayName="Local\\ParallelMode.Synthetic."+Guid.NewGuid().ToString("N");
            using(var d=new DisplayStatus(displayName)){
                d.Record("visible","auto",anchor,chip.Location,true,3,1,2);
                Assert(DisplayStatus.Read(displayName).Contains("\"clickable\":true"),"No button geometry to validate");
                d.Record("background","auto",Rect.Empty,Rect.Empty,false,0,0,0);
                var data=DisplayStatus.Read(displayName);
                Assert(data.Contains("background") && data.Contains("\"clickable\":true"),"Unable to verify last foreground representation");
                d.Record("standby", "auto",anchor,Rect.Empty,false,3,1,2);
                var idle=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(DisplayStatus.Read(displayName));
                Assert(idle.ContainsKey("prepared") && idle["prepared"]!=null,"No standby location for an inactive window");
                var geometry=(Dictionary<string,object>)idle["geometry"];
                Assert(geometry["button"]==null && !(bool)geometry["clickable"],"Claimed the hidden button was clickable");
            }
            Assert(DisplayStatus.Read(displayName).Contains("not-running"),"Retained diagnostic state on disk");
            var button=(Button)chip.Content;
            Assert(AutomationProperties.GetName(button).Contains("自动追求多发"),"No mode name");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(clicks==1,"Chip not clickable");
            await Task.Delay(130);
            Assert(chip.Menu!=null && chip.Menu.IsVisible,"Button did not open a dropdown");
            Assert(chip.Menu.Option("auto").IsVisible && chip.Menu.Option("off").IsVisible && chip.Menu.Option("force").IsVisible,"Expected three visible choices");
            var menuEnd=chip.Menu.PointToScreen(new Point(chip.Menu.ActualWidth,chip.Menu.ActualHeight));
            Assert(menuEnd.Y<=top.Y+1 && menuEnd.Y>top.Y-20 && Math.Abs(menuEnd.X-end.X)<3,"Menu should open above the chip");
            if(args.Length>0)Preview(fake,chip,args[0]);
            var firstMenu=chip.Menu;
            firstMenu.Option("force").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await firstMenu.SaveTask;
            Assert((chip.Menu==null || !chip.Menu.IsVisible) && AutomationProperties.GetName((Button)chip.Content).Contains("强制追求多发"),"Selection did not update and close");
            Assert(File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME"),"AGENTS.md")).Contains("当前档位为「强制追求多发」"),"Menu did not write mode");
            await Task.Delay(200);
            fake.Left+=15;fake.Top+=10;fake.UpdateLayout();
            var moved=await Task.Run(()=>Anchor.Locate(hwnd));
            chip.Present(hwnd,moved);chip.UpdateLayout();
            await Task.Delay(80);
            var newTop=chip.PointToScreen(new Point(0,0));
            Assert(Math.Abs((newTop.X-top.X)-(moved.X-anchor.X))<=1 && Math.Abs((newTop.Y-top.Y)-(moved.Y-anchor.Y))<=1,"Did not follow movement");
            ((Button)chip.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(chip.Menu!=null && chip.Menu.IsVisible,"Second menu open failed");
            var secondMenu=chip.Menu;
            secondMenu.Option("off").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await secondMenu.SaveTask;
            Assert((string)Settings.Request("status")["mode"]=="off","Second click failed to return to standard mode");
            chip.Present(hwnd,Rect.Empty);
            Assert(!chip.IsVisible,"Chip remained after composer disappeared");
            chip.Close();
        }

        [STAThread]
        static int Main(string[] args)
        {
            var test=Path.Combine(Path.GetTempPath(),"codex-chip-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(test);Environment.SetEnvironmentVariable("CODEX_HOME",test);
            var app=new Application();
            var fake=new Window{Width=480,Height=225,ShowActivated=false,WindowStyle=WindowStyle.None,Opacity=0.01,ShowInTaskbar=false,
                WindowStartupLocation=WindowStartupLocation.CenterScreen,Content=Composer()};
            app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
            fake.ContentRendered+=async delegate{
                try { CheckProtocol(); await Check(fake,args);Console.WriteLine("PASS {0} host checks",checks); }
                catch(Exception ex){Console.Error.WriteLine("FAIL after {0} host checks: {1}",checks,ex);error=1;}
                finally{app.Shutdown();}
            };
            app.Run(fake);
            Directory.Delete(test,true);
            return error;
        }
    }
}
