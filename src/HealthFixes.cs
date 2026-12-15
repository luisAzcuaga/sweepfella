using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Sweepfella
{
    public enum HealthActionKind { DeleteTask, DeleteService, DeleteShellExtension, DeleteStartupSwitches, DisableStartup, RemoveDriver, ManualService, RemovePathEntries, Open, ShowProgram }

    /// <summary>A remembered on/off switch for a startup entry: a value under Explorer\StartupApproved\&lt;Key&gt;.</summary>
    public sealed class StartupSwitch
    {
        public RegistryHive Hive;
        public string Key;    // Run, Run32 or StartupFolder
        public string Name;
        public string Where
        {
            get { return (Hive == RegistryHive.CurrentUser ? @"HKCU\" : @"HKLM\") + @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\" + Key; }
        }
    }

    /// <summary>One thing to take out of the environment: an entry of a list variable (PATH and the like), or a whole variable.</summary>
    public sealed class PathEntry
    {
        public RegistryHive Hive;
        public string Name;          // the variable
        public int Index;            // its place among the value's ';'-separated pieces; -1 for the whole variable
        public string Raw;           // the piece, exactly as stored
        public string ValueAtScan;   // the whole value it was found in: if that has changed since, nothing is touched
        public string Reason;        // why it may go, checked again before it does: missing, duplicate or personal
    }

    /// <summary>Something that starts with Windows and how it can be switched off, if it can.</summary>
    public sealed class StartupEntry
    {
        public string Name;
        public string Info;            // where it starts from, and its file
        public string Source;          // run, folder, task, service, driver_service, app
        public StartupSwitch Switch;   // run, folder: the switch Task Manager's Startup page uses
        public string TaskPath;        // task
        public string AppKey;          // app: registry path of its startup task, under HKCU
        public bool CanDisable { get { return Switch != null || TaskPath != null || AppKey != null; } }
    }

    /// <summary>One selectable item of an action made of several.</summary>
    public sealed class HealthPart
    {
        public string Name, Info;
        public bool CanAct = true;
        public int Rank;   // for parts that are listed in an order of their own
        public object Source;   // what the scanner read it from, when the finding's details need it
        public PathEntry Edit;  // for a part the button removes on its own: what to take out
        public string Confirm;  // and what the confirmation says will happen
    }

    /// <summary>What the Health tab can do about a finding: a fix that can be undone, or a shortcut to the right tool.</summary>
    public sealed class HealthAction
    {
        public HealthActionKind Kind;
        public string Label;          // strings: health.action.<Label>
        public string Target;         // task path, service name, handler key, file to open or text to copy
        public string Arguments;
        public bool Elevated;         // a tool that only lets its settings be changed when started as administrator
        public readonly List<StartupSwitch> Switches = new List<StartupSwitch>();
        public readonly List<StartupEntry> Entries = new List<StartupEntry>();
        /// <summary>Acts on the one part that is selected, never on several: no checkboxes, one change per confirmation.</summary>
        public bool OnePart;
        public HealthAction Fallback;   // with OnePart: what the button does while no part that can be acted on is selected
        public readonly List<HealthPart> Parts = new List<HealthPart>();   // same order as the list they describe
        /// <summary>Removing a driver can't be undone and has no backup: the confirmation says so in red.</summary>
        public bool Irreversible { get { return Kind == HealthActionKind.RemoveDriver; } }
        public bool IsFix { get { return Kind != HealthActionKind.Open && Kind != HealthActionKind.ShowProgram; } }

        // Parts: a finding made of several items lets the user pick which ones to act on.
        public int PartCount { get { return Parts.Count; } }
        public string PartName(int i) { return Parts[i].Name; }
        public string PartInfo(int i) { return Parts[i].Info; }
        public bool PartCanAct(int i) { return Parts[i].CanAct; }
        /// <summary>Leftovers start out selected; switching off something that works, or editing a list that works, is opt-in.</summary>
        public bool PickedByDefault { get { return Kind != HealthActionKind.DisableStartup && Kind != HealthActionKind.RemovePathEntries; } }
    }

    public sealed class FixResult
    {
        public string Backup;     // file written before changing anything, or null when the change needs none
        public int Done;
        public int NeedAdmin;     // parts skipped because they need administrator rights
        public long Freed;        // bytes no longer on disk
        public bool RestartNeeded;
    }

    /// <summary>
    /// The Health tab's fixes. Each one checks again that the problem is still there, saves what it is about to
    /// remove in a "Sweepfella-backups" folder next to the exe (a .reg file or the task's XML) and only then changes
    /// anything. Switching startup entries off needs no backup: it flips the same switch Task Manager does.
    /// </summary>
    public static class HealthFixer
    {
        const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

        public static string BackupFolder
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Sweepfella-backups"); }
        }

        /// <param name="parts">For actions made of parts: the indexes to act on (null = all of them).</param>
        /// <exception cref="UnauthorizedAccessException">The fix needs administrator rights.</exception>
        public static FixResult Apply(HealthAction action, ICollection<int> parts = null)
        {
            Func<int, bool> picked = i => parts == null || parts.Contains(i);
            switch (action.Kind)
            {
                case HealthActionKind.DeleteTask: return DeleteTask(action.Target);
                case HealthActionKind.DeleteService: return DeleteService(action.Target);
                case HealthActionKind.DeleteShellExtension: return DeleteShellExtension(action.Target);
                case HealthActionKind.DeleteStartupSwitches: return DeleteSwitches(action.Switches.Where((s, i) => picked(i)).ToList());
                case HealthActionKind.DisableStartup: return Disable(action.Entries.Where((e, i) => picked(i) && e.CanDisable).ToList());
                case HealthActionKind.RemoveDriver: return RemoveDriver(action.Target);
                case HealthActionKind.ManualService: return ManualService(action.Target);
                case HealthActionKind.RemovePathEntries: return RemovePathEntries(action.Parts.Where((p, i) => picked(i) && p.CanAct && p.Edit != null).Select(p => p.Edit).ToList());
            }
            throw new InvalidOperationException();
        }

        static FixResult DeleteTask(string path)
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            service.Connect();
            int slash = path.LastIndexOf('\\');
            dynamic folder = service.GetFolder(slash <= 0 ? "\\" : path.Substring(0, slash));
            string name = path.Substring(slash + 1);
            string xml = (string)folder.GetTask(name).Xml;
            if (!HealthScanner.IsMissing(HealthScanner.TaskCommand(xml))) throw new InvalidOperationException(L.T("health.fix.changed"));

            string backup = NewBackup("task", name, ".xml");
            File.WriteAllText(backup, xml, Encoding.Unicode);
            try { folder.DeleteTask(name, 0); }
            catch (Exception) { Discard(backup); throw; }
            return new FixResult { Backup = backup, Done = 1 };
        }

        /// <summary>
        /// Stops a service from starting with Windows by setting it to Manual: it still starts if something asks
        /// for it. How it started before is saved as a .reg file that puts it back.
        /// </summary>
        static FixResult ManualService(string name)
        {
            string keyPath = HealthScanner.ServicesPath + "\\" + name;
            object delayed;
            using (var k = Registry.LocalMachine.OpenSubKey(keyPath))
            {
                if (k == null || Convert.ToInt32(k.GetValue("Start") ?? 3) != 2) throw new InvalidOperationException(L.T("health.fix.changed"));
                delayed = k.GetValue("DelayedAutostart");
            }
            RequireAdmin();
            string backup = NewBackup("service-start", name, ".reg");
            var reg = new StringBuilder("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\").Append(keyPath).Append("]\r\n\"Start\"=dword:00000002\r\n");
            if (delayed is int) reg.Append("\"DelayedAutostart\"=dword:").Append(((int)delayed).ToString("x8")).Append("\r\n");
            try { File.WriteAllText(backup, reg.ToString(), Encoding.Unicode); }
            catch (IOException ex) { throw new InvalidOperationException(L.T("health.fix.backup_failed", ex.Message)); }
            string output;
            if (RunTool("sc.exe", "config \"" + name + "\" start= demand", out output) != 0) { Discard(backup); throw new InvalidOperationException(output.Trim()); }
            return new FixResult { Backup = backup, Done = 1 };
        }

        static FixResult DeleteService(string name)
        {
            string keyPath = HealthScanner.ServicesPath + "\\" + name;
            using (var k = Registry.LocalMachine.OpenSubKey(keyPath))
                if (k == null || !HealthScanner.IsMissing(HealthScanner.ResolveImage(k.GetValue("ImagePath") as string)))
                    throw new InvalidOperationException(L.T("health.fix.changed"));
            RequireAdmin();
            string backup = NewBackup("service", name, ".reg");
            ExportKey(@"HKLM\" + keyPath, backup);
            string output;
            int exit = RunTool("sc.exe", "delete \"" + name + "\"", out output);
            if (exit == 1072) return new FixResult { Backup = backup, Done = 1, RestartNeeded = true };   // already marked for deletion: it goes at the next restart
            if (exit != 0) { Discard(backup); throw new InvalidOperationException(output.Trim()); }
            return new FixResult { Backup = backup, Done = 1 };
        }

        /// <param name="handler">Path under Software\Classes, e.g. "*\shellex\ContextMenuHandlers\Name".</param>
        static FixResult DeleteShellExtension(string handler)
        {
            var result = new FixResult();
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var classes = baseKey.OpenSubKey(@"Software\Classes", hive == RegistryHive.CurrentUser || Elevation.IsAdmin()))
                {
                    if (classes == null) continue;
                    using (var k = classes.OpenSubKey(handler))
                        if (k == null) continue;
                    if (hive == RegistryHive.LocalMachine && !Elevation.IsAdmin()) { result.NeedAdmin++; continue; }
                    string backup = NewBackup("menu", Path.GetFileName(handler) + (hive == RegistryHive.CurrentUser ? " (user)" : ""), ".reg");
                    ExportKey((hive == RegistryHive.CurrentUser ? @"HKCU\" : @"HKLM\") + @"Software\Classes\" + handler, backup);
                    classes.DeleteSubKeyTree(handler);
                    result.Backup = backup;
                    result.Done++;
                }
            }
            if (result.Done == 0 && result.NeedAdmin > 0) throw new UnauthorizedAccessException();
            return result;
        }

        static FixResult DeleteSwitches(List<StartupSwitch> switches)
        {
            var result = new FixResult();
            bool admin = Elevation.IsAdmin();
            var reg = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
            var removed = new List<Action>();
            foreach (var group in switches.GroupBy(s => new { s.Hive, s.Key }))
            {
                if (group.Key.Hive == RegistryHive.LocalMachine && !admin) { result.NeedAdmin += group.Count(); continue; }
                string path = ApprovedPath + "\\" + group.Key.Key;
                var baseKey = RegistryKey.OpenBaseKey(group.Key.Hive, RegistryView.Registry64);
                var key = baseKey.OpenSubKey(path, true);
                if (key == null) { baseKey.Dispose(); continue; }
                reg.Append("\r\n[" + (group.Key.Hive == RegistryHive.CurrentUser ? "HKEY_CURRENT_USER\\" : "HKEY_LOCAL_MACHINE\\") + path + "]\r\n");
                foreach (var s in group)
                {
                    var data = key.GetValue(s.Name) as byte[];
                    if (data == null) continue;
                    reg.Append("\"" + s.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"=hex:" + string.Join(",", data.Select(b => b.ToString("x2"))) + "\r\n");
                    string name = s.Name;
                    removed.Add(() => key.DeleteValue(name, false));
                    result.Done++;
                }
                removed.Add(() => { key.Dispose(); baseKey.Dispose(); });
            }
            if (result.Done > 0)
            {
                result.Backup = NewBackup("startup", "switches", ".reg");
                File.WriteAllText(result.Backup, reg.ToString(), Encoding.Unicode);   // saved before the first value goes
            }
            foreach (var act in removed) act();
            if (result.Done == 0 && result.NeedAdmin > 0) throw new UnauthorizedAccessException();
            return result;
        }

        static FixResult Disable(IList<StartupEntry> entries)
        {
            var result = new FixResult();
            foreach (var e in entries)
            {
                try
                {
                    if (e.Switch != null) SwitchOff(e.Switch);
                    else if (e.TaskPath != null) SetTaskEnabled(e.TaskPath, false);
                    else if (e.AppKey != null)
                        using (var k = Registry.CurrentUser.OpenSubKey(e.AppKey, true))
                        {
                            if (k == null) continue;
                            k.SetValue("State", 1, RegistryValueKind.DWord);   // 1 = switched off by the user
                        }
                    else continue;
                    result.Done++;
                }
                catch (UnauthorizedAccessException) { result.NeedAdmin++; }
                catch (System.Security.SecurityException) { result.NeedAdmin++; }
            }
            if (result.Done == 0 && result.NeedAdmin > 0) throw new UnauthorizedAccessException();
            return result;
        }

        /// <summary>Writes what Task Manager writes when an entry is disabled: 03 00 00 00 followed by the time.</summary>
        static void SwitchOff(StartupSwitch s)
        {
            var data = new byte[12];
            data[0] = 3;
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
            using (var baseKey = RegistryKey.OpenBaseKey(s.Hive, RegistryView.Registry64))
            using (var k = baseKey.CreateSubKey(ApprovedPath + "\\" + s.Key))
                k.SetValue(s.Name, data, RegistryValueKind.Binary);
        }

        static void SetTaskEnabled(string path, bool enabled)
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            service.Connect();
            int slash = path.LastIndexOf('\\');
            dynamic folder = service.GetFolder(slash <= 0 ? "\\" : path.Substring(0, slash));
            folder.GetTask(path.Substring(slash + 1)).Enabled = enabled;
        }

        // ---- Drivers: no backup and no way back, like uninstalling a program ----

        /// <summary>
        /// Removes a driver no installed program owns: its virtual devices, its driver packages (pnputil), its service
        /// and its file. A file Windows still has loaded is deleted at the next restart.
        /// </summary>
        static FixResult RemoveDriver(string name)
        {
            var driver = HealthScanner.OrphanDriver(name);
            if (driver == null) throw new InvalidOperationException(L.T("health.fix.changed"));
            RequireAdmin();
            var result = new FixResult { Done = 1 };
            string output;
            foreach (var device in driver.Devices) RunTool("pnputil.exe", "/remove-device \"" + device + "\"", out output);
            foreach (var inf in driver.Packages.Keys) RunTool("pnputil.exe", "/delete-driver " + inf + " /uninstall /force", out output);
            foreach (var folder in driver.Packages.Values)
                if (folder != null && !Directory.Exists(folder.Path)) result.Freed += folder.Bytes;

            using (var k = Registry.LocalMachine.OpenSubKey(HealthScanner.ServicesPath + "\\" + name))
                if (k != null)
                {
                    RunTool("sc.exe", "stop \"" + name + "\"", out output);
                    if (RunTool("sc.exe", "delete \"" + name + "\"", out output) != 0) throw new InvalidOperationException(output.Trim());
                }
            // The file itself, unless it lived in a driver package that is already gone.
            if (File.Exists(driver.Image))
            {
                long size = new FileInfo(driver.Image).Length;
                try { File.Delete(driver.Image); result.Freed += size; }
                catch (IOException) { result.RestartNeeded = DeleteAtRestart(driver.Image); }
                catch (UnauthorizedAccessException) { result.RestartNeeded = DeleteAtRestart(driver.Image); }
            }
            if (result.Freed > 0) Stats.Add(result.Freed);
            return result;
        }

        const string UserEnvironment = "Environment";
        const string MachineEnvironment = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

        /// <summary>
        /// Takes one entry out of a list variable, leaving every other piece of the value as it was, or deletes a
        /// variable. Nothing is written unless the value is still what the scan saw and the reason the entry may go
        /// still holds. The whole environment key is saved first as a .reg file.
        /// </summary>
        static FixResult RemovePathEntries(List<PathEntry> entries)
        {
            var result = new FixResult();
            bool admin = Elevation.IsAdmin();
            foreach (var e in entries)
            {
                bool machine = e.Hive == RegistryHive.LocalMachine;
                if (machine && !admin) { result.NeedAdmin++; continue; }
                string path = machine ? MachineEnvironment : UserEnvironment;
                using (var baseKey = RegistryKey.OpenBaseKey(e.Hive, RegistryView.Registry64))
                using (var key = baseKey.OpenSubKey(path, true))
                {
                    string value = key == null ? null : key.GetValue(e.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    if (value == null || value != e.ValueAtScan) throw new InvalidOperationException(L.T("health.fix.changed"));
                    var kind = key.GetValueKind(e.Name);
                    bool expandable = kind == RegistryValueKind.ExpandString;
                    string left = null;   // what the variable holds afterwards; null when it is deleted
                    if (e.Index < 0)
                    {
                        if (!HealthScanner.Gone(HealthScanner.FolderOf(value, expandable) ?? "")) throw new InvalidOperationException(L.T("health.fix.changed"));
                    }
                    else
                    {
                        var pieces = value.Split(';');
                        if (e.Index >= pieces.Length || pieces[e.Index] != e.Raw) throw new InvalidOperationException(L.T("health.fix.changed"));
                        string folder = HealthScanner.FolderOf(e.Raw, expandable);
                        var rest = pieces.Where((p, i) => i != e.Index).ToList();
                        bool isPath = e.Name.Equals("Path", StringComparison.OrdinalIgnoreCase);
                        bool still;
                        switch (e.Reason)
                        {
                            case "missing": still = folder != null && HealthScanner.Gone(folder); break;
                            case "duplicate":   // another copy stays: here, or for the user's PATH in the machine's, which is searched first
                                still = folder != null && (rest.Any(p => HealthScanner.FolderOf(p, expandable) == folder) || (!machine && isPath && Folders(RegistryHive.LocalMachine, "Path").Contains(folder)));
                                break;
                            case "personal":    // the user it belongs to still has it in their own PATH
                                still = folder != null && machine && isPath && Folders(RegistryHive.CurrentUser, "Path").Contains(folder);
                                break;
                            default: still = false; break;
                        }
                        if (!still || rest.Count == 0) throw new InvalidOperationException(L.T("health.fix.changed"));
                        left = string.Join(";", rest);
                    }

                    result.Backup = NewBackup("environment", e.Name + (machine ? "" : " (user)"), ".reg");
                    ExportKey((machine ? @"HKLM\" : @"HKCU\") + path, result.Backup);
                    try
                    {
                        if (left == null) key.DeleteValue(e.Name);
                        else key.SetValue(e.Name, left, kind);
                    }
                    catch (Exception) { Discard(result.Backup); throw; }
                    result.Done++;
                }
            }
            if (result.Done > 0)
            {
                // Tells running programs (Explorer first) to read the environment again, as Windows' own dialog does.
                IntPtr ignored;
                SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "Environment", 0x0002, 3000, out ignored);
            }
            return result;
        }

        /// <summary>The folders a list variable holds right now.</summary>
        static HashSet<string> Folders(RegistryHive hive, string name)
        {
            using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var key = baseKey.OpenSubKey(hive == RegistryHive.LocalMachine ? MachineEnvironment : UserEnvironment))
            {
                string value = key == null ? null : key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                bool expandable = value != null && key.GetValueKind(name) == RegistryValueKind.ExpandString;
                return new HashSet<string>((value ?? "").Split(';').Select(p => HealthScanner.FolderOf(p, expandable)).Where(f => f != null));
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

        static bool DeleteAtRestart(string file)
        {
            return MoveFileEx(file, null, 0x4);   // MOVEFILE_DELAY_UNTIL_REBOOT
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string existing, string replacement, int flags);

        static void RequireAdmin()
        {
            if (!Elevation.IsAdmin()) throw new UnauthorizedAccessException();
        }

        static string NewBackup(string kind, string name, string extension)
        {
            Directory.CreateDirectory(BackupFolder);
            string safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            return Path.Combine(BackupFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss") + " " + kind + " " + safe + extension);
        }

        /// <summary>Removes a backup written for a change that then didn't happen, and the folder if that leaves it empty.</summary>
        static void Discard(string backup)
        {
            try
            {
                File.Delete(backup);
                if (!Directory.EnumerateFileSystemEntries(BackupFolder).Any()) Directory.Delete(BackupFolder);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static void ExportKey(string key, string file)
        {
            string output;
            if (RunTool("reg.exe", "export \"" + key + "\" \"" + file + "\" /y", out output) != 0 || !File.Exists(file))
            {
                Discard(file);
                throw new IOException(L.T("health.fix.backup_failed", output.Trim()));
            }
        }

        internal static int RunTool(string file, string arguments, out string output)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Process.Start(info))
            {
                output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }
}
