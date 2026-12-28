using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ParallelMode
{
    internal static class PanelTests
    {
        static int checks;
        static void Assert(bool value, string why){
            if(!value)throw new Exception(why);
            checks++;
        }
        internal static void Save(FrameworkElement content,string file)
        {
            content.Measure(new Size(600,600));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            var pixels=new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth*1.5),
                (int)Math.Ceiling(content.ActualHeight*1.5),144,144,PixelFormats.Pbgra32);
            pixels.Render(content);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(pixels));
            using(var stream=File.Create(file))encoder.Save(stream);
        }
        static void VerifyPosition()
        {
            var reference=new Rect(297,31,232,42);
            var region=new Rect(51,25,174,42);
            var frame=new Rect(0,0,640,78);
            var placed=Placement.LeftOfModel(reference,frame);
            Assert(!placed.IsEmpty && region.Contains(placed),"Outside the marked composer region: "+placed);
            Assert(placed.Width>=142 && placed.Height>=32,"Button too small");
            foreach(double scale in new[]{0.75,1.0,1.25,1.5,2.0}) {
                var box=new Rect(-1920,100,1280*scale,740*scale);
                var pill=new Rect(box.Left+740*scale,box.Top+620*scale,232*scale,42*scale);
                var actual=Placement.LeftOfModel(pill,box);
                Assert(!actual.IsEmpty && box.Contains(actual),"Off screen "+scale);
                Assert(actual.Right<pill.Left-36*scale && actual.Left>pill.Left-258*scale,"Space for busy indicator "+scale);
                Assert(Math.Abs(actual.Top-pill.Top)<=4*scale,"Not on the same row at "+scale);
            }
            Assert(Placement.LeftOfModel(Rect.Empty,frame).IsEmpty,"Missing model placed a chip");
            Assert(Placement.LeftOfModel(new Rect(20,30,210,40),frame).IsEmpty,"Narrow window moved button into a control");
            Assert(Placement.LeftOfModel(new Rect(280,24,48,30),frame).IsEmpty,"Settings switch is still a target");
            Assert(Placement.LeftOfModel(new Rect(297,31,232,42),new Rect(0,0,640,50)).IsEmpty,"Clipped model still shows");
        }
        static void VerifyNoTray()
        {
            var flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
            Assert(!Assembly.GetExecutingAssembly().GetTypes().SelectMany(t=>t.GetFields(flags))
                .Any(f=>f.FieldType.FullName=="System.Windows.Forms.NotifyIcon"),"Tray icon is still owned");
            Assert(Assembly.GetExecutingAssembly().GetType("ParallelMode.ModePanel")==null,"Legacy panel is still bundled");
        }

        [STAThread]
        public static int Main(string[] args)
        {
            var tmp=Path.Combine(Path.GetTempPath(),"codex-mode-test-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Environment.SetEnvironmentVariable("CODEX_HOME",tmp);
            var doc=Path.Combine(tmp,"AGENTS.md");
            var cfg=Path.Combine(tmp,"config.toml");
            try {
                var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                VerifyPosition(); VerifyNoTray();
                File.WriteAllText(doc,"留存的用户指令\n");
                File.WriteAllText(cfg,"[agents]\ndefault_subagent_model = \"demo\"\n");
                Exception failure=null;
                app.Dispatcher.BeginInvoke(new Action(async delegate{
                  try{
                  foreach(var id in new[]{"auto","force","off","auto"}){
                    var panel=new Dropdown((string)Settings.Request("status")["mode"]);
                    Button button=panel.Option(id);
                    Assert(AutomationProperties.GetName(button)==Paint.Label(id),"Wrong label for "+id);
                    string selected=null;
                    panel.Selected+=delegate(string choice){selected=choice;};
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await panel.SaveTask;
                    Assert(selected==id,"Click did not select "+id);
                    string persisted=(string)Settings.Request("status")["mode"];
                    Assert(persisted==id,"Selection lost on reopen: "+id);
                    string conf=File.ReadAllText(cfg);
                    Assert(conf.Contains("default_subagent_model = \"demo\""),"User configuration lost");
                    Assert(conf.Contains(" = 128")== (id!="off"),"Wrong limit for "+id);
                    Assert(!conf.Contains("enabled = false"),"Off disabled native agents");
                    Assert(File.ReadAllText(doc).StartsWith("留存的用户指令"),"Original content missing");
                    if(args.Length>0)Save((FrameworkElement)new Dropdown(persisted).Content,Path.Combine(args[0],id+".png"));
                  }
                  }catch(Exception ex){failure=ex;}
                  finally{app.Shutdown();}
                }));
                app.Run();
                if(failure!=null)throw failure;
                Console.WriteLine("PASS {0} mode and placement checks",checks);
                return 0;
            }
            catch(Exception ex){Console.Error.WriteLine("FAIL after {0} checks: {1}",checks,ex);return 1;}
            finally { Directory.Delete(tmp,true); }
        }
    }
}
