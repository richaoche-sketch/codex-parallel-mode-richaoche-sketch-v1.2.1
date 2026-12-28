// Test the packaged executable with a continuously open MCP transport.
// The launcher supplies a temporary profile and a private copy of mode.py.
using System;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Collections.Generic;

internal static class IoHarness
{
    static readonly Assembly App=Assembly.LoadFrom("ParallelMode.exe");
    static readonly BindingFlags Private=BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    static Type Part(string name){return App.GetType("ParallelMode."+name,true);}
    static string Request(string action)
    {
        try{
            var response=(IDictionary<string,object>)Part("Settings").GetMethod("Request",Private,
                null,new[]{typeof(string)},null).Invoke(null,new object[]{action});
            return (string)response["mode"];
        }catch(TargetInvocationException ex){
            return ex.InnerException.GetType().Name;
        }
    }
    static int Session()
    {
        // The same ordering as the desktop host. Keep the protocol's read
        // pending while the menu's requests use a separate worker thread.
        var worker=new Thread(new ThreadStart(delegate{
            Thread.Sleep(170);
            foreach(string action in new[]{"status","auto","status","force","status","off","status"})
                Console.Error.WriteLine(action+"="+Request(action));
            Console.Error.WriteLine("DONE");
        }));
        worker.IsBackground=true;worker.Start();
        Part("Protocol").GetMethod("Run",Private).Invoke(null,null);
        worker.Join(3000);
        return 0;
    }
    static int Responsive()
    {
        var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        int exit=1;
        app.Dispatcher.BeginInvoke(new Action(async delegate{
            try{
                var type=Part("Dropdown");
                var menu=(Window)Activator.CreateInstance(type,Private,null,new object[]{"off"},null);
                string saved=null;
                Action<string> set=delegate(string mode){saved=mode;};
                type.GetEvent("Selected",Private).GetAddMethod(true).Invoke(menu,new object[]{set});
                var choose=type.GetMethod("Option",Private);
                var button=(Button)choose.Invoke(menu,new object[]{"auto"});
                var timer=Stopwatch.StartNew();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                long elapsed=timer.ElapsedMilliseconds;
                bool early=saved!=null;
                await Task.Delay(75);
                bool busy=saved==null && !((Button)choose.Invoke(menu,new object[]{"force"})).IsEnabled;
                while(saved==null && timer.ElapsedMilliseconds<22000)await Task.Delay(15);
                Console.WriteLine("click_ms="+elapsed+" early="+early+" busy="+busy+" saved="+saved);
                if(!early && busy && saved=="auto" && elapsed<500)exit=0;
            }finally{app.Shutdown();}
        }));
        app.Run();
        return exit;
    }
    static int Startup()
    {
        // Dispose before the window timer's first tick. This exercises startup
        // without inspecting any real app or painting an overlay.
        var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var timer=Stopwatch.StartNew();
        using(var ui=(IDisposable)Activator.CreateInstance(Part("Companion"),Private,null,
              new object[]{"Local\\ParallelMode.Startup."+Guid.NewGuid().ToString("N"),false},null)){
            timer.Stop();
        }
        app.Shutdown();
        Console.WriteLine("startup_ms="+timer.ElapsedMilliseconds);
        return timer.ElapsedMilliseconds<600?0:1;
    }
    [STAThread]
    static int Main(string[] args)
    {
        if(args[0]=="session")return Session();
        if(args[0]=="ui")return Responsive();
        if(args[0]=="startup")return Startup();
        Console.WriteLine(Request(args[0]));
        return 0;
    }
}
