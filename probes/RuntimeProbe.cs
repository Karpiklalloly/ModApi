#:package LuaCSharp@0.5.8
#:package MoonSharp@2.0.0
#:package NLua@1.7.9
#:package Jint@4.18.2
#:package Microsoft.ClearScript.V8@7.5.1.1
#:package Microsoft.ClearScript.V8.Native.linux-x64@7.5.1.1
using System.Diagnostics;
using Lua;
using MoonSharp.Interpreter;
using Microsoft.ClearScript.V8;

const string lua = "function tick(n) for i=0,n-1 do put(i,get(i)-1) end end";
const string js = "function tick(n){for(let i=0;i<n;i++) put(i,get(i)-1)}";
var data = new double[10000];
Func<int,double> get = i => data[i];
Action<int,double> put = (i,x) => data[i]=x;
void Run(string name, Action<int> tick)
{
    foreach(var n in new[]{1000,10000})
    {
        Array.Fill(data,100d);
        var times = new double[21];
        var bytes = new long[21];
        for(int i=-10;i<times.Length;i++)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            var t = Stopwatch.GetTimestamp();
            tick(n);
            if(i<0) continue;
            times[i]=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            bytes[i]=GC.GetAllocatedBytesForCurrentThread()-start;
        }
        for(int i=0;i<data.Length;i++) if(data[i]!=(i<n?69:100)) throw new Exception(name);
        Console.WriteLine($"{name} {n}: {times.Order().ElementAt(10):F4} ms {bytes.Order().ElementAt(10)} B");
    }
}
Run("C#",n=>{for(int i=0;i<n;i++)data[i]--;});
var l=LuaState.Create();
l.Environment["get"]=new LuaFunction((c,_)=>new(c.Return(get(c.GetArgument<int>(0)))));
l.Environment["put"]=new LuaFunction((c,_)=>{put(c.GetArgument<int>(0),c.GetArgument<double>(1));return new(c.Return());});
await l.DoStringAsync(lua);
var f=l.Environment["tick"].Read<LuaFunction>();
Run("LuaCSharp",n=>{var r=l.CallAsync(f,[n]);if(!r.IsCompleted)throw new Exception("async");r.GetAwaiter().GetResult();});
var m=new Script();
m.Globals["get"]=DynValue.NewCallback((_,a)=>DynValue.NewNumber(get((int)a[0].Number)));
m.Globals["put"]=DynValue.NewCallback((_,a)=>{put((int)a[0].Number,a[1].Number);return DynValue.Void;});
m.DoString(lua);
var mf=m.Globals.Get("tick");
Run("MoonSharp",n=>m.Call(mf,DynValue.NewNumber(n)));
using(var nl=new NLua.Lua()){
    nl.RegisterFunction("get",get.Target,get.Method);
    nl.RegisterFunction("put",put.Target,put.Method);
    nl.DoString(lua);
    using var nf=nl.GetFunction("tick");
    Run("NLua",n=>nf.Call(n));
}
using(var j=new Jint.Engine()){
    j.SetValue("get",get).SetValue("put",put).Execute(js);
    var jf=j.GetValue("tick");
    Run("Jint",n=>j.Invoke(jf,n));
}
using(var v=new V8ScriptEngine()){
    v.AddHostObject("get",get);v.AddHostObject("put",put);v.Execute(js);
    Run("V8",n=>v.Script.tick(n));
}
