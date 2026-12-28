using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ParallelMode
{
    // A stateless read-only tool. Codex can pool modern stdio connections across
    // chats. No profile data, requests or results are retained between reads.
    internal static class Protocol
    {
        const string Modern="2026-07-28", VersionKey="io.modelcontextprotocol/protocolVersion";
        const string Tool="parallel_mode_status";

        static object Status(bool modern,CancellationToken stop)
        {
            var result=new Dictionary<string,object>();
            if(modern)result["resultType"]="complete";
            string text;
            try {
                var data=Settings.Request("status",stop);
                text=new JavaScriptSerializer().Serialize(
                    new {mode=data["mode"],limit=data["limit"],enabled=data["enabled"]});
            }catch(Exception) {
                result["isError"]=true;
                text="无法读取当前模式，请检查 Codex 全局指令和配置文件。";
            }
            result["content"]=new[]{new{type="text",text=text}};
            return result;
        }

        // Keep pipe backpressure off the reader so that it can observe EOF even
        // when a client has stopped draining stdout. The queue and final flush
        // are bounded. All writes, including catalog replies, use this one pipe.
        sealed class Replies : IDisposable
        {
            readonly BlockingCollection<string> messages=new BlockingCollection<string>(512);
            readonly Thread sender;
            volatile bool failed;
            internal Replies()
            {
                sender=new Thread(Send){IsBackground=true};
                sender.Start();
            }
            void Send()
            {
                try{
                    using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true}){
                        foreach(string reply in messages.GetConsumingEnumerable())output.WriteLine(reply);
                    }
                }catch(IOException){failed=true;}
            }
            internal void Write(string line)
            {
                if(failed || !messages.TryAdd(line,1000))throw new IOException("MCP output unavailable");
            }
            public void Dispose()
            {
                messages.CompleteAdding();
                // The OS closes a blocked pipe when the host process exits.
                if(sender.Join(1500))messages.Dispose();
            }
        }

        // Concurrent callers share just one in-flight profile read. Save only
        // request IDs, never a completed status, session or thread identifier.
        sealed class SharedReads : IDisposable
        {
            readonly List<object> ids=new List<object>();
            readonly Replies output;
            readonly CancellationTokenSource stop=new CancellationTokenSource();
            bool reading;
            internal SharedReads(Replies writer){output=writer;}
            internal void Enqueue(object id)
            {
                lock(ids){
                    while(ids.Count>=256)Monitor.Wait(ids);
                    ids.Add(id);
                    if(!reading){
                        reading=true;
                        ThreadPool.QueueUserWorkItem(Complete);
                    }
                }
            }
            void Complete(object unused)
            {
                for(;;){
                    object result=Status(true,stop.Token);
                    object[] group;
                    lock(ids){
                        group=ids.ToArray();
                        ids.Clear();
                        Monitor.PulseAll(ids);
                    }
                    try{
                        var json=new JavaScriptSerializer();
                        foreach(object id in group)
                            output.Write(json.Serialize(new{jsonrpc="2.0",id=id,result=result}));
                    }catch(IOException){ /* The peer stopped reading. */ }
                    lock(ids){
                        if(ids.Count!=0)continue;
                        reading=false;
                        Monitor.PulseAll(ids);
                        return;
                    }
                }
            }
            public void Dispose()
            {
                // A piped caller can close input before reading the reply. Allow
                // normal work to finish first; never abandon a slow Python child.
                lock(ids){
                    if(reading)stop.CancelAfter(1800);
                    while(reading)Monitor.Wait(ids);
                }
                stop.Dispose();
            }
        }

        internal static string Respond(string request){return Dispatch(request,null);}
        static string Dispatch(string request,SharedReads shared)
        {
            var json=new JavaScriptSerializer();
            object id=null;
            try {
                var message=json.Deserialize<Dictionary<string,object>>(request);
                if (!message.TryGetValue("id",out id)) return null;
                if (!(id is string || id is int || id is long || id is decimal || id==null))
                    {id=null;throw new ArgumentException("Invalid request id");}
                object raw;
                if(message.TryGetValue("jsonrpc",out raw) && (raw as string)!="2.0")
                    throw new ArgumentException("Invalid JSON-RPC version");
                var args=message.TryGetValue("params",out raw)?raw as Dictionary<string,object>:null;
                string method=message.TryGetValue("method",out raw)?raw as string:null;
                var meta=args!=null && args.TryGetValue("_meta",out raw)?raw as Dictionary<string,object>:null;
                string requested=null;
                if(meta!=null && meta.TryGetValue(VersionKey,out raw)){
                    requested=raw as string;
                    if(requested==null)throw new ArgumentException("Invalid protocol version");
                }
                if(requested!=null && requested!=Modern)
                    return json.Serialize(new {jsonrpc="2.0",id=id,error=new{code=-32022,message="Unsupported protocol version",
                        data=new{supported=new[]{Modern},requested=requested}}});
                bool modern=requested==Modern;
                var info=new{name="parallel-mode",version=Program.Version};
                object result;
                switch (method) {
                    case "server/discover":
                        result=new {resultType="complete",supportedVersions=new[]{Modern},
                            capabilities=new{tools=new object()},cacheScope="private",ttlMs=300000,
                            _meta=new Dictionary<string,object>{{"io.modelcontextprotocol/serverInfo",info}}};
                        break;
                    case "initialize":
                        // Retain the original session handshake for legacy clients.
                        var version=args!=null && args.ContainsKey("protocolVersion")?(string)args["protocolVersion"]:"2025-06-18";
                        result=new {protocolVersion=version,capabilities=new{tools=new{listChanged=false}},serverInfo=info};
                        break;
                    case "ping":result=modern?(object)new{resultType="complete"}:new object();break;
                    case "tools/list":
                        var tools=new[]{new {name=Tool,
                            description="读取本机 Codex 子代理并行模式和本机配置的名额上限。",
                            inputSchema=new{type="object",properties=new Dictionary<string,object>(),additionalProperties=false},
                            annotations=new{readOnlyHint=true,destructiveHint=false,openWorldHint=false}}};
                        result=modern?(object)new {resultType="complete",tools=tools,ttlMs=300000,cacheScope="private"}:
                            new{tools=tools};
                        break;
                    case "tools/call":
                        if(args==null ||!args.TryGetValue("name",out raw)|| (raw as string)!=Tool)
                            return json.Serialize(new {jsonrpc="2.0",id=id,error=new{code=-32602,message="Unknown tool"}});
                        if(args.TryGetValue("arguments",out raw) && raw!=null &&
                            (!(raw is Dictionary<string,object>) || ((Dictionary<string,object>)raw).Count!=0))
                            return json.Serialize(new {jsonrpc="2.0",id=id,error=new{code=-32602,message="No arguments expected"}});
                        if(modern && shared!=null){shared.Enqueue(id);return null;}
                        result=Status(modern,CancellationToken.None);
                        break;
                    default:
                        return json.Serialize(new {jsonrpc="2.0",id=id,error=new{code=-32601,message="Method not found"}});
                }
                return json.Serialize(new {jsonrpc="2.0",id=id,result=result});
            }catch(Exception){
                return json.Serialize(new {jsonrpc="2.0",id=id,error=new{code=-32600,message="Invalid request"}});
            }
        }

        internal static void Run()
        {
            using(var input = new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false)))
            using(var replies = new Replies())
            using(var shared = new SharedReads(replies)){
                string line;
                while((line=input.ReadLine())!=null){
                    string reply=Dispatch(line,shared);
                    if(reply!=null)replies.Write(reply);
                }
            }
        }
    }
}
