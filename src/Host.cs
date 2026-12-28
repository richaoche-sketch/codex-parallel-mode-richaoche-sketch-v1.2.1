using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using Forms=System.Windows.Forms;

namespace ParallelMode
{
    internal static class Desktop
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Bounds {public int Left,Top,Right,Bottom;}
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd,out Bounds rect);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint process);
        internal static Rect Frame(IntPtr window)
        {
            Bounds b;
            if (!GetWindowRect(window,out b) || b.Right<=b.Left || b.Bottom<=b.Top) return Rect.Empty;
            return new Rect(b.Left,b.Top,b.Right-b.Left,b.Bottom-b.Top);
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Pixel { public int X,Y; }
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Pixel point);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
        delegate bool EnumProc(IntPtr hwnd,IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr data);
        internal static List<IntPtr> AppWindows(HashSet<uint> processes)
        {
            var found=new List<IntPtr>();
            EnumWindows(delegate(IntPtr hwnd,IntPtr ignored){
                uint pid;
                if(GetWindowThreadProcessId(hwnd,out pid)>0 && processes.Contains(pid) &&
                    !IsIconic(hwnd) && IsWindowVisible(hwnd)){
                    var box=Frame(hwnd);
                    if(!box.IsEmpty && box.Width>=350 && box.Height>=200)found.Add(hwnd);
                }
                return true;
            },IntPtr.Zero);
            return found;
        }
        internal static bool HitTest(Window local,Rect bounds)
        {
            if(bounds.IsEmpty || !local.IsVisible)return false;
            var point=new Pixel{X=(int)(bounds.Left+bounds.Width/2),Y=(int)(bounds.Top+bounds.Height/2)};
            var handle=new WindowInteropHelper(local).Handle;
            return IsWindowVisible(handle) && WindowFromPoint(point)==handle;
        }
        internal static void SetPosition(Window local,Rect pixelBounds)
        {
            var handle = new WindowInteropHelper(local).EnsureHandle();
            var transform=HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
            var point=transform.Transform(pixelBounds.TopLeft);
            var size=transform.Transform((Vector)pixelBounds.Size);
            local.Width=size.X;local.Height=size.Y;local.Left=point.X;local.Top=point.Y;
        }
    }

    internal class Chip : Window
    {
        internal event Action Pressed;
        internal event Action<IntPtr> MenuClosed;
        internal Rect Location { get {return location;} }
        internal event Action<string> Changed;
        internal bool Saving { get; private set; }
        internal Dropdown Menu {get; private set;}
        string active;
        Rect location;
        DateTime ignoreBefore;
        internal Chip()
        {
            WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;AllowsTransparency=true;
            ShowInTaskbar=false;ShowActivated=false;Topmost=true;Background=Brushes.Transparent;
            Title="子代理并行模式 · 输入栏";Width=112;Height=25;
            SourceInitialized+=delegate{
                // Mouse down opens our menu without activating this floating button first.
                HwndSource.FromHwnd(new WindowInteropHelper(this).Handle).AddHook(
                    delegate(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled){
                        if(message==0x21){handled=true;return new IntPtr(3);}
                        return IntPtr.Zero;
                    });
            };
            Closed+=delegate{if(Menu!=null)Menu.Close();};
            Update("unset");
        }
        internal void Update(string id)
        {
            if(active==id && Content!=null)return;
            active=id;
            var label=Paint.Label(id);
            var button=Paint.Bare("子代理并行模式，"+label);
            button.ToolTip="子代理并行模式 · "+label;
            ToolTipService.SetInitialShowDelay(button,450);
            var row=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            var glyph=Paint.Icon("branch",id=="force"?Paint.Warning:id=="auto"?Paint.Accent:Paint.Hint,13);
            glyph.Margin=new Thickness(0,0,5,0);
            row.Children.Add(glyph);
            var text=Paint.Label(label,12,Paint.Ink,false);
            text.Margin=new Thickness(0,0,5,0);row.Children.Add(text);
            row.Children.Add(Paint.Icon("down",Paint.Hint,12));
            var border=Paint.Surface(row,Paint.Color("#474749","#F0F0F1"),Paint.Color("#505052","#DDDDDF"),13);
            border.Width=112;border.Height=25;
            var normal=border.Background;
            button.Content=new Viewbox{Child=border,Stretch=Stretch.Fill};
            button.MouseEnter+=delegate{border.Background=Paint.Hover;};
            button.MouseLeave+=delegate{border.Background=normal;};
            button.Click+=delegate{
                if (Saving || DateTime.Now<ignoreBefore) return;
                if(Pressed!=null) Pressed();
                if(Menu!=null){Menu.Close();return;}
                var menu=new Dropdown(active);
                Menu=menu;
                menu.BusyChanged+=delegate(bool busy){Saving=busy;};
                IntPtr handle=IntPtr.Zero;
                menu.SourceInitialized+=delegate{handle=new WindowInteropHelper(menu).Handle;};
                menu.Closed+=delegate{
                    Menu=null;ignoreBefore=DateTime.Now.AddMilliseconds(120);
                    if(MenuClosed!=null)MenuClosed(handle);
                };
                menu.Selected+=delegate(string choice){
                    Update(choice);
                    if(Changed!=null)Changed(choice);
                };
                menu.OpenAt(location);
            };
            Content=button;
        }
        internal void Present(IntPtr hwnd,Rect model)
        {
            var bounds=Placement.LeftOfModel(model,Desktop.Frame(hwnd));
            if (bounds.IsEmpty) {
                if(Menu!=null)Menu.Close();
                if(IsVisible)Hide();
                location=Rect.Empty;
                return;
            }
            if(!IsVisible || location!=bounds) {
                location=bounds;
                Desktop.SetPosition(this,bounds);
                if(!IsVisible)Show();
            }
        }
    }

    internal class Dropdown : Window
    {
        internal event Action<string> Selected;
        internal event Action<bool> BusyChanged;
        internal Task SaveTask { get; private set; }
        bool closed;
        readonly Dictionary<string,Button> choices=new Dictionary<string,Button>();
        readonly string[] ids={"off","auto","force"};
        int focused;
        internal Button Option(string id){return choices[id];}
        internal Dropdown(string selected)
        {
            Closed+=delegate{closed=true;};
            WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;AllowsTransparency=true;
            ShowInTaskbar=false;Topmost=true;Background=Brushes.Transparent;Title="选择子代理并行模式";
            var rows=new StackPanel{Margin=new Thickness(4)};
            for(int i=0;i<ids.Length;i++) {
                string id=ids[i];bool current=id==selected;
                if(current)focused=i;
                var button=Paint.Bare(Paint.Label(id));
                AutomationProperties.SetHelpText(button,current?"已选中":"按下切换");
                var line=new Grid{Margin=new Thickness(10,0,9,0)};
                var label=Paint.Label(Paint.Label(id),13,Paint.Ink,false);
                line.Children.Add(label);
                if(current) {
                    var check=Paint.Icon("check",id=="force"?Paint.Warning:Paint.Ink,16);check.HorizontalAlignment=HorizontalAlignment.Right;
                    line.Children.Add(check);
                }
                var frame=Paint.Surface(line,Brushes.Transparent,Brushes.Transparent,7);frame.Height=33;
                button.ToolTip=id=="off"?"恢复 Codex 官方标准模式":id=="auto"?"由系统按需分配，最多 128 个":"高用量 · 尽量用满 128 个名额，完全不考虑 Token 消耗";
                button.MouseEnter+=delegate{frame.Background=Paint.Hover;};
                button.MouseLeave+=delegate{frame.Background=Brushes.Transparent;};
                button.GotKeyboardFocus+=delegate{frame.Background=Paint.Hover;};
                button.LostKeyboardFocus+=delegate{frame.Background=Brushes.Transparent;};
                button.Click+=delegate{
                    if(closed || SaveTask!=null)return;
                    foreach(var option in choices.Values)option.IsEnabled=false;
                    if(BusyChanged!=null)BusyChanged(true);
                    label.Text="正在保存…";
                    SaveTask=SaveAsync(id);
                };
                button.Content=frame;
                choices.Add(id,button);rows.Children.Add(button);
            }
            Content=Paint.Surface(rows,Paint.Color("#242424","#FFFFFF"),Paint.Border,11);
            Deactivated+=delegate{if(IsVisible)Close();};
            PreviewKeyDown+=delegate(object s,KeyEventArgs e){
                if(e.Key==Key.Escape){Close();e.Handled=true;}
                if(e.Key==Key.Up || e.Key==Key.Down){
                    focused=(focused+(e.Key==Key.Up?2:1))%3;
                    choices[ids[focused]].Focus();e.Handled=true;
                }
            };
        }
        async Task SaveAsync(string id)
        {
            try{
                string saved=null;
                TimeoutException timeout=null;
                try{
                    saved=(string)(await Settings.RequestAsync(id))["mode"];
                }catch(TimeoutException ex){timeout=ex;}
                if(timeout!=null){
                    // The write may already have committed before its reply was
                    // interrupted. Re-read once; never replay a timed-out write.
                    saved=(string)(await Settings.RequestAsync("status"))["mode"];
                    if(saved!=id)throw timeout;
                }
                if(saved!=id)throw new InvalidOperationException("未能核实所选档位。");
                if(!closed)Close();
                if(Selected!=null)Selected(saved);
            }catch(Exception ex){
                if(!closed)Close();
                if(!Dispatcher.HasShutdownStarted)
                    MessageBox.Show(ex.Message,"切换失败",MessageBoxButton.OK,MessageBoxImage.Warning);
            }finally{
                if(BusyChanged!=null)BusyChanged(false);
            }
        }
        internal void OpenAt(Rect target)
        {
            var display=Forms.Screen.FromPoint(new System.Drawing.Point((int)target.Left,(int)target.Top)).WorkingArea;
            var owner=new WindowInteropHelper(this).EnsureHandle();
            var dpi=HwndSource.FromHwnd(owner).CompositionTarget.TransformToDevice;
            double w=Math.Ceiling(153*dpi.M11), h=Math.Ceiling(109*dpi.M22),gap=Math.Max(4,Math.Round(4*dpi.M22));
            double left=Math.Max(display.Left,Math.Min(display.Right-w,target.Right-w));
            double top=target.Bottom+gap;
            if(target.Top-gap-h>=display.Top || top+h>display.Bottom)top=target.Top-gap-h;
            Desktop.SetPosition(this,new Rect(left,Math.Max(display.Top,top),w,h));
            Show();Activate();choices[ids[focused]].Focus();
        }
    }
}
