// Test agent on an inherited local stream. There is no game-side transport registration.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

class AgentResult {
    static int Main(string[] args) {
        using var p = Process.Start(new ProcessStartInfo(args[0], "--agent-contract") {
            UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true
        })!;
        try {
            p.StandardInput.WriteLine("2");
            if (p.StandardOutput.ReadLine() != "2") return 1;
            ulong[] Call(int op, ulong request=0, ulong hold=0, ulong dispatch=0) {
                p.StandardInput.WriteLine(FormattableString.Invariant($"{op} {request} {hold} {dispatch}"));
                return p.StandardOutput.ReadLine()!.Split(' ').Select(s=>ulong.Parse(s,CultureInfo.InvariantCulture)).ToArray();
            }
            ulong next=800;
            for(int scenario=0; scenario<3; scenario++){
                ulong a=++next,b=++next,d=++next;
                var ha=Call(2,a); var hb=Call(2,b); var direct=Call(1,d);
                if(ha[0]!=0 || hb[0]!=0 || ha[1]!=a || hb[1]!=b || ha[2]==0 || hb[2]==ha[2] ||
                    ha[3]!=0 || hb[3]!=0 || direct[0]!=0 || direct[1]!=d || direct[3]>>63!=1)return 2;
                if(Call(4,a,hb[2])[0]==0)return 3;
                Call(3);
                if(scenario==1)Call(5);
                if(scenario==2)Call(6);
                if(Call(4,a,hb[2])[0]==0)return 4;
                var rb=Call(4,b,hb[2]); var ra=Call(4,a,ha[2]);
                if(rb[0]!=0 || ra[0]!=0 || rb[1]!=b || ra[1]!=a || (scenario==0 ? ra[3]>>63!=1 || ra[3]==rb[3] : ra[3]!=0) ||
                    (scenario==0 ? rb[3]>>63!=1 : rb[3]!=0) || Call(4,b,hb[2])[3]!=0)return 5;
                if(scenario==0){
                    foreach(var row in new[]{rb,ra,direct}){
                        if(Call(7,row[1],row[3],row[4])[0]!=0 || Call(7,row[1],row[3],row[4])[0]==0)return 6;
                    }
                }
            }
            Console.WriteLine("Test agent to native result paths: 3/3 overlapping scenarios");
            return 0;
        }finally{p.StandardInput.Close();if(!p.WaitForExit(3000))p.Kill();}
    }
}
