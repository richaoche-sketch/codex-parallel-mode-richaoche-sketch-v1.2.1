using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Rect = System.Windows.Rect;

namespace ParallelMode
{
    internal static class Anchor
    {
        delegate bool ChildEnum(IntPtr child,IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent,ChildEnum callback,IntPtr data);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder buffer,int size);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);

        // Chromium may provide the accessible web surface on its render child.
        // A standard client-area query is enough to request the exposed tree.
        static List<IntPtr> Renderers(IntPtr owner)
        {
            var found=new List<IntPtr>();
            var text=new StringBuilder(128);
            EnumChildWindows(owner,delegate(IntPtr window,IntPtr unused) {
                if(IsWindowVisible(window) && GetClassName(window,text,text.Capacity)>0 &&
                    text.ToString().Equals("Chrome_RenderWidgetHostHWND",StringComparison.Ordinal))
                    found.Add(window);
                return true;
            },IntPtr.Zero);
            return found;
        }

        // Only request button geometry and IDs in bulk. Never request a document,
        // chat text, input value or a list of all the names in the window.
        static readonly Condition Controls = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));

        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        const string End = @"(?:$|\s*[,.:;(，。：；（\r\n])";
        const string Version = @"(?:(?:chat)?gpt[\s\-‐‑–]*\d|o\d+(?:$|[\s.-]))";
        const string Selector =
            @"(?:(?:(?:choose|select|switch|change|current|set)\s+)?model" +
            @"(?:\s+(?:selector|picker|menu|switcher|selection|dropdown|and reasoning(?: effort| level)?))?|" +
            @"(?:选择|切换|更改|当前|设置)?模型(?:选择器|选择|切换|菜单|[和与及]推理(?:强度|级别|等级)?)?)";
        internal static readonly Regex Model = new Regex(
            "^(?:" + Version + "|" + Selector + "(?:" + End + @"|\s+" + Version + "))", Options);
        internal static readonly Regex ModelId = new Regex(
            @"^(?:composer-)?model-(?:selector|switcher|picker|menu|dropdown|select)(?:-dropdown)?(?:-button)?$", Options);
        internal static readonly Regex Voice = new Regex(
            @"^(?:(?:start |stop |use )?(?:dictate|dictation|microphone|voice(?: mode| input| chat)?)|" +
            @"(?:开始|停止|使用)?(?:语音(?:输入|模式|聊天)?|听写|麦克风|录音))" + End, Options);
        internal static readonly Regex Submit = new Regex(
            @"^(?:(?:send|queue|submit)(?: (?:a |the |next )?(?:message|prompt|follow[- ]up(?: message)?))?|" +
            @"stop(?: generating| generation| streaming| responding| working| response)?|" +
            @"(?:发送|排队(?:发送)?|加入队列|提交)(?:消息|提示词?)?|停止(?:生成|回复|响应|(?:当前)?任务|运行)?)" + End, Options);
        internal static readonly Regex VoiceId = new Regex(
            @"^(?:composer-)?(?:speech|voice|dictation|microphone|dictate)(?:-button)?$", Options);
        internal static readonly Regex SubmitId = new Regex(
            @"^(?:composer-)?(?:send|submit|queue|stop)(?:-button)?$", Options);
        internal static readonly Regex Generic = new Regex(
            @"^(?:(?:open )?(?:button|menu|dropdown|options)|按钮|(?:打开)?(?:菜单|下拉菜单|选项))?$", Options);

        internal sealed class Candidate
        {
            internal Rect Bounds;
            internal string Id;
            internal Func<string> Name;
        }
        internal static Rect Pick(Rect frame,List<Rect> voice,List<Rect> submit,List<Candidate> pills,out int models)
        {
            models=0;
            var identified = new List<Rect>();
            var anonymous = new List<Rect>();
            foreach (var item in pills)
            {
                Rect box = item.Bounds;
                Rect mic = RightAction(box, voice);
                Rect send = RightAction(box, submit);
                if (mic.IsEmpty && send.IsEmpty) continue;
                string name;
                // Only this element expired between the geometry and label reads.
                // Keep scanning the row. Never treat an expired label as anonymous.
                try { name = (item.Name() ?? "").Trim(); }
                catch (ElementNotAvailableException) { continue; }
                catch (COMException) { continue; }
                Rect button = FullButton(box, send.IsEmpty ? mic : send);
                if (!frame.Contains(button)) continue;
                if (Model.IsMatch(name) || ModelId.IsMatch(item.Id ?? ""))
                {
                    if (!identified.Contains(button)) identified.Add(button);
                }
                // A split/anonymous label needs both distinct action buttons.
                else if (Generic.IsMatch(name) && !mic.IsEmpty && !send.IsEmpty &&
                         mic.Left - box.Right <= Math.Max(box.Height, mic.Height) &&
                         mic.Right <= send.Left && send.Left - mic.Right <= Math.Max(mic.Height, send.Height) &&
                         !anonymous.Contains(button)) anonymous.Add(button);
            }
            var matches = identified.Count == 0 ? anonymous : identified;
            // Duplicate accessibility roles may describe the same selector.
            // Two distinct anonymous rows are just as ambiguous as named rows.
            models=matches.Count>1 ? matches.Count : identified.Count;
            return matches.Count == 1 ? matches[0] : Rect.Empty;
        }

        static AutomationElementCollection Find(AutomationElement root)
        {
            var cache = new CacheRequest();
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.AutomationIdProperty);
            using (cache.Activate())
                return root.FindAll(TreeScope.Descendants, Controls);
        }

        internal static Rect RightAction(Rect model, List<Rect> icons)
        {
            foreach (Rect icon in icons)
            {
                double gap = icon.Left - model.Right;
                if (gap < 0 || gap > 3.5 * Math.Max(icon.Height, model.Height) ||
                    icon.Height < model.Height * 0.5 || icon.Height > model.Height * 2.5) continue;
                if (Math.Abs(icon.Top + icon.Height / 2 - model.Top - model.Height / 2) <= model.Height * 0.4)
                    return icon;
            }
            return Rect.Empty;
        }

        // Some providers report a button's text extent. Match its height to
        // the adjacent action and restore the pill's padding on both sides.
        internal static Rect FullButton(Rect model, Rect action)
        {
            if (action.Height <= model.Height * 1.5) return model;
            double padding = Math.Round((action.Height - model.Height) * 0.6);
            return new Rect(model.Left - padding, action.Top, model.Width + 2 * padding, action.Height);
        }

        internal static Rect Locate(IntPtr window)
        {
            int controls, models, actions;
            return Locate(window, out controls, out models, out actions);
        }

        // Results use screen pixels. Diagnostics carry counts only.
        internal static Rect Locate(IntPtr window, out int controls, out int models, out int actions)
        {
            string reason;
            return Locate(window,out controls,out models,out actions,out reason);
        }

        // A non-chat window can expose hundreds of unrelated buttons. Do not
        // repeat an unsuccessful managed tree scan on every compositor tick.
        // A changed window, frame or button count bypasses this negative cache.
        internal sealed class Fallback
        {
            IntPtr window;
            Rect frame;
            int controls,actions;
            readonly System.Diagnostics.Stopwatch since=new System.Diagnostics.Stopwatch();
            internal bool RecentlyMissed(IntPtr hwnd,Rect box,int count,int right)
            {
                return since.IsRunning && since.ElapsedMilliseconds<15000 && window==hwnd &&
                    frame==box && controls==count && actions==right;
            }
            internal void Miss(IntPtr hwnd,Rect box,int count,int right)
            {
                window=hwnd;frame=box;controls=count;actions=right;
                since.Restart();
            }
            internal void Found(){since.Reset();}
        }

        internal static Rect Locate(IntPtr window, out int controls, out int models, out int actions, out string reason,
            Fallback fallback=null)
        {
            controls = models = actions = 0;
            reason="unavailable";
            if (window == IntPtr.Zero) return Rect.Empty;
            try
            {
                // A continuously polled managed FindAll retains UIA nodes on
                // both sides of the automation boundary. NativeButtons releases
                // every cached element and condition in the same scan.
                var bounds=Desktop.Frame(window);
                if(bounds.IsEmpty)return Rect.Empty;
                var found=NativeButtons.Locate(window,bounds,out controls,out models,out actions,out reason);
                if(!found.IsEmpty || models>1){
                    if(fallback!=null)fallback.Found();
                    return found;
                }
                var children=Renderers(window);
                string explain;
                foreach(var child in children){
                    int c,m,a;
                    var match=NativeButtons.Locate(child,bounds,out c,out m,out a,out explain);
                    if(!match.IsEmpty || m>1){
                        if(fallback!=null)fallback.Found();
                        controls=c;models=m;actions=a;reason="child "+explain;
                        return match;
                    }
                }
                // Seeing unrelated controls does not rule out a composer that
                // only the older provider exposes.
                if(fallback!=null && fallback.RecentlyMissed(window,bounds,controls,actions))return Rect.Empty;
                int nativeControls=controls,nativeActions=actions;
                controls=models=actions=0;
                var root = AutomationElement.FromHandle(window);
                var frame = root.Current.BoundingRectangle;
                var voice = new List<Rect>();
                var submit = new List<Rect>();
                var pills = new List<Candidate>();
                var buttons=Find(root);
                reason=String.Format("surface {0}x{1}, candidates {2}",frame.Width,frame.Height,buttons.Count);
                if(buttons.Count==0) {
                    reason+=", renderers "+children.Count;
                    foreach(var child in children) {
                        var list=Find(AutomationElement.FromHandle(child));
                        reason+=", child "+list.Count;
                        if(list.Count>buttons.Count)buttons=list;
                        if(list.Count==0){
                            var legacy=AccessibleButtons.Locate(child,frame,out controls,out models,out actions,out explain);
                            reason+=", "+explain;
                            if(!legacy.IsEmpty || models>1){
                                if(fallback!=null)fallback.Found();
                                return legacy;
                            }
                        }
                    }
                }
                foreach (AutomationElement item in buttons)
                {
                    Rect box = item.Cached.BoundingRectangle;
                    if (item.Cached.IsOffscreen || !frame.Contains(box) || box.Height < 8 ||
                        box.Height > 192 || box.Top + box.Height / 2 < frame.Top + frame.Height / 3) continue;
                    controls++;
                    if (box.Width >= box.Height * 1.5)
                    {
                        if (box.Width <= 24 * box.Height) pills.Add(new Candidate{Bounds=box,Id=item.Cached.AutomationId,Name=()=>item.Current.Name});
                        continue;
                    }
                    if (box.Width < box.Height * 0.5) continue;
                    string name;
                    try { name = (item.Current.Name ?? "").Trim(); }
                    catch (ElementNotAvailableException) { continue; }
                    string id = item.Cached.AutomationId ?? "";
                    if (Voice.IsMatch(name) || VoiceId.IsMatch(id)) voice.Add(box);
                    else if (Submit.IsMatch(name) || SubmitId.IsMatch(id)) submit.Add(box);
                }
                actions = voice.Count + submit.Count;
                var selected=Pick(frame,voice,submit,pills,out models);
                if(fallback!=null){
                    if(!selected.IsEmpty || models>1)fallback.Found();
                    else fallback.Miss(window,bounds,nativeControls,nativeActions);
                }
                return selected;
            }
            catch (ElementNotAvailableException) { reason="unavailable";return Rect.Empty; }
            catch (COMException e) { reason="provider "+e.ErrorCode;return Rect.Empty; }
            catch (InvalidOperationException) { reason="invalid";return Rect.Empty; }
            catch (ArgumentException) { reason="argument";return Rect.Empty; }
            catch (UnauthorizedAccessException) { reason="not permitted";return Rect.Empty; }
            catch (TimeoutException) { reason="timeout";return Rect.Empty; }
        }
    }
}
