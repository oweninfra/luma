using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Luma
{
    sealed class LoginShortcut
    {
        internal const string Argument = "--startup";
        const string Description = "轻舟 Luma · 登录后在系统托盘启动";
        readonly string folder, executable;

        internal LoginShortcut(string folder, string executable)
        {
            this.folder = folder;
            this.executable = executable;
        }

        internal string FileName { get { return Path.Combine(folder,"Luma.lnk"); } }

        internal bool Enabled { get { return Access(null); } }

        internal void Set(bool enabled)
        {
            Access(enabled);
            if (Enabled != enabled) throw new IOException("无法确认启动项状态。");
        }

        bool Access(bool? enable)
        {
            if (string.IsNullOrWhiteSpace(folder)) throw new IOException("无法访问 Windows 启动文件夹。");
            bool exists = File.Exists(FileName);
            if (!exists && enable != true) return false;
            if (enable == true) Directory.CreateDirectory(folder);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell",true));
            dynamic link = null;
            try
            {
                link = shell.CreateShortcut(FileName);
                if (exists && ((string)link.Description != Description || (string)link.Arguments != Argument))
                    throw new InvalidOperationException("同名启动项已存在，轻舟不会覆盖它。");
                if (!enable.HasValue) return string.Equals((string)link.TargetPath,executable,StringComparison.OrdinalIgnoreCase);
                if (enable.Value)
                {
                    link.TargetPath = executable;
                    link.WorkingDirectory = Path.GetDirectoryName(executable);
                    link.Arguments = Argument;
                    link.Description = Description;
                    link.Save();
                }
                else if (string.Equals((string)link.TargetPath,executable,StringComparison.OrdinalIgnoreCase))
                    File.Delete(FileName);
                return enable.Value;
            }
            finally
            {
                if (link != null) Marshal.FinalReleaseComObject(link);
                Marshal.FinalReleaseComObject(shell);
            }
        }
    }
}
