using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Accessibility;
using Rect = System.Windows.Rect;

namespace ParallelMode
{
    internal static class AccessibleButtons
    {
        [DllImport("oleacc.dll")]
        static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out object accessible);

        internal static AccessibleRole RoleFor(object value)
        {
            var html=value as string;
            if(html!=null) {
                switch(html.ToLowerInvariant()){
                    case "button":return AccessibleRole.PushButton;
                    case "combobox":return AccessibleRole.ComboBox;
                    case "textbox":case "textarea":case "input":case "contenteditable":
                        return AccessibleRole.Text;
                    case "link":case "a":return AccessibleRole.Link;
                    case "img":return AccessibleRole.Graphic;
                    default:return AccessibleRole.Grouping;
                }
            }
            return (AccessibleRole)Convert.ToInt32(value);
        }
        sealed class Candidate
        {
            internal IAccessible Parent;
            internal int Child;
            internal Rect Box;
        }

        sealed class Scan
        {
            readonly Rect frame;
            readonly Stopwatch timer = Stopwatch.StartNew();
            readonly List<Candidate> candidates = new List<Candidate>();
            readonly List<Rect> voice = new List<Rect>(), submit = new List<Rect>();
            readonly List<object> owned = new List<object>();
            internal int Nodes, Errors, Limited, Controls, Models;
            internal int Actions { get { return voice.Count + submit.Count; } }

            internal Scan(Rect frame) { this.frame = frame; }

            static bool IsButton(AccessibleRole role)
            {
                return role == AccessibleRole.PushButton || role == AccessibleRole.ButtonMenu ||
                    role == AccessibleRole.ButtonDropDown || role == AccessibleRole.ComboBox ||
                    role == AccessibleRole.SplitButton || role == AccessibleRole.ButtonDropDownGrid;
            }

            void Inspect(IAccessible parent, int child)
            {
                int x, y, w, h;
                parent.accLocation(out x, out y, out w, out h, child);
                if (h < 8 || h > 192 || w < h * 0.5 || w > h * 24 ||
                    y + h / 2.0 < frame.Top + frame.Height / 3) return;
                Rect box = new Rect(x, y, w, h);
                if (!frame.Contains(box)) return;
                var state = (AccessibleStates)Convert.ToInt32(parent.get_accState(child));
                if ((state & (AccessibleStates.Invisible | AccessibleStates.Offscreen | AccessibleStates.Protected)) != 0)
                    return;
                Controls++;
                if (w >= h * 1.5)
                {
                    candidates.Add(new Candidate { Parent = parent, Child = child, Box = box });
                    return;
                }
                string name = (parent.get_accName(child) ?? "").Trim();
                if (Anchor.Voice.IsMatch(name)) voice.Add(box);
                else if (Anchor.Submit.IsMatch(name)) submit.Add(box);
            }

            // Walk the tail of the client tree first. Simple children are
            // addressed by their ID on the parent, full objects by CHILDID_SELF.
            void Visit(IAccessible parent, int child, int depth)
            {
                if (depth > 48) { Limited++; return; }
                Nodes++;
                try
                {
                    var role = RoleFor(parent.get_accRole(child));
                    if (IsButton(role)) { Inspect(parent, child); return; }
                    if (child != 0 || role == AccessibleRole.Text || role == AccessibleRole.StaticText ||
                        role == AccessibleRole.Link || role == AccessibleRole.Graphic) return;

                    for (int index = parent.accChildCount; index > 0; index--)
                    {
                        if (Nodes >= 512 || timer.ElapsedMilliseconds >= 200) { Limited++; break; }
                        var next = parent.get_accChild(index) as IAccessible;
                        if (next == null) Visit(parent, index, depth + 1);
                        else
                        {
                            if (Marshal.IsComObject(next)) owned.Add(next);
                            Visit(next, 0, depth + 1);
                        }
                    }
                }
                catch (COMException) { Errors++; }
                catch (InvalidCastException) { Errors++; }
                catch (ArgumentException) { Errors++; }
                catch (FormatException) { Errors++; }
            }

            internal Rect Locate(IntPtr renderer)
            {
                if (renderer == IntPtr.Zero || frame.IsEmpty) return Rect.Empty;
                var iid = typeof(IAccessible).GUID;
                object client;
                int result = AccessibleObjectFromWindow(renderer, unchecked((uint)-4), ref iid, out client);
                if (client != null && Marshal.IsComObject(client)) owned.Add(client);
                if (result != 0 || !(client is IAccessible)) return Rect.Empty;
                Visit((IAccessible)client, 0, 0);
                var matches = new List<Rect>();
                var generic = new List<Rect>();
                foreach (var candidate in candidates)
                {
                    Rect box = candidate.Box;
                    Rect mic = Anchor.RightAction(box, voice);
                    Rect send = Anchor.RightAction(box, submit);
                    if (mic.IsEmpty && send.IsEmpty) continue;
                    string name = (candidate.Parent.get_accName(candidate.Child) ?? "").Trim();
                    var button = Anchor.FullButton(box, send.IsEmpty ? mic : send);
                    if (!frame.Contains(button)) continue;
                    if (Anchor.Model.IsMatch(name))
                    {
                        Models++;
                        if (!matches.Contains(button)) matches.Add(button);
                    }
                    else if (Anchor.Generic.IsMatch(name) && !mic.IsEmpty && !send.IsEmpty &&
                             mic.Left - box.Right <= Math.Max(box.Height, mic.Height) &&
                             mic.Right <= send.Left && send.Left - mic.Right <= Math.Max(mic.Height, send.Height) &&
                             !generic.Contains(button)) generic.Add(button);
                }
                if (matches.Count == 0) matches = generic;
                return matches.Count == 1 ? matches[0] : Rect.Empty;
            }

            internal void Release()
            {
                for (int i = owned.Count - 1; i >= 0; i--) Marshal.ReleaseComObject(owned[i]);
            }
        }

        internal static Rect Locate(IntPtr renderer, Rect frame, out int controls, out int models,
                                    out int actions, out string reason)
        {
            var scan = new Scan(frame);
            try { return scan.Locate(renderer); }
            catch (COMException) { scan.Errors++; return Rect.Empty; }
            catch (InvalidCastException) { scan.Errors++; return Rect.Empty; }
            catch (InvalidOperationException) { scan.Errors++; return Rect.Empty; }
            catch (ArgumentException) { scan.Errors++; return Rect.Empty; }
            catch (UnauthorizedAccessException) { scan.Errors++; return Rect.Empty; }
            finally
            {
                scan.Release();
                controls = scan.Controls;
                models = scan.Models;
                actions = scan.Actions;
                reason = String.Format("nodes {0}, errors {1}, limits {2}", scan.Nodes, scan.Errors, scan.Limited);
            }
        }
    }
}
