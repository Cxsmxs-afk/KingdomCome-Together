"""Replay standalone WO131 pose bookkeeping across native NPC acquisition."""
from pathlib import Path
import subprocess
import os
import tempfile

native=Path(__file__).resolve().parents[3]/"native/KCDMP"
src=(native/"wo210_kd.cpp").read_text()
drive=(native/"npc_drive.cpp").read_text()
def extract(start,end):
    pos=src.index(start)
    return src[pos:src.index(end,pos)]
code="""
#include <cstdint>
#include <unordered_map>
int body; void* current=&body;
uint64_t token=0,connection=1;
namespace engine {void* entity_by_id(uint32_t){return current;}}
namespace wo216 {uint64_t lifecycle_generation(){return 1;}}
namespace wo215 {uint64_t published_binding(uint32_t){return token;}}
namespace pipe {uint64_t observation_connection(){return connection;}}
namespace npcdrive {struct PhysicsStatus {bool present=true,living=true;};bool physics_status(void*,PhysicsStatus*){return true;}}
""" + extract("struct BuffPose", "bool find_seq_exact") + extract("bool buff_holds(", "void count_line(") + extract("void note_buff_pose(", "bool host_down(") + """
int main(){
    note_buff_pose(42,true);
    if(!buff_holds(42)) return 1;
    ++connection;
    if(buff_holds(42)) return 1;
    note_buff_pose(42,true);
    token=11;
    """ + ("clear_buff_pose(42);" if "wo210kd::clear_buff_pose(req.eid);" in drive else "") + """
    if(buff_holds(42))return 1;
    note_buff_pose(42,true);
    return buff_holds(42);
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe=Path(tmp)/"pose"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    raise SystemExit(subprocess.run([exe]).returncode)
