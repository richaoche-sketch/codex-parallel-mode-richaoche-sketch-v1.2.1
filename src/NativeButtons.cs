using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using WindowsAccessibility;

namespace ParallelMode
{
    // Windows' native accessibility API can expose Chromium buttons even when
    // .NET's older client returns an empty result. Only button roles are queried.
    internal static class NativeButtons
    {
        const int Bounds=30001,Type=30003,Id=30011,Offscreen=30022;
        const int Button=50000,ComboBox=50003,SplitButton=50031;
        internal static Rect Locate(IntPtr window, Rect frame, out int controls, out int models, out int actions, out string reason)
        {
            controls=models=actions=0;
            reason="native unavailable";
            var held=new List<object>();
            try {
                IUIAutomation uia=new CUIAutomation8();
                held.Add(uia);
                var root=uia.ElementFromHandle(window);held.Add(root);
                var a=uia.CreatePropertyCondition(Type,Button);held.Add(a);
                var b=uia.CreatePropertyCondition(Type,ComboBox);held.Add(b);
                var c=uia.CreatePropertyCondition(Type,SplitButton);held.Add(c);
                var ab=uia.CreateOrCondition(a,b);held.Add(ab);
                var rule=uia.CreateOrCondition(ab,c);held.Add(rule);
                var cache=uia.CreateCacheRequest();held.Add(cache);
                cache.AddProperty(Bounds);cache.AddProperty(Offscreen);cache.AddProperty(Id);
                var found=root.FindAllBuildCache(TreeScope.TreeScope_Descendants,rule,cache);
                if(found==null){reason="native 0";return Rect.Empty;}
                held.Add(found);
                int length=found.Length;
                reason="native "+length;
                var pills=new List<Anchor.Candidate>();
                var voice=new List<Rect>();var submit=new List<Rect>();
                for(int i=length-1;i>=0;i--){
                    var element=found.GetElement(i);held.Add(element);
                    var bb=element.CachedBoundingRectangle;
                    if(element.CachedIsOffscreen!=0 || bb.right<=bb.left || bb.bottom<=bb.top)continue;
                    var box=new Rect(bb.left,bb.top,bb.right-bb.left,bb.bottom-bb.top);
                    if(!frame.Contains(box) || box.Height<8 || box.Height>192 ||
                        box.Top+box.Height/2<frame.Top+frame.Height/3)continue;
                    controls++;
                    string id=element.CachedAutomationId??"";
                    if(box.Width>=box.Height*1.5){
                        if(box.Width<=box.Height*24)pills.Add(new Anchor.Candidate{Bounds=box,Id=id,Name=()=>element.CurrentName});
                        continue;
                    }
                    if(box.Width<box.Height*0.5)continue;
                    string name;
                    try{name=(element.CurrentName??"").Trim();}
                    catch(COMException){continue;}
                    if(Anchor.Voice.IsMatch(name)||Anchor.VoiceId.IsMatch(id))voice.Add(box);
                    else if(Anchor.Submit.IsMatch(name)||Anchor.SubmitId.IsMatch(id))submit.Add(box);
                }
                actions=voice.Count+submit.Count;
                return Anchor.Pick(frame,voice,submit,pills,out models);
            }
            catch(COMException ex){reason="native provider "+ex.ErrorCode;return Rect.Empty;}
            catch(InvalidCastException){reason="native unsupported";return Rect.Empty;}
            finally{
                for(int i=held.Count-1;i>=0;i--)if(held[i]!=null && Marshal.IsComObject(held[i]))Marshal.ReleaseComObject(held[i]);
            }
        }
    }
}
