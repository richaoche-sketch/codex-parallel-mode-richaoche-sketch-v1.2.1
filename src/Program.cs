using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ParallelMode
{
    // Volatile, per-profile diagnostics for this button only. No window contents,
    // chat text, screen capture, or disk logs. The reader cannot send commands.
    internal sealed class DisplayStatus : IDisposable
    {
        const int Size=4096;
        readonly MemoryMappedFile mapping;
        readonly JavaScriptSerializer json=new JavaScriptSerializer();
        readonly int pid=Process.GetCurrentProcess().Id;
        int writes;
        internal int Shows,Hides,Retained,Menus;
        internal string LastHide="";
        internal int Reads,ReadErrors,Selections;
        internal long LastReadMs;
        internal string LastReadError="";
        object lastSeen;
        internal DisplayStatus(string name)
        {
            mapping=MemoryMappedFile.CreateOrOpen(name,Size);
        }
        internal static int[] Box(Rect rect)
        {
            return rect.IsEmpty?null:new[]{(int)Math.Round(rect.X),(int)Math.Round(rect.Y),
                (int)Math.Round(rect.Width),(int)Math.Round(rect.Height)};
        }
        internal void Record(string phase,string mode,Rect model,Rect button,bool hit,int controls,int models,int actions,string locator="")
        {
            var sample=new {model=Box(model),button=Box(button),clickable=hit};
            if(hit)lastSeen=new{utc=DateTime.UtcNow.ToString("o"),geometry=sample};
            string text=json.Serialize(new {version=Program.Version,phase=phase,mode=mode,locator=locator,
                shows=Shows,hides=Hides,retained=Retained,menus=Menus,lastHide=LastHide,
                reads=Reads,readErrors=ReadErrors,lastReadMs=LastReadMs,lastReadError=LastReadError,selections=Selections,
                controls=controls,models=models,actions=actions,geometry=sample,lastVisible=lastSeen,
                prepared=Box(Placement.Requested(model)),pid=pid,utc=DateTime.UtcNow.ToString("o")});
            byte[] bytes=Encoding.UTF8.GetBytes(text);
            using(var a=mapping.CreateViewAccessor(0,Size)) {
                a.Write(0,++writes);
                a.Write(4,bytes.Length);a.WriteArray(8,bytes,0,bytes.Length);
                a.Write(0,++writes);
            }
        }
        internal static string Read(string name)
        {
            try{
                using(var m=MemoryMappedFile.OpenExisting(name,MemoryMappedFileRights.Read))
                using(var a=m.CreateViewAccessor(0,Size,MemoryMappedFileAccess.Read)){
                    for(int i=0;i<16;i++){
                        int seq=a.ReadInt32(0),len=a.ReadInt32(4);
                        if((seq&1)==0 && len>0 && len<=Size-8){
                            var data=new byte[len];a.ReadArray(8,data,0,len);
                            if(a.ReadInt32(0)==seq)return Encoding.UTF8.GetString(data);
                        }
                        Thread.Sleep(5);
                    }
                }
            }catch(FileNotFoundException){}
            return "{\"phase\":\"not-running\"}";
        }
        public void Dispose(){mapping.Dispose();}
    }

    // Keep OS observations separate from the overlay. UIA calls can complete
    // after focus has already moved or after the user has closed our dropdown.
    internal class ComposerWindows
    {
        int candidateIndex;
        readonly Anchor.Fallback fallback=new Anchor.Fallback();
        internal virtual IntPtr Foreground(){return Desktop.GetForegroundWindow();}
        internal virtual Rect Locate(IntPtr host,out int c,out int m,out int a,out string detail)
        {
            return Anchor.Locate(host,out c,out m,out a,out detail,fallback);
        }
        internal virtual bool IsDesktop(IntPtr hwnd)
        {
            uint pid;
            if(hwnd==IntPtr.Zero || Desktop.GetWindowThreadProcessId(hwnd,out pid)==0)return false;
            try {
                using(var proc=Process.GetProcessById((int)pid)) {
                    return proc.ProcessName.Equals("ChatGPT",StringComparison.OrdinalIgnoreCase) ||
                           proc.ProcessName.Equals("Codex",StringComparison.OrdinalIgnoreCase);
                }
            } catch(Exception){return false;}
        }
        internal virtual IntPtr HostWindow(IntPtr lastModelWindow)
        {
            // Electron can put the app shell and chats in different windows of
            // the same process. Preflight one at a time, prefer the last match.
            var hosts=Process.GetProcessesByName("ChatGPT");
            var ids=new HashSet<uint>();
            try{
                foreach(var app in hosts)ids.Add((uint)app.Id);
            }finally{foreach(var app in hosts)app.Dispose();}
            var candidates=Desktop.AppWindows(ids);
            if(candidates.Count==0)return IntPtr.Zero;
            if(candidates.Contains(lastModelWindow))return lastModelWindow;
            return candidates[(candidateIndex++ & Int32.MaxValue)%candidates.Count];
        }
    }

    internal sealed class Companion : IDisposable
    {
        const int MissingMs=1150, FocusMs=550, SlowMs=2200;
        readonly Chip chip;
        readonly ComposerWindows windows;
        readonly DispatcherTimer timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(140)};
        readonly Stopwatch clock=Stopwatch.StartNew();
        readonly DisplayStatus display;
        readonly bool standalone;
        long next,started,checkApp,refresh,prepareAfter,menuClosedAt;
        long missingSince=-1,focusLostAt=-1;
        string standbyState="background",locator="",active="unset";
        IntPtr lastHwnd,lastModelWindow,closedMenu;
        bool pending,disposed,reading;
        int controls,models,actions,absent,generation;
        Rect model=Rect.Empty,shownFrame=Rect.Empty;

        internal Companion(string profile,bool direct):this(profile,direct,new ComposerWindows(),new Chip()){}
        internal Companion(string profile,bool direct,ComposerWindows source,Chip button)
        {
            windows=source;chip=button;
            display=new DisplayStatus(profile+".Display");
            standalone=direct;
            chip.IsVisibleChanged+=delegate{
                if(chip.IsVisible)display.Shows++;
                else display.Hides++;
            };
            chip.Pressed+=delegate{
                generation++;display.Menus++;
                missingSince=-1;
                Report("menu");
            };
            chip.MenuClosed+=delegate(IntPtr handle){
                generation++;closedMenu=handle;menuClosedAt=clock.ElapsedMilliseconds;
                // The open menu superseded the in-flight read. Its old timeout
                // cannot be evidence that the composer has since gone away.
                if(pending)started=menuClosedAt;
                missingSince=focusLostAt=-1;next=0;
                Report("menu-closed");
            };
            chip.Changed+=delegate(string value){
                display.Selections++;
                active=value;refresh=clock.ElapsedMilliseconds+15000;Report("selected");
            };
            // Application.Run may not yet have installed the dispatcher context.
            chip.Dispatcher.BeginInvoke(new Action(ReadCurrent));
            Report("starting");
            timer.Tick+=delegate{
                if(standalone && clock.ElapsedMilliseconds>=checkApp){
                    checkApp=clock.ElapsedMilliseconds+4000;
                    absent=RunningHost()?0:absent+1;
                    if(absent>=2){Application.Current.Shutdown();return;}
                }
                Follow();
            };
            timer.Start();
        }
        internal static bool RunningHost()
        {
            var hosts=Process.GetProcessesByName("ChatGPT");
            foreach(var host in hosts)host.Dispose();
            return hosts.Length>0;
        }
        void Report(string phase)
        {
            if(disposed)return;
            Rect actual=chip.IsVisible?Desktop.Frame(new WindowInteropHelper(chip).Handle):Rect.Empty;
            display.Record(phase,active,model,actual,Desktop.HitTest(chip,actual),controls,models,actions,locator);
        }
        async void ReadCurrent()
        {
            if(disposed || reading || chip.Saving || chip.Menu!=null)return;
            reading=true;
            int savedBefore=display.Selections;
            long began=clock.ElapsedMilliseconds;
            try{
                var mode=(string)(await Settings.RequestAsync("status"))["mode"];
                if(disposed)return;
                display.Reads++;display.LastReadError="";
                // A result that predates a menu selection cannot replace it.
                if(savedBefore!=display.Selections || chip.Saving || chip.Menu!=null)return;
                if(active!=mode){active=mode;chip.Update(active);}
                refresh=clock.ElapsedMilliseconds+15000;
            }catch(Exception ex){
                if(disposed)return;
                display.ReadErrors++;display.LastReadError=ex.GetType().Name;
                // Keep the last confirmed choice and retry a read, never a write.
                if(savedBefore==display.Selections)refresh=clock.ElapsedMilliseconds+4000;
            }finally{
                display.LastReadMs=clock.ElapsedMilliseconds-began;
                reading=false;
            }
        }
        static bool Usable(IntPtr host)
        {
            return host!=IntPtr.Zero && Desktop.IsWindowVisible(host) && !Desktop.IsIconic(host);
        }
        void Clear(string reason)
        {
            if(chip.IsVisible || chip.Menu!=null){
                display.LastHide=reason;
                chip.Present(lastHwnd,Rect.Empty);
            }
            missingSince=focusLostAt=-1;
            shownFrame=model=Rect.Empty;
        }
        IntPtr Foreground()
        {
            var current=windows.Foreground();
            // The non-activating button or its open menu is still part of
            // the last verified chat. Never extend that to a different app.
            if(chip.IsVisible && current!=IntPtr.Zero &&
                (current==new WindowInteropHelper(chip).Handle ||
                 (chip.Menu!=null && current==new WindowInteropHelper(chip.Menu).Handle)))return lastHwnd;
            return current;
        }
        bool Unchanged(IntPtr host)
        {
            return chip.IsVisible && host==lastHwnd && Usable(host) &&
                   !shownFrame.IsEmpty && Desktop.Frame(host)==shownFrame;
        }
        bool AwaitFocus(IntPtr current,long now)
        {
            // Windows may briefly report no foreground HWND, or the popup
            // that just closed. A real switch to a different app has no grace.
            if((current==IntPtr.Zero || (current==closedMenu && now-menuClosedAt<FocusMs)) &&
               Unchanged(lastHwnd)){
                if(focusLostAt<0)focusLostAt=now;
                if(now-focusLostAt<FocusMs){
                    next=0;display.Retained++;Report("focus-handoff");return true;
                }
            }
            focusLostAt=-1;
            return false;
        }
        bool RetryMissing(IntPtr host,int matchCount)
        {
            // Hold only an already displayed chip. Never resurrect geometry
            // across windows, ambiguous composers, resize, or a minimize.
            if(matchCount>1 || !Unchanged(host))return false;
            long now=clock.ElapsedMilliseconds;
            if(missingSince<0)missingSince=now;
            if(now-missingSince>=MissingMs)return false;
            next=0;display.Retained++;Report("retrying");return true;
        }
        bool Current(int token,IntPtr expected)
        {
            return !disposed && token==generation && chip.Menu==null && Foreground()==expected;
        }
        async void Follow()
        {
            long now=clock.ElapsedMilliseconds;
            IntPtr current=Foreground();
            if(AwaitFocus(current,now))return;
            if(lastHwnd!=current){
                generation++;
                Clear("window-change");lastHwnd=current;next=0;
            }
            if(chip.IsVisible && !Usable(lastHwnd)){
                generation++;
                Clear("host-unavailable");Report("host-unavailable");return;
            }
            if(chip.Menu!=null)return;
            if(pending){
                if(now-started>=SlowMs){
                    // A slow provider is not proof that an unchanged composer
                    // disappeared. Use the same bounded retry grace as a miss.
                    if(RetryMissing(current,0))return;
                    Clear("waiting-for-provider");Report("waiting-for-provider");
                }
                return;
            }
            if(now<next)return;
            next=now+850;
            // A background chat gets no visible overlay, focus, or input.
            bool standby=current==IntPtr.Zero || !(chip.IsVisible || windows.IsDesktop(current));
            IntPtr host=current;
            if(standby){
                if(current==IntPtr.Zero){Report("background");return;}
                if(now<prepareAfter){Report(standbyState);return;}
                prepareAfter=now+15000;
                host=windows.HostWindow(lastModelWindow);
                if(!Usable(host)){
                    model=Rect.Empty;
                    standbyState=host==IntPtr.Zero?"no-window":"minimized";
                    Report(standbyState);return;
                }
            }else{
                prepareAfter=0;
                if(!Usable(host)){Clear("host-unavailable");Report("host-unavailable");return;}
            }
            pending=true;started=now;
            int token=generation;
            try{
                Rect before=Desktop.Frame(host);
                int c=0,m=0,a=0;
                string diagnostic="";
                Rect target;
                try{
                    target=await Task.Run(()=>windows.Locate(host,out c,out m,out a,out diagnostic));
                }catch(Exception error){
                    target=Rect.Empty;diagnostic=error.GetType().Name;
                }
                if(!Current(token,current))return;
                locator=diagnostic;controls=c;models=m;actions=a;
                if(!Usable(host) || before!=Desktop.Frame(host)){
                    Clear("moving");next=0;Report("moving");return;
                }
                if(!standby && target.IsEmpty && RetryMissing(host,m))return;
                missingSince=-1;
                if(!target.IsEmpty)lastModelWindow=host;
                else if(lastModelWindow==host)lastModelWindow=IntPtr.Zero;
                if(standby){
                    model=target;
                    standbyState=target.IsEmpty?"standby-no-model":Placement.LeftOfModel(model,before).IsEmpty?"standby-no-space":"standby";
                    if(!target.IsEmpty)prepareAfter=clock.ElapsedMilliseconds+120000;
                    Report(standbyState);return;
                }
                if(target.IsEmpty || Placement.LeftOfModel(target,before).IsEmpty){
                    string phase=target.IsEmpty?"no-model":"no-space";
                    Clear(phase);Report(phase);return;
                }
                if(clock.ElapsedMilliseconds>=refresh)ReadCurrent();
                if(!Current(token,current) || !Usable(host) || before!=Desktop.Frame(host)){
                    next=0;return;
                }
                model=target;shownFrame=before;
                chip.Present(host,target);
                next=clock.ElapsedMilliseconds+245;
                Report("visible");
            }catch(Exception ex){
                if(!disposed && generation==token){
                    Clear(ex.GetType().Name);Report(ex.GetType().Name);
                }
            }finally{pending=false;}
        }
        public void Dispose(){disposed=true;generation++;timer.Stop();display.Dispose();}
    }

    internal static class Program
    {
        internal const string Version="1.2.1";
        static void ResolveHostHome()
        {
            if(!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_HOME")))return;
            var folder=new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            foreach(string name in new[]{"parallel-mode","local-parallel","cache","plugins"}){
                folder=folder.Parent;
                if(folder==null || !String.Equals(folder.Name,name,StringComparison.OrdinalIgnoreCase))return;
            }
            if(folder.Parent!=null)Environment.SetEnvironmentVariable("CODEX_HOME",folder.Parent.FullName);
        }
        static string Profile()
        {
            string home=Environment.GetEnvironmentVariable("CODEX_HOME");
            if(String.IsNullOrWhiteSpace(home))home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            uint key=0;
            foreach(char c in Path.GetFullPath(home).TrimEnd('\\').ToUpperInvariant())key=unchecked(key*31+(uint)c);
            return @"Local\CodexParallelMode.Composer."+key.ToString("X8");
        }
        // Only the mutex owner gets a WPF dispatcher. Other desktop hosts serve
        // stdio and sleep on the kernel handles for EOF or an ownership transfer.
        static void Display(string profile,ManualResetEvent eof)
        {
            var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            RegisteredWaitHandle stop=null;
            if(eof!=null)
                stop=ThreadPool.RegisterWaitForSingleObject(eof,delegate{
                    app.Dispatcher.BeginInvoke(new Action(app.Shutdown));
                },null,Timeout.Infinite,true);
            try{
                using(var ui=new Companion(profile,eof==null))app.Run();
            }finally{if(stop!=null)stop.Unregister(null);}
        }

        static void Host(string profile,Mutex single)
        {
            using(var eof=new ManualResetEvent(false)){
                var worker=new Thread(delegate(){
                    try{Protocol.Run();}
                    catch(IOException){}
                    finally{try{eof.Set();}catch(ObjectDisposedException){}}
                }){IsBackground=true};
                worker.Start();
                int ready;
                try{ready=WaitHandle.WaitAny(new WaitHandle[]{eof,single});}
                catch(AbandonedMutexException){ready=1;}
                if(ready==0)return;
                try{if(!eof.WaitOne(0))Display(profile,eof);}
                finally{single.ReleaseMutex();}
            }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if(args.Length!=1)return 2;
            bool hosted=args[0]=="--mcp";
            if(!hosted && args[0]!="--composer" && args[0]!="--diagnose")return 2;
            try{
                ResolveHostHome();
                string profile=Profile();
                if(args[0]=="--diagnose"){
                    using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))
                        output.WriteLine(DisplayStatus.Read(profile+".Display"));
                    return 0;
                }
                if(hosted && (Environment.GetEnvironmentVariable("CODEX_PARALLEL_HEADLESS")=="1" ||
                    !Companion.RunningHost())){Protocol.Run();return 0;}
                using(var single=new Mutex(false,profile+".Mutex")){
                    if(hosted)Host(profile,single);
                    else{
                        try{if(!single.WaitOne(4000))return 0;}catch(AbandonedMutexException){}
                        try{Display(profile,null);}finally{single.ReleaseMutex();}
                    }
                }
                return 0;
            }catch(Exception ex){
                if(!hosted)Console.Error.WriteLine(ex.GetType().Name);
                return 1;
            }
        }
    }
}
