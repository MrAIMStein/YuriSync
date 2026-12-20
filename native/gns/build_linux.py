"""构建 Linux x64 原生桥。支持 Linux 原生构建、Windows 交叉编译及离线缓存。"""
import argparse
import os
from pathlib import Path
import platform
import shutil
import subprocess
from linux_sdk import fetch, toolchain

HERE = Path(__file__).resolve().parent
SOURCES = {
    "protobuf-21.12": ("protocolbuffers/protobuf", "v21.12",
                       "22fdaf641b31655d4b2297f9981fa5203b2866f8332d3c6333f6b0107bb320de"),
    "GameNetworkingSockets-1.6.1": ("ValveSoftware/GameNetworkingSockets", "v1.6.1",
                                    "4091ddcb5285134d5d0e97385ae4792b828e5b103c8ae2c79652dc7d177366d9")
}


def build(args):
    work = args.output.resolve()
    cache = (args.cache or work / "cache").resolve()
    cache.mkdir(parents=True, exist_ok=True)
    work.mkdir(parents=True, exist_ok=True)
    flags = ["-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release"]
    crypto = []
    cross = os.name == "nt"
    if cross:
        if not args.llvm or not args.protoc:
            raise SystemExit("Windows 编译请指定 --llvm 目录及 --protoc 可执行文件。")
        tc = toolchain(work, cache, args.llvm.resolve(), args.offline)
        flags.append(f"-DCMAKE_TOOLCHAIN_FILE={tc.as_posix()}")
        usr = work / "sysroot/usr"
        lib = usr / "lib/x86_64-linux-gnu"
        crypto = [f"-DOPENSSL_INCLUDE_DIR={usr.as_posix()}/include",
                  f"-DOPENSSL_CRYPTO_LIBRARY={lib.as_posix()}/libcrypto.so.3",
                  f"-DOPENSSL_SSL_LIBRARY={lib.as_posix()}/libssl.so.3"]
    elif platform.system() != "Linux" or platform.machine() != "x86_64":
        raise SystemExit("需要 Linux x64 或 Windows x64 交叉工具链。")

    for name, (repo, tag, digest) in SOURCES.items():
        url = f"https://codeload.github.com/{repo}/tar.gz/refs/tags/{tag}"
        source = fetch(cache, name + ".tar.gz", [url], digest, args.offline)
        subprocess.run(["tar", "-xzf", source, "-C", work, "--exclude", name + "/.github",
                        "--exclude", name + "/vcpkg_ports"], check=True)

    def compile_target(source, folder, targets, options):
        subprocess.run(["cmake", "-S", source, "-B", folder, *flags, *options], check=True)
        subprocess.run(["cmake", "--build", folder, "--parallel", str(args.jobs),
                        "--target", *targets], check=True)

    pb = work / "protobuf-21.12"
    gns = work / "GameNetworkingSockets-1.6.1"
    proto = work / "protobuf-build"
    compile_target(pb, proto, ["libprotobuf"] if args.protoc else ["libprotobuf", "protoc"],
                   ["-Dprotobuf_BUILD_TESTS=OFF", "-Dprotobuf_WITH_ZLIB=OFF",
                    "-Dprotobuf_BUILD_SHARED_LIBS=OFF", "-DCMAKE_POSITION_INDEPENDENT_CODE=ON",
                    "-Dprotobuf_BUILD_PROTOC_BINARIES=" + ("OFF" if args.protoc else "ON")])
    protoc = (args.protoc or proto / "protoc").resolve()
    if subprocess.check_output([protoc, "--version"]).strip() != b"libprotoc 3.21.12":
        raise SystemExit("需要与运行库匹配的 protoc 3.21.12。")
    folder = work / "gns-build"
    compile_target(HERE, folder, ["YuriSyncGns"],
                   [f"-DGNS_SOURCE={gns.as_posix()}", f"-DProtobuf_INCLUDE_DIR={pb.as_posix()}/src",
                    f"-DProtobuf_LIBRARY={proto.as_posix()}/libprotobuf.a",
                    f"-DProtobuf_PROTOC_EXECUTABLE={protoc.as_posix()}", "-DUSE_CRYPTO25519=OpenSSL", *crypto])
    output = work / "libYuriSyncGns.so"
    subprocess.run(["llvm-strip" if cross else "strip", "--strip-unneeded", "-o", output, folder / output.name],
                   check=True)
    for label, src in [("GNS", gns), ("protobuf", pb)]:
        shutil.copyfile(src / "LICENSE", work / f"{label}-LICENSE.txt")
    print(output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cache", type=Path)
    parser.add_argument("--llvm", type=Path)
    parser.add_argument("--protoc", type=Path)
    parser.add_argument("--offline", action="store_true")
    parser.add_argument("--jobs", type=int, default=4)
    build(parser.parse_args())
