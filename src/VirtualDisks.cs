using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace Sweepfella
{
    /// <summary>
    /// The virtual disks of WSL distributions (Docker Desktop's included). They grow as needed and never shrink by
    /// themselves: space freed inside Linux isn't given back to Windows until the disk is compacted. Compacting
    /// means trimming the file system, shutting WSL down and running diskpart's "compact vdisk"; how much it frees
    /// is only known afterwards, as the drop in the file's size.
    /// </summary>
    static class VirtualDisks
    {
        const string LxssPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

        public sealed class Disk
        {
            public string Distro, File;
            public long Bytes;
            public long Reclaimable;   // estimate: the disk's size minus what Linux uses; 0 when it can't be asked (not running)
        }

        static readonly HashSet<string> compacted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // done in this session: nothing more to gain

        /// <summary>
        /// Shutting WSL down takes away the drive a copy running from \\wsl.localhost was loaded from, so such a
        /// copy never offers this.
        /// </summary>
        public static bool RunningFromWsl
        {
            get { return AppDomain.CurrentDomain.BaseDirectory.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>Each registered distribution's disk. Sparse disks are left out: Windows already reclaims their space.</summary>
        public static List<Disk> All()
        {
            var list = new List<Disk>();
            using (var lxss = Registry.CurrentUser.OpenSubKey(LxssPath))
            {
                if (lxss == null) return list;
                foreach (var id in lxss.GetSubKeyNames())
                    using (var k = lxss.OpenSubKey(id))
                    {
                        string name = k == null ? null : k.GetValue("DistributionName") as string;
                        string basePath = k == null ? null : k.GetValue("BasePath") as string;
                        if (name == null || basePath == null) continue;
                        if (!name.All(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_')) continue;   // wsl.exe takes the name unquoted (it keeps quotes as part of it)
                        if (basePath.StartsWith(@"\\?\")) basePath = basePath.Substring(4);
                        string file = Path.Combine(basePath, k.GetValue("VhdFileName") as string ?? "ext4.vhdx");
                        try
                        {
                            var info = new FileInfo(file);
                            if (!info.Exists || (info.Attributes & FileAttributes.SparseFile) != 0) continue;
                            list.Add(new Disk { Distro = name, File = info.FullName, Bytes = info.Length });
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
            }
            var running = Running();
            foreach (var d in list.Where(d => running.Contains(d.Distro))) d.Reclaimable = Math.Max(0, d.Bytes - UsedInside(d.Distro));
            return list.OrderByDescending(d => d.Bytes).ToList();
        }

        /// <summary>Distributions that are running now. Asking a stopped one how full it is would start it, so those aren't asked.</summary>
        static HashSet<string> Running()
        {
            string output = Capture("wsl.exe", "--list --running --quiet", System.Text.Encoding.Unicode);
            return new HashSet<string>(output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim('\0', ' ', '\uFEFF')), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Bytes in use on the distribution's root file system (df), or long.MaxValue if it can't be read.</summary>
        static long UsedInside(string distro)
        {
            string output = Capture("wsl.exe", "-d " + distro + " -- df -B1 --output=used /", System.Text.Encoding.UTF8);
            foreach (var line in output.Split('\n'))
            {
                long used;
                if (long.TryParse(line.Trim(), out used)) return used;
            }
            return long.MaxValue;
        }

        static string Capture(string file, string arguments, System.Text.Encoding encoding)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = encoding,
            };
            try
            {
                using (var p = Process.Start(info))
                {
                    var read = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(10000)) { try { p.Kill(); } catch (InvalidOperationException) { } return ""; }
                    return read.Result;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return ""; }   // WSL isn't installed
        }

        // ---- As a Cleanup category ----

        public static List<Entry> Items()
        {
            return All().Where(d => !compacted.Contains(d.File)).Select(d => new Entry
            {
                Path = d.File, Name = d.Distro, Files = 1, Bytes = d.Reclaimable,
                Location = L.T(d.Reclaimable > 0 ? "cat.virtual_disks.now" : "cat.virtual_disks.now_unknown", Bytes.Format(d.Bytes)),
                Summary = L.T("cat.virtual_disks.entry", d.Distro, Bytes.Format(d.Bytes), d.File),
            }).ToList();
        }

        /// <summary>Compacts one disk. Bytes = how much smaller the file got; Failed = 1 if it couldn't be compacted.</summary>
        public static Result Clean(Entry entry)
        {
            var r = new Result();
            var disk = All().FirstOrDefault(d => d.File.Equals(entry.Path, StringComparison.OrdinalIgnoreCase));
            if (disk == null || RunningFromWsl) return r;

            // Tell the virtual disk which blocks Linux no longer uses; best effort (not every distribution has fstrim).
            Run("wsl.exe", "-d " + disk.Distro + " -u root -- fstrim -a", null, 60000);
            Run("wsl.exe", "--shutdown", null, 60000);
            int exit = Run("diskpart.exe", "", "select vdisk file=\"" + disk.File + "\"\r\nattach vdisk readonly\r\ncompact vdisk\r\ndetach vdisk\r\nexit\r\n", 30 * 60000);

            long after;
            try { after = new FileInfo(disk.File).Length; }
            catch (IOException) { r.Failed = 1; return r; }
            if (exit != 0 && after >= disk.Bytes) { r.Failed = 1; return r; }
            compacted.Add(disk.File);
            r.Files = 1;
            r.Bytes = Math.Max(0, disk.Bytes - after);
            return r;
        }

        /// <summary>Runs a Windows tool hidden, optionally feeding it commands, and returns its exit code (-1 if it didn't finish).</summary>
        static int Run(string file, string arguments, string input, int timeoutMs)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = input != null,
            };
            try
            {
                using (var p = Process.Start(info))
                {
                    if (input != null) { p.StandardInput.Write(input); p.StandardInput.Close(); }
                    if (p.WaitForExit(timeoutMs)) return p.ExitCode;
                    try { p.Kill(); } catch (InvalidOperationException) { }
                    return -1;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return -1; }   // WSL isn't installed
        }
    }
}
