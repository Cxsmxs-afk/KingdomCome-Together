"""Build the isolated C++ and C# peers using only an installed SDK."""
from pathlib import Path
import json
import os
import subprocess
import tempfile

here = Path(__file__).resolve().parent
sdk = Path(os.environ["DOTNET_ROOT"])
csc = next(sdk.glob("sdk/8.*/Roslyn/bincore/csc.dll"))
refs = next(sdk.glob("packs/Microsoft.NETCore.App.Ref/8.*/ref/net8.0"))
with tempfile.TemporaryDirectory() as tmp:
    out = Path(tmp)
    native = out/"endpoint"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-I",str(here.parents[3]/"native/KCDMP"),
                    str(here/"endpoint.cpp"),"-o",str(native)],check=True)
    runtime = {"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}
    (out/"agent.runtimeconfig.json").write_text(json.dumps(runtime))
    subprocess.run([sdk/"dotnet",csc,"-nologo","-nullable:enable","-out:agent.dll",
                    *["-r:"+str(r) for r in refs.glob("*.dll")],here/"Agent.cs"],cwd=out,check=True)
    subprocess.run([sdk/"dotnet",out/"agent.dll",native],cwd=out,timeout=15,check=True)
