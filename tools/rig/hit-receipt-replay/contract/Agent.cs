// Standalone contract peer. Uses inherited anonymous pipes and has no access to a game.
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

class Agent {
    enum Tag : ulong { Hello=1, Direct, Pending, Poll, Apply, Ack, Held, Ticket, Taken }
    const ulong Version=1;
    static int checks;
    static void Check(bool ok,string name){
        if(!ok)throw new Exception(name);
        ++checks;
    }
    static ulong[] Exchange(Process dll,Tag tag,ulong link,ulong request=0,ulong key=0,ulong value=0,ulong version=Version){
        ulong[] words={(ulong)tag,version,link,request,key,value};
        byte[] frame=new byte[48];
        for(int i=0;i<6;i++)BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8*i),words[i]);
        dll.StandardInput.BaseStream.Write(frame);
        dll.StandardInput.BaseStream.Flush();
        dll.StandardOutput.BaseStream.ReadExactly(frame);
        for(int i=0;i<6;i++)words[i]=BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(8*i));
        return words;
    }
    static bool Is(ulong[] r,Tag tag,ulong link,ulong request)=>
        r[0]==(ulong)tag && r[1]==Version && r[2]==link && r[3]==request;
    static bool Ticket(ulong[] r,ulong link,ulong request)=>
        Is(r,Tag.Ticket,link,request) && r[4]==0 && (r[5] >> 63)==1;
    static bool Negotiate(Process p,bool optIn,ulong link){
        if(!optIn)return false;
        var r=Exchange(p,Tag.Hello,link);
        return Is(r,Tag.Ack,link,0) && r[4]==0 && r[5]==0;
    }
    static void Main(string[] args){
        foreach(bool capable in new[]{false,true}){
            var start=new ProcessStartInfo(args[0]){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true};
            if(capable)start.ArgumentList.Add("--test-capable");
            using var p=Process.Start(start)!;
            ulong link;
            do {link=BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));}while(link<=1);
            try {
                Check(!Negotiate(p,false,link),"agent opt-out");
                Check(Exchange(p,Tag.Direct,link,1)[0]==0,"unnegotiated");
                Check(Exchange(p,Tag.Hello,link,version:2)[0]==0,"unsupported version");
                Check(Negotiate(p,true,link)==capable,"explicit capability");
                if(!capable)continue;
                var h=Exchange(p,Tag.Pending,link,1);
                Check(Is(h,Tag.Held,link,1) && h[4]!=0 && h[5]==0 && !Ticket(h,link,1),"held without receipt");
                Check(Exchange(p,Tag.Apply,link,1,value:h[4])[0]==0,"hold cannot authorize");
                var d=Exchange(p,Tag.Direct,link,2);
                Check(Ticket(d,link,2) && !Ticket(d,link,1),"direct correlation");
                Check(Exchange(p,Tag.Apply,link,2,value:h[4])[0]==0,"numeric collision: hold supplied for direct ticket");
                Check(Exchange(p,Tag.Poll,link,2,h[4])[0]==0,"other request cannot poll");
                Check(Exchange(p,Tag.Poll,link,1,h[4]+1)[0]==0,"wrong hold");
                var completed=Exchange(p,Tag.Poll,link,1,h[4]);
                Check(Ticket(completed,link,1),"deferred correlation");
                Check(Exchange(p,Tag.Apply,link,2,value:d[5])[0]==0,"superseded direct");
                Check(Exchange(p,Tag.Apply,link-1,1,value:completed[5])[0]==0,"old connection");
                Check(Exchange(p,Tag.Apply,link,1,value:h[4])[0]==0,"hold after completion");
                Check(Is(Exchange(p,Tag.Apply,link,1,value:completed[5]),Tag.Taken,link,1),"deferred consumption");
                Check(Exchange(p,Tag.Apply,link,1,value:completed[5])[0]==0,"duplicate");
                Check(Exchange(p,Tag.Direct,link,2)[0]==0,"replayed request");
                var fresh=Exchange(p,Tag.Direct,link,3);
                Check(Ticket(fresh,link,3) && Is(Exchange(p,Tag.Apply,link,3,value:fresh[5]),Tag.Taken,link,3),"direct consumption");
            } finally {
                p.StandardInput.Close();
                if(!p.WaitForExit(3000)){p.Kill();throw new Exception("endpoint teardown");}
                if(p.ExitCode!=0)throw new Exception("endpoint exit");
            }
        }
        Console.WriteLine($"Local receipt contract: {checks}/{checks}");
    }
}
