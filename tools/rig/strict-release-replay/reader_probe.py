"""Compile the native first-byte and dispatch witness expressions into the replay."""
from pathlib import Path

def header(native):
    server = (native / "pipe_server.cpp").read_text()
    def section(start, end):
        pos = server.index(start)
        return server[pos:server.index(end,pos)]
    template = Path(__file__).with_suffix(".h").read_text()
    return (template.replace("@STAMP@", section("if (f.type == kAvatarEvent", "if (f.type == kNpcSamples"))
            .replace("@LIMIT@", section("uint64_t reader_binding_limit(", "// One generic request"))
            .replace("@RENDER@", section("const p6render::Stamp renderStamp{", "if (type == wo218rules::kBatch)")))
