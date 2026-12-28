using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ParallelMode
{
    // Only replace the OS foreground and accessibility readings. The dispatcher,
    // actual overlay, menu, timer, settings and asynchronous continuation are real.
    internal class StabilityTests
    {
        sealed class Fixture : ComposerWindows
        {
            internal IntPtr Host,Active;
            internal Rect Target;
            internal volatile bool Missing,Error;
            internal int Calls;
            internal volatile ManualResetEvent Block;
            internal override IntPtr Foreground() {return Active;}
            internal override bool IsDesktop(IntPtr hwnd) {return hwnd==Host;}
            internal override IntPtr HostWindow(IntPtr previous) {return IntPtr.Zero;}
            internal override Rect Locate(IntPtr hwnd,out int controls,out int models,out int actions,out string locator)
            {
                bool drop=Missing,fail=Error;
                var gate=Block;
                Interlocked.Increment(ref Calls);
                if(gate!=null && !gate.WaitOne(5000))throw new TimeoutException("unreleased fixture");
                if(fail)throw new InvalidOperationException("stale result");
                controls=drop?0:3;models=drop?0:1;actions=drop?0:2;
                locator=drop?"unavailable":"synthetic";
                return drop?Rect.Empty:Target;
            }
        }
        static int checks,failures;
        static void Check(bool pass,string message)
        {
            checks++;
            if(!pass){failures++;Console.Error.WriteLine("FAIL "+message);}
        }
        static async Task Until(Func<bool> done,string why,int limit=4500)
        {
            var started=Stopwatch.StartNew();
            while(!done()){
                if(started.ElapsedMilliseconds>limit)throw new TimeoutException(why);
                await Task.Delay(15);
            }
        }
        static async Task Exercise(Window host,bool soak)
        {
            var id=new WindowInteropHelper(host).Handle;
            var frame=Desktop.Frame(id);
            var area=new Rect(frame.Left+310,frame.Top+110,232,42);
            var source=new Fixture{Active=id,Host=id,Target=area};
            var chip=new Chip{Opacity=.01};
            int hides=0;
            chip.IsVisibleChanged+=delegate {if(!chip.IsVisible)hides++;};
            var name="Local\\ParallelMode.Stability."+Guid.NewGuid().ToString("N");
            using(var monitor=new Companion(name,false,source,chip)){
                await Until(()=>chip.IsVisible,"first display");
                var first=chip.Location;
                Check(first.Width==162 && first.Height==36,"expected reference badge size");
                if(soak){
                    // Cover two full 15-second preference refresh periods.
                    var watch=Stopwatch.StartNew();
                    int snapshots=0;
                    while(watch.ElapsedMilliseconds<32500){
                        await Task.Delay(50);
                        snapshots++;
                        if(!chip.IsVisible || chip.Location!=first || hides!=0)
                            throw new InvalidOperationException("idle blink after "+watch.ElapsedMilliseconds+"ms");
                    }
                    Check(source.Calls>35,"idle overlay was monitored throughout");
                    Console.WriteLine("Idle: {0} ms, {1} frames, {2} lookups, {3} hides",
                        watch.ElapsedMilliseconds,snapshots,source.Calls,hides);
                    foreach(string idToSave in new[]{"auto","force","off","force","auto","off"}){
                        ((Button)chip.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var popup=chip.Menu;
                        Check(popup!=null && popup.IsVisible,"menu in repeated handoff");
                        source.Active=new WindowInteropHelper(popup).Handle;
                        popup.Option(idToSave).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await popup.SaveTask;
                        // Previously active popup HWND may linger for one tick.
                        await Task.Delay(196);
                        source.Active=id;
                        await Task.Delay(190);
                        Check(chip.IsVisible && hides==0 && chip.Location==first,"flash during repeated "+idToSave);
                        Check((string)Settings.Request("status")["mode"]==idToSave,"repeated menu save");
                    }
                    Console.WriteLine("Menu: 6 selections, {0} hides",hides);
                }
                int before=hides;
                int previous=source.Calls;
                source.Missing=true;
                await Until(()=>source.Calls>previous,"idle miss");
                source.Missing=false;
                await Until(()=>source.Calls>previous+1 && chip.IsVisible,"recovery from a missing sample");
                Check(hides==before && chip.Location==first,"one idle miss hid the button");

                before=hides;
                previous=source.Calls;
                source.Error=true;
                await Until(()=>source.Calls>previous,"lost provider");
                source.Error=false;
                await Until(()=>source.Calls>previous+1 && chip.IsVisible,"provider recovery");
                Check(hides==before,"one failed read hid the button");

                // Menu close can hand focus back through a zero HWND for a tick.
                before=hides;
                ((Button)chip.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(chip.Menu!=null && chip.Menu.IsVisible,"menu opened");
                source.Active=IntPtr.Zero;
                var autoMenu=chip.Menu;
                autoMenu.Option("auto").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await autoMenu.SaveTask;
                Check((string)Settings.Request("status")["mode"]=="auto","menu persisted auto");
                await Task.Delay(235); // deliberately span the 140 ms timer interval
                Check(chip.IsVisible && hides==before,"focus handoff after menu click hid the button");
                source.Active=id;
                await Until(()=>chip.IsVisible,"focus recovery");

                // A result captured before the user chose a mode must be discarded,
                // even when it fails *after* the dropdown has already closed.
                before=hides;
                previous=source.Calls;
                using(var release=new ManualResetEvent(false)){
                    source.Error=true;source.Block=release;
                    await Until(()=>source.Calls>previous,"in-flight lookup");
                    // The read is near its deadline when the user clicks.
                    // Its original timeout must not fire after the menu closes.
                    await Task.Delay(1800);
                    ((Button)chip.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(chip.Menu!=null,"re-open after focus handoff");
                    var offMenu=chip.Menu;
                    offMenu.Option("off").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await offMenu.SaveTask;
                    await Task.Delay(680);
                    Check(chip.IsVisible && hides==before,"old timeout hid the button after clicking");
                    source.Error=false;source.Block=null;
                    release.Set();
                    await Until(()=>source.Calls>previous+1 && chip.IsVisible,"after stale lookup");
                    Check(hides==before,"late error from before a menu click hid the button");
                    Check((string)Settings.Request("status")["mode"]=="off","second selection saved");
                }
                // Multiple brief misses should not create a hide/show pair.
                before=hides;
                source.Missing=true;
                previous=source.Calls;
                await Until(()=>source.Calls>previous,"start of partial provider outage");
                await Task.Delay(450);
                source.Missing=false;
                Check(chip.IsVisible && hides==before,"short provider outage caused a blink");
                previous=source.Calls;
                await Until(()=>chip.IsVisible && source.Calls>previous,"outage recovery");

                // A provider can finish just after its slow-response threshold.
                // The same window is still visible, with unchanged geometry.
                before=hides;
                previous=source.Calls;
                using(var release=new ManualResetEvent(false)){
                    source.Block=release;
                    await Until(()=>source.Calls>previous,"start of slow query");
                    await Task.Delay(2650);
                    Check(chip.IsVisible && chip.Location==first && hides==before,
                        "a slow provider hid the button before the retry grace period");
                    source.Block=null;
                    release.Set();
                    await Until(()=>source.Calls>previous+1 && chip.IsVisible,"after slow query");
                }
                // A completely stuck provider must not leave a stale clickable
                // overlay on screen forever.
                previous=source.Calls;
                using(var release=new ManualResetEvent(false)){
                    source.Block=release;
                    await Until(()=>source.Calls>previous,"start of stuck query");
                    await Until(()=>!chip.IsVisible,"stuck provider left a clickable overlay",4100);
                    Check(!chip.IsVisible,"long provider stall must expire");
                    source.Block=null;
                    release.Set();
                    await Until(()=>source.Calls>previous+1 && chip.IsVisible,"after long stall");
                }

                // A genuine transition always cancels a retained position.
                source.Missing=true;
                previous=source.Calls;
                await Until(()=>source.Calls>previous,"before switching apps");
                source.Active=new IntPtr(12345);
                await Until(()=>!chip.IsVisible,"foreign app should hide immediately",550);
                Check(!chip.IsVisible,"foreign app obscured");
                source.Active=id;
                await Task.Delay(375);
                Check(!chip.IsVisible,"no reuse before first good result in a new foreground session");
                source.Missing=false;
                await Until(()=>chip.IsVisible,"return from other app");
                source.Missing=true;
                await Until(()=>!chip.IsVisible,"persistent missing composer",2600);
                Check(!chip.IsVisible,"stale position retained indefinitely");
                source.Missing=false;
                await Until(()=>chip.IsVisible,"second return");
                source.Target=new Rect(frame.Left+10,frame.Top+110,232,42);
                await Until(()=>!chip.IsVisible,"insufficient room must not start grace period",900);
                Check(!chip.IsVisible,"too narrow");
                source.Target=area;
                await Until(()=>chip.IsVisible,"space restored");
                source.Active=IntPtr.Zero;
                await Until(()=>!chip.IsVisible,"permanent focus loss",1500);
                Check(!chip.IsVisible,"permanent zero foreground");
            }
            chip.Close();
        }

        [STAThread]
        static int Main(string[] args)
        {
            var profile=Path.Combine(Path.GetTempPath(),"parallel-stability-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(profile);
            Environment.SetEnvironmentVariable("CODEX_HOME",profile);
            var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            var window=new Window{Width=650,Height=260,ShowActivated=false,WindowStyle=WindowStyle.None,
                ShowInTaskbar=false,Opacity=.01,WindowStartupLocation=WindowStartupLocation.CenterScreen};
            window.Content=new Grid();
            window.Loaded+=async delegate{
                try{await Exercise(window,Array.IndexOf(args,"--soak")>=0);}
                catch(Exception ex){failures++;Console.Error.WriteLine(ex);}
                finally{app.Shutdown();}
            };
            try{app.Run(window);}
            finally{Directory.Delete(profile,true);}
            Console.WriteLine("{0} {1} stability checks, {2} failures",failures==0?"PASS":"FAIL",checks,failures);
            return failures==0?0:1;
        }
    }
}
