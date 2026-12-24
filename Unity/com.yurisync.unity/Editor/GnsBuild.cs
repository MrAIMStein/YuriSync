using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace YuriSync.Editor
{
    // 插件由 Unity 按平台导入。内置与独立构建都在此处检查产物，附带对应的许可声明。
    internal sealed class GnsBuild : IPostprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.StandaloneWindows64 ||
                (report.summary.options & BuildOptions.BuildScriptsOnly) != 0) return;

            var package = PackageInfo.FindForAssembly(typeof(GnsBuild).Assembly);
            if (package == null) throw new BuildFailedException("无法定位 YuriSync Unity 包。");
            VerifyAndCopyLicenses(package.resolvedPath, report.summary.outputPath);
        }

        internal static void VerifyAndCopyLicenses(string packagePath, string executable)
        {
            string output = Path.GetDirectoryName(Path.GetFullPath(executable));
            string source = Path.Combine(packagePath, "Runtime", "Plugins", "x86_64");
            string data = Path.GetFileNameWithoutExtension(executable) + "_Data";
            string plugin = Path.Combine(output, data, "Plugins", "x86_64", "YuriSyncGns.dll");
            if (!File.Exists(plugin))
                throw new BuildFailedException("Windows x64 构建缺少 YuriSyncGns.dll，请检查原生插件的平台设置。");

            foreach (string name in new[] { "GNS-LICENSE.txt", "protobuf-LICENSE.txt" })
                File.Copy(Path.Combine(source, name), Path.Combine(output, name), true);
        }
    }
}
