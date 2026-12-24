"""从框架的正式源文件打出两个可离线安装的 Unity 包，不维护 Unity 专用源码副本。"""
import gzip
import io
import json
from pathlib import Path
import sys
import tarfile
import uuid
import xml.etree.ElementTree as ET

UNITY = Path(__file__).resolve().parent
ROOT = UNITY.parent
VERSION = ET.parse(ROOT / "Directory.Build.props").findtext("./PropertyGroup/Version")
GUIDS = json.loads((UNITY / "guids.json").read_text(encoding="utf-8"))
BASE = "com.yurisync.unity"
STEAM = "com.yurisync.steam"


def metadata(package, name, key, folder=False):
    # 已经挂到场景和预制体上的脚本保留原 GUID。新增资源使用包内路径生成稳定标识。
    guid = GUIDS.get(key) or uuid.uuid5(uuid.NAMESPACE_URL, package + "/" + name).hex
    result = "fileFormatVersion: 2\nguid: " + guid + "\n"
    if folder:
        return result + "folderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n"
    if name.endswith(".cs"):
        return result + ("MonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n"
                         "  defaultReferences: []\n  executionOrder: 0\n  icon: {instanceID: 0}\n")
    importer = "AssemblyDefinitionImporter" if name.endswith(".asmdef") else (
        "PackageManifestImporter" if name == "package.json" else "TextScriptImporter")
    return result + importer + ":\n  externalObjects: {}\n"


def entries(package):
    steam = package == STEAM
    manifest = dict(name=package, version=VERSION, unity="2022.3", license="MIT",
                    displayName="YuriSync Steam" if steam else "YuriSync Unity",
                    description="Steam 大厅、房主会话与消息传输" if steam else "房间会话、对象复制、快照和实时消息",
                    dependencies={BASE: VERSION} if steam else {"com.unity.nuget.newtonsoft-json": "3.2.1"})
    files = {}

    def include(name, key, text):
        if name in files:
            raise ValueError("重名资源 " + name)
        files[name] = text
        files[name + ".meta"] = metadata(package, name, key)

    include("package.json", "", json.dumps(manifest, indent=2, ensure_ascii=False) + "\n")
    include("LICENSE.md", "", (ROOT / "LICENSE").read_text(encoding="utf-8"))
    files["Runtime.meta"] = metadata(package, "Runtime", "", True)
    for group in (["Steam"] if steam else ["Runtime", "Objects"]):
        prefix = "Runtime/" + ("Session" if group == "Runtime" else group)
        files[prefix + ".meta"] = metadata(package, prefix, group, True)
        for source in sorted((UNITY / group).iterdir()):
            if source.suffix in (".cs", ".asmdef"):
                include(prefix + "/" + source.name, group + "/" + source.name, source.read_text(encoding="utf-8-sig"))
    if not steam:
        for key in GUIDS:
            if key.startswith(("src/", "Unity/")):
                source = ROOT / key
                include("Runtime/Session/" + source.name, key, source.read_text(encoding="utf-8-sig"))
    return files


def pack(target):
    target.mkdir(parents=True, exist_ok=True)
    used = set()
    for package in (BASE, STEAM):
        content = io.BytesIO()
        with gzip.GzipFile(fileobj=content, mode="wb", mtime=0) as stream:
            with tarfile.open(mode="w", fileobj=stream, format=tarfile.USTAR_FORMAT) as archive:
                for name, text in sorted(entries(package).items()):
                    if name.endswith(".meta"):
                        guid = text.splitlines()[1]
                        if guid in used:
                            raise ValueError("重复 GUID " + name)
                        used.add(guid)
                    data = text.encode("utf-8")
                    entry = tarfile.TarInfo("package/" + name)
                    entry.size = len(data)
                    archive.addfile(entry, io.BytesIO(data))
        path = target / (package + "-" + VERSION + ".tgz")
        path.write_bytes(content.getvalue())
        print(path)


def verify(target):
    for package in (BASE, STEAM):
        path = target / (package + "-" + VERSION + ".tgz")
        expected = {"package/" + name: text.encode("utf-8") for name, text in entries(package).items()}
        with tarfile.open(path, "r:gz") as archive:
            if sorted(archive.getnames()) != sorted(expected):
                raise ValueError("包内文件清单不匹配 " + path.name)
            for name, data in expected.items():
                if archive.extractfile(name).read() != data:
                    raise ValueError("包内文件与源码不匹配 " + name)
        print("已核对", path.name)


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "--check":
        verify(Path(sys.argv[2]))
    elif len(sys.argv) == 2 and sys.argv[1] != "--check":
        pack(Path(sys.argv[1]))
    else:
        sys.exit("用法：python Unity/pack.py [--check] 包目录")
