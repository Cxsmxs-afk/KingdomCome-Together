// Standalone stdio fixture. None of these message tags are KCDMP opcodes.
#include "wo173_direct_receipt.h"
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string_view>

using namespace kcdmp::wo173::directreceipt;
using Words = std::array<uint64_t, 6>;
enum Tag : uint64_t { Hello=1, Direct, Pending, Poll, Apply, Ack, Held, Ticket, Taken };

constexpr uint64_t ReceiptTag = uint64_t{1} << 63;

struct Endpoint {
    bool enabled, negotiated=false;
    uint64_t session=0, last=0, pending=0, owner=0, hold=0;
    int body{};
    Slot slot;
    Subject target{};
    explicit Endpoint(bool on) : enabled(on) {
        target.load=target.lifecycle=target.lifeRevision=target.connection=1;
        target.binding=target.wuid=target.eid=1;
        target.entity=&body;
    }
    Words handle(const Words& m) {
        auto [tag,version,link,request,key,value]=m;
        if(!enabled || version!=1 || !link)return {};
        if(tag==Hello && !negotiated && !request && !key && !value){
            negotiated=true; session=link;
            return {Ack,1,link,0,0,0};
        }
        if(!negotiated || link!=session || !request)return {};
        if(tag==Direct || tag==Pending){
            if(request<=last || key || value || (tag==Pending && pending))return {};
            last=request;
            if(tag==Pending){
                if(hold==UINT32_MAX)return {};
                pending=request;
                return {Held,1,session,request,++hold,0};
            }
        }else if(tag==Poll){
            if(request!=pending || !hold || key!=hold || value)return {};
            pending=0;
        }else if(tag==Apply){
            if(request!=owner || key || !(value & ReceiptTag) || !slot.take(value ^ ReceiptTag,100,target))return {};
            return {Taken,1,session,request,0,value};
        }else return {};
        // This fixture supplies a successful contact. The engine adapter and its negative
        // cases are exercised by the adjacent hit-receipt replay.
        if(slot.id==ReceiptTag-1 || !slot.issue(target,target,target.entity,target.wuid,100))return {};
        owner=request;
        return {Ticket,1,session,request,0,ReceiptTag | slot.id};
    }
};

int main(int argc,char** argv){
    Endpoint dll(argc==2 && std::string_view(argv[1])=="--test-capable");
    std::array<unsigned char,48> bytes{};
    while(std::fread(bytes.data(),1,bytes.size(),stdin)==bytes.size()){
        Words message{};
        for(size_t i=0;i<bytes.size();++i)message[i/8]|=uint64_t(bytes[i])<<(8*(i%8));
        auto response=dll.handle(message);
        for(size_t i=0;i<bytes.size();++i)bytes[i]=static_cast<unsigned char>(response[i/8]>>(8*(i%8)));
        if(std::fwrite(bytes.data(),1,bytes.size(),stdout)!=bytes.size() || std::fflush(stdout))return 1;
    }
}
