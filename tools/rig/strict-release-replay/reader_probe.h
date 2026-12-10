// Portable reader boundary for the WO143/208 main-dispatch replays.
#include "pipe_control_reader.h"
#include "reader_binding.h"
#include "wo218_rules.h"
#include "p6_render_rules.h"
#include <cstdlib>
#include <initializer_list>
namespace readerprobe {
using namespace kcdmp;
constexpr uint8_t kWo143=0x28,kWo163=0x2b,kAvatarEvent=0x17;

inline uint64_t watermark=0, life=1, observationConnection=1;
namespace wo173 {inline constexpr uint8_t kOpRealHit=18;}
namespace wo215 {inline uint64_t binding_watermark(){return watermark;}}
namespace wo216 {inline uint64_t lifecycle_observation_stamp(){return life*2-1;} inline uint64_t lifecycle_generation(){return 1;}}
namespace p4 {inline uint64_t life_edge_tick(){return life;}}
inline uint64_t observation_connection(){return observationConnection;}
@LIMIT@
inline kcdmp::pipecontrol::Frame read(uint8_t type, std::initializer_list<uint8_t> payload,
                                      uint64_t token, bool batch=false) {
    kcdmp::pipecontrol::Reader reader;
    std::vector<uint8_t> bytes;
    if(batch) bytes={1,0,1,type,static_cast<uint8_t>(payload.size()),0};
    bytes.insert(bytes.end(),payload);
    const uint8_t header[]{batch ? wo218rules::kBatch : type, static_cast<uint8_t>(bytes.size()), 0};
    watermark=token;
    auto stamp = [&](auto& frame) {
        auto& f=frame;
        @STAMP@
        frame.loadStamp = 1;
        frame.readerLife = life;
        frame.readerGeneration = 1;
    };
    auto control = [](const auto&) { return false; };
    kcdmp::pipecontrol::Frame frame;
    if (!reader.feed(header, sizeof header, control, stamp) ||
        !reader.feed(bytes.data(), bytes.size(), control, stamp) || !reader.pop(&frame))
        std::abort();
    if(batch) {
        uint16_t id=0;
        std::vector<wo218rules::Sub> subs;
        if(!wo218rules::parse_batch(frame.body.data(),frame.body.size(),&id,&subs) || subs.size()!=1)
            std::abort();
        auto sub=subs.front();
        std::vector<uint8_t> body(frame.body.begin()+sub.off,frame.body.begin()+sub.off+sub.len);
        frame.body.swap(body);
        frame.type=sub.type;
    }
    return frame;
}
inline uint64_t limit(const pipecontrol::Frame& incoming){
    uint64_t generation=0;
    @RENDER@
    return reader_binding_limit(incoming.type,incoming.body.at(0),renderStamp);
}
}
