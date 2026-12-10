"""Run the actual -NoInstall entry in a temporary source tree. Set PWSH to select the shell."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[1]
LUA = "Scripts/Startup/kdcmp.lua"
ENTRIES = (LUA, "Libs/Tables/item/clothing_preset__kdcmp.xml",
           "Libs/Tables/rpg/buff__kcdmp.xml", "Libs/Tables/rpg/soul__kcdmp.xml",
           *(f"Libs/UI/Textures/Icons/SkillChecks/kct_{icon}_icon.dds" for icon in ("vote", "hover", "pick")))


class ModPackerTest(unittest.TestCase):
    def test_archive_and_bom_gate(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            script = root / "tools/Build-And-Install-Mod.ps1"
            script.parent.mkdir()
            shutil.copyfile(ROOT / "tools" / script.name, script)
            data = root / "kdcmp/Data"
            for entry in ENTRIES:
                dest = data / entry
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(ROOT / "kdcmp/Data" / entry, dest)
            pak = data / "kdcmp.pak"
            game = root / "unused-game"
            def pack():
                return subprocess.run([os.environ.get("PWSH", "pwsh"), "-NoProfile", "-File", str(script),
                                       "-NoInstall", "-GameDir", str(game)], capture_output=True, check=False)

            for prefix in (None, b"", b"\xef", b"\xef\xbb", b"\xef\xbb\x00"):
                with self.subTest(prefix=prefix):
                    if prefix is not None:
                        (data / LUA).write_bytes(prefix)
                    result = pack()
                    self.assertEqual(result.returncode, 0, result.stderr)
                    with zipfile.ZipFile(pak) as archive:
                        self.assertCountEqual(archive.namelist(), ENTRIES)
                        for info in archive.infolist():
                            self.assertEqual(info.compress_type, zipfile.ZIP_STORED)
                            self.assertEqual(archive.read(info), (data / info.filename).read_bytes())
            previous = pak.read_bytes()
            (data / LUA).write_bytes(b"\xef\xbb\xbfprint(1)")
            result = pack()
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(b"starts with a UTF-8 BOM", result.stdout)
            self.assertEqual(pak.read_bytes(), previous)
            self.assertFalse(game.exists())


if __name__ == "__main__":
    unittest.main()
