"""Offline reader/FIFO and registered WO211 status arm; only platform calls are doubled."""
import os
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[3]
native = root / "native/KCDMP"
source = (native / "wo211.cpp").read_text()
start = source.index("    if (opc == kOpStatus)", source.index("uint8_t op("))
arm = source[start:source.index("    if (opc == kOpOverflowReseat)", start)]
fixture = r'''
#include "pipe_control_reader.h"
#include "receipt_discovery.h"
#include "reader_binding.h"
#include <algorithm>
#include <cstdio>
using namespace kcdmp;
namespace wo163 {enum {kROk=0,kRBadRequest=1};}
constexpr int kOpStatus=144;
bool enabled;
uint64_t live=7,now=20;
uint64_t GetTickCount64(){return now;}
namespace kcdmp::pipe {uint64_t observation_connection(){return live;}}
int GetEnvironmentVariableA(const char*,char* value,size_t){value[0]=enabled?'1':'0';return 1;}
int status(char* out,size_t n){return std::snprintf(out,n,"w211 bits=0");}
int op(uint8_t opc,const uint8_t* body,size_t len,uint8_t* out,size_t cap,size_t* outLen){
    *outLen=0;
    STATUS_ARM
    return 99;
}
int main(int argc,char** argv){
    enabled=argc==2;
    readerbinding::Scope scope(0,{live,1,1});
    for(int mode=0;mode<4;++mode){
        std::vector<uint8_t> body{144};
        if(mode){
            for(auto b:receiptdiscovery::query)body.push_back(b);
            for(int i=0;i<16;++i)body.push_back(i+8);
            if(mode==2)body.pop_back();
            if(mode==3)body[5]=9;
        }
        std::vector<uint8_t> wire{0x2B,uint8_t(body.size()),0};
        wire.insert(wire.end(),body.begin(),body.end());
        pipecontrol::Reader reader;
        if(!reader.feed(wire.data(),wire.size(),[](auto&){return false;}))return 1;
        pipecontrol::Frame f;
        if(!reader.pop(&f) || f.body!=body)return 2;
        uint8_t out[100]{};size_t used=0;
        int rc=op(f.body[0],f.body.data(),f.body.size(),out,sizeof out,&used);
        if(enabled && mode>=2){if(rc!=1 || used)return 3;continue;}
        if(rc)return 4;
        if(enabled && mode==1){
            if(used!=21 || std::memcmp(out,"RCP!\2",5) || std::memcmp(out+5,body.data()+6,16))return 5;
        }else{
            const char* expected=enabled?"w211 receipt_offer=2 w211 bits=0":"w211 bits=0";
            if(used!=std::strlen(expected) || std::memcmp(out,expected,used))return 6;
        }
    }
    if(enabled){
        uint8_t body[22]={144,'R','C','P','?',2}, out[50]{};
        size_t used=0;
        auto ask=[&](char action){
            body[4]=action;
            std::vector<uint8_t> wire{0x2B,sizeof body,0};
            wire.insert(wire.end(),body,body+sizeof body);
            pipecontrol::Reader reader;
            pipecontrol::Frame frame;
            if(!reader.feed(wire.data(),wire.size(),[](auto&){return false;}) || !reader.pop(&frame))return 99;
            return op(frame.body[0],frame.body.data(),frame.body.size(),out,sizeof out,&used);
        };
        if(ask('C')==0)return 7;
        if(ask('?')!=0)return 8;
        ++body[6];if(ask('C')==0)return 9;--body[6];
        if(ask('C')!=0 || used!=21 || std::memcmp(out,"RCPA\2",5))return 10;
        if(ask('C')==0)return 11;
        if(ask('?')==0)return 12;
        ++live;
        if(ask('C')==0 || ask('?')==0)return 13;
        readerbinding::Scope replacement(0,{live,1,1});
        if(ask('C')==0 || ask('?')!=0)return 14;
        now+=5000;
        if(ask('C')==0 || ask('?')!=0 || ask('C')!=0)return 15;
    }
}
'''
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "probe"
    subprocess.run([os.getenv("CXX", "c++"), "-std=c++17", "-DKCDMP_TEST_BOUND_RECEIPT_APPLY",
                    "-I", str(native), "-x", "c++", "-", "-o", str(exe)],
                   input=fixture.replace("STATUS_ARM", arm), text=True, check=True)
    for args in ([], ["opt-in"]):
        subprocess.run([exe, *args], check=True)
print("WO211 reader and stream-consent controls passed")
