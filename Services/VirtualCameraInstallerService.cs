using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using Microsoft.Win32;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class VirtualCameraInstallerService
{
    private const string SourceClsid = "{570b1532-4fcb-472f-ae37-b5daf86abfd4}";

    public bool IsInstalled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Classes\CLSID\{SourceClsid}\InProcServer32",
                writable: false);
            var path = key?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
    }

    /// <summary>
    /// True while the installed media source files are still on disk. The
    /// device is unregistered at that point, but the files could not be
    /// deleted because the running app still has them mapped.
    /// </summary>
    public bool IsPayloadPresent =>
        Directory.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Ant Mobile Camera",
            "Virtual Camera"));

    public async Task InstallAsync()
    {
        var temporaryPayload = PreparePayloadDirectory();
        try
        {
            await RunElevatedScriptAsync(
                "Install-VirtualCamera.ps1",
                "-SourceDirectory",
                temporaryPayload);
        }
        finally
        {
            if (Directory.Exists(temporaryPayload)) Directory.Delete(temporaryPayload, recursive: true);
        }
    }

    public async Task UninstallAsync()
    {
        await RunElevatedScriptAsync("Uninstall-VirtualCamera.ps1");
        if (IsInstalled) throw new InvalidOperationException("卸载后虚拟相机仍已注册，请关闭 HALCON 后重试。");
    }

    private static string PreparePayloadDirectory()
    {
        var archive = Path.Combine(AppContext.BaseDirectory, "VirtualCameraPayload.zip");
        if (!File.Exists(archive))
            throw new FileNotFoundException("安装包中缺少虚拟相机组件。请重新构建 Release 版本。", archive);
        var destination = Path.Combine(Path.GetTempPath(), "AntMobileCamera", $"payload-{Environment.ProcessId}");
        if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
        ZipFile.ExtractToDirectory(archive, destination);
        return destination;
    }

    private static async Task RunElevatedScriptAsync(string scriptName, params string[] arguments)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "VirtualCameraScripts", scriptName);
        if (!File.Exists(script)) throw new FileNotFoundException("找不到虚拟相机安装脚本。", script);

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(script);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动虚拟相机安装程序。");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"虚拟相机安装程序返回错误：{process.ExitCode}。");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("已取消管理员授权。", error);
        }
    }
}
