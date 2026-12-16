// Built against Windows' .NET Framework so this process never loads the
// player's runtime, SQLite or native playback files while setup replaces them.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using CloudLitePlayer.Services;

internal static class UpdateHelper
{
    private static Version ReadVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string player = null;
        bool exited = false;
        string stage = AppDomain.CurrentDomain.BaseDirectory;
        string setup = Path.Combine(stage, UpdatePackage.Setup);
        string log = Path.Combine(stage, "setup.log");
        try
        {
            int pid;
            Version target;
            Guid id;
            var folder = new DirectoryInfo(stage);
            if (args.Length != 3 || args[2].Length != 64 || !int.TryParse(args[0], out pid) ||
                !Version.TryParse(args[1], out target) || target.ToString(3) != args[1] ||
                !Guid.TryParseExact(folder.Name, "N", out id) || folder.Parent.Name != "Updates" ||
                folder.Parent.Parent.Name != "Data") return 2;
            string root = folder.Parent.Parent.Parent.FullName;
            player = Path.Combine(root, "咚咚音乐.exe");
            using (var parent = Process.GetProcessById(pid))
            using (var ready = EventWaitHandle.OpenExisting(@"Local\DDMusic.Update." + folder.Name))
            using (var file = File.Open(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!String.Equals(parent.MainModule.FileName, player, StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(Path.Combine(root, "installed.flag")) || ReadVersion(player) >= target ||
                    ReadVersion(setup) != target || UpdatePackage.Digest(file) != args[2])
                    return 3;

                // Keep the verified bytes locked for reading until setup has completed.
                ready.Set();
                if (!parent.WaitForExit(60000)) return 4;
                exited = true;
                string parameters = "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTEXITCODE=3010" +
                    " /DIR=\"" + root + "\" /LOG=\"" + log + "\"";
                using (var installer = Process.Start(new ProcessStartInfo(setup, parameters)
                    { WorkingDirectory = stage, UseShellExecute = false }))
                {
                    installer.WaitForExit();
                    if (installer.ExitCode != 0)
                        throw new InvalidOperationException("安装未完成，错误码 " + installer.ExitCode.ToString(CultureInfo.InvariantCulture));
                }
                if (ReadVersion(player) != target) throw new InvalidOperationException("安装后的版本不符合预期");
            }

            try { File.Delete(setup); File.Delete(log); } catch (IOException) { }
            Process.Start(new ProcessStartInfo(player) { WorkingDirectory = root, UseShellExecute = false });
            return 0;
        }
        catch (Exception error)
        {
            if (exited)
            {
                MessageBox.Show(error.Message + "\n可从 GitHub Releases 手动安装。安装日志位于\n" + log,
                    "咚咚音乐更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                if (File.Exists(player))
                    try { Process.Start(new ProcessStartInfo(player) { WorkingDirectory = Path.GetDirectoryName(player), UseShellExecute = false }); }
                    catch (Exception) { }
            }
            return 5;
        }
    }
}
