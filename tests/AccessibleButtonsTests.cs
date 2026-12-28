using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Rect = System.Windows.Rect;

namespace ParallelMode
{
    internal static class AccessibleButtonsTests
    {
        // Only this synthetic, never-shown window supplies an HWND to oleacc.
        sealed class Surface : Form
        {
            internal readonly Node Root = new Node(AccessibleRole.Client);
            [DllImport("oleacc.dll")]
            static extern IntPtr LresultFromObject(ref Guid iid, IntPtr wParam,
                [MarshalAs(UnmanagedType.IUnknown)] object accessible);

            protected override void WndProc(ref Message message)
            {
                if (message.Msg == 0x003D && unchecked((int)message.LParam.ToInt64()) == -4)
                {
                    Guid iid = typeof(Accessibility.IAccessible).GUID;
                    message.Result = LresultFromObject(ref iid, message.WParam, Root);
                    return;
                }
                base.WndProc(ref message);
            }
        }

        sealed class Node : AccessibleObject
        {
            readonly AccessibleRole role;
            readonly string label;
            readonly Rectangle bounds;
            internal Node[] Children = new Node[0];
            internal AccessibleStates Flags;
            internal int Names, Visits;
            internal Node(AccessibleRole role, string label = "", int x = 0, int y = 0, int w = 0, int h = 0)
            {
                this.role = role;
                this.label = label;
                bounds = new Rectangle(x, y, w, h);
            }
            public override AccessibleRole Role { get { Visits++; return role; } }
            public override Rectangle Bounds { get { return bounds; } }
            public override AccessibleStates State { get { return Flags; } }
            public override int GetChildCount() { return Children.Length; }
            public override AccessibleObject GetChild(int index) { return Children[index]; }
            public override string Name { get { Names++; return label; } }
            public override string Value { get { forbidden++; return ""; } }
            public override void DoDefaultAction() { forbidden++; }
            public override void Select(AccessibleSelection flags) { forbidden++; }
        }

        static readonly Rect Frame = new Rect(-720, 100, 720, 400);
        static int count, errors, forbidden;

        static Node Model(string name, int y = 424)
        {
            return new Node(AccessibleRole.ButtonMenu, name, -423, y, 232, 42);
        }

        static Node Action(string name, int y = 424)
        {
            return new Node(AccessibleRole.PushButton, name, -125, y, 42, 42);
        }

        static void Check(bool ok, string item)
        {
            count++;
            if (!ok) { errors++; Console.Error.WriteLine("FAIL " + item); }
        }

        static Rect Find(Surface surface, params Node[] nodes)
        {
            surface.Root.Children = nodes;
            int controls, models, actions;
            string reason;
            return AccessibleButtons.Locate(surface.Handle, Frame, out controls, out models, out actions, out reason);
        }

        [STAThread]
        static int Main()
        {
            using (var surface = new Surface())
            {
                int controls, models, actions;
                string reason;
                var doc = new Node(AccessibleRole.Document);
                surface.Root.Children = new[] { doc };
                var body = new Node(AccessibleRole.StaticText);
                var edit = new Node(AccessibleRole.Text);
                var unrelated = Model("unrelated", 300);
                doc.Children = new[] { body, edit, unrelated, Model("GPT-6.3 Astra Persistent"), Action("发送消息") };
                Rect found = AccessibleButtons.Locate(surface.Handle, Frame, out controls, out models, out actions, out reason);
                Check(found == new Rect(-423, 424, 232, 42), "bottom model button");
                Check(controls == 3 && models == 1 && actions == 1, "row counts");
                Check(surface.Root.Names + doc.Names + body.Names + edit.Names + unrelated.Names == 0,
                    "no names from documents, text or unpaired controls");
                Check(!reason.Contains("GPT") && !reason.Contains("发送"), "diagnostics contain counts only");

                var mic = new Node(AccessibleRole.PushButton, "听写", -179, 424, 42, 42);
                Check(Find(surface, Model(""), mic, Action("停止当前任务")) == found, "split model name");
                Check(Find(surface, Model("Open menu"), mic, Action("Queue message")) == found, "generic dropdown");
                Check(Find(surface, Model(""), Action("发送")).IsEmpty, "anonymous needs both actions");
                Check(Find(surface, Model("模型选择器"), mic) == found, "dictation without send");
                var send = Action("Send message", 290);
                send.Flags = AccessibleStates.Unavailable;
                var center = new Node(AccessibleRole.ComboBox, "Select model", -423, 290, 232, 42);
                Check(Find(surface, center, send) == new Rect(-423, 290, 232, 42), "disabled send in new chat");
                Check(Find(surface, center, send, Model("GPT-6.3"), mic).IsEmpty, "two composers");
                Check(Find(surface, center, mic).IsEmpty, "different rows");
                Check(Find(surface, Model("Persistent mode"), mic, Action("发送")).IsEmpty, "no settings");
                Check(Find(surface, Model("GPT-5.4", 110), Action("发送", 110)).IsEmpty, "skip header");

                foreach (AccessibleStates flag in new[] { AccessibleStates.Invisible,
                          AccessibleStates.Offscreen, AccessibleStates.Protected })
                {
                    var hidden = Model("GPT-6.3");
                    hidden.Flags = flag;
                    Check(Find(surface, hidden, mic).IsEmpty && hidden.Names == 0, "skip " + flag);
                }
                var head = new Node(AccessibleRole.StaticText);
                var list = new Node[700];
                for (int i = 0; i < list.Length - 2; i++) list[i] = new Node(AccessibleRole.StaticText);
                list[0] = head;
                list[list.Length - 2] = Model("GPT-6.3");
                list[list.Length - 1] = Action("Send");
                Check(Find(surface, list) == found && head.Visits == 0, "bounded tail-first scan");
                var loop = new Node(AccessibleRole.Grouping);
                loop.Children = new[] { loop };
                Check(Find(surface, loop).IsEmpty && loop.Visits <= 48, "depth limit");
                found = AccessibleButtons.Locate(IntPtr.Zero, Frame, out controls, out models, out actions, out reason);
                Check(found.IsEmpty && controls + models + actions == 0, "missing renderer");
                Check(forbidden == 0, "no value access or UI changes");
                try {
                    Check(AccessibleButtons.RoleFor("section")==AccessibleRole.Grouping,"custom container traversal");
                    Check(AccessibleButtons.RoleFor("textbox")==AccessibleRole.Text,"custom editable text exclusion");
                } catch(FormatException){Check(false,"custom container blocked the input row");}
            }
            Console.WriteLine("MSAA tests: {0} checked, {1} failures", count, errors);
            return errors == 0 ? 0 : 1;
        }
    }
}
