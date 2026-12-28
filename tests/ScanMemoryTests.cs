using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ParallelMode
{
    // Run the WPF provider outside the client so its allocations cannot be
    // mistaken for memory retained by Locate. Each locator gets a fresh process.
    internal static class ScanMemoryTests
    {
        const int Block=30, Blocks=6;
        const long ClientBudget=12L*1024*1024, ProviderBudget=16L*1024*1024;
        const int HandleBudget=96;
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        static Button Add(Canvas canvas,string name,int x,int y,int width,int height)
        {
            var button=new Button{Width=width,Height=height};
            AutomationProperties.SetName(button,name);
            Canvas.SetLeft(button,x);
            Canvas.SetTop(button,y);
            canvas.Children.Add(button);
            return button;
        }

        static int Fixture()
        {
            var app=new Application();
            var canvas=new Canvas();
            for(int i=0;i<200;i++)
                Add(canvas,"History "+i,12+34*(i%20),140+16*(i/20),28,12);
            var model=Add(canvas,"GPT-6.3 Astra Persistent",296,324,232,40);
            Add(canvas,"听写",544,324,40,40);
            Add(canvas,"发送消息",596,324,40,40);
            var window=new Window{
                Width=720,Height=400,WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,
                ShowActivated=false,ShowInTaskbar=false,AllowsTransparency=true,Opacity=0,
                IsHitTestVisible=false,WindowStartupLocation=WindowStartupLocation.CenterScreen,
                Content=canvas
            };
            window.ContentRendered+=async delegate{
                var hwnd=new WindowInteropHelper(window).Handle;
                var bounds=new Rect(model.PointToScreen(new Point(0,0)),
                    model.PointToScreen(new Point(model.ActualWidth,model.ActualHeight)));
                Console.WriteLine("{0} {1}",hwnd.ToInt64(),bounds.ToString(CultureInfo.InvariantCulture));
                await Task.Run(()=>Console.ReadLine()); // EOF also closes us if the scanner exits.
                window.Close();
            };
            return app.Run(window);
        }

        static Process Start(string mode,bool fixture)
        {
            return Process.Start(new ProcessStartInfo(typeof(ScanMemoryTests).Assembly.Location,mode){
                UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=fixture,RedirectStandardOutput=true,RedirectStandardError=!fixture
            });
        }

        static void Scan(Process provider,bool native,IntPtr hwnd,Rect expected)
        {
            using(var client=Process.GetCurrentProcess()){
                long startPrivate=0,startProvider=0;
                int startHandles=0;
                string mode=native?"native":"anchor";
                Console.WriteLine("{0} expected={1}, warmup={2}, measured={3}",
                    mode,expected,Block,Blocks*Block);
                for(int block=0;block<=Blocks;block++){
                    var time=Stopwatch.StartNew();
                    for(int i=0;i<Block;i++){
                        uint pid;
                        if(Desktop.GetWindowThreadProcessId(hwnd,out pid)==0 || pid!=provider.Id)
                            throw new InvalidOperationException("Lost the synthetic WPF window");
                        int controls,models,actions;
                        string reason;
                        var actual=native
                            ?NativeButtons.Locate(hwnd,Desktop.Frame(hwnd),out controls,out models,out actions,out reason)
                            :Anchor.Locate(hwnd,out controls,out models,out actions,out reason);
                        if(actual!=expected || actual.IsEmpty || controls!=203 || models!=1 || actions!=2)
                            throw new InvalidOperationException(String.Format(
                                "{0} scan {1}: got {2}, expected {3}, controls/models/actions {4}/{5}/{6} ({7})",
                                mode,block*Block+i+1,actual,expected,controls,models,actions,reason));
                    }
                    time.Stop();
                    provider.Refresh();
                    long providerPrivate=provider.PrivateMemorySize64;
                    client.Refresh();
                    long current=client.PrivateMemorySize64;
                    int handles=client.HandleCount;
                    if(block==0){startPrivate=current;startHandles=handles;startProvider=providerPrivate;}
                    Console.WriteLine("{0} scans={1} private={2} delta={3} managed={4} handles={5} deltaHandles={6} collections={7}/{8}/{9} blockMs={10} providerDelta={11}",
                        mode,block*Block,current,current-startPrivate,GC.GetTotalMemory(false),handles,handles-startHandles,
                        GC.CollectionCount(0),GC.CollectionCount(1),GC.CollectionCount(2),time.ElapsedMilliseconds,providerPrivate-startProvider);
                    // Measure net changes, allowing temporary allocation spikes.
                    if(block==Blocks && (current-startPrivate>ClientBudget ||
                        providerPrivate-startProvider>ProviderBudget || handles-startHandles>HandleBudget))
                        throw new InvalidOperationException(mode+" exceeded net growth budget (client 12 MiB, provider 16 MiB, client handles 96)");
                }
            }
        }

        static int Measure(bool native)
        {
            // The console client has no WPF HWND to opt into screen-pixel coordinates.
            SetProcessDPIAware();
            using(var provider=Start("--fixture",true)){
                try{
                    var ready=provider.StandardOutput.ReadLineAsync();
                    if(!ready.Wait(15000) || String.IsNullOrEmpty(ready.Result))
                        throw new TimeoutException("Synthetic window failed to start");
                    string[] data=ready.Result.Split(' ');
                    var hwnd=new IntPtr(Int64.Parse(data[0]));
                    var expected=Rect.Parse(data[1]);
                    Task.Run(()=>Scan(provider,native,hwnd,expected)).GetAwaiter().GetResult();
                }
                finally{
                    provider.StandardInput.Close();
                    if(!provider.WaitForExit(5000)){provider.Kill();throw new TimeoutException("Fixture shutdown");}
                    if(provider.ExitCode!=0)throw new InvalidOperationException("Fixture failed");
                }
            }
            return 0;
        }

        [STAThread]
        static int Main(string[] args)
        {
            try{
                if(args.Length>0){
                    if(args[0]=="--fixture")return Fixture();
                    if(args[0]=="--anchor")return Measure(false);
                    if(args[0]=="--native")return Measure(true);
                    throw new ArgumentException("Use --anchor, --native or no argument for both");
                }
                int failures=0;
                foreach(var mode in new[]{"--anchor","--native"})
                    using(var scanner=Start(mode,false)){
                        var errors=scanner.StandardError.ReadToEndAsync();
                        string line;
                        while((line=scanner.StandardOutput.ReadLine())!=null)Console.WriteLine(line);
                        scanner.WaitForExit();
                        Console.Error.Write(errors.Result);
                        if(scanner.ExitCode!=0)failures++;
                    }
                Console.WriteLine("{0} scan memory ({1} failures)",failures==0?"PASS":"FAIL",failures);
                return failures==0?0:1;
            }
            catch(Exception ex){Console.Error.WriteLine("FAIL "+ex);return 1;}
        }
    }
}
