"""从同一个 Git 提交生成两个 UPM 包与五个 NuGet 包。默认只在本机验证。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
BASE = 'com.yurisync.unity'
STEAM = 'com.yurisync.steam'
SHARED = ('YuriSync.Core', 'YuriSync.Client', 'YuriSync.Gns')
PACKAGES = (*SHARED, 'YuriSync.Gns.Server', 'YuriSync.Tcp')


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def git(*args, **kwargs):
    return subprocess.check_output(['git', *args], cwd=ROOT, **kwargs).decode().strip()


def save(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + '\n', encoding='utf-8', newline='\n')


def unity(src, out, version):
    # 模板中保留已交付的导入设置和 GUID，禁止随打包随机重建。
    shutil.copytree(src / 'build/upm', out)
    runtime = out / BASE / 'Runtime'
    adapter = src / 'src/YuriSync.Unity'
    for folder in ('Objects', 'Session', 'Editor'):
        target = (out / BASE if folder == 'Editor' else runtime) / folder
        shutil.copytree(adapter / folder, target, dirs_exist_ok=True)
    shutil.copytree(src / 'src/YuriSync.Steam', out / STEAM / 'Runtime/Steam', dirs_exist_ok=True)
    shutil.copytree(src / 'native/gns/win-x64', runtime / 'Plugins/x86_64', dirs_exist_ok=True)
    for name in SHARED:
        files = sorted((src / 'src' / name).glob('*.cs'))
        require(files, f'缺少共享源码 {name}')
        for file in files:
            shutil.copy2(file, runtime / 'Session/Shared' / name / file.name)
    # 联测辅助类仅在编辑器或显式启用联测宏时编译。
    for file in (src / 'tests/Unity').glob('*/*.cs'):
        require(file.read_text(encoding='utf-8').startswith('#if UNITY_EDITOR'), f'缺少联测条件 {file}')
        target = 'Objects' if file.parent.name == 'Objects' else 'Session/Testing'
        shutil.copy2(file, runtime / target / file.name)

    guids = set()
    for name in (BASE, STEAM):
        folder = out / name
        shutil.copy2(src / 'LICENSE', folder / 'LICENSE.md')
        path = folder / 'package.json'
        info = json.loads(path.read_bytes())
        require(info['name'] == name and 'version' not in info, f'包模板不符 {name}')
        info['version'] = version
        if name == STEAM:
            info['dependencies'][BASE] = version
        save(path, info)
        for file in folder.rglob('*'):
            if file.suffix != '.meta':
                require(Path(str(file) + '.meta').is_file(), f'缺少导入信息 {file}')
                continue
            require(file.with_suffix('').exists(), f'元数据没有对应文件 {file}')
            match = re.search(r'^guid: ([a-f0-9]{32})$', file.read_text(encoding='utf-8'), re.M)
            require(match and match[1] not in guids, f'标识缺失或重复 {file}')
            guids.add(match[1])
    print(f'Unity 两个包已生成，共 {len(guids)} 个唯一标识。')


def nuget(src, feed, source, offline):
    def dotnet(*cmd):
        subprocess.run(['dotnet', *cmd], cwd=src, check=True)

    solution = 'YuriSync.slnx'
    options = ['--source', offline] if offline else []
    dotnet('restore', solution, *options)
    dotnet('build', solution, '-c', 'Release', '--no-restore', f'-p:PathMap={src}=/YuriSync')
    dotnet('test', solution, '-c', 'Release', '--no-build')
    dotnet('pack', solution, '-c', 'Release', '--no-build', '-o', str(feed),
           '-p:RepositoryCommit=' + source)
    return sorted(feed.glob('*.nupkg'))


def check_packages(files, version):
    expected = {f'{name}.{version}.nupkg': name for name in PACKAGES}
    require({file.name for file in files} == set(expected), 'NuGet 包清单不完整')
    for file in files:
        name = expected[file.name]
        with zipfile.ZipFile(file) as package:
            meta = ET.fromstring(package.read(name + '.nuspec')).find('{*}metadata')
            require(meta.findtext('{*}id') == name and meta.findtext('{*}version') == version,
                    f'包信息不符 {name}')
            require(any(p.endswith('/' + name + '.dll') for p in package.namelist()), f'缺少程序集 {name}')
            for dep in meta.findall('.//{*}dependency'):
                if dep.get('id').startswith('YuriSync.'):
                    require(dep.get('id') in PACKAGES and dep.get('version') == version, f'依赖版本不符 {name}')
    return {file.name: hashlib.sha256(file.read_bytes()).hexdigest() for file in files}


def tag_release(folder, tag, source):
    # 独立索引只收发布目录。分支和标签通过同一事务写入，不切换开发者的工作区。
    previous = git('for-each-ref', '--format=%(objectname)', 'refs/heads/upm')
    parents = ['-p', previous] if previous else []
    with tempfile.TemporaryDirectory(dir=folder.parent) as tmp:
        env = dict(os.environ, GIT_INDEX_FILE=str(Path(tmp) / 'index'), GIT_WORK_TREE=str(folder))
        git('read-tree', '--empty', env=env)
        git('-c', 'core.autocrlf=false', 'add', '-f', '--', '.', env=env)
        tree = git('write-tree', env=env)
    require(set(git('ls-tree', '--name-only', tree).splitlines()) == {BASE, STEAM, 'release.json', 'LICENSE'},
            '发布树含非预期文件')
    # 避免有未跟踪的文件混入标签，清单的源码指针也必须对应本次打包。
    require(len(git('ls-tree', '-r', '--name-only', tree).splitlines()) ==
            sum(f.is_file() for f in folder.rglob('*')), '发布树文件数量不符')
    commit = git('commit-tree', tree, *parents, '-p', source, '-m', f'发布 YuriSync {tag}，源码 {source}')
    git('update-ref', '--stdin', input=(
        f'start\nverify refs/heads/main {source}\n'
        f'update refs/heads/upm {commit} {previous or "0" * 40}\n'
        f'create refs/tags/{tag} {commit}\nprepare\ncommit\n').encode())
    print(f'已在本机创建 {tag} 和 upm @ {commit}，尚未推送。')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tag', action='store_true', help='验证通过后生成本地发布分支和版本标签')
    parser.add_argument('--source', help='可选的离线 NuGet 包源')
    args = parser.parse_args()
    require(not git('status', '--porcelain', '--untracked-files=normal'), '请先提交改动，发布只使用已提交的文件')
    source = git('rev-parse', 'HEAD')
    version = ET.fromstring(git('show', source + ':Directory.Build.props')).findtext('./PropertyGroup/Version')
    require(re.fullmatch(r'(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)', version or ''), '正式版本格式为 主.次.修订')
    tag = 'v' + version
    if args.tag:
        require(git('branch', '--show-current') == 'main' and not git('tag', '--list', tag),
                '请在 main 发布新版本，禁止覆盖旧标签')
    dest = ROOT / 'artifacts' / ('releases' if args.tag else 'preview') / tag
    dest.parent.mkdir(parents=True, exist_ok=True)
    require(not args.tag or not dest.exists(), f'已有同版本发布目录 {dest}')
    with tempfile.TemporaryDirectory(dir=dest.parent) as tmp:
        tmp = Path(tmp)
        src, output = tmp / 'source', tmp / 'output'
        git('archive', '--format=zip', '-o', str(tmp / 'source.zip'), source)
        with zipfile.ZipFile(tmp / 'source.zip') as archive:
            archive.extractall(src)
        unity(src, output / 'upm', version)
        files = nuget(src, output / 'nuget', source, str(Path(args.source).resolve()) if args.source else None)
        hashes = check_packages(files, version)
        save(output / 'upm/release.json', dict(version=version, source=source, packages=hashes))
        shutil.copy2(src / 'LICENSE', output / 'upm/LICENSE')
        if not args.tag and dest.exists():
            dest.rename(tmp / 'old-preview')
        output.rename(dest)
    if args.tag:
        tag_release(dest / 'upm', tag, source)
    print(f'{tag} 构建结果位于 {dest}')


if __name__ == '__main__':
    main()
