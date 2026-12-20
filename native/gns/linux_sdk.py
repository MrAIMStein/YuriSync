"""在 Windows 本地组装 Linux x64 编译目录。只解包头文件、启动文件和链接库。"""
import hashlib
import io
import json
import os
from pathlib import Path
import posixpath
import shutil
import subprocess
import tarfile


def fetch(cache, name, urls, digest, offline):
    path = cache / name
    if not path.exists() and not offline:
        part = path.with_suffix(path.suffix + ".part")
        for url in urls:
            result = subprocess.run(["curl", "-fsSL", "--proto", "=https", "--retry", "1",
                                     "--max-time", "180", url, "-o", part])
            if not result.returncode and hashlib.sha256(part.read_bytes()).hexdigest() == digest:
                part.replace(path)
                break
    if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
        raise ValueError(f"缺少或校验失败 {path}")
    return path


def unpack_deb(path, root, links):
    import zstandard
    # 使用 Windows 自带的 tar 读取 ar 成员，避免在宿主机安装任何 Linux 软件包。
    data = subprocess.check_output(["tar", "-xOf", path, "data.tar.zst"])
    with zstandard.ZstdDecompressor().stream_reader(io.BytesIO(data)) as stream, \
            tarfile.open(fileobj=stream, mode="r|") as archive:
        for entry in archive:
            name = entry.name.removeprefix("./")
            if not name.startswith(("usr/include/", "usr/lib/x86_64-linux-gnu/",
                                    "usr/lib/gcc/x86_64-linux-gnu/11/", "lib/x86_64-linux-gnu/", "lib64/")):
                continue
            if ".." in name.split("/") or "\\" in name or ":" in name:
                raise ValueError(name)
            target = root / name
            if entry.isfile() or entry.islnk():
                target.parent.mkdir(parents=True, exist_ok=True)
                if entry.islnk():
                    links[name] = entry.linkname.removeprefix("./")
                else:
                    with target.open("wb") as output:
                        shutil.copyfileobj(archive.extractfile(entry), output)
            elif entry.issym():
                links[name] = posixpath.normpath(posixpath.join("/", posixpath.dirname(name),
                                                               entry.linkname)).lstrip("/")


def toolchain(work, cache, llvm, offline):
    root = work / "sysroot"
    packages = json.loads(Path(__file__).with_name("jammy-amd64.json").read_text())
    links = {}
    for name, (file, digest) in packages.items():
        urls = ["https://" + domain + "/ubuntu/" + file for domain in
                ("archive.ubuntu.com", "mirrors.aliyun.com")]
        unpack_deb(fetch(cache, name + ".deb", urls, digest, offline), root, links)
    for name, source in links.items():
        while source in links:
            source = links[source]
        if (root / source).is_file() and not (root / name).exists():
            (root / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(root / source, root / name)

    os.environ["PATH"] = str(llvm) + os.pathsep + os.environ["PATH"]
    tc = work / "linux-x64.cmake"
    tc.write_text(f'''set(CMAKE_SYSTEM_NAME Linux)
set(CMAKE_SYSTEM_PROCESSOR x86_64)
set(CMAKE_SYSROOT "{root.as_posix()}")
set(CMAKE_C_COMPILER "{llvm.as_posix()}/clang.exe")
set(CMAKE_CXX_COMPILER "{llvm.as_posix()}/clang++.exe")
set(CMAKE_C_COMPILER_TARGET x86_64-linux-gnu)
set(CMAKE_CXX_COMPILER_TARGET x86_64-linux-gnu)
set(CMAKE_AR "{llvm.as_posix()}/llvm-ar.exe")
set(CMAKE_RANLIB "{llvm.as_posix()}/llvm-ranlib.exe")
set(CMAKE_EXE_LINKER_FLAGS_INIT "-fuse-ld=lld")
set(CMAKE_SHARED_LINKER_FLAGS_INIT "-fuse-ld=lld")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_PACKAGE ONLY)
''', encoding="utf-8")
    return tc
