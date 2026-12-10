"""Run the WO202 delayed managed branch with deterministic local pipe replies."""
from pathlib import Path
import json
import os
import subprocess
import tempfile

root = Path(__file__).resolve().parents[3]
source = (root/"dotnet/KcdMp.Client/GameBridge.Wo202Death.cs").read_text()
method = source.split("    private async Task Wo202DeathFallAsync",1)[1].split("\n}",1)[0]
host = Path(os.environ["DOTNET_ROOT"])
csc = next(host.glob("sdk/8.*/Roslyn/bincore/csc.dll"))
ref = next(host.glob("packs/Microsoft.NETCore.App.Ref/8.*/ref/net8.0"))
code = """
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KcdMp.Wire;
namespace KcdMp.Wire {static class Protocol {public const byte Wo195OpCheck=57,Wo210FinishDone=0,Wo210FinishAlready=1;}}
class Rig {
long _w202DeathChecks,_w202DeathLying,_w202DeathFalls,_w202DeathFallFailed;
int lua,finish;bool enabled=true;byte? result;
static class Wo195Rules {public const int RagdollSettleMs=0;public static bool Upright(byte d,byte p)=>true;}
static class Wo202Rules {public static int[] DeathFallChecksMs=>new[]{0};}
class Pipe {public Task<(bool Ok, byte[] Payload)?> Wo163Async(byte op,byte[] args)=>
    Task.FromResult<(bool,byte[])?>( (true,new byte[]{1,0,1,0}) );}
Pipe _combat=new();
bool W210(string s)=>enabled;
Task<(byte Result,bool DeadState)?> Wo210FinishBodyAsync(string s){
    finish++;return Task.FromResult<(byte,bool)?>(result.HasValue?(result.Value,true):null);}
static string Wo210FinishHow((byte,bool)? f,bool u)=> "test";
Task Wo210DeathCheckAsync(string s,string h)=>Task.CompletedTask;
string EscapeLua(string s)=>s;
Task ExecLuaAsync(string s){lua++;return Task.CompletedTask;}
private async Task Wo202DeathFallAsync""" + method + """
public static async Task<int> Main(){
    int count=0;
    foreach(byte? r in new byte?[]{null,0,1,2,3,4,5,6,255}){
        var x=new Rig{result=r};await x.Wo202DeathFallAsync("npc","test");
        if(x.lua!=0 || x.finish!=1)return 1;
        count++;
    }
    var off=new Rig{enabled=false};await off.Wo202DeathFallAsync("npc","test");
    if(off.lua!=0 || off.finish!=0)return 1;
    Console.WriteLine($"Managed fallback: {count+1}/{count+1} passed");return 0;
}}
"""
with tempfile.TemporaryDirectory() as tmp:
    d=Path(tmp)
    (d/"rig.cs").write_text(code)
    (d/"rig.runtimeconfig.json").write_text(json.dumps({"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}))
    subprocess.run([str(host/"dotnet"),str(csc),"-nologo","-nullable:enable","-out:rig.dll",
                    *["-r:"+str(x) for x in ref.glob("*.dll")],"rig.cs"],cwd=d,check=True)
    subprocess.run([str(host/"dotnet"),"rig.dll"],cwd=d,check=True)
