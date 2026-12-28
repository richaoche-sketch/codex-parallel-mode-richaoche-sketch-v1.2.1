using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace ParallelMode
{
    // Locate receives only this process's synthetic window handle.
    internal static class AnchorTests
    {
        static readonly Canvas controls = new Canvas();
        static readonly Window window = new Window {
            Title = "Synthetic composer", Content = controls,
            Width = 720, Height = 400, WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0.01
        };
        static int count, errors;

        static T Add<T>(T control, string name, double x, double y, double width, double height)
            where T : FrameworkElement
        {
            control.Width = width;
            control.Height = height;
            Canvas.SetLeft(control, x);
            Canvas.SetTop(control, y);
            AutomationProperties.SetName(control, name);
            controls.Children.Add(control);
            return control;
        }

        static Button Model(string name, double y = 324)
        {
            return Add(new Button(), name, 297, y, 232, 42);
        }

        static void Actions(double y = 324)
        {
            Add(new Button(), "听写", 541, y, 42, 42);
            Add(new Button(), "发送消息", 595, y, 42, 42);
        }

        static async Task Check(string description, FrameworkElement target)
        {
            window.UpdateLayout();
            var handle = new WindowInteropHelper(window).Handle;
            Rect expected = target == null ? Rect.Empty :
                new Rect(target.PointToScreen(new Point(0, 0)),
                         target.PointToScreen(new Point(target.ActualWidth, target.ActualHeight)));
            var actual = await Task.Run(() => Anchor.Locate(handle));
            count++;
            if (actual != expected)
            {
                Console.Error.WriteLine("FAIL {0}, expected {1}, got {2}", description, expected, actual);
                errors++;
            }
            controls.Children.Clear();
        }

        static async Task CheckCounts(string description, IntPtr handle, int controlsExpected,
                                      int modelsExpected, int actionsExpected)
        {
            window.UpdateLayout();
            int buttons = -1, models = -1, actions = -1;
            Rect found = await Task.Run(() => Anchor.Locate(handle, out buttons, out models, out actions));
            count++;
            if (buttons != controlsExpected || models != modelsExpected || actions != actionsExpected ||
                (handle == IntPtr.Zero && !found.IsEmpty))
            {
                Console.Error.WriteLine("FAIL {0}, got counts {1}/{2}/{3}", description, buttons, models, actions);
                errors++;
            }
            controls.Children.Clear();
        }

        static async Task Run()
        {
            // Electron can remove another control after UIA returned its box.
            // A vanished neighbour must not erase the surviving model selector.
            var surface=new Rect(0,0,700,400);
            var mic=new List<Rect>{new Rect(541,324,42,42)};
            var selected=new Rect(297,324,232,42);
            var stale=new Anchor.Candidate{Bounds=new Rect(352,324,130,42),
                Name=delegate{throw new ElementNotAvailableException();}};
            var kept=new Anchor.Candidate{Bounds=selected,Name=()=>"GPT-6.3 Astra"};
            var expiredNative=new Anchor.Candidate{Bounds=stale.Bounds,
                Name=delegate{throw new System.Runtime.InteropServices.COMException("expired UIA element",unchecked((int)0x80040201));}};
            count++;
            try{
                int modelCount;
                if(Anchor.Pick(surface,mic,new List<Rect>(),new List<Anchor.Candidate>{expiredNative,kept},out modelCount)!=selected)
                    throw new Exception("stale native neighbour removed a valid model selector");
            }catch(System.Runtime.InteropServices.COMException){
                errors++;Console.Error.WriteLine("FAIL a stale native neighbour invalidated the row");
            }
            foreach(var row in new[]{new[]{stale,kept},new[]{kept,stale},new[]{stale}}){
                count++;
                int modelCount;
                try{
                    var result=Anchor.Pick(surface,mic,new List<Rect>(),new List<Anchor.Candidate>(row),out modelCount);
                    if(result!=(row.Length==1?Rect.Empty:selected)){
                        errors++;Console.Error.WriteLine("FAIL stale candidate changed the surviving result");
                    }
                }catch(ElementNotAvailableException){
                    errors++;Console.Error.WriteLine("FAIL a stale button invalidated the full control scan");
                }
            }
            Actions();
            await Check("bottom model pill with Persistent", Model("GPT-6.3 Astra Persistent"));
            Add(new Button(), "Send message", 595, 190, 42, 42).IsEnabled = false;
            await Check("centered selector on an empty chat", Model("Select model", 190));

            Add(new CheckBox(), "Persistent mode", 500, 324, 44, 24);
            await Check("old settings switch is never an anchor", null);

            string[,] labels = {
                { "GPT‑5.4 mini · Thinking", "停止" },
                { "gpt 6.3 Astra　超高", "排队" },
                { "GPT-5.3-Codex", "Queue message" },
                { "o3-mini", "Start dictation" },
                { "Model selector", "Stop generating" },
                { "Switch model, currently GPT-5.4", "Send" },
                { "Choose model and reasoning effort", "Dictate" },
                { "模型", "发送" },
                { "选择模型和推理强度", "语音" },
                { "切换模型：GPT-5.4", "开始听写" },
                { "当前模型：GPT-5.4", "停止生成" },
                { "模型选择器", "加入队列" }
            };
            for (int i = 0; i < labels.GetLength(0); i++)
            {
                Add(new Button(), labels[i, 1], 543, 325, 40, 40);
                await Check("localized row " + i, Model(labels[i, 0]));
            }

            Actions();
            await Check("combo selector", Add(new ComboBox(), "Model", 309, 324, 220, 42));
            Actions();
            await Check("toggle menu", Add(new ToggleButton(), "GPT-5.4 高", 314, 324, 215, 42));
            var picker = Model("");
            AutomationProperties.SetAutomationId(picker, "model-switcher-dropdown-button");
            var submit = Add(new Button(), "", 595, 324, 42, 42);
            AutomationProperties.SetAutomationId(submit, "composer-submit-button");
            await Check("anonymous controls with explicit IDs", picker);

            Actions();
            Add(new TextBlock { Text = "GPT-6.3 Astra" }, "GPT-6.3 Astra", 311, 334, 160, 22);
            await Check("model text separate from anonymous button", Model(""));
            Actions();
            await Check("generic label with both right-side actions", Model("Open menu"));

            // The provider reports only the button's text extent on this row.
            var full = Add(new Border(), "", 300, 320, 220, 40);
            Add(new Button(), "GPT-5.4", 312, 330, 196, 20);
            Add(new Button(), "发送消息", 592, 320, 40, 40);
            await Check("text-sized button aligned to send icon", full);

            window.Left += 12;
            window.Top += 20;
            Actions();
            await Check("after window moved", Model("GPT-6.3 Astra"));

            Actions();
            Add(new TextBlock { Text = "GPT-6.3" }, "GPT-6.3", 297, 324, 232, 42);
            Add(new TextBox(), "Select model", 297, 324, 232, 42);
            await Check("never anchor to text or an edit", null);
            Actions();
            Model("Usage notes for GPT-6.3");
            await Check("unrelated button mentioning a model", null);
            Actions();
            Model("Persistent mode");
            await Check("Persistent label without model", null);
            Model("Select model");
            await Check("model setting without composer actions", null);
            Actions(16);
            Model("GPT-5.4", 16);
            await Check("header control", null);
            Actions();
            Model("GPT-5.4", 268);
            await Check("message row above composer", null);
            Add(new Button(), "发送消息", 239, 324, 42, 42);
            Model("GPT-5.4");
            await Check("action to the left", null);
            Add(new Button(), "发送消息", 650, 324, 42, 42);
            Add(new Button(), "GPT-5.4", 120, 324, 200, 42);
            await Check("action too far away", null);
            Actions();
            Model("GPT-5.4").Visibility = Visibility.Hidden;
            await Check("hidden selector", null);
            Actions();
            Model("GPT-5.4").Visibility = Visibility.Collapsed;
            await Check("one visible among duplicates", Model("GPT-6.3"));
            Actions(372);
            Model("GPT-5.4", 372);
            await Check("partly outside window", null);
            Add(new Button(), "发送消息", 595, 324, 42, 42);
            Model("");
            await Check("one action cannot identify an anonymous selector", null);
            Add(new Button(), "发送消息", 595, 324, 42, 42);
            Add(new Button(), "Send message", 541, 324, 42, 42);
            Model("Open menu");
            await Check("duplicate send labels are not evidence of a microphone", null);
            Actions(190);
            Model("GPT-5.4", 190);
            Actions();
            Model("GPT-6.3");
            await Check("ambiguous composers", null);
            await Check("closed composer", null);

            Add(new Button(), "排队发送消息", 595, 324, 42, 42);
            await Check("model value follows label", Model("模型 GPT-6.3 Astra"));
            Add(new Button(), "Queue follow-up", 595, 324, 42, 42);
            await Check("queue a follow-up", Model("Model GPT-5.4 High"));
            Add(new Button(), "停止当前任务", 595, 324, 42, 42);
            await Check("stop active task", Model("GPT‑5.4"));
            Actions();
            Add(new Button(), "Open menu", 210, 324, 240, 42);
            await Check("anonymous menu separated from microphone", null);
            Actions();
            Add(new Button(), "", 146, 324, 304, 42);
            await Check("explicit selector before anonymous menu", Add(new Button(), "Model", 450, 324, 79, 42));
            Actions();
            var repeated = Model("GPT-5.4");
            Model("Select model");
            await Check("two accessible roles at the same location", repeated);

            var handle = new WindowInteropHelper(window).Handle;
            await CheckCounts("null window", IntPtr.Zero, 0, 0, 0);
            Actions();
            Model("GPT-5.4");
            Add(new Button(), "Send", 595, 25, 42, 42);
            await CheckCounts("visible row diagnostics", handle, 3, 1, 2);
            Actions();
            Model("");
            await CheckCounts("anonymous row diagnostics", handle, 3, 0, 2);
            Actions(190);
            Model("",190);
            Actions();
            Model("Open menu");
            await CheckCounts("two anonymous composers must not keep a stale button",handle,6,2,4);
            Actions();
            Model("Model");
            Model("GPT-6.3");
            await CheckCounts("two roles in the same rectangle are one selector",handle,4,1,2);
        }

        [STAThread]
        static int Main()
        {
            window.ContentRendered += async delegate {
                try { await Run(); }
                catch (Exception ex) { errors++; Console.Error.WriteLine(ex); }
                finally { window.Close(); }
            };
            new Application().Run(window);
            Console.WriteLine("Anchor tests: {0} checked, {1} failures", count, errors);
            return count > 0 && errors == 0 ? 0 : 1;
        }
    }
}
